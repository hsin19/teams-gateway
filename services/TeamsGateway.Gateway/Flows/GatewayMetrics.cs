using System.Diagnostics.Metrics;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

/// <summary>Which path a message came in by.</summary>
public enum IngestSource { Trouter, Poll, Reconcile, Backfill }

/// <summary>
/// The gateway's own metrics (meter <see cref="MeterName"/>). With <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> set they are
/// exported with OpenTelemetry;
/// without a backend, <c>dotnet-counters monitor -n TeamsGateway.Gateway --counters TeamsGateway.Gateway</c> shows the
/// values in the process.
/// They are mostly about how reliable pushes are: how many of other people's new messages Trouter pushed live, and how
/// many needed polling / a slow update / the startup backfill.
/// </summary>
public sealed class GatewayMetrics
{
    public const string MeterName = "TeamsGateway.Gateway";

    private readonly SkypeTokenProvider _tokens;
    private readonly Counter<long> _delivered;
    private readonly Counter<long> _skipped;
    private readonly Histogram<double> _pushLatency;

    public GatewayMetrics(IMeterFactory meterFactory, SkypeTokenProvider tokens)
    {
        _tokens = tokens;
        var meter = meterFactory.Create(MeterName);
        _delivered = meter.CreateCounter<long>(
            "teams_gateway.messages.delivered", unit: "{message}",
            description: "New messages / edits published to subscribers, by source (trouter / poll / reconcile / backfill), change (new / edit) and sender (self / others)");
        _skipped = meter.CreateCounter<long>(
            "teams_gateway.messages.skipped", unit: "{message}",
            description: "Pushed messages in subscribed chats that were dropped because the gateway doesn't support their type, by Teams messagetype");
        _pushLatency = meter.CreateHistogram(
            "teams_gateway.push.latency", unit: "s",
            description: "Delay from send to receipt for new messages pushed by Trouter",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.25, 0.5, 1, 2, 5, 10, 30, 60] });
    }

    /// <summary>
    /// A subscribed chat got a message of an unsupported type, which was not taken: shows which ones are missed, and
    /// whether they are worth supporting.
    /// </summary>
    public void Skipped(string type) => _skipped.Add(1, new KeyValuePair<string, object?>("type", type));

    /// <summary>
    /// Called after a message is stored and sent to subscribers; one without a change (sent again) does not count.
    /// </summary>
    public void Delivered(IngestSource source, IngestResult result, MessageDto message)
    {
        if (result is IngestResult.Unchanged)
            return;
        // Messages sent by this account itself are pushed whether or not the registration is right, so they have to be
        // told apart from other people's to see that pushes are broken.
        var sender = _tokens.Current is { } token && message.From == token.Mri ? "self" : "others";
        _delivered.Add(1,
            new KeyValuePair<string, object?>("source", source.ToString().ToLowerInvariant()),
            new KeyValuePair<string, object?>("change", result is IngestResult.Inserted ? "new" : "edit"),
            new KeyValuePair<string, object?>("sender", sender));
        if (source is IngestSource.Trouter && result is IngestResult.Inserted)
            _pushLatency.Record(Math.Max(0, (DateTimeOffset.UtcNow - message.Time).TotalSeconds),
                new KeyValuePair<string, object?>("sender", sender));
    }
}
