using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// The REST client of personal Teams' chatsvc (list chats, read messages, send, edit / delete your own). See
/// spike/FINDINGS.md, "Reading", "Sending", "Editing and deleting your own messages".
/// The token comes from <see cref="SkypeTokenProvider"/>; a 401 forces a new one, then it retries.
/// </summary>
public sealed class ChatsvcClient(HttpClient http, SkypeTokenProvider tokens, ILogger<ChatsvcClient> logger)
{
    private const string View = "msnp24Equivalent|supportsMessageProperties|supportsExtendedHistory";

    public async Task<IReadOnlyList<ConversationDto>> GetConversationsAsync(CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"conversations?view={View}&pageSize=500"), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return ParseConversations(doc.RootElement);
    }

    public static IReadOnlyList<ConversationDto> ParseConversations(JsonElement root)
    {
        if (!root.TryGetProperty("conversations", out var convs))
            return [];

        var result = new List<ConversationDto>();
        foreach (var c in convs.EnumerateArray())
        {
            var id = c.GetProperty("id").GetString();
            if (id is null)
                continue;
            var tp = c.TryGetProperty("threadProperties", out var p) ? p : default;
            var topic = GetString(tp, "topic");
            result.Add(new ConversationDto(
                id,
                topic is null ? null : WebUtility.HtmlDecode(topic),
                GetString(tp, "productThreadType"),
                ParseTime(GetString(Child(c, "lastMessage"), "composetime"))));
        }
        return result;
    }

    /// <summary>
    /// A thread id (19:...) is used as it is; anything else is matched against the group names (see
    /// <see cref="MatchByName"/>). No match, or more than one, throws.
    /// <paramref name="allowed"/> is which chats the caller can touch: only those are matched, so the candidates in the
    /// error message do not reveal other groups' names.
    /// </summary>
    public async Task<string> ResolveChatAsync(string spec, Func<string, bool> allowed, CancellationToken ct = default)
    {
        if (IsThreadId(spec))
            return allowed(spec) ? spec : throw new InvalidOperationException($"No access to chat {spec}");
        var hits = MatchByName((await GetConversationsAsync(ct)).Where(c => allowed(c.Id)).ToList(), spec);
        return hits.Count switch
        {
            1 => hits[0].Id,
            0 => throw new InvalidOperationException($"No chat named '{spec}'"),
            _ => throw new InvalidOperationException(Ambiguous(spec, hits)),
        };
    }

    /// <summary>
    /// What to say when a group name matches more than one: lists the candidates, so that the caller gives the full
    /// name or the id.
    /// </summary>
    public static string Ambiguous(string spec, IReadOnlyList<ConversationDto> hits) =>
        $"'{spec}' matches {hits.Count} chats: {string.Join(", ", hits.Take(10).Select(h => $"{h.Topic} ({h.Id})"))}; give a fuller name or the thread id";

    /// <summary>
    /// Teams message ids and clientmessageids are both strings of digits (19 at most, which fits in a long).
    /// </summary>
    public static bool IsMessageId(string id) => id.Length is > 0 and <= 19 && id.All(char.IsAsciiDigit);

    public static bool IsThreadId(string spec) =>
        spec.StartsWith("19:", StringComparison.Ordinal) || spec.Contains("@thread", StringComparison.Ordinal);

    /// <summary>
    /// Matches a group name against the topics, case-insensitive, in this order: equal → prefix → contains. Returns
    /// every match of the first level that has any.
    /// Callers only accept exactly one: a sent message cannot be taken back, so "dev" must not silently pick
    /// "devops-alerts".
    /// </summary>
    public static IReadOnlyList<ConversationDto> MatchByName(IReadOnlyList<ConversationDto> chats, string spec)
    {
        var low = spec.Trim().ToLowerInvariant();
        Func<string, bool>[] rules = [t => t == low, t => t.StartsWith(low, StringComparison.Ordinal), t => t.Contains(low, StringComparison.Ordinal)];
        foreach (var rule in rules)
        {
            var hits = chats.Where(c => c.Topic is { } topic && rule(topic.Trim().ToLowerInvariant())).ToList();
            if (hits.Count > 0)
                return hits;
        }
        return [];
    }

    /// <summary>A message with its original JSON (to store).</summary>
    public readonly record struct RawMessage(MessageDto Dto, string Raw);

    /// <param name="cursor">The previous page's <c>NextCursor</c>; one from outside has to pass
    /// <see cref="IsValidCursor"/> first.</param>
    public async Task<MessagePage> GetMessagesAsync(string threadId, int pageSize, string? cursor, CancellationToken ct = default)
    {
        if (cursor is not null && !IsValidCursor(threadId, cursor))
            throw new ArgumentException("cursor is not a paging cursor for this chat", nameof(cursor));
        var (items, next) = await FetchPageAsync(threadId, pageSize, cursor, ct);
        return new MessagePage(items.Select(i => i.Dto).ToList(), next);
    }

    // No backwardLink with a host other than the base has been captured; to be safe, Teams' / Skype's message hosts are
    // accepted too (the skypetoken goes to those anyway).
    private static readonly string[] CursorHostSuffixes = [".teams.microsoft.com", ".skype.com"];

    /// <summary>
    /// The paging cursor is the backwardLink chatsvc returns (an absolute URL), and it is requested as it is, with the
    /// skypetoken.
    /// So only URLs of this chat's messages endpoint on a Teams / Skype host are accepted. Otherwise anyone with an API
    /// key could have the gateway send the token to their own host, or use it to reach the internal network.
    /// </summary>
    public bool IsValidCursor(string threadId, string cursor) => IsCursorFor(http.BaseAddress!.Host, threadId, cursor);

    internal static bool IsCursorFor(string baseHost, string threadId, string cursor) =>
        Uri.TryCreate(cursor, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && (uri.Host.Equals(baseHost, StringComparison.OrdinalIgnoreCase)
            || CursorHostSuffixes.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
        && Uri.UnescapeDataString(uri.AbsolutePath).EndsWith($"/users/ME/conversations/{threadId}/messages", StringComparison.Ordinal);

    /// <summary>
    /// Pages back through the history until the messages are older than <paramref name="cutoff"/> or there are no more
    /// (or <paramref name="maxMessages"/> is reached). For backfill.
    /// </summary>
    public async Task<IReadOnlyList<RawMessage>> GetHistoryAsync(string threadId, DateTimeOffset cutoff, int maxMessages, CancellationToken ct = default, int pageSize = 200)
    {
        var result = new List<RawMessage>();
        string? cursor = null;
        pages: for (var page = 0; page < 40 && result.Count < maxMessages; page++)
        {
            var (items, next) = await FetchPageAsync(threadId, pageSize, cursor, ct);
            if (items.Count == 0)
                break;
            foreach (var item in items)
            {
                if (item.Dto.Time is { } t && t < cutoff)
                    break pages;
                if (MessageTypes.IsSupported(item.Dto.Type))
                    result.Add(item);
            }
            if (next is null)
                break;
            cursor = next;
        }
        return result;
    }

    private const int WindowPageSize = 200;
    private const int MaxWindowPages = 40;

    /// <summary>
    /// Reads the newest limit text messages in [since, until) (for MCP). See <see cref="MessageWindowCollector"/> for
    /// when it stops.
    /// </summary>
    public async Task<MessageWindow> GetWindowAsync(string threadId, DateTimeOffset? since, DateTimeOffset? until, int limit, CancellationToken ct = default)
    {
        var collector = new MessageWindowCollector(since, until, limit);
        string? cursor = null;
        for (var page = 0; page < MaxWindowPages; page++)
        {
            var (items, next) = await FetchPageAsync(threadId, WindowPageSize, cursor, ct);
            var done = collector.Add(items.Select(i => i.Dto).ToList());
            if (next is null || items.Count == 0)
                return collector.Build(reachedTop: true);
            if (done)
                return collector.Build(reachedTop: false);
            cursor = next;
        }
        return collector.Build(reachedTop: false);
    }

    /// <summary>
    /// Finds one message (for MCP to look at images). A message's id is the time it was sent (Unix milliseconds), so
    /// once the versions are older than it, it is not there.
    /// </summary>
    public async Task<MessageDto?> FindMessageAsync(string threadId, string messageId, CancellationToken ct = default)
    {
        if (!long.TryParse(messageId, NumberStyles.None, CultureInfo.InvariantCulture, out var composedAt))
            return null;
        string? cursor = null;
        for (var page = 0; page < MaxWindowPages; page++)
        {
            var (items, next) = await FetchPageAsync(threadId, WindowPageSize, cursor, ct);
            foreach (var item in items)
                if (item.Dto.Id == messageId)
                    return item.Dto;
            if (next is null || items.Count == 0 || items.Any(i => i.Dto.Version > 0 && i.Dto.Version < composedAt - 60_000))
                return null;
            cursor = next;
        }
        return null;
    }

    private async Task<(List<RawMessage> Items, string? Next)> FetchPageAsync(string threadId, int pageSize, string? cursor, CancellationToken ct)
    {
        var url = cursor ?? $"conversations/{Uri.EscapeDataString(threadId)}/messages?view={View}&pageSize={pageSize}&startTime=0";
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));

        var items = new List<RawMessage>();
        if (doc.RootElement.TryGetProperty("messages", out var arr))
        {
            foreach (var m in arr.EnumerateArray())
            {
                var parsed = ParseMessage(m, threadId);
                if (parsed is not null)
                    items.Add(new RawMessage(parsed, m.GetRawText()));
            }
        }
        var next = doc.RootElement.TryGetProperty("_metadata", out var meta) ? GetString(meta, "backwardLink") : null;
        return (items, next);
    }

    public Task<SendMessageResult> SendMessageAsync(string threadId, string text, string displayName, CancellationToken ct = default) =>
        SendMessageAsync(threadId, new OutgoingMessage(text), displayName, ct);

    public async Task<SendMessageResult> SendMessageAsync(string threadId, OutgoingMessage message, string displayName, CancellationToken ct = default)
    {
        var clientMessageId = message.ClientMessageId
                              ?? Random.Shared.NextInt64(1_000_000_000_000_000_000, long.MaxValue).ToString(CultureInfo.InvariantCulture);
        var body = SendBody(message, clientMessageId, displayName);
        using var resp = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"conversations/{Uri.EscapeDataString(threadId)}/messages")
            {
                Content = JsonContent.Create(body, TeamsJsonContext.Default.ChatsvcSendRequest),
            },
            ct);
        return new SendMessageResult(clientMessageId, SentMessageId(await resp.Content.ReadAsStringAsync(ct), resp.Headers.Location));
    }

    /// <summary>
    /// Edits a message the linked account sent, replacing all of it; if it was a quoted reply, the quote has to be
    /// given again (<see cref="OutgoingMessage.Quote"/>).
    /// The new version is not returned; the edit is pushed back as usual. Deleted → <see cref="ChatsvcException"/> 403
    /// <c>MessageAlreadyDeleted</c>; no such message → 404.
    /// </summary>
    public async Task EditMessageAsync(string threadId, string messageId, OutgoingMessage message, string displayName, CancellationToken ct = default)
    {
        var body = SendBody(message, clientMessageId: null, displayName);
        using var _ = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"conversations/{Uri.EscapeDataString(threadId)}/messages/{Uri.EscapeDataString(messageId)}")
            {
                Content = JsonContent.Create(body, TeamsJsonContext.Default.ChatsvcSendRequest),
            },
            ct);
    }

    /// <summary>
    /// Deletes a message the linked account sent. Deleting it again succeeds too; no such message →
    /// <see cref="ChatsvcException"/> 404.
    /// </summary>
    public async Task DeleteMessageAsync(string threadId, string messageId, CancellationToken ct = default)
    {
        using var _ = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"conversations/{Uri.EscapeDataString(threadId)}/messages/{Uri.EscapeDataString(messageId)}"),
            ct);
    }

    internal static ChatsvcSendRequest SendBody(OutgoingMessage message, string? clientMessageId, string displayName)
    {
        if (message.Quote is not { } quote)
            return new(message.Content, message.Html ? "RichText/Html" : "Text", "text", clientMessageId, displayName);

        // A quote can only be in HTML, so plain text is turned into paragraphs first.
        var html = message.Html ? message.Content : TextToHtml(message.Content);
        var id = long.Parse(quote.Id, NumberStyles.None, CultureInfo.InvariantCulture);
        var refs = JsonSerializer.Serialize([new QuotedMessageRef(quote.Id, quote.SenderMri, id)], TeamsJsonContext.Default.QuotedMessageRefArray);
        return new(QuoteBlock(quote) + html, "RichText/Html", "text", clientMessageId, displayName, new ChatsvcSendProperties(refs));
    }

    /// <summary>
    /// Teams' Reply blockquote. The server rewrites the author and the preview from <c>qtdMsgs</c>; what is given here
    /// only matters when it does not.
    /// </summary>
    internal static string QuoteBlock(QuotedMessage quote) =>
        $"<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"{quote.Id}\">"
        + $"<strong itemprop=\"mri\" itemid=\"{HtmlEscape(quote.SenderMri)}\">{HtmlEscape(quote.SenderName ?? "")}</strong>"
        + $"<span itemprop=\"time\" itemid=\"{quote.Id}\"></span>"
        + $"<p itemprop=\"preview\">{HtmlEscape(quote.Preview)}</p></blockquote>";

    internal static string TextToHtml(string text) => $"<p>{HtmlEscape(text).ReplaceLineEndings("<br>")}</p>";

    // Not WebUtility.HtmlEncode: it turns emoji (and U+00A0–U+00FF) into numeric entities.
    private static string HtmlEscape(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>
    /// The new message's Teams id: the body of the 201 is <c>{"OriginalArrivalTime": id}</c>, and <c>Location</c> ends
    /// with it too. Null when neither has it.
    /// </summary>
    internal static string? SentMessageId(string body, Uri? location)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (GetInt64(doc.RootElement, "OriginalArrivalTime") is > 0 and var id)
                return id.ToString(CultureInfo.InvariantCulture);
        }
        catch (JsonException)
        {
            // No body, or not JSON: look at Location.
        }
        var last = location?.OriginalString.TrimEnd('/').Split('/')[^1];
        return last is { Length: > 0 } && last.All(char.IsAsciiDigit) ? last : null;
    }

    /// <summary>
    /// The static message parser, shared with Trouter's push events. An edit shows in properties.edittime, a deletion
    /// in properties.deletetime (numbers in practice, now and then a string). version cannot tell an edit: any change
    /// to the message (someone reacting, for example) raises it.
    /// </summary>
    public static MessageDto? ParseMessage(JsonElement m, string conversationId)
    {
        var id = GetString(m, "id");
        if (id is null)
            return null;
        var version = GetInt64(m, "version");
        var props = Child(m, "properties");
        var edited = HasValue(props, "edittime");
        var deleted = HasValue(props, "deletetime");
        return new MessageDto(
            id,
            conversationId,
            Mri(GetString(m, "from")),
            GetString(m, "imdisplayname"),
            GetString(m, "messagetype"),
            GetString(m, "content"),
            GetInt64(m, "sequenceId"),
            ParseTime(GetString(m, "composetime")) ?? DateTimeOffset.UtcNow,
            version == 0 && long.TryParse(id, out var v) ? v : version,
            edited,
            deleted,
            ParseAttachments(props),
            GetString(m, "clientmessageid"));
    }

    /// <summary>
    /// Takes the attachments from the stored original JSON (the database only has the content's columns; attachments
    /// stay in RawJson).
    /// </summary>
    public static IReadOnlyList<AttachmentDto>? ParseAttachments(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return ParseAttachments(Child(doc.RootElement, "properties"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>properties.emotions</c> → reaction code → (MRI of who reacted → when). chatsvc gives an array, <c>[{key,
    /// users: [{mri, time}]}]</c>; JSON in a string is accepted too (as for files). Reactions nobody has are left out.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> ParseReactions(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var emotions = Child(Child(doc.RootElement, "properties"), "emotions");
            if (emotions.ValueKind != JsonValueKind.String)
                return ParseEmotionArray(emotions);
            using var inner = JsonDocument.Parse(emotions.GetString() ?? "[]");
            return ParseEmotionArray(inner.RootElement);
        }
        catch (JsonException)
        {
            return new Dictionary<string, IReadOnlyDictionary<string, DateTimeOffset>>();
        }
    }

    private static Dictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> ParseEmotionArray(JsonElement emotions)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, DateTimeOffset>>();
        if (emotions.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var emotion in emotions.EnumerateArray())
        {
            if (GetString(emotion, "key") is not { } key || Child(emotion, "users") is not { ValueKind: JsonValueKind.Array } users)
                continue;
            var byUser = new Dictionary<string, DateTimeOffset>();
            foreach (var user in users.EnumerateArray())
                if (GetString(user, "mri") is { } mri)
                    byUser[mri] = DateTimeOffset.FromUnixTimeMilliseconds(GetInt64(user, "time"));
            if (byUser.Count > 0)
                result[key] = byUser;
        }
        return result;
    }

    /// <summary>
    /// <c>properties.files</c> → attachments. chatsvc gives a JSON array in a string; a plain array is accepted too.
    /// </summary>
    private static IReadOnlyList<AttachmentDto>? ParseAttachments(JsonElement props)
    {
        var files = Child(props, "files");
        if (files.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var doc = JsonDocument.Parse(files.GetString() ?? "[]");
                return ParseFileArray(doc.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return ParseFileArray(files);
    }

    private static IReadOnlyList<AttachmentDto>? ParseFileArray(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Array)
            return null;
        var result = new List<AttachmentDto>();
        foreach (var f in files.EnumerateArray())
        {
            if ((GetString(f, "fileName") ?? GetString(f, "title")) is not { } name)
                continue;
            result.Add(new AttachmentDto(
                name,
                GetString(f, "fileType") ?? GetString(f, "type"),
                NullIfEmpty(GetString(Child(f, "filePreview"), "previewUrl")),
                NullIfEmpty(GetString(Child(f, "fileInfo"), "shareUrl"))));
        }
        return result.Count > 0 ? result : null;
    }

    // When an image is only on OneDrive and the media service has no preview, Teams gives an empty previewUrl.
    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct)
    {
        var token = await tokens.GetAsync(ct);
        var resp = await http.SendAsync(Apply(make(), token.Token), ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            logger.LogInformation("chatsvc returned 401; refreshing the token and retrying");
            resp.Dispose();
            token = await tokens.RefreshAsync(token.Token, ct);
            resp = await http.SendAsync(Apply(make(), token.Token), ct);
        }
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();
            throw new ChatsvcException(resp.StatusCode, ChatsvcException.SubCodeOf(body), $"chatsvc {(int)resp.StatusCode}: {(body.Length > 300 ? body[..300] : body)}");
        }
        return resp;
    }

    private static HttpRequestMessage Apply(HttpRequestMessage req, string token)
    {
        req.Headers.TryAddWithoutValidation("x-skypetoken", token);
        req.Headers.TryAddWithoutValidation("authentication", $"skypetoken={token}");
        req.Headers.TryAddWithoutValidation("x-ms-client-type", "cdlworker");
        req.Headers.TryAddWithoutValidation("x-ms-client-version", TeamsAuthConstants.ChatsvcClientVersion);
        req.Headers.TryAddWithoutValidation("x-ms-user-type", "real-user");
        req.Headers.TryAddWithoutValidation("ms-ic3-product", "tfl");
        req.Headers.TryAddWithoutValidation("ms-ic3-additional-product", "Sfl");
        req.Headers.TryAddWithoutValidation("accept", "application/json");
        return req;
    }

    private static JsonElement Child(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var c) ? c : default;

    private static string? GetString(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Whether the field is there and not null (a number or a string both count).</summary>
    private static bool HasValue(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static long GetInt64(JsonElement e, string name)
    {
        // A number both when read from chatsvc and when pushed by Trouter, but now and then a string, so both are
        // accepted.
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var n) => n,
            JsonValueKind.String when long.TryParse(v.GetString(), out var n) => n,
            _ => 0,
        };
    }

    private static string? Mri(string? from) => from?.Split('/').LastOrDefault();

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
}

