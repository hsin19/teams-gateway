using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Polling as a safety net: every <c>PollSeconds</c> it fetches the latest messages of each subscribed chat, and stores
/// and publishes the new ones Trouter did not push.
/// A new message found here means that Trouter missed it, which is logged as a warning. Messages from within the last
/// <see cref="Grace"/> are left to Trouter, as polling might otherwise get one a step before the push and raise a false
/// alarm; one that was really missed is picked up in the next round.
/// When a chat's watermark (<see cref="Conversation.SyncedThrough"/>) is further behind than <see cref="Lookback"/>
/// (downtime / sleep / a subscription that just failed), this round cannot reach that stretch, so the whole of it is
/// backfilled and published.
/// </summary>
public sealed class PollService(
    IServiceProvider services,
    IOptions<GatewayOptions> options,
    ILogger<PollService> logger) : BackgroundService
{
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);
    private const int PageSize = 30;
    internal int MaxMessages { get; init; } = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.PollSeconds;
        if (seconds <= 0)
            return;
        var interval = TimeSpan.FromSeconds(seconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Wait one interval first: after a restart, SSE subscribers without a cursor get to reconnect first (those
            // with a Last-Event-ID catch up from the event log however late they connect).
            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await PollAllAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Poll failed");
            }
        }
    }

    /// <summary>
    /// There is no watermark, or it is older than polling looks back: polling cannot fill what is in between, so the
    /// whole stretch has to be backfilled.
    /// </summary>
    internal static bool NeedsBackfill(DateTimeOffset? syncedThrough, DateTimeOffset now) =>
        syncedThrough is not { } synced || synced < now - Lookback;

    internal async Task PollAllAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        var chatsvc = scope.ServiceProvider.GetRequiredService<ChatsvcClient>();
        var ingestor = scope.ServiceProvider.GetRequiredService<MessageIngestor>();
        var backfiller = scope.ServiceProvider.GetRequiredService<Backfiller>();
        var metrics = scope.ServiceProvider.GetRequiredService<GatewayMetrics>();

        List<(string Id, DateTimeOffset? SyncedThrough)> convs;
        await using (var db = await factory.CreateDbContextAsync(ct))
            convs = (await db.Conversations.Where(c => c.Subscribed).Select(c => new { c.Id, c.SyncedThrough }).ToListAsync(ct))
                .Select(c => (c.Id, c.SyncedThrough)).ToList();

        var now = DateTimeOffset.UtcNow;
        foreach (var (id, syncedThrough) in convs)
        {
            try
            {
                await PollOneAsync(id, syncedThrough, now, factory, chatsvc, ingestor, backfiller, metrics, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Polling {Conversation} failed", id);
            }
        }
    }

    private async Task PollOneAsync(
        string id, DateTimeOffset? syncedThrough, DateTimeOffset now, IDbContextFactory<GatewayDbContext> factory,
        ChatsvcClient chatsvc, MessageIngestor ingestor, Backfiller backfiller, GatewayMetrics metrics, CancellationToken ct)
    {
        if (NeedsBackfill(syncedThrough, now))
        {
            logger.LogInformation("{Conversation} was last synced at {Synced:u}, beyond the poll lookback; backfilling the gap", id, syncedThrough);
            await backfiller.BackfillAsync(id, publishGap: true, ct);
            return;
        }

        var recent = await chatsvc.GetHistoryAsync(id, now - Lookback, MaxMessages, ct, PageSize);
        foreach (var item in recent.Where(h => h.Dto.Time < now - Grace).OrderBy(h => h.Dto.Time))
        {
            var result = await ingestor.UpsertAsync(item.Dto, item.Raw, publish: true, ct);
            metrics.Delivered(IngestSource.Poll, result, item.Dto);
            if (result is IngestResult.Inserted)
                logger.LogWarning("Trouter missed a message, caught by poll: {Conversation} message {MessageId} ({Time:u}, {From})",
                    id, item.Dto.Id, item.Dto.Time, item.Dto.FromName);
        }

        if (recent.Count < MaxMessages)
            await Backfiller.MarkSyncedAsync(factory, id, now - Grace, ct);
    }
}
