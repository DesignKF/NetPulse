using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public sealed class NetworkDiagnosticsService : INetworkDiagnosticsService
{
    private readonly IDnsResolver _dnsResolver;
    private readonly HttpClient _httpClient;

    public NetworkDiagnosticsService(IDnsResolver dnsResolver, HttpClient? httpClient = null)
    {
        _dnsResolver = dnsResolver;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
    }

    public async Task<WhoisLookupResult> LookupWhoisAsync(string target, CancellationToken ct = default)
    {
        var cleanTarget = ExtractHostOrIp(target);
        if (string.IsNullOrWhiteSpace(cleanTarget))
        {
            return new WhoisLookupResult
            {
                Query = target ?? string.Empty,
                ErrorMessage = "Please enter an IP address or hostname to inspect."
            };
        }

        string resolvedIp;
        try
        {
            if (IPAddress.TryParse(cleanTarget, out var parsedIp))
            {
                if (parsedIp.IsIPv4MappedToIPv6)
                {
                    parsedIp = parsedIp.MapToIPv4();
                }
                resolvedIp = parsedIp.ToString();
            }
            else
            {
                var addresses = await Dns.GetHostAddressesAsync(cleanTarget, ct).ConfigureAwait(false);
                var preferred = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? addresses.FirstOrDefault();
                if (preferred is null)
                {
                    return new WhoisLookupResult
                    {
                        Query = cleanTarget,
                        ErrorMessage = $"Unable to resolve IP address for '{cleanTarget}'."
                    };
                }
                resolvedIp = preferred.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new WhoisLookupResult
            {
                Query = cleanTarget,
                ErrorMessage = $"DNS resolution failed for '{cleanTarget}': {ex.Message}"
            };
        }

        var reverseDns = await _dnsResolver.ResolveAsync(resolvedIp, ct).ConfigureAwait(false);
        var zone = NetworkZoneClassifier.Classify(resolvedIp);

        if (zone is NetworkZone.Loopback or NetworkZone.LocalNetwork)
        {
            var isLoop = zone == NetworkZone.Loopback;
            var netName = isLoop ? "Loopback Interface" : "Private / Local Network";
            return new WhoisLookupResult
            {
                Query = cleanTarget,
                ResolvedIp = resolvedIp,
                ReverseDns = reverseDns,
                Zone = zone,
                IsLocalOrPrivate = true,
                NetworkName = netName,
                Handle = isLoop ? "LOOPBACK" : "RFC1918 / LOCAL",
                Cidr = isLoop ? "127.0.0.0/8" : resolvedIp,
                Organization = "Local Machine / Private LAN",
                Status = "Local",
                RawSummary = isLoop
                    ? $"{resolvedIp} is a local loopback address (not routed over the Internet)."
                    : $"{resolvedIp} is a private / link-local LAN address (RFC 1918 / RFC 3927 / ULA) with no public RDAP registration."
            };
        }

        try
        {
            var url = $"https://rdap.org/ip/{Uri.EscapeDataString(resolvedIp)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("NetPulse/1.3");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rdap+json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new WhoisLookupResult
                {
                    Query = cleanTarget,
                    ResolvedIp = resolvedIp,
                    ReverseDns = reverseDns,
                    Zone = zone,
                    ErrorMessage = $"RDAP registry lookup returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})."
                };
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseRdapJson(cleanTarget, resolvedIp, reverseDns, json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new WhoisLookupResult
            {
                Query = cleanTarget,
                ResolvedIp = resolvedIp,
                ReverseDns = reverseDns,
                Zone = zone,
                ErrorMessage = $"RDAP lookup failed: {ex.Message}"
            };
        }
    }

    public static WhoisLookupResult ParseRdapJson(string query, string resolvedIp, string reverseDns, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var netName = GetString(root, "name");
        var handle = GetString(root, "handle");
        var country = GetString(root, "country");
        var startAddr = GetString(root, "startAddress");
        var endAddr = GetString(root, "endAddress");

        string cidr = ExtractCidrs(root);
        if (string.IsNullOrWhiteSpace(cidr) && !string.IsNullOrWhiteSpace(startAddr) && !string.IsNullOrWhiteSpace(endAddr))
        {
            cidr = $"{startAddr} - {endAddr}";
        }

        var statuses = new List<string>();
        if (root.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in statusEl.EnumerateArray())
            {
                var val = item.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    statuses.Add(val);
                }
            }
        }

        string orgName = string.Empty;
        string abuseEmail = string.Empty;
        ExtractEntityDetails(root, ref orgName, ref abuseEmail);

        if (string.IsNullOrWhiteSpace(orgName))
        {
            orgName = netName;
        }

        var summary = new StringBuilder();
        summary.AppendLine($"Target:       {query} ({resolvedIp})");
        if (!string.IsNullOrWhiteSpace(reverseDns) && !string.Equals(reverseDns, resolvedIp, StringComparison.OrdinalIgnoreCase))
        {
            summary.AppendLine($"Reverse DNS:  {reverseDns}");
        }
        if (!string.IsNullOrWhiteSpace(orgName)) summary.AppendLine($"Organization: {orgName}");
        if (!string.IsNullOrWhiteSpace(netName)) summary.AppendLine($"Network Name: {netName}");
        if (!string.IsNullOrWhiteSpace(handle)) summary.AppendLine($"Handle:       {handle}");
        if (!string.IsNullOrWhiteSpace(cidr)) summary.AppendLine($"CIDR / Range: {cidr}");
        if (!string.IsNullOrWhiteSpace(country)) summary.AppendLine($"Country:      {country}");
        if (!string.IsNullOrWhiteSpace(abuseEmail)) summary.AppendLine($"Abuse Email:  {abuseEmail}");
        if (statuses.Count > 0) summary.AppendLine($"Status:       {string.Join(", ", statuses)}");

        return new WhoisLookupResult
        {
            Query = query,
            ResolvedIp = resolvedIp,
            ReverseDns = reverseDns,
            Zone = NetworkZoneClassifier.Classify(resolvedIp),
            NetworkName = netName,
            Handle = handle,
            Cidr = cidr,
            Country = country,
            Organization = orgName,
            AbuseEmail = abuseEmail,
            Status = string.Join(", ", statuses),
            RawSummary = summary.ToString().TrimEnd()
        };
    }

    public async Task<PingSummaryResult> PingAsync(
        string target,
        int count = 4,
        int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        var cleanTarget = ExtractHostOrIp(target);
        if (string.IsNullOrWhiteSpace(cleanTarget))
        {
            return new PingSummaryResult { Target = target ?? string.Empty, ErrorMessage = "Target host or IP is required." };
        }

        var replies = new List<PingHopResult>();
        string resolvedIp = string.Empty;
        int pingCount = Math.Clamp(count, 1, 10);
        int timeout = Math.Clamp(timeoutMs, 250, 10000);

        try
        {
            using var ping = new Ping();
            for (int i = 1; i <= pingCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var reply = await ping.SendPingAsync(cleanTarget, timeout).ConfigureAwait(false);
                var addr = reply.Address?.ToString() ?? "*";
                if (string.IsNullOrEmpty(resolvedIp) && reply.Address is not null && !reply.Address.Equals(IPAddress.Any))
                {
                    resolvedIp = addr;
                }

                replies.Add(new PingHopResult(
                    i,
                    addr,
                    reply.Status == IPStatus.Success ? reply.RoundtripTime : 0,
                    reply.Options?.Ttl,
                    reply.Status.ToString()));

                if (i < pingCount)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }

            var successRtts = replies
                .Where(r => string.Equals(r.Status, nameof(IPStatus.Success), StringComparison.Ordinal))
                .Select(r => r.RoundtripMs)
                .ToList();

            return new PingSummaryResult
            {
                Target = cleanTarget,
                ResolvedIp = string.IsNullOrWhiteSpace(resolvedIp) ? cleanTarget : resolvedIp,
                Replies = replies,
                Sent = pingCount,
                Received = successRtts.Count,
                MinMs = successRtts.Count > 0 ? successRtts.Min() : 0,
                MaxMs = successRtts.Count > 0 ? successRtts.Max() : 0,
                AverageMs = successRtts.Count > 0 ? Math.Round(successRtts.Average(), 1) : 0
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PingSummaryResult
            {
                Target = cleanTarget,
                Replies = replies,
                Sent = replies.Count,
                ErrorMessage = $"Ping failed: {ex.Message}"
            };
        }
    }

    public async Task<IReadOnlyList<TracerouteHopResult>> TracerouteAsync(
        string target,
        int maxHops = 20,
        int timeoutMs = 1500,
        IProgress<TracerouteHopResult>? progress = null,
        CancellationToken ct = default)
    {
        var cleanTarget = ExtractHostOrIp(target);
        if (string.IsNullOrWhiteSpace(cleanTarget))
        {
            return Array.Empty<TracerouteHopResult>();
        }

        IPAddress targetIp;
        if (!IPAddress.TryParse(cleanTarget, out targetIp!))
        {
            var addresses = await Dns.GetHostAddressesAsync(cleanTarget, ct).ConfigureAwait(false);
            targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new InvalidOperationException($"Unable to resolve '{cleanTarget}'.");
        }

        var hops = new List<TracerouteHopResult>();
        var payload = new byte[32];
        int limitHops = Math.Clamp(maxHops, 1, 30);
        int timeout = Math.Clamp(timeoutMs, 250, 5000);

        using var ping = new Ping();
        for (int ttl = 1; ttl <= limitHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            var options = new PingOptions(ttl, dontFragment: true);
            PingReply reply = await ping.SendPingAsync(targetIp, timeout, payload, options).ConfigureAwait(false);

            string hopAddr = reply.Address is not null &&
                             !reply.Address.Equals(IPAddress.Any) &&
                             !reply.Address.Equals(IPAddress.IPv6Any)
                ? reply.Address.ToString()
                : "*";

            string hostname = "*";
            if (hopAddr != "*" && reply.Status is IPStatus.Success or IPStatus.TtlExpired)
            {
                hostname = await _dnsResolver.ResolveAsync(hopAddr, ct).ConfigureAwait(false);
            }

            var hop = new TracerouteHopResult(
                ttl,
                hopAddr,
                hostname,
                reply.RoundtripTime,
                reply.Status == IPStatus.TtlExpired ? "Hop" : reply.Status.ToString());

            hops.Add(hop);
            progress?.Report(hop);

            if (reply.Status == IPStatus.Success)
            {
                break;
            }
        }

        return hops;
    }

    public static string ExtractHostOrIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        if (text.StartsWith('[') && text.Contains(']'))
        {
            int endBracket = text.IndexOf(']');
            return text[1..endBracket];
        }

        int lastColon = text.LastIndexOf(':');
        if (lastColon > 0 && text.Count(c => c == ':') == 1 && int.TryParse(text[(lastColon + 1)..], out _))
        {
            return text[..lastColon];
        }

        return text;
    }

    private static string GetString(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static string ExtractCidrs(JsonElement root)
    {
        if (!root.TryGetProperty("cidr0_cidrs", out var cidrsEl) || cidrsEl.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var list = new List<string>();
        foreach (var entry in cidrsEl.EnumerateArray())
        {
            var v4 = GetString(entry, "v4prefix");
            var v6 = GetString(entry, "v6prefix");
            if (entry.TryGetProperty("length", out var lenEl) && lenEl.TryGetInt32(out int prefixLen))
            {
                if (!string.IsNullOrWhiteSpace(v4)) list.Add($"{v4}/{prefixLen}");
                else if (!string.IsNullOrWhiteSpace(v6)) list.Add($"{v6}/{prefixLen}");
            }
        }

        return string.Join(", ", list);
    }

    private static void ExtractEntityDetails(JsonElement element, ref string orgName, ref string abuseEmail)
    {
        if (!element.TryGetProperty("entities", out var entitiesEl) || entitiesEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entity in entitiesEl.EnumerateArray())
        {
            var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entity.TryGetProperty("roles", out var rolesEl) && rolesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var role in rolesEl.EnumerateArray())
                {
                    var r = role.GetString();
                    if (!string.IsNullOrWhiteSpace(r)) roles.Add(r);
                }
            }

            if (entity.TryGetProperty("vcardArray", out var vcard) &&
                vcard.ValueKind == JsonValueKind.Array &&
                vcard.GetArrayLength() >= 2 &&
                vcard[1].ValueKind == JsonValueKind.Array)
            {
                foreach (var prop in vcard[1].EnumerateArray())
                {
                    if (prop.ValueKind != JsonValueKind.Array || prop.GetArrayLength() < 4)
                    {
                        continue;
                    }

                    var fieldName = prop[0].GetString() ?? string.Empty;
                    var valueEl = prop[3];

                    if (string.Equals(fieldName, "fn", StringComparison.OrdinalIgnoreCase) &&
                        valueEl.ValueKind == JsonValueKind.String)
                    {
                        var fn = valueEl.GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(orgName) &&
                            !string.IsNullOrWhiteSpace(fn) &&
                            (roles.Contains("registrant") || roles.Contains("administrative") || roles.Contains("technical") || roles.Count == 0))
                        {
                            orgName = fn;
                        }
                    }
                    else if (string.Equals(fieldName, "email", StringComparison.OrdinalIgnoreCase) &&
                             valueEl.ValueKind == JsonValueKind.String)
                    {
                        var email = valueEl.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(email) &&
                            (roles.Contains("abuse") || string.IsNullOrWhiteSpace(abuseEmail)))
                        {
                            abuseEmail = email;
                        }
                    }
                }
            }

            ExtractEntityDetails(entity, ref orgName, ref abuseEmail);
        }
    }
}