/// <summary>
/// A message to send. When <paramref name="Html"/> is true, <paramref name="Content"/> is HTML (sent as
/// <c>RichText/Html</c>); a null <paramref name="ClientMessageId"/> gets a random one.
/// </summary>
public sealed record OutgoingMessage(string Content, bool Html = false, string? ClientMessageId = null, QuotedMessage? Quote = null);

/// <summary>
/// What a quoted reply quotes: the Teams message id (digits), the author's MRI and name, and a plain text preview.
/// </summary>
public sealed record QuotedMessage(string Id, string SenderMri, string? SenderName, string Preview);

/// <summary>
/// chatsvc returned something other than 2xx. <see cref="SubCode"/> is the detail in the error body (such as
/// <c>MessageNotFound</c> or <c>MessageAlreadyDeleted</c>), hidden in the JSON string of the <c>message</c> field; null
/// when it cannot be read.
/// </summary>
public sealed class ChatsvcException(HttpStatusCode status, string? subCode, string message) : InvalidOperationException(message)
{
    public HttpStatusCode Status { get; } = status;

    public string? SubCode { get; } = subCode;

    internal static string? SubCodeOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String)
                return null;
            using var inner = JsonDocument.Parse(message.GetString()!);
            return inner.RootElement.ValueKind == JsonValueKind.Object && inner.RootElement.TryGetProperty("subCode", out var sub)
                   && sub.ValueKind == JsonValueKind.String
                ? sub.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
