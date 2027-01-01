using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TeamsGateway.SlackRelay.Slack;

/// <summary>
/// The Slack Web API: post a message / update in place / reply in a thread / get a permalink / join a channel / read
/// the history / upload an image.
/// A relayed message carries metadata (the Teams message id), from which a restart can rebuild the links out of Slack's
/// history; a reaction note carries the event number, so that one sent again is recognized as posted.
/// A message with images uses blocks: text sections + an image block per image (which refers to a Slack file uploaded
/// before).
/// </summary>
public sealed class SlackClient(HttpClient http, ILogger<SlackClient> logger)
{
    internal const string MetaEventType = "teams_relay";
    private const string ReactionEventType = "teams_reaction";
    private const string EditNoteEventType = "teams_edit_note";
    private const string ArchiveEventType = "teams_archive";
    private const int SectionMaxChars = 3000;

    // Slack may not have finished processing a file that was just uploaded, and then an image block that refers to it
    // returns invalid_blocks.
    internal TimeSpan[] FileNotReadyDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    // version: which Teams version is shown now (a timestamp in milliseconds: the original = the message id, an edit =
    // the time of the edit), so that after loading back on a restart, a version kept in the thread can still show its
    // time.
    private static SlackMetadata? Meta(string? teamsId, long? version, string? chat, bool fromSelf) =>
        teamsId is null ? null : new SlackMetadata(MetaEventType, new SlackRelayPayload(teamsId, version, Chat: chat, FromSelf: fromSelf ? true : null));

