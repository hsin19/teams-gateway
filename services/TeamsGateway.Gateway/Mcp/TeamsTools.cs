using System.ComponentModel;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Polly;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Mcp;

/// <summary>
/// 把 gateway 的能力開成 MCP tool。讀 / 發就是 function，沒有需要 LLM 介入的流程，所以用 MCP 而不是 skill。
/// 輸出是給 LLM 讀的 log 式純文字（<see cref="McpText"/>）。`chat` 參數接 thread id（19:...）或群名，gateway 端自己解析。
/// SDK 只把 <see cref="McpException"/> 的訊息傳給 client，其他例外只剩一句通用錯誤，所以找不到群、群名對到多個的候選、
/// chatsvc 的錯誤都要轉成它，agent 才看得到、才能自己修正。
/// </summary>
[McpServerToolType]
public sealed class TeamsTools
{
    private const int DefaultLimit = 50;
    private const int DefaultChatLimit = 30;
    private const int DefaultSearchLimit = 30;
    // 一則（一個對話）一行大約幾十 token；壓在 client 對單次 tool 輸出的限制（Claude Code 預設 25k token）以下
    private const int MaxLimit = 200;
    private const int MaxImages = 10;
    // Claude 單張圖片的上限
    private const long MaxImageBytes = 5 * 1024 * 1024;
    private const int MaxTextFiles = 5;
    // 一次呼叫所有文字檔加起來：跟 MaxLimit 一樣壓在 client 對單次 tool 輸出的限制以下（中文大約一字一 token）
    internal const int MaxTextChars = 20_000;

    private static readonly HashSet<string> TextFileTypes = new(
        ["txt", "md", "csv", "tsv", "log", "json", "jsonl", "xml", "yaml", "yml", "toml", "ini", "conf", "env", "sql", "html", "htm", "css", "js", "ts", "py", "cs", "java", "go", "rs", "rb", "php", "sh", "ps1", "bat", "diff", "patch"],
        StringComparer.OrdinalIgnoreCase);

    private const string ChatHelp = "Thread id (19:…) or group name";
    private const string TimezoneHelp =
        "Timezone for the times shown, and for since/until given without an offset, as a UTC offset like +08:00. Default: the server setting";

    [McpServerTool(Name = "list_chats", ReadOnly = true), Description(
        "List Teams chats (groups and 1:1), most recent activity first, one per line: `<thread id> | <topic> | last <time>`. Each response lists at most `limit` chats; if more were left out, pass the offset from the last line (`# more: offset=...`) to continue. Pass the thread id as `chat` to the other tools.")]
    public static async Task<string> ListChats(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        IOptions<GatewayOptions> options,
        [Description("Keyword to filter topics by, case-insensitive (optional)")] string? query = null,
        [Description("Max chats, 1-200 (default 30); the most recently active ones are kept")] int limit = DefaultChatLimit,
        [Description("Number of chats to skip; pass the offset from `# more:` to continue (default 0)")] int offset = 0,
        [Description(TimezoneHelp)] string? timezone = null,
        CancellationToken ct = default)
    {
        var zone = McpText.ParseZone(timezone ?? options.Value.McpTimeZone);
        var access = ChatAccess.Of(user);
        IReadOnlyList<ConversationDto> chats = [.. (await CallTeams(() => chatsvc.GetConversationsAsync(ct))).Where(c => access.Allows(c.Id))];
        if (!string.IsNullOrWhiteSpace(query))
            chats = chats.Where(c => c.Topic?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true).ToList();
        return McpText.Chats(chats, zone, Math.Clamp(limit, 1, MaxLimit), Math.Max(0, offset));
    }

