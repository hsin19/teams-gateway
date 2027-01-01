using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>For tests: the client and dependencies connected to a fake Slack (<see cref="RecordingSlack"/> and other handlers).</summary>
internal static class RelayFakes
{
    public static SlackClient Slack(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance);

    public static SlackBotIdentity Bot(HttpMessageHandler slack) => new(Slack(slack), NullLogger<SlackBotIdentity>.Instance);

    public static SendTracker Sends(HttpMessageHandler slack, MessageLinks links, RelayOptions? options = null) =>
        new(Slack(slack), Bot(slack), links, Options.Create(options ?? new RelayOptions()), NullLogger<SendTracker>.Instance);

    public static HttpClient Gateway(FakeGateway gateway) => new(gateway) { BaseAddress = new Uri("http://gateway.test") };

    /// <summary>The account the gateway is linked to; without a gateway it is never found (no message counts as our own).</summary>
    public static TeamsAccount Account(FakeGateway? gateway = null) =>
        new(new GatewayStatusClient(gateway is null ? new HttpClient() : Gateway(gateway), NullLogger<GatewayStatusClient>.Instance));
}

/// <summary>
/// Fake gateway: records each request (method, path, body) and decides the response (status code + JSON) by "method path"; 200 + <c>{}</c> for anything not set up.
/// </summary>
internal sealed class FakeGateway : HttpMessageHandler
{
    public List<(string Method, string Path, string Body)> Requests { get; } = [];

    /// <summary>"POST /v1/chats/19:a@thread.v2/messages" → (status code, JSON). The path is decoded.</summary>
    public Dictionary<string, (HttpStatusCode Status, string Body)> Responses { get; } = [];

    /// <summary>Decides the response by the whole request (to wait, or to tell apart by method / query); null falls back to <see cref="Responses"/>.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<(HttpStatusCode Status, string Body)?>>? RespondAsync { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method.Method, path, body));
        if (RespondAsync is not null && await RespondAsync(request, cancellationToken) is { } response)
            return new HttpResponseMessage(response.Status) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
        var (status, json) = Responses.TryGetValue($"{request.Method.Method} {path}", out var canned) ? canned : (HttpStatusCode.OK, "{}");
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
