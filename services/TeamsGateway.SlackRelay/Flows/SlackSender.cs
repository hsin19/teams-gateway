using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Formatting;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Sending from Slack to Teams (ADR 0012): @bot at the start of a message → a confirmation only its author can see →
/// only when Send is pressed is the message read again and sent through the gateway.
/// Events come in through <see cref="SlackSocketMode"/>, which acks them and hands them to <see cref="HandleAsync"/> in
/// the background, so several may run at once.
/// The buttons only carry the channel and the ts, and nothing waiting for confirmation is remembered: they still work
/// after the relay restarts in between.
/// Syncing edits / deletions made on Slack after sending is in <c>SlackSender.Edits.cs</c> (ADR 0013).
/// </summary>
public sealed partial class SlackSender(
    SlackClient slack,
    GatewaySendClient gateway,
    GatewayStatusClient chats,
    SendTracker tracker,
    SlackBotIdentity bot,
    IOptions<RelayOptions> options,
    ILogger<SlackSender> logger) : ISlackEnvelopeHandler
{
    internal const string SendAction = "send";
    internal const string CancelAction = "cancel";
    internal const string RetryAction = "retry";

    /// <summary>
    /// How long to wait before looking in the chat whether it was delivered, when the gateway gave no clear result
    /// (shortened in tests).
    /// </summary>
    internal TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan TopicsTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SeenEventsTtl = TimeSpan.FromMinutes(10);

    // The messages being sent (channel/ts), to stop double clicks.
    private readonly ConcurrentDictionary<string, byte> _inFlight = new();
    // Socket Mode sends the same event again when it is not acked in time.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenEvents = new();
    private (IReadOnlyDictionary<string, string?> Topics, DateTimeOffset At)? _topics;

    public async Task HandleAsync(SocketEnvelope envelope, CancellationToken ct)
    {
        try
        {
            // message.channels sends every message in the channel: only edits / deletions are handled, and the rest do
            // not even enter the table of seen events.
            if (envelope is { Type: "events_api", Payload: { } events }
                && events.Deserialize(SlackJsonContext.Default.EventCallback) is { Event: { } evt } callback
                && (evt.Type == "app_mention" || evt is { Type: "message", Subtype: MessageChanged or MessageDeleted })
                && FirstTime(callback.EventId))
            {
                if (evt.Type == "app_mention")
                    await OnMentionAsync(evt, ct);
                else
                    await OnMessageChangedAsync(evt, ct);
            }
            else if (envelope is { Type: "interactive", Payload: { } interaction }
                     && interaction.Deserialize(SlackJsonContext.Default.BlockActionsPayload) is { Type: "block_actions" } actions)
                await OnActionAsync(actions, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Handling a Slack {Type} event failed", envelope.Type);
        }
    }

    /// <summary>
    /// Someone wrote @bot: only with @bot at the start, from someone on the allow list, and with a certain target chat
    /// does it answer with a confirmation; otherwise with an ephemeral explanation.
    /// </summary>
    internal async Task OnMentionAsync(SlackEvent mention, CancellationToken ct)
    {
        if (mention is not { User: { } user, Channel: { } channel, Ts: { } ts, BotId: null }
            || await tracker.BotUserIdAsync(ct) is not { } bot
            || !SlackRichText.StartsWithMention(mention.Text, bot))
            return;
        var threadTs = mention.ThreadTs is { } t && t != ts ? t : null;

        if (!IsSender(user))
        {
            await slack.PostEphemeralAsync(channel, user, NotASender, null, threadTs, ct);
            return;
        }
        SendTarget target;
        try
        {
            target = await ResolveTargetAsync(channel, threadTs, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // When the thread's parent cannot be read (or which Teams message it is cannot be found), there is no
            // telling where to send it; do not fall back to guessing by the channel's rule.
            logger.LogWarning(ex, "Resolving the Teams chat for {Channel}/{Ts} failed", channel, ts);
            await slack.PostEphemeralAsync(channel, user, $"Couldn't work out where to send this ({ex.Message}). @mention again to retry.", null, threadTs, ct);
            return;
        }
        if (target.Error is { } error)
        {
            await slack.PostEphemeralAsync(channel, user, error, null, threadTs, ct);
            return;
        }

        HistoryMessage? message = null;
        try
        {
            message = await slack.GetMessageAsync(channel, ts, threadTs, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reading {Channel}/{Ts} for the preview failed; using the event text", channel, ts);
        }

        var lines = new List<string>
        {
            $"*Send to Teams* → {Escape(await ChatLabelAsync(target.Chat!, ct))}{(target.ReplyToId is null ? "" : " (as a reply to this thread's Teams message)")}",
            SlackRichText.Preview(message?.Text ?? mention.Text, bot),
        };
        if (message?.Files is { Length: > 0 } files)
            lines.Add($"_Attachments aren't sent to Teams yet ({files.Length} file{(files.Length == 1 ? "" : "s")} left out)._");
        var value = Ref(channel, ts, threadTs);
        await slack.PostEphemeralAsync(channel, user, "Send this to Teams?",
            [SlackBlock.Section(string.Join('\n', lines)),
             SlackBlock.Actions(SlackButton.Of("Send", SendAction, value, "primary"), SlackButton.Of("Cancel", CancelAction, value))],
            threadTs, ct);
    }

    internal async Task OnActionAsync(BlockActionsPayload payload, CancellationToken ct)
    {
        if (payload is not { User.Id: { } user, ResponseUrl: { } responseUrl, Actions: [var action, ..] })
            return;
        if (action.ActionId == CancelAction)
        {
            await slack.RespondAsync(responseUrl, new ResponseUrlRequest(DeleteOriginal: true), ct);
            return;
        }
        if (ParseRef(action.Value) is not { } target)
            return;
        switch (action.ActionId)
        {
            case SendAction or RetryAction:
                await SendAsync(user, target, responseUrl, ct);
                break;
            case UpdateAction:
                await UpdateInTeamsAsync(user, target, responseUrl, ct);
                break;
            case DeleteAction:
                await DeleteInTeamsAsync(user, target, responseUrl, ct);
                break;
        }
    }

    private async Task SendAsync(string user, MessageRef r, string responseUrl, CancellationToken ct)
    {
        if (!IsSender(user))
        {
            await Respond(responseUrl, NotASender, ct);
            return;
        }
        var key = $"{r.Channel}/{r.Ts}";
        if (!_inFlight.TryAdd(key, 0))
            return; // a double click: the first one is still sending
        try
        {
            var bot = await tracker.BotUserIdAsync(ct) ?? throw new InvalidOperationException("Slack auth.test failed; can't tell which reactions are the bot's");

            // The content is only read when Send is pressed: a typo fixed before confirming is sent as fixed.
            HistoryMessage? message;
            try
            {
                message = await slack.GetMessageAsync(r.Channel, r.Ts, r.ThreadTs, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await RespondReadFailedAsync(responseUrl, r, ex, ct);
                return;
            }
            if (message is null || message.User != user)
            {
                await Respond(responseUrl, "That message is gone (deleted?), so nothing was sent.", ct);
                return;
            }
            if (tracker.IsSent(message, bot))
            {
                await Respond(responseUrl, "This message was already sent to Teams.", ct);
                return;
            }
            if (!SlackRichText.StartsWithMention(message.Text, bot))
            {
                await Respond(responseUrl, "The message no longer starts with the @mention, so it wasn't sent.", ct);
                return;
            }
            SendTarget target;
            try
            {
                target = await ResolveTargetAsync(r.Channel, r.ThreadTs, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Resolving the Teams chat for {Channel}/{Ts} failed", r.Channel, r.Ts);
                await RespondWithRetryAsync(responseUrl, r, "Not sent to Teams", $"Couldn't work out where to send it ({ex.Message}), so nothing was sent.", ct);
                return;
            }
            if (target.Error is { } error)
            {
                await Respond(responseUrl, error, ct);
                return;
            }
            string html;
            try
            {
                html = await tracker.ToHtmlAsync(message, bot, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await RespondReadFailedAsync(responseUrl, r, ex, ct); // the name of a @person or #channel cannot be found: do not send a string of ids
                return;
            }
            if (SlackRichText.IsBlank(html))
            {
                await Respond(responseUrl, "There's nothing to send after the @mention.", ct);
                return;
            }

            var clientMessageId = SendTracker.ClientMessageId(r.Ts);
            if (SendTracker.IsSending(message, bot) || SendTracker.IsFailed(message, bot))
            {
                // The last try came to no conclusion, so look in the chat first (the lock is held here, so nobody is
                // sending): stuck at ⏳ means that the relay restarted or Slack failed halfway;
                // ⚠️ means that it was not found then, but the message may have appeared in the chat later. Teams does
                // not remove duplicates, so sending right away could make two.
                string? earlier;
                try
                {
                    earlier = (await FindSentAsync(target.Chat!, r.Ts, ct))?.Id;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // It could not be checked, so it is still unknown: keep Retry to check again later (a new message
                    // with @bot would have a new ts, which skips this check).
                    await RespondUnknownAsync(responseUrl, r, ex.Message, ct);
                    return;
                }
                if (earlier is not null)
                {
                    var recovered = tracker.Register(clientMessageId, r.Channel, r.Ts, inThread: r.ThreadTs is not null);
                    await ConfirmAndRespondAsync(recovered, earlier, target.Chat, responseUrl, r, ct, "This message was already sent to Teams.");
                    return;
                }
            }

            var pending = tracker.Register(clientMessageId, r.Channel, r.Ts, inThread: r.ThreadTs is not null);
            try
            {
                await tracker.MarkSendingAsync(r.Channel, r.Ts, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Nothing was sent: when ⏳ was not added Retry sends right away, and when it was, it only checks once
                // before sending.
                logger.LogWarning(ex, "Marking Slack message {Channel}/{Ts} as sending failed; nothing was sent", r.Channel, r.Ts);
                await RespondWithRetryAsync(responseUrl, r, "Not sent to Teams", $"Couldn't mark the message as sending ({ex.Message}), so nothing was sent.", ct);
                return;
            }
            await RespondSendingAsync(responseUrl, r, ct);

            var outcome = await gateway.SendAsync(target.Chat!, new SendMessageRequest(Html: html, ClientMessageId: clientMessageId, ReplyToId: target.ReplyToId), ct);
            string? verifyError = null;
            if (outcome.Status == SendStatus.Unknown)
            {
                // Teams does not use clientmessageid to remove duplicates, so sending again could make two: look in the
                // chat first.
                await Task.Delay(VerifyDelay, ct);
                try
                {
                    if (await FindSentAsync(target.Chat!, r.Ts, ct) is { } found)
                        outcome = new SendOutcome(SendStatus.Sent, found.Id, null);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    verifyError = ex.Message;
                }
            }

            if (outcome.Status == SendStatus.Sent || pending.Delivered)
            {
                await ConfirmAndRespondAsync(pending, outcome.MessageId, target.Chat, responseUrl, r, ct);
                return;
            }

            if (outcome.Status == SendStatus.Unknown && verifyError is not null)
            {
                // The result is unclear: both ⏳ and the registration stay (so it is still recognized when it is pushed
                // back), and Retry checks again first.
                await RespondUnknownAsync(responseUrl, r, verifyError, ct);
                return;
            }

            bool failed;
            try
            {
                failed = await tracker.TryMarkFailedAsync(pending, clientMessageId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Retry is offered even when ⚠️ was not added: with ⏳ still there, it checks once before sending.
                logger.LogWarning(ex, "Marking Slack message {Channel}/{Ts} as failed didn't work", r.Channel, r.Ts);
                failed = true;
            }
            if (!failed)
            {
                // It was pushed back before it was marked as failed, so it was delivered. If switching the emoji failed
                // there, this tries once more.
                await ConfirmAndRespondAsync(pending, null, target.Chat, responseUrl, r, ct);
                return;
            }
            var why = outcome.Status == SendStatus.Rejected
                ? $"The gateway refused it ({outcome.Error})."
                : $"Teams didn't answer ({outcome.Error}), and the message isn't in the chat yet. Retry checks the chat again before sending.";
            logger.LogWarning("Sending Slack message {Channel}/{Ts} to Teams failed: {Why}", r.Channel, r.Ts, why);
            await RespondWithRetryAsync(responseUrl, r, "Not sent to Teams", why, ct);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Teams took it: switches to the sent emoji and removes the confirmation (or changes it to <paramref name="done"/>
    /// when given). It has to answer even when switching the emoji fails:
    /// the message is in Teams already, so Retry must not be offered (Teams does not remove duplicates). Unless the
    /// relay restarts, the push tries to switch the emoji once more;
    /// one that is never switched stays at ⏳, and someone pressing Send later finds out first that it was sent.
    /// </summary>
    private async Task ConfirmAndRespondAsync(
        PendingSend send, string? teamsId, string? chat, string responseUrl, MessageRef r, CancellationToken ct, string? done = null)
    {
        try
        {
            await tracker.ConfirmAsync(send, teamsId, chat, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Sent Slack message {Channel}/{Ts} to Teams but couldn't update its status emoji", r.Channel, r.Ts);
            await Respond(responseUrl, $"Sent to Teams, but the status emoji couldn't be updated ({ex.Message}).", ct);
            return;
        }
        if (done is null)
            await slack.RespondAsync(responseUrl, new ResponseUrlRequest(DeleteOriginal: true), ct); // the emoji shows that it was sent
        else
            await Respond(responseUrl, done, ct);
    }

    /// <summary>
    /// The message shown while sending, with a Check again button: when the relay restarts halfway, or the final result
    /// does not get back here, the user still has a way on (nobody is sending then, so pressing it looks in the chat
    /// first and decides). Pressed while sending, it is stopped by the lock and does nothing. It is only for the
    /// meantime: the message is sent even when this cannot be shown.
    /// </summary>
    private async Task RespondSendingAsync(string responseUrl, MessageRef r, CancellationToken ct)
    {
        try
        {
            await slack.RespondAsync(responseUrl, new ResponseUrlRequest(
                Text: "Sending to Teams…",
                Blocks: [SlackBlock.Section("Sending to Teams… If this doesn't go away, press *Check again*: it looks for the message in Teams before sending anything."),
                         SlackBlock.Actions(SlackButton.Of("Check again", RetryAction, Ref(r.Channel, r.Ts, r.ThreadTs)))],
                ReplaceOriginal: true), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Showing the sending notice for {Channel}/{Ts} failed", r.Channel, r.Ts);
        }
    }

    /// <summary>
    /// Reading from Slack failed (not because the message is gone): nothing new was sent, so offer Retry to read it
    /// again.
    /// </summary>
    private Task RespondReadFailedAsync(string responseUrl, MessageRef r, Exception ex, CancellationToken ct)
    {
        logger.LogWarning(ex, "Reading Slack message {Channel}/{Ts} for sending failed", r.Channel, r.Ts);
        return RespondWithRetryAsync(responseUrl, r, "Not sent to Teams", $"Reading the message from Slack failed ({ex.Message}), so nothing new was sent.", ct);
    }

    private Task RespondUnknownAsync(string responseUrl, MessageRef r, string error, CancellationToken ct)
    {
        var why = $"Teams may have received this message, but checking the chat failed ({error}). Retry will check again before sending.";
        logger.LogWarning("Sending Slack message {Channel}/{Ts} has an unknown outcome: {Why}", r.Channel, r.Ts, why);
        return RespondWithRetryAsync(responseUrl, r, "Send outcome unknown", why, ct);
    }

    private Task RespondWithRetryAsync(string responseUrl, MessageRef r, string title, string why, CancellationToken ct, string retryAction = RetryAction)
    {
        var value = Ref(r.Channel, r.Ts, r.ThreadTs);
        return slack.RespondAsync(responseUrl, new ResponseUrlRequest(
            Text: title,
            Blocks: [SlackBlock.Section($":warning: {title}. {Escape(why)}"),
                     SlackBlock.Actions(SlackButton.Of("Retry", retryAction, value, "primary"), SlackButton.Of("Dismiss", CancelAction, value))],
            ReplaceOriginal: true), ct);
    }

    /// <summary>
    /// Which chat to send to. In a thread: when the parent is a Teams message our own bot relayed, to the chat it is
    /// in, as a quoted reply to it;
    /// when another app relayed the parent, it is not sent; when the parent was sent from Slack, also as a quoted reply
    /// to it. Anything else (top level, or a parent that is a discussion in the channel) is only sent when the channel
    /// maps to exactly one chat.
    /// </summary>
    internal async Task<SendTarget> ResolveTargetAsync(string channel, string? threadTs, CancellationToken ct)
    {
        var routed = ChatsFor(channel);
        var parent = threadTs is null ? null : await slack.GetMessageAsync(channel, threadTs, null, ct);
        if (parent is { Metadata: { EventType: SlackClient.MetaEventType, EventPayload: { TeamsId: { } teamsId } payload } })
        {
            if (!SlackClient.IsFrom(parent, (await bot.RequireAsync(ct)).BotId))
                return SendTarget.Fail("This thread's Teams message was relayed by another Slack app, so it can't be answered from here. Reply in Teams directly.");
            return payload.Chat is { } chat
                ? new SendTarget(chat, teamsId, null)
                : SendTarget.Fail("This thread's Teams message doesn't say which chat it came from, so it can't be answered from here. Reply in Teams directly.");
        }
        // The parent was sent from Slack (the bot added the sent emoji): in Teams it is a message, and replying to it
        // means quoting it.
        // Sending from the top level only happens in channels that map to one chat; its Teams id is found in the chat
        // by its clientMessageId, which also works after the relay restarts.
        if (parent is { BotId: null, Ts: { } parentTs } && routed is [var sentTo]
            && tracker.IsSent(parent, (await bot.RequireAsync(ct)).UserId))
        {
            return await FindSentAsync(sentTo, parentTs, ct) is { } sent
                ? new SendTarget(sentTo, sent.Id, null)
                : SendTarget.Fail("Couldn't find this thread's message in Teams (deleted there?), so it can't be quoted. Reply in Teams directly.");
        }
        return routed switch
        {
            [var only] => new SendTarget(only, null, null),
            [] => SendTarget.Fail("This channel isn't linked to a Teams chat."),
            _ => SendTarget.Fail("Several Teams chats come into this channel, so it can't tell where to send. Reply in the thread of the Teams message instead."),
        };
    }

    /// <summary>
    /// The Teams message that was sent from this Slack message (<paramref name="ts"/>); null when there certainly is
    /// none, and an exception when that could not be checked to the end. It only pages back to when it was written, not
    /// through the whole chat.
    /// </summary>
    private Task<MessageDto?> FindSentAsync(string chat, string ts, CancellationToken ct)
    {
        var clientMessageId = SendTracker.ClientMessageId(ts);
        return gateway.FindSentAsync(chat, clientMessageId, SendTracker.EarliestSend(clientMessageId), ct);
    }

    /// <summary>
    /// Which Teams chats this channel gets. With Routes, only Routes count (DefaultChannel is not used);
    /// without Routes, when this is the DefaultChannel, every chat comes here, and it returns null (= no telling which
    /// one to send to).
    /// </summary>
    private IReadOnlyList<string>? ChatsFor(string channel)
    {
        var slackOptions = options.Value.Slack;
        var routes = RouteTable.Build(slackOptions.Routes, NullLogger.Instance);
        if (routes.Count > 0)
            return routes.Where(r => r.Value == channel).Select(r => r.Key).ToList();
        return channel == slackOptions.DefaultChannel ? null : [];
    }

    private bool IsSender(string user) => options.Value.Slack.Senders.Contains(user);

    /// <summary>
    /// The chat's name in the confirmation: from the gateway's list of chats (cached for a while); a 1:1 chat has no
    /// name.
    /// </summary>
    private async Task<string> ChatLabelAsync(string chat, CancellationToken ct)
    {
        if (_topics is not { } cached || DateTimeOffset.UtcNow - cached.At > TopicsTtl)
        {
            if (await chats.GetChatTopicsAsync(ct) is { } topics)
                _topics = cached = (topics, DateTimeOffset.UtcNow);
            else
                cached = _topics ?? (new Dictionary<string, string?>(), DateTimeOffset.MinValue); // when it cannot be found use the old one, and without an old one show just the id
        }
        return cached.Topics.GetValueOrDefault(chat) ?? (cached.Topics.ContainsKey(chat) ? "a 1:1 chat" : chat);
    }

    private bool FirstTime(string? eventId)
    {
        if (eventId is null)
            return true;
        var cutoff = DateTimeOffset.UtcNow - SeenEventsTtl;
        foreach (var (id, at) in _seenEvents)
            if (at < cutoff)
                _seenEvents.TryRemove(id, out _);
        return _seenEvents.TryAdd(eventId, DateTimeOffset.UtcNow);
    }

    private Task Respond(string responseUrl, string text, CancellationToken ct) =>
        slack.RespondAsync(responseUrl, new ResponseUrlRequest(Text: text, ReplaceOriginal: true), ct);

    private const string NotASender = "You're not on the list of people who can send to Teams from Slack (Relay:Slack:Senders).";

    // A button's value: channel|ts|thread_ts (thread_ts is empty at the top level).
    internal static string Ref(string channel, string ts, string? threadTs) => $"{channel}|{ts}|{threadTs}";

    internal static MessageRef? ParseRef(string? value) =>
        value?.Split('|') is [{ Length: > 0 } channel, { Length: > 0 } ts, var threadTs]
            ? new MessageRef(channel, ts, threadTs.Length > 0 ? threadTs : null)
            : null;

    private static string Escape(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    internal readonly record struct MessageRef(string Channel, string Ts, string? ThreadTs);

    /// <summary>
    /// The chat to send to; with a <c>ReplyToId</c>, it is sent as a quoted reply to that message. With an
    /// <c>Error</c>, it cannot be sent, and this is the reason for people to read.
    /// </summary>
    internal readonly record struct SendTarget(string? Chat, string? ReplyToId, string? Error)
    {
        public static SendTarget Fail(string error) => new(null, null, error);
    }
}
