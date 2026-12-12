using System.Windows.Media;
using NetPulse.App.Services;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.App.ViewModels;

public sealed class AppRowViewModel
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }

    public long BytesReceived { get; init; }
    public long BytesSent { get; init; }
    public long TotalBytes { get; init; }

    public string DownloadText { get; init; } = "0 B";
    public string UploadText { get; init; } = "0 B";
    public string TotalText { get; init; } = "0 B";
    public string LiveSpeedText { get; init; } = "0 B/s";
    public string LiveDownloadText { get; init; } = "0 B/s";
    public string LiveUploadText { get; init; } = "0 B/s";

    public int ActiveConnections { get; init; }
    public double UsageSharePercent { get; init; }
    public string ShareText { get; init; } = "0%";
    public IReadOnlyList<long> SparklineSamples { get; init; } = Array.Empty<long>();

    public bool IsBlockedOutbound { get; init; }
    public bool IsBlockedInbound { get; init; }
    public bool IsBlocked => IsBlockedOutbound || IsBlockedInbound;
    public DateTime? BlockExpiresAtUtc { get; init; }
    public bool BlockUntilRestart { get; init; }
    public long ThrottleLimitBytesPerSec { get; init; }

    public bool IsThrottled => ThrottleLimitBytesPerSec > 0;
    public string ThrottleBadgeText => IsThrottled ? $"Cap {ByteFormatter.FormatSpeed(ThrottleLimitBytesPerSec)}" : string.Empty;

    public string StatusText
    {
        get
        {
            if (IsBlocked)
            {
                if (BlockUntilRestart)
                {
                    return "Blocked (Restart)";
                }

                if (BlockExpiresAtUtc is { } exp)
                {
                    var rem = exp - DateTime.UtcNow;
                    if (rem.TotalMinutes >= 1)
                    {
                        return $"Blocked ({Math.Ceiling(rem.TotalMinutes):0}m)";
                    }
                    if (rem.TotalSeconds > 0)
                    {
                        return $"Blocked ({Math.Ceiling(rem.TotalSeconds):0}s)";
                    }
                }

                return (IsBlockedOutbound, IsBlockedInbound) switch
                {
                    (true, true) => "Blocked (All)",
                    (true, false) => "Outbound Blocked",
                    (false, true) => "Inbound Blocked",
                    _ => "Blocked"
                };
            }

            if (IsThrottled)
            {
                return $"Cap {ByteFormatter.FormatSpeed(ThrottleLimitBytesPerSec)}";
            }

            return "Allowed";
        }
    }

    public string BlockButtonTooltip => IsBlocked ? "Unblock application" : "Block application network access";

    public string Subtitle => string.IsNullOrWhiteSpace(Publisher) ? ExePath : $"{Publisher} • {ProcessName}";

    public static AppRowViewModel FromSummary(
        AppTrafficSummary summary,
        AppIconCache iconCache,
        SpeedDisplayUnit speedUnit)
    {
        return new AppRowViewModel
        {
            ExePath = summary.ExePath,
            DisplayName = summary.DisplayName,
            ProcessName = summary.ProcessName,
            Publisher = summary.Publisher,
            Icon = iconCache.GetIcon(summary.ExePath),
            BytesReceived = summary.BytesReceived,
            BytesSent = summary.BytesSent,
            TotalBytes = summary.TotalBytes,
            DownloadText = ByteFormatter.FormatBytes(summary.BytesReceived),
            UploadText = ByteFormatter.FormatBytes(summary.BytesSent),
            TotalText = ByteFormatter.FormatBytes(summary.TotalBytes),
            LiveSpeedText = ByteFormatter.FormatSpeed(summary.CurrentTotalBps, speedUnit),
            LiveDownloadText = ByteFormatter.FormatSpeed(summary.CurrentDownloadBps, speedUnit),
            LiveUploadText = ByteFormatter.FormatSpeed(summary.CurrentUploadBps, speedUnit),
            ActiveConnections = summary.ActiveConnections,
            UsageSharePercent = Math.Clamp(summary.UsageSharePercent, 0, 100),
            ShareText = $"{summary.UsageSharePercent:0.0}%",
            SparklineSamples = summary.SparklineSamples,
            IsBlockedOutbound = summary.IsBlockedOutbound,
            IsBlockedInbound = summary.IsBlockedInbound,
            BlockExpiresAtUtc = summary.BlockExpiresAtUtc,
            BlockUntilRestart = summary.BlockUntilRestart,
            ThrottleLimitBytesPerSec = summary.ThrottleLimitBytesPerSec
        };
    }
}
