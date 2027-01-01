using System.Net;
using System.Net.Sockets;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// A webhook's target URL is whatever the holder of an API key entered, and the gateway POSTs messages to it: without
/// limits, the gateway could be used to reach the internal network, services on its own machine, or cloud metadata
/// (169.254.169.254). The check happens at the moment of connecting, on the resolved IP, so it also stops DNS rebinding
/// (resolving to a public address when registered and to an internal one when sending).
/// </summary>
public static class WebhookTargetGuard
{
    public static bool IsAllowedScheme(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;

    /// <summary>
    /// Link-local (cloud metadata included), unspecified addresses and multicast / reserved ranges are never allowed;
    /// loopback and private networks (10/8, 172.16/12, 192.168/16, 100.64/10, IPv6 ULA) only with
    /// <paramref name="allowPrivate"/>.
    /// </summary>
    public static bool IsAllowedAddress(IPAddress address, bool allowPrivate)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return allowPrivate;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0 || (b[0] == 169 && b[1] == 254) || b[0] >= 224)
                return false;
            var isPrivate = b[0] == 10
                            || (b[0] == 172 && b[1] is >= 16 and <= 31)
                            || (b[0] == 192 && b[1] == 168)
                            || (b[0] == 100 && b[1] is >= 64 and <= 127);
            return !isPrivate || allowPrivate;
        }

        if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6Multicast)
            return false;
        if (address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal)
            return allowPrivate;
        return true;
    }

    /// <summary>
    /// The webhook HttpClient's ConnectCallback: resolves the DNS name, drops the addresses that are not allowed, and
    /// connects to the rest; refuses when none is left.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowed = addresses.Where(a => IsAllowedAddress(a, allowPrivate)).ToArray();
        if (allowed.Length == 0)
            throw new HttpRequestException(
                $"Webhook target {host} resolves only to disallowed addresses ({string.Join(", ", addresses.Select(a => a.ToString()))}); " +
                "set Gateway:WebhookAllowPrivateNetworks=true to allow private / loopback targets");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
