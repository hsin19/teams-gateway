using Aspire.Hosting;
using Microsoft.Extensions.Hosting;

[assembly: AssemblyFixture(typeof(TeamsGateway.Gateway.FunctionalTests.TestDatabase))]

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>
/// Which DB the tests run on: SQLite by default (a temporary file per fixture). With <c>GATEWAY_TEST_DB=postgres</c>, Aspire starts one Postgres container
/// (after eShop's functional tests; needs Docker; DCP comes from the Aspire CLI bundle the build resolves through dnx, so the Aspire CLI needn't be installed), shared by the whole test run, with a database per fixture.
/// Fixtures can't be injected into each other, so <see cref="GatewayAppFixture"/> takes it from the static <see cref="PostgresConnectionString"/>;
/// an assembly fixture is created before any test.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    private DistributedApplication? _app;

    public static bool UsePostgres { get; } =
        string.Equals(Environment.GetEnvironmentVariable("GATEWAY_TEST_DB"), "postgres", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Postgres server's connection string (without a database name); null with SQLite.</summary>
    public static string? PostgresConnectionString { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (!UsePostgres)
            return;

        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            AssemblyName = typeof(TestDatabase).Assembly.FullName,
            DisableDashboard = true,
        });
        var postgres = builder.AddPostgres("postgres");
        _app = builder.Build();
        await _app.StartAsync();
        // A started container doesn't accept connections yet: wait for Aspire's health check before testing
        await _app.ResourceNotifications.WaitForResourceHealthyAsync(postgres.Resource.Name);
        PostgresConnectionString = await postgres.Resource.GetConnectionStringAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
            return;
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
