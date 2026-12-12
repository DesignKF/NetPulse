using System.Collections.Concurrent;
using System.Globalization;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public sealed class TrafficTrackerEngine : IAsyncDisposable
{
    private const int MaxLiveSamples = 900; // 15 minutes at 1 Hz
    private const int MaxAppSparkline = 60; // 1 minute per app

    private readonly ITrafficRepository _repository;
    private readonly IFirewallController _firewallController;
    private readonly IBandwidthThrottleController _throttleController;
    private readonly INetworkTrafficMonitor _liveMonitor;
    private readonly IConnectionInspector _liveConnectionInspector;
    private readonly SimulatedNetworkMonitor _simulatedMonitor;
    private readonly ISettingsService _settingsService;
    private readonly bool _isElevated;
    private readonly TimeSpan _tickInterval;
    private readonly TimeSpan _flushInterval;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _quotaEvalGate = new(1, 1);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly Queue<TrafficSample> _samples = new(MaxLiveSamples);
    private readonly Dictionary<string, SessionAppState> _sessionApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProcessTrafficDelta> _pendingFlush = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppFirewallRule> _firewallRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppThrottleRule> _throttleRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppTrustRecord> _trustRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingConnectPrompt> _pendingPrompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DataQuota> _quotas = [];
    private Dictionary<string, int> _connectionCountsByExe = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private DateTime _lastTickUtc;
    private DateTime _lastFlushUtc;
    private DateTime _todayDateLocal;
    private int _ticksSinceQuotaCheck;
    private bool _demoMode;
    private bool _lockdownActive;
    private bool _askToConnectEnabled;
    private bool _askToConnectBlockUntilApproved;
    private int _unreadAlertsCount;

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
    public event EventHandler<AlertEvent>? AlertRaised;
    public event EventHandler<PendingConnectPrompt>? PendingPromptAdded;

    public TrafficTrackerEngine(
        ITrafficRepository repository,
        IFirewallController firewallController,
        INetworkTrafficMonitor liveMonitor,
        IConnectionInspector liveConnectionInspector,
        ISettingsService settingsService,
        bool isElevated,
        SimulatedNetworkMonitor? simulatedMonitor = null,
        TimeSpan? tickInterval = null,
        TimeSpan? flushInterval = null,
        IBandwidthThrottleController? throttleController = null)
    {
        _repository = repository;
        _firewallController = firewallController;
        _throttleController = throttleController ?? new NoOpBandwidthThrottleController();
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
    public bool IsLockdownActive => _lockdownActive;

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
        _askToConnectEnabled = settings.AskToConnectEnabled;
        _askToConnectBlockUntilApproved = settings.AskToConnectBlockUntilApproved;
        _liveMonitor.ExcludeLoopbackTraffic = settings.ExcludeLoopbackTraffic;
        _simulatedMonitor.ExcludeLoopbackTraffic = settings.ExcludeLoopbackTraffic;

        await _repository.PruneOldDataAsync(settings.RetentionDays, ct).ConfigureAwait(false);
        await RefreshHistoricalBaselinesAsync(ct).ConfigureAwait(false);
        await LoadFirewallRulesAsync(ct).ConfigureAwait(false);
        await LoadProtectionStateAsync(ct).ConfigureAwait(false);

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

        SyncSimulatedBlocks();
        SyncSimulatedThrottles();
        _simulatedMonitor.SetLockdown(_lockdownActive);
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
                IsLockdownActive = _lockdownActive,
                ThrottledAppsCount = _throttleRules.Count,
                UnreadAlertsCount = _unreadAlertsCount,
                PendingApprovalsCount = _pendingPrompts.Count,
                ActiveQuotasCount = _quotas.Count(q => q.IsEnabled),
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
                _throttleRules.TryGetValue(app.ExePath, out var throttle);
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
                    BlockExpiresAtUtc = rule?.ExpiresAtUtc,
                    BlockUntilRestart = rule?.UntilRestart ?? false,
                    ThrottleLimitBytesPerSec = throttle?.LimitBytesPerSec ?? 0,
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
                        app.BlockExpiresAtUtc = rule.ExpiresAtUtc;
                        app.BlockUntilRestart = rule.UntilRestart;
                    }

                    if (_throttleRules.TryGetValue(app.ExePath, out var throttle))
                    {
                        app.ThrottleLimitBytesPerSec = throttle.LimitBytesPerSec;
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
            if (_lockdownActive)
            {
                conn.IsBlocked = true;
                continue;
            }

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

    public Task SetAppBlockAsync(
        string exePath,
        string displayName,
        bool blockOutbound,
        bool blockInbound,
        CancellationToken ct = default) =>
        SetAppBlockAsync(exePath, displayName, blockOutbound, blockInbound, duration: null, untilRestart: false, ct);

    public async Task SetAppBlockAsync(
        string exePath,
        string displayName,
        bool blockOutbound,
        bool blockInbound,
        TimeSpan? duration,
        bool untilRestart = false,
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

        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(exePath)
            : displayName;

        var rule = new AppFirewallRule
        {
            ExePath = exePath,
            DisplayName = safeName,
            BlockOutbound = blockOutbound,
            BlockInbound = blockInbound,
            CreatedUtc = DateTime.UtcNow,
            ExpiresAtUtc = duration.HasValue && duration.Value > TimeSpan.Zero
                ? DateTime.UtcNow.Add(duration.Value)
                : null,
            UntilRestart = untilRestart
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
        SetAppBlockAsync(exePath, Path.GetFileNameWithoutExtension(exePath), false, false, null, false, ct);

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

    // --- Panic Lockdown ---
    public async Task SetLockdownModeAsync(bool enable, CancellationToken ct = default)
    {
        if (!_demoMode && !_firewallController.IsAvailable)
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to toggle Panic Lockdown in Windows Firewall.");
        }

        if (!_demoMode)
        {
            await _firewallController.SetLockdownModeAsync(enable, ct).ConfigureAwait(false);
        }

        _lockdownActive = enable;
        _simulatedMonitor.SetLockdown(enable);

        await RaiseAlertAsync(new AlertEvent
        {
            Category = AlertCategory.LockdownChanged,
            Severity = enable ? AlertSeverity.Critical : AlertSeverity.Info,
            Title = enable ? "Panic Lockdown Enabled" : "Panic Lockdown Disabled",
            Message = enable
                ? "All outbound and inbound network traffic is currently blocked."
                : "Global network access has been restored."
        }, ct).ConfigureAwait(false);

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    // --- Ask-to-Connect ---
    public async Task SetAskToConnectAsync(bool enabled, bool blockUntilApproved, CancellationToken ct = default)
    {
        _askToConnectEnabled = enabled;
        _askToConnectBlockUntilApproved = blockUntilApproved;

        if (enabled && _trustRecords.IsEmpty)
        {
            List<AppTrafficSummary> snapshot;
            lock (_stateLock)
            {
                snapshot = _sessionApps.Values.Select(a => new AppTrafficSummary
                {
                    ExePath = a.ExePath,
                    DisplayName = a.DisplayName
                }).ToList();
            }

            foreach (var app in snapshot)
            {
                if (!IsSyntheticExePath(app.ExePath))
                {
                    var rec = new AppTrustRecord(app.ExePath, app.DisplayName, TrustDecision.Allowed, DateTime.UtcNow);
                    _trustRecords[app.ExePath] = rec;
                    await _repository.UpsertTrustRecordAsync(rec, ct).ConfigureAwait(false);
                }
            }
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<PendingConnectPrompt> GetPendingPrompts() =>
        _pendingPrompts.Values.OrderByDescending(p => p.DetectedUtc).ToList();

    public async Task ResolvePendingPromptAsync(
        string exePath,
        TrustDecision decision,
        TimeSpan? tempBlockDuration = null,
        CancellationToken ct = default)
    {
        _pendingPrompts.TryRemove(exePath, out var prompt);
        var displayName = prompt?.DisplayName ?? Path.GetFileNameWithoutExtension(exePath);

        var trustRecord = new AppTrustRecord(exePath, displayName, decision, DateTime.UtcNow);
        _trustRecords[exePath] = trustRecord;
        await _repository.UpsertTrustRecordAsync(trustRecord, ct).ConfigureAwait(false);

        if (decision == TrustDecision.Allowed)
        {
            if (_firewallRules.ContainsKey(exePath) && (_demoMode || _firewallController.IsAvailable))
            {
                await SetAppBlockAsync(exePath, displayName, false, false, null, false, ct).ConfigureAwait(false);
            }
        }
        else if (decision == TrustDecision.Blocked)
        {
            if (_demoMode || _firewallController.IsAvailable)
            {
                await SetAppBlockAsync(exePath, displayName, true, true, tempBlockDuration, false, ct).ConfigureAwait(false);
            }
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public string SimulateNewUnknownApp()
    {
        var path = _simulatedMonitor.InjectUnknownApp();
        if (!_askToConnectEnabled)
        {
            _askToConnectEnabled = true;
        }
        return path;
    }

    // --- Data Quotas ---
    public IReadOnlyList<DataQuota> GetQuotas()
    {
        lock (_quotas)
        {
            return _quotas.Select(q => new DataQuota
            {
                Id = q.Id,
                ExePath = q.ExePath,
                DisplayName = q.DisplayName,
                Period = q.Period,
                LimitBytes = q.LimitBytes,
                WarnPercent = q.WarnPercent,
                AutoBlockOnExceed = q.AutoBlockOnExceed,
                IsEnabled = q.IsEnabled,
                LastWarnedPeriodKey = q.LastWarnedPeriodKey,
                LastExceededPeriodKey = q.LastExceededPeriodKey,
                CreatedUtc = q.CreatedUtc,
                CurrentBytes = q.CurrentBytes,
                PercentUsed = q.PercentUsed,
                Status = q.Status
            }).ToList();
        }
    }

    public async Task<long> SaveQuotaAsync(DataQuota quota, CancellationToken ct = default)
    {
        var id = await _repository.UpsertQuotaAsync(quota, ct).ConfigureAwait(false);
        var fresh = await _repository.GetQuotasAsync(ct).ConfigureAwait(false);
        lock (_quotas)
        {
            _quotas.Clear();
            _quotas.AddRange(fresh);
        }

        await EvaluateQuotasAsync(ct).ConfigureAwait(false);
        TickUpdated?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public async Task DeleteQuotaAsync(long quotaId, CancellationToken ct = default)
    {
        await _repository.DeleteQuotaAsync(quotaId, ct).ConfigureAwait(false);
        lock (_quotas)
        {
            _quotas.RemoveAll(q => q.Id == quotaId);
        }
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    // --- Bandwidth Throttling ---
    public ThrottleCapability GetThrottleCapability()
    {
        if (_demoMode)
        {
            return new ThrottleCapability(
                ThrottleSupportStatus.Simulated,
                "Demo Mode: outbound speed caps are simulated in real time.");
        }
        return _throttleController.GetCapability();
    }

    public IReadOnlyList<AppThrottleRule> GetThrottleRules() =>
        _throttleRules.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task SetAppThrottleAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(exePath));
        }

        if (!_demoMode)
        {
            var cap = _throttleController.GetCapability();
            if (cap.Status == ThrottleSupportStatus.RequiresAdmin)
            {
                throw new UnauthorizedAccessException(cap.Message);
            }
            if (cap.Status == ThrottleSupportStatus.UnsupportedEdition)
            {
                throw new NotSupportedException(cap.Message);
            }

            await _throttleController
                .SetAppThrottleAsync(exePath, displayName, bytesPerSecondLimit, ct)
                .ConfigureAwait(false);
        }

        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(exePath)
            : displayName;

        if (bytesPerSecondLimit <= 0)
        {
            _throttleRules.TryRemove(exePath, out _);
            await _repository.DeleteThrottleRuleAsync(exePath, ct).ConfigureAwait(false);
        }
        else
        {
            var rule = new AppThrottleRule
            {
                ExePath = exePath,
                DisplayName = safeName,
                LimitBytesPerSec = bytesPerSecondLimit,
                CreatedUtc = DateTime.UtcNow
            };
            _throttleRules[exePath] = rule;
            await _repository.UpsertThrottleRuleAsync(rule, ct).ConfigureAwait(false);

            await RaiseAlertAsync(new AlertEvent
            {
                Category = AlertCategory.ThrottleChanged,
                Severity = AlertSeverity.Info,
                Title = "Outbound Speed Cap Applied",
                Message = $"{safeName} limited to {ByteFormatter.FormatSpeed(bytesPerSecondLimit)} outbound.",
                ExePath = exePath
            }, ct).ConfigureAwait(false);
        }

        SyncSimulatedThrottles();
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearAllThrottlesAsync(CancellationToken ct = default)
    {
        if (!_demoMode && _throttleController.GetCapability().CanApply)
        {
            await _throttleController.ClearAllThrottlesAsync(ct).ConfigureAwait(false);
        }

        var keys = _throttleRules.Keys.ToList();
        _throttleRules.Clear();
        foreach (var path in keys)
        {
            await _repository.DeleteThrottleRuleAsync(path, ct).ConfigureAwait(false);
        }

        SyncSimulatedThrottles();
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    // --- Alerts ---
    public Task<IReadOnlyList<AlertEvent>> GetAlertsAsync(int limit = 200, CancellationToken ct = default) =>
        _repository.GetAlertsAsync(limit, ct);

    public async Task MarkAllAlertsReadAsync(CancellationToken ct = default)
    {
        await _repository.MarkAllAlertsReadAsync(ct).ConfigureAwait(false);
        _unreadAlertsCount = 0;
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearAlertsAsync(CancellationToken ct = default)
    {
        await _repository.ClearAlertsAsync(ct).ConfigureAwait(false);
        _unreadAlertsCount = 0;
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public Task RecordExternalAlertAsync(AlertEvent alert, CancellationToken ct = default) =>
        RaiseAlertAsync(alert, ct);

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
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
            try
            {
                await _repository.RecordTrafficBatchAsync(nowUtc, batch, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_stateLock)
                {
                    foreach (var delta in batch)
                    {
                        if (_pendingFlush.TryGetValue(delta.ExePath, out var existing))
                        {
                            _pendingFlush[delta.ExePath] = existing with
                            {
                                BytesReceived = existing.BytesReceived + delta.BytesReceived,
                                BytesSent = existing.BytesSent + delta.BytesSent
                            };
                        }
                        else
                        {
                            _pendingFlush[delta.ExePath] = delta;
                        }
                    }
                }
                throw;
            }

            await RefreshHistoricalBaselinesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    public async Task ClearHistoryAsync(CancellationToken ct = default)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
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
        }
        finally
        {
            _flushGate.Release();
        }

        await EvaluateQuotasAsync(ct).ConfigureAwait(false);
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

        await ExpireTimedFirewallRulesAsync(nowUtc, ct).ConfigureAwait(false);

        if (_askToConnectEnabled)
        {
            await DetectNewAppsAsync(deltas, connections, ct).ConfigureAwait(false);
        }

        if (shouldFlush)
        {
            _lastFlushUtc = nowUtc;
            await FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _ticksSinceQuotaCheck++;
        if (_ticksSinceQuotaCheck >= 5 || shouldFlush)
        {
            _ticksSinceQuotaCheck = 0;
            await EvaluateQuotasAsync(ct).ConfigureAwait(false);
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task ExpireTimedFirewallRulesAsync(DateTime nowUtc, CancellationToken ct)
    {
        var expired = _firewallRules.Values.Where(r => r.IsExpired(nowUtc)).ToList();
        foreach (var rule in expired)
        {
            if (!_demoMode && _firewallController.IsAvailable)
            {
                try
                {
                    await _firewallController.RemoveAppRuleAsync(rule.ExePath, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Continue removing internal tracking even if OS rule was already removed.
                }
            }

            await _repository.DeleteFirewallRuleAsync(rule.ExePath, CancellationToken.None).ConfigureAwait(false);

            var expiredAlert = new AlertEvent
            {
                Category = AlertCategory.TimedBlockExpired,
                Severity = AlertSeverity.Info,
                Title = "Temporary Block Expired",
                Message = $"Timed firewall block for {rule.DisplayName} has expired and access is restored.",
                ExePath = rule.ExePath
            };

            try
            {
                await _repository.AddAlertAsync(expiredAlert, CancellationToken.None).ConfigureAwait(false);
                Interlocked.Increment(ref _unreadAlertsCount);
            }
            catch
            {
                // Keep running even if alert logging encounters a transient DB issue.
            }

            _firewallRules.TryRemove(rule.ExePath, out _);
            SyncSimulatedBlocks();
            AlertRaised?.Invoke(this, expiredAlert);
        }
    }

    private async Task DetectNewAppsAsync(
        IReadOnlyList<ProcessTrafficDelta> deltas,
        IReadOnlyList<ActiveConnection> connections,
        CancellationToken ct)
    {
        var selfPath = Environment.ProcessPath;
        var candidates = new Dictionary<string, PendingConnectPrompt>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in deltas)
        {
            if (IsSyntheticExePath(d.ExePath) ||
                (!string.IsNullOrEmpty(selfPath) && string.Equals(d.ExePath, selfPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!candidates.ContainsKey(d.ExePath))
            {
                candidates[d.ExePath] = new PendingConnectPrompt
                {
                    ExePath = d.ExePath,
                    DisplayName = d.DisplayName,
                    ProcessName = d.ProcessName,
                    Publisher = d.Publisher,
                    RemoteInfo = "Active network transfer",
                    DetectedUtc = DateTime.UtcNow
                };
            }
        }

        foreach (var c in connections)
        {
            if (IsSyntheticExePath(c.ExePath) ||
                (!string.IsNullOrEmpty(selfPath) && string.Equals(c.ExePath, selfPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!candidates.ContainsKey(c.ExePath) && !string.IsNullOrWhiteSpace(c.RemoteEndpoint) && c.RemoteAddress != "*")
            {
                candidates[c.ExePath] = new PendingConnectPrompt
                {
                    ExePath = c.ExePath,
                    DisplayName = c.DisplayName,
                    ProcessName = c.ProcessName,
                    Publisher = string.Empty,
                    RemoteInfo = $"{c.Protocol} → {c.RemoteHostDisplay}:{c.RemotePort}",
                    DetectedUtc = DateTime.UtcNow
                };
            }
        }

        foreach (var candidate in candidates.Values)
        {
            if (_trustRecords.ContainsKey(candidate.ExePath) ||
                _firewallRules.ContainsKey(candidate.ExePath) ||
                !_pendingPrompts.TryAdd(candidate.ExePath, candidate))
            {
                continue;
            }

            if (_askToConnectBlockUntilApproved && (_demoMode || _firewallController.IsAvailable))
            {
                try
                {
                    await SetAppBlockAsync(
                        candidate.ExePath,
                        candidate.DisplayName,
                        blockOutbound: true,
                        blockInbound: true,
                        duration: null,
                        untilRestart: true,
                        ct).ConfigureAwait(false);
                }
                catch
                {
                    // Keep prompt open even if block failed.
                }
            }

            await RaiseAlertAsync(new AlertEvent
            {
                Category = AlertCategory.NewAppDetected,
                Severity = AlertSeverity.Warning,
                Title = "New Application Requesting Network",
                Message = $"{candidate.DisplayName} ({candidate.RemoteInfo}) awaits your Allow/Block decision.",
                ExePath = candidate.ExePath
            }, ct).ConfigureAwait(false);

            PendingPromptAdded?.Invoke(this, candidate);
        }
    }

    public async Task EvaluateQuotasAsync(CancellationToken ct = default)
    {
        List<DataQuota> snapshot;
        lock (_quotas)
        {
            if (_quotas.Count == 0)
            {
                return;
            }
            snapshot = _quotas.ToList();
        }

        await _quotaEvalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var nowUtc = DateTime.UtcNow;
            var localToday = DateTime.Today;
            var dailyStartUtc = localToday.ToUniversalTime();
            var dailyKey = localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var monthStartLocal = new DateTime(localToday.Year, localToday.Month, 1, 0, 0, 0, DateTimeKind.Local);
            var monthlyStartUtc = monthStartLocal.ToUniversalTime();
            var monthlyKey = localToday.ToString("yyyy-MM", CultureInfo.InvariantCulture);

            bool needsDaily = snapshot.Any(q => q.IsEnabled && q.Period == QuotaPeriod.Daily);
            bool needsMonthly = snapshot.Any(q => q.IsEnabled && q.Period == QuotaPeriod.Monthly);

            (long Received, long Sent) dailyGlobal = (0, 0);
            (long Received, long Sent) monthlyGlobal = (0, 0);
            Dictionary<string, long> dailyApps = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, long> monthlyApps = new(StringComparer.OrdinalIgnoreCase);

            long pendingTotal = 0;
            Dictionary<string, long> pendingByExe = new(StringComparer.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                foreach (var p in _pendingFlush.Values)
                {
                    var total = p.BytesReceived + p.BytesSent;
                    pendingTotal += total;
                    pendingByExe[p.ExePath] = pendingByExe.TryGetValue(p.ExePath, out var cur) ? cur + total : total;
                }
            }

            if (needsDaily)
            {
                dailyGlobal = await _repository.GetTotalsAsync(dailyStartUtc, nowUtc, ct).ConfigureAwait(false);
                var apps = await _repository.GetAppUsageAsync(dailyStartUtc, nowUtc, ct).ConfigureAwait(false);
                foreach (var a in apps)
                {
                    dailyApps[a.ExePath] = a.TotalBytes;
                }
            }

            if (needsMonthly)
            {
                monthlyGlobal = await _repository.GetTotalsAsync(monthlyStartUtc, nowUtc, ct).ConfigureAwait(false);
                var apps = await _repository.GetAppUsageAsync(monthlyStartUtc, nowUtc, ct).ConfigureAwait(false);
                foreach (var a in apps)
                {
                    monthlyApps[a.ExePath] = a.TotalBytes;
                }
            }

            foreach (var quota in snapshot)
            {
                if (!quota.IsEnabled || quota.LimitBytes <= 0)
                {
                    quota.Status = QuotaStatus.Normal;
                    continue;
                }

                string periodKey = quota.Period == QuotaPeriod.Daily ? dailyKey : monthlyKey;
                long currentBytes;
                if (quota.IsGlobal)
                {
                    var dbTotals = quota.Period == QuotaPeriod.Daily ? dailyGlobal : monthlyGlobal;
                    currentBytes = dbTotals.Received + dbTotals.Sent + pendingTotal;
                }
                else
                {
                    var appMap = quota.Period == QuotaPeriod.Daily ? dailyApps : monthlyApps;
                    appMap.TryGetValue(quota.ExePath, out var dbVal);
                    pendingByExe.TryGetValue(quota.ExePath, out var pendVal);
                    currentBytes = dbVal + pendVal;
                }

                double pct = (double)currentBytes / quota.LimitBytes * 100.0;
                quota.CurrentBytes = currentBytes;
                quota.PercentUsed = Math.Round(Math.Clamp(pct, 0, 999), 1);

                if (currentBytes >= quota.LimitBytes)
                {
                    quota.Status = QuotaStatus.Exceeded;
                    if (!string.Equals(quota.LastExceededPeriodKey, periodKey, StringComparison.Ordinal))
                    {
                        quota.LastExceededPeriodKey = periodKey;
                        quota.LastWarnedPeriodKey = periodKey;
                        await _repository.UpdateQuotaAlertStateAsync(
                            quota.Id,
                            quota.LastWarnedPeriodKey,
                            quota.LastExceededPeriodKey,
                            ct).ConfigureAwait(false);

                        await RaiseAlertAsync(new AlertEvent
                        {
                            Category = AlertCategory.QuotaExceeded,
                            Severity = AlertSeverity.Critical,
                            Title = $"{quota.Period} Quota Exceeded",
                            Message = $"{quota.DisplayName} reached {ByteFormatter.FormatBytes(currentBytes)} (limit {ByteFormatter.FormatBytes(quota.LimitBytes)}).",
                            ExePath = quota.IsGlobal ? null : quota.ExePath
                        }, ct).ConfigureAwait(false);

                        if (quota.AutoBlockOnExceed && !quota.IsGlobal && !_firewallRules.ContainsKey(quota.ExePath))
                        {
                            if (_demoMode || _firewallController.IsAvailable)
                            {
                                await SetAppBlockAsync(quota.ExePath, quota.DisplayName, true, true, null, false, ct).ConfigureAwait(false);
                                await RaiseAlertAsync(new AlertEvent
                                {
                                    Category = AlertCategory.AutoBlocked,
                                    Severity = AlertSeverity.Critical,
                                    Title = "App Auto-Blocked by Quota",
                                    Message = $"{quota.DisplayName} was automatically blocked after exceeding its {quota.Period.ToString().ToLowerInvariant()} limit.",
                                    ExePath = quota.ExePath
                                }, ct).ConfigureAwait(false);
                            }
                        }
                    }
                }
                else if (pct >= quota.WarnPercent)
                {
                    quota.Status = QuotaStatus.Warning;
                    if (!string.Equals(quota.LastWarnedPeriodKey, periodKey, StringComparison.Ordinal))
                    {
                        quota.LastWarnedPeriodKey = periodKey;
                        await _repository.UpdateQuotaAlertStateAsync(
                            quota.Id,
                            quota.LastWarnedPeriodKey,
                            quota.LastExceededPeriodKey,
                            ct).ConfigureAwait(false);

                        await RaiseAlertAsync(new AlertEvent
                        {
                            Category = AlertCategory.QuotaWarning,
                            Severity = AlertSeverity.Warning,
                            Title = $"{quota.Period} Quota Warning ({quota.PercentUsed:0.#}%)",
                            Message = $"{quota.DisplayName} used {ByteFormatter.FormatBytes(currentBytes)} of {ByteFormatter.FormatBytes(quota.LimitBytes)}.",
                            ExePath = quota.IsGlobal ? null : quota.ExePath
                        }, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    quota.Status = QuotaStatus.Normal;
                }
            }
        }
        finally
        {
            _quotaEvalGate.Release();
        }
    }

    private async Task RaiseAlertAsync(AlertEvent alert, CancellationToken ct)
    {
        try
        {
            await _repository.AddAlertAsync(alert, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _unreadAlertsCount);
        }
        catch
        {
            // Keep running even if alert logging encounters a transient DB issue.
        }

        AlertRaised?.Invoke(this, alert);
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
        var nowUtc = DateTime.UtcNow;

        var dbRules = await _repository.GetFirewallRulesAsync(ct).ConfigureAwait(false);
        foreach (var rule in dbRules)
        {
            if (rule.UntilRestart || rule.IsExpired(nowUtc))
            {
                if (_firewallController.IsAvailable)
                {
                    try
                    {
                        await _firewallController.RemoveAppRuleAsync(rule.ExePath, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore missing OS rules.
                    }
                }
                await _repository.DeleteFirewallRuleAsync(rule.ExePath, ct).ConfigureAwait(false);
                continue;
            }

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
                    if (osRule.IsBlockingAny && !_firewallRules.ContainsKey(osRule.ExePath))
                    {
                        _firewallRules[osRule.ExePath] = osRule;
                        await _repository.UpsertFirewallRuleAsync(osRule, ct).ConfigureAwait(false);
                    }
                }

                _lockdownActive = await _firewallController.IsLockdownActiveAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Do not block startup if Windows Firewall service is temporarily unavailable.
            }
        }

        SyncSimulatedBlocks();
        _simulatedMonitor.SetLockdown(_lockdownActive);
    }

    private async Task LoadProtectionStateAsync(CancellationToken ct)
    {
        var quotas = await _repository.GetQuotasAsync(ct).ConfigureAwait(false);
        lock (_quotas)
        {
            _quotas.Clear();
            _quotas.AddRange(quotas);
        }

        _trustRecords.Clear();
        foreach (var rec in await _repository.GetTrustRecordsAsync(ct).ConfigureAwait(false))
        {
            _trustRecords[rec.ExePath] = rec;
        }

        _throttleRules.Clear();
        var throttles = await _repository.GetThrottleRulesAsync(ct).ConfigureAwait(false);
        foreach (var t in throttles)
        {
            _throttleRules[t.ExePath] = t;
            if (!_demoMode && _throttleController.GetCapability().Status == ThrottleSupportStatus.Supported)
            {
                try
                {
                    await _throttleController.SetAppThrottleAsync(t.ExePath, t.DisplayName, t.LimitBytesPerSec, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore transient QoS failures at startup.
                }
            }
        }

        _unreadAlertsCount = await _repository.GetUnreadAlertCountAsync(ct).ConfigureAwait(false);
        SyncSimulatedThrottles();
        await EvaluateQuotasAsync(ct).ConfigureAwait(false);
    }

    private void SyncSimulatedBlocks()
    {
        _simulatedMonitor.SetBlockedPaths(
            _firewallRules.Values.Where(r => r.IsBlockingAny).Select(r => r.ExePath));
    }

    private void SyncSimulatedThrottles()
    {
        _simulatedMonitor.SetThrottles(
            _throttleRules.ToDictionary(k => k.Key, v => v.Value.LimitBytesPerSec, StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsSyntheticExePath(string? exePath) =>
        string.IsNullOrWhiteSpace(exePath) ||
        exePath.StartsWith("System::", StringComparison.Ordinal) ||
        exePath.StartsWith("pid://", StringComparison.Ordinal) ||
        exePath.StartsWith("process://", StringComparison.Ordinal);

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

    private sealed class NoOpBandwidthThrottleController : IBandwidthThrottleController
    {
        public ThrottleCapability GetCapability() =>
            new(ThrottleSupportStatus.RequiresAdmin, "No bandwidth throttle controller configured.");

        public Task<IReadOnlyList<AppThrottleRule>> GetManagedThrottlesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AppThrottleRule>>(Array.Empty<AppThrottleRule>());

        public Task SetAppThrottleAsync(string exePath, string displayName, long bytesPerSecondLimit, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task RemoveAppThrottleAsync(string exePath, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ClearAllThrottlesAsync(CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
