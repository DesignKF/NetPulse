using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface ITrafficRepository
{
    string DatabasePath { get; }

    Task InitializeAsync(CancellationToken ct = default);

    Task RecordTrafficBatchAsync(
        DateTime utcNow,
        IEnumerable<ProcessTrafficDelta> deltas,
        CancellationToken ct = default);

    Task<IReadOnlyList<AppTrafficSummary>> GetAppUsageAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken ct = default);

    Task<IReadOnlyList<UsageBucket>> GetUsageHistoryAsync(
        BucketGranularity granularity,
        DateTime fromUtc,
        DateTime toUtc,
        string? exePathFilter = null,
        CancellationToken ct = default);

    Task<(long Received, long Sent)> GetTotalsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken ct = default);

    Task<IReadOnlyList<AppFirewallRule>> GetFirewallRulesAsync(CancellationToken ct = default);

    Task UpsertFirewallRuleAsync(AppFirewallRule rule, CancellationToken ct = default);

    Task DeleteFirewallRuleAsync(string exePath, CancellationToken ct = default);

    Task PruneOldDataAsync(int dailyRetentionDays, CancellationToken ct = default);

    Task ClearTrafficHistoryAsync(CancellationToken ct = default);

    long GetDatabaseSizeBytes();
}
