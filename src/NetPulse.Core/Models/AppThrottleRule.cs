namespace NetPulse.Core.Models;

public enum ThrottleSupportStatus
{
    Supported,
    RequiresAdmin,
    UnsupportedEdition,
    Simulated
}

public enum AppPriorityLevel
{
    Low = -1,
    Normal = 0,
    High = 1,
    Critical = 2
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
    public AppPriorityLevel Priority { get; set; } = AppPriorityLevel.Normal;
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    public bool HasAnyPolicy => LimitBytesPerSec > 0 || Priority != AppPriorityLevel.Normal;
}
