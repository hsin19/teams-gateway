using Microsoft.EntityFrameworkCore;

namespace TeamsGateway.Gateway.Data;

/// <summary>搜尋條件；沒給的不篩。<c>Before</c> 是上一頁最後一則的訊息 id。</summary>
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
    /// <returns>符合的訊息（連同對話），與後面還有沒有更舊的。</returns>
    public static async Task<(IReadOnlyList<MessageEvent> Messages, bool More)> FindAsync(
        IDbContextFactory<GatewayDbContext> factory, MessageQuery query, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var messages = db.MessageEvents.AsNoTracking().Include(m => m.Conversation).Where(m => !m.Deleted);
        foreach (var term in query.Terms)
            messages = messages.Where(m => m.SearchText!.Contains(term));
        if (query.Chats is { Count: > 0 } chats)
            messages = messages.Where(m => chats.Contains(m.ConversationId));
        if (query.Sender is { } sender)
            messages = messages.Where(m => m.SenderMri == sender || m.SenderName!.Contains(sender));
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
