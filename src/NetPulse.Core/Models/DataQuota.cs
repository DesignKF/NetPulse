namespace NetPulse.Core.Models;

public enum QuotaPeriod
{
    Daily = 0,
    Monthly = 1
}

public enum QuotaStatus
{
    Normal = 0,
    Warning = 1,
    Exceeded = 2
}

public sealed class DataQuota
{
    public long Id { get; set; }
    public string ExePath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = "Global (All Traffic)";
    public QuotaPeriod Period { get; set; } = QuotaPeriod.Daily;
    public long LimitBytes { get; set; }
    public int WarnPercent { get; set; } = 80;
    public bool AutoBlockOnExceed { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string? LastWarnedPeriodKey { get; set; }
    public string? LastExceededPeriodKey { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    // Runtime computed fields
    public long CurrentBytes { get; set; }
    public double PercentUsed { get; set; }
    public QuotaStatus Status { get; set; }

    public bool IsGlobal => string.IsNullOrWhiteSpace(ExePath);
}
