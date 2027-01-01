using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// Fetches the images in Teams messages for others: inline images and attachment previews (AMSImage, on
/// <c>*.asm.skype.com</c>) need a Teams login, so nothing outside (Slack and others) can show them directly, and the
/// gateway fetches them with its own skypetoken. An attached image that is only on OneDrive (without a preview) comes
/// as a <c>1drv.ms</c> share link, and its original is fetched the anonymous way of <see cref="OneDriveShares"/>. Only
/// these two kinds of URL are accepted; it is not an open proxy.
/// </summary>
public sealed class MediaClient(HttpClient http, SkypeTokenProvider tokens)
{
    private const long MaxBytes = 25 * 1024 * 1024;

    public static bool IsAllowed(string? url, [NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(url, UriKind.Absolute, out uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.EndsWith(".asm.skype.com", StringComparison.OrdinalIgnoreCase) || OneDriveShares.IsShareLink(uri));

    public async Task<(byte[] Bytes, string ContentType)> GetAsync(Uri uri, CancellationToken ct)
    {
        if (OneDriveShares.IsShareLink(uri))
        {
            using var shared = await OneDriveShares.OpenAsync(http, uri, ct);
            return await ReadAsync(shared, ct);
        }

        var token = await tokens.GetAsync(ct);
        var resp = await SendAsync(uri, token.Token, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            resp.Dispose();
            token = await tokens.RefreshAsync(token.Token, ct);
            resp = await SendAsync(uri, token.Token, ct);
        }

        using (resp)
            return await ReadAsync(resp, ct);
    }

    private static async Task<(byte[] Bytes, string ContentType)> ReadAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Fetching media failed: HTTP {(int)resp.StatusCode}");
        if (resp.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidOperationException($"Media too large ({resp.Content.Headers.ContentLength} bytes)");
        var bytes = await ReadBoundedAsync(resp.Content, MaxBytes, ct);
        return (bytes, resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
    }

    /// <summary>
    /// Counts while reading and stops past the limit (the check above does not help without a Content-Length, or when
    /// it lies).
    /// </summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidOperationException($"Media too large (over {maxBytes} bytes)");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // Returns once the header is read: by default the whole body is read into memory first, which is too late to check
    // the limit.
    private Task<HttpResponseMessage> SendAsync(Uri uri, string skypeToken, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("Authorization", $"skype_token {skypeToken}");
        return http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }
}
