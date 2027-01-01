using Microsoft.AspNetCore.Hosting;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>The container healthcheck calls /health: production has to have it too (not only Development), without details.</summary>
public sealed class HealthTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Theory]
    [InlineData("/health")]
    [InlineData("/alive")]
    public async Task Health_endpoints_exist_in_production(string path)
    {
        using var production = fx.WithWebHostBuilder(b => b.UseEnvironment("Production"));

        var resp = await production.CreateClient().GetAsync(path, TestContext.Current.CancellationToken);

        resp.EnsureSuccessStatusCode();
        Assert.Equal("Healthy", await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>/version returns the version stamped in at build time (version + 7-character commit), in production as well and without a key.</summary>
    [Fact]
    public async Task Version_endpoint_reports_build_version()
    {
        using var production = fx.WithWebHostBuilder(b => b.UseEnvironment("Production"));

        var resp = await production.CreateClient().GetAsync("/version", TestContext.Current.CancellationToken);

        resp.EnsureSuccessStatusCode();
        Assert.Matches(@"^\d+\.\d+\.\d+.*\+[0-9a-f]{7}$", await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
