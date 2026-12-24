using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// 把 Teams 的 <c>RichText/Html</c> 訊息抽出純文字與附件清單（給 MCP log 輸出與發話引用預覽共用）：
/// 回覆引用 → <c>[re 作者: "前 60 字…"]</c>、@提及 → <c>@名字</c>、表情符號圖 → 它的 alt、
/// 圖片 → <c>[image #訊息id]</c>、其他附件 → <c>[file: 檔名 #訊息id]</c>（id 給 get_attachments 用）。
/// 跟 relay 的 TeamsText 解析同一種 HTML，但那邊輸出 Slack mrkdwn（要跳脫、有粗體語法），這裡是純文字，所以各寫各的。
/// </summary>
internal static partial class TeamsMessageText
{
    private const int QuotePreviewLength = 60;

    private static readonly HashSet<string> ImageFileTypes =
        new(["jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "tif", "tiff"], StringComparer.OrdinalIgnoreCase);

    internal static string Body(MessageDto m, Func<string, string?>? nameOf = null)
    {
        var parts = new List<string>();
        var content = (m.Content ?? "").ReplaceLineEndings("\n");
        var html = IsHtml(m);
        if (html)
            foreach (Match q in BlockquoteRegex().Matches(content))
                if (Quote(q.Groups[1].Value, nameOf) is { } quote)
                    parts.Add(quote);
        var images = ImageUrls(m).Count;
        if (images > 0)
            parts.Add(images == 1 ? $"[image #{m.Id}]" : $"[{images} images #{m.Id}]");
        foreach (var file in Files(m))
            parts.Add($"[file: {file.Name} #{m.Id}]");
        var text = OwnText(m);
        if (text.Length > 0)
            parts.Add(text);
        return string.Join(' ', parts);
    }

    private const int SentQuotePreviewLength = 120;

    /// <summary>引用這則時附的預覽：跟 MCP 讀到的一樣是純文字，太長截斷。</summary>
    internal static string QuotePreview(MessageDto quoted)
    {
        var text = Body(quoted);
        return text.Length > SentQuotePreviewLength ? $"{Head(text, SentQuotePreviewLength)}…" : text;
    }

    /// <summary>開頭最多 <paramref name="length"/> 個字元，不切在 emoji 之類的 surrogate pair 中間。</summary>
    internal static string Head(string text, int length) =>
        text.Length <= length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>這則是引用回覆的話，它引用的是哪一則；編輯時要原樣帶回去，不然會變成普通訊息。</summary>
    internal static QuotedMessage? QuoteOf(MessageDto m)
    {
        if (!IsHtml(m))
            return null;
        // 屬性分開找，不管順序：順序是各個 Teams client 自己決定的
        foreach (Match quote in BlockquoteRegex().Matches(m.Content ?? ""))
        {
            var (tag, inner) = (quote.Value[..(quote.Groups[1].Index - quote.Index)], quote.Groups[1].Value);
            if (ReplyTypeRegex().IsMatch(tag) && ItemIdRegex().Match(tag) is { Success: true } id && ChatsvcClient.IsMessageId(id.Groups[1].Value)
                && QuotedAuthorMri(inner) is { } mri)
                return new QuotedMessage(id.Groups[1].Value, mri, QuotedAuthor(inner), QuotedText(inner) ?? "");
        }
        return null;
    }

    /// <summary>這則自己寫的純文字：不含引用、圖片與附件標記。</summary>
    internal static string OwnText(MessageDto m)
    {
        var content = (m.Content ?? "").ReplaceLineEndings("\n");
        return IsHtml(m) ? PlainText(BlockquoteRegex().Replace(content, "")) : content.Trim();
    }

    /// <summary>
    /// 這則訊息自己的圖片網址，照出現順序：內嵌的 Teams 媒體圖（引用裡的、表情符號的 CDN 圖不算）加上圖片附件的預覽圖
    /// （只在 OneDrive、沒有預覽圖的用分享連結）。
    /// 只收 gateway 代抓得到的網址（<see cref="MediaClient.IsAllowed"/>）。
    /// </summary>
    public static IReadOnlyList<string> ImageUrls(MessageDto m)
    {
        var urls = new List<string>();
        if (IsHtml(m) && !string.IsNullOrEmpty(m.Content))
            urls.AddRange(ImgSrcRegex().Matches(BlockquoteRegex().Replace(m.Content, ""))
                .Select(x => WebUtility.HtmlDecode(x.Groups[1].Value))
                .Where(url => MediaClient.IsAllowed(url, out _)));
        urls.AddRange((m.Attachments ?? []).Where(IsImage).Select(a => ImageUrl(a)!));
        return urls.Distinct().ToList();
    }

    /// <summary>不是圖片的附件（圖片附件算進 <see cref="ImageUrls"/>）。</summary>
    public static IReadOnlyList<AttachmentDto> Files(MessageDto m) => (m.Attachments ?? []).Where(a => !IsImage(a)).ToList();

    /// <summary>引用裡發話者的帳號（MRI），拿去查現在的名字：HTML 裡寫的名字可能是舊的，甚至是 "Display Name"。</summary>
    public static IEnumerable<string> QuotedAuthorMris(MessageDto m) =>
        IsHtml(m) && !string.IsNullOrEmpty(m.Content)
            ? BlockquoteRegex().Matches(m.Content).Select(q => QuotedAuthorMri(q.Groups[1].Value)).OfType<string>()
            : [];

    private static bool IsHtml(MessageDto m) => m.Type != "Text";

    /// <summary>
    /// 圖片附件：圖片類型，而且代抓得到——有預覽圖（在 Teams 媒體），或沒有預覽圖、只放在 OneDrive 但有 <c>1drv.ms</c> 分享連結。
    /// 其他附件的預覽圖是空字串。
    /// </summary>
    private static bool IsImage(AttachmentDto a) =>
        a.Type is not null && ImageFileTypes.Contains(a.Type) && ImageUrl(a) is not null;

    /// <summary>附件圖要抓的網址：有預覽圖用預覽圖，不然用 OneDrive 分享連結；兩個都沒有回 null。</summary>
    private static string? ImageUrl(AttachmentDto a) =>
        !string.IsNullOrEmpty(a.PreviewUrl) ? a.PreviewUrl
        : Uri.TryCreate(a.ShareUrl, UriKind.Absolute, out var share) && OneDriveShares.IsShareLink(share) ? a.ShareUrl
        : null;

    private static string PlainText(string html)
    {
        var text = EmojiRegex().Replace(html, e => AltRegex().Match(e.Value) is { Success: true } alt ? alt.Groups[1].Value : "");
        text = MentionRegex().Replace(text, m => $"@{m.Groups[1].Value}");
        text = BlockBreakRegex().Replace(text, "\n");
        text = Decode(TagRegex().Replace(text, ""));
        text = TrailingSpaceRegex().Replace(text, "\n");
        return ExtraBlankRegex().Replace(text, "\n").Trim();
    }

    private static string? Quote(string inner, Func<string, string?>? nameOf)
    {
        var author = QuotedAuthorMri(inner) is { } mri && nameOf?.Invoke(mri) is { } known ? known : QuotedAuthor(inner);
        var quoted = Truncate(QuotedText(inner) ?? Decode(CollapseTags(inner)));
        if (quoted.Length == 0 && author is null)
            return null;
        return author is null ? $"[re \"{quoted}\"]" : $"[re {author}: \"{quoted}\"]";
    }

    private static string? QuotedAuthorMri(string inner) =>
        MriTagRegex().Match(inner) is { Success: true } tag && ItemIdRegex().Match(tag.Value) is { Success: true } id ? id.Groups[1].Value : null;

    private static string? QuotedAuthor(string inner)
    {
        var m = MriRegex().Match(inner);
        if (!m.Success)
            return null;
        var author = Decode(CollapseTags(m.Groups[1].Value)).Trim();
        return author.Length == 0 ? null : author;
    }

    private static string? QuotedText(string inner)
    {
        var m = PreviewRegex().Match(inner);
        if (!m.Success)
            return null;
        var preview = Decode(CollapseTags(m.Groups[2].Value)).Trim();
        return preview.Length == 0 ? null : preview;
    }

    private static string Truncate(string s)
    {
        var info = new StringInfo(s);
        return info.LengthInTextElements <= QuotePreviewLength ? s : info.SubstringByTextElements(0, QuotePreviewLength) + "…";
    }

    private static string CollapseTags(string html) =>
        AnyWhitespaceRegex().Replace(TagRegex().Replace(html, ""), " ").Trim();

    private static string Decode(string s) => WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');

    [GeneratedRegex(@"<blockquote\b[^>]*>(.*?)</blockquote>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex(@"\bitemtype=""http://schema\.skype\.com/Reply""", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyTypeRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"<img\b[^>]*\bitemtype=""http://schema\.skype\.com/Emoji""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex EmojiRegex();

    [GeneratedRegex(@"\balt=""([^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex AltRegex();

    [GeneratedRegex(@"itemprop=""mri""[^>]*>([^<]*)", RegexOptions.IgnoreCase)]
    private static partial Regex MriRegex();

    [GeneratedRegex(@"<[^>]*\bitemprop=""mri""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MriTagRegex();

    [GeneratedRegex(@"\bitemid=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ItemIdRegex();

    // 到同名的結尾標籤為止：預覽裡可能還有 <b>、<span>
    [GeneratedRegex(@"<(\w+)\b[^>]*\bitemprop=""preview""[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PreviewRegex();

    [GeneratedRegex(@"<span\b[^>]*\bitemtype=""http://schema\.skype\.com/Mention""[^>]*>(.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li)\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreakRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex AnyWhitespaceRegex();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpaceRegex();

    [GeneratedRegex(@"\n{2,}")]
    private static partial Regex ExtraBlankRegex();
}
