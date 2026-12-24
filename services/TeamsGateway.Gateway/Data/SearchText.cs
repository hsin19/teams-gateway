using System.Text;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// 搜尋用的正規化：存進 <see cref="MessageEvent.SearchText"/> 的文字與查詢的詞都先過這裡，再做子字串比對。
/// 全形英數符號轉半形、英文轉小寫、空白與換行併成一個空格。
/// </summary>
/// <remarks>不用 <see cref="string.Normalize()"/>：部署的 image 沒有 ICU，結果可能跟開發機不同。</remarks>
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

    /// <summary>查詢拆成詞（空白分開，全部都要出現）；中文不斷詞，整串當一個詞比對。</summary>
    public static IReadOnlyList<string> Terms(string query) =>
        Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
}
