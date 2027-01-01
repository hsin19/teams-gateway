using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// The identity JWT Cloudflare Access adds to the requests it lets through (<c>Cf-Access-Jwt-Assertion</c>), verified
/// with JwtBearer (ADR 0011).
/// It only authenticates: it makes an identity with an <c>email</c> and gives no roles; <see cref="CurrentUser"/> looks
/// the roles up when they are needed.
/// </summary>
internal static class CloudflareAccess
{
    public const string HeaderName = "Cf-Access-Jwt-Assertion";
    public const string HttpClientName = "cloudflare-access";

    /// <summary>With an Issuer there has to be an Audience; without it the gateway does not start.</summary>
    public static void EnsureValid(CloudflareAccessSettings? settings)
    {
        if (!string.IsNullOrWhiteSpace(settings?.Issuer) && string.IsNullOrWhiteSpace(settings.Audience))
            throw new InvalidOperationException("Gateway:CloudflareAccess:Audience is required when Gateway:CloudflareAccess:Issuer is set");
    }

    public static void Configure(JwtBearerOptions options, CloudflareAccessSettings settings, IHttpClientFactory http)
    {
        var issuer = settings.Issuer!.TrimEnd('/');

        // Keep the JWT's own claim names (email), instead of the long ones in XML namespace style.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = issuer,
            ValidAudience = settings.Audience,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = "email",
        };

        // The public keys are at {Issuer}/cdn-cgi/access/certs. JwtBearer's ConfigurationManager caches them:
        // refreshed every hour, and earlier for an unknown kid (Cloudflare rotates its keys), but once a minute at
        // most.
        options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            $"{issuer}/cdn-cgi/access/certs", new CertsRetriever(), new HttpDocumentRetriever(http.CreateClient(HttpClientName)))
        {
            AutomaticRefreshInterval = TimeSpan.FromHours(1),
            RefreshInterval = TimeSpan.FromMinutes(1),
        };

        options.Events = new JwtBearerEvents
        {
            // Only reads Cloudflare's header: Authorization belongs to API keys, and without this header the request is
            // not this scheme's business.
            OnMessageReceived = context =>
            {
                var token = context.Request.Headers[HeaderName].ToString();
                if (token.Length == 0)
                    context.NoResult();
                else
                    context.Token = token;
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>
    /// The certs endpoint only has the JWKS (not an OIDC discovery document): wrapped in a configuration, so that
    /// JwtBearer's key cache works as usual.
    /// </summary>
    private sealed class CertsRetriever : IConfigurationRetriever<OpenIdConnectConfiguration>
    {
        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel)
        {
            var keys = new JsonWebKeySet(await retriever.GetDocumentAsync(address, cancel));
            var configuration = new OpenIdConnectConfiguration { JsonWebKeySet = keys };
            foreach (var key in keys.GetSigningKeys())
                configuration.SigningKeys.Add(key);
            return configuration;
        }
    }
}
