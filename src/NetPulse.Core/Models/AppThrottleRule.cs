namespace NetPulse.Core.Models;

public enum ThrottleSupportStatus
{
    Supported,
    RequiresAdmin,
    UnsupportedEdition,
    Simulated
}

public sealed record ThrottleCapability(
    ThrottleSupportStatus Status,
    string Message)
{
    public bool CanApply => Status is ThrottleSupportStatus.Supported or ThrottleSupportStatus.Simulated;
}

public sealed class AppThrottleRule
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public long LimitBytesPerSec { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
}
