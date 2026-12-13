namespace NetPulse.Core.Models;

public sealed class WhoisLookupResult
{
    public string Query { get; init; } = string.Empty;
    public string ResolvedIp { get; init; } = string.Empty;
    public string ReverseDns { get; init; } = string.Empty;
    public NetworkZone Zone { get; init; } = NetworkZone.Any;
    public bool IsLocalOrPrivate { get; init; }
    public string NetworkName { get; init; } = string.Empty;
    public string Handle { get; init; } = string.Empty;
    public string Cidr { get; init; } = string.Empty;
    public string Country { get; init; } = string.Empty;
    public string Organization { get; init; } = string.Empty;
    public string AbuseEmail { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string RawSummary { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}

public sealed record PingHopResult(
    int Sequence,
    string ReplyAddress,
    long RoundtripMs,
    int? Ttl,
    string Status);

public sealed class PingSummaryResult
{
    public string Target { get; init; } = string.Empty;
    public string ResolvedIp { get; init; } = string.Empty;
    public IReadOnlyList<PingHopResult> Replies { get; init; } = Array.Empty<PingHopResult>();
    public int Sent { get; init; }
    public int Received { get; init; }
    public double PacketLossPercent => Sent > 0 ? Math.Round((double)(Sent - Received) / Sent * 100.0, 1) : 0;
    public long MinMs { get; init; }
    public long MaxMs { get; init; }
    public double AverageMs { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record TracerouteHopResult(
    int HopNumber,
    string Address,
    string Hostname,
    long RoundtripMs,
    string Status);
