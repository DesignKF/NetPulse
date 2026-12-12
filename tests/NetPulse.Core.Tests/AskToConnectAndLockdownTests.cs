using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Core.Storage;

namespace NetPulse.Core.Tests;

public sealed class AskToConnectAndLockdownTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteTrafficRepository _repo;
    private readonly JsonSettingsService _settings;

    public AskToConnectAndLockdownTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-ask-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteTrafficRepository(Path.Combine(_tempDir, "ask.db"));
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
    public async Task AskToConnect_DetectsUnknownAppAndResolvesBlockOrAllow()
    {
        var sim = new SimulatedNetworkMonitor();
        var firewall = new MockFirewall();
        var throttle = new MockThrottle();

        _settings.Save(new UserSettings
        {
            DemoMode = true,
            AskToConnectEnabled = true,
            AskToConnectBlockUntilApproved = true
        });

        await using var engine = new TrafficTrackerEngine(
            _repo, firewall, sim, sim, _settings, isElevated: true,
            simulatedMonitor: sim,
            tickInterval: TimeSpan.FromMilliseconds(40),
            flushInterval: TimeSpan.FromSeconds(10),
            throttleController: throttle);

        await engine.StartAsync();

        var injectedPath = engine.SimulateNewUnknownApp();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!engine.GetPendingPrompts().Any(p => p.ExePath == injectedPath) && sw.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(25);
        }

        Assert.Contains(engine.GetPendingPrompts(), p => p.ExePath == injectedPath);
        // Because AskToConnectBlockUntilApproved = true, it should be temporarily blocked until resolved.
        Assert.Contains(engine.GetCurrentFirewallRules(), r => r.ExePath == injectedPath && r.IsBlockingAny);

        // Allow the prompt -> clears block and records TrustDecision.Allowed
        await engine.ResolvePendingPromptAsync(injectedPath, TrustDecision.Allowed);
        Assert.DoesNotContain(engine.GetPendingPrompts(), p => p.ExePath == injectedPath);
        Assert.DoesNotContain(engine.GetCurrentFirewallRules(), r => r.ExePath == injectedPath);

        var trust = await _repo.GetTrustRecordsAsync();
        Assert.Contains(trust, t => t.ExePath == injectedPath && t.Decision == TrustDecision.Allowed);
    }

    [Fact]
    public async Task PanicLockdown_AndSimulatedThrottle_ControlTrafficBehavior()
    {
        var sim = new SimulatedNetworkMonitor();
        var firewall = new MockFirewall();
        var throttle = new MockThrottle();

        _settings.Save(new UserSettings { DemoMode = true });

        await using var engine = new TrafficTrackerEngine(
            _repo, firewall, sim, sim, _settings, isElevated: true,
            simulatedMonitor: sim,
            tickInterval: TimeSpan.FromMilliseconds(40),
            flushInterval: TimeSpan.FromSeconds(10),
            throttleController: throttle);

        await engine.StartAsync();

        // Throttle chrome.exe to 10 KB/s
        await engine.SetAppThrottleAsync(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", 10_240);
        Assert.Equal(1, engine.GetOverallStatistics().ThrottledAppsCount);

        sim.Start();
        var throttledDeltas = sim.DrainDeltas();
        var chromeDelta = throttledDeltas.First(d => d.ProcessName == "chrome");
        Assert.True(chromeDelta.BytesSent <= 10_240);

        // Enable Panic Lockdown -> all traffic stops & all connections marked blocked
        await engine.SetLockdownModeAsync(true);
        Assert.True(engine.IsLockdownActive);
        Assert.Empty(sim.DrainDeltas());
        Assert.All(engine.GetActiveConnections(), c => Assert.True(c.IsBlocked));

        await engine.SetLockdownModeAsync(false);
        Assert.False(engine.IsLockdownActive);
        Assert.NotEmpty(sim.DrainDeltas());
    }

    private sealed class MockFirewall : IFirewallController
    {
        public bool IsAvailable => true;
        public Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppFirewallRule>>(Array.Empty<AppFirewallRule>());
        public Task SetAppBlockAsync(string exePath, string displayName, bool blockOutbound, bool blockInbound, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnblockAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> IsLockdownActiveAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task SetLockdownModeAsync(bool enable, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class MockThrottle : IBandwidthThrottleController
    {
        public ThrottleCapability GetCapability() => new(ThrottleSupportStatus.Supported, "OK");
        public Task<IReadOnlyList<AppThrottleRule>> GetManagedThrottlesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppThrottleRule>>(Array.Empty<AppThrottleRule>());
        public Task SetAppThrottleAsync(string exePath, string displayName, long bytesPerSecondLimit, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task RemoveAppThrottleAsync(string exePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAllThrottlesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
