using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>The routes printed at startup: <c>name (id)</c> when the name can be found, otherwise just the id.</summary>
public class RouteLoggerTests
{
    private const string Chat = "19:aaa@thread.v2";

    [Fact]
    public void Labels_show_names_with_ids()
    {
        var lines = RouteLogger.Describe(
            new Dictionary<string, string> { [Chat] = "C1" }, defaultChannel: null,
            topics: new Dictionary<string, string?> { [Chat] = "teams-gateway test" },
            channelNames: new Dictionary<string, string> { ["C1"] = "teams-test" });

        Assert.Equal(("teams-gateway test (19:aaa@thread.v2)", "#teams-test (C1)"), Assert.Single(lines));
    }

    // The gateway can't find it (null), a 1:1 chat has no name, Slack wasn't given channels:read: all fall back to just the id
    [Fact]
    public void Missing_names_fall_back_to_ids()
    {
        var routes = new Dictionary<string, string> { [Chat] = "C1", ["19:bbb@unq.gbl.spaces"] = "C2" };

        var unknown = RouteLogger.Describe(routes, null, topics: null, channelNames: new Dictionary<string, string>());
        var oneOnOne = RouteLogger.Describe(routes, null,
            topics: new Dictionary<string, string?> { ["19:bbb@unq.gbl.spaces"] = null }, channelNames: new Dictionary<string, string>());

        Assert.Equal([(Chat, "C1"), ("19:bbb@unq.gbl.spaces", "C2")], unknown);
        Assert.Equal([(Chat, "C1"), ("19:bbb@unq.gbl.spaces", "C2")], oneOnOne);
    }

    // With Routes, only the chats in the table are subscribed and DefaultChannel isn't used: it is only listed when there are no Routes
    [Fact]
    public void Default_channel_is_listed_only_without_routes()
    {
        var names = new Dictionary<string, string> { ["C9"] = "teams-test" };

        var withoutRoutes = RouteLogger.Describe(new Dictionary<string, string>(), "C9", null, names);
        var withRoutes = RouteLogger.Describe(new Dictionary<string, string> { [Chat] = "C1" }, "C9", null, names);

        Assert.Equal(("all chats", "#teams-test (C9)"), Assert.Single(withoutRoutes));
        Assert.DoesNotContain(withRoutes, line => line.Slack.Contains("C9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Channel_name_comes_from_conversations_info()
    {
        var slack = new RecordingSlack();
        slack.Responses["conversations.info"] = """{"ok":true,"channel":{"id":"C1","name":"teams-test"}}""";

        Assert.Equal("teams-test", await Client(slack).GetChannelNameAsync("C1", TestContext.Current.CancellationToken));
    }

    // channels:read hasn't been granted (or the channel doesn't exist): returns null, and the caller prints just the id
    [Fact]
    public async Task Channel_name_is_null_without_scope()
    {
        var slack = new RecordingSlack();
        slack.Responses["conversations.info"] = """{"ok":false,"error":"missing_scope"}""";

        Assert.Null(await Client(slack).GetChannelNameAsync("C1", TestContext.Current.CancellationToken));
    }

    private static SlackClient Client(RecordingSlack slack) =>
        new(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance);

    // It is only a log line: if the exception from a failed name lookup got out, the BackgroundService would die and take the whole relay down
    [Fact]
    public async Task Failing_lookup_does_not_fault_the_service()
    {
        var slack = new RecordingSlack { Respond = _ => throw new HttpRequestException("Slack unreachable") };
        var logger = new RouteLogger(
            new GatewayStatusClient(RelayFakes.Gateway(new FakeGateway()), NullLogger<GatewayStatusClient>.Instance), Client(slack),
            Options.Create(new RelayOptions { Slack = { DefaultChannel = "C1" } }), NullLogger<RouteLogger>.Instance);

        await logger.StartAsync(TestContext.Current.CancellationToken);
        await logger.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.NotEmpty(slack.Requests);
    }
}
