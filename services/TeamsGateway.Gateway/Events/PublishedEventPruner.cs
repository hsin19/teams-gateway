using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// Cleans the internal event log regularly (ADR 0006): only removes events older than <c>EventRetentionDays</c> that
/// every enabled sink has sent, so nothing is lost when a receiver is down for days. The messages themselves are in
/// <c>MessageEvents</c>, so the log need not be kept forever.
/// An SSE cursor is at the client, unknown to the gateway: a subscriber disconnected for longer than the retention
/// starts from now when it reconnects.
/// </summary>
public sealed class PublishedEventPruner(
    IDbContextFactory<GatewayDbContext> factory,
    IEnumerable<IEventSink> sinks,
    IOptions<GatewayOptions> options,
    ILogger<PublishedEventPruner> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(options.Value.EventRetentionDays);
                var deleted = await PruneAsync(factory, sinks, cutoff, stoppingToken);
                if (deleted > 0)
                    logger.LogInformation("Pruned {Count} events published before {Cutoff:u} that every sink has delivered", deleted, cutoff);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Pruning old events failed");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Deletes the events older than <paramref name="cutoff"/> whose number is also below everything a sink has yet to
    /// send, and returns how many.
    /// </summary>
    internal static async Task<int> PruneAsync(
        IDbContextFactory<GatewayDbContext> factory, IEnumerable<IEventSink> sinks, DateTimeOffset cutoff, CancellationToken ct)
    {
        long? floor = null;
        foreach (var sink in sinks)
            if (await sink.OldestPendingAsync(ct) is { } pending)
                floor = floor is { } f ? Math.Min(f, pending) : pending;

        await using var db = await factory.CreateDbContextAsync(ct);
        var old = db.PublishedEvents.Where(e => e.PublishedAt < cutoff);
        if (floor is { } keepFrom)
            old = old.Where(e => e.Seq < keepFrom);
        return await old.ExecuteDeleteAsync(ct);
    }
}
