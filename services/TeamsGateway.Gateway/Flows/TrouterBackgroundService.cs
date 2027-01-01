using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>
/// Keeps a Trouter connection running: a new message in a subscribed chat is written to the database without duplicates
/// and published to SSE / webhooks. When it breaks it reconnects, with a backoff.
/// Unsupported types are not taken, but what is missed has to be visible: they are counted, and each type is logged the
/// first time it appears.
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

    // Pushes are handled one at a time, so it need not be concurrent.
    private readonly HashSet<string> _loggedTypes = [];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ReconnectAsync(ct => trouter.RunAsync(OnMessageAsync, ct), Task.Delay, stoppingToken);

    /// <summary>
    /// Keeps reconnecting: <paramref name="connect"/> runs until the connection ends, and <paramref name="wait"/> is
    /// the wait between two of them (replaced in tests).
    /// </summary>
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
                error = ex; // usually the cookies have not been imported yet (no token to be had)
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

    /// <summary>
    /// How long to wait after this break: the backoff only starts over when the connection lasted for
    /// <see cref="StableAfter"/>; otherwise it doubles the previous one.
    /// </summary>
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
        // Someone added or a group renamed is never passed on anyway, so it is not a miss. Only the type and the id are
        // logged, not the content.
        if (!MessageTypes.IsThreadActivity(type) && _loggedTypes.Add(type))
            logger.LogWarning("Skipping a message of unsupported type {Type}: {Conversation} message {MessageId} (logged once per type; see teams_gateway.messages.skipped)",
                type, message.ConversationId, message.Id);
    }
}
