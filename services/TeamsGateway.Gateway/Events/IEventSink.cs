namespace TeamsGateway.Gateway.Events;

/// <summary>
/// An event outlet (ADR 0006): reads the internal log on from its own cursor → sends → moves the cursor only on
/// success.
/// <c>Gateway:Sinks:&lt;name&gt;:Enabled</c> decides which are on (by default on). SSE, whose cursor is at the client,
/// is not a sink.
/// </summary>
public interface IEventSink
{
    /// <summary>Its name in the settings, such as <c>Webhook</c>.</summary>
    string Name { get; }

    /// <summary>
    /// The lowest number someone has not been sent yet: the pruner keeps it and everything after it, so nothing is lost
    /// when a receiver is down for days. Null when there is nothing to wait for.
    /// </summary>
    Task<long?> OldestPendingAsync(CancellationToken ct);
}
