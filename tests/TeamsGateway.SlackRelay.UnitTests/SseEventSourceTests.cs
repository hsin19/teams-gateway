using System.Net;
using System.Text;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Gateway;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>SSE source (ADR 0006): the cursor, resuming and reconnecting all live here, and the worker gets a stream that never breaks.</summary>
public class SseEventSourceTests
{
    // Just started, without a sequence number: resume after the message the caller gives
    [Fact]
    public async Task First_connect_resumes_after_the_given_message()
    {
        var gateway = new ScriptedGateway(Event("7", "100"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await foreach (var _ in Source(gateway).ReadAsync(["19:x@thread.v2"], "T1", cts.Token))
            break;

        var first = gateway.Requests.Single();
        Assert.Equal("T1", first.AfterMessage);
        Assert.Null(first.LastEventId);
        Assert.Equal("19:x@thread.v2", first.Chats);
    }

    // A reconnect gives the last event that was fully handled: the previous one only counts as handled when the caller comes for the next
    [Fact]
    public async Task Reconnects_with_the_last_processed_event_id()
    {
        var gateway = new ScriptedGateway(Event("5", "100") + Event("6", "101"), Event("7", "102"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var ids = new List<string?>();
        await foreach (var evt in Source(gateway).ReadAsync(null, "T1", cts.Token))
        {
            ids.Add(evt.Id);
            if (ids.Count == 3)
                break;
        }

        Assert.Equal(["5", "6", "7"], ids);
        var reconnect = gateway.Requests[1];
        Assert.Equal("6", reconnect.LastEventId);
        Assert.Null(reconnect.AfterMessage); // with a sequence number, afterMessage is no longer used
    }

    private static SseEventSource Source(ScriptedGateway gateway) =>
        new(new GatewayEventStream(new HttpClient(gateway) { BaseAddress = new Uri("http://localhost") }, NullLogger<GatewayEventStream>.Instance),
            NullLogger<SseEventSource>.Instance)
        {
            FirstBackoff = TimeSpan.FromMilliseconds(10),
        };

    private static string Event(string id, string messageId) =>
        $"id: {id}\nevent: message\ndata: {{\"id\":\"{messageId}\",\"conversationId\":\"19:x@thread.v2\",\"sequenceId\":1,\"time\":\"2026-10-21T00:00:00+00:00\"}}\n\n";

    /// <summary>Fake gateway: the nth connection gets the nth body and is then closed; records the resume parameters of each.</summary>
    private sealed class ScriptedGateway(params string[] bodies) : HttpMessageHandler
    {
        public List<(string? LastEventId, string? AfterMessage, string? Chats)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Requests.Add((request.Headers.TryGetValues("Last-Event-ID", out var ids) ? ids.Single() : null, query["afterMessage"], query["chats"]));
            var body = Requests.Count <= bodies.Length ? bodies[Requests.Count - 1] : "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
        }
    }
}
