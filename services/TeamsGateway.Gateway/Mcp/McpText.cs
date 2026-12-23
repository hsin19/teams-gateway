using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Mcp;

/// <summary>
/// MCP tool 的輸出：給 LLM 讀的純文字，一則一行、像 log；程式要結構化資料走 REST <c>/v1</c>（ADR 0005）。
/// Teams HTML 轉純文字與附件抽取在 <see cref="TeamsMessageText"/>（<c>Apis/</c> 的引用預覽也共用）。
/// </summary>
internal static partial class McpText
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    // 給 until 用：帶毫秒，同一秒內的訊息才不會被跳過
    private const string CursorFormat = "yyyy-MM-dd'T'HH:mm:ss.fffzzz";

    public static string Transcript(string chatId, MessageWindow window, TimeZoneInfo zone, Func<string, string?>? nameOf = null, bool ids = false)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# {chatId} | {window.Messages.Count} messages | times in {ZoneLabel(zone)}\n");
        foreach (var m in window.Messages)
            text.Append(Line(m, zone, nameOf, ids)).Append('\n');
        if (window.More)
            text.Append(window.Messages.Count > 0
                ? $"# more: until={Format(window.Messages[0].Time, zone, CursorFormat)}\n"
                : "# more: gave up paging before reaching the requested range\n");
        return text.ToString();
    }

    /// <summary>搜尋結果，新的在前。帶訊息 id（接著翻、回覆用）；太長的只留找到的詞附近。</summary>
    public static string SearchResults(IReadOnlyList<(string? Topic, MessageDto Message)> found, bool more, IReadOnlyList<string> terms, TimeZoneInfo zone)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# {found.Count} matches, newest first | times in {ZoneLabel(zone)}\n");
        foreach (var (topic, m) in found)
        {
            var chat = string.IsNullOrWhiteSpace(topic) ? m.ConversationId : topic.Trim();
            text.Append(CultureInfo.InvariantCulture, $"{Format(m.Time, zone, TimeFormat)} [{chat}] {Sender(m)} #{m.Id}: {Excerpt(Body(m), terms)}\n");
        }
        if (more)
            text.Append(CultureInfo.InvariantCulture, $"# more: before={found[^1].Message.Id}\n");
        return text.ToString();
    }

    private const int ExcerptLength = 300;

    /// <summary>併成一行；超過 <see cref="ExcerptLength"/> 就只留第一個找到的詞附近。</summary>
    internal static string Excerpt(string body, IReadOnlyList<string> terms)
    {
        var line = LineBreakRegex().Replace(body, " ");
        if (line.Length <= ExcerptLength)
            return line;
        var hit = terms.Select(t => line.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Clamp(hit - ExcerptLength / 3, 0, line.Length - ExcerptLength);
        var end = start + ExcerptLength;
        // 不切在 emoji 之類的 surrogate pair 中間
        if (start > 0 && char.IsLowSurrogate(line[start]))
            start--;
        if (end < line.Length && char.IsLowSurrogate(line[end]))
            end++;
        return $"{(start > 0 ? "…" : "")}{line[start..end]}{(end < line.Length ? "…" : "")}";
    }

    /// <summary>最近有動靜的在前，只留前 <paramref name="limit"/> 個：帳號裡大半是好幾年沒動的對話，全列會吃掉幾萬 token。</summary>
    public static string Chats(IReadOnlyList<ConversationDto> chats, TimeZoneInfo zone, int limit, int offset = 0)
    {
        offset = Math.Max(0, offset);
        var sorted = chats.OrderByDescending(c => c.LastMessageTime ?? DateTimeOffset.MinValue).ToList();
        var shown = sorted.Skip(offset).Take(limit).ToList();
        var count = shown.Count == chats.Count ? $"{chats.Count}" : $"{shown.Count} of {chats.Count}";
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# {count} chats | times in {ZoneLabel(zone)}\n");
        foreach (var c in shown)
        {
            var topic = string.IsNullOrWhiteSpace(c.Topic) ? "(no topic)" : c.Topic.Trim();
            var last = c.LastMessageTime is { } t ? Format(t, zone, TimeFormat) : "-";
            text.Append(CultureInfo.InvariantCulture, $"{c.Id} | {topic} | last {last}\n");
        }
        var nextOffset = offset + shown.Count;
        if (nextOffset < sorted.Count)
            text.Append(CultureInfo.InvariantCulture, $"# more: offset={nextOffset} ({sorted.Count - nextOffset} chats not shown)\n");
        return text.ToString();
    }

    /// <summary>一則一行；內容有多行時後續行縮排兩格，所以新的一則一定從時間開頭。</summary>
    internal static string Line(MessageDto m, TimeZoneInfo zone, Func<string, string?>? nameOf = null, bool ids = false)
    {
        var head = $"{Format(m.Time, zone, TimeFormat)} {Sender(m)}{(ids ? $" #{m.Id}" : "")}";
        if (m.Deleted)
            return $"{head}: (deleted)";
        if (m.Edited)
            head += " (edited)";
        var body = Body(m, nameOf);
        return body.Length == 0 ? $"{head}:" : $"{head}: {body.Replace("\n", "\n  ", StringComparison.Ordinal)}";
    }

    internal static string Body(MessageDto m, Func<string, string?>? nameOf = null) => TeamsMessageText.Body(m, nameOf);

    public static IReadOnlyList<string> ImageUrls(MessageDto m) => TeamsMessageText.ImageUrls(m);

    public static IReadOnlyList<AttachmentDto> Files(MessageDto m) => TeamsMessageText.Files(m);

    public static IEnumerable<string> QuotedAuthorMris(MessageDto m) => TeamsMessageText.QuotedAuthorMris(m);

    /// <summary>時區：UTC offset（<c>+08:00</c>、<c>UTC+8</c>）或 IANA 名稱（要主機有時區資料）。</summary>
    public static TimeZoneInfo ParseZone(string spec)
    {
        spec = spec.Trim();
        if (spec.Length == 0 || spec.Equals("UTC", StringComparison.OrdinalIgnoreCase) || spec.Equals("Z", StringComparison.OrdinalIgnoreCase))
            return TimeZoneInfo.Utc;
        if (OffsetRegex().Match(spec) is { Success: true } m)
        {
            var hours = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var minutes = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            if (hours <= 14 && minutes < 60)
            {
                var offset = new TimeSpan(hours, minutes, 0);
                if (m.Groups[1].Value == "-")
                    offset = -offset;
                if (offset == TimeSpan.Zero)
                    return TimeZoneInfo.Utc;
                var id = OffsetLabel(offset);
                return TimeZoneInfo.CreateCustomTimeZone(id, offset, id, id);
            }
        }
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(spec);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new McpException($"Unknown timezone '{spec}': use a UTC offset such as +08:00");
        }
    }

    /// <summary>
    /// tool 的時間參數：帶 offset 的 ISO 8601（<c>2026-10-27T09:00:00+08:00</c>、結尾 <c>Z</c>），
    /// 或不帶 offset 的 <c>2026-10-27 09:00</c>（當成 <paramref name="zone"/> 的時間）。
    /// </summary>
    public static DateTimeOffset? ParseTime(string? value, TimeZoneInfo zone, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        if (ExplicitOffsetRegex().IsMatch(value))
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
                return exact;
        }
        else if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            try
            {
                return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone));
            }
            catch (ArgumentException)
            {
                // 日光節約跳過、不存在的那段時間：當成讀不懂
            }
        }
        throw new McpException($"Can't read {name} '{value}': use ISO 8601 such as 2026-10-27T09:00:00+08:00, or 2026-10-27 09:00 in the given timezone");
    }

    private static string Sender(MessageDto m) =>
        !string.IsNullOrWhiteSpace(m.FromName) ? m.FromName.Trim() : m.From ?? "unknown";

    private static string Format(DateTimeOffset t, TimeZoneInfo zone, string format) =>
        TimeZoneInfo.ConvertTime(t, zone).ToString(format, CultureInfo.InvariantCulture);

    private static string ZoneLabel(TimeZoneInfo zone)
    {
        var offset = OffsetLabel(zone.GetUtcOffset(DateTimeOffset.UtcNow));
        return zone.Id == offset || zone.Equals(TimeZoneInfo.Utc) ? offset : $"{zone.Id} ({offset})";
    }

    private static string OffsetLabel(TimeSpan offset) =>
        offset == TimeSpan.Zero ? "UTC" : $"UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}";

    [GeneratedRegex(@"\s*\n\s*")]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex(@"^(?:UTC|GMT)?([+-])(\d{1,2})(?::?(\d{2}))?$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetRegex();

    [GeneratedRegex(@"(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitOffsetRegex();
}
