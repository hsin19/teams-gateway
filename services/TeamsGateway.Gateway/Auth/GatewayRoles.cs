namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// The roles, which are also authorization policies of the same name (ADR 0011). An endpoint only asks for a role,
/// whichever scheme authenticated the identity;
/// see <see cref="CurrentUser"/> for which identity gets which roles.
/// </summary>
public static class GatewayRoles
{
    /// <summary><c>/admin</c>: create API keys, import login cookies, manage subscriptions.</summary>
    public const string Admin = "admin";

    /// <summary><c>/v1</c>, <c>/mcp</c>: read messages, the event stream, webhooks.</summary>
    public const string Api = "api";

    /// <summary>
    /// Send, edit and delete messages as the linked account (<c>/v1</c> and MCP both need it); a read-only API key does
    /// not have it.
    /// </summary>
    public const string Send = "send";
}

/// <summary>The names of the authentication schemes.</summary>
public static class AuthSchemes
{
    /// <summary>
    /// The default scheme: looks at which header a request has and forwards it to that scheme (see
    /// <see cref="AuthExtensions"/>).
    /// </summary>
    public const string Default = "Gateway";
    public const string ApiKey = "ApiKey";
    public const string AdminToken = "AdminToken";
    public const string CloudflareAccess = "CloudflareAccess";
}
