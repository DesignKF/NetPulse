namespace NetPulse.Core.Models;

public sealed class AppTrafficSummary
{
    public long AppId { get; init; }
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }
    public long TotalBytes => BytesReceived + BytesSent;
    public long CurrentDownloadBps { get; set; }
    public long CurrentUploadBps { get; set; }
    public long CurrentTotalBps => CurrentDownloadBps + CurrentUploadBps;
    public int ActiveConnections { get; set; }
    public bool IsBlockedOutbound { get; set; }
    public bool IsBlockedInbound { get; set; }
    public bool IsBlocked => IsBlockedOutbound || IsBlockedInbound;
    public DateTime? BlockExpiresAtUtc { get; set; }
    public bool BlockUntilRestart { get; set; }
    public long ThrottleLimitBytesPerSec { get; set; }
    public AppPriorityLevel Priority { get; set; } = AppPriorityLevel.Normal;
    public DateTime LastSeenUtc { get; set; }
    public double UsageSharePercent { get; set; }
    public IReadOnlyList<long> SparklineSamples { get; set; } = Array.Empty<long>();
}
