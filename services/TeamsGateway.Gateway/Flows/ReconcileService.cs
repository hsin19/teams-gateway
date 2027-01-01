using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Slow update: regularly rescans the subscribed chats' recent messages and stores the edits / deletions that were
/// missed (not every edit is pushed).
/// It relies on the upsert by version, which only updates the same id with a higher version, so a rescan is cheap.
/// </summary>
public sealed class ReconcileService(
    IServiceProvider services,
    IOptions<GatewayOptions> options,
    ILogger<ReconcileService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = options.Value.ReconcileMinutes;
        if (minutes <= 0)
            return;
        var interval = TimeSpan.FromMinutes(minutes);

        if (!await DelayAsync(interval, stoppingToken)) // the first round waits an interval too, to let the startup backfill go first
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAllAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reconcile failed");
            }
            if (!await DelayAsync(interval, stoppingToken))
                break;
        }
    }

    internal async Task ReconcileAllAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        var chatsvc = scope.ServiceProvider.GetRequiredService<ChatsvcClient>();
        var ingestor = scope.ServiceProvider.GetRequiredService<MessageIngestor>();
        var metrics = scope.ServiceProvider.GetRequiredService<GatewayMetrics>();

        var window = DateTimeOffset.UtcNow - TimeSpan.FromHours(options.Value.ReconcileWindowHours);
        List<string> ids;
        await using (var db = await factory.CreateDbContextAsync(ct))
            ids = await db.Conversations.Where(c => c.Subscribed).Select(c => c.Id).ToListAsync(ct);

        foreach (var id in ids)
        {
            try
            {
                await ReconcileOneAsync(id, window, chatsvc, ingestor, metrics, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reconciling {Conversation} failed", id);
            }
        }
    }

    private async Task ReconcileOneAsync(
        string id, DateTimeOffset window, ChatsvcClient chatsvc, MessageIngestor ingestor, GatewayMetrics metrics, CancellationToken ct)
    {
        var history = await chatsvc.GetHistoryAsync(id, window, maxMessages: 1000, ct);
        var changed = 0;
        foreach (var item in history.OrderBy(h => h.Dto.Time))
        {
            var result = await ingestor.UpsertAsync(item.Dto, item.Raw, publish: true, ct);
            metrics.Delivered(IngestSource.Reconcile, result, item.Dto);
            if (result is IngestResult.Updated)
                changed++;
            else if (result is IngestResult.Inserted) // a new message that only a slow update found = both Trouter and polling missed it
                logger.LogWarning("Trouter missed a message, caught by reconcile: {Conversation} message {MessageId} ({Time:u}, {From})",
                    id, item.Dto.Id, item.Dto.Time, item.Dto.FromName);
        }
        if (changed > 0)
            logger.LogInformation("Reconciled {Conversation}: {Changed} edits / deletions", id, changed);
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
