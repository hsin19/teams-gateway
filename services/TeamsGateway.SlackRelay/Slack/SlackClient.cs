using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TeamsGateway.SlackRelay.Slack;

/// <summary>
/// Slack Web API：發訊息 / 原地更新 / thread 回覆 / 取 permalink / 加入頻道 / 讀歷史 / 上傳圖片。
/// 轉過去的訊息會夾一個 metadata（Teams 訊息 id），讓重啟時能從 Slack 歷史重建對應；表情留言夾事件序號，重送時認得出貼過了。
/// 有圖的訊息改用 blocks：文字 section + 每張圖一個 image block（引用先上傳好的 Slack 檔案）。
/// </summary>
public sealed class SlackClient(HttpClient http, ILogger<SlackClient> logger)
{
    internal const string MetaEventType = "teams_relay";
    private const string ReactionEventType = "teams_reaction";
    private const string EditNoteEventType = "teams_edit_note";
    private const string ArchiveEventType = "teams_archive";
    private const int SectionMaxChars = 3000;

    // 剛上傳的檔 Slack 可能還沒處理完，這時引用它的 image block 會回 invalid_blocks
    internal TimeSpan[] FileNotReadyDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    // version：目前顯示的是 Teams 哪一版（毫秒時間戳，原文 = 訊息 id、編輯後 = 編輯時間），重啟回補後留證才標得出時間
    private static SlackMetadata? Meta(string? teamsId, long? version, string? chat, bool fromSelf) =>
        teamsId is null ? null : new SlackMetadata(MetaEventType, new SlackRelayPayload(teamsId, version, Chat: chat, FromSelf: fromSelf ? true : null));

