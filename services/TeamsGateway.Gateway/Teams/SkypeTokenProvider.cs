using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TeamsGateway.Gateway.Data;
using static TeamsGateway.Gateway.Teams.TeamsAuthConstants;

namespace TeamsGateway.Gateway.Teams;

/// <summary>A stored login cookie (exported from a browser profile). Only these fields are needed.</summary>
public sealed record LoginCookie(string Name, string Value, string Domain, string? Path);

/// <summary>
/// The skypetoken (for chatsvc / Trouter) and the MT token that comes with it (for the <c>api/mt</c> endpoints, such as
/// finding a name by account).
/// Both last about 8 hours; <see cref="ExpiresAt"/> is the earlier of the two, and they are renewed together.
/// </summary>
public sealed record SkypeToken(string Token, string SkypeId, DateTimeOffset ExpiresAt, string? MtToken = null)
{
    /// <summary>
    /// The account's own MRI: when a message sent by this account is pushed back, its <c>from</c> is this.
    /// </summary>
    public string Mri => $"8:{SkypeId}";
}

/// <summary>
/// Exchanges the login cookies for a skypetoken over pure HTTP, and caches it until it is about to expire. No browser
/// is needed at any point.
/// See spike/FINDINGS.md, "Token (pure HTTP, `http_refresh.py`)".
/// </summary>
public sealed class SkypeTokenProvider(SecureStore secureStore, ILogger<SkypeTokenProvider> logger)
{
    private static readonly string[] CookieDomainHints = ["login.live.com", "login.microsoftonline.com", "live.com", "microsoftonline.com"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private SkypeToken? _cached;

    public SkypeToken? Current { get => _cached; internal set => _cached = value; }

    // The health of the Teams authentication: for /v1/status, so the relay notices that the cookies have expired and
    // alerts.
    public DateTimeOffset? LastSuccessAt { get; private set; }
    public DateTimeOffset? LastFailureAt { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>
    /// The latest exchange for a token succeeded (and none has failed since). Never exchanged = not bootstrapped yet,
    /// which also counts as unhealthy.
    /// </summary>
    public bool Healthy => LastSuccessAt is { } success && (LastFailureAt is not { } failure || success >= failure);

    public async Task<SkypeToken> GetAsync(CancellationToken ct = default)
    {
        if (_cached is { } hit && hit.ExpiresAt - RefreshSkew > DateTimeOffset.UtcNow)
            return hit;

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } hit2 && hit2.ExpiresAt - RefreshSkew > DateTimeOffset.UtcNow)
                return hit2;
            _cached = await MintTrackedAsync(ct);
            logger.LogInformation("Got a new skypetoken: skypeid={SkypeId}, expires {ExpiresAt:u}", _cached.SkypeId, _cached.ExpiresAt);
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forces a new token (for example when chatsvc returns 401). Pass the <paramref name="rejectedToken"/>: when
    /// several requests get a 401 at once and another one has got a new token while this one waited for the lock, that
    /// one is used, instead of each running the whole login again (many requests in a row to login.microsoftonline.com
    /// get throttled).
    /// </summary>
    public async Task<SkypeToken> RefreshAsync(string? rejectedToken = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (CanReuse(_cached, rejectedToken, DateTimeOffset.UtcNow))
                return _cached!;
            _cached = await MintTrackedAsync(ct);
            logger.LogInformation("Forcing a skypetoken refresh: skypeid={SkypeId}", _cached.SkypeId);
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The cached token is not the rejected one and is not about to expire → someone else has just renewed it, no need
    /// to do it again. Without a rejected token (an admin forcing it) it is always renewed.
    /// </summary>
    internal static bool CanReuse(SkypeToken? cached, string? rejectedToken, DateTimeOffset now) =>
        rejectedToken is not null && cached is { } c && c.Token != rejectedToken && c.ExpiresAt - RefreshSkew > now;

    /// <summary>Wraps <see cref="MintAsync"/> and records when it succeeded / failed, for the health status.</summary>
    private async Task<SkypeToken> MintTrackedAsync(CancellationToken ct)
    {
        try
        {
            var token = await MintAsync(ct);
            LastSuccessAt = DateTimeOffset.UtcNow;
            LastError = null;
            return token;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastFailureAt = DateTimeOffset.UtcNow;
            LastError = ex.Message;
            throw;
        }
    }

    private async Task<SkypeToken> MintAsync(CancellationToken ct)
    {
        var cookiesJson = await secureStore.GetAsync(CookieSecureKey, ct)
            ?? throw new InvalidOperationException("No login cookie imported yet (PUT /admin/login-cookies)");

        var container = BuildCookieContainer(cookiesJson);
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = container, UseCookies = true };
        using var http = new HttpClient(handler);
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

        var (verifier, challenge) = Pkce();
        var code = await SilentAuthorizeAsync(http, challenge, ct);

        using var tokenResp = await PostFormAsync(http, Token, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = LoginScope,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["grant_type"] = "authorization_code",
            ["client_info"] = "1",
        }, origin: true, ct);
        var refreshToken = tokenResp.RootElement.GetProperty("refresh_token").GetString()!;
        // This step's own result is the token of the MT (mtsvc) service: keep it for the api/mt endpoints (such as
        // finding names), so it needs no exchange of its own.
        var mtToken = tokenResp.RootElement.GetProperty("access_token").GetString()!;
        var mtExpiresAt = DateTimeOffset.UtcNow.AddSeconds(
            tokenResp.RootElement.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number && expiresIn.TryGetInt32(out var seconds) ? seconds : 3600);

        using var authResp = await PostFormAsync(http, Token, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = AuthScope,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
            ["client_info"] = "1",
        }, origin: true, ct);
        var accessToken = authResp.RootElement.GetProperty("access_token").GetString()!;

