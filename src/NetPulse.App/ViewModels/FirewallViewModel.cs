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
    private readonly IProcessMetadataProvider _processMetadata;
    private readonly AppIconCache _iconCache;
    private readonly IContentDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;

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
    private string _firewallStatusText = "Ready";

    [ObservableProperty]
    private bool _isEmpty;

    public FirewallViewModel(
        TrafficTrackerEngine trackerEngine,
        IProcessMetadataProvider processMetadata,
        AppIconCache iconCache,
        IContentDialogService dialogService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _processMetadata = processMetadata;
        _iconCache = iconCache;
        _dialogService = dialogService;
        _snackbarService = snackbarService;
    }

    public async Task OnNavigatedToAsync()
    {
        await RefreshAsync();
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();
    partial void OnShowBlockedOnlyChanged(bool value) => _ = RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var activeRules = _trackerEngine.GetCurrentFirewallRules()
            .ToDictionary(r => r.ExePath, StringComparer.OrdinalIgnoreCase);

        var knownApps = await _trackerEngine.GetAppUsageAsync(
            TimeRange.AllTime,
            AppSortField.TotalBytes,
            descending: true);

        var merged = new Dictionary<string, FirewallRowViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in activeRules.Values)
        {
            merged[rule.ExePath] = new FirewallRowViewModel
            {
                ExePath = rule.ExePath,
                DisplayName = rule.DisplayName,
                Icon = _iconCache.GetIcon(rule.ExePath),
                BlockOutbound = rule.BlockOutbound,
                BlockInbound = rule.BlockInbound,
                UsageSummaryText = "Firewall Rule"
            };
        }

        foreach (var app in knownApps)
        {
            // Skip synthetic non-file pseudo-paths for firewall rule listing unless already in rules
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
                merged[app.ExePath] = new FirewallRowViewModel
                {
                    ExePath = app.ExePath,
                    DisplayName = app.DisplayName,
                    Icon = _iconCache.GetIcon(app.ExePath),
                    BlockOutbound = app.IsBlockedOutbound,
                    BlockInbound = app.IsBlockedInbound,
                    UsageSummaryText = $"{ByteFormatter.FormatBytes(app.TotalBytes)} all-time"
                };
            }
        }

        var allRows = merged.Values.ToList();
        BlockedCount = allRows.Count(r => r.IsBlocked);
        OutboundBlockedCount = allRows.Count(r => r.BlockOutbound);
        InboundBlockedCount = allRows.Count(r => r.BlockInbound);
        FirewallStatusText = _trackerEngine.IsDemoMode
            ? "Simulated Firewall (Demo)"
            : (_trackerEngine.IsElevated ? "Windows Defender Firewall Active" : "Admin Required for Changes");

        IEnumerable<FirewallRowViewModel> filtered = allRows;
        if (ShowBlockedOnly)
        {
            filtered = filtered.Where(r => r.IsBlocked);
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
            .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Rules = new ObservableCollection<FirewallRowViewModel>(ordered);
        IsEmpty = ordered.Count == 0;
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
        if (row is null)
        {
            return;
        }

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
        if (row is null)
        {
            return;
        }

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
    private async Task RemoveRuleAsync(FirewallRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            await _trackerEngine.RemoveAppRuleAsync(row.ExePath);
            await RefreshAsync();

            _snackbarService.Show(
                "Firewall Rule Cleared",
                $"{row.DisplayName} is no longer blocked by NetPulse.",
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
            Title = "Unblock All Applications?",
            Content = "This will remove every NetPulse firewall block rule and restore network access for all listed programs.",
            PrimaryButtonText = "Unblock All",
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
            await RefreshAsync();

            _snackbarService.Show(
                "All Rules Removed",
                "All applications blocked by NetPulse have been unblocked.",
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
}

public sealed class FirewallRowViewModel
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public bool BlockOutbound { get; init; }
    public bool BlockInbound { get; init; }
    public string UsageSummaryText { get; set; } = string.Empty;

    public bool IsBlocked => BlockOutbound || BlockInbound;
    public string StatusText => IsBlocked ? "Blocked" : "Allowed";
}
