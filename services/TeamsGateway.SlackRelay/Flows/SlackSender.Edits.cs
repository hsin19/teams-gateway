using System.Net;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Formatting;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Editing or deleting on Slack after sending to Teams (ADR 0013). It is not synced automatically: the Teams side faces
/// other people, and fixing a typo in passing should not go straight there.
/// It answers with a confirmation only the author can see, and only changes / deletes the Teams message when a button
/// is pressed. Sending either again is safe, so a failure offers Retry.
/// When Teams pushes it back, a message posted at the top level gets no "Edited / Deleted in Teams": relaying sees that
/// Slack looks like that already and does not post (<see cref="RelayWorker"/>).
/// </summary>
public sealed partial class SlackSender
{
    internal const string UpdateAction = "update";
    internal const string DeleteAction = "delete";

    private const string MessageChanged = "message_changed";
    private const string MessageDeleted = "message_deleted";
    private const string Tombstone = "tombstone";

    /// <summary>
    /// A message in a channel was edited / deleted (<c>message.channels</c>). Only for channels that are relayed,
    /// people on the allow list, and messages that were sent to Teams.
    /// When a top-level message with replies is deleted, Slack sends <c>message_changed</c> with a <c>tombstone</c> as
    /// the new version, which counts as a deletion too;
    /// Slack sends it again whenever something happens in that thread later (with a tombstone as the old version too),
    /// and then it does not ask again.
    /// </summary>
    internal async Task OnMessageChangedAsync(SlackEvent evt, CancellationToken ct)
    {
        if (evt.Channel is not { } channel || ChatsFor(channel) is [] || evt.PreviousMessage?.Subtype == Tombstone
            || await tracker.BotUserIdAsync(ct) is not { } bot)
            return;
        if (evt.Subtype == MessageDeleted || evt.Message?.Subtype == Tombstone)
            await OnDeletedAsync(channel, evt.PreviousMessage, evt.DeletedTs ?? evt.Message?.Ts, bot, ct);
        else if (evt.Message is { Edited: not null } edited && edited.Text != evt.PreviousMessage?.Text)
            await OnEditedAsync(channel, edited, evt.PreviousMessage, bot, ct); // without edited, Slack changed it itself (a link preview and so on), and the content is the same
    }

