using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// The admin token (<c>X-Admin-Token</c> equal to <c>Gateway:AdminToken</c>): for calling <c>/admin</c> from inside the
/// deployment (bootstrap, creating keys); gives <see cref="GatewayRoles.Admin"/>. Without <c>Gateway:AdminToken</c>
/// this way in is closed, and no value is accepted.
/// </summary>
public sealed class AdminTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IOptions<GatewayOptions> gateway)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string HeaderName = "X-Admin-Token";

    private readonly string? _adminToken = gateway.Value.AdminToken;

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (string.IsNullOrEmpty(_adminToken) || !Request.Headers.TryGetValue(HeaderName, out var provided))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (!FixedTimeEquals(provided.ToString(), _adminToken))
            return Task.FromResult(AuthenticateResult.Fail("Wrong admin token"));

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "admin-token"), new Claim(ClaimTypes.Role, GatewayRoles.Admin)],
            Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
