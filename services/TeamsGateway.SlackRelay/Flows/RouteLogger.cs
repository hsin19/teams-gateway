using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Prints every route at startup as "Teams chat name → Slack channel name". The settings only have ids (names change,
/// ids do not), so these log lines are where to check which id is which group / channel. When a name cannot be found
/// only the id is printed, which does not affect relaying.
/// </summary>
public sealed class RouteLogger(
    GatewayStatusClient gateway,
    SlackClient slack,
    IOptions<RelayOptions> options,
    ILogger<RouteLogger> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var opts = options.Value;
        // RelayWorker logs the warnings about incomplete / duplicate routes, so they are not repeated here.
        var routes = RouteTable.Build(opts.Slack.Routes, NullLogger.Instance);
        if (routes.Count == 0 && opts.Slack.DefaultChannel is null)
            return; // RelayWorker logs an error and does not start

        try
        {
            var topics = await gateway.GetChatTopicsAsync(ct);
            var channelNames = new Dictionary<string, string>();
            foreach (var channel in routes.Values.Append(opts.Slack.DefaultChannel).OfType<string>().Distinct())
                if (await slack.GetChannelNameAsync(channel, ct) is { } name)
                    channelNames[channel] = name;

            foreach (var (teams, slackChannel) in Describe(routes, opts.Slack.DefaultChannel, topics, channelNames))
                logger.LogInformation("Route: {Teams} → {Slack}", teams, slackChannel);

            // The list of chats is there but does not have this id: most likely a typo in the id, or the account is not
            // in this group.
            if (topics is not null)
                foreach (var chat in routes.Keys.Where(c => !topics.ContainsKey(c)))
                    logger.LogWarning("Routed Teams chat {Chat} is not in the account's chat list (wrong id, or the account is not in that chat?)", chat);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Looking up route names failed; skipping");
        }
    }

    /// <summary>
    /// Each route's (Teams label, Slack label): <c>name (id)</c> when there is a name, otherwise just the id.
    /// With Routes, only the chats in them are subscribed and DefaultChannel is not used, so DefaultChannel is only
    /// listed without Routes.
    /// </summary>
    internal static IEnumerable<(string Teams, string Slack)> Describe(
        IReadOnlyDictionary<string, string> routes, string? defaultChannel,
        IReadOnlyDictionary<string, string?>? topics, IReadOnlyDictionary<string, string> channelNames)
    {
        string TeamsLabel(string chat) => topics?.GetValueOrDefault(chat) is { } topic ? $"{topic} ({chat})" : chat;
        string SlackLabel(string channel) => channelNames.TryGetValue(channel, out var name) ? $"#{name} ({channel})" : channel;

        foreach (var (chat, channel) in routes)
            yield return (TeamsLabel(chat), SlackLabel(channel));
        if (routes.Count == 0 && defaultChannel is not null)
            yield return ("all chats", SlackLabel(defaultChannel));
    }
}