    /// <summary>
    /// An edit before Send is pressed is just that (Send reads the newest version anyway); only for a message that was
    /// sent does it ask whether to change the Teams one too.
    /// </summary>
    private async Task OnEditedAsync(string channel, HistoryMessage edited, HistoryMessage? before, string bot, CancellationToken ct)
    {
        if (edited is not { User: { } user, Ts: { } ts } || !IsSender(user))
            return;
        var threadTs = (edited.ThreadTs ?? before?.ThreadTs) is { } t && t != ts ? t : null;
        // The copy in the event is not guaranteed to have the reactions: read it again to see whether it was sent.
        HistoryMessage? current;
        try
        {
            current = await slack.GetMessageAsync(channel, ts, threadTs, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reading edited Slack message {Channel}/{Ts} failed; not offering to update Teams", channel, ts);
            return;
        }
        if (current is null || !tracker.IsSent(current, bot))
            return;
        var value = Ref(channel, ts, threadTs);
        await slack.PostEphemeralAsync(channel, user, "Already sent to Teams. Update it there too?",
            [SlackBlock.Section($"*Already sent to Teams.* Update it there too?\n{SlackRichText.Preview(current.Text, bot)}"),
             SlackBlock.Actions(SlackButton.Of("Update", UpdateAction, value, "primary"), SlackButton.Of("Keep", CancelAction, value))],
            threadTs, ct);
    }

    /// <summary>
    /// A deleted message can no longer be read, so there is only the copy from before in the event: its author, whether
    /// it is in a thread, whether it has the sent emoji. When that copy has no reactions, a message without @bot at the
    /// start was certainly never sent, and one with it is looked up in Teams once, so as not to ask about one that was
    /// never sent.
    /// </summary>
    private async Task OnDeletedAsync(string channel, HistoryMessage? before, string? ts, string bot, CancellationToken ct)
    {
        if (before is not { User: { } user } || ts is null || !IsSender(user))
            return;
        var threadTs = before.ThreadTs is { } t && t != ts ? t : null;
        if (!tracker.IsSent(before, bot)
            && (before.Reactions is not null || !SlackRichText.StartsWithMention(before.Text, bot)
                || await FindInTeamsQuietlyAsync(new MessageRef(channel, ts, threadTs), ct) is null))
            return;
        var value = Ref(channel, ts, threadTs);
        await slack.PostEphemeralAsync(channel, user, "Deleted here, but it's still in Teams. Delete it there too?",
            [SlackBlock.Section($"*Deleted here, but it's still in Teams.* Delete it there too?\n{SlackRichText.Preview(before.Text, bot)}"),
             SlackBlock.Actions(SlackButton.Of("Delete", DeleteAction, value, "danger"), SlackButton.Of("Keep", CancelAction, value))],
            threadTs, ct);
    }

    private async Task UpdateInTeamsAsync(string user, MessageRef r, string responseUrl, CancellationToken ct) =>
        await WithMessageLockAsync(user, r, responseUrl, ct, async () =>
        {
            var bot = await tracker.BotUserIdAsync(ct) ?? throw new InvalidOperationException("Slack auth.test failed; can't tell which reactions are the bot's");
            HistoryMessage? message;
            SendTarget target;
            MessageDto? sent;
            try
            {
                // The content is only read when Update is pressed: edited again before confirming, the last version is
                // sent.
                message = await slack.GetMessageAsync(r.Channel, r.Ts, r.ThreadTs, ct);
                if (message is null || message.User != user)
                {
                    await Respond(responseUrl, "That message is gone (deleted?), so Teams wasn't updated.", ct);
                    return;
                }
                if (!tracker.IsSent(message, bot))
                {
                    await Respond(responseUrl, "That message wasn't sent to Teams, so there's nothing to update.", ct);
                    return;
                }
                (target, sent) = await FindSentFromSlackAsync(r, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Looking up Slack message {Channel}/{Ts} for updating Teams failed", r.Channel, r.Ts);
                await RespondWithRetryAsync(responseUrl, r, "Not updated in Teams", $"Looking the message up failed ({ex.Message}), so nothing was changed.", ct, UpdateAction);
                return;
            }
            if (target.Error is { } error)
            {
                await Respond(responseUrl, error, ct);
                return;
            }
            if (sent is null or { Deleted: true })
            {
                await Respond(responseUrl, "It isn't in Teams anymore (deleted there?), so there's nothing to update.", ct);
                return;
            }
            string html;
            try
            {
                html = await tracker.ToHtmlAsync(message, bot, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Looking up the names mentioned in Slack message {Channel}/{Ts} failed", r.Channel, r.Ts);
                await RespondWithRetryAsync(responseUrl, r, "Not updated in Teams", $"Reading the message from Slack failed ({ex.Message}), so nothing was changed.", ct, UpdateAction);
                return;
            }
            if (SlackRichText.IsBlank(html))
            {
                await Respond(responseUrl, "There's nothing left after the @mention. To take it off Teams, delete the message here instead.", ct);
                return;
            }

            // An edit in Teams replaces the whole message, so its quote has to be given again, or it becomes an
            // ordinary message. Which one it quotes comes from the Teams message as it is now:
            // the thread's parent on Slack may have been deleted, so it cannot be worked out from there.
            var replyToId = TeamsText.Quotes(sent.Content).Select(q => q.Id).FirstOrDefault();
            var outcome = await gateway.EditAsync(target.Chat!, sent.Id, new EditMessageRequest(Html: html, ReplyToId: replyToId), ct);
            if (outcome.Ok)
                await Respond(responseUrl, ":white_check_mark: Updated in Teams.", ct);
            else if (outcome.Gone)
                await Respond(responseUrl, outcome.Status == HttpStatusCode.Conflict
                    ? "It was deleted in Teams, so it can't be updated."
                    : "It isn't in Teams anymore, so there's nothing to update.", ct);
            else
                await RespondChangeFailedAsync(responseUrl, r, "Not updated in Teams", outcome, UpdateAction, ct);
        });

    private async Task DeleteInTeamsAsync(string user, MessageRef r, string responseUrl, CancellationToken ct) =>
        await WithMessageLockAsync(user, r, responseUrl, ct, async () =>
        {
            (SendTarget Target, MessageDto? Sent) found;
            try
            {
                found = await FindSentFromSlackAsync(r, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Looking up Slack message {Channel}/{Ts} in Teams failed", r.Channel, r.Ts);
                await RespondWithRetryAsync(responseUrl, r, "Not deleted in Teams", $"Looking the message up failed ({ex.Message}), so nothing was changed.", ct, DeleteAction);
                return;
            }
            var (target, sent) = found;
            if (target.Error is { } error)
            {
                await Respond(responseUrl, error, ct);
                return;
            }
            if (sent is null)
            {
                await Respond(responseUrl, "It isn't in Teams anymore, so there's nothing to delete.", ct);
                return;
            }
            if (sent.Deleted)
            {
                await Respond(responseUrl, ":white_check_mark: It was already deleted in Teams.", ct);
                return;
            }
            var outcome = await gateway.DeleteAsync(target.Chat!, sent.Id, ct);
            if (outcome.Ok || outcome.Gone)
                await Respond(responseUrl, ":white_check_mark: Deleted in Teams.", ct);
            else
                await RespondChangeFailedAsync(responseUrl, r, "Not deleted in Teams", outcome, DeleteAction, ct);
        });

    /// <summary>
    /// The allow list, and only one action at a time for a message (shared with sending: it cannot be edited / deleted
    /// halfway through).
    /// </summary>
    private async Task WithMessageLockAsync(string user, MessageRef r, string responseUrl, CancellationToken ct, Func<Task> change)
    {
        if (!IsSender(user))
        {
            await Respond(responseUrl, NotASender, ct);
            return;
        }
        var key = $"{r.Channel}/{r.Ts}";
        if (!_inFlight.TryAdd(key, 0))
            return;
        try
        {
            await change();
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The message sent from this Slack message: the chat it went to (by the same rules as sending), and the message in
    /// Teams (found by clientMessageId, also after a restart; null when there is none). Throws when it cannot be
    /// checked.
    /// </summary>
    private async Task<(SendTarget Target, MessageDto? Sent)> FindSentFromSlackAsync(MessageRef r, CancellationToken ct)
    {
        var target = await ResolveTargetAsync(r.Channel, r.ThreadTs, ct);
        return target.Error is not null ? (target, null) : (target, await FindSentAsync(target.Chat!, r.Ts, ct));
    }

    private async Task<string?> FindInTeamsQuietlyAsync(MessageRef r, CancellationToken ct)
    {
        try
        {
            var (target, sent) = await FindSentFromSlackAsync(r, ct);
            return target.Error is null && sent is { Deleted: false } ? sent.Id : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Looking up deleted Slack message {Channel}/{Ts} in Teams failed", r.Channel, r.Ts);
            return null;
        }
    }

    /// <summary>
    /// Both editing and deleting are safe to send again: no connection or a 5xx offers Retry; when the request itself
    /// was refused (4xx), retrying is no use, so it only explains.
    /// </summary>
    private Task RespondChangeFailedAsync(string responseUrl, MessageRef r, string title, ChangeOutcome outcome, string retryAction, CancellationToken ct)
    {
        logger.LogWarning("{Title}: Slack message {Channel}/{Ts}: {Error}", title, r.Channel, r.Ts, outcome.Error);
        return outcome.Retryable
            ? RespondWithRetryAsync(responseUrl, r, title, $"The gateway didn't take it ({outcome.Error}). Retrying is safe.", ct, retryAction)
            : Respond(responseUrl, $":warning: {title}. The gateway refused it ({outcome.Error}).", ct);
    }
}
