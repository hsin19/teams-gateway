namespace TeamsGateway.Gateway.Flows;

public static class FlowsExtensions
{
    /// <summary>
    /// Syncs the messages of the subscribed chats into the database: Trouter's live pushes are the main path, and
    /// backfill / polling / slow updates fill in what it misses.
    /// </summary>
    public static void AddGatewayFlows(this IHostApplicationBuilder builder)
    {
        // The gateway's own metrics (how reliable pushes are), exported with ServiceDefaults' OpenTelemetry.
        builder.Services.AddSingleton<GatewayMetrics>();
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(GatewayMetrics.MeterName));

        // Receive a message → write it to the internal event log (PublishedEvents) → the bus says "there is something
        // new" → SSE / each sink reads from its own cursor (ADR 0006).
        builder.Services.AddSingleton<MessageIngestor>();
        builder.Services.AddHostedService<TrouterBackgroundService>();

        // Only follows subscribed chats, and backfills their history when subscribing / starting (search only finds
        // what is stored, ADR 0016).
        builder.Services.AddScoped<Backfiller>();
        builder.Services.AddHostedService<StartupBackfillService>();
        builder.Services.AddHostedService<ReconcileService>(); // slow update: regularly picks up edits / deletions
        builder.Services.AddHostedService<PollService>();      // polling as a safety net: new messages Trouter did not push
        builder.Services.AddHostedService<SearchTextBackfillService>(); // fills in the search text of old messages, then ends
    }
}
