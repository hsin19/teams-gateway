namespace TeamsGateway.SlackRelay.Flows;

/// <summary>轉送路由（<c>Relay:Slack:Routes</c>）：Teams 對話 id → Slack 頻道 id。</summary>
internal static class RouteTable
{
    /// <summary>worker 要不要啟動、<c>/health</c> 算不算在轉送，用同一個條件。</summary>
    internal static bool HasDestination(RelayOptions.SlackSettings slack, Dictionary<string, string> routes) =>
        !string.IsNullOrWhiteSpace(slack.BotToken) && (slack.DefaultChannel is not null || routes.Count > 0);

    /// <summary>
    /// Routes → 對照表。同一個 Teams 對話設了兩次以後面為準並警告（用 ToDictionary 會丟例外、整個 relay 起不來），
    /// 缺 chat / channel 的略過。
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
