using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NetPulse.App.Services;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class ApplicationsViewModel : ObservableObject, INavigationAware
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly AppIconCache _iconCache;
    private readonly ConnectionsViewModel _connectionsViewModel;
    private readonly INavigationService _navigationService;
    private readonly ISnackbarService _snackbarService;

    private bool _isActivePage;
    private bool _isRefreshing;

    [ObservableProperty]
    private ObservableCollection<AppRowViewModel> _applications = [];

    [ObservableProperty]
    private TimeRange _selectedTimeRange = TimeRange.Today;

    [ObservableProperty]
    private AppSortField _selectedSortField = AppSortField.TotalBytes;

    [ObservableProperty]
    private bool _sortDescending = true;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _hideZeroSpeedApps;

    [ObservableProperty]
    private int _trackedAppsCount;

    [ObservableProperty]
    private string _periodTotalSummary = "0 B total";

    [ObservableProperty]
    private bool _isEmpty = true;

    public IReadOnlyList<TimeRangeOption> TimeRangeOptions { get; } =
    [
        new(TimeRange.Session, "Current Session"),
        new(TimeRange.Today, "Today"),
        new(TimeRange.Last7Days, "Last 7 Days"),
        new(TimeRange.Last30Days, "Last 30 Days"),
        new(TimeRange.Last12Months, "Last 12 Months"),
        new(TimeRange.AllTime, "All Time")
    ];

    public IReadOnlyList<SortFieldOption> SortFieldOptions { get; } =
    [
        new(AppSortField.TotalBytes, "Total Bandwidth"),
        new(AppSortField.DownloadBytes, "Downloaded"),
        new(AppSortField.UploadBytes, "Uploaded"),
        new(AppSortField.CurrentRate, "Live Speed"),
        new(AppSortField.ActiveConnections, "Connections"),
        new(AppSortField.BlockedFirst, "Blocked Status"),
        new(AppSortField.Name, "Application Name")
    ];

    public ApplicationsViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        AppIconCache iconCache,
        ConnectionsViewModel connectionsViewModel,
        INavigationService navigationService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _iconCache = iconCache;
        _connectionsViewModel = connectionsViewModel;
        _navigationService = navigationService;
        _snackbarService = snackbarService;

        _trackerEngine.TickUpdated += OnEngineTickUpdated;
    }

    public async Task OnNavigatedToAsync()
    {
        _isActivePage = true;
        await RefreshAsync();
    }

    public Task OnNavigatedFromAsync()
    {
        _isActivePage = false;
        return Task.CompletedTask;
    }

    partial void OnSelectedTimeRangeChanged(TimeRange value) => _ = RefreshAsync();
    partial void OnSelectedSortFieldChanged(AppSortField value) => _ = RefreshAsync();
    partial void OnSortDescendingChanged(bool value) => _ = RefreshAsync();
    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();
    partial void OnHideZeroSpeedAppsChanged(bool value) => _ = RefreshAsync();

    [RelayCommand]
    private void ToggleSortDirection()
    {
        SortDescending = !SortDescending;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            var unit = _settingsService.Load().SpeedUnit;
            var items = await _trackerEngine.GetAppUsageAsync(
                SelectedTimeRange,
                SelectedSortField,
                SortDescending,
                SearchText);

            if (HideZeroSpeedApps)
            {
                items = items.Where(a => a.CurrentTotalBps > 0 || a.ActiveConnections > 0).ToList();
            }

            long sumRecv = items.Sum(x => x.BytesReceived);
            long sumSent = items.Sum(x => x.BytesSent);

            var rows = items.Select(a => AppRowViewModel.FromSummary(a, _iconCache, unit)).ToList();

            Applications = new ObservableCollection<AppRowViewModel>(rows);
            TrackedAppsCount = rows.Count;
            IsEmpty = rows.Count == 0;
            PeriodTotalSummary = $"{ByteFormatter.FormatBytes(sumRecv + sumSent)}  (↓ {ByteFormatter.FormatBytes(sumRecv)} • ↑ {ByteFormatter.FormatBytes(sumSent)})";
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    [RelayCommand]
    private async Task ToggleBlockAsync(AppRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            bool shouldBlock = !row.IsBlocked;
            await _trackerEngine.SetAppBlockAsync(row.ExePath, row.DisplayName, shouldBlock, shouldBlock);
            await RefreshAsync();

            _snackbarService.Show(
                shouldBlock ? "Blocked Network Access" : "Allowed Network Access",
                $"{row.DisplayName} is now {(shouldBlock ? "blocked" : "allowed")}.",
                shouldBlock ? ControlAppearance.Caution : ControlAppearance.Success,
                new SymbolIcon(shouldBlock ? SymbolRegular.ShieldLock24 : SymbolRegular.ShieldCheckmark24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show(
                "Administrator Required",
                ex.Message,
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            _snackbarService.Show(
                "Unable to Modify Firewall",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task TempBlockOneHourAsync(AppRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            await _trackerEngine.SetAppBlockAsync(
                row.ExePath,
                row.DisplayName,
                blockOutbound: true,
                blockInbound: true,
                duration: TimeSpan.FromHours(1));
            await RefreshAsync();

            _snackbarService.Show(
                "Temporary Block Active",
                $"{row.DisplayName} is blocked for 1 hour.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Timer24),
                TimeSpan.FromSeconds(3));
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show(
                "Administrator Required",
                ex.Message,
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            _snackbarService.Show(
                "Unable to Modify Firewall",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private void InspectConnections(AppRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        _connectionsViewModel.FilterByApp(row.ProcessName);
        _navigationService.Navigate(typeof(ConnectionsPage));
    }

    [RelayCommand]
    private void OpenFileLocation(AppRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.ExePath) || !File.Exists(row.ExePath))
        {
            _snackbarService.Show(
                "Location Unavailable",
                "This entry is a virtual system process without a file path on disk.",
                ControlAppearance.Info,
                new SymbolIcon(SymbolRegular.Info24),
                TimeSpan.FromSeconds(3));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{row.ExePath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failures.
        }
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Application Usage to CSV",
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"netpulse-apps-{SelectedTimeRange.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd}.csv"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var items = await _trackerEngine.GetAppUsageAsync(
            SelectedTimeRange,
            SelectedSortField,
            SortDescending,
            SearchText);

        var csv = DataExporter.ExportAppsToCsv(items);
        await File.WriteAllTextAsync(dialog.FileName, csv);

        _snackbarService.Show(
            "Export Complete",
            $"Saved {items.Count} application records to {Path.GetFileName(dialog.FileName)}.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        if (!_isActivePage)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() => _ = RefreshAsync());
    }

    public sealed record TimeRangeOption(TimeRange Value, string Label);
    public sealed record SortFieldOption(AppSortField Value, string Label);
}
