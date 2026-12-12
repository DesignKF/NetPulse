using System.Collections.Concurrent;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public sealed class TrafficTrackerEngine : IAsyncDisposable
{
    private const int MaxLiveSamples = 900; // 15 minutes at 1 Hz
    private const int MaxAppSparkline = 60; // 1 minute per app

    private readonly ITrafficRepository _repository;
    private readonly IFirewallController _firewallController;
    private readonly INetworkTrafficMonitor _liveMonitor;
    private readonly IConnectionInspector _liveConnectionInspector;
    private readonly SimulatedNetworkMonitor _simulatedMonitor;
    private readonly ISettingsService _settingsService;
    private readonly bool _isElevated;
    private readonly TimeSpan _tickInterval;
    private readonly TimeSpan _flushInterval;

    private readonly object _stateLock = new();
    private readonly Queue<TrafficSample> _samples = new(MaxLiveSamples);
    private readonly Dictionary<string, SessionAppState> _sessionApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProcessTrafficDelta> _pendingFlush = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppFirewallRule> _firewallRules = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _connectionCountsByExe = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private DateTime _lastTickUtc;
    private DateTime _lastFlushUtc;
    private DateTime _todayDateLocal;
    private bool _demoMode;

    private long _liveDownloadBps;
    private long _liveUploadBps;
    private long _peakDownloadBps;
    private long _peakUploadBps;
    private long _sessionReceived;
    private long _sessionSent;
    private long _dbTodayReceived;
    private long _dbTodaySent;
    private long _dbLast30DaysReceived;
    private long _dbLast30DaysSent;
    private long _dbAllTimeReceived;
    private long _dbAllTimeSent;
    private int _activeConnectionsCount;

    public event EventHandler? TickUpdated;

    public TrafficTrackerEngine(
        ITrafficRepository repository,
        IFirewallController firewallController,
        INetworkTrafficMonitor liveMonitor,
        IConnectionInspector liveConnectionInspector,
        ISettingsService settingsService,
        bool isElevated,
        SimulatedNetworkMonitor? simulatedMonitor = null,
        TimeSpan? tickInterval = null,
        TimeSpan? flushInterval = null)
    {
        _repository = repository;
        _firewallController = firewallController;
        _liveMonitor = liveMonitor;
        _liveConnectionInspector = liveConnectionInspector;
        _settingsService = settingsService;
        _isElevated = isElevated;
        _simulatedMonitor = simulatedMonitor ?? new SimulatedNetworkMonitor();
        _tickInterval = tickInterval ?? TimeSpan.FromSeconds(1);
        _flushInterval = flushInterval ?? TimeSpan.FromSeconds(15);
    }

    public bool IsRunning { get; private set; }
    public bool IsDemoMode => _demoMode;
    public bool IsElevated => _isElevated;

    private INetworkTrafficMonitor ActiveMonitor => _demoMode ? _simulatedMonitor : _liveMonitor;
    private IConnectionInspector ActiveConnectionInspector => _demoMode ? _simulatedMonitor : _liveConnectionInspector;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (IsRunning)
        {
            return;
        }

        await _repository.InitializeAsync(ct).ConfigureAwait(false);

        var settings = _settingsService.Load();
        _demoMode = settings.DemoMode;
        _liveMonitor.ExcludeLoopbackTraffic = settings.ExcludeLoopbackTraffic;
        _simulatedMonitor.ExcludeLoopbackTraffic = settings.ExcludeLoopbackTraffic;

        await _repository.PruneOldDataAsync(settings.RetentionDays, ct).ConfigureAwait(false);
        await RefreshHistoricalBaselinesAsync(ct).ConfigureAwait(false);
        await LoadFirewallRulesAsync(ct).ConfigureAwait(false);

        _todayDateLocal = DateTime.Today;
        _lastTickUtc = DateTime.UtcNow;
        _lastFlushUtc = DateTime.UtcNow;

        ActiveMonitor.Start();
        IsRunning = true;

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!IsRunning)
        {
            return;
        }

        IsRunning = false;
        _cts?.Cancel();

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _liveMonitor.Stop();
        _simulatedMonitor.Stop();

        await FlushPendingAsync(ct).ConfigureAwait(false);

        _cts?.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public void SetDemoMode(bool enabled)
    {
        if (_demoMode == enabled)
        {
            return;
        }

        lock (_stateLock)
        {
            ActiveMonitor.Stop();
            _demoMode = enabled;
            _liveDownloadBps = 0;
            _liveUploadBps = 0;

            foreach (var app in _sessionApps.Values)
            {
                app.CurrentDownloadBps = 0;
                app.CurrentUploadBps = 0;
            }

            if (IsRunning)
            {
                ActiveMonitor.Start();
            }
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void SetExcludeLoopback(bool exclude)
    {
        _liveMonitor.ExcludeLoopbackTraffic = exclude;
        _simulatedMonitor.ExcludeLoopbackTraffic = exclude;
    }

    public OverallStatistics GetOverallStatistics()
    {
        lock (_stateLock)
        {
            long pendingRecv = 0;
            long pendingSent = 0;
            foreach (var p in _pendingFlush.Values)
            {
                pendingRecv += p.BytesReceived;
                pendingSent += p.BytesSent;
            }

            return new OverallStatistics
            {
                LiveDownloadBps = _liveDownloadBps,
                LiveUploadBps = _liveUploadBps,
                PeakDownloadBps = _peakDownloadBps,
                PeakUploadBps = _peakUploadBps,
                SessionReceived = _sessionReceived,
                SessionSent = _sessionSent,
                TodayReceived = _dbTodayReceived + pendingRecv,
                TodaySent = _dbTodaySent + pendingSent,
                Last30DaysReceived = _dbLast30DaysReceived + pendingRecv,
                Last30DaysSent = _dbLast30DaysSent + pendingSent,
                AllTimeReceived = _dbAllTimeReceived + pendingRecv,
                AllTimeSent = _dbAllTimeSent + pendingSent,
                ActiveAppsCount = _sessionApps.Count,
                BlockedAppsCount = _firewallRules.Values.Count(r => r.IsBlockingAny),
                ActiveConnectionsCount = _activeConnectionsCount,
                MonitoringMode = ActiveMonitor.ModeName,
                IsElevated = _isElevated
            };
        }
    }

    public IReadOnlyList<TrafficSample> GetLiveSamples(LiveWindow window)
    {
        var count = (int)window;
        lock (_stateLock)
        {
            if (_samples.Count <= count)
            {
                return _samples.ToArray();
            }

            return _samples.Skip(_samples.Count - count).ToArray();
        }
    }

    public IReadOnlyList<AppTrafficSummary> GetSessionAppUsage()
    {
        lock (_stateLock)
        {
            var grandTotal = _sessionApps.Values.Sum(a => a.BytesReceived + a.BytesSent);
            var list = new List<AppTrafficSummary>(_sessionApps.Count);

            foreach (var app in _sessionApps.Values)
            {
                _firewallRules.TryGetValue(app.ExePath, out var rule);
                _connectionCountsByExe.TryGetValue(app.ExePath, out var connCount);
                var total = app.BytesReceived + app.BytesSent;

                list.Add(new AppTrafficSummary
                {
                    ExePath = app.ExePath,
                    DisplayName = app.DisplayName,
                    ProcessName = app.ProcessName,
                    Publisher = app.Publisher,
                    BytesReceived = app.BytesReceived,
                    BytesSent = app.BytesSent,
                    CurrentDownloadBps = app.CurrentDownloadBps,
                    CurrentUploadBps = app.CurrentUploadBps,
                    ActiveConnections = connCount,
                    IsBlockedOutbound = rule?.BlockOutbound ?? false,
                    IsBlockedInbound = rule?.BlockInbound ?? false,
                    LastSeenUtc = app.LastSeenUtc,
                    UsageSharePercent = grandTotal > 0 ? Math.Round((double)total / grandTotal * 100.0, 2) : 0,
                    SparklineSamples = app.Sparkline.ToArray()
                });
            }

            return list;
        }
    }

    public async Task<IReadOnlyList<AppTrafficSummary>> GetAppUsageAsync(
        TimeRange range,
        AppSortField sortField,
        bool descending,
        string? searchText = null,
        CancellationToken ct = default)
    {
        List<AppTrafficSummary> items;

        if (range == TimeRange.Session)
        {
            items = GetSessionAppUsage().ToList();
        }
        else
        {
            var (fromUtc, toUtc) = GetUtcBounds(range);
            var dbItems = await _repository.GetAppUsageAsync(fromUtc, toUtc, ct).ConfigureAwait(false);
            var map = new Dictionary<string, AppTrafficSummary>(StringComparer.OrdinalIgnoreCase);

            foreach (var dbItem in dbItems)
            {
                map[dbItem.ExePath] = dbItem;
            }

            lock (_stateLock)
            {
                foreach (var pending in _pendingFlush.Values)
                {
                    if (map.TryGetValue(pending.ExePath, out var existing))
                    {
                        existing.BytesReceived += pending.BytesReceived;
                        existing.BytesSent += pending.BytesSent;
                        existing.LastSeenUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        map[pending.ExePath] = new AppTrafficSummary
                        {
                            ExePath = pending.ExePath,
                            DisplayName = pending.DisplayName,
                            ProcessName = pending.ProcessName,
                            Publisher = pending.Publisher,
                            BytesReceived = pending.BytesReceived,
                            BytesSent = pending.BytesSent,
                            LastSeenUtc = DateTime.UtcNow
                        };
                    }
                }

                long grandTotal = map.Values.Sum(x => x.TotalBytes);
                foreach (var app in map.Values)
                {
                    if (_sessionApps.TryGetValue(app.ExePath, out var live))
                    {
                        app.CurrentDownloadBps = live.CurrentDownloadBps;
                        app.CurrentUploadBps = live.CurrentUploadBps;
                        app.SparklineSamples = live.Sparkline.ToArray();
                    }

                    if (_firewallRules.TryGetValue(app.ExePath, out var rule))
                    {
                        app.IsBlockedOutbound = rule.BlockOutbound;
                        app.IsBlockedInbound = rule.BlockInbound;
                    }

                    if (_connectionCountsByExe.TryGetValue(app.ExePath, out var connCount))
                    {
                        app.ActiveConnections = connCount;
                    }

                    app.UsageSharePercent = grandTotal > 0
                        ? Math.Round((double)app.TotalBytes / grandTotal * 100.0, 2)
                        : 0;
                }
            }

            items = map.Values.ToList();
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var term = searchText.Trim();
            items = items.Where(a =>
                a.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                a.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                a.ExePath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                a.Publisher.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return SortApps(items, sortField, descending);
    }

    public IReadOnlyList<ActiveConnection> GetActiveConnections()
    {
        var connections = ActiveConnectionInspector.GetActiveConnections();
        foreach (var conn in connections)
        {
            if (!string.IsNullOrWhiteSpace(conn.ExePath) &&
                _firewallRules.TryGetValue(conn.ExePath, out var rule) &&
                rule.IsBlockingAny)
            {
                conn.IsBlocked = true;
            }
        }
        return connections;
    }

    public NetworkInterfaceInfo GetPrimaryInterface() => ActiveMonitor.GetPrimaryInterface();

    public IReadOnlyList<AppFirewallRule> GetCurrentFirewallRules() =>
        _firewallRules.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task SetAppBlockAsync(
        string exePath,
        string displayName,
        bool blockOutbound,
        bool blockInbound,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(exePath));
        }

        if (!_demoMode && !_firewallController.IsAvailable)
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to modify Windows Firewall rules.");
        }

        if (!_demoMode)
        {
            await _firewallController
                .SetAppBlockAsync(exePath, displayName, blockOutbound, blockInbound, ct)
                .ConfigureAwait(false);
        }

        var rule = new AppFirewallRule
        {
            ExePath = exePath,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? Path.GetFileNameWithoutExtension(exePath)
                : displayName,
            BlockOutbound = blockOutbound,
            BlockInbound = blockInbound,
            CreatedUtc = DateTime.UtcNow
        };

        if (rule.IsBlockingAny)
        {
            _firewallRules[exePath] = rule;
            await _repository.UpsertFirewallRuleAsync(rule, ct).ConfigureAwait(false);
        }
        else
        {
            _firewallRules.TryRemove(exePath, out _);
            await _repository.DeleteFirewallRuleAsync(exePath, ct).ConfigureAwait(false);
        }

        SyncSimulatedBlocks();
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public Task RemoveAppRuleAsync(string exePath, CancellationToken ct = default) =>
        SetAppBlockAsync(exePath, Path.GetFileNameWithoutExtension(exePath), false, false, ct);

    public async Task UnblockAllAsync(CancellationToken ct = default)
    {
        if (!_demoMode && !_firewallController.IsAvailable)
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to modify Windows Firewall rules.");
        }

        if (!_demoMode)
        {
            await _firewallController.UnblockAllAsync(ct).ConfigureAwait(false);
        }

        var paths = _firewallRules.Keys.ToList();
        _firewallRules.Clear();

        foreach (var path in paths)
        {
            await _repository.DeleteFirewallRuleAsync(path, ct).ConfigureAwait(false);
        }

        SyncSimulatedBlocks();
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task SyncFirewallRulesAsync(CancellationToken ct = default)
    {
        if (!_demoMode && _firewallController.IsAvailable)
        {
            foreach (var rule in _firewallRules.Values)
            {
                await _firewallController
                    .SetAppBlockAsync(rule.ExePath, rule.DisplayName, rule.BlockOutbound, rule.BlockInbound, ct)
                    .ConfigureAwait(false);
            }
        }

        SyncSimulatedBlocks();
    }

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        List<ProcessTrafficDelta> batch;
        lock (_stateLock)
        {
            if (_pendingFlush.Count == 0)
            {
                return;
            }

            batch = _pendingFlush.Values.ToList();
            _pendingFlush.Clear();
        }

        var nowUtc = DateTime.UtcNow;
        await _repository.RecordTrafficBatchAsync(nowUtc, batch, ct).ConfigureAwait(false);
        await RefreshHistoricalBaselinesAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearHistoryAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _pendingFlush.Clear();
            _sessionApps.Clear();
            _samples.Clear();
            _sessionReceived = 0;
            _sessionSent = 0;
            _peakDownloadBps = 0;
            _peakUploadBps = 0;
            _dbTodayReceived = 0;
            _dbTodaySent = 0;
            _dbLast30DaysReceived = 0;
            _dbLast30DaysSent = 0;
            _dbAllTimeReceived = 0;
            _dbAllTimeSent = 0;
        }

        await _repository.ClearTrafficHistoryAsync(ct).ConfigureAwait(false);
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public static (DateTime? FromUtc, DateTime? ToUtc) GetUtcBounds(TimeRange range)
    {
        var now = DateTime.UtcNow;
        return range switch
        {
            TimeRange.Today => (DateTime.Today.ToUniversalTime(), now),
            TimeRange.Last7Days => (DateTime.UtcNow.Date.AddDays(-6), now),
            TimeRange.Last30Days => (DateTime.UtcNow.Date.AddDays(-29), now),
            TimeRange.Last12Months => (DateTime.UtcNow.Date.AddDays(-364), now),
            TimeRange.AllTime => (null, null),
            _ => (null, null)
        };
    }

    public static List<AppTrafficSummary> SortApps(
        List<AppTrafficSummary> items,
        AppSortField sortField,
        bool descending)
    {
        IOrderedEnumerable<AppTrafficSummary> ordered = sortField switch
        {
            AppSortField.DownloadBytes => descending
                ? items.OrderByDescending(a => a.BytesReceived)
                : items.OrderBy(a => a.BytesReceived),
            AppSortField.UploadBytes => descending
                ? items.OrderByDescending(a => a.BytesSent)
                : items.OrderBy(a => a.BytesSent),
            AppSortField.CurrentRate => descending
                ? items.OrderByDescending(a => a.CurrentTotalBps).ThenByDescending(a => a.TotalBytes)
                : items.OrderBy(a => a.CurrentTotalBps).ThenBy(a => a.TotalBytes),
            AppSortField.ActiveConnections => descending
                ? items.OrderByDescending(a => a.ActiveConnections).ThenByDescending(a => a.TotalBytes)
                : items.OrderBy(a => a.ActiveConnections).ThenBy(a => a.TotalBytes),
            AppSortField.Name => descending
                ? items.OrderByDescending(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
            AppSortField.BlockedFirst => descending
                ? items.OrderByDescending(a => a.IsBlocked).ThenByDescending(a => a.TotalBytes)
                : items.OrderBy(a => a.IsBlocked).ThenByDescending(a => a.TotalBytes),
            _ => descending
                ? items.OrderByDescending(a => a.TotalBytes)
                : items.OrderBy(a => a.TotalBytes)
        };

        return ordered.ToList();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_tickInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await ProcessTickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep monitoring loop resilient against transient OS errors.
            }
        }
    }

    private async Task ProcessTickAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var deltas = ActiveMonitor.DrainDeltas();
        var connections = ActiveConnectionInspector.GetActiveConnections();

        var connCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in connections)
        {
            if (!string.IsNullOrWhiteSpace(c.ExePath))
            {
                connCounts[c.ExePath] = connCounts.TryGetValue(c.ExePath, out var existing) ? existing + 1 : 1;
            }
        }

        bool shouldFlush;
        lock (_stateLock)
        {
            var elapsedSeconds = Math.Max(0.25, (nowUtc - _lastTickUtc).TotalSeconds);
            _lastTickUtc = nowUtc;

            // Detect local day rollover so "Today" stats reset at local midnight.
            var localDate = DateTime.Today;
            if (localDate != _todayDateLocal)
            {
                _todayDateLocal = localDate;
                _dbTodayReceived = 0;
                _dbTodaySent = 0;
            }

            long tickRecv = 0;
            long tickSent = 0;
            var activeRates = new Dictionary<string, (long DownBps, long UpBps)>(StringComparer.OrdinalIgnoreCase);

            foreach (var delta in deltas)
            {
                if (delta.BytesReceived <= 0 && delta.BytesSent <= 0)
                {
                    continue;
                }

                tickRecv += delta.BytesReceived;
                tickSent += delta.BytesSent;

                var dlRate = (long)(delta.BytesReceived / elapsedSeconds);
                var ulRate = (long)(delta.BytesSent / elapsedSeconds);

                if (activeRates.TryGetValue(delta.ExePath, out var r))
                {
                    activeRates[delta.ExePath] = (r.DownBps + dlRate, r.UpBps + ulRate);
                }
                else
                {
                    activeRates[delta.ExePath] = (dlRate, ulRate);
                }

                if (!_sessionApps.TryGetValue(delta.ExePath, out var appState))
                {
                    appState = new SessionAppState
                    {
                        ExePath = delta.ExePath,
                        ProcessName = delta.ProcessName,
                        DisplayName = delta.DisplayName,
                        Publisher = delta.Publisher
                    };
                    _sessionApps[delta.ExePath] = appState;
                }

                appState.BytesReceived += delta.BytesReceived;
                appState.BytesSent += delta.BytesSent;
                appState.LastSeenUtc = nowUtc;

                if (_pendingFlush.TryGetValue(delta.ExePath, out var pending))
                {
                    _pendingFlush[delta.ExePath] = pending with
                    {
                        BytesReceived = pending.BytesReceived + delta.BytesReceived,
                        BytesSent = pending.BytesSent + delta.BytesSent
                    };
                }
                else
                {
                    _pendingFlush[delta.ExePath] = delta;
                }
            }

            foreach (var app in _sessionApps.Values)
            {
                if (activeRates.TryGetValue(app.ExePath, out var rates))
                {
                    app.CurrentDownloadBps = rates.DownBps;
                    app.CurrentUploadBps = rates.UpBps;
                }
                else
                {
                    app.CurrentDownloadBps = 0;
                    app.CurrentUploadBps = 0;
                }

                app.Sparkline.Enqueue(app.CurrentDownloadBps + app.CurrentUploadBps);
                while (app.Sparkline.Count > MaxAppSparkline)
                {
                    app.Sparkline.Dequeue();
                }
            }

            _liveDownloadBps = (long)(tickRecv / elapsedSeconds);
            _liveUploadBps = (long)(tickSent / elapsedSeconds);
            _peakDownloadBps = Math.Max(_peakDownloadBps, _liveDownloadBps);
            _peakUploadBps = Math.Max(_peakUploadBps, _liveUploadBps);

            _sessionReceived += tickRecv;
            _sessionSent += tickSent;

            _samples.Enqueue(new TrafficSample(nowUtc, _liveDownloadBps, _liveUploadBps));
            while (_samples.Count > MaxLiveSamples)
            {
                _samples.Dequeue();
            }

            _connectionCountsByExe = connCounts;
            _activeConnectionsCount = connections.Count;

            shouldFlush = nowUtc - _lastFlushUtc >= _flushInterval && _pendingFlush.Count > 0;
        }

        if (shouldFlush)
        {
            _lastFlushUtc = nowUtc;
            await FlushPendingAsync(ct).ConfigureAwait(false);
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task RefreshHistoricalBaselinesAsync(CancellationToken ct)
    {
        var today = await _repository.GetTotalsAsync(DateTime.Today.ToUniversalTime(), DateTime.UtcNow, ct).ConfigureAwait(false);
        var last30 = await _repository.GetTotalsAsync(DateTime.UtcNow.Date.AddDays(-29), DateTime.UtcNow, ct).ConfigureAwait(false);
        var allTime = await _repository.GetTotalsAsync(null, null, ct).ConfigureAwait(false);

        lock (_stateLock)
        {
            _dbTodayReceived = today.Received;
            _dbTodaySent = today.Sent;
            _dbLast30DaysReceived = last30.Received;
            _dbLast30DaysSent = last30.Sent;
            _dbAllTimeReceived = allTime.Received;
            _dbAllTimeSent = allTime.Sent;
        }
    }

    private async Task LoadFirewallRulesAsync(CancellationToken ct)
    {
        _firewallRules.Clear();

        var dbRules = await _repository.GetFirewallRulesAsync(ct).ConfigureAwait(false);
        foreach (var rule in dbRules)
        {
            if (rule.IsBlockingAny)
            {
                _firewallRules[rule.ExePath] = rule;
            }
        }

        if (_firewallController.IsAvailable)
        {
            try
            {
                var osRules = await _firewallController.GetManagedRulesAsync(ct).ConfigureAwait(false);
                foreach (var osRule in osRules)
                {
                    if (osRule.IsBlockingAny)
                    {
                        _firewallRules[osRule.ExePath] = osRule;
                        await _repository.UpsertFirewallRuleAsync(osRule, ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Do not block startup if Windows Firewall service is temporarily unavailable.
            }
        }

        SyncSimulatedBlocks();
    }

    private void SyncSimulatedBlocks()
    {
        _simulatedMonitor.SetBlockedPaths(
            _firewallRules.Values.Where(r => r.IsBlockingAny).Select(r => r.ExePath));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private sealed class SessionAppState
    {
        public string ExePath { get; init; } = string.Empty;
        public string ProcessName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public long BytesReceived { get; set; }
        public long BytesSent { get; set; }
        public long CurrentDownloadBps { get; set; }
        public long CurrentUploadBps { get; set; }
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public Queue<long> Sparkline { get; } = new(MaxAppSparkline);
    }
}
