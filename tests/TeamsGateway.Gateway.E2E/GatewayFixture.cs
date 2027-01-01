using System.Net.Http.Headers;

namespace TeamsGateway.Gateway.E2E;

/// <summary>
/// Points at a running gateway (the local one by default; CI points it at the deployment).
/// All settings come from environment variables, so the same tests can run against localhost or production.
/// Without <c>GATEWAY_API_KEY</c> there is no live target, and <see cref="LiveFactAttribute"/> skips every test.
/// </summary>
public sealed class GatewayFixture : IDisposable
{
    public string BaseUrl => GatewayTarget.BaseUrl;
    public string? ApiKey => GatewayTarget.ApiKey;

    /// <summary>The chat for the send round trip; defaults to the self-test group, which has only this account in it, so no real group is disturbed.</summary>
    public string Chat { get; } =
        Environment.GetEnvironmentVariable("TEAMS_E2E_CHAT") ?? "19:00000000000000000000000000000000@thread.v2";

    public HttpClient Client { get; }

    public GatewayFixture()
    {
        // Longer than the gateway's total resilience limit for calls to Teams (30 seconds by default): only then does the gateway's
        // error get through when Teams is slow or failing. Otherwise both give up at once, and the client's timeout doesn't say which part broke
        Client = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        if (!string.IsNullOrWhiteSpace(ApiKey))
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
    }

    public void Dispose() => Client.Dispose();
}

/// <summary>Which gateway to call (environment variables), shared by the fixture, <see cref="LiveFactAttribute"/> and <see cref="MinGatewayVersionAttribute"/> (public because xunit reads <c>Configured</c> by reflection).</summary>
public static class GatewayTarget
{
    public static string BaseUrl { get; } = Environment.GetEnvironmentVariable("GATEWAY_BASE_URL") ?? "http://localhost:5199";
    public static string? ApiKey { get; } = Environment.GetEnvironmentVariable("GATEWAY_API_KEY");
    public static bool Configured => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>The target's version (<c>/version</c>, no API key needed), read once per test run; null if it can't be read.</summary>
    public static Lazy<Task<Version?>> Version { get; } = new(FetchVersionAsync);

    /// <summary>
    /// <c>0.6.1+9028dee</c> from <c>/version</c> → 0.6.1 (for a pre-release, only the leading numbers).
    /// A local build (<c>0.0.0-dev</c>) is no released version, so like an unreadable one it gives null, and the version minimum doesn't apply.
    /// </summary>
    internal static Version? ParseVersion(string text)
    {
        var core = text.Split('+')[0].Trim();
        return !core.EndsWith("-dev", StringComparison.Ordinal) && System.Version.TryParse(core.Split('-')[0], out var version) ? version : null;
    }

    private static async Task<Version?> FetchVersionAsync()
    {
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
            return ParseVersion(await http.GetStringAsync("/version"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }
}
