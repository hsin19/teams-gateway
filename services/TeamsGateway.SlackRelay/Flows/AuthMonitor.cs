using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Polls the health of the gateway's Teams authentication, and when it turns from working to failing, alerts every
/// channel once that the sync is interrupted.
/// Only this once (no flooding the channels, nothing on recovery either); it only counts after enough failures in a
/// row, to avoid false alarms from a network hiccup.
/// </summary>
public sealed class AuthMonitor(
    GatewayStatusClient status,
    SlackClient slack,
    IOptions<RelayOptions> options,
    ILogger<AuthMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(2);
    private const int FailuresBeforeAlert = 2; // alert only after N failures in a row

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var channels = AlertChannels(options.Value.Slack);
        if (channels.Count == 0)
            return; // no channel to alert, nothing to monitor

        var gate = new AuthAlertGate(FailuresBeforeAlert);

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { break; }

            var ok = await status.IsTeamsAuthOkAsync(ct);
            if (gate.Observe(ok))
                await AlertAsync(channels, ct);
        }
    }

    internal async Task AlertAsync(IReadOnlyList<string> channels, CancellationToken ct)
    {
        const string text =
            ":warning: *Teams sync interrupted*\n" +
            "The gateway's Teams sign-in has stopped working (usually the login cookie expired or the account was signed out), " +
            "so this channel won't receive new Teams messages until the cookie is re-imported.";

        logger.LogWarning("Teams auth failed; posting a sync-interrupted alert to {Count} channel(s)", channels.Count);
        foreach (var channel in channels)
        {
            try
            {
                await slack.PostMessageAsync(channel, text, teamsId: null, version: null, images: [], ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Posting the sync-interrupted alert to {Channel} failed", channel);
            }
        }
    }

    /// <summary>Every channel to alert = the channels in Routes + DefaultChannel, without duplicates.</summary>
    private static List<string> AlertChannels(RelayOptions.SlackSettings slack)
    {
        var channels = new HashSet<string>(slack.Routes.Select(r => r.Channel));
        if (!string.IsNullOrWhiteSpace(slack.DefaultChannel))
            channels.Add(slack.DefaultChannel);
        channels.RemoveWhere(string.IsNullOrWhiteSpace);
        return [.. channels];
    }
}

/// <summary>
/// The gate for alerts: takes a series of observations of whether the authentication works, and returns true once, only
/// when it worked before and then failed often enough in a row.
/// null (unknown / the gateway is unreachable) changes nothing; a recovery resets it, and the next interruption gets
/// through once again.
/// </summary>
public sealed class AuthAlertGate(int failuresBeforeAlert)
{
    private bool _seenOk;
    private bool _alerted;
    private int _failStreak;

    public bool Observe(bool? ok)
    {
        if (ok is null)
            return false; // unknown: the state stays

        if (ok.Value)
        {
            _seenOk = true;
            _failStreak = 0;
            _alerted = false; // recovered: the next interruption gets through once again
            return false;
        }

        if (!_seenOk)
            return false; // never succeeded so far (still in bootstrap), so a failure is no "interruption"

        if (++_failStreak >= failuresBeforeAlert && !_alerted)
        {
            _alerted = true;
            return true;
        }
        return false;
    }
}
