using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// Messages sent by the account the gateway is linked to (from Slack, another API key, or MCP) are marked from_self in the metadata when they are pushed back and posted,
/// so an agent reading the channel can tell that they came from its own side.
/// </summary>
public class RelayFromSelfTests
{
    private const string Conv = "19:x@thread.v2";
    private const string Account = "8:live:gateway";
    private static readonly Dictionary<string, string> Routes = new() { [Conv] = "C1" };

    private static (RelayWorker Worker, RecordingSlack Slack, MessageLinks Links) Build(FakeGateway gateway)
    {
        var slack = new RecordingSlack();
        var links = new MessageLinks();
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            RelayFakes.Slack(slack),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slack, links),
            RelayFakes.Bot(slack),
            RelayFakes.Account(gateway),
            Options.Create(new RelayOptions()),
            NullLogger<RelayWorker>.Instance);
        return (worker, slack, links);
    }

    private static FakeGateway GatewayKnowing(string? account) =>
        new() { Responses = { ["GET /v1/status"] = (HttpStatusCode.OK, JsonSerializer.Serialize(new { teamsAuth = "ok", accountMri = account })) } };

    private static MessageDto Message(string id, string from, string name, long version = 0, bool edited = false) =>
        new(id, Conv, from, name, "Text", "hello", 1, DateTimeOffset.UtcNow, version == 0 ? long.Parse(id) : version, Edited: edited);

    private static JsonElement Payload(RecordingSlack slack, string method, int index = 0) =>
        slack.Requests.Where(r => r.Method == method).ElementAt(index).Body.GetProperty("metadata").GetProperty("event_payload");

    [Fact]
    public async Task Messages_from_the_gateway_account_are_marked_and_others_are_not()
    {
        var (worker, slack, _) = Build(GatewayKnowing(Account));
        var ct = TestContext.Current.CancellationToken;

        await worker.RelayWithRetryAsync(Message("1792640000000", Account, "teams-gateway"), Routes, null, ct);
        await worker.RelayWithRetryAsync(Message("1792640001000", "8:live:bob", "Bob"), Routes, null, ct);

        Assert.True(Payload(slack, "chat.postMessage").GetProperty("from_self").GetBoolean());
        Assert.False(Payload(slack, "chat.postMessage", 1).TryGetProperty("from_self", out _));
    }

    // People choose their own display name: without escaping, calling yourself <!channel> could notify the whole channel
    [Fact]
    public async Task Sender_names_cannot_inject_slack_syntax()
    {
        var (worker, slack, _) = Build(GatewayKnowing(Account));

        await worker.RelayWithRetryAsync(Message("1792640000000", "8:live:bob", "<!channel>"), Routes, null, TestContext.Current.CancellationToken);

        var text = slack.Requests.Single(r => r.Method == "chat.postMessage").Body.GetProperty("text").GetString();
        Assert.StartsWith("*&lt;!channel&gt;*:", text);
    }

    // Slack keeps the old blocks when chat.update has none: a new version without images has to send an explicit empty array, or the old image stays forever
    [Fact]
    public async Task Edits_without_images_clear_the_old_ones()
    {
        var (worker, slack, _) = Build(GatewayKnowing(Account));
        var ct = TestContext.Current.CancellationToken;

        await worker.RelayWithRetryAsync(Message("1792640000000", "8:live:bob", "Bob"), Routes, null, ct);
        await worker.RelayWithRetryAsync(Message("1792640000000", "8:live:bob", "Bob", version: 1792640009000, edited: true) with { Content = "bye" }, Routes, null, ct);

        Assert.Equal(0, slack.Requests.Single(r => r.Method == "chat.update").Body.GetProperty("blocks").GetArrayLength());
    }

    // An update in place rewrites the whole metadata, so without it the mark would be lost
    [Fact]
    public async Task Edits_of_the_gateway_account_messages_stay_marked()
    {
        var (worker, slack, links) = Build(GatewayKnowing(Account));
        links.Remember("1792640000000", "C1", "111.222", "*teams-gateway*:\nhello", 1792640000000);

        await worker.RelayWithRetryAsync(
            Message("1792640000000", Account, "teams-gateway", version: 1792640480711, edited: true), Routes, null, TestContext.Current.CancellationToken);

        Assert.True(Payload(slack, "chat.update").GetProperty("from_self").GetBoolean());
    }

    // A gateway that just started and has no token yet doesn't know the account: leave the mark out for now and ask again later; once known it is remembered and not asked for every message
    [Fact]
    public async Task Account_is_asked_again_until_the_gateway_knows_it_then_remembered()
    {
        var known = false;
        var gateway = new FakeGateway
        {
            RespondAsync = (_, _) => Task.FromResult<(HttpStatusCode, string)?>(
                (HttpStatusCode.OK, JsonSerializer.Serialize(new { teamsAuth = known ? "ok" : "failed", accountMri = known ? Account : null }))),
        };
        var (worker, slack, _) = Build(gateway);
        var ct = TestContext.Current.CancellationToken;

        await worker.RelayWithRetryAsync(Message("1792640000000", Account, "teams-gateway"), Routes, null, ct);
        known = true;
        await worker.RelayWithRetryAsync(Message("1792640001000", Account, "teams-gateway"), Routes, null, ct);
        await worker.RelayWithRetryAsync(Message("1792640002000", Account, "teams-gateway"), Routes, null, ct);

        Assert.False(Payload(slack, "chat.postMessage").TryGetProperty("from_self", out _));
        Assert.True(Payload(slack, "chat.postMessage", 1).GetProperty("from_self").GetBoolean());
        Assert.True(Payload(slack, "chat.postMessage", 2).GetProperty("from_self").GetBoolean());
        Assert.Equal(2, gateway.Requests.Count(r => r.Path == "/v1/status"));
    }
}
