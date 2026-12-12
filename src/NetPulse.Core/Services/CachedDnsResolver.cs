using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetPulse.Core.Interfaces;

namespace NetPulse.Core.Services;

public sealed class CachedDnsResolver : IDnsResolver
{
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<string>> _lookupFunc;
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;

    public CachedDnsResolver(
        Func<string, CancellationToken, Task<string>>? lookupFunc = null,
        TimeSpan? ttl = null,
        int maxEntries = 2048)
    {
        _lookupFunc = lookupFunc ?? DefaultLookupAsync;
        _ttl = ttl ?? TimeSpan.FromMinutes(30);
        _maxEntries = maxEntries;
    }

    public string? TryGetCached(string ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return null;
        }

        var special = ClassifySpecialAddress(ipAddress);
        if (special is not null)
        {
            return special;
        }

        if (_cache.TryGetValue(ipAddress, out var entry) &&
            DateTime.UtcNow - entry.CachedAtUtc <= _ttl)
        {
            return entry.Hostname;
        }

        return null;
    }

    public async Task<string> ResolveAsync(string ipAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return string.Empty;
        }

        var special = ClassifySpecialAddress(ipAddress);
        if (special is not null)
        {
            return special;
        }

        if (_cache.TryGetValue(ipAddress, out var cached) &&
            DateTime.UtcNow - cached.CachedAtUtc <= _ttl)
        {
            return cached.Hostname;
        }

        string resolved;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            resolved = await _lookupFunc(ipAddress, timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                resolved = ipAddress;
            }
        }
        catch
        {
            resolved = ipAddress;
        }

        if (_cache.Count >= _maxEntries)
        {
            PruneExpiredOrOldest();
        }

        _cache[ipAddress] = new CacheEntry(resolved, DateTime.UtcNow);
        return resolved;
    }

    public static string? ClassifySpecialAddress(string ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress) || ipAddress == "*")
        {
            return "*";
        }

        var normalized = ipAddress;
        var zoneIndex = normalized.IndexOf('%');
        if (zoneIndex > 0)
        {
            normalized = normalized[..zoneIndex];
        }

        if (!IPAddress.TryParse(normalized, out var ip))
        {
            return ipAddress;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return "localhost";
        }

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return "Any / Listening";
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            if (bytes[0] == 10 ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 169 && bytes[1] == 254))
            {
                return "LAN";
            }

            if (bytes[0] >= 224 && bytes[0] <= 239)
            {
                return "Multicast";
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return ip.IsIPv6Multicast ? "Multicast" : "LAN";
            }
            var bytes = ip.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) // fc00::/7 Unique Local Address
            {
                return "LAN";
            }
        }

        return null;
    }

    private static async Task<string> DefaultLookupAsync(string ipAddress, CancellationToken ct)
    {
        var entry = await Dns.GetHostEntryAsync(ipAddress, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(entry.HostName) ? ipAddress : entry.HostName;
    }

    private void PruneExpiredOrOldest()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _cache)
        {
            if (now - kvp.Value.CachedAtUtc > _ttl)
            {
                _cache.TryRemove(kvp.Key, out _);
            }
        }

        if (_cache.Count >= _maxEntries)
        {
            foreach (var key in _cache.OrderBy(k => k.Value.CachedAtUtc).Take(_maxEntries / 4).Select(k => k.Key).ToList())
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private sealed record CacheEntry(string Hostname, DateTime CachedAtUtc);
}
