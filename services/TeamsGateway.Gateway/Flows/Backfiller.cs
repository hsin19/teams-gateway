using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Backfills a chat's past messages into the database. Subscribing fills a whole week; later (after a restart / sleep)
/// it fills the gap from <see cref="Conversation.SyncedThrough"/>.
/// Search only finds what is stored (ADR 0016).
/// </summary>
public sealed class Backfiller(
    ChatsvcClient chatsvc,
    MessageIngestor ingestor,
    GatewayMetrics metrics,
    IDbContextFactory<GatewayDbContext> factory,
    IOptions<GatewayOptions> options,
    ILogger<Backfiller> logger)
{
    internal int MaxMessages { get; init; } = 5000;

    /// <summary>
    /// chatsvc's history may not have a message that was just sent yet: the watermark stays this far behind, and the
    /// next fetch overlaps (the upsert removes duplicates).
    /// </summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// <param name="publishGap">
    /// Whether to publish to subscribers when filling the gap since last time. After a restart, yes (those are live
    /// messages missed while it was down, and would never be passed on otherwise);
    /// filling the whole window on a first subscription never publishes (that is history, and should not flood
    /// subscribers).
    /// </param>
    public async Task BackfillAsync(string conversationId, bool publishGap, CancellationToken ct = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var window = startedAt - TimeSpan.FromDays(options.Value.BackfillDays);
        var (since, isGap) = await ResolveSinceAsync(factory, conversationId, window, ct);

        var publish = publishGap && isGap;
        var history = await chatsvc.GetHistoryAsync(conversationId, since, MaxMessages, ct);
        var stored = 0;
        foreach (var item in history.OrderBy(h => h.Dto.Time))
        {
            var result = await ingestor.UpsertAsync(item.Dto, item.Raw, publish, ct);
            if (result is IngestResult.Unchanged)
                continue;
            stored++;
            if (publish) // a first subscription's history is stored without publishing, so it does not count as delivered
                metrics.Delivered(IngestSource.Backfill, result, item.Dto);
            if (publish && result is IngestResult.Inserted) // a new message found while filling a gap = missed while it was down
                logger.LogWarning("Missed while down, caught by backfill: {Conversation} message {MessageId} ({Time:u}, {From})",
                    conversationId, item.Dto.Id, item.Dto.Time, item.Dto.FromName);
        }

        if (history.Count < MaxMessages)
            await MarkSyncedAsync(factory, conversationId, startedAt - SettleTime, ct);
        else
            logger.LogWarning("Backfill of {Conversation} hit the {Max}-message limit; messages after {Since:u} may still be missing", conversationId, MaxMessages, since);

        logger.LogInformation("Backfilled {Conversation}: fetched {Fetched}, inserted / updated {Stored} (since {Since:u})",
            conversationId, history.Count, stored, since);
    }

    /// <summary>
    /// Where to start from: with a watermark (inside the window), fill the gap from it; otherwise fill the whole window
    /// and only store it (never synced = a first subscription).
    /// </summary>
    internal static async Task<(DateTimeOffset Since, bool IsGap)> ResolveSinceAsync(
        IDbContextFactory<GatewayDbContext> factory, string conversationId, DateTimeOffset window, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var synced = await db.Conversations.Where(c => c.Id == conversationId).Select(c => c.SyncedThrough).FirstOrDefaultAsync(ct);
        return synced is { } s && s > window ? (s, true) : (window, false);
    }

    /// <summary>
    /// Records that this chat is fully synced up to <paramref name="through"/>; only ever moves forward.
    /// </summary>
    internal static async Task MarkSyncedAsync(
        IDbContextFactory<GatewayDbContext> factory, string conversationId, DateTimeOffset through, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var conv = await db.Conversations.FindAsync([conversationId], ct);
        if (conv is null || conv.SyncedThrough >= through)
            return;
        conv.SyncedThrough = through;
        await db.SaveChangesAsync(ct);
    }
}
