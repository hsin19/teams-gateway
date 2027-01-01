using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Fills in <see cref="MessageEvent.SearchText"/> for the messages that have none (stored before the column was added),
/// once in the background after startup.
/// It has to parse HTML, which SQL cannot do, so it is not in a migration. If a restart comes before it is done, the
/// next run continues.
/// </summary>
public sealed class SearchTextBackfillService(IDbContextFactory<GatewayDbContext> factory, ILogger<SearchTextBackfillService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var filled = await FillAsync(stoppingToken);
            if (filled > 0)
                logger.LogInformation("Prepared {Count} stored messages for search", filled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Preparing stored messages for search failed; older messages won't be found until the next start");
        }
    }

    internal async Task<int> FillAsync(CancellationToken ct, int batch = 200)
    {
        var filled = 0;
        string? before = null; // how far it got: if each batch searched from the newest, it would have to skip all that are done, slower with every message
        while (true)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var missing = db.MessageEvents.AsNoTracking().Where(m => m.SearchText == null);
            if (before is not null)
                missing = missing.Where(m => string.Compare(m.Id, before) < 0);
            var pending = await missing.OrderByDescending(m => m.Id).Take(batch).ToListAsync(ct);
            if (pending.Count == 0)
                return filled;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            foreach (var message in pending)
            {
                var text = StoredMessages.SearchTextOf(StoredMessages.ToDto(message));
                // The message may have been edited after it was read, with a new text written already: only fill in one
                // that is still empty.
                await db.MessageEvents.Where(m => m.Id == message.Id && m.SearchText == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.SearchText, text), ct);
            }
            await transaction.CommitAsync(ct);
            filled += pending.Count;
            before = pending[^1].Id;
        }
    }
}
