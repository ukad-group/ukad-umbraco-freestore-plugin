using System.Net;
using System.Net.Sockets;

namespace Ukad.Freestore.Services;

/// <summary>
/// What the "Test connection" buttons may reach (F14). Both take an address from the request body and
/// make the Umbraco server call it, so without a guard they are a way to probe the network the server
/// sits on.
/// <para>
/// Loopback and private ranges stay allowed on purpose: the API normally lives on the private network
/// (the default is <c>http://localhost:5180</c>, in a cluster it is a service name), and refusing them
/// would break the ordinary setup. What is refused is what has no legitimate use here: non-http(s)
/// schemes, credentials in the URL, and the link-local range that holds the cloud metadata services
/// (169.254.169.254, fe80::/10, fd00:ec2::254), plus unspecified, broadcast and multicast addresses.
/// The check runs where the socket opens (<see cref="CreateHandler"/>), after DNS, so a host name that
/// resolves to a blocked address, or a redirect to one, is refused as well.
/// </para>
/// </summary>
public static class OutboundRequestGuard
{
    /// <summary>The named <see cref="HttpClient"/> the connection test uses (guarded, never follows redirects).</summary>
    public const string TestClientName = "FreestoreApiTest";

    private static readonly IPAddress AwsMetadataV6 = IPAddress.Parse("fd00:ec2::254");

    /// <summary>Null when <paramref name="url"/> is fine to call, otherwise why not (safe to show to the user).</summary>
    public static string? ValidateUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            return "The address must be an absolute http or https URL.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "The address must not contain a user name or password.";
        }

        // A literal IP can be judged now; a host name is judged when the connection opens.
        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IsBlocked(ip)
            ? "That address is not allowed."
            : null;
    }

    public static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast)) return true;
        if (ip.Equals(AwsMetadataV6)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || bytes[0] == 0xff; // fe80::/10, ff00::/8
        }

        var b = ip.GetAddressBytes();
        return b[0] == 0                       // 0.0.0.0/8
               || (b[0] == 169 && b[1] == 254) // link-local, cloud metadata
               || b[0] >= 224;                 // multicast and reserved
    }

    /// <summary>A handler that refuses blocked addresses at connect time and never follows a redirect.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken))
                .Where(a => !IsBlocked(a))
                .ToArray();
            if (addresses.Length == 0)
            {
                throw new HttpRequestException("The address is not allowed.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };
}
