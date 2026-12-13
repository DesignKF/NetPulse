namespace NetPulse.Core.Models;

public enum UpdateAssetKind
{
    StandaloneExecutable = 0,
    InstallerExecutable = 1
}

public sealed class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string ReleaseName { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string ReleaseUrl { get; init; } = string.Empty;
    public string? AssetDownloadUrl { get; init; }
    public string? AssetFileName { get; init; }
    public long AssetSizeBytes { get; init; }
    public UpdateAssetKind AssetKind { get; init; } = UpdateAssetKind.StandaloneExecutable;
    public string? ChecksumDownloadUrl { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record UpdateDownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double ProgressPercent,
    string StatusText);