    [McpServerTool(Name = "read_messages", ReadOnly = true), Description("""
        Read a Teams chat as a log, oldest first, one message per line: `<time> <sender>[ (edited)]: <text>`. Continuation lines of a multi-line message are indented.
        Markers: `[re <author>: "<quote>"]` reply quote, `@name` mention, `[image #<id>]` / `[N images #<id>]` and `[file: <name> #<id>]` (open them with get_attachments), `(deleted)`.
        Returns the newest `limit` messages sent in [since, until). If older messages in that range were left out, the last line is `# more: until=<time>`; call again with that `until` to keep going back.
        """)]
    public static async Task<string> ReadMessages(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        IPeopleDirectory people,
        IOptions<GatewayOptions> options,
        [Description(ChatHelp)] string chat,
        [Description("Only messages sent at or after this time: ISO 8601 like 2026-10-27T09:00:00+08:00, or 2026-10-27 09:00 in `timezone` (optional)")] string? since = null,
        [Description("Only messages sent before this time, same formats as `since`; use the value from `# more:` to page back (optional)")] string? until = null,
        [Description("Max messages, 1-200 (default 50); the newest ones in the range are kept")] int limit = DefaultLimit,
        [Description("Show each message's id after the sender, as `#<id>`: needed to reply to, edit or delete it (default false)")] bool ids = false,
        [Description(TimezoneHelp)] string? timezone = null,
        CancellationToken ct = default)
    {
        var zone = McpText.ParseZone(timezone ?? options.Value.McpTimeZone);
        var from = McpText.ParseTime(since, zone, nameof(since));
        var to = McpText.ParseTime(until, zone, nameof(until));
        var id = await CallTeams(() => chatsvc.ResolveChatAsync(chat, ChatAccess.Of(user).Allows, ct));
        var window = await CallTeams(() => chatsvc.GetWindowAsync(id, from, to, Math.Clamp(limit, 1, MaxLimit), ct));
        var mris = window.Messages.SelectMany(McpText.QuotedAuthorMris).Distinct().ToList();
        var names = mris.Count == 0 ? new Dictionary<string, string>() : await people.DisplayNamesAsync(mris, ct);
        return McpText.Transcript(id, window, zone, mri => names.GetValueOrDefault(mri), ids);
    }

    [McpServerTool(Name = "search_messages", ReadOnly = true), Description("""
        Find messages containing all the given words, newest first, one per line: `<time> [<chat>] <sender> #<message id>: <text>` (long messages are cut around the match).
        Matches substrings of the text and file names, ignoring case; Chinese needs no word breaks, so prefer one short distinctive term. Only covers what the gateway has stored: subscribed chats, since they were subscribed. For anything else page with read_messages.
        If older matches were left out, the last line is `# more: before=<id>`; call again with that `before`. To see the conversation around a match, call read_messages with `since` / `until`.
        """)]
    public static async Task<string> SearchMessages(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        IDbContextFactory<GatewayDbContext> factory,
        IOptions<GatewayOptions> options,
        [Description("Words that must all appear, separated by spaces (at most 20)")] string query,
        [Description(ChatHelp + "; omit to search every chat")] string? chat = null,
        [Description("Only from this sender: part of the display name, ignoring case (optional)")] string? sender = null,
        [Description("Only messages sent at or after this time, same formats as read_messages (optional)")] string? since = null,
        [Description("Only messages sent before this time (optional)")] string? until = null,
        [Description("Max messages, 1-200 (default 30); the newest ones are kept")] int limit = DefaultSearchLimit,
        [Description("Continue from the `# more:` line of the previous result (optional)")] string? before = null,
        [Description(TimezoneHelp)] string? timezone = null,
        CancellationToken ct = default)
    {
        var zone = McpText.ParseZone(timezone ?? options.Value.McpTimeZone);
        var terms = SearchText.Terms(query);
        if (MessageSearch.Reject(terms) is { } reason)
            throw new McpException(reason);
        before = before?.Trim().TrimStart('#');
        // 比的是字串：不是訊息 id（例如給了時間）也比得出結果，會默默回到第一頁
        if (!string.IsNullOrEmpty(before) && !ChatsvcClient.IsMessageId(before))
            throw new McpException($"before takes the message id from the `# more:` line, not '{before}'; to limit by time use until");
        var access = ChatAccess.Of(user);
        string[]? chats = string.IsNullOrWhiteSpace(chat) ? null : [await CallTeams(() => chatsvc.ResolveChatAsync(chat, access.Allows, ct))];
        var (found, more) = await MessageSearch.FindAsync(factory, new MessageQuery(
            terms, Math.Clamp(limit, 1, MaxLimit), access.Narrow(chats), string.IsNullOrWhiteSpace(sender) ? null : sender.Trim(),
            McpText.ParseTime(since, zone, nameof(since)), McpText.ParseTime(until, zone, nameof(until)),
            string.IsNullOrEmpty(before) ? null : before), ct);
        return McpText.SearchResults(found.Select(m => (m.Conversation?.Topic, StoredMessages.ToDto(m))).ToList(), more, terms, zone);
    }

