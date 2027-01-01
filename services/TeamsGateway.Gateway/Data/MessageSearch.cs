using Microsoft.EntityFrameworkCore;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// What to search for; anything not given does not filter. Check <c>Terms</c> with <see cref="MessageSearch.Reject"/>
/// first.
/// Only null <c>Chats</c> means all of them, an empty list finds nothing; <c>Before</c> is the id of the previous
/// page's last message.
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
/// Finds text in the stored messages (ADR 0016): substring matching without an index, newest first. Message ids are
/// increasing timestamps, so it walks the primary key from new to old and stops once it has a full page.
/// </summary>
public static class MessageSearch
{
    /// <summary>
    /// Each term adds a layer of conditions, which EF handles recursively: a few hundred overflow the stack and end the
    /// whole process, which no catch can stop.
    /// </summary>
    public const int MaxTerms = 20;

    /// <summary>Why these terms cannot be searched for, or null when they can.</summary>
    public static string? Reject(IReadOnlyList<string> terms) => terms.Count switch
    {
        0 => "nothing to search for: give at least one word",
        > MaxTerms => $"too many words to search for: {terms.Count}, at most {MaxTerms}",
        _ => null,
    };

    /// <returns>The matching messages (with their chats), and whether there are older ones after them.</returns>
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
            // Case is left to the database: SQLite's lower() only knows the English letters, so anything else (such as
            // É) has to be compared as it is there to be found.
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
