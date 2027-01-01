using TeamsGateway.SlackRelay;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// When startup fails, the entry point has to return a non-zero exit code and not let the exception out of Main: in a container dotnet is PID 1,
/// the runtime calls abort() once an exception leaves Main, the kernel doesn't deliver SIGABRT to PID 1, and the process hangs (ADR 0010).
/// </summary>
public class StartupFailureTests
{
    // A setting so wrong that the relay can't start (an unsupported Relay:Source throws while services are registered)
    [Fact]
    public void Entry_point_returns_nonzero_when_startup_fails()
    {
        string[] args = ["--Relay:Source=Nope"];

        var exitCode = typeof(RelayOptions).Assembly.EntryPoint!.Invoke(null, [args]);

        Assert.Equal(1, exitCode);
    }
}
