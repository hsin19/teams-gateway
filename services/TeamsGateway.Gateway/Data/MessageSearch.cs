using Microsoft.EntityFrameworkCore;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// 搜尋條件；沒給的不篩。<c>Terms</c> 先用 <see cref="MessageSearch.Reject"/> 檢查；
/// <c>Chats</c> 是 null 才是全部，空的就什麼都找不到；<c>Before</c> 是上一頁最後一則的訊息 id。
/// </summary>
public sealed record MessageQuery(
    IReadOnlyList<string> Terms,
    int Limit,
    IReadOnlyCollection<string>? Chats = null,
    string? Sender = null,
    DateTimeOffset? Since = null,
    DateTimeOffset? Until = null,
    string? Before = null);

/// <summary>
/// 在存下來的訊息裡找字（ADR 0016）：子字串比對，沒有索引，新的在前。訊息 id 是遞增的時間戳，照主鍵由新往舊走、湊滿一頁就停。
/// </summary>
public static class MessageSearch
{
    /// <summary>每個詞多一層條件，EF 用遞迴處理：幾百個就 stack overflow，整個行程跟著結束，catch 不到。</summary>
    public const int MaxTerms = 20;

    /// <summary>這些詞不能拿來找的原因；可以就回 null。</summary>
    public static string? Reject(IReadOnlyList<string> terms) => terms.Count switch
    {
        0 => "nothing to search for: give at least one word",
        > MaxTerms => $"too many words to search for: {terms.Count}, at most {MaxTerms}",
        _ => null,
    };

    /// <returns>符合的訊息（連同對話），與後面還有沒有更舊的。</returns>
    public static async Task<(IReadOnlyList<MessageEvent> Messages, bool More)> FindAsync(
        IDbContextFactory<GatewayDbContext> factory, MessageQuery query, CancellationToken ct)
    {
        if (Reject(query.Terms) is { } reason)
            throw new ArgumentException(reason, nameof(query));
        await using var db = await factory.CreateDbContextAsync(ct);
        var messages = db.MessageEvents.AsNoTracking().Include(m => m.Conversation).Where(m => !m.Deleted);
        foreach (var term in query.Terms)
            messages = messages.Where(m => m.SearchText!.Contains(term));
        if (query.Chats is { } chats)
            messages = messages.Where(m => chats.Contains(m.ConversationId));
        if (query.Sender is { } sender)
        {
            // 大小寫交給 DB：SQLite 的 lower() 只管英文字母，其他文字（É 之類）在那裡要原樣比對才找得到
            var lower = sender.ToLowerInvariant();
            messages = messages.Where(m => m.SenderMri == sender || m.SenderName!.Contains(sender) || m.SenderName.ToLower().Contains(lower));
        }
        if (query.Since is { } since)
            messages = messages.Where(m => m.ComposeTime >= since);
        if (query.Until is { } until)
            messages = messages.Where(m => m.ComposeTime < until);
        if (query.Before is { } before)
            messages = messages.Where(m => string.Compare(m.Id, before) < 0);

        var found = await messages.OrderByDescending(m => m.Id).Take(query.Limit + 1).ToListAsync(ct);
        return (found.Take(query.Limit).ToList(), found.Count > query.Limit);
    }
}
