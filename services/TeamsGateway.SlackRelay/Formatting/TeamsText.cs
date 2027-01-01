using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using TeamsGateway.Contracts;

namespace TeamsGateway.SlackRelay.Formatting;

/// <summary>
/// Turns the content of a Teams RichText/Html message into text that reads well on Slack:
/// a quoted reply (blockquote) → <c>&gt; *sender*</c> + <c>&gt; content</c>, an @mention → <c>*@name*</c>, block tags →
/// line breaks, other tags removed, HTML entities decoded.
/// The decoded content always has Slack's control characters (<c>&amp; &lt; &gt;</c>) escaped again. Otherwise,
/// something typed in Teams such as <c>&lt;!channel&gt;</c> or <c>&lt;https://phishing|a URL that looks normal&gt;</c>
/// would become a real @channel / a disguised link on Slack.
/// A plain text message has no tags / entities, and is only escaped.
/// </summary>
public static partial class TeamsText
{
    /// <summary>
    /// <paramref name="linkedQuotes"/>: quotes that are links back by Slack permalink instead (Teams message ids);
    /// their blockquotes are not shown any more, while the others still become Slack blockquotes. One Teams message can
    /// quote several.
    /// <paramref name="nameOf"/>: finds the sender's current name by Teams account (MRI) (see
    /// <see cref="QuotedMessage"/>); the name in the HTML is used when it finds none.
    /// </summary>
    public static string ToSlack(string? content, IReadOnlySet<string>? linkedQuotes = null, Func<string, string?>? nameOf = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return content ?? "";
        // Teams' HTML has \r\n between paragraphs: with a \r in between, the code below cannot collapse repeated line
        // breaks, and Slack would show extra blank lines.
        content = content.ReplaceLineEndings("\n");

        // Quotes and the rest of the body are converted separately: each is decoded once and escaped on its own, and
        // only the ">" prefix we add to a quote stays as Slack syntax.
        var text = new StringBuilder();
        var last = 0;
        foreach (Match match in BlockquoteRegex().Matches(content))
        {
            text.Append(PlainText(content[last..match.Index]));
            if (linkedQuotes is null || QuoteIdRegex().Match(match.Value) is not { Success: true } id || !linkedQuotes.Contains(id.Groups[1].Value))
                text.Append(Quote(match.Groups[1].Value, nameOf));
            last = match.Index + match.Length;
        }
        text.Append(PlainText(content[last..]));

        var result = TrailingSpaceRegex().Replace(text.ToString(), "\n");
        result = ExtraBlankRegex().Replace(result, "\n"); // repeated line breaks become one, without large blank areas
        return result.Trim();
    }

