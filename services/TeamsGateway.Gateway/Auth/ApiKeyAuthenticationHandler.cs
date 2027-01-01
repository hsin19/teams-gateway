using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// An API key (<c>Authorization: Bearer tgw_...</c> or <c>X-Api-Key</c>). A known key gets
/// <see cref="GatewayRoles.Api"/>, one that is not read-only also <see cref="GatewayRoles.Send"/>, along with the chats
/// it can touch (<see cref="ChatAccess"/>) and the key's id (<see cref="CurrentUser.ApiKeyId"/>: SSE checks that it has
/// not been revoked, and webhooks are kept apart by key).
/// Anything that does not start with <c>tgw_</c> is not its business (NoResult) and is left to the other schemes.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiKeyService keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string KeyIdClaim = "api_key_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var raw = ExtractKey(Request);
        if (raw is null || !raw.StartsWith(ApiKeyService.Prefix, StringComparison.Ordinal))
            return AuthenticateResult.NoResult();

        var key = await keys.ValidateAsync(raw, Context.RequestAborted);
        if (key is null)
            return AuthenticateResult.Fail("Unknown or revoked API key");

        var identity = new ClaimsIdentity(
            [
                new Claim(KeyIdClaim, key.Id.ToString()),
                new Claim(ClaimTypes.Name, key.Name),
                new Claim(ClaimTypes.Role, GatewayRoles.Api),
            ],
            Scheme.Name);
        if (!key.ReadOnly)
            identity.AddClaim(new Claim(ClaimTypes.Role, GatewayRoles.Send));
        identity.AddClaims(ChatAccess.ClaimsFor(key.Chats));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    private static string? ExtractKey(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth["Bearer ".Length..].Trim();
        var header = request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrEmpty(header) ? null : header;
    }
}
