using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// 常駐跑 Trouter 連線：收到「訂閱中對話」的新訊息就去重寫進 DB、publish 給 SSE / webhook。斷線重連，退避。
/// 不支援的類型不收，但要看得出漏了什麼：計數，每種第一次出現時記一筆 log。
/// </summary>
public sealed class TrouterBackgroundService(
    TrouterClient trouter,
    MessageIngestor ingestor,
    GatewayMetrics metrics,
    ILogger<TrouterBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);

    // 推播是一則一則處理的，不用 concurrent
    private readonly HashSet<string> _loggedTypes = [];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ReconnectAsync(ct => trouter.RunAsync(OnMessageAsync, ct), Task.Delay, stoppingToken);

    /// <summary>一直重連：<paramref name="connect"/> 跑到連線結束為止，<paramref name="wait"/> 是兩次之間的等待（測試換掉）。</summary>
    internal async Task ReconnectAsync(
        Func<CancellationToken, Task> connect, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken stoppingToken)
    {
        var delay = TimeSpan.Zero;
        while (!stoppingToken.IsCancellationRequested)
        {
            var connectedAt = DateTimeOffset.UtcNow;
            Exception? error = null;
            try
            {
                await connect(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                error = ex; // 常見是還沒匯入 cookie（換不到 token）
            }

            delay = DelayAfter(delay, DateTimeOffset.UtcNow - connectedAt);
            if (error is null)
                logger.LogInformation("Trouter connection closed; reconnecting in {Delay}", delay);
            else
                logger.LogWarning(error, "Trouter connection dropped; reconnecting in {Delay}", delay);
            try
            {
                await wait(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>這次斷線後等多久：連線撐過 <see cref="StableAfter"/> 才從頭退避，否則在上一次的基礎上加倍。</summary>
    internal static TimeSpan DelayAfter(TimeSpan previous, TimeSpan uptime) =>
        previous == TimeSpan.Zero || uptime >= StableAfter
            ? MinBackoff
            : TimeSpan.FromTicks(Math.Min(previous.Ticks * 2, MaxBackoff.Ticks));

    internal async Task OnMessageAsync(IncomingMessage incoming, CancellationToken ct)
    {
        if (MessageTypes.IsControl(incoming.Message.Type) || !await ingestor.IsSubscribedAsync(incoming.Message.ConversationId, ct))
            return;
        if (!MessageTypes.IsSupported(incoming.Message.Type))
        {
            Skip(incoming.Message);
            return;
        }
        var result = await ingestor.UpsertAsync(incoming.Message, incoming.RawJson, publish: true, ct);
        metrics.Delivered(IngestSource.Trouter, result, incoming.Message);
    }

    private void Skip(MessageDto message)
    {
        var type = message.Type ?? "unknown";
        metrics.Skipped(type);
        // 加人、改群名本來就不轉，不算漏。log 只記類型與 id，不記內容
        if (!MessageTypes.IsThreadActivity(type) && _loggedTypes.Add(type))
            logger.LogWarning("Skipping a message of unsupported type {Type}: {Conversation} message {MessageId} (logged once per type; see teams_gateway.messages.skipped)",
                type, message.ConversationId, message.Id);
    }
}