    /// <summary>
    /// 發訊息（<paramref name="teamsId"/> / <paramref name="version"/> / <paramref name="chat"/> / <paramref name="fromSelf"/> 夾進 metadata、
    /// <paramref name="images"/> 是已上傳的 Slack file id）；回傳貼成的 ts，失敗 null。
    /// </summary>
    public async Task<string?> PostMessageAsync(
        string channel, string text, string? teamsId, long? version, IReadOnlyList<string> images, CancellationToken ct, string? chat = null, bool fromSelf = false)
    {
        var result = await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, Metadata: Meta(teamsId, version, chat, fromSelf)), ct);
        return result?.Ts;
    }

    /// <summary>原地更新一則訊息（編輯用；Slack 自帶 "edited"）。回傳有沒有更新成。</summary>
    public async Task<bool> UpdateMessageAsync(
        string channel, string ts, string text, string teamsId, long? version, IReadOnlyList<string> images, CancellationToken ct, string? chat = null, bool fromSelf = false) =>
        await SendAsync("chat.update", channel, text, images, clearBlocks: true,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, Ts: ts, Metadata: Meta(teamsId, version, chat, fromSelf)), ct) is not null;

    /// <summary>
    /// 編輯前把舊版留在那則的 thread，夾著 Teams id 與舊版的版本：逾時重試時 <see cref="ReadArchivedVersionAsync"/> 認得出貼過了。
    /// 回傳有沒有貼成。
    /// </summary>
    public async Task<bool> PostArchiveAsync(string channel, string threadTs, string text, IReadOnlyList<string> images, string teamsId, long version, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: new SlackMetadata(ArchiveEventType, new SlackRelayPayload(teamsId, version))), ct) is not null;

    /// <summary>在某則訊息的 thread 底下留表情留言，夾著 gateway 的事件序號 <paramref name="seq"/>（見 <see cref="ReadReactionSeqsAsync"/>）；回傳有沒有貼成。</summary>
    public async Task<bool> PostReactionNoteAsync(string channel, string threadTs, string text, long? seq, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, [], clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: seq is null ? null : new SlackMetadata(ReactionEventType, new SlackRelayPayload(null, null, seq))), ct) is not null;

    /// <summary>
    /// 上傳一張圖但不分享到任何頻道（留 private），回傳 file id 給 image block 的 <c>slack_file</c> 引用；失敗 null。
    /// 三步：<c>files.getUploadURLExternal</c> → POST 檔案內容 → <c>files.completeUploadExternal</c>。需要 <c>files:write</c>。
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

    /// <summary>某則訊息的 permalink（貼進訊息裡 Slack 會 unfurl 成原生引用）；取不到回 null，Slack 不通丟例外。</summary>
    public async Task<string?> GetPermalinkAsync(string channel, string ts, CancellationToken ct)
    {
        var url = $"chat.getPermalink?channel={Uri.EscapeDataString(channel)}&message_ts={Uri.EscapeDataString(ts)}";
        using var resp = await http.GetAsync(url, ct);
        var result = await ReadAsync(resp, "chat.getPermalink", SlackJsonContext.Default.PermalinkResponse, ct);
        return result is { Ok: true } ? result.Permalink : null;
    }

    /// <summary>
    /// bot 在某則訊息按 / 收回一個原生表情（需要 <c>reactions:write</c>）。已經按過 / 本來就沒按當成成功；
    /// 回傳 false = Slack 不認得這個表情名稱（<c>invalid_name</c>）。其他失敗都丟例外（限流、Slack 自己出錯是
    /// <see cref="SlackTransientException"/>）：發話的狀態表情是防重送的依據，不能默默失敗。
    /// 只是顯示的呼叫端自己吞掉：鏡像 Teams 表情、自訂的已送出顯示表情。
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

    // ---- Slack → Teams 發話（ADR 0012）用到的 ----

    /// <summary>
    /// bot 自己是誰（<c>auth.test</c>，見 <see cref="SlackBotIdentity"/>）。查不到丟例外。
    /// 用 GET：唯讀，resilience 對 GET 才會自動重試一時的錯誤。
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

    /// <summary>只有 <paramref name="user"/> 看得到的訊息（<c>chat.postEphemeral</c>）；在 thread 裡要帶 <paramref name="threadTs"/>。</summary>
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
    /// 經按鈕事件的 <c>response_url</c> 改掉或刪掉那則 ephemeral（ephemeral 只能這樣改）。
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
    /// 讀頻道裡的一則訊息，thread 裡的回覆要給 <paramref name="threadTs"/>（history 讀不到 thread 裡的）。
    /// 那則不在（或 thread 不在）回 null；其他讀不到的情況丟例外。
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
    /// 一則訊息連同上面的表情（<c>reactions.get</c>，需要 <c>reactions:read</c>）；那則不在、沒權限回 null，
    /// 一時讀不到丟 <see cref="SlackTransientException"/>：當成沒有的話，從 Slack 發出去的那則會被當成 Teams 的新訊息再貼一次。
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

    /// <summary>Slack 使用者的顯示名稱（<c>users.info</c>，需要 <c>users:read</c>）；查不到回 null，Slack 不通丟例外。</summary>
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

    /// <summary>Socket Mode 的連線網址（<c>apps.connections.open</c>，要用 app-level token，不是 bot token）。失敗回 null，Slack 不通丟例外。</summary>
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

    /// <summary>頻道名稱（不含 <c>#</c>）；需要 <c>channels:read</c>（private 頻道 <c>groups:read</c>），查不到回 null，Slack 不通丟例外。</summary>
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

    /// <summary>bot 加入頻道（才讀得到歷史；public 頻道用 <c>channels:join</c>）。已在裡面也回 ok。</summary>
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
            error = ex.Error; // 多半早就在裡面了：這次沒加成，歷史照讀
        }
        if (error is not null)
            logger.LogWarning("Slack conversations.join failed (channel={Channel}): {Error}", channel, error);
    }

    /// <summary>
    /// 這則是不是 <paramref name="botId"/> 貼的。下面讀 metadata 的都只認自己的 bot：讀歷史帶了 <c>include_all_metadata</c>，
    /// 同一個頻道裡別的 app（例如本機開發用的另一個 bot）夾的同格式 metadata 也會讀到。<paramref name="botId"/> 是 null（查不到自己是誰）就不分。
    /// </summary>
    internal static bool IsFrom(HistoryMessage m, string? botId) => botId is null || m.BotId == botId;

    /// <summary>
    /// 讀頻道歷史，撈出我們轉過（帶 metadata）的訊息：(Teams id, ts, 當前文字, 版本, 對話)。往回翻到 <paramref name="oldestUnixSeconds"/>。
    /// 讀到一半失敗時回已經讀到的；要拿「沒有」當依據的呼叫端給 <paramref name="throwIfTransient"/>。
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

    /// <summary>頻道裡最新一則我們轉過的訊息，不限時間往回找（最多 20 頁）；一則都沒有回 null。</summary>
    public async Task<RelayedMessage?> ReadNewestRelayedAsync(string channel, string? botId, CancellationToken ct)
    {
        await foreach (var m in ReadPagesAsync("conversations.history", channel, "", OnReadError.Stop, ct))
            if (AsRelayed(m, botId) is { } relayed)
                return relayed;
        return null;
    }

    /// <summary>自己 bot 轉的、metadata 帶齊 Teams id / 版本 / 對話的才算；缺欄位的（很早期的 relay 轉的）不認。</summary>
    private static RelayedMessage? AsRelayed(HistoryMessage m, string? botId) =>
        IsFrom(m, botId) && m is { Ts: { } ts, Metadata: { EventType: MetaEventType, EventPayload: { TeamsId: { } tid, Version: { } version, Chat: { } chat } } }
            ? new RelayedMessage(tid, ts, m.Text ?? "", version, chat)
            : null;

    /// <summary>某則訊息 thread 裡已經貼過的表情留言的事件序號（<see cref="PostReactionNoteAsync"/> 夾的 metadata）；一時讀不到丟例外，沒權限之類就是空的。</summary>
    public async Task<IReadOnlyCollection<long>> ReadReactionSeqsAsync(string channel, string threadTs, string? botId, CancellationToken ct)
    {
        var seqs = new HashSet<long>();
        await foreach (var m in ReadPagesAsync("conversations.replies", channel, $"ts={Uri.EscapeDataString(threadTs)}", OnReadError.ThrowIfTransient, ct))
            if (IsFrom(m, botId) && m.Metadata?.EventType == ReactionEventType && m.Metadata.EventPayload?.Seq is { } seq)
                seqs.Add(seq);
        return seqs;
    }

    /// <summary>
    /// 在人從 Slack 發的那則（ADR 0012）的 thread 貼 Teams 上的新版（「Edited / Deleted in Teams」），夾著 Teams id 與版本：
    /// 重啟後 gateway 重送同一個編輯時，<see cref="ReadEditNoteVersionAsync"/> 認得出貼過了。回傳有沒有貼成。
    /// </summary>
    public async Task<bool> PostEditNoteAsync(string channel, string threadTs, string text, IReadOnlyList<string> images, string teamsId, long? version, CancellationToken ct) =>
        await SendAsync("chat.postMessage", channel, text, images, clearBlocks: false,
            (t, blocks) => new SlackMessageRequest(channel, t, blocks, ThreadTs: threadTs,
                Metadata: new SlackMetadata(EditNoteEventType, new SlackRelayPayload(teamsId, version))), ct) is not null;

    /// <summary>那則 thread 裡已經貼過的 Teams 新版裡最新的版本（<see cref="PostEditNoteAsync"/> 夾的）；沒貼過回 null。</summary>
    public Task<long?> ReadEditNoteVersionAsync(string channel, string threadTs, string teamsId, string? botId, CancellationToken ct) =>
        ReadNoteVersionAsync(EditNoteEventType, channel, threadTs, teamsId, botId, ct);

    /// <summary>那則 thread 裡已經留證的舊版裡最新的版本（<see cref="PostArchiveAsync"/> 夾的）；沒有回 null。</summary>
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

    /// <summary>翻頁讀到一半失敗時怎麼辦：把「讀不到」當成「沒有」會重複貼，所以每個呼叫端都要選。</summary>
    private enum OnReadError
    {
        /// <summary>停在已讀到的地方：有多少用多少（啟動時的回補）。</summary>
        Stop,

        /// <summary>等一下就會好的丟例外；沒權限之類重試也讀不到的，跟 <see cref="Stop"/> 一樣：不能因為查不了就不貼。</summary>
        ThrowIfTransient,

        /// <summary>都丟例外，只有那則（那串 thread）不在才算沒有。</summary>
        Throw,
    }

    /// <summary><c>conversations.history</c> / <c>conversations.replies</c> 共用的翻頁（帶 metadata）。</summary>
    private async IAsyncEnumerable<HistoryMessage> ReadPagesAsync(
        string method, string channel, string query, OnReadError onError, [EnumeratorCancellation] CancellationToken ct, int pages = 20)
    {
        string? cursor = null;
        for (var page = 0; page < pages; page++) // 上限保護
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

    /// <summary>文字切成 mrkdwn section（每塊上限 3000 字）+ 每張圖一個引用 Slack 檔案的 image block。</summary>
    internal static IReadOnlyList<SlackBlock> ImageBlocks(string text, IReadOnlyList<string> fileIds)
    {
        var blocks = new List<SlackBlock>();
        for (var i = 0; i < text.Length; i += SectionMaxChars)
            blocks.Add(SlackBlock.Section(text.Substring(i, Math.Min(SectionMaxChars, text.Length - i))));
        blocks.AddRange(fileIds.Select(SlackBlock.Image));
        return blocks;
    }

    // Slack 那邊暫時性的錯誤（https://docs.slack.dev/apis/web-api/#errors）：重試會好，不能當成這則送不出去
    private static readonly HashSet<string> TransientErrors = ["ratelimited", "internal_error", "fatal_error", SlackTransientException.ServiceUnavailable, "request_timeout"];

    private static void ThrowIfTransient(HttpResponseMessage resp, string method, string? error)
    {
        if (error is not null && TransientErrors.Contains(error))
            throw new SlackTransientException(method, error, resp.Headers.RetryAfter?.Delta);
    }

    /// <summary>
    /// 讀 Web API 的回應，每個呼叫都要經過這裡。先看狀態碼：限流、5xx 常是 Slack 前面的 proxy 回的，body 不一定是 JSON，
    /// 死在解析上會被當成重試也沒用的錯誤，那則訊息就放棄了。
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
    /// 送一則訊息：有圖就帶 blocks（文字 section + image block），沒圖只帶 text。
    /// 圖剛上傳完 Slack 可能回 invalid_blocks，等一下重試；一直不行就拿掉圖、文字補註記改送純文字，至少內容送得到。
    /// 限流、Slack 自己出錯丟 <see cref="SlackTransientException"/> 讓呼叫端重試；其他錯誤（頻道不存在、沒權限…）重試也沒用，記 error 回 null。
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

/// <summary>Slack 回了暫時性的錯誤（限流、Slack 自己出錯），重試會好。<see cref="RetryAfter"/> 是 Slack 要我們等多久（有給的話）。</summary>
public sealed class SlackTransientException(string method, string error, TimeSpan? retryAfter)
    : Exception($"Slack {method} failed: {error}")
{
    public string Error => error;

    public TimeSpan? RetryAfter => retryAfter;

    public bool RateLimited => error == "ratelimited";

    internal const string ServiceUnavailable = "service_unavailable";

    /// <summary>Slack 收到、處理時出錯（<c>internal_error</c> 之類），不是整個不通：可能是這一則的內容造成的。</summary>
    public bool Reported => !RateLimited && error != ServiceUnavailable;
}