    [McpServerTool(Name = "get_attachments", ReadOnly = true), Description(
        "Open the images and files of one Teams message, by the message id from an `[image #<id>]` or `[file: <name> #<id>]` marker in read_messages. Images (inline or attached) come back as image content, text files (txt, csv, json, code…) as text; other files are only named.")]
    public static async Task<CallToolResult> GetAttachments(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        MediaClient media,
        [Description(ChatHelp)] string chat,
        [Description("Message id from the marker")] string message,
        CancellationToken ct = default)
    {
        var id = await CallTeams(() => chatsvc.ResolveChatAsync(chat, ChatAccess.Of(user).Allows, ct));
        var found = await FindAsync(chatsvc, id, message, ct);
        return await AttachmentsAsync(found, (url, n) => FetchImageAsync(media, url, n, ct), (file, limit) => FetchTextAsync(media, file, limit, ct));
    }

    /// <summary>
    /// 圖片照順序抓（最多 <see cref="MaxImages"/> 張），接著是文字檔的內容（最多 <see cref="MaxTextFiles"/> 個，合計 <see cref="MaxTextChars"/> 字：
    /// 剩下的額度由還沒讀的平分，前面的短，後面的就能多看一點）；其他檔案只列名字。什麼都拿不到時整個回錯誤，agent 才知道。
    /// </summary>
    internal static async Task<CallToolResult> AttachmentsAsync(
        MessageDto message, Func<string, int, Task<ContentBlock>> fetchImage, Func<AttachmentDto, int, Task<string>> fetchText)
    {
        var images = McpText.ImageUrls(message);
        var files = McpText.Files(message);
        var allTexts = files.Where(IsTextFile).ToList();
        var texts = allTexts.Take(MaxTextFiles).ToList();
        var others = files.Except(texts).Select(f => f.Name).ToList();
        if (images.Count == 0 && texts.Count == 0)
            throw new McpException(others.Count == 0
                ? $"Message {message.Id} has no images or files"
                : $"Only images and text files can be opened, not {string.Join(", ", others)}; ask the user to open them in Teams");

        var summary = $"{images.Count} image(s) and {allTexts.Count} text file(s) in message {message.Id}"
            + (images.Count > MaxImages ? $", showing the first {MaxImages} images" : "")
            + (allTexts.Count > MaxTextFiles ? $", showing the first {MaxTextFiles} text files" : "");
        if (others.Count > 0)
            summary += $"; files not opened: {string.Join(", ", others)}";
        var blocks = new List<ContentBlock> { new TextContentBlock { Text = summary } };
        var n = 0;
        foreach (var url in images.Take(MaxImages))
            blocks.Add(await fetchImage(url, ++n));
        var budget = MaxTextChars;
        for (var i = 0; i < texts.Count; i++)
        {
            var limit = budget / (texts.Count - i);
            var text = await fetchText(texts[i], limit);
            budget -= Math.Min(limit, text.Length);
            blocks.Add(new TextContentBlock { Text = text });
        }
        return new CallToolResult { Content = blocks };
    }

