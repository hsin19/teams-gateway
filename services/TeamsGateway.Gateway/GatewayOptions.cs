namespace TeamsGateway.Gateway;

/// <summary>The <c>Gateway</c> settings section.</summary>
public sealed class GatewayOptions
{
    /// <summary>The display name messages are sent under.</summary>
    public string DisplayName { get; set; } = "teams-gateway";

    /// <summary>
    /// The time zone of the times MCP tools print: a UTC offset (<c>+08:00</c>) or an IANA name (<c>Asia/Taipei</c>); a
    /// tool's <c>timezone</c> parameter overrides it.
    /// An IANA name needs time zone data on the host. The deployed chiseled image may not have it, and then the name is
    /// not found, so an offset is the safest.
    /// </summary>
    public string McpTimeZone { get; set; } = "UTC";

    /// <summary>
    /// The token for the <c>/admin</c> endpoints (<c>X-Admin-Token</c>); not set = this way in is closed (ADR 0011).
    /// </summary>
    public string? AdminToken { get; set; }

    /// <summary>
    /// Identities signed in through Cloudflare Access (ADR 0011); without an <c>Issuer</c> they are not accepted.
    /// </summary>
    public CloudflareAccessSettings CloudflareAccess { get; set; } = new();

    /// <summary>
    /// The e-mail addresses that are admins (case-insensitive). It does not matter how they signed in: Cloudflare
    /// Access (or another OIDC provider later) only confirms who it is, and an identity that is not listed gets no
    /// admin role (ADR 0011).
    /// </summary>
    public List<string> SuperAdmins { get; set; } = [];

    /// <summary>
    /// Where SQLite and the DataProtection keys are stored; by default <c>.data</c> under the content root.
    /// </summary>
    public string? DataDir { get; set; }

    /// <summary>
    /// The database (ADR 0008): <c>Gateway:Database:Provider</c>. Read when services are registered at startup; a
    /// change needs a restart.
    /// </summary>
    public DatabaseSettings Database { get; set; } = new();

    /// <summary>
    /// How many days of past messages to backfill when subscribing or starting (search only finds what is stored, ADR
    /// 0016).
    /// </summary>
    public int BackfillDays { get; set; } = 7;

    /// <summary>
    /// Slow update: every this many minutes, rescan the subscribed chats for missed edits and deletions. 0 = off.
    /// </summary>
    public int ReconcileMinutes { get; set; } = 15;

    /// <summary>How many hours of messages a slow update looks back over.</summary>
    public int ReconcileWindowHours { get; set; } = 24;

    /// <summary>
    /// Polling as a safety net: every this many seconds, fetch the subscribed chats' latest messages, for new ones
    /// Trouter did not push. 0 = off.
    /// </summary>
    public int PollSeconds { get; set; } = 20;

    /// <summary>
    /// How many days the internal event log keeps at least: older events are removed once every sink has sent them. An
    /// SSE subscriber disconnected for longer than this starts from now when it reconnects.
    /// A webhook that is further behind than this and still cannot deliver is disabled.
    /// </summary>
    public int EventRetentionDays { get; set; } = 7;

    /// <summary>
    /// The event outlets (ADR 0006): <c>Gateway:Sinks:&lt;name&gt;:Enabled</c>. Only <c>Webhook</c> for now; not set =
    /// on.
    /// A sink that is off does not run, and does not keep the pruner from removing old events. Read when services are
    /// registered at startup; a change needs a restart.
    /// </summary>
    public Dictionary<string, SinkSettings> Sinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsSinkEnabled(string name) => !Sinks.TryGetValue(name, out var sink) || sink.Enabled;

    /// <summary>
    /// Every this many seconds an idle SSE connection gets a heartbeat (which also checks that the API key has not been
    /// revoked). It has to be shorter than the idle timeout of any proxy / NAT in between to keep the connection.
    /// </summary>
    public int SseHeartbeatSeconds { get; set; } = 20;

    /// <summary>
    /// Whether a webhook may call loopback / private networks (turn it on when the subscriber is on the gateway's
    /// machine, network, or Docker network).
    /// Link-local (cloud metadata) is never allowed.
    /// </summary>
    public bool WebhookAllowPrivateNetworks { get; set; }
}

public sealed class CloudflareAccessSettings
{
    /// <summary>
    /// The Zero Trust team domain, such as <c>https://&lt;team&gt;.cloudflareaccess.com</c>: the JWT's <c>iss</c> has
    /// to equal it, and the public keys come from <c>{Issuer}/cdn-cgi/access/certs</c>.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// The Access application's AUD tag. Required once <see cref="Issuer"/> is set: without checking the audience, a
    /// JWT of any other app in the same team would get in.
    /// </summary>
    public string? Audience { get; set; }
}

public sealed class SinkSettings
{
    public bool Enabled { get; set; } = true;
}

public sealed class DatabaseSettings
{
    /// <summary>
    /// <c>Sqlite</c> (the default, for local development) or <c>Postgres</c> (needs <c>ConnectionStrings:gateway</c>).
    /// </summary>
    public DatabaseProvider Provider { get; set; } = DatabaseProvider.Sqlite;
}

public enum DatabaseProvider
{
    Sqlite,
    Postgres,
}
