using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IBandwidthThrottleController
{
    ThrottleCapability GetCapability();

    Task<IReadOnlyList<AppThrottleRule>> GetManagedThrottlesAsync(CancellationToken ct = default);

    Task SetAppThrottleAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        CancellationToken ct = default);

    Task RemoveAppThrottleAsync(string exePath, CancellationToken ct = default);

    Task ClearAllThrottlesAsync(CancellationToken ct = default);

    Task SetAppQosPolicyAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        AppPriorityLevel priority,
        CancellationToken ct = default) =>
        SetAppThrottleAsync(exePath, displayName, bytesPerSecondLimit, ct);
}
