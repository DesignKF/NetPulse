using NetPulse.Core.Services;

namespace NetPulse.Core.Models;

public sealed class ConnectionHistoryEntry
{
    public long Id { get; set; }
    public string ExePath { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Protocol { get; set; } = "TCPv4";
    public string RemoteAddress { get; set; } = string.Empty;
    public int RemotePort { get; set; }
    public string RemoteHostname { get; set; } = string.Empty;
    public NetworkZone Zone { get; set; } = NetworkZone.Internet;
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public long HitCount { get; set; } = 1;

    public string RemoteEndpoint =>
        RemoteAddress.Contains(':')
            ? $"[{RemoteAddress}]:{RemotePort}"
            : $"{RemoteAddress}:{RemotePort}";

    public string RemoteHostDisplay =>
        !string.IsNullOrWhiteSpace(RemoteHostname) &&
        !string.Equals(RemoteHostname, RemoteAddress, StringComparison.OrdinalIgnoreCase)
            ? RemoteHostname
            : RemoteAddress;

    public string ZoneLabel => NetworkZoneClassifier.FormatLabel(Zone);
}
