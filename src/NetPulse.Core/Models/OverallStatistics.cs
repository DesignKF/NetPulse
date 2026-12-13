namespace NetPulse.Core.Models;

public sealed class OverallStatistics
{
    public long LiveDownloadBps { get; init; }
    public long LiveUploadBps { get; init; }
    public long PeakDownloadBps { get; init; }
    public long PeakUploadBps { get; init; }

    public long SessionReceived { get; init; }
    public long SessionSent { get; init; }

    public long TodayReceived { get; init; }
    public long TodaySent { get; init; }

    public long Last30DaysReceived { get; init; }
    public long Last30DaysSent { get; init; }

    public long AllTimeReceived { get; init; }
    public long AllTimeSent { get; init; }

    public int ActiveAppsCount { get; init; }
    public int BlockedAppsCount { get; init; }
    public int ActiveConnectionsCount { get; init; }
    public bool IsLockdownActive { get; init; }
    public int ThrottledAppsCount { get; init; }
    public int UnreadAlertsCount { get; init; }
    public int PendingApprovalsCount { get; init; }
    public int ActiveQuotasCount { get; init; }
    public int CustomFiltersCount { get; init; }
    public int ActiveScheduledRulesCount { get; init; }
    public bool BlockerEnabled { get; init; } = true;
    public bool LimiterEnabled { get; init; } = true;
    public bool SchedulerEnabled { get; init; } = true;

    public string MonitoringMode { get; init; } = "Live ETW";
    public bool IsElevated { get; init; }

    public long LiveTotalBps => LiveDownloadBps + LiveUploadBps;
    public long SessionTotal => SessionReceived + SessionSent;
    public long TodayTotal => TodayReceived + TodaySent;
    public long Last30DaysTotal => Last30DaysReceived + Last30DaysSent;
    public long AllTimeTotal => AllTimeReceived + AllTimeSent;
}
