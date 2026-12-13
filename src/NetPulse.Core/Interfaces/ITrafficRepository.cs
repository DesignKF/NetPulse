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

    // Quotas
    Task<IReadOnlyList<DataQuota>> GetQuotasAsync(CancellationToken ct = default);
    Task<long> UpsertQuotaAsync(DataQuota quota, CancellationToken ct = default);
    Task DeleteQuotaAsync(long quotaId, CancellationToken ct = default);
    Task UpdateQuotaAlertStateAsync(
        long quotaId,
        string? lastWarnedPeriodKey,
        string? lastExceededPeriodKey,
        CancellationToken ct = default);

    // Ask-to-Connect Trust Decisions
    Task<IReadOnlyList<AppTrustRecord>> GetTrustRecordsAsync(CancellationToken ct = default);
    Task UpsertTrustRecordAsync(AppTrustRecord record, CancellationToken ct = default);
    Task ClearTrustRecordsAsync(CancellationToken ct = default);

    // Bandwidth Throttle Rules
    Task<IReadOnlyList<AppThrottleRule>> GetThrottleRulesAsync(CancellationToken ct = default);
    Task UpsertThrottleRuleAsync(AppThrottleRule rule, CancellationToken ct = default);
    Task DeleteThrottleRuleAsync(string exePath, CancellationToken ct = default);

    // Alert Events
    Task<long> AddAlertAsync(AlertEvent alert, CancellationToken ct = default);
    Task<IReadOnlyList<AlertEvent>> GetAlertsAsync(int limit = 200, CancellationToken ct = default);
    Task<int> GetUnreadAlertCountAsync(CancellationToken ct = default);
    Task MarkAllAlertsReadAsync(CancellationToken ct = default);
    Task ClearAlertsAsync(CancellationToken ct = default);

    // Custom Filter & Scheduled Rules
    Task<IReadOnlyList<CustomFilterRule>> GetCustomFilterRulesAsync(CancellationToken ct = default);
    Task<long> UpsertCustomFilterRuleAsync(CustomFilterRule rule, CancellationToken ct = default);
    Task DeleteCustomFilterRuleAsync(long ruleId, CancellationToken ct = default);

    // Connection History
    Task RecordConnectionHistoryBatchAsync(DateTime utcNow, IEnumerable<ConnectionHistoryEntry> entries, CancellationToken ct = default);
    Task<IReadOnlyList<ConnectionHistoryEntry>> GetConnectionHistoryAsync(int limit = 500, CancellationToken ct = default);
    Task ClearConnectionHistoryAsync(CancellationToken ct = default);
}
