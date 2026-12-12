using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Core.Storage;

namespace NetPulse.Core.Tests;

public sealed class TrafficTrackerEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteTrafficRepository _repo;
    private readonly JsonSettingsService _settingsService;

    public TrafficTrackerEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-engine-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteTrafficRepository(Path.Combine(_tempDir, "engine.db"));
        _settingsService = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
    }

    public void Dispose()
    {
        _repo.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task StartStop_AggregatesTicksTracksPeakAndFlushesToSqlite()
    {
        var monitor = new FakeMonitor(
        [
            new ProcessTrafficDelta(10, "chrome", @"C:\Apps\chrome.exe", "Google Chrome", "Google LLC", 50_000, 10_000)
        ]);
        var inspector = new FakeConnectionInspector(
        [
            new ActiveConnection
            {
                ProcessId = 10,
                ProcessName = "chrome",
                DisplayName = "Google Chrome",
                ExePath = @"C:\Apps\chrome.exe",
                Protocol = "TCPv4",
                LocalAddress = "192.168.1.10",
                LocalPort = 54000,
                RemoteAddress = "8.8.8.8",
                RemotePort = 443,
                RemoteHostname = "dns.google",
                State = "ESTABLISHED"
            }
        ]);
        var firewall = new FakeFirewallController(isAvailable: true);

        await using var engine = new TrafficTrackerEngine(
            _repo,
            firewall,
            monitor,
            inspector,
            _settingsService,
            isElevated: true,
            tickInterval: TimeSpan.FromMilliseconds(40),
            flushInterval: TimeSpan.FromMilliseconds(120));

        var ticks = 0;
        engine.TickUpdated += (_, _) => Interlocked.Increment(ref ticks);

        await engine.StartAsync();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref ticks) < 3 && sw.ElapsedMilliseconds < 2000)
        {
            await Task.Delay(25);
        }

        await engine.StopAsync();

        var stats = engine.GetOverallStatistics();
        Assert.True(stats.SessionReceived >= 50_000);
        Assert.True(stats.SessionSent >= 10_000);
        Assert.True(stats.PeakDownloadBps > 0);
        Assert.Equal(1, stats.ActiveConnectionsCount);
        Assert.NotEmpty(engine.GetLiveSamples(LiveWindow.OneMinute));

        var dbTotals = await _repo.GetTotalsAsync(null, null);
        Assert.Equal(stats.SessionReceived, dbTotals.Received);
        Assert.Equal(stats.SessionSent, dbTotals.Sent);
    }

    [Fact]
    public async Task SetAppBlock_ThrowsUnauthorizedWhenNotElevatedAndNotDemoMode()
    {
        var monitor = new FakeMonitor([]);
        var inspector = new FakeConnectionInspector([]);
        var firewall = new FakeFirewallController(isAvailable: false);

        await using var engine = new TrafficTrackerEngine(
            _repo,
            firewall,
            monitor,
            inspector,
            _settingsService,
            isElevated: false,
            tickInterval: TimeSpan.FromMilliseconds(50));

        await engine.StartAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            engine.SetAppBlockAsync(@"C:\Apps\chrome.exe", "Google Chrome", true, true));

        // Enabling Demo Mode lets users test blocking safely without UAC.
        engine.SetDemoMode(true);
        await engine.SetAppBlockAsync(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", true, true);

        Assert.Equal(1, engine.GetOverallStatistics().BlockedAppsCount);
        Assert.Contains(engine.GetActiveConnections(), c => c.IsBlocked);

        await engine.UnblockAllAsync();
        Assert.Equal(0, engine.GetOverallStatistics().BlockedAppsCount);
    }

    private sealed class FakeMonitor(IReadOnlyList<ProcessTrafficDelta> batch) : INetworkTrafficMonitor
    {
        public string ModeName => "Fake Monitor";
        public bool IsRunning { get; private set; }
        public bool ExcludeLoopbackTraffic { get; set; } = true;

        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public IReadOnlyList<ProcessTrafficDelta> DrainDeltas() => IsRunning ? batch : Array.Empty<ProcessTrafficDelta>();
        public NetworkInterfaceInfo GetPrimaryInterface() => new() { Name = "Ethernet", IsUp = true };
        public void Dispose() => Stop();
    }

    private sealed class FakeConnectionInspector(IReadOnlyList<ActiveConnection> connections) : IConnectionInspector
    {
        public IReadOnlyList<ActiveConnection> GetActiveConnections() => connections;
    }

    private sealed class FakeFirewallController(bool isAvailable) : IFirewallController
    {
        private readonly Dictionary<string, AppFirewallRule> _rules = new(StringComparer.OrdinalIgnoreCase);

        public bool IsAvailable => isAvailable;

        public Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppFirewallRule>>(_rules.Values.ToList());

        public Task SetAppBlockAsync(string exePath, string displayName, bool blockOutbound, bool blockInbound, CancellationToken ct = default)
        {
            if (!blockOutbound && !blockInbound)
            {
                _rules.Remove(exePath);
            }
            else
            {
                _rules[exePath] = new AppFirewallRule
                {
                    ExePath = exePath,
                    DisplayName = displayName,
                    BlockOutbound = blockOutbound,
                    BlockInbound = blockInbound
                };
            }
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

        public Task<bool> IsLockdownActiveAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task SetLockdownModeAsync(bool enable, CancellationToken ct = default) => Task.CompletedTask;
    }
}
