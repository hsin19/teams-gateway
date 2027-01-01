namespace TeamsGateway.SlackRelay.Flows;

/// <summary>The routes (<c>Relay:Slack:Routes</c>): Teams chat id → Slack channel id.</summary>
internal static class RouteTable
{
    /// <summary>
    /// Whether the worker starts, and whether <c>/health</c> counts it as relaying, use this same condition.
    /// </summary>
    internal static bool HasDestination(RelayOptions.SlackSettings slack, Dictionary<string, string> routes) =>
        !string.IsNullOrWhiteSpace(slack.BotToken) && (slack.DefaultChannel is not null || routes.Count > 0);

    /// <summary>
    /// Routes → a lookup table. When a Teams chat is set twice the later one counts, with a warning (ToDictionary would
    /// throw, and the whole relay would not start); one without a chat / channel is skipped.
    /// </summary>
    internal static Dictionary<string, string> Build(IEnumerable<RelayOptions.ChannelRoute> routes, ILogger logger)
    {
        var map = new Dictionary<string, string>();
        foreach (var route in routes)
        {
            if (string.IsNullOrWhiteSpace(route.Chat) || string.IsNullOrWhiteSpace(route.Channel))
            {
                logger.LogWarning("Skipping an incomplete route: chat={Chat} channel={Channel}", route.Chat, route.Channel);
                continue;
            }
            if (map.TryGetValue(route.Chat, out var existing) && existing != route.Channel)
                logger.LogWarning("Duplicate route: {Chat} is set to both {First} and {Second}; using the latter", route.Chat, existing, route.Channel);
            map[route.Chat] = route.Channel;
        }
        return map;
    }
}
