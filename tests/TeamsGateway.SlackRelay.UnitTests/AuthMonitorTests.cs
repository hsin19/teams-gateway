using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

public class AuthMonitorTests
{
    // When the alert fails in one channel (Slack rate limits it or can't be reached), the exception must not get out: one in a BackgroundService stops the whole relay.
    // The other channels still get the alert
    [Fact]
    public async Task Alert_failure_on_one_channel_does_not_throw_or_skip_the_rest()
    {
        var slack = new FailFirstSlack();
        var monitor = new AuthMonitor(
            new GatewayStatusClient(new HttpClient(), NullLogger<GatewayStatusClient>.Instance),
            new SlackClient(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance),
            Options.Create(new RelayOptions()),
            NullLogger<AuthMonitor>.Instance);

        await monitor.AlertAsync(["C1", "C2"], TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Calls);
    }

    // A gateway that can't be reached is another problem: treated as failed authentication, restarting the gateway would wrongly report "Teams sync interrupted"
    [Fact]
    public async Task Unreachable_gateway_is_unknown_not_failed()
    {
        var gateway = new FakeGateway { RespondAsync = (_, _) => throw new HttpRequestException("gateway unreachable") };
        var status = new GatewayStatusClient(RelayFakes.Gateway(gateway), NullLogger<GatewayStatusClient>.Instance);

        Assert.Null(await status.IsTeamsAuthOkAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A network error for the first request, success after that.</summary>
    private sealed class FailFirstSlack : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Calls == 1)
                throw new HttpRequestException("Slack unreachable");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"ts":"111.222"}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}
