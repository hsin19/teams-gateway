using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// The relay's <c>/health</c>: healthy only when it is really relaying, that is, the settings are complete (otherwise
/// the worker does not start) and the event source is connected.
/// With sending on (ADR 0012), Socket Mode has to be connected too: sending is part of the relay's work, so a break has
/// to be visible.
/// Right after startup (not connected yet while it loads the links back from Slack) and between a break and the
/// reconnect it is Unhealthy; how long that may last before something is wrong is up to whoever probes.
/// It does not look at the Slack Web API: a short outage is handled by retrying each message, and does not mean that
/// the relay is broken.
/// </summary>
public sealed class RelayHealthCheck(IEventSource source, ISlackSocket socket, IOptions<RelayOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var slack = options.Value.Slack;
        // The worker logged the warnings about incomplete routes at startup; this runs on every probe, so it does not
        // log them again.
        var routes = RouteTable.Build(slack.Routes, NullLogger.Instance);
        var result = !RouteTable.HasDestination(slack, routes)
            ? HealthCheckResult.Unhealthy("Relay:Slack:BotToken or a channel is not configured; the relay is not relaying")
            : !source.Connected
                ? HealthCheckResult.Unhealthy("Not connected to the event source (gateway)")
                : !string.IsNullOrWhiteSpace(slack.AppToken) && !socket.Connected
                    ? HealthCheckResult.Unhealthy("Not connected to Slack Socket Mode; sending from Slack to Teams is down")
                    : HealthCheckResult.Healthy();
        return Task.FromResult(result);
    }
}
