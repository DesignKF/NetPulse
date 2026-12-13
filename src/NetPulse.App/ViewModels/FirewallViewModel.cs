using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NetPulse.App.Services;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class FirewallViewModel : ObservableObject, INavigationAware
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly IProcessMetadataProvider _processMetadata;
    private readonly AppIconCache _iconCache;
    private readonly IContentDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;
    private readonly List<string> _lastFilterAppPaths = [];

    private bool _suppressSettingsSync;
    private bool _isRefreshing;

    [ObservableProperty]
    private ObservableCollection<FirewallRowViewModel> _rules = [];

    [ObservableProperty]
    private ObservableCollection<CustomFilterRuleRowViewModel> _customFilters = [];

    [ObservableProperty]
    private ObservableCollection<FilterTargetAppOption> _filterAppOptions = [];

    [ObservableProperty]
    private FilterTargetAppOption? _selectedFilterApp;

    [ObservableProperty]
    private bool _showCustomFiltersView;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _showBlockedOnly;

    [ObservableProperty]
    private int _blockedCount;

    [ObservableProperty]
    private int _outboundBlockedCount;

    [ObservableProperty]
    private int _inboundBlockedCount;

    [ObservableProperty]
    private int _throttledCount;

    [ObservableProperty]
    private int _customFiltersCount;

    [ObservableProperty]
    private string _firewallStatusText = "Ready";

    [ObservableProperty]
    private string _throttleCapabilityText = "Checking QoS...";

    [ObservableProperty]
    private bool _isLockdownActive;

    [ObservableProperty]
    private bool _blockerEnabled = true;

    [ObservableProperty]
    private bool _limiterEnabled = true;

    [ObservableProperty]
    private bool _schedulerEnabled = true;

    [ObservableProperty]
    private bool _askToConnectEnabled;

    [ObservableProperty]
    private bool _askToConnectBlockUntilApproved;

    [ObservableProperty]
    private bool _isDemoMode;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _isCustomFiltersEmpty;

    // Custom Filter Editor form properties
    [ObservableProperty]
    private string _newRuleName = string.Empty;

    [ObservableProperty]
    private string _newRemoteAddresses = string.Empty;

    [ObservableProperty]
    private string _newRemotePorts = string.Empty;

    [ObservableProperty]
    private FilterRuleProtocol _newProtocol = FilterRuleProtocol.Any;

    [ObservableProperty]
    private NetworkZone _newZone = NetworkZone.Any;

    [ObservableProperty]
    private FilterRuleDirection _newDirection = FilterRuleDirection.Both;

    [ObservableProperty]
    private FilterRuleAction _newAction = FilterRuleAction.Block;

    [ObservableProperty]
    private bool _newScheduleEnabled;

    [ObservableProperty]
    private ScheduleDays _newScheduleDays = ScheduleDays.EveryDay;

    [ObservableProperty]
    private string _newScheduleStartTime = "22:00";

    [ObservableProperty]
    private string _newScheduleEndTime = "07:00";

    public IReadOnlyList<ThrottlePresetOption> ThrottlePresets { get; } =
    [
        new(0, "Unlimited"),
        new(64 * 1024L, "64 KB/s"),
        new(128 * 1024L, "128 KB/s"),
        new(256 * 1024L, "256 KB/s"),
        new(512 * 1024L, "512 KB/s"),
        new(1024 * 1024L, "1 MB/s"),
        new(2 * 1024 * 1024L, "2 MB/s"),
        new(5 * 1024 * 1024L, "5 MB/s"),
        new(10 * 1024 * 1024L, "10 MB/s"),
        new(25 * 1024 * 1024L, "25 MB/s"),
        new(50 * 1024 * 1024L, "50 MB/s")
    ];

    public IReadOnlyList<PriorityOption> PriorityOptions { get; } =
    [
        new(AppPriorityLevel.Low, "Low"),
        new(AppPriorityLevel.Normal, "Normal"),
        new(AppPriorityLevel.High, "High"),
        new(AppPriorityLevel.Critical, "Critical")
    ];

    public IReadOnlyList<ProtocolOption> FilterProtocolOptions { get; } =
    [
        new(FilterRuleProtocol.Any, "Any"),
        new(FilterRuleProtocol.Tcp, "TCP"),
        new(FilterRuleProtocol.Udp, "UDP")
    ];

    public IReadOnlyList<ZoneOption> FilterZoneOptions { get; } =
    [
        new(NetworkZone.Any, "Any Zone"),
        new(NetworkZone.Internet, "Internet"),
        new(NetworkZone.LocalNetwork, "Local LAN"),
        new(NetworkZone.Loopback, "Loopback")
    ];

    public IReadOnlyList<DirectionOption> FilterDirectionOptions { get; } =
    [
        new(FilterRuleDirection.Both, "Both"),
        new(FilterRuleDirection.Outbound, "Outbound"),
        new(FilterRuleDirection.Inbound, "Inbound")
    ];

    public IReadOnlyList<ActionOption> FilterActionOptions { get; } =
    [
        new(FilterRuleAction.Block, "Block"),
        new(FilterRuleAction.Allow, "Allow")
    ];

    public IReadOnlyList<SchedulePresetOption> SchedulePresetOptions { get; } =
    [
        new(ScheduleDays.EveryDay, "Every Day"),
        new(ScheduleDays.Weekdays, "Weekdays (Mon–Fri)"),
        new(ScheduleDays.Weekends, "Weekends (Sat–Sun)")
    ];

    public FirewallViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        IProcessMetadataProvider processMetadata,
        AppIconCache iconCache,
        IContentDialogService dialogService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _processMetadata = processMetadata;
        _iconCache = iconCache;
        _dialogService = dialogService;
        _snackbarService = snackbarService;

        FilterAppOptions = [new FilterTargetAppOption(string.Empty, "All Applications")];
        SelectedFilterApp = FilterAppOptions[0];
    }

    public async Task OnNavigatedToAsync()
    {
        SyncSettingsFromStore();
        await RefreshAsync();
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();
    partial void OnShowBlockedOnlyChanged(bool value) => _ = RefreshAsync();

    partial void OnBlockerEnabledChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _ = UpdateMasterSwitchesAsync();
    }

    partial void OnLimiterEnabledChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _ = UpdateMasterSwitchesAsync();
    }

    partial void OnSchedulerEnabledChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _ = UpdateMasterSwitchesAsync();
    }

    partial void OnAskToConnectEnabledChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _ = UpdateAskToConnectSettingsAsync();
    }

    partial void OnAskToConnectBlockUntilApprovedChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _ = UpdateAskToConnectSettingsAsync();
    }

    [RelayCommand]
    private void SelectAppRulesTab() => ShowCustomFiltersView = false;

    [RelayCommand]
    private void SelectFiltersTab() => ShowCustomFiltersView = true;

    private async Task UpdateMasterSwitchesAsync()
    {
        try
        {
            var settings = _settingsService.Load();
            settings.BlockerEnabled = BlockerEnabled;
            settings.LimiterEnabled = LimiterEnabled;
            settings.SchedulerEnabled = SchedulerEnabled;
            _settingsService.Save(settings);

            await _trackerEngine.SetMasterSwitchesAsync(BlockerEnabled, LimiterEnabled, SchedulerEnabled);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
            SyncSettingsFromStore();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            SyncSettingsFromStore();
        }
    }

    private async Task UpdateAskToConnectSettingsAsync()
    {
        var settings = _settingsService.Load();
        settings.AskToConnectEnabled = AskToConnectEnabled;
        settings.AskToConnectBlockUntilApproved = AskToConnectBlockUntilApproved;
        _settingsService.Save(settings);
        await _trackerEngine.SetAskToConnectAsync(AskToConnectEnabled, AskToConnectBlockUntilApproved);
    }

    private void SyncSettingsFromStore()
    {
        _suppressSettingsSync = true;
        try
        {
            var settings = _settingsService.Load();
            BlockerEnabled = _trackerEngine.BlockerEnabled;
            LimiterEnabled = _trackerEngine.LimiterEnabled;
            SchedulerEnabled = _trackerEngine.SchedulerEnabled;
            AskToConnectEnabled = settings.AskToConnectEnabled;
            AskToConnectBlockUntilApproved = settings.AskToConnectBlockUntilApproved;
            IsDemoMode = _trackerEngine.IsDemoMode;
        }
        finally
        {
            _suppressSettingsSync = false;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _isRefreshing = true;
        try
        {
            SyncSettingsFromStore();
            IsLockdownActive = _trackerEngine.IsLockdownActive;

            var activeRules = _trackerEngine.GetCurrentFirewallRules()
                .ToDictionary(r => r.ExePath, StringComparer.OrdinalIgnoreCase);

            var activeThrottles = _trackerEngine.GetThrottleRules()
                .ToDictionary(t => t.ExePath, StringComparer.OrdinalIgnoreCase);

            var knownApps = await _trackerEngine.GetAppUsageAsync(
                TimeRange.AllTime,
                AppSortField.TotalBytes,
                descending: true);

            var merged = new Dictionary<string, FirewallRowViewModel>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in activeRules.Values)
            {
                activeThrottles.TryGetValue(rule.ExePath, out var qos);
                merged[rule.ExePath] = new FirewallRowViewModel(
                    qos?.LimitBytesPerSec ?? 0,
                    qos?.Priority ?? AppPriorityLevel.Normal,
                    OnRowQosChanged)
                {
                    ExePath = rule.ExePath,
                    DisplayName = rule.DisplayName,
                    Icon = _iconCache.GetIcon(rule.ExePath),
                    BlockOutbound = rule.BlockOutbound,
                    BlockInbound = rule.BlockInbound,
                    ExpiresAtUtc = rule.ExpiresAtUtc,
                    UntilRestart = rule.UntilRestart,
                    UsageSummaryText = "Firewall Rule"
                };
            }

            foreach (var app in knownApps)
            {
                if ((app.ExePath.StartsWith("System::", StringComparison.Ordinal) ||
                     app.ExePath.StartsWith("pid://", StringComparison.Ordinal) ||
                     app.ExePath.StartsWith("process://", StringComparison.Ordinal)) &&
                    !activeRules.ContainsKey(app.ExePath))
                {
                    continue;
                }

                if (merged.TryGetValue(app.ExePath, out var existing))
                {
                    existing.UsageSummaryText = $"{ByteFormatter.FormatBytes(app.TotalBytes)} all-time";
                }
                else
                {
                    activeThrottles.TryGetValue(app.ExePath, out var qos);
                    merged[app.ExePath] = new FirewallRowViewModel(
                        qos?.LimitBytesPerSec ?? app.ThrottleLimitBytesPerSec,
                        qos?.Priority ?? app.Priority,
                        OnRowQosChanged)
                    {
                        ExePath = app.ExePath,
                        DisplayName = app.DisplayName,
                        Icon = _iconCache.GetIcon(app.ExePath),
                        BlockOutbound = app.IsBlockedOutbound,
                        BlockInbound = app.IsBlockedInbound,
                        ExpiresAtUtc = app.BlockExpiresAtUtc,
                        UntilRestart = app.BlockUntilRestart,
                        UsageSummaryText = $"{ByteFormatter.FormatBytes(app.TotalBytes)} all-time"
                    };
                }
            }

            // Also ensure apps with persisted QoS rules appear even before traffic occurs
            foreach (var qos in activeThrottles.Values)
            {
                if (!merged.ContainsKey(qos.ExePath))
                {
                    merged[qos.ExePath] = new FirewallRowViewModel(qos.LimitBytesPerSec, qos.Priority, OnRowQosChanged)
                    {
                        ExePath = qos.ExePath,
                        DisplayName = qos.DisplayName,
                        Icon = _iconCache.GetIcon(qos.ExePath),
                        UsageSummaryText = "QoS Policy"
                    };
                }
            }

            var allRows = merged.Values.ToList();
            BlockedCount = allRows.Count(r => r.IsBlocked);
            OutboundBlockedCount = allRows.Count(r => r.BlockOutbound);
            InboundBlockedCount = allRows.Count(r => r.BlockInbound);
            ThrottledCount = activeThrottles.Count;

            FirewallStatusText = _trackerEngine.IsDemoMode
                ? (_blockerEnabled ? "Simulated Firewall Active" : "Blocker Master Switch OFF")
                : (_trackerEngine.IsElevated
                    ? (_blockerEnabled ? "Windows Defender Firewall Active" : "Blocker Paused (Master Switch OFF)")
                    : "Admin Required for Changes");

            ThrottleCapabilityText = _limiterEnabled
                ? _trackerEngine.GetThrottleCapability().Message
                : "Bandwidth Limiter Master Switch is OFF (saved speed caps & priorities are paused).";

            IEnumerable<FirewallRowViewModel> filtered = allRows;
            if (ShowBlockedOnly)
            {
                filtered = filtered.Where(r => r.IsBlocked || r.SelectedThrottleLimitBps > 0 || r.SelectedPriority != AppPriorityLevel.Normal);
            }

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var term = SearchText.Trim();
                filtered = filtered.Where(r =>
                    r.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    r.ExePath.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            var ordered = filtered
                .OrderByDescending(r => r.IsBlocked)
                .ThenByDescending(r => r.SelectedThrottleLimitBps > 0 || r.SelectedPriority != AppPriorityLevel.Normal)
                .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Rules = new ObservableCollection<FirewallRowViewModel>(ordered);
            IsEmpty = ordered.Count == 0;

            // Populate Custom Filters target app list only when changed
            var currentExe = SelectedFilterApp?.ExePath ?? string.Empty;
            var appOptions = new List<FilterTargetAppOption> { new(string.Empty, "All Applications") };
            foreach (var row in allRows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                appOptions.Add(new FilterTargetAppOption(row.ExePath, row.DisplayName));
            }
            var appPaths = appOptions.Select(o => o.ExePath).ToList();
            if (FilterAppOptions.Count == 0 || !appPaths.SequenceEqual(_lastFilterAppPaths, StringComparer.OrdinalIgnoreCase))
            {
                _lastFilterAppPaths.Clear();
                _lastFilterAppPaths.AddRange(appPaths);
                FilterAppOptions = new ObservableCollection<FilterTargetAppOption>(appOptions);
                SelectedFilterApp = appOptions.FirstOrDefault(o =>
                    string.Equals(o.ExePath, currentExe, StringComparison.OrdinalIgnoreCase)) ?? appOptions[0];
            }

            // Refresh custom filter rows
            var customFilterModels = _trackerEngine.GetCustomFilterRules();
            CustomFiltersCount = customFilterModels.Count;
            IEnumerable<CustomFilterRule> filterQuery = customFilterModels;
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var term = SearchText.Trim();
                filterQuery = filterQuery.Where(f =>
                    f.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    f.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    f.RemoteAddresses.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    f.RemotePorts.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            var customRows = filterQuery.Select(f => new CustomFilterRuleRowViewModel
            {
                Id = f.Id,
                Source = f,
                Name = f.Name,
                MatchSummary = f.MatchSummary,
                ScheduleSummary = f.ScheduleSummary,
                ActionText = f.Action.ToString().ToUpperInvariant(),
                IsAllow = f.Action == FilterRuleAction.Allow,
                IsEnabled = f.IsEnabled,
                IsCurrentlyActive = _blockerEnabled && f.IsEnabled && f.IsCurrentlyActive,
                StatusBadge = !_blockerEnabled
                    ? "Master OFF"
                    : (!f.IsEnabled
                        ? "Disabled"
                        : (f.IsCurrentlyActive ? "Enforcing" : "Scheduled Wait"))
            }).ToList();

            CustomFilters = new ObservableCollection<CustomFilterRuleRowViewModel>(customRows);
            IsCustomFiltersEmpty = customRows.Count == 0;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async Task OnRowQosChanged(FirewallRowViewModel row, long limitBps, AppPriorityLevel priority)
    {
        if (_isRefreshing || !Rules.Contains(row))
        {
            return;
        }

        try
        {
            await _trackerEngine.SetAppQosAsync(row.ExePath, row.DisplayName, limitBps, priority);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
            await RefreshAsync();
        }
        catch (NotSupportedException ex)
        {
            _snackbarService.Show(
                "Windows Edition Limitation",
                ex.Message,
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(5));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task AddCustomFilterAsync()
    {
        int startMin = 0;
        int endMin = 1439;
        if (NewScheduleEnabled)
        {
            if (!ScheduleEvaluator.TryParseTimeMinutes(NewScheduleStartTime, out startMin) ||
                !ScheduleEvaluator.TryParseTimeMinutes(NewScheduleEndTime, out endMin))
            {
                _snackbarService.Show(
                    "Invalid Schedule Time",
                    "Please enter valid 24-hour HH:mm times (for example 22:00 and 07:00).",
                    ControlAppearance.Caution,
                    new SymbolIcon(SymbolRegular.Warning24),
                    TimeSpan.FromSeconds(4));
                return;
            }
        }

        var appOption = SelectedFilterApp ?? new FilterTargetAppOption(string.Empty, "All Applications");
        var name = string.IsNullOrWhiteSpace(NewRuleName)
            ? BuildAutoFilterName(appOption.DisplayName, NewRemoteAddresses, NewRemotePorts, NewZone, NewAction)
            : NewRuleName.Trim();

        var rule = new CustomFilterRule
        {
            Name = name,
            ExePath = appOption.ExePath,
            DisplayName = appOption.DisplayName,
            RemoteAddresses = NewRemoteAddresses?.Trim() ?? string.Empty,
            RemotePorts = NewRemotePorts?.Trim() ?? string.Empty,
            Protocol = NewProtocol,
            Zone = NewZone,
            Direction = NewDirection,
            Action = NewAction,
            IsEnabled = true,
            ScheduleEnabled = NewScheduleEnabled,
            ScheduleDays = NewScheduleDays,
            ScheduleStartMinutes = startMin,
            ScheduleEndMinutes = endMin,
            CreatedUtc = DateTime.UtcNow
        };

        try
        {
            await _trackerEngine.SaveCustomFilterRuleAsync(rule);
            NewRuleName = string.Empty;
            NewRemoteAddresses = string.Empty;
            NewRemotePorts = string.Empty;
            await RefreshAsync();

            _snackbarService.Show(
                "Filter Rule Added",
                $"{rule.Name} ({rule.ScheduleSummary})",
                ControlAppearance.Success,
                new SymbolIcon(SymbolRegular.CheckmarkCircle24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleCustomFilterEnabledAsync(CustomFilterRuleRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            row.Source.IsEnabled = !row.Source.IsEnabled;
            await _trackerEngine.SaveCustomFilterRuleAsync(row.Source);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task DeleteCustomFilterAsync(CustomFilterRuleRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.DeleteCustomFilterRuleAsync(row.Id);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleLockdownAsync()
    {
        try
        {
            await _trackerEngine.SetLockdownModeAsync(!_trackerEngine.IsLockdownActive);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private void SimulateUnknownApp()
    {
        _trackerEngine.SimulateNewUnknownApp();
        _snackbarService.Show(
            "Simulated Unknown App",
            "An unseen app will trigger the Ask-to-Connect banner within 1 second.",
            ControlAppearance.Info,
            new SymbolIcon(SymbolRegular.Sparkle24),
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task BlockProgramAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Program Executable to Block",
            Filter = "Windows Applications (*.exe)|*.exe|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var meta = _processMetadata.ResolveFromPath(dialog.FileName);
            await _trackerEngine.SetAppBlockAsync(dialog.FileName, meta.DisplayName, blockOutbound: true, blockInbound: true);
            await RefreshAsync();

            _snackbarService.Show(
                "Program Blocked",
                $"{meta.DisplayName} is now blocked from outbound and inbound network access.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.ShieldLock24),
                TimeSpan.FromSeconds(4));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleOutboundAsync(FirewallRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.SetAppBlockAsync(row.ExePath, row.DisplayName, !row.BlockOutbound, row.BlockInbound);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task ToggleInboundAsync(FirewallRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.SetAppBlockAsync(row.ExePath, row.DisplayName, row.BlockOutbound, !row.BlockInbound);
            await RefreshAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private Task Block15MinAsync(FirewallRowViewModel? row) =>
        ApplyTempBlockAsync(row, TimeSpan.FromMinutes(15), untilRestart: false, "15 minutes");

    [RelayCommand]
    private Task Block1HourAsync(FirewallRowViewModel? row) =>
        ApplyTempBlockAsync(row, TimeSpan.FromHours(1), untilRestart: false, "1 hour");

    [RelayCommand]
    private Task BlockUntilRestartAsync(FirewallRowViewModel? row) =>
        ApplyTempBlockAsync(row, null, untilRestart: true, "until NetPulse restarts");

    private async Task ApplyTempBlockAsync(
        FirewallRowViewModel? row,
        TimeSpan? duration,
        bool untilRestart,
        string label)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.SetAppBlockAsync(
                row.ExePath,
                row.DisplayName,
                blockOutbound: true,
                blockInbound: true,
                duration: duration,
                untilRestart: untilRestart);
            await RefreshAsync();

            _snackbarService.Show(
                "Timed Block Applied",
                $"{row.DisplayName} blocked {label}.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Timer24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task RemoveRuleAsync(FirewallRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.RemoveAppRuleAsync(row.ExePath);
            if (row.SelectedThrottleLimitBps > 0 || row.SelectedPriority != AppPriorityLevel.Normal)
            {
                await _trackerEngine.SetAppQosAsync(row.ExePath, row.DisplayName, 0, AppPriorityLevel.Normal);
            }
            await RefreshAsync();

            _snackbarService.Show(
                "Rules Cleared",
                $"{row.DisplayName} firewall, speed cap, and priority rules removed.",
                ControlAppearance.Success,
                new SymbolIcon(SymbolRegular.ShieldCheckmark24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task SyncFirewallAsync()
    {
        try
        {
            await _trackerEngine.SyncFirewallRulesAsync();
            await RefreshAsync();

            _snackbarService.Show(
                "Firewall Synchronized",
                "All NetPulse app blocks and custom filters are synchronized with Windows Defender Firewall.",
                ControlAppearance.Success,
                new SymbolIcon(SymbolRegular.CheckmarkCircle24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task UnblockAllAsync()
    {
        var confirm = new ContentDialog
        {
            Title = "Clear All App Blocks & Speed Caps?",
            Content = "This will remove every per-app firewall block rule, bandwidth throttle, and DSCP priority policy, restoring default network access.",
            PrimaryButtonText = "Clear All",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        var result = await _dialogService.ShowAsync(confirm, CancellationToken.None);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await _trackerEngine.UnblockAllAsync();
            await _trackerEngine.ClearAllThrottlesAsync();
            await RefreshAsync();

            _snackbarService.Show(
                "All App Rules Removed",
                "All applications blocked or throttled by NetPulse have been restored.",
                ControlAppearance.Success,
                new SymbolIcon(SymbolRegular.ShieldCheckmark24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowAdminRequired(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private static string BuildAutoFilterName(
        string appName,
        string remoteIps,
        string remotePorts,
        NetworkZone zone,
        FilterRuleAction action)
    {
        var target = !string.IsNullOrWhiteSpace(remoteIps)
            ? remoteIps.Trim()
            : (zone != NetworkZone.Any ? NetworkZoneClassifier.FormatLabel(zone) : "Any Target");
        var portSuffix = string.IsNullOrWhiteSpace(remotePorts) ? string.Empty : $":{remotePorts.Trim()}";
        return $"{action} {appName} ({target}{portSuffix})";
    }

    private void ShowAdminRequired(string message) =>
        _snackbarService.Show(
            "Administrator Required",
            message,
            ControlAppearance.Caution,
            new SymbolIcon(SymbolRegular.Warning24),
            TimeSpan.FromSeconds(4));

    private void ShowError(string message) =>
        _snackbarService.Show(
            "Firewall Error",
            message,
            ControlAppearance.Danger,
            new SymbolIcon(SymbolRegular.DismissCircle24),
            TimeSpan.FromSeconds(4));

    public sealed record ThrottlePresetOption(long BytesPerSec, string Label);
    public sealed record PriorityOption(AppPriorityLevel Value, string Label);
    public sealed record FilterTargetAppOption(string ExePath, string DisplayName);
    public sealed record ProtocolOption(FilterRuleProtocol Value, string Label);
    public sealed record ZoneOption(NetworkZone Value, string Label);
    public sealed record DirectionOption(FilterRuleDirection Value, string Label);
    public sealed record ActionOption(FilterRuleAction Value, string Label);
    public sealed record SchedulePresetOption(ScheduleDays Value, string Label);
}

public sealed partial class FirewallRowViewModel : ObservableObject
{
    private readonly Func<FirewallRowViewModel, long, AppPriorityLevel, Task> _onQosChanged;

    [ObservableProperty]
    private long _selectedThrottleLimitBps;

    [ObservableProperty]
    private AppPriorityLevel _selectedPriority;

    public FirewallRowViewModel(
        long initialThrottleLimitBps,
        AppPriorityLevel initialPriority,
        Func<FirewallRowViewModel, long, AppPriorityLevel, Task> onQosChanged)
    {
        _selectedThrottleLimitBps = initialThrottleLimitBps;
        _selectedPriority = initialPriority;
        _onQosChanged = onQosChanged;
    }

    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public bool BlockOutbound { get; init; }
    public bool BlockInbound { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public bool UntilRestart { get; init; }
    public string UsageSummaryText { get; set; } = string.Empty;

    public bool IsBlocked => BlockOutbound || BlockInbound;

    public string StatusText
    {
        get
        {
            if (IsBlocked)
            {
                if (UntilRestart) return "Blocked (Restart)";
                if (ExpiresAtUtc is { } exp)
                {
                    var rem = exp - DateTime.UtcNow;
                    if (rem.TotalMinutes >= 1) return $"Blocked ({Math.Ceiling(rem.TotalMinutes):0}m)";
                    if (rem.TotalSeconds > 0) return $"Blocked ({Math.Ceiling(rem.TotalSeconds):0}s)";
                }
                return "Blocked";
            }

            if (SelectedThrottleLimitBps > 0 && SelectedPriority != AppPriorityLevel.Normal)
                return $"Cap {ByteFormatter.FormatSpeed(SelectedThrottleLimitBps)} • {SelectedPriority}";
            if (SelectedThrottleLimitBps > 0)
                return $"Cap {ByteFormatter.FormatSpeed(SelectedThrottleLimitBps)}";
            if (SelectedPriority != AppPriorityLevel.Normal)
                return $"{SelectedPriority} Priority";

            return "Allowed";
        }
    }

    partial void OnSelectedThrottleLimitBpsChanged(long value)
    {
        _ = _onQosChanged(this, value, SelectedPriority);
    }

    partial void OnSelectedPriorityChanged(AppPriorityLevel value)
    {
        _ = _onQosChanged(this, SelectedThrottleLimitBps, value);
    }
}

public sealed class CustomFilterRuleRowViewModel
{
    public long Id { get; init; }
    public CustomFilterRule Source { get; init; } = new();
    public string Name { get; init; } = string.Empty;
    public string MatchSummary { get; init; } = string.Empty;
    public string ScheduleSummary { get; init; } = string.Empty;
    public string ActionText { get; init; } = "BLOCK";
    public bool IsAllow { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsCurrentlyActive { get; init; }
    public string StatusBadge { get; init; } = string.Empty;
}
