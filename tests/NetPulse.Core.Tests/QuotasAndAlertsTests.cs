using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Core.Storage;

namespace NetPulse.Core.Tests;

public sealed class QuotasAndAlertsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteTrafficRepository _repo;
    private readonly JsonSettingsService _settings;

    public QuotasAndAlertsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-quotas-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteTrafficRepository(Path.Combine(_tempDir, "quotas.db"));
        _settings = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
    }

    public void Dispose()
    {
        _repo.Dispose();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task Repository_PersistsQuotasTrustThrottlesAlertsAndTimedRules()
    {
        await _repo.InitializeAsync();

        var quotaId = await _repo.UpsertQuotaAsync(new DataQuota
        {
            ExePath = @"C:\Apps\chrome.exe",
            DisplayName = "Chrome",
            Period = QuotaPeriod.Daily,
            LimitBytes = 10_000_000,
            WarnPercent = 80,
            AutoBlockOnExceed = true
        });
        Assert.True(quotaId > 0);
        Assert.Single(await _repo.GetQuotasAsync());

        await _repo.UpsertTrustRecordAsync(new AppTrustRecord(@"C:\Apps\chrome.exe", "Chrome", TrustDecision.Allowed, DateTime.UtcNow));
        Assert.Single(await _repo.GetTrustRecordsAsync());

        await _repo.UpsertThrottleRuleAsync(new AppThrottleRule
        {
            ExePath = @"C:\Apps\chrome.exe",
            DisplayName = "Chrome",
            LimitBytesPerSec = 524_288
        });
        var throttles = await _repo.GetThrottleRulesAsync();
        Assert.Single(throttles);
        Assert.Equal(524_288, throttles[0].LimitBytesPerSec);

        var expiry = DateTime.UtcNow.AddMinutes(15);
        await _repo.UpsertFirewallRuleAsync(new AppFirewallRule
        {
            ExePath = @"C:\Apps\steam.exe",
            DisplayName = "Steam",
            BlockOutbound = true,
            BlockInbound = true,
            ExpiresAtUtc = expiry,
            UntilRestart = false
        });
        var fw = await _repo.GetFirewallRulesAsync();
        Assert.Single(fw);
        Assert.NotNull(fw[0].ExpiresAtUtc);
        Assert.False(fw[0].UntilRestart);

        await _repo.AddAlertAsync(new AlertEvent
        {
            Category = AlertCategory.QuotaWarning,
            Severity = AlertSeverity.Warning,
            Title = "Warning",
            Message = "80% reached"
        });
        Assert.Equal(1, await _repo.GetUnreadAlertCountAsync());
        await _repo.MarkAllAlertsReadAsync();
        Assert.Equal(0, await _repo.GetUnreadAlertCountAsync());
    }

    [Fact]
    public async Task QuotaEvaluation_TriggersWarningExceededAndAutoBlockOncePerPeriod()
    {
        var monitor = new StubMonitor();
        var inspector = new StubInspector();
        var firewall = new StubFirewall();

        await using var engine = new TrafficTrackerEngine(
            _repo, firewall, monitor, inspector, _settings, isElevated: true,
            tickInterval: TimeSpan.FromSeconds(30),
            flushInterval: TimeSpan.FromSeconds(30));

        await engine.StartAsync();

        // Save daily quota for chrome.exe (limit 1000 bytes, warn at 80% = 800 bytes)
        await engine.SaveQuotaAsync(new DataQuota
        {
            ExePath = @"C:\Apps\chrome.exe",
            DisplayName = "Chrome",
            Period = QuotaPeriod.Daily,
            LimitBytes = 1000,
            WarnPercent = 80,
            AutoBlockOnExceed = true
        });

        // 1. Record 850 bytes -> Warning
        await _repo.RecordTrafficBatchAsync(DateTime.UtcNow,
        [
            new ProcessTrafficDelta(1, "chrome", @"C:\Apps\chrome.exe", "Chrome", "", 850, 0)
        ]);
        await engine.EvaluateQuotasAsync();
        await engine.EvaluateQuotasAsync(); // Re-eval in same period should NOT duplicate alert

        var alerts = await engine.GetAlertsAsync();
        Assert.Single(alerts, a => a.Category == AlertCategory.QuotaWarning);
        Assert.Empty(engine.GetCurrentFirewallRules());

        // 2. Record another 250 bytes -> 1100 bytes >= 1000 -> Exceeded + Auto-Block
        await _repo.RecordTrafficBatchAsync(DateTime.UtcNow,
        [
            new ProcessTrafficDelta(1, "chrome", @"C:\Apps\chrome.exe", "Chrome", "", 250, 0)
        ]);
        await engine.EvaluateQuotasAsync();

        alerts = await engine.GetAlertsAsync();
        Assert.Single(alerts, a => a.Category == AlertCategory.QuotaExceeded);
        Assert.Single(alerts, a => a.Category == AlertCategory.AutoBlocked);
        Assert.Contains(engine.GetCurrentFirewallRules(), r => r.ExePath == @"C:\Apps\chrome.exe" && r.IsBlockingAny);
    }

    [Fact]
    public async Task TimedBlock_ExpiresAutomaticallyAndUntilRestartClearsOnRestart()
    {
        var monitor = new StubMonitor();
        var inspector = new StubInspector();
        var firewall = new StubFirewall();

        // Pre-seed an "until restart" rule in DB before engine start
        await _repo.InitializeAsync();
        await _repo.UpsertFirewallRuleAsync(new AppFirewallRule
        {
            ExePath = @"C:\Apps\temp-restart.exe",
            DisplayName = "TempRestart",
            BlockOutbound = true,
            UntilRestart = true
        });

        await using (var engine = new TrafficTrackerEngine(
            _repo, firewall, monitor, inspector, _settings, isElevated: true,
            tickInterval: TimeSpan.FromMilliseconds(40)))
        {
            await engine.StartAsync();

            // UntilRestart rule should have been cleaned up on startup!
            Assert.DoesNotContain(engine.GetCurrentFirewallRules(), r => r.ExePath == @"C:\Apps\temp-restart.exe");

            // Add a very short 80ms timed block
            await engine.SetAppBlockAsync(
                @"C:\Apps\short-block.exe",
                "ShortBlock",
                true,
                true,
                duration: TimeSpan.FromMilliseconds(80));
            Assert.Single(engine.GetCurrentFirewallRules());

            // Wait for tick loop to expire the rule
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (engine.GetCurrentFirewallRules().Count > 0 && sw.ElapsedMilliseconds < 4000)
            {
                await Task.Delay(30);
            }

            Assert.Empty(engine.GetCurrentFirewallRules());
            var alerts = await engine.GetAlertsAsync();
            Assert.Contains(alerts, a => a.Category == AlertCategory.TimedBlockExpired);
        }
    }

    private sealed class StubMonitor : INetworkTrafficMonitor
    {
        public string ModeName => "Stub";
        public bool IsRunning { get; private set; }
        public bool ExcludeLoopbackTraffic { get; set; } = true;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public IReadOnlyList<ProcessTrafficDelta> DrainDeltas() => Array.Empty<ProcessTrafficDelta>();
        public NetworkInterfaceInfo GetPrimaryInterface() => new();
        public void Dispose() => Stop();
    }

    private sealed class StubInspector : IConnectionInspector
    {
        public IReadOnlyList<ActiveConnection> GetActiveConnections() => Array.Empty<ActiveConnection>();
    }

    private sealed class StubFirewall : IFirewallController
    {
        private readonly Dictionary<string, AppFirewallRule> _rules = new(StringComparer.OrdinalIgnoreCase);
        public bool IsAvailable => true;
        public bool Lockdown { get; private set; }

        public Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppFirewallRule>>(_rules.Values.ToList());

        public Task SetAppBlockAsync(string exePath, string displayName, bool blockOutbound, bool blockInbound, CancellationToken ct = default)
        {
            if (!blockOutbound && !blockInbound) _rules.Remove(exePath);
            else _rules[exePath] = new AppFirewallRule { ExePath = exePath, DisplayName = displayName, BlockOutbound = blockOutbound, BlockInbound = blockInbound };
            return Task.CompletedTask;
        }

        public Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default)
        {
            _rules.Remove(exePath);
            return Task.CompletedTask;
        }

        public Task UnblockAllAsync(CancellationToken ct = default)
        {
            _rules.Clear();
            return Task.CompletedTask;
        }

        public Task<bool> IsLockdownActiveAsync(CancellationToken ct = default) => Task.FromResult(Lockdown);
        public Task SetLockdownModeAsync(bool enable, CancellationToken ct = default)
        {
            Lockdown = enable;
            return Task.CompletedTask;
        }
    }
}
