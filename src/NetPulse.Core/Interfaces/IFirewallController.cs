using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IFirewallController
{
    bool IsAvailable { get; }

    Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default);

    Task SetAppBlockAsync(
        string exePath,
        string displayName,
        bool blockOutbound,
        bool blockInbound,
        CancellationToken ct = default);

    Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default);

    Task UnblockAllAsync(CancellationToken ct = default);

    Task<bool> IsLockdownActiveAsync(CancellationToken ct = default);

    Task SetLockdownModeAsync(bool enable, CancellationToken ct = default);

    Task ApplyCustomFilterRuleAsync(CustomFilterRule rule, CancellationToken ct = default) =>
        Task.CompletedTask;

    Task RemoveCustomFilterRuleAsync(long ruleId, CancellationToken ct = default) =>
        Task.CompletedTask;

    Task RemoveAllCustomFilterRulesAsync(CancellationToken ct = default) =>
        Task.CompletedTask;
}
