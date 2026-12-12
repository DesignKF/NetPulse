using System.Collections;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Windows.System;

namespace NetPulse.Windows.Firewall;

public sealed class WindowsFirewallController : IFirewallController
{
    private const string RuleGrouping = "NetPulse Firewall";
    private const string LockdownGrouping = "NetPulse Lockdown";
    private const string LockdownOutboundRuleName = "NetPulse Lockdown - Block All Outbound";
    private const string LockdownInboundRuleName = "NetPulse Lockdown - Block All Inbound";
    private const int NetFwActionBlock = 0;
    private const int NetFwRuleDirIn = 1;
    private const int NetFwRuleDirOut = 2;
    private const int NetFwIpProtocolAny = 256;
    private const int NetFwProfile2All = 0x7FFFFFFF;
    private const int ErrorAccessDeniedHResult = unchecked((int)0x80070005);

    public bool IsAvailable => ElevationHelper.IsAdministrator() && OperatingSystem.IsWindows();

    public Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<AppFirewallRule>>(() =>
        {
            ct.ThrowIfCancellationRequested();

            var map = new Dictionary<string, AppFirewallRule>(StringComparer.OrdinalIgnoreCase);
            dynamic? policy = CreateFwPolicy();
            if (policy is null)
            {
                return Array.Empty<AppFirewallRule>();
            }

            try
            {
                foreach (dynamic fwRule in (IEnumerable)policy.Rules)
                {
                    ct.ThrowIfCancellationRequested();
                    string? grouping = fwRule.Grouping as string;
                    string? name = fwRule.Name as string;
                    if (!string.Equals(grouping, RuleGrouping, StringComparison.Ordinal) &&
                        (name is null || !name.StartsWith("NetPulse Block ", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    string? appPath = fwRule.ApplicationName as string;
                    if (string.IsNullOrWhiteSpace(appPath))
                    {
                        continue;
                    }

                    int action = (int)fwRule.Action;
                    bool enabled = (bool)fwRule.Enabled;
                    if (action != NetFwActionBlock || !enabled)
                    {
                        continue;
                    }

                    int direction = (int)fwRule.Direction;
                    if (!map.TryGetValue(appPath, out var existing))
                    {
                        existing = new AppFirewallRule
                        {
                            ExePath = appPath,
                            DisplayName = Path.GetFileNameWithoutExtension(appPath),
                            CreatedUtc = DateTime.UtcNow
                        };
                        map[appPath] = existing;
                    }

                    if (direction == NetFwRuleDirOut)
                    {
                        existing.BlockOutbound = true;
                    }
                    else if (direction == NetFwRuleDirIn)
                    {
                        existing.BlockInbound = true;
                    }
                }
            }
            catch (COMException ex) when (ex.ErrorCode == ErrorAccessDeniedHResult)
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required to inspect Windows Firewall rules.", ex);
            }

            return map.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);
    }

    public Task SetAppBlockAsync(
        string exePath,
        string displayName,
        bool blockOutbound,
        bool blockInbound,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureAvailable();

            var fullPath = NormalizeExecutablePath(exePath);
            dynamic policy = CreateFwPolicy()
                ?? throw new InvalidOperationException("Windows Firewall COM policy (HNetCfg.FwPolicy2) is unavailable.");

            var outName = BuildRuleName(fullPath, displayName, isOutbound: true);
            var inName = BuildRuleName(fullPath, displayName, isOutbound: false);

            try
            {
                UpsertOrRemoveDirectionRule(policy, outName, fullPath, displayName, NetFwRuleDirOut, blockOutbound);
                UpsertOrRemoveDirectionRule(policy, inName, fullPath, displayName, NetFwRuleDirIn, blockInbound);
            }
            catch (COMException ex) when (ex.ErrorCode == ErrorAccessDeniedHResult)
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required to update Windows Firewall rules.", ex);
            }
        }, ct);
    }

    public Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default) =>
        SetAppBlockAsync(exePath, Path.GetFileNameWithoutExtension(exePath), false, false, ct);

    public Task UnblockAllAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureAvailable();

            dynamic policy = CreateFwPolicy()
                ?? throw new InvalidOperationException("Windows Firewall COM policy (HNetCfg.FwPolicy2) is unavailable.");

            try
            {
                var toRemove = new List<string>();
                foreach (dynamic fwRule in (IEnumerable)policy.Rules)
                {
                    string? grouping = fwRule.Grouping as string;
                    string? name = fwRule.Name as string;
                    if (string.Equals(grouping, RuleGrouping, StringComparison.Ordinal) ||
                        (name is not null && name.StartsWith("NetPulse Block ", StringComparison.Ordinal)))
                    {
                        if (!string.IsNullOrEmpty(name))
                        {
                            toRemove.Add(name);
                        }
                    }
                }

                foreach (var ruleName in toRemove)
                {
                    policy.Rules.Remove(ruleName);
                }
            }
            catch (COMException ex) when (ex.ErrorCode == ErrorAccessDeniedHResult)
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required to remove Windows Firewall rules.", ex);
            }
        }, ct);
    }

    public Task<bool> IsLockdownActiveAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            dynamic? policy = CreateFwPolicy();
            if (policy is null)
            {
                return false;
            }

            try
            {
                foreach (dynamic fwRule in (IEnumerable)policy.Rules)
                {
                    ct.ThrowIfCancellationRequested();
                    string? name = fwRule.Name as string;
                    if (string.Equals(name, LockdownOutboundRuleName, StringComparison.Ordinal) ||
                        string.Equals(name, LockdownInboundRuleName, StringComparison.Ordinal))
                    {
                        if ((bool)fwRule.Enabled && (int)fwRule.Action == NetFwActionBlock)
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }, ct);
    }

    public Task SetLockdownModeAsync(bool enable, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureAvailable();

            dynamic policy = CreateFwPolicy()
                ?? throw new InvalidOperationException("Windows Firewall COM policy (HNetCfg.FwPolicy2) is unavailable.");

            try
            {
                TryRemoveRule(policy, LockdownOutboundRuleName);
                TryRemoveRule(policy, LockdownInboundRuleName);

                if (!enable)
                {
                    return;
                }

                AddGlobalBlockRule(policy, LockdownOutboundRuleName, NetFwRuleDirOut);
                AddGlobalBlockRule(policy, LockdownInboundRuleName, NetFwRuleDirIn);
            }
            catch (COMException ex) when (ex.ErrorCode == ErrorAccessDeniedHResult)
            {
                throw new UnauthorizedAccessException(
                    "Administrator privileges are required to toggle Panic Lockdown.", ex);
            }
        }, ct);
    }

    private static void AddGlobalBlockRule(dynamic policy, string ruleName, int direction)
    {
        dynamic rule = CreateFwRule()
            ?? throw new InvalidOperationException("Windows Firewall COM rule (HNetCfg.FWRule) is unavailable.");

        rule.Name = ruleName;
        rule.Description = $"Managed by NetPulse Panic Lockdown to block all {(direction == NetFwRuleDirOut ? "outbound" : "inbound")} traffic.";
        rule.Action = NetFwActionBlock;
        rule.Direction = direction;
        rule.Protocol = NetFwIpProtocolAny;
        rule.Profiles = NetFwProfile2All;
        rule.Grouping = LockdownGrouping;
        rule.Enabled = true;

        policy.Rules.Add(rule);
    }

    private void EnsureAvailable()
    {
        if (!IsAvailable)
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to control Windows Firewall.");
        }
    }

    private static void UpsertOrRemoveDirectionRule(
        dynamic policy,
        string ruleName,
        string exePath,
        string displayName,
        int direction,
        bool shouldBlock)
    {
        // Always remove any matching rule by deterministic name first so updates are idempotent.
        TryRemoveRule(policy, ruleName);

        // Also clean up any older rule pointing to the same ApplicationName & Direction in NetPulse grouping.
        var staleNames = new List<string>();
        foreach (dynamic existing in (IEnumerable)policy.Rules)
        {
            string? grouping = existing.Grouping as string;
            string? app = existing.ApplicationName as string;
            int dir = (int)existing.Direction;
            if (string.Equals(grouping, RuleGrouping, StringComparison.Ordinal) &&
                string.Equals(app, exePath, StringComparison.OrdinalIgnoreCase) &&
                dir == direction)
            {
                string? name = existing.Name as string;
                if (!string.IsNullOrEmpty(name))
                {
                    staleNames.Add(name);
                }
            }
        }

        foreach (var stale in staleNames)
        {
            TryRemoveRule(policy, stale);
        }

        if (!shouldBlock)
        {
            return;
        }

        dynamic rule = CreateFwRule()
            ?? throw new InvalidOperationException("Windows Firewall COM rule (HNetCfg.FWRule) is unavailable.");

        rule.Name = ruleName;
        rule.Description = $"Managed by NetPulse to block {(direction == NetFwRuleDirOut ? "outbound" : "inbound")} network traffic for {displayName}.";
        rule.ApplicationName = exePath;
        rule.Action = NetFwActionBlock;
        rule.Direction = direction;
        rule.Protocol = NetFwIpProtocolAny;
        rule.Profiles = NetFwProfile2All;
        rule.Grouping = RuleGrouping;
        rule.Enabled = true;

        policy.Rules.Add(rule);
    }

    private static void TryRemoveRule(dynamic policy, string ruleName)
    {
        try
        {
            policy.Rules.Remove(ruleName);
        }
        catch
        {
            // Rule may not exist.
        }
    }

    private static dynamic? CreateFwPolicy()
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        return type is null ? null : Activator.CreateInstance(type);
    }

    private static dynamic? CreateFwRule()
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FWRule");
        return type is null ? null : Activator.CreateInstance(type);
    }

    private static string NormalizeExecutablePath(string exePath)
    {
        if (exePath.StartsWith("System::", StringComparison.Ordinal) ||
            exePath.StartsWith("pid://", StringComparison.Ordinal) ||
            exePath.StartsWith("process://", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Cannot create a Windows Firewall rule for a virtual or non-file process.");
        }

        return Path.GetFullPath(exePath);
    }

    private static string BuildRuleName(string exePath, string displayName, bool isOutbound)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(exePath.ToUpperInvariant()));
        var shortHash = Convert.ToHexString(hashBytes)[..8];
        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(exePath)
            : displayName;
        var directionLabel = isOutbound ? "Outbound" : "Inbound";
        return $"NetPulse Block {directionLabel} - {safeName} [{shortHash}]";
    }
}
