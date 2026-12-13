using NetPulse.Core.Services;

namespace NetPulse.Core.Models;

public sealed class ActiveConnection
{
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public string Protocol { get; init; } = "TCPv4";
    public string LocalAddress { get; init; } = string.Empty;
    public int LocalPort { get; init; }
    public string RemoteAddress { get; init; } = string.Empty;
    public int RemotePort { get; init; }
    public string RemoteHostname { get; set; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public bool IsBlocked { get; set; }

    public NetworkZone Zone => NetworkZoneClassifier.Classify(RemoteAddress);
    public string ZoneLabel => NetworkZoneClassifier.FormatLabel(Zone);

    public string LocalEndpoint => FormatEndpoint(LocalAddress, LocalPort);
    public string RemoteEndpoint => FormatEndpoint(RemoteAddress, RemotePort);

    public string RemoteHostDisplay =>
        !string.IsNullOrWhiteSpace(RemoteHostname) &&
        !string.Equals(RemoteHostname, RemoteAddress, StringComparison.OrdinalIgnoreCase)
            ? RemoteHostname
            : RemoteAddress;

    private static string FormatEndpoint(string address, int port)
    {
        if (string.IsNullOrWhiteSpace(address) || address == "*")
        {
            return port > 0 ? $"*:{port}" : "*:*";
        }

        return address.Contains(':') ? $"[{address}]:{port}" : $"{address}:{port}";
    }
}
