using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;

namespace TeamsGateway.SlackRelay.UnitTests;

public class RouteConfigTests
{
    private static RelayOptions.ChannelRoute Route(string chat, string channel) => new() { Chat = chat, Channel = channel };

    // A route repeated in the settings by mistake must not keep the whole relay from starting
    [Fact]
    public void Duplicate_chat_uses_the_last_route()
    {
        var routes = RouteTable.Build([Route("19:a", "C1"), Route("19:b", "C2"), Route("19:a", "C3")], NullLogger.Instance);

        Assert.Equal(new Dictionary<string, string> { ["19:a"] = "C3", ["19:b"] = "C2" }, routes);
    }

    [Fact]
    public void Incomplete_routes_are_skipped()
    {
        var routes = RouteTable.Build([Route("", "C1"), Route("19:a", " "), Route("19:b", "C2")], NullLogger.Instance);

        Assert.Equal(new Dictionary<string, string> { ["19:b"] = "C2" }, routes);
    }
}
