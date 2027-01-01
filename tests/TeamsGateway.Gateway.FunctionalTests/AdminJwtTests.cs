using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TeamsGateway.Gateway.Auth;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>
/// Cloudflare Access identity JWT (ADR 0011): Access only says who it is; Gateway:SuperAdmins decides on admin.
/// The JWTs are signed with our own RSA key, and a fake handler serves its public key as the certs endpoint. This group sets up only the JWT and no admin token, which also checks that the two ways don't depend on each other.
/// </summary>
public sealed class AdminJwtTests(AdminJwtTests.Fixture fx) : IClassFixture<AdminJwtTests.Fixture>
{
    [Fact]
    public async Task Super_admin_can_use_admin_endpoints()
    {
        var resp = await fx.Get("/admin/api-keys", fx.Token("Owner@Example.com"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode); // email is case-insensitive
    }

    // Cloudflare only says who it is: a successful sign-in that is not on the list is always refused
    [Fact]
    public async Task Signed_in_but_not_a_super_admin_is_403()
    {
        var resp = await fx.Get("/admin/api-keys", fx.Token("someone@example.com"));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // One without an email (such as a service token's JWT) is recognized but matches nothing on the list: an identity without a role
    [Fact]
    public async Task Jwt_without_email_is_403()
    {
        var resp = await fx.Get("/admin/api-keys", fx.Token(email: null));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // A JWT of another Access app in the same team, one signed by another team, an expired one, and one signed with another key identify nobody
    [Theory]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("expired")]
    [InlineData("other-key")]
    public async Task Invalid_jwt_is_401(string what)
    {
        var token = what switch
        {
            "audience" => fx.Token(Fixture.Admin, audience: "another-app"),
            "issuer" => fx.Token(Fixture.Admin, issuer: "https://other-team.cloudflareaccess.com"),
            "expired" => fx.Token(Fixture.Admin, expires: DateTime.UtcNow.AddMinutes(-10)),
            "other-key" => fx.Token(Fixture.Admin, key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = Fixture.KeyId }),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };

        var resp = await fx.Get("/admin/api-keys", token);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    // Without an admin token configured that way in is closed: no token works
    [Fact]
    public async Task Admin_token_is_ignored_when_not_configured()
    {
        var client = fx.CreateClient();
        client.DefaultRequestHeaders.Add(AdminTokenAuthenticationHandler.HeaderName, "");
        var resp = await client.GetAsync("/admin/api-keys", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    public sealed class Fixture : GatewayAppFixture
    {
        public const string Issuer = "https://test-team.cloudflareaccess.com";
        public const string Audience = "test-aud";
        public const string KeyId = "test-key";
        public const string Admin = "owner@example.com";

        private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = KeyId };

        protected override void ConfigureGateway(IWebHostBuilder builder)
        {
            builder.UseSetting("Gateway:AdminToken", "");
            builder.UseSetting("Gateway:CloudflareAccess:Issuer", Issuer + "/"); // a trailing / is ignored
            builder.UseSetting("Gateway:CloudflareAccess:Audience", Audience);
            builder.UseSetting("Gateway:SuperAdmins:0", Admin);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(CloudflareAccess.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new CertsHandler(_key)));
        }

        public string Token(string? email = Admin, string audience = Audience, string issuer = Issuer, DateTime? expires = null, SecurityKey? key = null)
        {
            var now = DateTime.UtcNow;
            var expiresAt = expires ?? now.AddHours(1);
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                IssuedAt = expiresAt.AddHours(-1),
                NotBefore = expiresAt.AddHours(-1),
                Expires = expiresAt,
                Claims = email is null ? null : new Dictionary<string, object> { ["email"] = email },
                SigningCredentials = new SigningCredentials(key ?? _key, SecurityAlgorithms.RsaSha256),
            });
        }

        public Task<HttpResponseMessage> Get(string path, string jwt)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add(CloudflareAccess.HeaderName, jwt);
            return client.GetAsync(path, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Fake <c>{Issuer}/cdn-cgi/access/certs</c>: returns only the public key, in Cloudflare's JWKS format.</summary>
    private sealed class CertsHandler(RsaSecurityKey key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.ToString() != $"{Fixture.Issuer}/cdn-cgi/access/certs")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var p = key.Rsa.ExportParameters(includePrivateParameters: false);
            var json = $$"""{"keys":[{"kid":"{{key.KeyId}}","kty":"RSA","alg":"RS256","use":"sig","e":"{{Base64UrlEncoder.Encode(p.Exponent)}}","n":"{{Base64UrlEncoder.Encode(p.Modulus)}}"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}

/// <summary>Neither an admin token nor a JWT is configured: nobody can use admin.</summary>
public sealed class AdminDisabledTests(AdminDisabledTests.Fixture fx) : IClassFixture<AdminDisabledTests.Fixture>
{
    [Fact]
    public async Task Nobody_can_use_admin_when_nothing_is_configured()
    {
        var client = fx.CreateClient();
        client.DefaultRequestHeaders.Add(AdminTokenAuthenticationHandler.HeaderName, "anything");
        var resp = await client.PostAsJsonAsync("/admin/api-keys", new { name = "x" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    public sealed class Fixture : GatewayAppFixture
    {
        protected override void ConfigureGateway(IWebHostBuilder builder) => builder.UseSetting("Gateway:AdminToken", "");
    }
}
