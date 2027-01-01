using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.E2E;

/// <summary>
/// Canary against a running gateway and a real account: checks that Teams hasn't changed in a way that breaks our communication with it.
/// Runs every day (GitHub cron). A failure means the unofficial API may have changed and needs a look.
/// Without a live target (<c>GATEWAY_API_KEY</c> not set) the whole group is skipped (<see cref="LiveFactAttribute"/>), so ordinary CI never runs it by accident.
/// </summary>
public sealed class CanaryTests(GatewayFixture fx) : IClassFixture<GatewayFixture>
{
    /// <summary>
    /// Listing the chats successfully also proves that the skypetoken exchange works (chatsvc is reachable), that chatsvc's read path works,
    /// and that the response still deserializes into our wire DTO (a Teams schema change blows up here).
    /// </summary>
    [LiveFact]
    public async Task Chats_lists_conversations_with_expected_shape()
    {
        var ct = TestContext.Current.CancellationToken;

        var chats = await fx.Client.GetFromJsonAsync<IReadOnlyList<ConversationDto>>("/v1/chats", ct);

        Assert.NotNull(chats);
        Assert.NotEmpty(chats);
        Assert.All(chats, c => Assert.False(string.IsNullOrWhiteSpace(c.Id)));
    }

    /// <summary>
    /// Connects to SSE first, then sends a message with a unique marker to the self-test group: checks that live push (Trouter → SSE) and send + read back work end to end.
    /// One message covers both, so no more are sent. The gateway has to be subscribed to the self-test group, or its messages never reach the event stream.
    /// </summary>
    [LiveFact]
    public async Task Send_is_pushed_over_sse_and_read_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = $"e2e-canary {Guid.NewGuid():N}";

        // The gateway has fixed the cursor by the time the header arrives, so any later event is sure to be delivered
        using var events = await fx.Client.GetAsync(
            $"/v1/events?chats={Uri.EscapeDataString(fx.Chat)}", HttpCompletionOption.ResponseHeadersRead, ct);
        events.EnsureSuccessStatusCode();
        var pushed = WaitForMessageAsync(await events.Content.ReadAsStreamAsync(ct), marker, ct);

        var send = await fx.Client.PostAsJsonAsync($"/v1/chats/{fx.Chat}/messages", new SendMessageRequest(marker), ct);
        send.EnsureSuccessStatusCode();

        // Polling leaves messages from the last 10 seconds to Trouter (PollService's Grace): what arrives within that time was pushed by Trouter, not picked up by polling
        try
        {
            await pushed.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Message '{marker}' was not pushed over SSE within 10s; Trouter push may be broken (polling would only catch it later)");
        }

        // Teams takes a moment before a write can be read, so poll a few times
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var page = await fx.Client.GetFromJsonAsync<MessagePage>($"/v1/chats/{fx.Chat}/messages?limit=20", ct);
            if (page is not null && page.Messages.Any(m => m.Content == marker))
                return;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        Assert.Fail($"Message '{marker}' was not read back from Teams in time");
    }

    private static async Task WaitForMessageAsync(Stream stream, string marker, CancellationToken ct)
    {
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (item.EventType != EventKinds.Message)
                continue;
            var message = JsonSerializer.Deserialize<MessageDto>(item.Data, JsonSerializerOptions.Web);
            if (message?.Content == marker)
                return;
        }
        throw new InvalidOperationException("SSE stream ended before the message arrived");
    }
}
