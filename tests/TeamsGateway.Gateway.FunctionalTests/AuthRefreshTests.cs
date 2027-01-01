using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>The cache has a token that hasn't expired, but there are no sign-in cookies (getting a new one always fails).</summary>
public sealed class CachedTokenFixture : GatewayAppFixture
{
    protected override void ConfigureGateway(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services => services.AddSingleton(sp =>
            new SkypeTokenProvider(sp.GetRequiredService<SecureStore>(), NullLogger<SkypeTokenProvider>.Instance)
            {
                Current = new SkypeToken("cached", "live:me", DateTimeOffset.UtcNow.AddHours(8)),
            }));
}

public sealed class AuthRefreshTests(CachedTokenFixture fx) : IClassFixture<CachedTokenFixture>
{
    // An admin presses refresh to see whether the cookies still work: answering from the cache would say ok long after they died
    [Fact]
    public async Task Refresh_does_not_answer_from_the_cache()
    {
        var response = await fx.CreateAdminClient().PostAsync("/admin/auth/refresh", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }
}
