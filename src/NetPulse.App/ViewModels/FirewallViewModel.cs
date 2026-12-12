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

    private bool _suppressSettingsSync;
    private bool _isRefreshing;

    [ObservableProperty]
    private ObservableCollection<FirewallRowViewModel> _rules = [];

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
    private string _firewallStatusText = "Ready";

    [ObservableProperty]
    private string _throttleCapabilityText = "Checking QoS...";

    [ObservableProperty]
    private bool _isLockdownActive;

    [ObservableProperty]
    private bool _askToConnectEnabled;

    [ObservableProperty]
    private bool _askToConnectBlockUntilApproved;

    [ObservableProperty]
    private bool _isDemoMode;

    [ObservableProperty]
    private bool _isEmpty;

    public IReadOnlyList<ThrottlePresetOption> ThrottlePresets { get; } =
    [
        new(0, "Unlimited"),
        new(256 * 1024L, "256 KB/s"),
        new(512 * 1024L, "512 KB/s"),
        new(1024 * 1024L, "1 MB/s"),
        new(5 * 1024 * 1024L, "5 MB/s"),
        new(10 * 1024 * 1024L, "10 MB/s")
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
    }

    public async Task OnNavigatedToAsync()
    {
        SyncSettingsFromStore();
        await RefreshAsync();
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();
    partial void OnShowBlockedOnlyChanged(bool value) => _ = RefreshAsync();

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
                .ToDictionary(t => t.ExePath, t => t.LimitBytesPerSec, StringComparer.OrdinalIgnoreCase);

            var knownApps = await _trackerEngine.GetAppUsageAsync(
                TimeRange.AllTime,
                AppSortField.TotalBytes,
                descending: true);

            var merged = new Dictionary<string, FirewallRowViewModel>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in activeRules.Values)
            {
                activeThrottles.TryGetValue(rule.ExePath, out var limitBps);
                merged[rule.ExePath] = new FirewallRowViewModel(limitBps, OnRowThrottleChanged)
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
                    activeThrottles.TryGetValue(app.ExePath, out var limitBps);
                    merged[app.ExePath] = new FirewallRowViewModel(limitBps, OnRowThrottleChanged)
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

            var allRows = merged.Values.ToList();
            BlockedCount = allRows.Count(r => r.IsBlocked);
            OutboundBlockedCount = allRows.Count(r => r.BlockOutbound);
            InboundBlockedCount = allRows.Count(r => r.BlockInbound);
            ThrottledCount = activeThrottles.Count;

            FirewallStatusText = _trackerEngine.IsDemoMode
                ? "Simulated Firewall (Demo)"
                : (_trackerEngine.IsElevated ? "Windows Defender Firewall Active" : "Admin Required for Changes");

            ThrottleCapabilityText = _trackerEngine.GetThrottleCapability().Message;

            IEnumerable<FirewallRowViewModel> filtered = allRows;
            if (ShowBlockedOnly)
            {
                filtered = filtered.Where(r => r.IsBlocked || r.SelectedThrottleLimitBps > 0);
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
                .ThenByDescending(r => r.SelectedThrottleLimitBps > 0)
                .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Rules = new ObservableCollection<FirewallRowViewModel>(ordered);
            IsEmpty = ordered.Count == 0;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async Task OnRowThrottleChanged(FirewallRowViewModel row, long limitBps)
    {
        if (_isRefreshing || !Rules.Contains(row))
        {
            return;
        }

        try
        {
            await _trackerEngine.SetAppThrottleAsync(row.ExePath, row.DisplayName, limitBps);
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
            if (row.SelectedThrottleLimitBps > 0)
            {
                await _trackerEngine.SetAppThrottleAsync(row.ExePath, row.DisplayName, 0);
            }
            await RefreshAsync();

            _snackbarService.Show(
                "Rules Cleared",
                $"{row.DisplayName} firewall and speed cap rules removed.",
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
                "All NetPulse firewall rules are synchronized with Windows Defender Firewall.",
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
            Title = "Clear All Blocks & Speed Caps?",
            Content = "This will remove every NetPulse firewall block rule and bandwidth throttle, restoring full network access for all programs.",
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
                "All Rules Removed",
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
}

public sealed partial class FirewallRowViewModel : ObservableObject
{
    private readonly Func<FirewallRowViewModel, long, Task> _onThrottleChanged;

    [ObservableProperty]
    private long _selectedThrottleLimitBps;

    public FirewallRowViewModel(
        long initialThrottleLimitBps,
        Func<FirewallRowViewModel, long, Task> onThrottleChanged)
    {
        _selectedThrottleLimitBps = initialThrottleLimitBps;
        _onThrottleChanged = onThrottleChanged;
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

            return SelectedThrottleLimitBps > 0
                ? $"Cap {ByteFormatter.FormatSpeed(SelectedThrottleLimitBps)}"
                : "Allowed";
        }
    }

    partial void OnSelectedThrottleLimitBpsChanged(long value)
    {
        _ = _onThrottleChanged(this, value);
    }
}