        var skype = await AuthzConsumerAsync(http, accessToken, ct);

        await SaveCookiesAsync(container, ct);
        return skype with { MtToken = mtToken, ExpiresAt = skype.ExpiresAt < mtExpiresAt ? skype.ExpiresAt : mtExpiresAt };
    }

    private async Task<string> SilentAuthorizeAsync(HttpClient http, string challenge, CancellationToken ct)
    {
        var url = QueryHelpers.AddQueryString(Authorize, new Dictionary<string, string?>
        {
            ["client_id"] = ClientId,
            ["scope"] = LoginScope,
            ["redirect_uri"] = RedirectUri,
            ["response_mode"] = "fragment",
            ["response_type"] = "code",
            ["prompt"] = "none",
            ["nonce"] = Guid.NewGuid().ToString(),
            ["state"] = Guid.NewGuid().ToString(),
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        });

        for (var hop = 0; hop < 10; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode is not (>= HttpStatusCode.MovedPermanently and < (HttpStatusCode)400))
                throw new InvalidOperationException($"Silent authorization stopped at HTTP {(int)resp.StatusCode} (the login cookie may have expired; import it again)");

            var location = resp.Headers.Location ?? throw new InvalidOperationException("Authorization redirect has no Location");
            var next = new Uri(new Uri(url), location);
            if (next.GetLeftPart(UriPartial.Path).StartsWith(RedirectUri, StringComparison.Ordinal))
            {
                var fragment = QueryHelpers.ParseQuery(next.Fragment.TrimStart('#'));
                if (fragment.TryGetValue("code", out var code))
                    return code.ToString();
                throw new InvalidOperationException($"Authorization returned no code: {string.Join(",", fragment.Keys)}");
            }
            url = next.ToString();
        }
        throw new InvalidOperationException("Too many redirects during silent authorization");
    }

    private static async Task<JsonDocument> PostFormAsync(HttpClient http, string url, Dictionary<string, string> form, bool origin, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        if (origin)
            req.Headers.TryAddWithoutValidation("Origin", "https://teams.live.com");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"POST {url} failed: HTTP {(int)resp.StatusCode}: {Truncate(body)}");
        return JsonDocument.Parse(body);
    }

    private static async Task<SkypeToken> AuthzConsumerAsync(HttpClient http, string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Authz) { Content = new StringContent("", Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {accessToken}");
        req.Headers.TryAddWithoutValidation("x-ms-client-type", "web");
        req.Headers.TryAddWithoutValidation("x-ms-client-version", ClientVersion);
        req.Headers.TryAddWithoutValidation("ms-teams-authz-type", "ExplicitLogin");
        req.Headers.TryAddWithoutValidation("claimschallengecapable", "true");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"authz/consumer failed: HTTP {(int)resp.StatusCode}: {Truncate(body)}");

        using var doc = JsonDocument.Parse(body);
        var st = doc.RootElement.GetProperty("skypeToken");
        return new SkypeToken(
            st.GetProperty("skypetoken").GetString()!,
            st.GetProperty("skypeid").GetString()!,
            DateTimeOffset.UtcNow.AddSeconds(st.GetProperty("expiresIn").GetInt32()));
    }

    private static CookieContainer BuildCookieContainer(string cookiesJson)
    {
        var container = new CookieContainer();
        var cookies = JsonSerializer.Deserialize(cookiesJson, TeamsJsonContext.Default.ListLoginCookie) ?? [];
        foreach (var c in cookies)
        {
            var domain = c.Domain.TrimStart('.');
            var path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
            try
            {
                container.Add(new Cookie(c.Name, c.Value, path, domain));
            }
            catch (CookieException)
            {
                container.Add(new Cookie(c.Name, "\"" + c.Value + "\"", path, domain));
            }
        }
        return container;
    }

    private async Task SaveCookiesAsync(CookieContainer container, CancellationToken ct)
    {
        var cookies = container.GetAllCookies()
            .Where(c => CookieDomainHints.Any(h => c.Domain.Contains(h, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new LoginCookie(c.Name, c.Value.Trim('"'), c.Domain, c.Path))
            .ToList();
        if (cookies.Count > 0)
            await secureStore.SetAsync(CookieSecureKey, JsonSerializer.Serialize(cookies, TeamsJsonContext.Default.ListLoginCookie), ct);
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
