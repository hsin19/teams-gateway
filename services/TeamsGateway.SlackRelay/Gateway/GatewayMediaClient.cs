namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// Fetches Teams' inline images through the gateway's <c>/v1/media</c> (the relay has no Teams login of its own).
/// </summary>
public sealed class GatewayMediaClient(HttpClient http, ILogger<GatewayMediaClient> logger)
{
    public async Task<(byte[] Bytes, string ContentType)?> GetAsync(string url, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"/v1/media?url={Uri.EscapeDataString(url)}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            logger.LogWarning("Fetching an image through the gateway failed with HTTP {Status}: {Url}", (int)resp.StatusCode, url);
            return null;
        }
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return (bytes, resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
    }
}