    [Authorize(Policy = GatewayRoles.Send)]
    [McpServerTool(Name = "send_message", Destructive = false), Description(
        "Send a message to a Teams chat as the gateway's account. People see it right away, so be sure of the chat and the wording first. A group name that matches several chats fails and lists the candidates instead of guessing.")]
    public static async Task<SendMessageResult> SendMessage(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        IOptions<GatewayOptions> options,
        SendAudit audit,
        [Description(ChatHelp)] string chat,
        [Description("Message text")] string text,
        [Description("Id of a message in this chat to quote-reply to, from search_messages or read_messages with `ids` (optional)")] string? reply_to = null,
        CancellationToken ct = default)
    {
        var id = await CallTeams(() => chatsvc.ResolveChatAsync(chat, ChatAccess.Of(user).Allows, ct));
        var quote = string.IsNullOrWhiteSpace(reply_to) ? null : Quote(await FindAsync(chatsvc, id, reply_to, ct));
        var sent = await CallTeams(() => chatsvc.SendMessageAsync(id, new OutgoingMessage(text, Quote: quote), options.Value.DisplayName, ct));
        audit.Sent(user, id, sent.MessageId);
        return sent;
    }

    [Authorize(Policy = GatewayRoles.Send)]
    [McpServerTool(Name = "edit_message", Destructive = true, Idempotent = true), Description(
        "Replace the whole text of a message the gateway's account sent (formatting is lost, a quoted reply stays one). Other people's messages can't be edited.")]
    public static async Task<string> EditMessage(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        SkypeTokenProvider tokens,
        IOptions<GatewayOptions> options,
        SendAudit audit,
        [Description(ChatHelp)] string chat,
        [Description("Message id, from send_message, search_messages or read_messages with `ids`")] string message,
        [Description("The new text")] string text,
        CancellationToken ct = default)
    {
        var (id, own) = await FindOwnAsync(user, chatsvc, tokens, chat, message, ct);
        if (own.Deleted)
            throw new McpException($"Message {own.Id} was deleted, so it can't be edited");
        await CallTeams(() => chatsvc.EditMessageAsync(id, own.Id, new OutgoingMessage(text, Quote: TeamsMessageText.QuoteOf(own)), options.Value.DisplayName, ct));
        audit.Edited(user, id, own.Id);
        return $"Edited message {own.Id}";
    }

    [Authorize(Policy = GatewayRoles.Send)]
    [McpServerTool(Name = "delete_message", Destructive = true, Idempotent = true), Description(
        "Delete a message the gateway's account sent, for everyone in the chat. Other people's messages can't be deleted.")]
    public static async Task<string> DeleteMessage(
        ClaimsPrincipal user,
        ChatsvcClient chatsvc,
        SkypeTokenProvider tokens,
        SendAudit audit,
        [Description(ChatHelp)] string chat,
        [Description("Message id, from send_message, search_messages or read_messages with `ids`")] string message,
        CancellationToken ct = default)
    {
        var (id, own) = await FindOwnAsync(user, chatsvc, tokens, chat, message, ct);
        await CallTeams(() => chatsvc.DeleteMessageAsync(id, own.Id, ct));
        audit.Deleted(user, id, own.Id);
        return $"Deleted message {own.Id}";
    }

    private static async Task<MessageDto> FindAsync(ChatsvcClient chatsvc, string chatId, string message, CancellationToken ct)
    {
        message = message.Trim().TrimStart('#');
        return await CallTeams(() => chatsvc.FindMessageAsync(chatId, message, ct)) ?? throw new McpException($"No message {message} in {chatId}");
    }

