namespace NetPulse.Core.Models;

public sealed class NetworkInterfaceInfo
{
    public string Name { get; init; } = "No Active Interface";
    public string Description { get; init; } = string.Empty;
    public string InterfaceType { get; init; } = "Unknown";
    public string IPv4Address { get; init; } = "-";
    public string IPv6Address { get; init; } = "-";
    public long SpeedBitsPerSecond { get; init; }
    public bool IsUp { get; init; }
}
