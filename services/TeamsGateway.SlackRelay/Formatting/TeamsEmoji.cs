using System.Globalization;
using System.Text.RegularExpressions;

namespace TeamsGateway.SlackRelay.Formatting;

/// <summary>
/// Teams' reaction codes → the Unicode character to show, and the name of Slack's native emoji (for the bot to react
/// with).
/// There are two kinds of code: names from the Skype days (<c>heart</c>, <c>like</c>, <c>fistbump</c>…), and "Unicode
/// code point_name" (<c>1f440_eyes</c>);
/// both may end in a skin tone, <c>-tone1</c> to <c>-tone5</c>. The tables were put together from codes that really
/// appeared. For one that is not in them, the code itself is shown, and there is no Slack name (no native reaction is
/// added).
/// </summary>
public static partial class TeamsEmoji
{
    // Skype name → (Unicode, Slack name)
    private static readonly Dictionary<string, (string Glyph, string Slack)> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["like"] = ("👍", "+1"),
        ["yes"] = ("👍", "+1"),
        ["heart"] = ("❤️", "heart"),
        ["laugh"] = ("😆", "laughing"),
        ["surprised"] = ("😮", "open_mouth"),
        ["sad"] = ("😢", "cry"),
        ["angry"] = ("😠", "angry"),
        ["ok"] = ("👌", "ok_hand"),
        ["bow"] = ("🙇", "bow"),
        ["bowing"] = ("🙇", "bow"),
        ["thanks"] = ("🙏", "pray"),
        ["praying"] = ("🙏", "pray"),
        ["goodluck"] = ("🍀", "four_leaf_clover"),
        ["fistbump"] = ("👊", "punch"),
        ["angel"] = ("😇", "innocent"),
        ["vulcansalute"] = ("🖖", "spock-hand"),
        ["handshake"] = ("🤝", "handshake"),
        ["crossedfingers"] = ("🤞", "crossed_fingers"),
    };

    // The Unicode kind: only those whose Teams name differs from Slack's are listed; for the others the Teams name is
    // tried (and nothing is added when Slack does not know it).
    private static readonly Dictionary<string, string> SlackByCodepoints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["2705"] = "white_check_mark",
        ["1f197"] = "ok",
    };

    /// <summary>
    /// For showing: the Unicode character (with its skin tone) when there is one, otherwise the code itself,
    /// <c>(key)</c>.
    /// </summary>
    public static string Glyph(string key)
    {
        var (baseKey, tone) = SplitTone(key);
        if (Named.TryGetValue(baseKey, out var named))
            return named.Glyph + ToneModifier(tone);
        if (CodepointRegex().Match(baseKey) is { Success: true } m)
            return string.Concat(m.Groups["hex"].Value.Split('-').Select(h => char.ConvertFromUtf32(int.Parse(h, NumberStyles.HexNumber)))) + ToneModifier(tone);
        return $"({key})";
    }

    /// <summary>
    /// The name of Slack's native emoji (for <c>reactions.add</c>; a skin tone is <c>::skin-tone-N</c>); null when
    /// there is none.
    /// </summary>
    public static string? SlackName(string key)
    {
        var (baseKey, tone) = SplitTone(key);
        string? name = null;
        if (Named.TryGetValue(baseKey, out var named))
            name = named.Slack;
        else if (CodepointRegex().Match(baseKey) is { Success: true } m)
            name = SlackByCodepoints.GetValueOrDefault(m.Groups["hex"].Value) ?? m.Groups["name"].Value.ToLowerInvariant();
        // Teams' tone1 (lightest) to tone5 are Slack's skin-tone-2 to 6.
        return name is null ? null : tone is { } t ? $"{name}::skin-tone-{t + 1}" : name;
    }

    private static (string BaseKey, int? Tone) SplitTone(string key) =>
        ToneRegex().Match(key) is { Success: true } m ? (m.Groups["base"].Value, int.Parse(m.Groups["tone"].Value)) : (key, null);

    // The skin tone modifiers, U+1F3FB (lightest) to U+1F3FF.
    private static string ToneModifier(int? tone) => tone is { } t ? char.ConvertFromUtf32(0x1F3FB + t - 1) : "";

    [GeneratedRegex("^(?<base>.+)-tone(?<tone>[1-5])$", RegexOptions.IgnoreCase)]
    private static partial Regex ToneRegex();

    [GeneratedRegex("^(?<hex>[0-9a-f]{4,6}(?:-[0-9a-f]{4,6})*)_(?<name>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CodepointRegex();
}