    /// <summary>
    /// Escapes the control characters of Slack's mrkdwn (Slack shows them as the original characters).
    /// </summary>
    public static string EscapeMrkdwn(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // The marks around an @mention (control characters, which never appear in a message): mark it first, and only turn
    // it into Slack's bold after decoding / escaping.
    private const char MentionStart = '\u0001';
    private const char MentionEnd = '\u0002';

    /// <summary>A piece of HTML that is not a quote → Slack text.</summary>
    private static string PlainText(string html)
    {
        var text = MentionRegex().Replace(html, m => $"{MentionStart}{m.Groups[1].Value}{MentionEnd}");
        text = BlockBreakRegex().Replace(text, "\n"); // <br> / </p> / </div> / </li> → a line break
        text = TagRegex().Replace(text, "");          // remove the other tags
        return Mentions(EscapeMrkdwn(Decode(text)));  // &nbsp; &quot; &#128640; and the like, then escape
    }

    /// <summary>
    /// A marked @mention → Slack's bold <c>*@name*</c>; otherwise the name blends into the text, and nobody can tell
    /// that someone is being addressed.
    /// Slack's bold only works with a space or punctuation around it (right next to a Chinese character / emoji it
    /// shows the asterisks), so a space is added when something else is next to it.
    /// </summary>
    private static string Mentions(string text) => MentionMarkRegex().Replace(text, m =>
    {
        var name = m.Groups[1].Value.Trim();
        if (name.Length == 0)
            return "";
        var end = m.Index + m.Length;
        // Not when the character before is the end of another mention: that one has added a space after itself already.
        var before = m.Index > 0 && text[m.Index - 1] != MentionEnd && !IsBoldBoundary(text[m.Index - 1]) ? " " : "";
        var after = end < text.Length && !IsBoldBoundary(text[end]) ? " " : "";
        return $"{before}*@{name}*{after}";
    });

    private static bool IsBoldBoundary(char c) => char.IsWhiteSpace(c) || (c < 128 && char.IsPunctuation(c));

    /// <summary>
    /// A quoted reply: takes out "sender + quoted content" and renders a Slack blockquote of two lines.
    /// </summary>
    private static string Quote(string inner, Func<string, string?>? nameOf)
    {
        var author = QuotedAuthorMri(inner) is { } mri && nameOf?.Invoke(mri) is { } known ? known : QuotedAuthor(inner);
        var quoted = QuotedText(inner) ?? Decode(CollapseTags(inner));
        if (quoted.Length == 0 && author is null)
            return "";
        var block = author is null
            ? $"> {EscapeMrkdwn(quoted)}"
            : $"> *{EscapeMrkdwn(author)}*\n> {EscapeMrkdwn(quoted)}";
        return $"\n{block}\n";
    }

    /// <summary>
    /// The URLs of this message's own inline images (Teams media, <c>*.asm.skype.com</c>), in order.
    /// Images of a quoted message in a blockquote do not count; nor do images from a CDN such as emoji.
    /// </summary>
    public static IReadOnlyList<string> ImageUrls(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return [];
        var own = BlockquoteRegex().Replace(content, "");
        return ImgSrcRegex().Matches(own)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Where(url => url.Contains(".asm.skype.com/", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Whether an attachment is an image: of an image type, and one the gateway can fetch, because it has a Teams
    /// preview (in Teams media, like inline images) or, without a preview, is only on the sender's OneDrive with a
    /// <c>1drv.ms</c> share link (the gateway fetches the original anonymously).
    /// Videos and other types count as ordinary files even when they have a thumbnail.
    /// </summary>
    public static bool IsImage(AttachmentDto attachment) =>
        attachment.Type is not null && ImageFileTypes.Contains(attachment.Type) && ImageUrl(attachment) is not null;

    /// <summary>
    /// The URL to fetch an attached image from through the gateway: the preview if there is one, else the OneDrive
    /// share link; null with neither.
    /// </summary>
    public static string? ImageUrl(AttachmentDto attachment) =>
        !string.IsNullOrEmpty(attachment.PreviewUrl) ? attachment.PreviewUrl
        : IsOneDriveShareLink(attachment.ShareUrl) ? attachment.ShareUrl
        : null;

    /// <summary>
    /// A personal OneDrive share link (<c>https://1drv.ms/…</c>), which the gateway's <c>/v1/media</c> takes.
    /// </summary>
    public static bool IsOneDriveShareLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ImageFileTypes =
        new(["jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "tif", "tiff"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The URL of the same image's original; null when it is not a <c>views/imgo</c>. The <c>imgo</c> in inline images
    /// and attachment previews is a thumbnail for the chat (at most 800px wide, and even a PNG is compressed to JPEG);
    /// Teams only loads <c>imgpsh_fullsize_anim</c> (the original, with a GIF's animation) when it is opened.
    /// </summary>
    public static string? FullSizeImageUrl(string url) =>
        url.EndsWith(PreviewView, StringComparison.OrdinalIgnoreCase)
            ? string.Concat(url.AsSpan(0, url.Length - PreviewView.Length), FullSizeView)
            : null;

    private const string PreviewView = "/views/imgo";
    private const string FullSizeView = "/views/imgpsh_fullsize_anim";

    /// <summary>
    /// A quoted message: the Teams message id (the blockquote's itemid), the sender's name in the HTML, and the
    /// sender's Teams account (MRI).
    /// The name in the HTML is unreliable (it may be an old one, or even "Display Name"); Teams itself looks up the
    /// current name by MRI.
    /// </summary>
    public readonly record struct QuotedMessage(string Id, string? Author, string? AuthorMri = null);

    /// <summary>
    /// Which messages this reply quotes, in order (Teams can quote several at once); empty when it is not a reply.
    /// </summary>
    public static IReadOnlyList<QuotedMessage> Quotes(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return [];
        return BlockquoteRegex().Matches(content)
            .Select(m => (Id: QuoteIdRegex().Match(m.Value), Inner: m.Groups[1].Value))
            .Where(q => q.Id.Success)
            .Select(q => new QuotedMessage(q.Id.Groups[1].Value, QuotedAuthor(q.Inner), QuotedAuthorMri(q.Inner)))
            .ToList();
    }

    /// <summary>
    /// The quoted sender's account: the itemid of the itemprop="mri" element (such as <c>8:live:someone</c>).
    /// </summary>
    private static string? QuotedAuthorMri(string inner) =>
        MriTagRegex().Match(inner) is { Success: true } tag && ItemIdRegex().Match(tag.Value) is { Success: true } id ? id.Groups[1].Value : null;

    /// <summary>
    /// The quoted sender (the text of the itemprop="mri" element). It has to be fully decoded and trimmed, or a space
    /// at the end breaks Slack's bold.
    /// </summary>
    private static string? QuotedAuthor(string inner)
    {
        var m = MriRegex().Match(inner);
        if (!m.Success)
            return null;
        var author = Decode(CollapseTags(m.Groups[1].Value)).Trim();
        return author.Length == 0 ? null : author;
    }

    /// <summary>The quoted content (the text of the itemprop="preview" element).</summary>
    private static string? QuotedText(string inner)
    {
        var m = PreviewRegex().Match(inner);
        if (!m.Success)
            return null;
        var preview = Decode(CollapseTags(m.Groups[1].Value)).Trim();
        return preview.Length == 0 ? null : preview;
    }

    private static string CollapseTags(string html) =>
        AnyWhitespaceRegex().Replace(TagRegex().Replace(html, ""), " ").Trim();

    private static string Decode(string s) => WebUtility.HtmlDecode(s).Replace(' ', ' ');

    [GeneratedRegex(@"<blockquote\b[^>]*>(.*?)</blockquote>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex(@"<blockquote\b[^>]*\bitemid=""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex QuoteIdRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"itemprop=""mri""[^>]*>([^<]*)", RegexOptions.IgnoreCase)]
    private static partial Regex MriRegex();

    [GeneratedRegex(@"<[^>]*\bitemprop=""mri""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MriTagRegex();

    [GeneratedRegex(@"\bitemid=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ItemIdRegex();

    [GeneratedRegex(@"itemprop=""preview""[^>]*>(.*?)</", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PreviewRegex();

    [GeneratedRegex(@"<span\b[^>]*\bitemtype=""http://schema\.skype\.com/Mention""[^>]*>(.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MentionRegex();

    [GeneratedRegex("\u0001([^\u0002]*)\u0002")]
    private static partial Regex MentionMarkRegex();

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
