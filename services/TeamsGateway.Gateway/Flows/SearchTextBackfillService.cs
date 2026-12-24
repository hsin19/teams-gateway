using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// 替還沒有 <see cref="MessageEvent.SearchText"/> 的訊息（加這個欄位之前存的）補上，啟動後在背景跑一次。
/// 要解析 HTML，SQL 算不出來，所以不放在 migration 裡。沒補完就重啟，下次接著補。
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
        string? before = null; // 補到哪了：每批都從最新的找起的話，要一路跳過補好的，訊息越多越慢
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
                // 讀出來之後那則可能剛被編輯、已經寫了新的：只補還是空的
                await db.MessageEvents.Where(m => m.Id == message.Id && m.SearchText == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.SearchText, text), ct);
            }
            await transaction.CommitAsync(ct);
            filled += pending.Count;
            before = pending[^1].Id;
        }
    }
}
