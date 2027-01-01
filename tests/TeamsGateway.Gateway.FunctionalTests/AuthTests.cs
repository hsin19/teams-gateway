using System.Net;
using System.Net.Http.Json;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>The auth gate over HTTP: /v1 needs an API key, /admin an admin token.</summary>
public sealed class AuthTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Fact]
    public async Task V1_without_api_key_is_401()
    {
        // No key → the filter stops it first, and the handler (which would call chatsvc) never runs
        var resp = await fx.CreateClient().GetAsync("/v1/chats", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    // An API key is only for the API: an identity, without admin
    [Fact]
    public async Task Api_key_cannot_use_admin()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);
        var resp = await client.GetAsync("/admin/api-keys", ct);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Admin_without_token_is_401()
    {
        var resp = await fx.CreateClient().PostAsJsonAsync(
            "/admin/api-keys", new { name = "x" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Auth_refresh_without_cookies_reports_why()
    {
        // Forced refresh: without cookies it should say plainly that it can't (502 + the reason), not 500
        var resp = await fx.CreateAdminClient().PostAsync("/admin/auth/refresh", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        Assert.Contains("No login cookie imported yet", await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
