using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.UnitTests;

public class TrouterBackoffTests
{
    private static readonly TimeSpan Instant = TimeSpan.FromMilliseconds(200);

    [Fact]
    public void Connection_closed_right_away_keeps_backing_off()
    {
        // Closed normally right after connecting: it can't start over from 0 seconds every time
        var delay = TimeSpan.Zero;
        var delays = new List<TimeSpan>();
        for (var i = 0; i < 7; i++)
            delays.Add(delay = TrouterBackgroundService.DelayAfter(delay, Instant));

        Assert.Equal([5, 10, 20, 40, 80, 120, 120], delays.Select(d => d.TotalSeconds));
    }

    [Fact]
    public void Stable_connection_resets_backoff() =>
        Assert.Equal(TimeSpan.FromSeconds(5), TrouterBackgroundService.DelayAfter(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30)));

    // A normal close by the other side (a refused token, say) has to wait like a lost connection, or it would reconnect in a tight loop
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnecting_always_waits(bool drops)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var service = new TrouterBackgroundService(null!, null!, null!, NullLogger<TrouterBackgroundService>.Instance);
        var connects = 0;
        var waits = new List<double>();

        await service.ReconnectAsync(
            _ => ++connects > 10 ? throw new InvalidOperationException("Reconnected without waiting") // without waiting it would never stop
                : drops ? throw new IOException("dropped") : Task.CompletedTask,
            (delay, _) =>
            {
                waits.Add(delay.TotalSeconds);
                if (waits.Count == 3)
                    stop.Cancel();
                return Task.CompletedTask;
            },
            stop.Token);

        Assert.Equal([5, 10, 20], waits);
        Assert.Equal(3, connects);
    }
}
