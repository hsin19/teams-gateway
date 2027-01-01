using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using Polly;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Formatting;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Teams → Slack: takes the gateway's events one by one from <see cref="IEventSource"/>, and posts the Teams messages
/// to the matching Slack channels.
/// Cursor, resuming and reconnecting are all in the source (ADR 0006); here the next one is only taken once this one is
/// done.
/// </summary>
public sealed class RelayWorker(
    IEventSource source,
    SlackClient slack,
    GatewayMediaClient media,
    MessageLinks links,
    SendTracker sends,
    SlackBotIdentity bot,
    TeamsAccount account,
    IOptions<RelayOptions> options,
    ILogger<RelayWorker> logger) : BackgroundService
{
    private const int MaxImagesPerMessage = 10;

    // Teams image URL → the Slack file id it was uploaded as: an edit does not upload the same image again (messages
    // are handled one at a time, so it need not be concurrent).
    // When full it is cleared completely: the only cost is uploading an image again when a very old message is edited,
    // and in return memory does not keep growing in a long run.
    private readonly Dictionary<string, string> _uploadedImages = new();
    private const int MaxUploadedImages = 2000;

    // Teams account (MRI) → the display name seen last. The author's name in a quote's HTML is unreliable (it may be an
    // old name or "Display Name"), and Teams itself looks the name up by MRI too.
    // In memory only: after a restart a name is not known until that person has spoken, and until then the name in the
    // HTML is used.
    private readonly Dictionary<string, string> _senderNames = new();
    private const int MaxSenderNames = 5000;

    // Slack thread (channel/ts) → the event numbers of the reaction notes already in it. When the relay restarts and
    // resumes from afterMessage, reaction events are sent again, and a reaction has no version, so the number tells
    // which ones are posted.
    // A thread is only read from Slack the first time it comes up; when full it is cleared completely, which only costs
    // reading it again.
    private readonly Dictionary<string, HashSet<long>> _reactionNotes = new();
    private const int MaxReactionThreads = 2000;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var routes = RouteTable.Build(opts.Slack.Routes, logger);
        if (!RouteTable.HasDestination(opts.Slack, routes))
        {
            logger.LogError("Relay:Slack:BotToken or a channel is not configured; the relay is not starting");
            return;
        }

        // With routes, subscribe to those chats only; otherwise to all of them (to DefaultChannel).
        IReadOnlyCollection<string>? chats = routes.Count > 0 ? routes.Keys : null;
        logger.LogInformation("Relay starting: {Count} routes, default={Default}", routes.Count, opts.Slack.DefaultChannel ?? "(none)");

        // Load the recent links back from Slack's history (the metadata has the Teams id), so that replies to / edits
        // of old messages can be connected after a restart.
        await WarmupLinksAsync(routes, opts.Slack.DefaultChannel, opts.Links.RetentionHours, ct);

        // The resume point comes from the links just loaded, so this has to come after them. A single message's failure
        // is handled in WithRetryAsync (wait for Slack to recover, or give that one up), and never surfaces to
        // interrupt the stream.
        await foreach (var evt in source.ReadAsync(chats, links.NewestTeamsId(), ct))
        {
            var task = evt.Payload switch
            {
                MessageDto message => RelayWithRetryAsync(message, routes, opts.Slack.DefaultChannel, ct),
                ReactionDto reaction => RelayReactionWithRetryAsync(reaction, Seq(evt.Id), ct),
            };
            await task;
        }
    }

    /// <summary>
    /// How long to wait before retrying a message that failed. When Slack cannot be reached, the wait keeps doubling
    /// after these (see <see cref="OutageMaxDelay"/>); with any other error the message is given up after them.
    /// </summary>
    internal TimeSpan[] RetryDelays { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    /// <summary>How long to wait when Slack rate limits without saying for how long.</summary>
    internal TimeSpan RateLimitFallback { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait between two retries when Slack cannot be reached.</summary>
    internal TimeSpan OutageMaxDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long to keep trying when Slack does respond but keeps saying that it failed (<c>internal_error</c> and the
    /// like), counted from the first time. Unlike an outage, this message's content may be what makes it fail, and
    /// waiting forever would hold up the messages of every chat after it.
    /// </summary>
    internal TimeSpan SlackErrorPatience { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Relays one message. When Slack is down it waits until it is back, and does not give up: a message given up is
    /// not made up for after a restart either (relaying resumes from the newest one on Slack), while the gateway keeps
    /// events for days, so there is time to wait. The events after it queue up.
    /// <list type="bullet">
    /// <item>Rate limited: waits as Retry-After says until it can send (a batch caught up after sleep easily hits the
    /// limit of about one message per second per channel).</item>
    /// <item>No connection, a timeout, 5xx: retries with a backoff, without a limit.</item>
    /// <item>Slack returns <c>internal_error</c> or the like: tries for at most <see cref="SlackErrorPatience"/> in a
    /// row; time spent waiting out a break before that does not count.</item>
    /// <item>Anything else (a bug, a response that makes no sense): retrying will not help, so after
    /// <see cref="RetryDelays"/> it logs an error and gives this message up.</item>
    /// </list>
    /// </summary>
    internal Task RelayWithRetryAsync(MessageDto message, Dictionary<string, string> routes, string? defaultChannel, CancellationToken ct) =>
        WithRetryAsync($"message {message.Id} ({message.ConversationId})", attempt => RelayAsync(message, routes, defaultChannel, attempt, ct), ct);

    internal Task RelayReactionWithRetryAsync(ReactionDto reaction, long? seq, CancellationToken ct) =>
        WithRetryAsync($"reaction {reaction.Emoji} (message {reaction.MessageId})", attempt => RelayReactionAsync(reaction, seq, ct, attempt), ct);

    private async Task WithRetryAsync(string what, Func<RelayAttempt, Task> relay, CancellationToken ct)
    {
        var attempt = new RelayAttempt();
        var outages = 0;
        var reported = 0;
        var reportedSince = 0L;
        var failures = 0;
        while (true)
        {
            TimeSpan delay;
            try
            {
                await relay(attempt);
                return;
            }
            catch (SlackTransientException ex) when (ex.RateLimited && !ct.IsCancellationRequested)
            {
                delay = ex.RetryAfter ?? RateLimitFallback;
                logger.LogWarning("Slack rate limited while relaying {What}; retrying in {Delay}", what, delay);
            }
            catch (SlackTransientException ex) when (ex.Reported && !ct.IsCancellationRequested
                                                     && (reported < RetryDelays.Length || Stopwatch.GetElapsedTime(reportedSince) < SlackErrorPatience))
            {
                attempt.MaybePosted = true;
                if (reported == 0)
                    reportedSince = Stopwatch.GetTimestamp();
                delay = OutageDelay(reported++);
                logger.LogWarning(ex, "Slack failed while relaying {What} (attempt {Attempt}); retrying in {Delay}", what, reported, delay);
            }
            catch (Exception ex) when (IsOutage(ex) && !ct.IsCancellationRequested)
            {
                attempt.MaybePosted = true; // after a timeout or a broken response it may have been posted after all
                reported = 0; // everything is down, so it is not this message's content: count anew after the recovery
                delay = OutageDelay(outages++);
                logger.LogWarning(ex, "Slack is unavailable while relaying {What} (attempt {Attempt}); retrying in {Delay}", what, outages, delay);
            }
            catch (Exception ex) when (ex is not SlackTransientException && !ct.IsCancellationRequested && failures < RetryDelays.Length)
            {
                attempt.MaybePosted = true;
                delay = RetryDelays[failures++];
                logger.LogWarning(ex, "Relaying {What} failed; retrying in {Delay}", what, delay);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Relaying {What} still failed after {Attempts} retries; giving up", what, failures + reported + outages);
                return;
            }
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>
    /// Not this message's problem, and it will pass: no connection (<see cref="HttpRequestException"/>, a break while
    /// reading), a timeout, stopped by resilience (a timeout, an open circuit breaker), 5xx. Slack responding that it
    /// failed does not count (<see cref="SlackTransientException.Reported"/>).
    /// </summary>
    private static bool IsOutage(Exception ex) =>
        ex is HttpRequestException or IOException or OperationCanceledException or ExecutionRejectedException or SlackTransientException { Reported: false };

    /// <summary>
    /// How long to wait after failure number <paramref name="failures"/> (from 0): first as in
    /// <see cref="RetryDelays"/>, then doubling from the last one, up to <see cref="OutageMaxDelay"/>.
    /// </summary>
    internal TimeSpan OutageDelay(int failures)
    {
        if (failures < RetryDelays.Length)
            return RetryDelays[failures];
        var delay = RetryDelays.LastOrDefault(TimeSpan.FromSeconds(1)) * Math.Pow(2, Math.Min(failures - RetryDelays.Length + 1, 16));
        return delay < OutageMaxDelay ? delay : OutageMaxDelay;
    }

    /// <summary>
    /// What to remember between retries of the same event: retries have no limit, so what is done already must not be
    /// done again each time.
    /// </summary>
    internal sealed class RelayAttempt
    {
        /// <summary>
        /// When it was first tried: a retry that looks for the message that was posted after all only has to look from
        /// here on.
        /// </summary>
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        /// <summary>
        /// The last failure may have posted it after all (a timeout, a broken response): look in the channel before
        /// posting again.
        /// </summary>
        public bool MaybePosted { get; set; }

        /// <summary>
        /// On an edit, the old version is already in the thread: when the update in place keeps failing, do not leave
        /// another copy on every retry.
        /// </summary>
        public bool Archived { get; set; }
    }

    /// <summary>
    /// Someone added / removed a reaction in Teams: leaves a note in the Slack message's thread, "*who* reacted 👀" /
    /// "removed", and the bot adds the same Slack emoji to the message itself (so the channel shows that someone
    /// reacted), removing it when the last person does.
    /// A message that was never relayed (or is too old, with its link dropped) has no place for it, and is skipped.
    /// <paramref name="seq"/> is the gateway's event number: when the thread already has a note with it (sent again as
    /// the relay resumes after a restart), it is not posted again;
    /// adding / removing the native reaction is idempotent anyway, so that is done as usual.
    /// </summary>
    internal async Task RelayReactionAsync(ReactionDto reaction, long? seq, CancellationToken ct, RelayAttempt? attempt = null)
    {
        if (reaction.UserName is { } known)
            RememberSender(reaction.UserMri, known);
        if (links.Lookup(reaction.MessageId) is not { } target)
            return;

        if (attempt?.MaybePosted == true)
            _reactionNotes.Remove(ThreadKey(target.Channel, target.Ts)); // the note may have been posted after all: only reading the thread again tells
        var notes = seq is null ? null : await ReactionNotesAsync(target.Channel, target.Ts, ct);
        if (notes is null || !notes.Contains(seq.GetValueOrDefault()))
        {
            var who = reaction.UserName ?? SenderName(reaction.UserMri) ?? "Someone";
            var verb = reaction.Added ? "reacted" : "removed";
            // Only remembered once posted: one that was not is tried again the next time it is sent.
            if (await slack.PostReactionNoteAsync(target.Channel, target.Ts,
                    $"*{TeamsText.EscapeMrkdwn(who)}* {verb} {TeamsText.EscapeMrkdwn(TeamsEmoji.Glyph(reaction.Emoji))}", seq, ct))
                notes?.Add(seq.GetValueOrDefault());
        }

        // Different Teams reactions can map to the same Slack emoji (like and yes are both 👍): it is removed when one
        // of them drops to 0, which is acceptable.
        if (TeamsEmoji.SlackName(reaction.Emoji) is { } name && (reaction.Added || reaction.Count == 0)
            && (target.ByBot || !sends.IsStatusEmoji(name)))
        {
            try
            {
                await slack.ReactAsync(target.Channel, target.Ts, name, add: reaction.Added, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Mirroring Teams reaction {Emoji} to Slack failed", reaction.Emoji);
            }
        }
    }

    private async Task RelayAsync(MessageDto message, Dictionary<string, string> routes, string? defaultChannel, RelayAttempt attempt, CancellationToken ct)
    {
        RememberSender(message); // remember first: in a reply that quotes your own message, this one is then found already
        var channel = routes.GetValueOrDefault(message.ConversationId) ?? defaultChannel;
        if (channel is null)
            return; // no channel for it, and no default either

        var version = message.Version;

        // We relayed this one before → an edit / deletion: update in place, and keep the old version in the thread (no
        // "(edited)" is added; Slack marks it itself).
        if (links.Lookup(message.Id) is { } prior)
        {
            if (!IsNewer(message, prior.Version))
            {
                // Sent again (catching up after a break, for example), and Slack already shows this version: do not
                // keep a copy again.
                if (!prior.ByBot && sends.Pending(message.ClientMessageId) is { Confirmed: false } unconfirmed)
                    await TryConfirmAsync(unconfirmed, message, ct);
                return;
            }
            if (!prior.ByBot)
            {
                await RelayHumanSendEditAsync(message, prior, version, attempt, ct);
                return;
            }
            // What the bot relayed always has a version (a new post has message.Version, and loading back after a
            // restart only accepts metadata with one).
            var shown = prior.Version!.Value;
            if (!attempt.Archived && attempt.MaybePosted
                && await slack.ReadArchivedVersionAsync(prior.Channel, prior.Ts, message.Id, (await bot.RequireAsync(ct)).BotId, ct) >= shown)
                attempt.Archived = true;
            if (!attempt.Archived)
                await slack.PostArchiveAsync(prior.Channel, prior.Ts, $"{VersionLabel(message.Id, shown)}\n{prior.Text}", prior.Images, message.Id, shown, ct);
            attempt.Archived = true;
            var updated = message.Deleted
                ? new SlackContent("_(message deleted)_", []) // who said it and what it said are in the thread's copy above
                : await FormatAsync(message, prior.Channel, ct);
            if (await slack.UpdateMessageAsync(prior.Channel, prior.Ts, updated.Text, message.Id, version, updated.Images, ct, message.ConversationId,
                    await account.IsSelfAsync(message.From, ct)))
                links.Remember(message.Id, prior.Channel, prior.Ts, updated.Text, version, updated.Images, message.ConversationId);
            return;
        }

        // Sent from Slack (ADR 0012): one posted at the top level already stands for this Teams message, so it is not
        // posted again; one posted in a thread goes to the top level like any other message.
        if (await sends.MatchAsync(message, channel, ct) is { } sent)
        {
            if (!sent.InThread)
            {
                await sends.ConfirmAsync(sent, message.Id, message.ConversationId, ct);
                // The first thing to arrive after a restart may be an edit / deletion in Teams, not the original
                // message.
                if (links.Lookup(message.Id) is { ByBot: false } recovered && IsNewer(message, recovered.Version))
                    await RelayHumanSendEditAsync(message, recovered, version, attempt, ct);
                return;
            }
            await TryConfirmAsync(sent, message, ct);
        }

        if (string.IsNullOrEmpty(message.Content) && message.Attachments is not { Count: > 0 })
            return; // a new message with neither text nor attachments (purely a system event) is not relayed

        if (attempt.MaybePosted && await FindPostedAsync(channel, message.Id, attempt.StartedAt, ct) is { } posted)
        {
            links.Remember(message.Id, channel, posted.Ts, posted.Text, posted.Version, chat: posted.Chat);
            return;
        }

        var content = await FormatAsync(message, channel, ct);
        var ts = await slack.PostMessageAsync(channel, content.Text, message.Id, version, content.Images, ct, message.ConversationId,
            await account.IsSelfAsync(message.From, ct));
        if (ts is not null)
            links.Remember(message.Id, channel, ts, content.Text, version, content.Images, message.ConversationId); // remember the link, for later replies / edits
    }

    /// <summary>
    /// The message an earlier try posted after all: in the channel, after <paramref name="since"/>, with this Teams id
    /// in its metadata; null when there is none.
    /// </summary>
    private async Task<SlackClient.RelayedMessage?> FindPostedAsync(string channel, string teamsId, DateTimeOffset since, CancellationToken ct)
    {
        var oldest = (since - SendTracker.ClockSkew).ToUnixTimeSeconds();
        foreach (var relayed in await slack.ReadRelayedAsync(channel, oldest, (await bot.RequireAsync(ct)).BotId, ct, throwIfTransient: true))
            if (relayed.TeamsId == teamsId)
                return relayed;
        return null;
    }

    /// <summary>
    /// Switches to the sent emoji when the message is pushed back. A failure is only logged as a warning and does not
    /// hold up the events after it: that it was delivered is in memory already (the sending side will not mark it as
    /// failed), and if the emoji was not switched, pressing Send later finds out first that it was sent. When rate
    /// limited, the whole event is tried again after a wait.
    /// </summary>
    private async Task TryConfirmAsync(PendingSend send, MessageDto message, CancellationToken ct)
    {
        try
        {
            await sends.ConfirmAsync(send, message.Id, message.ConversationId, ct);
        }
        catch (Exception ex) when (ex is not SlackTransientException { RateLimited: true } && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Marking Slack message {Channel}/{Ts} as sent failed", send.Channel, send.Ts);
        }
    }

    /// <summary>
    /// A message a person posted at the top level in Slack and sent to Teams (ADR 0012) was edited in Teams: the bot
    /// cannot change a person's message, so the new version goes in its thread.
    /// When the link has no version (just sent, or found again by its emoji after a restart), or the last try may have
    /// posted it, first look at which version the thread has:
    /// after a restart the gateway sends earlier edits again, and they must not be posted again on every restart.
    /// When Slack looks like that already (synced from Slack, ADR 0013) it is not posted either. The version is only
    /// remembered once posted; one that was not is tried again the next time it is sent.
    /// </summary>
    private async Task RelayHumanSendEditAsync(MessageDto message, MessageLinks.SlackRef prior, long version, RelayAttempt attempt, CancellationToken ct)
    {
        var chat = prior.Chat ?? message.ConversationId;
        if ((prior.Version is null || attempt.MaybePosted)
            && await slack.ReadEditNoteVersionAsync(prior.Channel, prior.Ts, message.Id, (await bot.RequireAsync(ct)).BotId, ct) is { } noted && noted >= version)
        {
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, noted, prior.Images, chat, byBot: false);
            return;
        }
        if (await SlackAlreadyShowsAsync(message, prior, ct))
        {
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, version, prior.Images, chat, byBot: false);
            return;
        }
        var changed = message.Deleted ? new SlackContent("", []) : await FormatAsync(message, prior.Channel, ct);
        if (await slack.PostEditNoteAsync(prior.Channel, prior.Ts,
                message.Deleted ? "_Deleted in Teams_" : $"_Edited in Teams_\n{changed.Text}", changed.Images, message.Id, version, ct))
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, version, prior.Images, chat, byBot: false);
    }

    /// <summary>
    /// The message on Slack already looks like what Teams pushed back, so no note is needed: for a deletion, it is
    /// deleted on Slack too; for an edit, its text is the same once turned into the HTML that is sent.
    /// That is what an edit / deletion synced from Slack (ADR 0013) looks like when it is pushed back, also when it is
    /// sent again after the relay restarts (it does not rely on memory).
    /// Deleted on Slack but only edited in Teams gets no note either: there is no place under a deleted message, and
    /// its author deleted it.
    /// </summary>
    private async Task<bool> SlackAlreadyShowsAsync(MessageDto message, MessageLinks.SlackRef prior, CancellationToken ct)
    {
        var current = await slack.GetMessageAsync(prior.Channel, prior.Ts, null, ct);
        if (current is null or { Subtype: "tombstone" })
            return true;
        return !message.Deleted
               && SlackRichText.SameText(await sends.ToHtmlAsync(current, (await bot.RequireAsync(ct)).UserId, ct), message.Content);
    }

    /// <summary>
    /// When a relayed message comes again, whether there really is a new version (an edit / deletion) or it was just
    /// sent again.
    /// When the link has no version (sent from Slack, and the version Teams pushes back not seen yet, see
    /// <see cref="SendTracker"/>), only one marked as edited / deleted counts as new.
    /// </summary>
    public static bool IsNewer(MessageDto message, long? shownVersion) =>
        shownVersion is { } shown ? message.Version > shown : message.Edited || message.Deleted;

    /// <summary>
    /// The title of a version kept in the thread: whether it is the original or an edit, and when it was written, so
    /// that after several edits it is clear which is newer.
    /// The time uses Slack's <c>&lt;!date&gt;</c>, shown in the viewer's time zone, to the second (to tell apart edits
    /// within a minute).
    /// </summary>
    public static string VersionLabel(string messageId, long version)
    {
        var kind = version.ToString(CultureInfo.InvariantCulture) == messageId ? "Original" : "Edited";
        var fallback = DateTimeOffset.FromUnixTimeMilliseconds(version).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return $"_{kind}_ · <!date^{version / 1000}^{{date_short_pretty}} {{time_secs}}|{fallback}>";
    }

    /// <summary>
    /// Joins each channel, reads the last <paramref name="retentionHours"/> of its history, and fills the links back in
    /// from the metadata: Teams id → Slack message.
    /// </summary>
    internal async Task WarmupLinksAsync(Dictionary<string, string> routes, string? defaultChannel, int retentionHours, CancellationToken ct)
    {
        var channels = new HashSet<string>(routes.Values);
        if (!string.IsNullOrWhiteSpace(defaultChannel))
            channels.Add(defaultChannel);
        if (channels.Count == 0)
            return;

        var oldest = DateTimeOffset.UtcNow.AddHours(-retentionHours).ToUnixTimeSeconds();
        var botId = await BotIdForWarmupAsync(ct);
        foreach (var channel in channels)
        {
            try
            {
                await slack.JoinChannelAsync(channel, ct); // only members can read the history
                var recent = await slack.ReadRelayedAsync(channel, oldest, botId, ct);
                foreach (var m in recent)
                    links.Remember(m.TeamsId, channel, m.Ts, m.Text, m.Version, chat: m.Chat);
                // Nothing relayed recently: look further back for the newest one to resume from. Otherwise a restart
                // would begin from "now", and the events the gateway published while it was down would be missed.
                if (recent.Count == 0 && await slack.ReadNewestRelayedAsync(channel, botId, ct) is { } newest)
                    links.Remember(newest.TeamsId, channel, newest.Ts, newest.Text, newest.Version, chat: newest.Chat);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Loading message links from {Channel} failed (the app may lack the channels:history / channels:join scopes)", channel);
            }
        }
        logger.LogInformation("Loaded {Count} message links from Slack (last {Hours}h)", links.Count, retentionHours);
    }

    /// <summary>
    /// Loading back needs to know which bot this is: when that cannot be found for a moment, retry with a backoff.
    /// </summary>
    private async Task<string?> BotIdForWarmupAsync(CancellationToken ct)
    {
        for (var delay = RetryDelays.FirstOrDefault(TimeSpan.FromSeconds(1)); ; delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RateLimitFallback.Ticks)))
        {
            try
            {
                return (await bot.RequireAsync(ct)).BotId;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Slack auth.test failed; retrying in {Delay} before warmup", delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static string Header(MessageDto message) => $"{Name(message)}:";

    private static string Name(MessageDto message) =>
        $"*{TeamsText.EscapeMrkdwn(string.IsNullOrWhiteSpace(message.FromName) ? message.From ?? "unknown" : message.FromName)}*";

    private void RememberSender(MessageDto message)
    {
        if (message.From is { Length: > 0 } mri && !string.IsNullOrWhiteSpace(message.FromName))
            RememberSender(mri, message.FromName);
    }

    private void RememberSender(string mri, string name)
    {
        if (_senderNames.Count >= MaxSenderNames && !_senderNames.ContainsKey(mri))
            _senderNames.Clear(); // when full it is cleared completely: it does not keep growing in a long run, and only falls back to the name in the HTML for a while
        _senderNames[mri] = name;
    }

    private string? SenderName(string mri) => _senderNames.GetValueOrDefault(mri);

    private static string ThreadKey(string channel, string ts) => $"{channel}/{ts}";

    /// <summary>
    /// The numbers of the reaction notes already in a Slack message's thread; read from Slack the first time this
    /// thread comes up, from memory after that.
    /// </summary>
    private async Task<HashSet<long>> ReactionNotesAsync(string channel, string ts, CancellationToken ct)
    {
        var key = ThreadKey(channel, ts);
        if (_reactionNotes.TryGetValue(key, out var notes))
            return notes;
        if (_reactionNotes.Count >= MaxReactionThreads)
            _reactionNotes.Clear();
        notes = [.. await slack.ReadReactionSeqsAsync(channel, ts, (await bot.RequireAsync(ct)).BotId, ct)];
        _reactionNotes[key] = notes;
        return notes;
    }

    /// <summary>
    /// The SSE <c>id</c> (the gateway's event number); null when it is missing or cannot be read, and then reaction
    /// notes are not checked for duplicates.
    /// </summary>
    private static long? Seq(string? eventId) =>
        long.TryParse(eventId, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : null;

    /// <summary>
    /// The line with the sender + the body: the body always starts on a new line (so one line, several lines and
    /// replies all look alike); without a body (only images / attachments) there is just the sender.
    /// </summary>
    internal static string Compose(string header, string body) => body.Length > 0 ? $"{header}\n{body}" : header;

    private async Task<SlackContent> FormatAsync(MessageDto message, string channel, CancellationToken ct)
    {
        // A reply: for each quoted message we relayed, the first line gets a permalink to it (which Slack unfurls into
        // a native quote) instead of a blockquote;
        // one we did not relay is still shown as a blockquote. The link's label is the author's name, not a bare URL.
        var replyLinks = new List<string>();
        var linkedQuotes = new HashSet<string>();
        foreach (var quote in TeamsText.Quotes(message.Content))
        {
            if (links.Lookup(quote.Id) is { } slackRef
                && await slack.GetPermalinkAsync(slackRef.Channel, slackRef.Ts, ct) is { } permalink)
            {
                var author = (quote.AuthorMri is { } mri ? SenderName(mri) : null) ?? quote.Author ?? "message";
                replyLinks.Add($"<{permalink}|{TeamsText.EscapeMrkdwn(author)}>");
                linkedQuotes.Add(quote.Id);
            }
        }

        var body = TeamsText.ToSlack(message.Content, linkedQuotes, SenderName);
        // A reply's first line reads as a sentence, "*Bob* replied to Alice, Carol" (without a colon), with the content
        // on the next line.
        var header = replyLinks.Count == 0 ? Header(message) : $"{Name(message)} replied to {string.Join(", ", replyLinks)}";

        var text = Compose(header, body).TrimEnd();

        // Images (inline + those among the attachments) become image blocks; other attachments are listed as links.
        var attachments = message.Attachments ?? [];
        var imageAttachments = attachments.Where(TeamsText.IsImage).ToList();
        var imageUrls = TeamsText.ImageUrls(message.Content)
            .Concat(imageAttachments.Select(a => TeamsText.ImageUrl(a)!))
            .Distinct()
            .ToList();
        var files = attachments.Where(a => !TeamsText.IsImage(a)).ToList();

        var (images, failed) = await UploadImagesAsync(imageUrls, ct);
        var unreachable = imageAttachments.Where(a => string.IsNullOrEmpty(a.PreviewUrl) && failed.Contains(a.ShareUrl!)).ToList();
        files.AddRange(unreachable);
        if (files.Count > 0)
            text += $"\n{(files.Count == 1 ? "Attachment" : "Attachments")}: " + string.Join(", ", files.Select(FileLink));
        var lost = failed.Count - unreachable.Count;
        if (lost > 0)
            text += $"\n_({lost} image{(lost == 1 ? "" : "s")} could not be forwarded)_";
        return new SlackContent(text, images);
    }

    private static string FileLink(AttachmentDto file) =>
        file.ShareUrl is null ? TeamsText.EscapeMrkdwn(file.Name) : $"<{file.ShareUrl}|{TeamsText.EscapeMrkdwn(file.Name)}>";

    /// <summary>
    /// Fetches the images through the gateway and uploads them to Slack; returns the file ids and the URLs that did not
    /// make it (those past the limit included). The same image is not uploaded again (on an edit).
    /// </summary>
    private async Task<(IReadOnlyList<string> FileIds, IReadOnlyList<string> Failed)> UploadImagesAsync(IReadOnlyList<string> urls, CancellationToken ct)
    {
        var fileIds = new List<string>();
        var failed = urls.Skip(MaxImagesPerMessage).ToList();
        foreach (var url in urls.Take(MaxImagesPerMessage))
        {
            if (!_uploadedImages.TryGetValue(url, out var fileId))
            {
                fileId = await UploadImageAsync(url, ct);
                if (fileId is null)
                {
                    failed.Add(url);
                    continue;
                }
                if (_uploadedImages.Count >= MaxUploadedImages)
                    _uploadedImages.Clear();
                _uploadedImages[url] = fileId;
            }
            fileIds.Add(fileId);
        }
        return (fileIds, failed);
    }

    private async Task<string?> UploadImageAsync(string url, CancellationToken ct)
    {
        try
        {
            // The message has Teams' thumbnail, so try the original first; only when it cannot be fetched or Slack
            // cannot show its format (a webp original, for example) use the thumbnail.
            // A OneDrive share link is the original already, so it is fetched directly.
            var image = TeamsText.FullSizeImageUrl(url) is { } original ? await FetchImageAsync(original, ct) : null;
            image ??= await FetchImageAsync(url, ct);
            return image is { } found ? await slack.UploadFileAsync(found.Bytes, $"teams-image{found.Extension}", ct) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Relaying an image failed: {Url}", url);
            return null;
        }
    }

    /// <summary>
    /// Fetches an image through the gateway; null when it cannot be fetched, or is not in a format that Slack's image
    /// block can show.
    /// </summary>
    private async Task<(byte[] Bytes, string Extension)?> FetchImageAsync(string url, CancellationToken ct)
    {
        if (await media.GetAsync(url, ct) is not { } image)
            return null;
        if (ImageExtension(image.ContentType) is { } ext)
            return (image.Bytes, ext);
        logger.LogWarning("Image type {ContentType} can't be shown in a Slack image block: {Url}", image.ContentType, url);
        return null;
    }

    // slack_file in an image block only supports png / jpg / gif.
    private static string? ImageExtension(string contentType) => contentType switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        _ => null,
    };

    /// <summary>What to post on Slack: the text + the Slack file ids of the uploaded images.</summary>
    private readonly record struct SlackContent(string Text, IReadOnlyList<string> Images);
}