    /// <summary>要改、刪的那則：先確認是綁定帳號自己發的。Teams 擋不擋別人的沒驗過（spike/FINDINGS.md），不靠它。</summary>
    private static async Task<(string ChatId, MessageDto Message)> FindOwnAsync(
        ClaimsPrincipal user, ChatsvcClient chatsvc, SkypeTokenProvider tokens, string chat, string message, CancellationToken ct)
    {
        var id = await CallTeams(() => chatsvc.ResolveChatAsync(chat, ChatAccess.Of(user).Allows, ct));
        var found = await FindAsync(chatsvc, id, message, ct);
        var self = (await CallTeams(() => tokens.GetAsync(ct))).Mri;
        return found.From == self
            ? (id, found)
            : throw new McpException($"Message {found.Id} was sent by {found.FromName ?? found.From ?? "someone else"}, not by the gateway's account");
    }

    private static QuotedMessage Quote(MessageDto quoted) =>
        new(quoted.Id, quoted.From ?? throw new McpException($"Message {quoted.Id} has no sender, so it can't be quoted"), quoted.FromName, TeamsMessageText.QuotePreview(quoted));

    private static Task CallTeams(Func<Task> call) => CallTeams(async () =>
    {
        await call();
        return true;
    });

    private static async Task<T> CallTeams<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    /// <summary>一張抓不到、太大、不是圖片時，換成一行說明，其他張照樣回。</summary>
    private static async Task<ContentBlock> FetchImageAsync(MediaClient media, string url, int n, CancellationToken ct)
    {
        if (!MediaClient.IsAllowed(url, out var uri))
            return new TextContentBlock { Text = $"image {n}: skipped, not a Teams media URL" };
        try
        {
            var (bytes, contentType) = await media.GetAsync(uri, ct);
            if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return new TextContentBlock { Text = $"image {n}: skipped, not an image ({contentType})" };
            if (bytes.Length > MaxImageBytes)
                return new TextContentBlock { Text = $"image {n}: skipped, too large ({bytes.Length / 1024 / 1024} MB)" };
            return ImageContentBlock.FromBytes(bytes, contentType);
        }
        catch (Exception ex) when (IsDownloadFailure(ex, ct))
        {
            return new TextContentBlock { Text = $"image {n}: {ex.Message}" };
        }
    }

    /// <summary>這一個抓不到（Teams / OneDrive 拒絕、連不上、逾時），其他的照樣回；使用者自己取消的不算。</summary>
    private static bool IsDownloadFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && ex is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException or ExecutionRejectedException;

    private static bool IsTextFile(AttachmentDto file) => TextFileTypes.Contains(Path.GetExtension(file.Name).TrimStart('.'));

    /// <summary>文字檔的內容，最多 <paramref name="limit"/> 字；抓不到、其實不是文字時換成一行說明。</summary>
    internal static async Task<string> FetchTextAsync(MediaClient media, AttachmentDto file, int limit, CancellationToken ct)
    {
        if (!MediaClient.IsAllowed(file.ShareUrl, out var uri))
            return $"{file.Name}: no share link to download it from";
        try
        {
            var (bytes, _) = await media.GetAsync(uri, ct);
            return FileText(file.Name, bytes, limit);
        }
        catch (Exception ex) when (IsDownloadFailure(ex, ct))
        {
            return $"{file.Name}: {ex.Message}";
        }
    }

    internal static string FileText(string name, byte[] bytes, int limit = MaxTextChars)
    {
        if (DecodeText(bytes) is not { } text)
            return $"{name}: not UTF-8 text, can't show it";
        var shown = TeamsMessageText.Head(text, limit);
        return shown.Length == text.Length
            ? $"{name}:\n{text}"
            : $"{name} (first {shown.Length} of {text.Length} characters):\n{shown}";
    }

    /// <summary>不是文字回 null。二進位檔常常剛好是合法的 UTF-8，靠 NUL 認：文字檔裡不會有。</summary>
    private static string? DecodeText(byte[] bytes)
    {
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)); // 認得 BOM（UTF-16 的 csv）
            var text = reader.ReadToEnd();
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
