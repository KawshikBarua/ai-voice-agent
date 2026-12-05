using System.Net;
using System.Net.Sockets;

namespace AiReceptionist.Api.Common;

/// <summary>Stops outbound requests to a client-supplied URL from reaching this machine or the
/// network around it (server-side request forgery).</summary>
public static class PublicNetworkGuard
{
    /// <summary>The check runs on the resolved address at connect time, so a hostname that points
    /// (or later re-points) at a private address is caught too. Redirects and proxies are off
    /// because either would take the connection somewhere that was never checked.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            if (addresses.Length == 0 || !addresses.All(IsPublic))
                throw new HttpRequestException("Refused to connect to a non-public address.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>An https URL that is not obviously pointing inward. A first check for a readable
    /// error; <see cref="CreateHandler"/> is what enforces it.</summary>
    public static bool IsAcceptableUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && !uri.IsLoopback
        && (!IPAddress.TryParse(uri.DnsSafeHost, out var address) || IsPublic(address));

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            // Global unicast (2000::/3) only; this excludes ::, link-local and unique-local.
            return (b[0] & 0xE0) == 0x20;

        return !(b[0] is 0 or 10 or 127
                 || (b[0] == 100 && b[1] is >= 64 and <= 127)   // carrier-grade NAT
                 || (b[0] == 169 && b[1] == 254)                // link-local, cloud metadata
                 || (b[0] == 172 && b[1] is >= 16 and <= 31)
                 || (b[0] == 192 && b[1] == 168)
                 || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                 || (b[0] == 198 && b[1] is 18 or 19)
                 || b[0] >= 224);                               // multicast and reserved
    }
}
