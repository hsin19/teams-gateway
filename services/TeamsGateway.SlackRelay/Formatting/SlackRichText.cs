using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TeamsGateway.SlackRelay.Formatting;

/// <summary>
/// A Slack message → the HTML sent to Teams (ADR 0012). Converted from the rich_text blocks, which have the structure
/// of styles, links, lists, quotes and code blocks, and the unicode of each emoji, so no table of <c>:smile:</c> → 😄 is
/// needed; only without blocks does it fall back to the mrkdwn text.
/// The @bot at the start of the message is removed.
/// </summary>
internal static partial class SlackRichText
{
    /// <summary>
    /// Whether a message starts with @bot (@bot in the middle of a sentence is talk about the bot itself, and does not
    /// count).
    /// </summary>
    public static bool StartsWithMention(string? text, string botUserId)
    {
        var t = text?.TrimStart() ?? "";
        return t.StartsWith($"<@{botUserId}>", StringComparison.Ordinal) || t.StartsWith($"<@{botUserId}|", StringComparison.Ordinal);
    }

    /// <summary>
    /// The people @mentioned and the #channels in the content: look their names up before converting.
    /// </summary>
    public static (HashSet<string> Users, HashSet<string> Channels) References(string? text, JsonElement? blocks)
    {
        var users = new HashSet<string>();
        var channels = new HashSet<string>();
        if (RichText(blocks) is { Count: > 0 } rich)
        {
            foreach (var block in rich)
                Collect(block, users, channels);
        }
        else
        {
            foreach (Match m in TokenRegex().Matches(text ?? ""))
                if (m.Groups[1].Value is ['@', ..] user)
                    users.Add(user[1..].Split('|')[0]);
                else if (m.Groups[1].Value is ['#', ..] channel)
                    channels.Add(channel[1..].Split('|')[0]);
        }
        return (users, channels);
    }

    /// <summary>Converts to HTML. A person / channel whose name cannot be found is shown by id.</summary>
    public static string ToHtml(string? text, JsonElement? blocks, string botUserId, Func<string, string?> userName, Func<string, string?> channelName)
    {
        var renderer = new Renderer(botUserId, userName, channelName);
        if (RichText(blocks) is { Count: > 0 } rich)
        {
            foreach (var block in rich)
                foreach (var element in Elements(block))
                    renderer.Block(element);
        }
        else
        {
            renderer.Mrkdwn(StripMention(text ?? "", botUserId));
        }
        return renderer.ToString();
    }

