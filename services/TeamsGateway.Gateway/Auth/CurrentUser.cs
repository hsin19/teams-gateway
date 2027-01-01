using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// This request's user (scoped): filled in by <see cref="AuthExtensions.UseGatewayAuth"/> after authentication, and
/// injected by authorization and the endpoints (ADR 0011).
/// Roles are only looked up when needed: those the scheme gives itself (API key, admin token) need no lookup. Only for
/// an identity such as an e-mail address, which says who it is but not what it may do, is <see cref="IRoleDirectory"/>
/// asked, when it does not have the role an endpoint wants yet, and only once per request.
/// </summary>
public sealed class CurrentUser(IRoleDirectory directory)
{
    private CancellationToken _requestAborted;
    private IReadOnlySet<string>? _directoryRoles;

    public ClaimsPrincipal Principal { get; private set; } = new();

    /// <summary>The key's id when authenticated with an API key, null for any other identity.</summary>
    public Guid? ApiKeyId =>
        Guid.TryParse(Principal.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaim), out var id) ? id : null;

    public string? Email => Principal.FindFirstValue("email");

    public void Set(ClaimsPrincipal principal, CancellationToken requestAborted)
    {
        Principal = principal;
        _requestAborted = requestAborted;
        _directoryRoles = null;
    }

    public async ValueTask<bool> IsInRoleAsync(string role)
    {
        if (Principal.IsInRole(role))
            return true;
        if (string.IsNullOrEmpty(Email))
            return false;
        _directoryRoles ??= await directory.GetRolesAsync(Email, _requestAborted);
        return _directoryRoles.Contains(role);
    }
}

/// <summary>
/// E-mail → roles. The settings file for now (<see cref="ConfiguredRoleDirectory"/>); could become a database query
/// later.
/// </summary>
public interface IRoleDirectory
{
    ValueTask<IReadOnlySet<string>> GetRolesAsync(string email, CancellationToken ct);
}

/// <summary>The e-mail addresses in <c>Gateway:SuperAdmins</c> (case-insensitive) are admins.</summary>
public sealed class ConfiguredRoleDirectory(IOptions<GatewayOptions> options) : IRoleDirectory
{
    private static readonly IReadOnlySet<string> Admin = new HashSet<string> { GatewayRoles.Admin };
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private readonly HashSet<string> _superAdmins = new(options.Value.SuperAdmins, StringComparer.OrdinalIgnoreCase);

    public ValueTask<IReadOnlySet<string>> GetRolesAsync(string email, CancellationToken ct) =>
        ValueTask.FromResult(_superAdmins.Contains(email) ? Admin : None);
}

/// <summary>The role an endpoint asks for (the policy's name is the same as in <see cref="GatewayRoles"/>).</summary>
public sealed record RoleRequirement(string Role) : IAuthorizationRequirement;

public sealed class RoleRequirementHandler(CurrentUser user, ILogger<RoleRequirementHandler> logger) : AuthorizationHandler<RoleRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, RoleRequirement requirement)
    {
        if (!await user.IsInRoleAsync(requirement.Role))
            return;

        context.Succeed(requirement);
        // What someone who signed in from outside (with an e-mail address) does is logged: who came in with which role.
        if (user.Email is { } email)
            logger.LogInformation("{Email} granted {Role}", email, requirement.Role);
    }
}
