using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// Extracts the plain text and the attachments from a Teams <c>RichText/Html</c> message (shared by the MCP log output
/// and the preview of a quote when sending):
/// a quoted reply → <c>[re author: "first 60 characters…"]</c>, an @mention → <c>@name</c>, an emoji image → its alt,
/// an image → <c>[image #messageid]</c>, any other attachment → <c>[file: name #messageid]</c> (the id is for
/// get_attachments).
/// The relay's TeamsText parses the same HTML, but outputs Slack mrkdwn (with escaping and bold syntax) while this is
/// plain text, so each is written on its own.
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

    /// <summary>
    /// The preview that goes with a quote of this message: plain text as MCP reads it, cut when too long.
    /// </summary>
    internal static string QuotePreview(MessageDto quoted)
    {
        var text = Body(quoted);
        return text.Length > SentQuotePreviewLength ? $"{Head(text, SentQuotePreviewLength)}…" : text;
    }

    /// <summary>
    /// At most the first <paramref name="length"/> characters, without cutting a surrogate pair such as an emoji in
    /// half.
    /// </summary>
    internal static string Head(string text, int length) =>
        text.Length <= length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    /// When this message is a quoted reply, the message it quotes. An edit has to give it back unchanged, or the
    /// message becomes an ordinary one.
    /// </summary>
    internal static QuotedMessage? QuoteOf(MessageDto m)
    {
        if (!IsHtml(m))
            return null;
        // Looks for each attribute on its own, in any order: every Teams client picks its own order.
        foreach (Match quote in BlockquoteRegex().Matches(m.Content ?? ""))
        {
            var (tag, inner) = (quote.Value[..(quote.Groups[1].Index - quote.Index)], quote.Groups[1].Value);
            if (ReplyTypeRegex().IsMatch(tag) && ItemIdRegex().Match(tag) is { Success: true } id && ChatsvcClient.IsMessageId(id.Groups[1].Value)
                && QuotedAuthorMri(inner) is { } mri)
                return new QuotedMessage(id.Groups[1].Value, mri, QuotedAuthor(inner), QuotedText(inner) ?? "");
        }
        return null;
    }

    /// <summary>The plain text this message wrote itself: without quotes, images and attachment marks.</summary>
    internal static string OwnText(MessageDto m)
    {
        var content = (m.Content ?? "").ReplaceLineEndings("\n");
        return IsHtml(m) ? PlainText(BlockquoteRegex().Replace(content, "")) : content.Trim();
    }

    /// <summary>
    /// The URLs of this message's own images, in order: inline Teams media images (not those inside a quote, nor emoji
    /// images from the CDN), then the previews of image attachments (the share link for those only on OneDrive without
    /// a preview).
    /// Only URLs the gateway can fetch (<see cref="MediaClient.IsAllowed"/>).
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

    /// <summary>Attachments that are not images (image attachments are in <see cref="ImageUrls"/>).</summary>
    public static IReadOnlyList<AttachmentDto> Files(MessageDto m) => (m.Attachments ?? []).Where(a => !IsImage(a)).ToList();

    /// <summary>
    /// The accounts (MRIs) of the quoted senders, to look up their current names: the name in the HTML may be old, or
    /// even "Display Name".
    /// </summary>
    public static IEnumerable<string> QuotedAuthorMris(MessageDto m) =>
        IsHtml(m) && !string.IsNullOrEmpty(m.Content)
            ? BlockquoteRegex().Matches(m.Content).Select(q => QuotedAuthorMri(q.Groups[1].Value)).OfType<string>()
            : [];

    private static bool IsHtml(MessageDto m) => m.Type != "Text";

    /// <summary>
    /// An image attachment: of an image type, and one that can be fetched, because it has a preview (in Teams media)
    /// or, without a preview, is on OneDrive with a <c>1drv.ms</c> share link.
    /// Other attachments have an empty preview URL.
    /// </summary>
    private static bool IsImage(AttachmentDto a) =>
        a.Type is not null && ImageFileTypes.Contains(a.Type) && ImageUrl(a) is not null;

    /// <summary>
    /// The URL to fetch an attached image from: the preview if there is one, else the OneDrive share link; null with
    /// neither.
    /// </summary>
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

    // Up to the closing tag of the same name: the preview may have <b> or <span> in it.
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
