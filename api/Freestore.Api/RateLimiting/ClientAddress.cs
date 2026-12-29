using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;

namespace Freestore.Api.RateLimiting;

/// <summary>
/// Which address a request counts against.
/// <para>
/// Deployed behind a reverse proxy, the connection's address is the proxy's, so a limit "per address"
/// would be one bucket for every user. The real client is in <c>X-Forwarded-For</c>, but that header is
/// only the client's word unless the peer that sent it is a proxy we trust: honoured from anyone, a caller
/// picks a new "address" per request and is never limited. So the header is applied only when the request
/// came from a trusted proxy (<see cref="ClientIpOptions"/>); otherwise the connection's own address is used.
/// </para>
/// </summary>
public static class ClientAddress
{
    // Private ranges: where a proxy sits when it shares a network with the API (a pod network, a docker
    // network, the same host). A client on the open internet never connects from one of these, so its own
    // X-Forwarded-For stays ignored.
    private static readonly (string Address, int PrefixLength)[] PrivateNetworks =
    [
        ("127.0.0.0", 8), ("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16), ("::1", 128), ("fc00::", 7)
    ];

    /// <summary>
    /// The options for reading <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c>, or null when the settings trust
    /// no proxy at all. Null, not an empty list: the framework reads empty lists as "no restriction" and would
    /// then believe every caller's headers.
    /// </summary>
    public static ForwardedHeadersOptions? TrustedProxyOptions(ClientIpOptions settings)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1 // the entry the nearest trusted proxy appended; anything the client put before it is ignored
        };

        // The framework starts with loopback trusted; what is trusted here is exactly what the settings list.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        if (settings.TrustPrivateNetworks)
        {
            foreach (var (address, prefixLength) in PrivateNetworks)
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse(address), prefixLength));
        }

        foreach (var proxy in settings.KnownProxies)
        {
            if (!IPAddress.TryParse(proxy, out var address))
                throw new InvalidOperationException($"Invalid '{ClientIpOptions.SectionName}:KnownProxies' entry '{proxy}': not an IP address.");
            options.KnownProxies.Add(address);
        }

        foreach (var network in settings.KnownNetworks)
        {
            var parts = network.Split('/');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) || !int.TryParse(parts[1], out var prefixLength))
                throw new InvalidOperationException($"Invalid '{ClientIpOptions.SectionName}:KnownNetworks' entry '{network}': expected an address and prefix such as 10.42.0.0/16.");
            options.KnownIPNetworks.Add(new System.Net.IPNetwork(address, prefixLength));
        }

        return options.KnownProxies.Count == 0 && options.KnownIPNetworks.Count == 0 ? null : options;
    }

    public static string Key(HttpContext context) => Key(context.Connection.RemoteIpAddress);

    public static string Key(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        // One IPv6 subscriber usually holds a whole /64. Counted per address, a caller would have 2^64 of
        // them and never meet a limit; counted per /64, it is one caller again.
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        
        return $"{new IPAddress(bytes)}/64";
    }
}

/// <summary>
/// The <c>ClientIp</c> configuration section: which proxies may tell the API who the client is and whether it
/// used https.
/// </summary>
public sealed record ClientIpOptions
{
    public const string SectionName = "ClientIp";

    /// <summary>Trust the forwarded headers from a peer in a private range (10/8, 172.16/12, 192.168/16, loopback, fc00::/7).</summary>
    public bool TrustPrivateNetworks { get; init; } = true;

    /// <summary>Addresses of further proxies to trust, for a proxy that reaches the API from a public address.</summary>
    public string[] KnownProxies { get; init; } = [];

    /// <summary>Address ranges (CIDR, e.g. <c>203.0.113.0/24</c>) of further proxies to trust.</summary>
    public string[] KnownNetworks { get; init; } = [];

    public static ClientIpOptions From(IConfiguration configuration)
        => configuration.GetSection(SectionName).Get<ClientIpOptions>() ?? new ClientIpOptions();
}
