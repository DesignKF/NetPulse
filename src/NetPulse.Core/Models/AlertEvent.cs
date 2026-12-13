namespace NetPulse.Core.Models;

public enum AlertCategory
{
    NewAppDetected,
    QuotaWarning,
    QuotaExceeded,
    AutoBlocked,
    LockdownChanged,
    TimedBlockExpired,
    ThrottleChanged,
    UpdateAvailable,
    ScheduleChanged,
    FilterRuleApplied,
    ConnectionTerminated,
    AutoThrottled
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public sealed class AlertEvent
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public AlertCategory Category { get; set; }
    public AlertSeverity Severity { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ExePath { get; set; }
    public bool IsRead { get; set; }
}
