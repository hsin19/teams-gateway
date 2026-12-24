using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.UnitTests;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>Socket Mode 的 envelope、ack 與重連（ADR 0012）。連線本身要真的 Slack，這裡換成 <see cref="FakeWebSocket"/>。</summary>
public class SlackSocketModeTests
{
    [Fact]
    public void Events_envelope_parses_and_acks_with_its_id()
    {
        var envelope = SlackSocketMode.Parse("""
            {"envelope_id":"e1","type":"events_api","accepts_response_payload":false,"retry_attempt":0,
             "payload":{"type":"event_callback","event_id":"Ev1","event":{"type":"app_mention","user":"U1","text":"<@UBOT> hi","ts":"1.2","channel":"C1","thread_ts":"1.1"}}}
            """u8);

        Assert.Equal(("events_api", "e1"), (envelope?.Type, envelope?.EnvelopeId));
        var mention = envelope!.Payload!.Value.Deserialize(SlackJsonContext.Default.EventCallback)!.Event!;
        Assert.Equal(("app_mention", "U1", "C1", "1.1"), (mention.Type, mention.User, mention.Channel, mention.ThreadTs));
        Assert.Equal("""{"envelope_id":"e1"}""", Encoding.UTF8.GetString(SlackSocketMode.Ack("e1")));
    }

    [Fact]
    public void Button_payload_parses()
    {
        var envelope = SlackSocketMode.Parse("""
            {"envelope_id":"e2","type":"interactive","payload":{"type":"block_actions","user":{"id":"U1"},"channel":{"id":"C1"},
             "response_url":"https://hooks.slack.com/actions/T/1/x","actions":[{"action_id":"send","value":"C1|1.2|"}]}}
            """u8);

        var click = envelope!.Payload!.Value.Deserialize(SlackJsonContext.Default.BlockActionsPayload)!;
        Assert.Equal(("U1", "https://hooks.slack.com/actions/T/1/x", "send", "C1|1.2|"),
            (click.User?.Id, click.ResponseUrl, click.Actions![0].ActionId, click.Actions[0].Value));
        Assert.Equal(new SlackSender.MessageRef("C1", "1.2", null), SlackSender.ParseRef(click.Actions[0].Value));
    }

    [Fact]
    public void Disconnect_and_garbage()
    {
        Assert.Equal(("disconnect", "refresh_requested"), (SlackSocketMode.Parse("""{"type":"disconnect","reason":"refresh_requested"}"""u8)?.Type,
            SlackSocketMode.Parse("""{"type":"disconnect","reason":"refresh_requested"}"""u8)?.Reason));
        Assert.Null(SlackSocketMode.Parse("not json"u8));
    }

    // response_url 帶著 bot token 打出去：只接受 Slack 自己的主機
    [Theory]
    [InlineData("https://hooks.slack.com/actions/T/1/x", true)]
    [InlineData("http://hooks.slack.com/actions/T/1/x", false)]
    [InlineData("https://hooks.slack.com.evil.example/x", false)]
    [InlineData("https://evil.example/hooks.slack.com", false)]
    public void Only_slack_response_urls_are_used(string url, bool expected) => Assert.Equal(expected, SlackClient.IsSlackUrl(url));

    // 帶著 bot token 的 client：不是 Slack 的網址一個請求都不能送出去
    [Fact]
    public async Task Response_outside_slack_is_never_sent()
    {
        var slack = new RecordingSlack();

        await RelayFakes.Slack(slack).RespondAsync("https://evil.example/hooks.slack.com", new ResponseUrlRequest(Text: "x"), Ct);

        Assert.Empty(slack.Requests);
    }

    // Slack 要 3 秒內收到 ack，而處理會打 Slack / gateway：前一則還卡著，下一則也要馬上 ack
    [Fact]
    public async Task Envelopes_are_acked_without_waiting_for_the_handler()
    {
        var slack = new RecordingSlack { BeforeRespondAsync = (_, _, ct) => Task.Delay(Timeout.Infinite, ct) };
        var ws = FakeWebSocket.WithMessages("""{"type":"hello"}""", Mention("e1"), Mention("e2"));

        await SocketMode(slack).ReceiveAsync(ws, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["""{"envelope_id":"e1"}""", """{"envelope_id":"e2"}"""], ws.Sent);
    }

    // 連不上時越等越久；連上過（收過 hello）就從短的重新等起
    [Fact]
    public async Task Backoff_grows_until_a_connection_was_greeted()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var socket = SocketMode(new RecordingSlack());
        var connects = 0;
        var waits = new List<double>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => socket.ReconnectAsync(
            async ct => ++connects == 4 && await socket.ReceiveAsync(FakeWebSocket.WithMessages("""{"type":"hello"}"""), ct),
            (delay, ct) =>
            {
                waits.Add(delay.TotalSeconds);
                if (waits.Count == 5)
                    stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            stop.Token));

        Assert.Equal([1, 2, 4, 1, 2], waits);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Mention(string id) => $$"""
        {"envelope_id":"{{id}}","type":"events_api","payload":{"type":"event_callback","event_id":"{{id}}",
         "event":{"type":"app_mention","user":"U1","text":"<@UBOT> hi","ts":"1.2","channel":"C1"} } }
        """;

    private static SlackSocketMode SocketMode(RecordingSlack slack)
    {
        var options = Options.Create(new RelayOptions());
        var gateway = new FakeGateway();
        var sender = new SlackSender(
            RelayFakes.Slack(slack),
            new GatewaySendClient(RelayFakes.Gateway(gateway), NullLogger<GatewaySendClient>.Instance),
            new GatewayStatusClient(RelayFakes.Gateway(gateway), NullLogger<GatewayStatusClient>.Instance),
            RelayFakes.Sends(slack, new MessageLinks()),
            RelayFakes.Bot(slack),
            options,
            NullLogger<SlackSender>.Instance);
        return new SlackSocketMode(RelayFakes.Slack(slack), sender, options, NullLogger<SlackSocketMode>.Instance);
    }
}
