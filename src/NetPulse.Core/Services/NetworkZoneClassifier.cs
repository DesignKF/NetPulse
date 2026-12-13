using System.Net;
using System.Net.Sockets;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public static class NetworkZoneClassifier
{
    public static NetworkZone Classify(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress) || ipAddress == "*")
        {
            return NetworkZone.Any;
        }

        if (!IPAddress.TryParse(ipAddress.Trim(), out var parsed))
        {
            return NetworkZone.Any;
        }

        if (parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        if (IPAddress.IsLoopback(parsed))
        {
            return NetworkZone.Loopback;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!parsed.TryWriteBytes(b, out _))
            {
                return NetworkZone.Internet;
            }

            if (b[0] == 127)
            {
                return NetworkZone.Loopback;
            }

            // Unspecified, RFC1918, Link-Local, CGNAT, Multicast
            if (b[0] == 0 ||
                b[0] == 10 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                b[0] >= 224)
            {
                return NetworkZone.LocalNetwork;
            }

            return NetworkZone.Internet;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (parsed.Equals(IPAddress.IPv6Any) ||
                parsed.IsIPv6LinkLocal ||
                parsed.IsIPv6SiteLocal ||
                parsed.IsIPv6Multicast)
            {
                return NetworkZone.LocalNetwork;
            }

            Span<byte> b = stackalloc byte[16];
            if (parsed.TryWriteBytes(b, out _) && (b[0] & 0xFE) == 0xFC)
            {
                return NetworkZone.LocalNetwork;
            }

            return NetworkZone.Internet;
        }

        return NetworkZone.Internet;
    }

    public static string GetFirewallRemoteAddresses(NetworkZone zone) => zone switch
    {
        NetworkZone.LocalNetwork => "LocalSubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,169.254.0.0/16,fc00::/7,fe80::/10",
        NetworkZone.Internet => "1.0.0.0-9.255.255.255,11.0.0.0-100.63.255.255,100.128.0.0-126.255.255.255,128.0.0.0-169.253.255.255,169.255.0.0-172.15.255.255,172.32.0.0-192.167.255.255,192.169.0.0-223.255.255.255,2000::/3",
        NetworkZone.Loopback => "127.0.0.0/8,::1",
        _ => "*"
    };

    public static string FormatLabel(NetworkZone zone) => zone switch
    {
        NetworkZone.Internet => "Internet",
        NetworkZone.LocalNetwork => "Local LAN",
        NetworkZone.Loopback => "Loopback",
        _ => "Any"
    };
}
