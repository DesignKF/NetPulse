using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IUpdateService
{
    string CurrentVersion { get; }

    Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default);

    Task<string> DownloadUpdateAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);
}
