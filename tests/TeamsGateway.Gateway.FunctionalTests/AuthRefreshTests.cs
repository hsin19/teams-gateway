using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>快取裡有一顆還沒過期的 token，但沒有登入 cookie（重換一定失敗）。</summary>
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
    // admin 按 refresh 是要確認 cookie 還能用：回快取的話，cookie 早就死了也照樣回 ok
    [Fact]
    public async Task Refresh_does_not_answer_from_the_cache()
    {
        var response = await fx.CreateAdminClient().PostAsync("/admin/auth/refresh", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }
}