    /// <summary>
    /// Posts a message (<paramref name="teamsId"/> / <paramref name="version"/> / <paramref name="chat"/> /
    /// <paramref name="fromSelf"/> go into the metadata, and <paramref name="images"/> are the ids of uploaded Slack
    /// files); returns the ts it was posted as, or null on failure.
    /// </summary>
    public async Task<string?> PostMessageAsync(
        string channel, string text, string? teamsId, long? version, IReadOnlyList<string> images, CancellationToken ct, string? chat = null, bool fromSelf = false)
    {
        var result = await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, Metadata: Meta(teamsId, version, chat, fromSelf)), ct);
        return result?.Ts;
    }

    /// <summary>
    /// Updates a message in place (for edits; Slack adds "edited" itself). Returns whether it was updated.
    /// </summary>
    public async Task<bool> UpdateMessageAsync(
        string channel, string ts, string text, string teamsId, long? version, IReadOnlyList<string> images, CancellationToken ct, string? chat = null, bool fromSelf = false) =>
        await SendAsync("chat.update", channel, text, images, clearBlocks: true,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, Ts: ts, Metadata: Meta(teamsId, version, chat, fromSelf)), ct) is not null;

    /// <summary>
    /// Before an edit, keeps the old version in the message's thread, with the Teams id and the old version's number:
    /// when a timeout is retried, <see cref="ReadArchivedVersionAsync"/> recognizes that it is there already.
    /// Returns whether it was posted.
    /// </summary>
    public async Task<bool> PostArchiveAsync(string channel, string threadTs, string text, IReadOnlyList<string> images, string teamsId, long version, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: new SlackMetadata(ArchiveEventType, new SlackRelayPayload(teamsId, version))), ct) is not null;

    /// <summary>
    /// Leaves a reaction note in a message's thread, with the gateway's event number <paramref name="seq"/> (see
    /// <see cref="ReadReactionSeqsAsync"/>); returns whether it was posted.
    /// </summary>
    public async Task<bool> PostReactionNoteAsync(string channel, string threadTs, string text, long? seq, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, [], clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: seq is null ? null : new SlackMetadata(ReactionEventType, new SlackRelayPayload(null, null, seq))), ct) is not null;

    /// <summary>
    /// Uploads an image without sharing it to any channel (it stays private), and returns the file id for an image
    /// block's <c>slack_file</c>; null on failure.
    /// Three steps: <c>files.getUploadURLExternal</c> → POST the file's content → <c>files.completeUploadExternal</c>.
    /// Needs <c>files:write</c>.
    /// </summary>
    public async Task<string?> UploadFileAsync(byte[] bytes, string filename, CancellationToken ct)
    {
        using var ticketResp = await http.PostAsync("files.getUploadURLExternal", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["filename"] = filename,
            ["length"] = bytes.Length.ToString(CultureInfo.InvariantCulture),
        }), ct);
        var ticket = await ReadAsync(ticketResp, "files.getUploadURLExternal", SlackJsonContext.Default.UploadTicketResponse, ct);
        if (ticket is not { Ok: true, UploadUrl: { } uploadUrl, FileId: { } fileId })
        {
            logger.LogWarning("Slack files.getUploadURLExternal failed: {Error}{Hint}",
                ticket?.Error ?? ((int)ticketResp.StatusCode).ToString(CultureInfo.InvariantCulture),
                ticket?.Error == "missing_scope" ? " (add the files:write scope to the Slack app and reinstall it)" : "");
            return null;
        }

        using (var uploadResp = await http.PostAsync(uploadUrl, new ByteArrayContent(bytes), ct))
        {
            if (!uploadResp.IsSuccessStatusCode)
            {
                logger.LogWarning("Uploading image content to Slack failed with HTTP {Status}", (int)uploadResp.StatusCode);
                return null;
            }
        }

        var files = JsonSerializer.Serialize([new UploadedFile(fileId, filename)], SlackJsonContext.Default.UploadedFileArray);
        using var doneResp = await http.PostAsync("files.completeUploadExternal",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["files"] = files }), ct);
        var done = await ReadAsync(doneResp, "files.completeUploadExternal", SlackJsonContext.Default.PostResponse, ct);
        if (done is { Ok: true })
            return fileId;
        logger.LogWarning("Slack files.completeUploadExternal failed: {Error}", done?.Error ?? ((int)doneResp.StatusCode).ToString(CultureInfo.InvariantCulture));
        return null;
    }

    /// <summary>
    /// A message's permalink (Slack unfurls it into a native quote inside a message); null when there is none to be
    /// had, an exception when Slack is down.
    /// </summary>
    public async Task<string?> GetPermalinkAsync(string channel, string ts, CancellationToken ct)
    {
        var url = $"chat.getPermalink?channel={Uri.EscapeDataString(channel)}&message_ts={Uri.EscapeDataString(ts)}";
        using var resp = await http.GetAsync(url, ct);
        var result = await ReadAsync(resp, "chat.getPermalink", SlackJsonContext.Default.PermalinkResponse, ct);
        return result is { Ok: true } ? result.Permalink : null;
    }

    /// <summary>
    /// The bot adds / removes a native emoji on a message (needs <c>reactions:write</c>). Added already / not there
    /// anyway counts as success;
    /// false = Slack does not know this emoji name (<c>invalid_name</c>). Any other failure throws (rate limiting and
    /// Slack's own errors a <see cref="SlackTransientException"/>): preventing duplicates when sending relies on the
    /// status emoji, so it must not fail silently.
    /// Callers for which it is only for show swallow it themselves: mirroring Teams reactions, and the custom sent
    /// emoji.
    /// </summary>
    public async Task<bool> ReactAsync(string channel, string ts, string name, bool add, CancellationToken ct)
    {
        var method = add ? "reactions.add" : "reactions.remove";
        using var resp = await http.PostAsJsonAsync(method, new ReactionRequest(channel, ts, name), SlackJsonContext.Default.ReactionRequest, ct);
        var result = await ReadAsync(resp, method, SlackJsonContext.Default.PostResponse, ct);
        if (result is { Error: "invalid_name" })
            return false;
        if (result is { Ok: true } or { Error: "already_reacted" or "no_reaction" })
            return true;
        var error = result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
        logger.LogWarning("Slack {Method} failed (channel={Channel}, name={Name}): {Error}{Hint}", method, channel, name,
            error, result?.Error == "missing_scope" ? " (add reactions:write to the Slack app and reinstall it)" : "");
        ThrowIfTransient(resp, method, error);
        throw new InvalidOperationException($"Slack {method} failed: {error}");
    }

    // ---- For sending from Slack to Teams (ADR 0012) ----

    /// <summary>
    /// Who the bot itself is (<c>auth.test</c>, see <see cref="SlackBotIdentity"/>). Throws when it cannot be found.
    /// Uses GET: it only reads, and resilience only retries passing errors by itself for GET.
    /// </summary>
    public async Task<BotIdentity> GetBotIdentityAsync(CancellationToken ct)
    {
        using var resp = await http.GetAsync("auth.test", ct);
        var result = await ReadAsync(resp, "auth.test", SlackJsonContext.Default.AuthTestResponse, ct);
        if (result is { Ok: true, UserId: { } id })
            return new BotIdentity(id, result.BotId);
        var error = result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
        ThrowIfTransient(resp, "auth.test", error);
        throw new InvalidOperationException($"Slack auth.test failed: {error}");
    }

    /// <summary>
    /// A message only <paramref name="user"/> can see (<c>chat.postEphemeral</c>); in a thread it needs
    /// <paramref name="threadTs"/>.
    /// </summary>
    internal async Task<bool> PostEphemeralAsync(string channel, string user, string text, IReadOnlyList<SlackBlock>? blocks, string? threadTs, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync("chat.postEphemeral", new EphemeralRequest(channel, user, text, blocks, threadTs),
            SlackJsonContext.Default.EphemeralRequest, ct);
        var result = await ReadAsync(resp, "chat.postEphemeral", SlackJsonContext.Default.PostResponse, ct);
        if (result is { Ok: true })
            return true;
        logger.LogWarning("Slack chat.postEphemeral failed (channel={Channel}): {Error}", channel,
            result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture));
        return false;
    }

    /// <summary>
    /// Changes or deletes the ephemeral message through the button event's <c>response_url</c> (the only way to change
    /// an ephemeral one).
    /// </summary>
    internal async Task RespondAsync(string responseUrl, ResponseUrlRequest body, CancellationToken ct)
    {
        if (!IsSlackUrl(responseUrl))
        {
            logger.LogWarning("Ignoring a response_url outside slack.com: {Url}", responseUrl);
            return;
        }
        using var resp = await http.PostAsJsonAsync(responseUrl, body, SlackJsonContext.Default.ResponseUrlRequest, ct);
        if (!resp.IsSuccessStatusCode)
            logger.LogWarning("Slack response_url returned HTTP {Status}", (int)resp.StatusCode);
    }

    internal static bool IsSlackUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host == "slack.com" || uri.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads one message in a channel; a reply in a thread needs <paramref name="threadTs"/> (history does not have
    /// what is in threads).
    /// Null when the message (or the thread) is not there; any other failure to read throws.
    /// </summary>
    internal async Task<HistoryMessage?> GetMessageAsync(string channel, string ts, string? threadTs, CancellationToken ct)
    {
        var range = $"oldest={Uri.EscapeDataString(ts)}&latest={Uri.EscapeDataString(ts)}&inclusive=true";
        var (method, query) = threadTs is null || threadTs == ts
            ? ("conversations.history", range)
            : ("conversations.replies", $"ts={Uri.EscapeDataString(threadTs)}&{range}");
        await foreach (var m in ReadPagesAsync(method, channel, query, OnReadError.Throw, ct, pages: 1))
            if (m.Ts == ts)
                return m;
        return null;
    }

    /// <summary>
    /// A message with its reactions (<c>reactions.get</c>, needs <c>reactions:read</c>); null when it is not there or
    /// not permitted, and a <see cref="SlackTransientException"/> when it cannot be read for a moment: if that counted
    /// as "not there", a message sent from Slack would be taken for a new Teams message and posted again.
    /// </summary>
    internal async Task<HistoryMessage?> GetReactionsAsync(string channel, string ts, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"reactions.get?channel={Uri.EscapeDataString(channel)}&timestamp={Uri.EscapeDataString(ts)}&full=true", ct);
        var result = await ReadAsync(resp, "reactions.get", SlackJsonContext.Default.ReactionsResponse, ct);
        if (result is { Ok: true, Message: { } message })
            return message;
        ThrowIfTransient(resp, "reactions.get", result?.Error);
        if (result?.Error is not "message_not_found")
            logger.LogWarning("Slack reactions.get failed (channel={Channel}): {Error}{Hint}", channel,
                result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                result?.Error == "missing_scope" ? " (add reactions:read to the Slack app and reinstall it)" : "");
        return null;
    }

    /// <summary>
    /// A Slack user's display name (<c>users.info</c>, needs <c>users:read</c>); null when it cannot be found, an
    /// exception when Slack is down.
    /// </summary>
    public async Task<string?> GetUserNameAsync(string user, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"users.info?user={Uri.EscapeDataString(user)}", ct);
        var result = await ReadAsync(resp, "users.info", SlackJsonContext.Default.UserInfoResponse, ct);
        if (result is { Ok: true, User: { } u })
            return new[] { u.Profile?.DisplayName, u.Profile?.RealName, u.RealName, u.Name }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        logger.LogWarning("Slack users.info failed (user={User}): {Error}", user,
            result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture));
        return null;
    }

    /// <summary>
    /// The URL of the Socket Mode connection (<c>apps.connections.open</c>, which takes the app-level token, not the
    /// bot token). Null on failure, an exception when Slack is down.
    /// </summary>
    public async Task<Uri?> OpenSocketAsync(string appToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "apps.connections.open");
        req.Headers.Authorization = new("Bearer", appToken);
        using var resp = await http.SendAsync(req, ct);
        var result = await ReadAsync(resp, "apps.connections.open", SlackJsonContext.Default.ConnectionsOpenResponse, ct);
        if (result is { Ok: true, Url: { } url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri;
        logger.LogWarning("Slack apps.connections.open failed: {Error}{Hint}",
            result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
            result?.Error is "invalid_auth" or "not_allowed_token_type" ? " (Relay:Slack:AppToken must be an app-level xapp- token with connections:write)" : "");
        return null;
    }

    /// <summary>
    /// A channel's name (without <c>#</c>); needs <c>channels:read</c> (<c>groups:read</c> for a private channel). Null
    /// when it cannot be found, an exception when Slack is down.
    /// </summary>
    public async Task<string?> GetChannelNameAsync(string channel, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"conversations.info?channel={Uri.EscapeDataString(channel)}", ct);
        var result = await ReadAsync(resp, "conversations.info", SlackJsonContext.Default.ChannelInfoResponse, ct);
        if (result is { Ok: true, Channel.Name: { } name })
            return name;
        logger.LogWarning("Slack conversations.info failed (channel={Channel}): {Error}{Hint}", channel,
            result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
            result?.Error == "missing_scope" ? " (add the channels:read scope to the Slack app and reinstall it; private channels need groups:read)" : "");
        return null;
    }

    /// <summary>
    /// The bot joins a channel (only then can it read the history; <c>channels:join</c> for public ones). Being in it
    /// already is ok too.
    /// </summary>
    public async Task JoinChannelAsync(string channel, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync("conversations.join", new JoinRequest(channel), SlackJsonContext.Default.JoinRequest, ct);
        string? error;
        try
        {
            var result = await ReadAsync(resp, "conversations.join", SlackJsonContext.Default.PostResponse, ct);
            error = result is { Ok: true } ? null : result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
        catch (SlackTransientException ex)
        {
            error = ex.Error; // most likely it joined long ago: this join failed, but still read the history
        }
        if (error is not null)
            logger.LogWarning("Slack conversations.join failed (channel={Channel}): {Error}", channel, error);
    }

    /// <summary>
    /// Whether <paramref name="botId"/> posted this message. Everything below that reads metadata only accepts our own
    /// bot's: the history is read with <c>include_all_metadata</c>, so metadata in the same format from another app in
    /// the channel (such as another bot for local development) is read too. A null <paramref name="botId"/> (who we are
    /// is unknown) makes no distinction.
    /// </summary>
    internal static bool IsFrom(HistoryMessage m, string? botId) => botId is null || m.BotId == botId;

    /// <summary>
    /// Reads a channel's history and picks the messages we relayed (with metadata): (Teams id, ts, current text,
    /// version, chat). Pages back to <paramref name="oldestUnixSeconds"/>.
    /// When it fails halfway, it returns what it has read; callers that rely on "there is none" pass
    /// <paramref name="throwIfTransient"/>.
    /// </summary>
    public async Task<IReadOnlyList<RelayedMessage>> ReadRelayedAsync(
        string channel, long oldestUnixSeconds, string? botId, CancellationToken ct, bool throwIfTransient = false)
    {
        var found = new List<RelayedMessage>();
        await foreach (var m in ReadPagesAsync("conversations.history", channel, $"oldest={oldestUnixSeconds}",
                           throwIfTransient ? OnReadError.ThrowIfTransient : OnReadError.Stop, ct))
            if (AsRelayed(m, botId) is { } relayed)
                found.Add(relayed);
        return found;
    }

    /// <summary>
    /// The newest message we relayed in a channel, looking back without a time limit (20 pages at most); null when
    /// there is none.
    /// </summary>
    public async Task<RelayedMessage?> ReadNewestRelayedAsync(string channel, string? botId, CancellationToken ct)
    {
        await foreach (var m in ReadPagesAsync("conversations.history", channel, "", OnReadError.Stop, ct))
            if (AsRelayed(m, botId) is { } relayed)
                return relayed;
        return null;
    }

    /// <summary>
    /// Only what our own bot relayed, with the Teams id / version / chat all in its metadata, counts; with a field
    /// missing (relayed by a very early relay) it does not.
    /// </summary>
    private static RelayedMessage? AsRelayed(HistoryMessage m, string? botId) =>
        IsFrom(m, botId) && m is { Ts: { } ts, Metadata: { EventType: MetaEventType, EventPayload: { TeamsId: { } tid, Version: { } version, Chat: { } chat } } }
            ? new RelayedMessage(tid, ts, m.Text ?? "", version, chat)
            : null;

    /// <summary>
    /// The event numbers of the reaction notes already in a message's thread (in the metadata of
    /// <see cref="PostReactionNoteAsync"/>); throws when it cannot be read for a moment, and is empty when it is not
    /// permitted or the like.
    /// </summary>
    public async Task<IReadOnlyCollection<long>> ReadReactionSeqsAsync(string channel, string threadTs, string? botId, CancellationToken ct)
    {
        var seqs = new HashSet<long>();
        await foreach (var m in ReadPagesAsync("conversations.replies", channel, $"ts={Uri.EscapeDataString(threadTs)}", OnReadError.ThrowIfTransient, ct))
            if (IsFrom(m, botId) && m.Metadata?.EventType == ReactionEventType && m.Metadata.EventPayload?.Seq is { } seq)
                seqs.Add(seq);
        return seqs;
    }

    /// <summary>
    /// Posts Teams' new version in the thread of a message a person sent from Slack (ADR 0012) ("Edited / Deleted in
    /// Teams"), with the Teams id and the version:
    /// when the gateway sends the same edit again after a restart, <see cref="ReadEditNoteVersionAsync"/> recognizes
    /// that it is posted. Returns whether it was posted.
    /// </summary>
    public async Task<bool> PostEditNoteAsync(string channel, string threadTs, string text, IReadOnlyList<string> images, string teamsId, long? version, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: new SlackMetadata(EditNoteEventType, new SlackRelayPayload(teamsId, version))), ct) is not null;

    /// <summary>
    /// The newest version among the new Teams versions already posted in the thread (from
    /// <see cref="PostEditNoteAsync"/>); null when there is none.
    /// </summary>
    public Task<long?> ReadEditNoteVersionAsync(string channel, string threadTs, string teamsId, string? botId, CancellationToken ct) =>
        ReadNoteVersionAsync(EditNoteEventType, channel, threadTs, teamsId, botId, ct);

    /// <summary>
    /// The newest version among the old ones already kept in the thread (from <see cref="PostArchiveAsync"/>); null
    /// when there is none.
    /// </summary>
    public Task<long?> ReadArchivedVersionAsync(string channel, string threadTs, string teamsId, string? botId, CancellationToken ct) =>
        ReadNoteVersionAsync(ArchiveEventType, channel, threadTs, teamsId, botId, ct);

    private async Task<long?> ReadNoteVersionAsync(string eventType, string channel, string threadTs, string teamsId, string? botId, CancellationToken ct)
    {
        long? newest = null;
        await foreach (var m in ReadPagesAsync("conversations.replies", channel, $"ts={Uri.EscapeDataString(threadTs)}", OnReadError.ThrowIfTransient, ct))
            if (IsFrom(m, botId) && m.Metadata is { EventPayload: { Version: { } version } payload } metadata && metadata.EventType == eventType && payload.TeamsId == teamsId
                && version > (newest ?? long.MinValue))
                newest = version;
        return newest;
    }

    /// <summary>
    /// What to do when paging fails halfway: taking "could not be read" for "not there" would post twice, so every
    /// caller has to choose.
    /// </summary>
    private enum OnReadError
    {
        /// <summary>Stop where it got to, and use what there is (loading back at startup).</summary>
        Stop,

        /// <summary>
        /// Throw for what will pass; what a retry cannot read either, such as no permission, is the same as
        /// <see cref="Stop"/>: not being able to check is no reason not to post.
        /// </summary>
        ThrowIfTransient,

        /// <summary>Always throw; only when the message (the thread) is not there does it count as none.</summary>
        Throw,
    }

    /// <summary>
    /// The paging shared by <c>conversations.history</c> / <c>conversations.replies</c> (with metadata).
    /// </summary>
    private async IAsyncEnumerable<HistoryMessage> ReadPagesAsync(
        string method, string channel, string query, OnReadError onError, [EnumeratorCancellation] CancellationToken ct, int pages = 20)
    {
        string? cursor = null;
        for (var page = 0; page < pages; page++) // a limit, as protection
        {
            var url = $"{method}?channel={Uri.EscapeDataString(channel)}{(query.Length > 0 ? "&" + query : "")}&limit=200&include_all_metadata=true"
                      + (string.IsNullOrEmpty(cursor) ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var resp = await http.GetAsync(url, ct);
            HistoryResponse? body;
            try
            {
                body = await ReadAsync(resp, method, SlackJsonContext.Default.HistoryResponse, ct);
                ThrowIfTransient(resp, method, body?.Error);
            }
            catch (SlackTransientException ex) when (onError == OnReadError.Stop)
            {
                body = new HistoryResponse(false, null, null, ex.Error);
            }
            if (body is not { Ok: true })
            {
                var error = body?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
                logger.LogWarning("Slack {Method} failed (channel={Channel}): {Error}", method, channel, error);
                if (onError == OnReadError.Throw && error is not ("thread_not_found" or "message_not_found"))
                    throw new InvalidOperationException($"Slack {method} failed: {error}");
                yield break;
            }
            foreach (var m in body.Messages ?? [])
                yield return m;
            cursor = body.ResponseMetadata?.NextCursor;
            if (string.IsNullOrEmpty(cursor))
                yield break;
        }
    }

    /// <summary>
    /// Splits the text into mrkdwn sections (3000 characters each at most) + an image block per image that refers to a
    /// Slack file.
    /// </summary>
    internal static IReadOnlyList<SlackBlock> ImageBlocks(string text, IReadOnlyList<string> fileIds)
    {
        var blocks = new List<SlackBlock>();
        for (var i = 0; i < text.Length; i += SectionMaxChars)
            blocks.Add(SlackBlock.Section(text.Substring(i, Math.Min(SectionMaxChars, text.Length - i))));
        blocks.AddRange(fileIds.Select(SlackBlock.Image));
        return blocks;
    }

    // Slack's passing errors (https://docs.slack.dev/apis/web-api/#errors): a retry will help, so this does not mean
    // that the message cannot be sent.
    private static readonly HashSet<string> TransientErrors = ["ratelimited", "internal_error", "fatal_error", SlackTransientException.ServiceUnavailable, "request_timeout"];

    private static void ThrowIfTransient(HttpResponseMessage resp, string method, string? error)
    {
        if (error is not null && TransientErrors.Contains(error))
            throw new SlackTransientException(method, error, resp.Headers.RetryAfter?.Delta);
    }

    /// <summary>
    /// Reads a Web API response; every call has to go through here. The status code first: rate limiting and 5xx often
    /// come from the proxy in front of Slack, and the body need not be JSON.
    /// Failing at parsing it would be taken for an error that no retry helps with, and the message would be given up.
    /// </summary>
    private static async Task<T?> ReadAsync<T>(HttpResponseMessage resp, string method, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ThrowIfTransient(resp, method,
            resp.StatusCode == HttpStatusCode.TooManyRequests ? "ratelimited"
            : (int)resp.StatusCode >= 500 ? SlackTransientException.ServiceUnavailable
            : null);
        return await resp.Content.ReadFromJsonAsync(type, ct);
    }

    /// <summary>
    /// Sends a message: with images it has blocks (text sections + image blocks), without them just text.
    /// For images that were just uploaded Slack may return invalid_blocks, so it waits and retries; when that keeps
    /// failing it drops the images, adds a note to the text and sends plain text, so that at least the content gets
    /// there.
    /// Rate limiting and Slack's own errors throw a <see cref="SlackTransientException"/> for the caller to retry; for
    /// any other error (no such channel, no permission…) a retry is no use, so it logs an error and returns null.
    /// </summary>
    private async Task<PostResponse?> SendAsync(
        string method, string channel, string text, IReadOnlyList<string> images, bool clearBlocks,
        Func<string, IReadOnlyList<SlackBlock>?, SlackMessageRequest> body, CancellationToken ct)
    {
        var withImages = images.Count > 0;
        for (var attempt = 0; ; attempt++)
        {
            IReadOnlyList<SlackBlock>? blocks = withImages ? ImageBlocks(text, images) : clearBlocks ? [] : null;
            using var resp = await http.PostAsJsonAsync(method, body(text, blocks), SlackJsonContext.Default.SlackMessageRequest, ct);
            var result = await ReadAsync(resp, method, SlackJsonContext.Default.PostResponse, ct);
            ThrowIfTransient(resp, method, result?.Error);
            if (withImages && result is { Ok: false, Error: "invalid_blocks" })
            {
                if (attempt < FileNotReadyDelays.Length)
                {
                    await Task.Delay(FileNotReadyDelays[attempt], ct);
                    continue;
                }
                logger.LogWarning("Slack {Method} with images kept returning invalid_blocks (channel={Channel}); sending text only", method, channel);
                withImages = false;
                text += $"\n_({images.Count} image{(images.Count == 1 ? "" : "s")} could not be displayed)_";
                continue;
            }
            if (result is { Ok: true })
                return result;
            logger.LogError("Slack {Method} failed (channel={Channel}): {Error}", method, channel, result?.Error ?? ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture));
            return null;
        }
    }

    public readonly record struct RelayedMessage(string TeamsId, string Ts, string Text, long Version, string Chat);
}

/// <summary>
/// Slack returned a passing error (rate limiting, or an error of its own), and a retry will help.
/// <see cref="RetryAfter"/> is how long Slack asks us to wait (when it says so).
/// </summary>
public sealed class SlackTransientException(string method, string error, TimeSpan? retryAfter)
    : Exception($"Slack {method} failed: {error}")
{
    public string Error => error;

    public TimeSpan? RetryAfter => retryAfter;

    public bool RateLimited => error == "ratelimited";

    internal const string ServiceUnavailable = "service_unavailable";

    /// <summary>
    /// Slack received it and failed while handling it (<c>internal_error</c> and the like), not a complete outage: this
    /// message's content may be the cause.
    /// </summary>
    public bool Reported => !RateLimited && error != ServiceUnavailable;
}
