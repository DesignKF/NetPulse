using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.App.Services;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject, INavigationAware
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly AppIconCache _iconCache;
    private readonly INavigationService _navigationService;
    private readonly ISnackbarService _snackbarService;

    private bool _isActivePage = true;

    [ObservableProperty]
    private string _liveDownloadSpeed = "0 B/s";

    [ObservableProperty]
    private string _liveUploadSpeed = "0 B/s";

    [ObservableProperty]
    private string _peakDownloadSpeed = "Peak 0 B/s";

    [ObservableProperty]
    private string _peakUploadSpeed = "Peak 0 B/s";

    [ObservableProperty]
    private string _todayTotal = "0 B";

    [ObservableProperty]
    private string _todayBreakdown = "↓ 0 B  •  ↑ 0 B";

    [ObservableProperty]
    private string _thirtyDayTotal = "0 B";

    [ObservableProperty]
    private string _allTimeBreakdown = "All time: 0 B";

    [ObservableProperty]
    private int _activeAppsCount;

    [ObservableProperty]
    private int _activeConnectionsCount;

    [ObservableProperty]
    private int _blockedAppsCount;

    [ObservableProperty]
    private int _unreadAlertsCount;

    [ObservableProperty]
    private int _activeQuotasCount;

    [ObservableProperty]
    private int _throttledAppsCount;

    [ObservableProperty]
    private bool _isLockdownActive;

    [ObservableProperty]
    private string _lockdownActionText = "Enable Panic Lockdown";

    [ObservableProperty]
    private string _interfaceName = "Detecting...";

    [ObservableProperty]
    private string _interfaceDescription = string.Empty;

    [ObservableProperty]
    private string _interfaceIpv4 = "-";

    [ObservableProperty]
    private string _interfaceLinkSpeed = "-";

    [ObservableProperty]
    private string _monitoringMode = "Live ETW";

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _showDownload = true;

    [ObservableProperty]
    private bool _showUpload = true;

    [ObservableProperty]
    private LiveWindow _selectedLiveWindow = LiveWindow.OneMinute;

    [ObservableProperty]
    private int _graphMaxPoints = 60;

    [ObservableProperty]
    private SpeedDisplayUnit _speedUnit = SpeedDisplayUnit.BytesPerSecond;

    [ObservableProperty]
    private IReadOnlyList<TrafficSample> _liveSamples = Array.Empty<TrafficSample>();

    [ObservableProperty]
    private ObservableCollection<AppRowViewModel> _topConsumers = [];

    [ObservableProperty]
    private bool _hasTopConsumers;

    public DashboardViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        AppIconCache iconCache,
        INavigationService navigationService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _iconCache = iconCache;
        _navigationService = navigationService;
        _snackbarService = snackbarService;

        _trackerEngine.TickUpdated += OnEngineTickUpdated;
        RefreshDashboard();
    }

    public Task OnNavigatedToAsync()
    {
        _isActivePage = true;
        RefreshDashboard();
        return Task.CompletedTask;
    }

    public Task OnNavigatedFromAsync()
    {
        _isActivePage = false;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void SetLiveWindow(string windowKey)
    {
        SelectedLiveWindow = windowKey switch
        {
            "5m" => LiveWindow.FiveMinutes,
            "15m" => LiveWindow.FifteenMinutes,
            _ => LiveWindow.OneMinute
        };
        GraphMaxPoints = (int)SelectedLiveWindow;
        RefreshDashboard();
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (!IsPaused)
        {
            RefreshDashboard();
        }
    }

    [RelayCommand]
    private void OpenApplications() => _navigationService.Navigate(typeof(ApplicationsPage));

    [RelayCommand]
    private void OpenFirewall() => _navigationService.Navigate(typeof(FirewallPage));

    [RelayCommand]
    private void OpenConnections() => _navigationService.Navigate(typeof(ConnectionsPage));

    [RelayCommand]
    private void OpenHistory() => _navigationService.Navigate(typeof(HistoryPage));

    [RelayCommand]
    private void OpenAlerts() => _navigationService.Navigate(typeof(AlertsPage));

    [RelayCommand]
    private async Task ToggleLockdownAsync()
    {
        try
        {
            await _trackerEngine.SetLockdownModeAsync(!_trackerEngine.IsLockdownActive);
            RefreshDashboard();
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
    }

    [RelayCommand]
    private async Task ToggleAppBlockAsync(AppRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            bool shouldBlock = !row.IsBlocked;
            await _trackerEngine.SetAppBlockAsync(row.ExePath, row.DisplayName, shouldBlock, shouldBlock);
            RefreshDashboard();

            _snackbarService.Show(
                shouldBlock ? "Application Blocked" : "Application Unblocked",
                shouldBlock
                    ? $"{row.DisplayName} network access is now blocked."
                    : $"{row.DisplayName} network access has been restored.",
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
                "Firewall Error",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        if (!_isActivePage)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(RefreshDashboard);
    }

    private void RefreshDashboard()
    {
        var settings = _settingsService.Load();
        SpeedUnit = settings.SpeedUnit;

        var stats = _trackerEngine.GetOverallStatistics();
        LiveDownloadSpeed = ByteFormatter.FormatSpeed(stats.LiveDownloadBps, SpeedUnit);
        LiveUploadSpeed = ByteFormatter.FormatSpeed(stats.LiveUploadBps, SpeedUnit);
        PeakDownloadSpeed = $"Peak {ByteFormatter.FormatSpeed(stats.PeakDownloadBps, SpeedUnit)}";
        PeakUploadSpeed = $"Peak {ByteFormatter.FormatSpeed(stats.PeakUploadBps, SpeedUnit)}";

        TodayTotal = ByteFormatter.FormatBytes(stats.TodayTotal);
        TodayBreakdown = $"↓ {ByteFormatter.FormatBytes(stats.TodayReceived)}  •  ↑ {ByteFormatter.FormatBytes(stats.TodaySent)}";

        ThirtyDayTotal = ByteFormatter.FormatBytes(stats.Last30DaysTotal);
        AllTimeBreakdown = $"All time: {ByteFormatter.FormatBytes(stats.AllTimeTotal)}";

        ActiveAppsCount = stats.ActiveAppsCount;
        ActiveConnectionsCount = stats.ActiveConnectionsCount;
        BlockedAppsCount = stats.BlockedAppsCount;
        UnreadAlertsCount = stats.UnreadAlertsCount;
        ActiveQuotasCount = stats.ActiveQuotasCount;
        ThrottledAppsCount = stats.ThrottledAppsCount;
        IsLockdownActive = stats.IsLockdownActive;
        LockdownActionText = IsLockdownActive ? "Disable Panic Lockdown" : "Enable Panic Lockdown";
        MonitoringMode = stats.MonitoringMode;

        var nic = _trackerEngine.GetPrimaryInterface();
        InterfaceName = nic.Name;
        InterfaceDescription = nic.Description;
        InterfaceIpv4 = nic.IPv4Address;
        InterfaceLinkSpeed = ByteFormatter.FormatLinkSpeed(nic.SpeedBitsPerSecond);

        if (!IsPaused)
        {
            GraphMaxPoints = (int)SelectedLiveWindow;
            LiveSamples = _trackerEngine.GetLiveSamples(SelectedLiveWindow);
        }

        var sessionApps = _trackerEngine.GetSessionAppUsage();
        var sorted = TrafficTrackerEngine.SortApps(sessionApps.ToList(), AppSortField.TotalBytes, descending: true)
            .Take(6)
            .Select(a => AppRowViewModel.FromSummary(a, _iconCache, SpeedUnit))
            .ToList();

        TopConsumers = new ObservableCollection<AppRowViewModel>(sorted);
        HasTopConsumers = TopConsumers.Count > 0;
    }
}
