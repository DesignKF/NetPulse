using NetPulse.Core.Models;
using NetPulse.Core.Storage;

namespace NetPulse.Core.Tests;

public sealed class SqliteTrafficRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteTrafficRepository _repo;

    public SqliteTrafficRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"netpulse-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteTrafficRepository(Path.Combine(_tempDir, "test.db"));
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
            // Ignore transient file lock cleanup on Windows/Linux.
        }
    }

    [Fact]
    public async Task InitializeAndRecordBatch_PopulatesAllGranularitiesAndTotals()
    {
        await _repo.InitializeAsync();
        var now = DateTime.UtcNow;

        await _repo.RecordTrafficBatchAsync(now,
        [
            new ProcessTrafficDelta(100, "chrome", @"C:\Apps\chrome.exe", "Google Chrome", "Google LLC", 2_000_000, 500_000),
            new ProcessTrafficDelta(100, "chrome", @"C:\Apps\chrome.exe", "Google Chrome", "Google LLC", 1_000_000, 250_000),
            new ProcessTrafficDelta(200, "Code", @"C:\Apps\Code.exe", "VS Code", "Microsoft", 600_000, 150_000)
        ]);

        var totals = await _repo.GetTotalsAsync(null, null);
        Assert.Equal(3_600_000, totals.Received);
        Assert.Equal(900_000, totals.Sent);

        var apps = await _repo.GetAppUsageAsync(null, null);
        Assert.Equal(2, apps.Count);
        Assert.Equal("Google Chrome", apps[0].DisplayName);
        Assert.Equal(3_750_000, apps[0].TotalBytes);
        Assert.Equal(83.33, apps[0].UsageSharePercent);
        Assert.Equal("VS Code", apps[1].DisplayName);
        Assert.Equal(750_000, apps[1].TotalBytes);

        var minuteBuckets = await _repo.GetUsageHistoryAsync(BucketGranularity.Minute, now.AddMinutes(-5), now.AddMinutes(5));
        var hourBuckets = await _repo.GetUsageHistoryAsync(BucketGranularity.Hour, now.AddHours(-1), now.AddHours(1));
        var dayBuckets = await _repo.GetUsageHistoryAsync(BucketGranularity.Day, now.AddDays(-1), now.AddDays(1));

        Assert.Single(minuteBuckets);
        Assert.Single(hourBuckets);
        Assert.Single(dayBuckets);
        Assert.Equal(4_500_000, dayBuckets[0].TotalBytes);
    }

    [Fact]
    public async Task GetAppUsage_FiltersHistoricalDatesAndExePath()
    {
        await _repo.InitializeAsync();

        var day1 = DateTime.UtcNow.AddDays(-150);
        var day2 = DateTime.UtcNow.AddDays(-2);

        await _repo.RecordTrafficBatchAsync(day1,
        [
            new ProcessTrafficDelta(1, "steam", @"C:\Apps\steam.exe", "Steam", "Valve", 10_000, 1_000)
        ]);

        await _repo.RecordTrafficBatchAsync(day2,
        [
            new ProcessTrafficDelta(2, "chrome", @"C:\Apps\chrome.exe", "Chrome", "Google", 20_000, 5_000)
        ]);

        var oldApps = await _repo.GetAppUsageAsync(day1.AddDays(-1), day1.AddDays(1));
        Assert.Single(oldApps);
        Assert.Equal("Steam", oldApps[0].DisplayName);

        var recentApps = await _repo.GetAppUsageAsync(day2.AddDays(-1), DateTime.UtcNow);
        Assert.Single(recentApps);
        Assert.Equal("Chrome", recentApps[0].DisplayName);

        var steamHistory = await _repo.GetUsageHistoryAsync(
            BucketGranularity.Day,
            day1.AddDays(-5),
            DateTime.UtcNow,
            @"C:\Apps\steam.exe");
        Assert.Single(steamHistory);
        Assert.Equal(11_000, steamHistory[0].TotalBytes);
    }

    [Fact]
    public async Task FirewallRules_UpsertUpdateAndDelete_Works()
    {
        await _repo.InitializeAsync();

        var rule = new AppFirewallRule
        {
            ExePath = @"C:\Apps\discord.exe",
            DisplayName = "Discord",
            BlockOutbound = true,
            BlockInbound = false
        };

        await _repo.UpsertFirewallRuleAsync(rule);
        var rules = await _repo.GetFirewallRulesAsync();
        Assert.Single(rules);
        Assert.True(rules[0].BlockOutbound);
        Assert.False(rules[0].BlockInbound);

        // Clearing both directions deletes the rule automatically.
        rule.BlockOutbound = false;
        await _repo.UpsertFirewallRuleAsync(rule);
        Assert.Empty(await _repo.GetFirewallRulesAsync());
    }

    [Fact]
    public async Task PruneOldData_TrimsOldMinuteAndHourBucketsButKeepsDailyWithinRetention()
    {
        await _repo.InitializeAsync();

        var oldDate = DateTime.UtcNow.AddDays(-100);
        var recentDate = DateTime.UtcNow;

        await _repo.RecordTrafficBatchAsync(oldDate,
        [
            new ProcessTrafficDelta(1, "app", @"C:\Apps\app.exe", "App", "", 5_000, 1_000)
        ]);
        await _repo.RecordTrafficBatchAsync(recentDate,
        [
            new ProcessTrafficDelta(1, "app", @"C:\Apps\app.exe", "App", "", 2_000, 500)
        ]);

        await _repo.PruneOldDataAsync(dailyRetentionDays: 365);

        var oldMinutes = await _repo.GetUsageHistoryAsync(BucketGranularity.Minute, oldDate.AddDays(-1), oldDate.AddDays(1));
        var oldHours = await _repo.GetUsageHistoryAsync(BucketGranularity.Hour, oldDate.AddDays(-1), oldDate.AddDays(1));
        var oldDays = await _repo.GetUsageHistoryAsync(BucketGranularity.Day, oldDate.AddDays(-1), oldDate.AddDays(1));

        Assert.Empty(oldMinutes);
        Assert.Empty(oldHours);
        Assert.Single(oldDays);
        Assert.Equal(6_000, oldDays[0].TotalBytes);

        var allTime = await _repo.GetTotalsAsync(null, null);
        Assert.Equal(7_000, allTime.Received);
        Assert.Equal(1_500, allTime.Sent);
    }

    [Fact]
    public async Task ClearTrafficHistory_DeletesTrafficButKeepsFirewallRules()
    {
        await _repo.InitializeAsync();

        await _repo.RecordTrafficBatchAsync(DateTime.UtcNow,
        [
            new ProcessTrafficDelta(1, "app", @"C:\Apps\app.exe", "App", "", 1000, 500)
        ]);
        await _repo.UpsertFirewallRuleAsync(new AppFirewallRule
        {
            ExePath = @"C:\Apps\app.exe",
            DisplayName = "App",
            BlockOutbound = true,
            BlockInbound = true
        });

        await _repo.ClearTrafficHistoryAsync();

        Assert.Empty(await _repo.GetAppUsageAsync(null, null));
        Assert.Single(await _repo.GetFirewallRulesAsync());
    }
}