    /// <summary>
    /// Whether the HTML has anything visible in it (there may be nothing left without the @bot at the start).
    /// </summary>
    public static bool IsBlank(string html) => string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(TagRegex().Replace(html, "")));

    /// <summary>
    /// Whether two pieces of HTML look the same as text (ADR 0013: is an edit that was pushed back what Slack shows
    /// now). Only the text is compared: the HTML Teams returns has extra <c>\r\n</c>, <c>&lt;tbody&gt;</c> and the like
    /// (spike/FINDINGS.md), so tags become spaces, and runs of spaces become one, before comparing. Getting it wrong
    /// only posts one note too many.
    /// </summary>
    public static bool SameText(string? a, string? b) => VisibleText(a) == VisibleText(b);

    private static string VisibleText(string? html) =>
        string.Join(' ', WebUtility.HtmlDecode(TagRegex().Replace(html ?? "", " "))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The preview in the confirmation: the original text (without the @bot at the start) inside a Slack quote, so that
    /// Slack renders the formatting and the names itself.
    /// It is cut when too long: a section holds 3000 characters at most, and beyond that the whole confirmation cannot
    /// be posted.
    /// </summary>
    public static string Preview(string? text, string botUserId, int maxChars = PreviewMaxChars)
    {
        var body = StripMention(text ?? "", botUserId).Trim();
        if (body.Length == 0)
            return "> _(empty)_";
        var quoted = string.Join('\n', body.Split('\n').Select(line => $"> {line}"));
        return quoted.Length <= maxChars ? quoted : $"{quoted[..maxChars].TrimEnd()}…";
    }

    internal const int PreviewMaxChars = 2500;

    internal static string StripMention(string text, string botUserId)
    {
        if (!StartsWithMention(text, botUserId))
            return text;
        var t = text.TrimStart();
        return t[(t.IndexOf('>', StringComparison.Ordinal) + 1)..].TrimStart();
    }

    private static List<JsonElement>? RichText(JsonElement? blocks) =>
        blocks is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(b => Str(b, "type") == "rich_text").ToList()
            : null;

    private static IEnumerable<JsonElement> Elements(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("elements", out var els) && els.ValueKind == JsonValueKind.Array
            ? els.EnumerateArray()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string style) =>
        e.TryGetProperty("style", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(style, out var v) && v.ValueKind == JsonValueKind.True;

    private static void Collect(JsonElement e, HashSet<string> users, HashSet<string> channels)
    {
        if (Str(e, "type") == "user" && Str(e, "user_id") is { } user)
            users.Add(user);
        if (Str(e, "type") == "channel" && Str(e, "channel_id") is { } channel)
            channels.Add(channel);
        foreach (var child in Elements(e))
            Collect(child, users, channels);
    }

    // Not WebUtility.HtmlEncode: it turns emoji into numeric entities.
    private static string Escape(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    // In Slack's text, & < > are entities already.
    private static string SlackDecode(string s) =>
        s.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);

    /// <summary>
    /// Writes the HTML block by block. <c>_leading</c>: still at the very start of the message, where @bot and spaces
    /// are removed.
    /// </summary>
    private sealed class Renderer(string botUserId, Func<string, string?> userName, Func<string, string?> channelName)
    {
        private readonly StringBuilder _html = new();
        private bool _leading = true;

        public void Block(JsonElement element)
        {
            switch (Str(element, "type"))
            {
                case "rich_text_section":
                    Wrap("p", Inline(element, pre: false));
                    break;
                case "rich_text_quote":
                    Wrap("blockquote", Inline(element, pre: false));
                    break;
                case "rich_text_preformatted":
                    Wrap("pre", Inline(element, pre: true));
                    break;
                case "rich_text_list":
                    var items = Elements(element).Select(item => Inline(item, pre: false)).Where(i => i.Length > 0).ToList();
                    if (items.Count > 0)
                    {
                        var tag = Str(element, "style") == "ordered" ? "ol" : "ul";
                        _html.Append('<').Append(tag).Append('>');
                        foreach (var item in items)
                            _html.Append("<li>").Append(item).Append("</li>");
                        _html.Append("</").Append(tag).Append('>');
                    }
                    break;
            }
        }

        public void Mrkdwn(string text)
        {
            var html = new StringBuilder();
            var last = 0;
            foreach (Match m in TokenRegex().Matches(text))
            {
                html.Append(Plain(text[last..m.Index]));
                html.Append(Token(m.Groups[1].Value));
                last = m.Index + m.Length;
            }
            html.Append(Plain(text[last..]));
            Wrap("p", html.ToString());

            static string Plain(string s) => Escape(SlackDecode(s)).ReplaceLineEndings("<br>");
        }

        public override string ToString() => _html.ToString();

        private void Wrap(string tag, string inner)
        {
            if (inner.Length > 0)
                _html.Append('<').Append(tag).Append('>').Append(inner).Append("</").Append(tag).Append('>');
        }

        private string Inline(JsonElement container, bool pre)
        {
            var html = new StringBuilder();
            foreach (var e in Elements(container))
            {
                var type = Str(e, "type");
                if (_leading)
                {
                    if (type == "user" && Str(e, "user_id") == botUserId)
                        continue;
                    if (type == "text" && string.IsNullOrWhiteSpace(Str(e, "text")))
                        continue;
                }
                var piece = type switch
                {
                    "text" => Text(e, pre),
                    "link" => Link(e),
                    "emoji" => Emoji(e),
                    "user" => "@" + Escape(Str(e, "user_id") is { } u ? userName(u) ?? u : "unknown"),
                    "channel" => "#" + Escape(Str(e, "channel_id") is { } c ? channelName(c) ?? c : "unknown"),
                    "broadcast" => "@" + Escape(Str(e, "range") ?? "here"),
                    "usergroup" => "@" + Escape(Str(e, "usergroup_id") ?? "group"),
                    "date" => Escape(Str(e, "fallback") ?? ""),
                    "color" => Escape(Str(e, "value") ?? ""),
                    _ => "",
                };
                if (piece.Length > 0)
                    _leading = false;
                html.Append(piece);
            }
            return html.ToString();
        }

        private string Text(JsonElement e, bool pre)
        {
            var raw = Str(e, "text") ?? "";
            if (_leading)
                raw = raw.TrimStart();
            var t = Escape(raw);
            if (!pre)
                t = t.ReplaceLineEndings("<br>");
            if (Flag(e, "code"))
                t = $"<code>{t}</code>";
            if (Flag(e, "bold"))
                t = $"<b>{t}</b>";
            if (Flag(e, "italic"))
                t = $"<i>{t}</i>";
            if (Flag(e, "strike"))
                t = $"<s>{t}</s>";
            return t;
        }

        private static string Link(JsonElement e)
        {
            var url = Str(e, "url") ?? "";
            var label = Str(e, "text") is { Length: > 0 } text ? text : url;
            return url.Length == 0 ? Escape(label) : $"<a href=\"{Escape(url)}\">{Escape(label)}</a>";
        }

        // unicode is hexadecimal code points separated by hyphens (such as 1f44d-1f3fb); a workspace's custom emoji has
        // none, and stays as :name:
        private static string Emoji(JsonElement e)
        {
            if (Str(e, "unicode") is { Length: > 0 } unicode)
            {
                try
                {
                    return string.Concat(unicode.Split('-').Select(h => char.ConvertFromUtf32(int.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture))));
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
                {
                    // When it cannot be read, fall back to the name.
                }
            }
            return $":{Escape(Str(e, "name") ?? "")}:";
        }

        // mrkdwn's <…>: <@U…>, <#C…|name>, <!here>, <URL|text>
        private string Token(string token) => token switch
        {
            ['@', .. var user] => "@" + Escape(userName(user.Split('|')[0]) ?? user.Split('|')[0]),
            ['#', .. var channel] => "#" + Escape(channel.Split('|') is [_, var name] ? name : channelName(channel) ?? channel),
            ['!', .. var special] => "@" + Escape(special.Split('|')[0]),
            _ => token.Split('|', 2) is [var url, var label]
                ? $"<a href=\"{Escape(SlackDecode(url))}\">{Escape(SlackDecode(label))}</a>"
                : $"<a href=\"{Escape(SlackDecode(token))}\">{Escape(SlackDecode(token))}</a>",
        };
    }

    [GeneratedRegex("<([^<>]+)>")]
    private static partial Regex TokenRegex();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRegex();
}
