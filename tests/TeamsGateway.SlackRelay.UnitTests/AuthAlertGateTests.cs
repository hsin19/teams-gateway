using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;

namespace TeamsGateway.SlackRelay.UnitTests;

public class AuthAlertGateTests
{
    // Threshold 2: lets an alert through only after two failures in a row
    private static AuthAlertGate Gate() => new(failuresBeforeAlert: 2);

    [Fact]
    public void Healthy_never_alerts()
    {
        var gate = Gate();
        Assert.False(gate.Observe(true));
        Assert.False(gate.Observe(true));
    }

    [Fact]
    public void Alerts_once_on_ok_to_failed_transition()
    {
        var gate = Gate();
        Assert.False(gate.Observe(true));   // healthy
        Assert.False(gate.Observe(false));  // 1st failure, below the threshold
        Assert.True(gate.Observe(false));   // 2nd failure → alert
        Assert.False(gate.Observe(false));  // still failing, no further alert
        Assert.False(gate.Observe(false));
    }

    [Fact]
    public void Never_ok_is_bootstrap_not_an_outage()
    {
        var gate = Gate();
        Assert.False(gate.Observe(false));
        Assert.False(gate.Observe(false));
        Assert.False(gate.Observe(false));
    }

    [Fact]
    public void Transient_blip_below_threshold_does_not_alert()
    {
        var gate = Gate();
        gate.Observe(true);
        Assert.False(gate.Observe(false)); // only dropped once
        Assert.False(gate.Observe(true));  // healthy again
    }

    [Fact]
    public void Second_outage_after_recovery_alerts_again()
    {
        var gate = Gate();
        gate.Observe(true);
        gate.Observe(false);
        Assert.True(gate.Observe(false));  // first interruption
        gate.Observe(true);                // recovered
        gate.Observe(false);
        Assert.True(gate.Observe(false));  // second interruption, alerts again
    }

    [Fact]
    public void Unknown_does_not_change_state_or_alert()
    {
        var gate = Gate();
        gate.Observe(true);
        Assert.False(gate.Observe(null));   // unknown
        Assert.False(gate.Observe(false));  // 1st failure
        Assert.False(gate.Observe(null));   // unknown doesn't count
        Assert.True(gate.Observe(false));   // 2nd failure → alert
    }
}
