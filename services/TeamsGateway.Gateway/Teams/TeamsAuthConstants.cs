namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// The unofficial endpoints and parameters for personal Teams' (teams.live.com) authentication, see spike/FINDINGS.md.
/// They are reverse engineered from the web version, and Microsoft may change them at any time.
/// </summary>
internal static class TeamsAuthConstants
{
    public const string ClientId = "4b3e8f46-56d3-427f-b1e2-d239b2ea6bca";
    public const string RedirectUri = "https://teams.live.com/v2/authv2";

    public const string Authorize = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
    public const string Token = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    public const string Authz = "https://teams.live.com/api/auth/v2.0/authz/consumer";

    public const string LoginScope = "https://mtsvc.fl.teams.microsoft.com/teams.mt.readwrite openid profile offline_access";
    public const string AuthScope = "https://auth.fl.teams.microsoft.com/teams.auth.readwrite openid profile offline_access";

    public const string UserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36";

    /// <summary>
    /// The version sent with auth / Trouter registration (captured by spike/http_refresh.py and trouter_client.py).
    /// </summary>
    public const string ClientVersion = "1415/26100816141";

    /// <summary>
    /// The version sent with chatsvc requests (<c>x-ms-client-type: cdlworker</c>), from the traffic spike/teams_api.py
    /// captured, different from <see cref="ClientVersion"/>.
    /// Deliberately not unified: chatsvc is verified to work with this value. When a change by Microsoft needs an
    /// update, look at both.
    /// </summary>
    public const string ChatsvcClientVersion = "1415/26082021043";

    /// <summary>Renew the skypetoken once it has less than this left.</summary>
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(10);

    public const string CookieSecureKey = "login-cookies";
}
