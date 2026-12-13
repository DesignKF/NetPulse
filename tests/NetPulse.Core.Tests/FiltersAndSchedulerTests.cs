using System.Net;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Core.Storage;

namespace NetPulse.Core.Tests;

public sealed class FiltersAndSchedulerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteTrafficRepository _repo;
    private readonly InMemorySettings _settingsService;

    public FiltersAndSchedulerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-filters-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteTrafficRepository(Path.Combine(_tempDir, "filters.db"));
        _settingsService = new InMemorySettings();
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

    [Theory]
    [InlineData("127.0.0.1", NetworkZone.Loopback)]
    [InlineData("::1", NetworkZone.Loopback)]
    [InlineData("::ffff:127.0.0.1", NetworkZone.Loopback)]
    [InlineData("192.168.1.50", NetworkZone.LocalNetwork)]
    [InlineData("10.12.0.5", NetworkZone.LocalNetwork)]
    [InlineData("172.16.42.9", NetworkZone.LocalNetwork)]
    [InlineData("169.254.10.20", NetworkZone.LocalNetwork)]
    [InlineData("fe80::1", NetworkZone.LocalNetwork)]
    [InlineData("fc00::42", NetworkZone.LocalNetwork)]
    [InlineData("1.1.1.1", NetworkZone.Internet)]
    [InlineData("8.8.8.8", NetworkZone.Internet)]
    [InlineData("2606:4700:4700::1111", NetworkZone.Internet)]
    [InlineData("*", NetworkZone.Any)]
    [InlineData("", NetworkZone.Any)]
    public void NetworkZoneClassifier_ClassifiesAddressesCorrectly(string address, NetworkZone expected)
    {
        Assert.Equal(expected, NetworkZoneClassifier.Classify(address));
    }

    [Fact]
    public void NetworkZoneClassifier_GetFirewallRemoteAddresses_ReturnsExplicitRangesNotLiteralInternet()
    {
        var internetRanges = NetworkZoneClassifier.GetFirewallRemoteAddresses(NetworkZone.Internet);
        Assert.DoesNotContain("Internet", internetRanges, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1.0.0.0-9.255.255.255", internetRanges);
        Assert.Contains("2000::/3", internetRanges);

        Assert.Equal("127.0.0.0/8,::1", NetworkZoneClassifier.GetFirewallRemoteAddresses(NetworkZone.Loopback));
        Assert.Contains("LocalSubnet", NetworkZoneClassifier.GetFirewallRemoteAddresses(NetworkZone.LocalNetwork));
    }

    [Fact]
    public void ScheduleEvaluator_EvaluatesSameDayOvernightAndWeekdaySchedules()
    {
        Assert.True(ScheduleEvaluator.TryParseTimeMinutes("22:00", out int start2200));
        Assert.True(ScheduleEvaluator.TryParseTimeMinutes("07:00", out int end0700));
        Assert.Equal(22 * 60, start2200);
        Assert.Equal(7 * 60, end0700);
        Assert.False(ScheduleEvaluator.TryParseTimeMinutes("25:99", out _));

        // Overnight 22:00 - 07:00 on Weekdays (Mon-Fri):
        // Monday 23:15 -> active (Monday >= 22:00)
        Assert.True(ScheduleEvaluator.IsActiveAt(ScheduleDays.Weekdays, start2200, end0700, new DateTime(2026, 12, 14, 23, 15, 0)));
        // Saturday 06:30 -> active because previous day (Friday) matched Weekdays!
        Assert.True(ScheduleEvaluator.IsActiveAt(ScheduleDays.Weekdays, start2200, end0700, new DateTime(2026, 12, 19, 6, 30, 0)));
        // Saturday 23:15 -> inactive because Saturday is not in Weekdays
        Assert.False(ScheduleEvaluator.IsActiveAt(ScheduleDays.Weekdays, start2200, end0700, new DateTime(2026, 12, 19, 23, 15, 0)));

        // Daytime 09:00 - 17:00
        Assert.True(ScheduleEvaluator.IsActiveAt(ScheduleDays.EveryDay, 9 * 60, 17 * 60, new DateTime(2026, 12, 13, 12, 0, 0)));
        Assert.False(ScheduleEvaluator.IsActiveAt(ScheduleDays.EveryDay, 9 * 60, 17 * 60, new DateTime(2026, 12, 13, 18, 0, 0)));
    }

    [Fact]
    public async Task SqliteTrafficRepository_PersistsCustomFiltersHistoryPriorityAndWeeklyQuotas()
    {
        await _repo.InitializeAsync();

        // 1. Custom filter CRUD
        var filterId = await _repo.UpsertCustomFilterRuleAsync(new CustomFilterRule
        {
            Name = "Night Block Cloud",
            ExePath = @"C:\Apps\sync.exe",
            DisplayName = "Cloud Sync",
            RemoteAddresses = "203.0.113.0/24",
            RemotePorts = "443",
            Protocol = FilterRuleProtocol.Tcp,
            Zone = NetworkZone.Internet,
            Direction = FilterRuleDirection.Outbound,
            Action = FilterRuleAction.Block,
            IsEnabled = true,
            ScheduleEnabled = true,
            ScheduleDays = ScheduleDays.Weekdays,
            ScheduleStartMinutes = 9 * 60,
            ScheduleEndMinutes = 17 * 60
        });

        Assert.True(filterId > 0);
        var loadedFilters = await _repo.GetCustomFilterRulesAsync();
        var savedFilter = Assert.Single(loadedFilters);
        Assert.Equal("Night Block Cloud", savedFilter.Name);
        Assert.Equal("443", savedFilter.RemotePorts);
        Assert.Equal(FilterRuleProtocol.Tcp, savedFilter.Protocol);
        Assert.True(savedFilter.ScheduleEnabled);

        await _repo.DeleteCustomFilterRuleAsync(filterId);
        Assert.Empty(await _repo.GetCustomFilterRulesAsync());

        // 2. Throttle Priority persistence
        await _repo.UpsertThrottleRuleAsync(new AppThrottleRule
        {
            ExePath = @"C:\Apps\game.exe",
            DisplayName = "Game",
            LimitBytesPerSec = 0,
            Priority = AppPriorityLevel.Critical
        });
        var throttles = await _repo.GetThrottleRulesAsync();
        var savedThrottle = Assert.Single(throttles);
        Assert.Equal(AppPriorityLevel.Critical, savedThrottle.Priority);

        // 3. Weekly Quota + AutoThrottle persistence
        var quotaId = await _repo.UpsertQuotaAsync(new DataQuota
        {
            ExePath = @"C:\Apps\stream.exe",
            DisplayName = "Stream",
            Period = QuotaPeriod.Weekly,
            LimitBytes = 2L * 1024 * 1024 * 1024,
            WarnPercent = 85,
            ExceedAction = QuotaExceedAction.AutoThrottle,
            ThrottleBytesPerSecOnExceed = 512 * 1024L,
            IsEnabled = true
        });
        Assert.True(quotaId > 0);
        var savedQuota = Assert.Single(await _repo.GetQuotasAsync());
        Assert.Equal(QuotaPeriod.Weekly, savedQuota.Period);
        Assert.Equal(QuotaExceedAction.AutoThrottle, savedQuota.EffectiveExceedAction);
        Assert.Equal(512 * 1024L, savedQuota.ThrottleBytesPerSecOnExceed);

        // 4. Connection history batch upsert increments HitCount
        var t1 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddSeconds(20);
        await _repo.RecordConnectionHistoryBatchAsync(
            t1,
            [
                new ConnectionHistoryEntry
                {
                    ExePath = @"C:\Apps\chrome.exe",
                    DisplayName = "Chrome",
                    Protocol = "TCPv4",
                    RemoteAddress = "1.1.1.1",
                    RemotePort = 443,
                    RemoteHostname = "one.one.one.one",
                    Zone = NetworkZone.Internet,
                    FirstSeenUtc = t1,
                    LastSeenUtc = t1,
                    HitCount = 1
                }
            ]);
        await _repo.RecordConnectionHistoryBatchAsync(
            t2,
            [
                new ConnectionHistoryEntry
                {
                    ExePath = @"C:\Apps\chrome.exe",
                    DisplayName = "Chrome",
                    Protocol = "TCPv4",
                    RemoteAddress = "1.1.1.1",
                    RemotePort = 443,
                    RemoteHostname = "one.one.one.one",
                    Zone = NetworkZone.Internet,
                    FirstSeenUtc = t2,
                    LastSeenUtc = t2,
                    HitCount = 1
                }
            ]);

        var history = await _repo.GetConnectionHistoryAsync(50);
        var entry = Assert.Single(history);
        Assert.Equal(2, entry.HitCount);
        Assert.Equal(t1, entry.FirstSeenUtc);
        Assert.Equal(t2, entry.LastSeenUtc);

        await _repo.ClearConnectionHistoryAsync();
        Assert.Empty(await _repo.GetConnectionHistoryAsync(50));
    }

    [Fact]
    public async Task TrafficTrackerEngine_MasterSwitchesQosQuickBlockAndTerminateWorkCorrectly()
    {
        await _repo.InitializeAsync();
        var firewall = new MockFirewall();
        var throttle = new MockThrottle();
        var terminator = new MockTerminator();

        await using var engine = new TrafficTrackerEngine(
            _repo,
            firewall,
            new StubMonitor(),
            new StubInspector(),
            _settingsService,
            isElevated: true,
            throttleController: throttle,
            connectionTerminator: terminator);

        await engine.StartAsync();

        // Set QoS cap + priority
        await engine.SetAppQosAsync(@"C:\Apps\dl.exe", "Downloader", 256 * 1024L, AppPriorityLevel.High);
        Assert.Equal(1, throttle.AppliedCount);
        Assert.Equal(AppPriorityLevel.High, throttle.LastPriority);

        // Quick block remote IP
        var filterId = await engine.QuickBlockRemoteIpAsync("93.184.216.34", 443);
        Assert.True(filterId > 0);
        Assert.Single(firewall.CustomRules);

        // Master switches disable & re-enable
        await engine.SetMasterSwitchesAsync(blockerEnabled: false, limiterEnabled: false, schedulerEnabled: true);
        Assert.False(engine.BlockerEnabled);
        Assert.False(engine.LimiterEnabled);
        Assert.True(throttle.ClearAllCalled);

        await engine.SetMasterSwitchesAsync(blockerEnabled: true, limiterEnabled: true, schedulerEnabled: true);
        Assert.True(engine.BlockerEnabled);
        Assert.True(engine.LimiterEnabled);
        Assert.True(throttle.AppliedCount >= 2);

        // Terminate socket records alert
        var conn = new ActiveConnection
        {
            ProcessId = 4242,
            DisplayName = "Downloader",
            ExePath = @"C:\Apps\dl.exe",
            Protocol = "TCPv4",
            LocalAddress = "192.168.1.10",
            LocalPort = 51000,
            RemoteAddress = "93.184.216.34",
            RemotePort = 443,
            State = "ESTABLISHED"
        };
        var (ok, msg) = await engine.TryTerminateConnectionAsync(conn);
        Assert.True(ok);
        Assert.Contains("Closed", msg);

        var alerts = await engine.GetAlertsAsync(20);
        Assert.Contains(alerts, a => a.Category == AlertCategory.ConnectionTerminated);

        await engine.StopAsync();
    }

    [Fact]
    public void NetworkDiagnosticsService_ParseRdapJson_ExtractsOwnershipCidrAndAbuseContact()
    {
        const string sampleRdap = """
            {
              "handle": "NET-1-1-1-0-2",
              "name": "APNIC-LABS",
              "country": "AU",
              "status": ["active"],
              "cidr0_cidrs": [
                { "v4prefix": "1.1.1.0", "length": 24 }
              ],
              "entities": [
                {
                  "roles": ["registrant", "abuse"],
                  "vcardArray": [
                    "vcard",
                    [
                      ["version", {}, "text", "4.0"],
                      ["fn", {}, "text", "Cloudflare Research"],
                      ["email", {}, "text", "abuse@cloudflare.com"]
                    ]
                  ]
                }
              ]
            }
            """;

        var result = NetworkDiagnosticsService.ParseRdapJson("1.1.1.1", "1.1.1.1", "one.one.one.one", sampleRdap);

        Assert.Equal("1.1.1.1", result.ResolvedIp);
        Assert.Equal(NetworkZone.Internet, result.Zone);
        Assert.Equal("Cloudflare Research", result.Organization);
        Assert.Equal("APNIC-LABS", result.NetworkName);
        Assert.Equal("1.1.1.0/24", result.Cidr);
        Assert.Equal("AU", result.Country);
        Assert.Equal("NET-1-1-1-0-2", result.Handle);
        Assert.Equal("abuse@cloudflare.com", result.AbuseEmail);
        Assert.Equal("active", result.Status);
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private UserSettings _settings = new();
        public UserSettings Load() => _settings;
        public void Save(UserSettings settings) => _settings = settings;
    }

    private sealed class MockFirewall : IFirewallController
    {
        public bool IsAvailable => true;
        public List<CustomFilterRule> CustomRules { get; } = [];

        public Task<IReadOnlyList<AppFirewallRule>> GetManagedRulesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppFirewallRule>>([]);

        public Task SetAppBlockAsync(string exePath, string displayName, bool blockOutbound, bool blockInbound, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task UnblockAllAsync(CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<bool> IsLockdownActiveAsync(CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task SetLockdownModeAsync(bool enable, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ApplyCustomFilterRuleAsync(CustomFilterRule rule, CancellationToken ct = default)
        {
            CustomRules.RemoveAll(r => r.Id == rule.Id);
            CustomRules.Add(rule);
            return Task.CompletedTask;
        }

        public Task RemoveCustomFilterRuleAsync(long ruleId, CancellationToken ct = default)
        {
            CustomRules.RemoveAll(r => r.Id == ruleId);
            return Task.CompletedTask;
        }

        public Task RemoveAllCustomFilterRulesAsync(CancellationToken ct = default)
        {
            CustomRules.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class MockThrottle : IBandwidthThrottleController
    {
        public int AppliedCount { get; private set; }
        public bool ClearAllCalled { get; private set; }
        public AppPriorityLevel LastPriority { get; private set; }

        public ThrottleCapability GetCapability() =>
            new(ThrottleSupportStatus.Supported, "Supported");

        public Task<IReadOnlyList<AppThrottleRule>> GetManagedThrottlesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppThrottleRule>>([]);

        public Task SetAppThrottleAsync(string exePath, string displayName, long bytesPerSecondLimit, CancellationToken ct = default) =>
            SetAppQosPolicyAsync(exePath, displayName, bytesPerSecondLimit, AppPriorityLevel.Normal, ct);

        public Task SetAppQosPolicyAsync(string exePath, string displayName, long bytesPerSecondLimit, AppPriorityLevel priority, CancellationToken ct = default)
        {
            AppliedCount++;
            LastPriority = priority;
            return Task.CompletedTask;
        }

        public Task RemoveAppThrottleAsync(string exePath, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ClearAllThrottlesAsync(CancellationToken ct = default)
        {
            ClearAllCalled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class MockTerminator : IConnectionTerminator
    {
        public bool TryTerminateConnection(ActiveConnection connection, out string message)
        {
            message = $"Closed {connection.Protocol} {connection.LocalEndpoint} -> {connection.RemoteEndpoint}.";
            return true;
        }
    }

    private sealed class StubMonitor : INetworkTrafficMonitor
    {
        public string ModeName => "Stub";
        public bool IsRunning { get; private set; }
        public bool ExcludeLoopbackTraffic { get; set; }
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public IReadOnlyList<ProcessTrafficDelta> DrainDeltas() => [];
        public NetworkInterfaceInfo GetPrimaryInterface() => new();
        public void Dispose() { }
    }

    private sealed class StubInspector : IConnectionInspector
    {
        public IReadOnlyList<ActiveConnection> GetActiveConnections() => [];
    }
}
