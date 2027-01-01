using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Backfills each subscribed chat once at startup, to store the messages missed while it was down and publish them to
/// subscribers (which also partly covers the gap while Trouter reconnects).
/// </summary>
public sealed class StartupBackfillService(IServiceProvider services, ILogger<StartupBackfillService> logger) : BackgroundService
{
    // The gaps it fills have to be published. A subscriber that reconnects with Last-Event-ID / afterMessage (the
    // relay) catches up from the event log even when it connects late;
    // this wait is for subscribers without a cursor, which start from "now" (the relay's backoff is 30s at most).
    // With polling on, its first round notices that the watermark is behind and backfills the whole stretch first, and
    // this only fetches a little more from the moved watermark (the upsert removes duplicates);
    // with polling off (PollSeconds=0), only this fills the gap of a restart.
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        var backfiller = scope.ServiceProvider.GetRequiredService<Backfiller>();

        List<string> ids;
        await using (var db = await factory.CreateDbContextAsync(stoppingToken))
            ids = await db.Conversations.Where(c => c.Subscribed).Select(c => c.Id).ToListAsync(stoppingToken);

        foreach (var id in ids)
        {
            try
            {
                await backfiller.BackfillAsync(id, publishGap: true, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Startup backfill of {Conversation} failed (login cookies may not be imported yet)", id);
            }
        }
    }
}
