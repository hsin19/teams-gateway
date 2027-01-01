using System.Text;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// Normalization for search: both the text stored in <see cref="MessageEvent.SearchText"/> and the query's terms go
/// through this before substring matching.
/// Full-width letters, digits and symbols become half-width, English becomes lower case, and runs of spaces and line
/// breaks become one space.
/// </summary>
/// <remarks>Does not use <see cref="string.Normalize()"/>: the deployed image has no ICU, so the result could differ
/// from a development machine's.</remarks>
public static class SearchText
{
    private const char FullWidthFirst = '\uFF01';
    private const char FullWidthLast = '\uFF5E';
    private const int FullWidthOffset = 0xFEE0;

    public static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var folded = c is >= FullWidthFirst and <= FullWidthLast ? (char)(c - FullWidthOffset) : c;
            if (!char.IsWhiteSpace(folded))
                result.Append(char.ToLowerInvariant(folded));
            else if (result.Length > 0 && result[^1] != ' ')
                result.Append(' ');
        }
        return result.ToString().TrimEnd();
    }

    /// <summary>
    /// Splits a query into terms (by spaces; all of them have to appear). Chinese is not segmented: a whole run is one
    /// term.
    /// </summary>
    public static IReadOnlyList<string> Terms(string query) =>
        Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
}
