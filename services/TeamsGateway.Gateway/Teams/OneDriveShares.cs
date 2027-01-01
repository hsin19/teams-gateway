using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// Fetches files shared from a personal OneDrive with "anyone with the link can view", the anonymous way a browser
/// without a login opens <c>1drv.ms</c> (spike/FINDINGS.md, "OneDrive shared files"): get an anonymous token from
/// badger → redeem the share link with it → download the original.
/// An image pasted in Teams is sometimes only on the sender's OneDrive, and the attachment has no preview; this is the
/// only way to pass it on. Redeeming fails when the share is not public.
/// These are unofficial endpoints reverse engineered from the web version, and Microsoft may change them at any time.
/// </summary>
public static class OneDriveShares
{
    internal const string BadgerTokenUrl = "https://api-badgerp.svc.ms/v1.0/token";

    /// <summary>
    /// The app id OneDrive's web viewer reads shares with anonymously (taken from the web version, not a secret).
    /// </summary>
    internal const string AppId = "073204aa-c1e0-4e66-a200-e5815a0aa93d";

    internal const string Api = "https://my.microsoftpersonalcontent.com/_api";

    // As the web version sends it: these endpoints are for onedrive.live.com.
    private const string WebOrigin = "https://onedrive.live.com";

    public static bool IsShareLink(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Share URL → the share id the API takes: <c>u!</c> plus the base64url of the whole URL (without <c>=</c>
    /// padding), the same as Teams' <c>fileInfo.shareId</c>.
    /// </summary>
    public static string ShareId(string shareUrl) => "u!" + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(shareUrl));

    /// <summary>
    /// Downloads the original of a share, and returns the response with only its header read (the caller reads the
    /// body, up to a limit). Throws <see cref="InvalidOperationException"/> when it cannot be redeemed.
    /// </summary>
    public static async Task<HttpResponseMessage> OpenAsync(HttpClient http, Uri shareUrl, CancellationToken ct)
    {
        var token = await BadgerTokenAsync(http, ct);
        var (driveId, itemId) = await RedeemAsync(http, token, ShareId(shareUrl.OriginalString), ct);
        var req = Request(HttpMethod.Get, $"{Api}/v2.1/drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}/content", token);
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<string> BadgerTokenAsync(HttpClient http, CancellationToken ct)
    {
        var req = Request(HttpMethod.Post, BadgerTokenUrl, badgerToken: null);
        req.Content = new StringContent($$"""{"appId":"{{AppId}}"}""", Encoding.UTF8, "application/json");
        using var doc = await SendForJsonAsync(http, req, "Getting an anonymous OneDrive token", ct);
        return doc.RootElement.TryGetProperty("token", out var token) && token.GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Getting an anonymous OneDrive token failed: no token in the response");
    }

    /// <summary>Redeems the share link (<c>Prefer: autoredeem</c>) for the ids of the file's drive and item.</summary>
    private static async Task<(string DriveId, string ItemId)> RedeemAsync(HttpClient http, string badgerToken, string shareId, CancellationToken ct)
    {
        var req = Request(HttpMethod.Post, $"{Api}/v2.0/shares/{shareId}/driveitem?$select=id,parentReference", badgerToken);
        req.Headers.TryAddWithoutValidation("Prefer", "autoredeem");
        using var doc = await SendForJsonAsync(http, req, "Redeeming the OneDrive share", ct);
        var root = doc.RootElement;
        return root.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } itemId
            && root.TryGetProperty("parentReference", out var parent) && parent.TryGetProperty("driveId", out var drive)
            && drive.GetString() is { Length: > 0 } driveId
            ? (driveId, itemId)
            : throw new InvalidOperationException("Redeeming the OneDrive share failed: no item id in the response");
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? badgerToken)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Origin", WebOrigin);
        req.Headers.Referrer = new Uri(WebOrigin + "/");
        if (badgerToken is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Badger", badgerToken);
        return req;
    }

    private static async Task<JsonDocument> SendForJsonAsync(HttpClient http, HttpRequestMessage req, string what, CancellationToken ct)
    {
        using (req)
        using (var resp = await http.SendAsync(req, ct))
        {
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"{what} failed: HTTP {(int)resp.StatusCode}");
            try
            {
                return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"{what} failed: the response isn't JSON");
            }
        }
    }
}
