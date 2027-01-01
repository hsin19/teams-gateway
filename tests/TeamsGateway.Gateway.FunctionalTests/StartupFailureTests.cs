namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>
/// When startup fails, the entry point has to return a non-zero exit code and not let the exception out of Main: in a container dotnet is PID 1,
/// the runtime calls abort() once an exception leaves Main, the kernel doesn't deliver SIGABRT to PID 1, and the process hangs (ADR 0010).
/// </summary>
public sealed class StartupFailureTests
{
    // The SQLite file's folder doesn't exist, as when /data isn't writable in a deployment, so applying migrations at startup fails
    [Fact]
    public void Entry_point_returns_nonzero_when_the_database_cannot_be_opened()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tgw-startup-" + Guid.NewGuid().ToString("N"));
        string[] args =
        [
            $"--Gateway:DataDir={dir}",
            "--Gateway:Database:Provider=Sqlite",
            $"--ConnectionStrings:gateway=Data Source={Path.Combine(dir, "missing", "gateway.db")}",
        ];

        var exitCode = typeof(Program).Assembly.EntryPoint!.Invoke(null, [args]);

        Assert.Equal(1, exitCode);
    }
}
