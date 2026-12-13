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
    private readonly IConnectionTerminator _connectionTerminator;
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
    private readonly Dictionary<string, ConnectionHistoryEntry> _pendingConnectionHistory = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppFirewallRule> _firewallRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppThrottleRule> _throttleRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, CustomFilterRule> _customFilters = new();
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
    private bool _blockerEnabled = true;
    private bool _limiterEnabled = true;
    private bool _schedulerEnabled = true;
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
        IBandwidthThrottleController? throttleController = null,
        IConnectionTerminator? connectionTerminator = null)
    {
        _repository = repository;
        _firewallController = firewallController;
        _throttleController = throttleController ?? new NoOpBandwidthThrottleController();
        _liveMonitor = liveMonitor;
        _liveConnectionInspector = liveConnectionInspector;
        _connectionTerminator = connectionTerminator ?? new NoOpConnectionTerminator();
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
    public bool BlockerEnabled => _blockerEnabled;
    public bool LimiterEnabled => _limiterEnabled;
    public bool SchedulerEnabled => _schedulerEnabled;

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
        _blockerEnabled = settings.BlockerEnabled;
        _limiterEnabled = settings.LimiterEnabled;
        _schedulerEnabled = settings.SchedulerEnabled;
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
                CustomFiltersCount = _customFilters.Values.Count(f => f.IsEnabled),
                ActiveScheduledRulesCount = _customFilters.Values.Count(f => f.IsEnabled && f.ScheduleEnabled && f.IsCurrentlyActive),
                BlockerEnabled = _blockerEnabled,
                LimiterEnabled = _limiterEnabled,
                SchedulerEnabled = _schedulerEnabled,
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
                    Priority = throttle?.Priority ?? AppPriorityLevel.Normal,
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
                        app.Priority = throttle.Priority;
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

            if (!_blockerEnabled)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(conn.ExePath) &&
                _firewallRules.TryGetValue(conn.ExePath, out var rule) &&
                rule.IsBlockingAny)
            {
                conn.IsBlocked = true;
                continue;
            }

            if (IsConnectionBlockedByCustomFilters(conn))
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

        if (!_demoMode && _blockerEnabled)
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
            if (!_blockerEnabled)
            {
                await _firewallController.UnblockAllAsync(ct).ConfigureAwait(false);
                await _firewallController.RemoveAllCustomFilterRulesAsync(ct).ConfigureAwait(false);
            }
            else
            {
                foreach (var rule in _firewallRules.Values)
                {
                    await _firewallController
                        .SetAppBlockAsync(rule.ExePath, rule.DisplayName, rule.BlockOutbound, rule.BlockInbound, ct)
                        .ConfigureAwait(false);
                }

                foreach (var filter in _customFilters.Values)
                {
                    if (filter.IsEnabled && filter.IsCurrentlyActive)
                    {
                        await _firewallController.ApplyCustomFilterRuleAsync(filter, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await _firewallController.RemoveCustomFilterRuleAsync(filter.Id, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        SyncSimulatedBlocks();
    }

    // --- Master Switches (Blocker / Limiter / Scheduler) ---
    public async Task SetMasterSwitchesAsync(
        bool blockerEnabled,
        bool limiterEnabled,
        bool schedulerEnabled,
        CancellationToken ct = default)
    {
        bool blockerChanged = _blockerEnabled != blockerEnabled;
        bool limiterChanged = _limiterEnabled != limiterEnabled;
        bool schedulerChanged = _schedulerEnabled != schedulerEnabled;

        _blockerEnabled = blockerEnabled;
        _limiterEnabled = limiterEnabled;
        _schedulerEnabled = schedulerEnabled;

        if (blockerChanged)
        {
            await SyncFirewallRulesAsync(ct).ConfigureAwait(false);
        }

        if (limiterChanged && !_demoMode && _throttleController.GetCapability().CanApply)
        {
            if (!limiterEnabled)
            {
                await _throttleController.ClearAllThrottlesAsync(ct).ConfigureAwait(false);
            }
            else
            {
                foreach (var rule in _throttleRules.Values)
                {
                    await _throttleController
                        .SetAppQosPolicyAsync(rule.ExePath, rule.DisplayName, rule.LimitBytesPerSec, rule.Priority, ct)
                        .ConfigureAwait(false);
                }
            }
        }

        SyncSimulatedBlocks();
        SyncSimulatedThrottles();

        if (schedulerChanged)
        {
            await EvaluateScheduledRulesAsync(DateTime.Now, ct).ConfigureAwait(false);
        }

        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    // --- Custom Filters & Rule Scheduler ---
    public IReadOnlyList<CustomFilterRule> GetCustomFilterRules() =>
        _customFilters.Values.OrderByDescending(f => f.Id).ToList();

    public async Task<long> SaveCustomFilterRuleAsync(CustomFilterRule rule, CancellationToken ct = default)
    {
        if (!_demoMode && !_firewallController.IsAvailable)
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to create Windows Firewall filter rules.");
        }

        var id = await _repository.UpsertCustomFilterRuleAsync(rule, ct).ConfigureAwait(false);
        rule.Id = id;
        rule.IsCurrentlyActive = ComputeFilterActiveState(rule, DateTime.Now);
        _customFilters[id] = rule;

        if (!_demoMode)
        {
            if (_blockerEnabled && rule.IsEnabled && rule.IsCurrentlyActive)
            {
                await _firewallController.ApplyCustomFilterRuleAsync(rule, ct).ConfigureAwait(false);
            }
            else
            {
                await _firewallController.RemoveCustomFilterRuleAsync(rule.Id, ct).ConfigureAwait(false);
            }
        }

        SyncSimulatedBlocks();
        await RaiseAlertAsync(new AlertEvent
        {
            Category = AlertCategory.FilterRuleApplied,
            Severity = AlertSeverity.Info,
            Title = rule.IsEnabled ? $"Filter Rule Saved: {rule.Name}" : $"Filter Rule Disabled: {rule.Name}",
            Message = $"{rule.Action}: {rule.MatchSummary} ({rule.ScheduleSummary})",
            ExePath = string.IsNullOrWhiteSpace(rule.ExePath) ? null : rule.ExePath
        }, ct).ConfigureAwait(false);

        TickUpdated?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public async Task DeleteCustomFilterRuleAsync(long ruleId, CancellationToken ct = default)
    {
        if (!_demoMode && _firewallController.IsAvailable)
        {
            await _firewallController.RemoveCustomFilterRuleAsync(ruleId, ct).ConfigureAwait(false);
        }

        _customFilters.TryRemove(ruleId, out _);
        await _repository.DeleteCustomFilterRuleAsync(ruleId, ct).ConfigureAwait(false);
        SyncSimulatedBlocks();
        TickUpdated?.Invoke(this, EventArgs.Empty);
    }

    public Task<long> QuickBlockRemoteIpAsync(
        string remoteIp,
        int? remotePort = null,
        string? exePath = null,
        string? displayName = null,
        CancellationToken ct = default)
    {
        var cleanIp = remoteIp?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanIp) || cleanIp == "*")
        {
            throw new ArgumentException("A specific remote IP address is required.", nameof(remoteIp));
        }

        var portStr = remotePort.HasValue && remotePort.Value > 0 ? remotePort.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var targetLabel = string.IsNullOrWhiteSpace(displayName) ? "All Applications" : displayName;
        var rule = new CustomFilterRule
        {
            Name = string.IsNullOrEmpty(portStr) ? $"Block {cleanIp}" : $"Block {cleanIp}:{portStr}",
            ExePath = exePath ?? string.Empty,
            DisplayName = targetLabel,
            RemoteAddresses = cleanIp,
            RemotePorts = portStr,
            Protocol = FilterRuleProtocol.Any,
            Zone = NetworkZoneClassifier.Classify(cleanIp),
            Direction = FilterRuleDirection.Both,
            Action = FilterRuleAction.Block,
            IsEnabled = true,
            ScheduleEnabled = false,
            CreatedUtc = DateTime.UtcNow
        };

        return SaveCustomFilterRuleAsync(rule, ct);
    }

    public async Task EvaluateScheduledRulesAsync(DateTime localNow, CancellationToken ct = default)
    {
        foreach (var rule in _customFilters.Values)
        {
            bool nextActive = ComputeFilterActiveState(rule, localNow);
            if (nextActive == rule.IsCurrentlyActive)
            {
                continue;
            }

            rule.IsCurrentlyActive = nextActive;
            if (!_demoMode && _firewallController.IsAvailable)
            {
                try
                {
                    if (_blockerEnabled && nextActive)
                    {
                        await _firewallController.ApplyCustomFilterRuleAsync(rule, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await _firewallController.RemoveCustomFilterRuleAsync(rule.Id, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Continue evaluating remaining scheduled rules.
                }
            }

            if (rule.ScheduleEnabled && rule.IsEnabled)
            {
                await RaiseAlertAsync(new AlertEvent
                {
                    Category = AlertCategory.ScheduleChanged,
                    Severity = AlertSeverity.Info,
                    Title = nextActive ? $"Scheduled Rule Activated: {rule.Name}" : $"Scheduled Rule Paused: {rule.Name}",
                    Message = nextActive
                        ? $"{rule.MatchSummary} entered schedule window ({rule.ScheduleSummary})."
                        : $"{rule.MatchSummary} exited schedule window.",
                    ExePath = string.IsNullOrWhiteSpace(rule.ExePath) ? null : rule.ExePath
                }, ct).ConfigureAwait(false);
            }
        }

        SyncSimulatedBlocks();
    }

    // --- Connection History & Termination ---
    public async Task<IReadOnlyList<ConnectionHistoryEntry>> GetConnectionHistoryAsync(
        int limit = 500,
        CancellationToken ct = default)
    {
        var persisted = await _repository.GetConnectionHistoryAsync(limit, ct).ConfigureAwait(false);
        var map = new Dictionary<string, ConnectionHistoryEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in persisted)
        {
            var key = BuildConnectionHistoryKey(item.ExePath, item.Protocol, item.RemoteAddress, item.RemotePort);
            map[key] = item;
        }

        lock (_stateLock)
        {
            foreach (var pending in _pendingConnectionHistory.Values)
            {
                var key = BuildConnectionHistoryKey(pending.ExePath, pending.Protocol, pending.RemoteAddress, pending.RemotePort);
                if (map.TryGetValue(key, out var existing))
                {
                    existing.HitCount += pending.HitCount;
                    if (pending.LastSeenUtc > existing.LastSeenUtc)
                    {
                        existing.LastSeenUtc = pending.LastSeenUtc;
                    }
                    if (!string.IsNullOrWhiteSpace(pending.RemoteHostname) &&
                        !string.Equals(pending.RemoteHostname, pending.RemoteAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.RemoteHostname = pending.RemoteHostname;
                    }
                }
                else
                {
                    map[key] = new ConnectionHistoryEntry
                    {
                        Id = pending.Id,
                        ExePath = pending.ExePath,
                        ProcessName = pending.ProcessName,
                        DisplayName = pending.DisplayName,
                        Protocol = pending.Protocol,
                        RemoteAddress = pending.RemoteAddress,
                        RemotePort = pending.RemotePort,
                        RemoteHostname = pending.RemoteHostname,
                        Zone = pending.Zone,
                        FirstSeenUtc = pending.FirstSeenUtc,
                        LastSeenUtc = pending.LastSeenUtc,
                        HitCount = pending.HitCount
                    };
                }
            }
        }

        return map.Values
            .OrderByDescending(x => x.LastSeenUtc)
            .Take(Math.Clamp(limit, 1, 5000))
            .ToList();
    }

    public async Task ClearConnectionHistoryAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _pendingConnectionHistory.Clear();
        }
        await _repository.ClearConnectionHistoryAsync(ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Message)> TryTerminateConnectionAsync(
        ActiveConnection connection,
        CancellationToken ct = default)
    {
        bool ok;
        string msg;

        if (_demoMode)
        {
            ok = _simulatedMonitor.TerminateSimulatedConnection(connection);
            msg = ok
                ? $"Simulated TCP socket to {connection.RemoteEndpoint} closed."
                : "Unable to close simulated socket.";
        }
        else
        {
            ok = _connectionTerminator.TryTerminateConnection(connection, out msg);
        }

        if (ok)
        {
            await RaiseAlertAsync(new AlertEvent
            {
                Category = AlertCategory.ConnectionTerminated,
                Severity = AlertSeverity.Warning,
                Title = $"Connection Terminated: {connection.DisplayName}",
                Message = $"Closed {connection.Protocol} socket {connection.LocalEndpoint} → {connection.RemoteEndpoint}.",
                ExePath = string.IsNullOrWhiteSpace(connection.ExePath) ? null : connection.ExePath
            }, ct).ConfigureAwait(false);
            TickUpdated?.Invoke(this, EventArgs.Empty);
        }

        return (ok, msg);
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
                ExceedAction = q.EffectiveExceedAction,
                ThrottleBytesPerSecOnExceed = q.ThrottleBytesPerSecOnExceed,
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

    // --- Bandwidth Throttling & Priorities ---
    public ThrottleCapability GetThrottleCapability()
    {
        if (_demoMode)
        {
            return new ThrottleCapability(
                ThrottleSupportStatus.Simulated,
                "Demo Mode: outbound speed caps & priorities are simulated in real time.");
        }
        return _throttleController.GetCapability();
    }

    public IReadOnlyList<AppThrottleRule> GetThrottleRules() =>
        _throttleRules.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public Task SetAppThrottleAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        CancellationToken ct = default)
    {
        var existingPrio = _throttleRules.TryGetValue(exePath, out var existing)
            ? existing.Priority
            : AppPriorityLevel.Normal;
        return SetAppQosAsync(exePath, displayName, bytesPerSecondLimit, existingPrio, ct);
    }

    public async Task SetAppQosAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        AppPriorityLevel priority,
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

            if (_limiterEnabled)
            {
                await _throttleController
                    .SetAppQosPolicyAsync(exePath, displayName, bytesPerSecondLimit, priority, ct)
                    .ConfigureAwait(false);
            }
        }

        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(exePath)
            : displayName;

        var rule = new AppThrottleRule
        {
            ExePath = exePath,
            DisplayName = safeName,
            LimitBytesPerSec = Math.Max(0, bytesPerSecondLimit),
            Priority = priority,
            CreatedUtc = DateTime.UtcNow
        };

        if (!rule.HasAnyPolicy)
        {
            _throttleRules.TryRemove(exePath, out _);
            await _repository.DeleteThrottleRuleAsync(exePath, ct).ConfigureAwait(false);
        }
        else
        {
            _throttleRules[exePath] = rule;
            await _repository.UpsertThrottleRuleAsync(rule, ct).ConfigureAwait(false);

            var descParts = new List<string>();
            if (rule.LimitBytesPerSec > 0) descParts.Add($"cap {ByteFormatter.FormatSpeed(rule.LimitBytesPerSec)} outbound");
            if (rule.Priority != AppPriorityLevel.Normal) descParts.Add($"priority {rule.Priority}");

            await RaiseAlertAsync(new AlertEvent
            {
                Category = AlertCategory.ThrottleChanged,
                Severity = AlertSeverity.Info,
                Title = "QoS Policy Updated",
                Message = $"{safeName}: {string.Join(", ", descParts)}.",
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

    private bool ComputeFilterActiveState(CustomFilterRule rule, DateTime localNow)
    {
        if (!rule.IsEnabled)
        {
            return false;
        }

        if (!rule.ScheduleEnabled)
        {
            return true;
        }

        if (!_schedulerEnabled)
        {
            return false;
        }

        return ScheduleEvaluator.IsActiveAt(rule.ScheduleDays, rule.ScheduleStartMinutes, rule.ScheduleEndMinutes, localNow);
    }

    private bool IsConnectionBlockedByCustomFilters(ActiveConnection conn)
    {
        foreach (var filter in _customFilters.Values)
        {
            if (!filter.IsEnabled || !filter.IsCurrentlyActive || filter.Action != FilterRuleAction.Block)
            {
                continue;
            }

            if (!filter.IsAllApps && !string.Equals(filter.ExePath, conn.ExePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (filter.Zone != NetworkZone.Any && filter.Zone != conn.Zone)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(filter.RemoteAddresses))
            {
                var tokens = filter.RemoteAddresses.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (!tokens.Any(t => string.Equals(t.Trim(), conn.RemoteAddress, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(filter.RemotePorts))
            {
                var ports = filter.RemotePorts.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (!ports.Any(p => string.Equals(p.Trim(), conn.RemotePort.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
                {
                    continue;
                }
            }

            return true;
        }

        return false;
    }

    private static string BuildConnectionHistoryKey(string exePath, string protocol, string remoteIp, int remotePort) =>
        $"{exePath}|{protocol}|{remoteIp}|{remotePort}";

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
            List<ConnectionHistoryEntry> historyBatch;
            lock (_stateLock)
            {
                if (_pendingFlush.Count == 0 && _pendingConnectionHistory.Count == 0)
                {
                    return;
                }

                batch = _pendingFlush.Values.ToList();
                _pendingFlush.Clear();

                historyBatch = _pendingConnectionHistory.Values.ToList();
                _pendingConnectionHistory.Clear();
            }

            var nowUtc = DateTime.UtcNow;
            try
            {
                if (batch.Count > 0)
                {
                    await _repository.RecordTrafficBatchAsync(nowUtc, batch, ct).ConfigureAwait(false);
                }
                if (historyBatch.Count > 0)
                {
                    await _repository.RecordConnectionHistoryBatchAsync(nowUtc, historyBatch, ct).ConfigureAwait(false);
                }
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

                    foreach (var h in historyBatch)
                    {
                        var key = BuildConnectionHistoryKey(h.ExePath, h.Protocol, h.RemoteAddress, h.RemotePort);
                        if (_pendingConnectionHistory.TryGetValue(key, out var existingH))
                        {
                            existingH.HitCount += h.HitCount;
                            if (h.LastSeenUtc > existingH.LastSeenUtc) existingH.LastSeenUtc = h.LastSeenUtc;
                        }
                        else
                        {
                            _pendingConnectionHistory[key] = h;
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
                _pendingConnectionHistory.Clear();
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

            foreach (var c in connections)
            {
                if (string.IsNullOrWhiteSpace(c.ExePath) ||
                    string.IsNullOrWhiteSpace(c.RemoteAddress) ||
                    c.RemoteAddress == "*" ||
                    c.RemoteAddress == "0.0.0.0" ||
                    c.RemoteAddress == "::" ||
                    c.RemotePort <= 0)
                {
                    continue;
                }

                var key = BuildConnectionHistoryKey(c.ExePath, c.Protocol, c.RemoteAddress, c.RemotePort);
                if (_pendingConnectionHistory.TryGetValue(key, out var existingHist))
                {
                    existingHist.LastSeenUtc = nowUtc;
                    if (!string.IsNullOrWhiteSpace(c.RemoteHostname) &&
                        !string.Equals(c.RemoteHostname, c.RemoteAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        existingHist.RemoteHostname = c.RemoteHostname;
                    }
                }
                else
                {
                    _pendingConnectionHistory[key] = new ConnectionHistoryEntry
                    {
                        ExePath = c.ExePath,
                        ProcessName = c.ProcessName,
                        DisplayName = c.DisplayName,
                        Protocol = c.Protocol,
                        RemoteAddress = c.RemoteAddress,
                        RemotePort = c.RemotePort,
                        RemoteHostname = c.RemoteHostname,
                        Zone = c.Zone,
                        FirstSeenUtc = nowUtc,
                        LastSeenUtc = nowUtc,
                        HitCount = 1
                    };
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

            shouldFlush = nowUtc - _lastFlushUtc >= _flushInterval &&
                          (_pendingFlush.Count > 0 || _pendingConnectionHistory.Count > 0);
        }

        await ExpireTimedFirewallRulesAsync(nowUtc, ct).ConfigureAwait(false);
        await EvaluateScheduledRulesAsync(DateTime.Now, ct).ConfigureAwait(false);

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

            int weekDiff = (7 + (localToday.DayOfWeek - DayOfWeek.Monday)) % 7;
            var weekStartLocal = localToday.AddDays(-weekDiff);
            var weeklyStartUtc = weekStartLocal.ToUniversalTime();
            var weeklyKey = $"{ISOWeek.GetYear(localToday)}-W{ISOWeek.GetWeekOfYear(localToday):00}";

            var monthStartLocal = new DateTime(localToday.Year, localToday.Month, 1, 0, 0, 0, DateTimeKind.Local);
            var monthlyStartUtc = monthStartLocal.ToUniversalTime();
            var monthlyKey = localToday.ToString("yyyy-MM", CultureInfo.InvariantCulture);

            bool needsDaily = snapshot.Any(q => q.IsEnabled && q.Period == QuotaPeriod.Daily);
            bool needsWeekly = snapshot.Any(q => q.IsEnabled && q.Period == QuotaPeriod.Weekly);
            bool needsMonthly = snapshot.Any(q => q.IsEnabled && q.Period == QuotaPeriod.Monthly);

            (long Received, long Sent) dailyGlobal = (0, 0);
            (long Received, long Sent) weeklyGlobal = (0, 0);
            (long Received, long Sent) monthlyGlobal = (0, 0);
            Dictionary<string, long> dailyApps = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, long> weeklyApps = new(StringComparer.OrdinalIgnoreCase);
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

            if (needsWeekly)
            {
                weeklyGlobal = await _repository.GetTotalsAsync(weeklyStartUtc, nowUtc, ct).ConfigureAwait(false);
                var apps = await _repository.GetAppUsageAsync(weeklyStartUtc, nowUtc, ct).ConfigureAwait(false);
                foreach (var a in apps)
                {
                    weeklyApps[a.ExePath] = a.TotalBytes;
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

                string periodKey = quota.Period switch
                {
                    QuotaPeriod.Weekly => weeklyKey,
                    QuotaPeriod.Monthly => monthlyKey,
                    _ => dailyKey
                };

                long currentBytes;
                if (quota.IsGlobal)
                {
                    var dbTotals = quota.Period switch
                    {
                        QuotaPeriod.Weekly => weeklyGlobal,
                        QuotaPeriod.Monthly => monthlyGlobal,
                        _ => dailyGlobal
                    };
                    currentBytes = dbTotals.Received + dbTotals.Sent + pendingTotal;
                }
                else
                {
                    var appMap = quota.Period switch
                    {
                        QuotaPeriod.Weekly => weeklyApps,
                        QuotaPeriod.Monthly => monthlyApps,
                        _ => dailyApps
                    };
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

                        var exceedAction = quota.EffectiveExceedAction;
                        if (exceedAction == QuotaExceedAction.AutoBlock &&
                            !quota.IsGlobal &&
                            !_firewallRules.ContainsKey(quota.ExePath) &&
                            (_demoMode || _firewallController.IsAvailable))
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
                        else if (exceedAction == QuotaExceedAction.AutoThrottle &&
                                 !quota.IsGlobal &&
                                 (_demoMode || _throttleController.GetCapability().CanApply))
                        {
                            long targetCap = quota.ThrottleBytesPerSecOnExceed > 0
                                ? quota.ThrottleBytesPerSecOnExceed
                                : 256 * 1024L;
                            var currentPrio = _throttleRules.TryGetValue(quota.ExePath, out var existingThrottle)
                                ? existingThrottle.Priority
                                : AppPriorityLevel.Normal;

                            await SetAppQosAsync(quota.ExePath, quota.DisplayName, targetCap, currentPrio, ct).ConfigureAwait(false);
                            await RaiseAlertAsync(new AlertEvent
                            {
                                Category = AlertCategory.AutoThrottled,
                                Severity = AlertSeverity.Warning,
                                Title = "App Auto-Throttled by Quota",
                                Message = $"{quota.DisplayName} was automatically capped at {ByteFormatter.FormatSpeed(targetCap)} after exceeding its {quota.Period.ToString().ToLowerInvariant()} limit.",
                                ExePath = quota.ExePath
                            }, ct).ConfigureAwait(false);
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
            if (!_demoMode && _limiterEnabled && _throttleController.GetCapability().Status == ThrottleSupportStatus.Supported)
            {
                try
                {
                    await _throttleController.SetAppQosPolicyAsync(t.ExePath, t.DisplayName, t.LimitBytesPerSec, t.Priority, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore transient QoS failures at startup.
                }
            }
        }

        _customFilters.Clear();
        var customFilters = await _repository.GetCustomFilterRulesAsync(ct).ConfigureAwait(false);
        var nowLocal = DateTime.Now;
        foreach (var filter in customFilters)
        {
            filter.IsCurrentlyActive = ComputeFilterActiveState(filter, nowLocal);
            _customFilters[filter.Id] = filter;
            if (!_demoMode && _blockerEnabled && _firewallController.IsAvailable)
            {
                try
                {
                    if (filter.IsEnabled && filter.IsCurrentlyActive)
                    {
                        await _firewallController.ApplyCustomFilterRuleAsync(filter, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await _firewallController.RemoveCustomFilterRuleAsync(filter.Id, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Keep engine startup resilient if individual filter rule sync fails.
                }
            }
        }

        _unreadAlertsCount = await _repository.GetUnreadAlertCountAsync(ct).ConfigureAwait(false);
        SyncSimulatedBlocks();
        SyncSimulatedThrottles();
        await EvaluateQuotasAsync(ct).ConfigureAwait(false);
    }

    private void SyncSimulatedBlocks()
    {
        if (!_blockerEnabled)
        {
            _simulatedMonitor.SetBlockedPaths(Array.Empty<string>());
            _simulatedMonitor.SetBlockedRemoteIps(Array.Empty<string>());
            return;
        }

        var blockedPaths = new HashSet<string>(
            _firewallRules.Values.Where(r => r.IsBlockingAny).Select(r => r.ExePath),
            StringComparer.OrdinalIgnoreCase);

        var blockedIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filter in _customFilters.Values)
        {
            if (!filter.IsEnabled || !filter.IsCurrentlyActive || filter.Action != FilterRuleAction.Block)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(filter.ExePath) && string.IsNullOrWhiteSpace(filter.RemoteAddresses))
            {
                blockedPaths.Add(filter.ExePath);
            }

            if (!string.IsNullOrWhiteSpace(filter.RemoteAddresses))
            {
                foreach (var token in filter.RemoteAddresses.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    blockedIps.Add(token.Trim());
                }
            }
        }

        _simulatedMonitor.SetBlockedPaths(blockedPaths);
        _simulatedMonitor.SetBlockedRemoteIps(blockedIps);
    }

    private void SyncSimulatedThrottles()
    {
        if (!_limiterEnabled)
        {
            _simulatedMonitor.SetThrottles(new Dictionary<string, long>());
            _simulatedMonitor.SetPriorities(new Dictionary<string, AppPriorityLevel>());
            return;
        }

        _simulatedMonitor.SetThrottles(
            _throttleRules.ToDictionary(k => k.Key, v => v.Value.LimitBytesPerSec, StringComparer.OrdinalIgnoreCase));
        _simulatedMonitor.SetPriorities(
            _throttleRules.ToDictionary(k => k.Key, v => v.Value.Priority, StringComparer.OrdinalIgnoreCase));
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

    private sealed class NoOpConnectionTerminator : IConnectionTerminator
    {
        public bool TryTerminateConnection(ActiveConnection connection, out string message)
        {
            message = "Socket termination is unavailable in this environment.";
            return false;
        }
    }
}
