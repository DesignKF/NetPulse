using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.App.Services;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Windows.System;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly INavigationService _navigationService;
    private readonly ISnackbarService _snackbarService;

    public AppUpdateCoordinator UpdateCoordinator { get; }

    [ObservableProperty]
    private string _applicationTitle = "NetPulse";

    [ObservableProperty]
    private string _liveDownloadText = "0 B/s";

    [ObservableProperty]
    private string _liveUploadText = "0 B/s";

    [ObservableProperty]
    private string _monitoringModeText = "Live ETW";

    [ObservableProperty]
    private string _trayTooltip = "NetPulse — Network Monitor";

    [ObservableProperty]
    private bool _showElevationBanner;

    [ObservableProperty]
    private bool _isDemoMode;

    [ObservableProperty]
    private bool _isLockdownActive;

    [ObservableProperty]
    private string _lockdownButtonText = "Lockdown";

    [ObservableProperty]
    private bool _hasPendingPrompt;

    [ObservableProperty]
    private string _pendingPromptTitle = string.Empty;

    [ObservableProperty]
    private string _pendingPromptMessage = string.Empty;

    private PendingConnectPrompt? _activePrompt;

    [ObservableProperty]
    private ObservableCollection<object> _navigationItems = [];

    [ObservableProperty]
    private ObservableCollection<object> _navigationFooter = [];

    [ObservableProperty]
    private ObservableCollection<System.Windows.Controls.MenuItem> _trayMenuItems = [];

    public MainWindowViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        INavigationService navigationService,
        ISnackbarService snackbarService,
        AppUpdateCoordinator updateCoordinator,
        AppPaths appPaths)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _navigationService = navigationService;
        _snackbarService = snackbarService;
        UpdateCoordinator = updateCoordinator;

        if (appPaths.IsPortable)
        {
            ApplicationTitle = "NetPulse (Portable)";
            TrayTooltip = "NetPulse Portable — Network Monitor";
        }

        InitializeNavigation();
        UpdateBannerVisibility();

        _trackerEngine.TickUpdated += OnEngineTickUpdated;
        _trackerEngine.AlertRaised += OnEngineAlertRaised;
        _trackerEngine.PendingPromptAdded += OnPendingPromptAdded;
        UpdateCoordinator.RequestAppExit += () => Application.Current?.Dispatcher.Invoke(() => RequestExit?.Invoke());

        RefreshStatus();

        if (_settingsService.Load().AutoCheckUpdates)
        {
            _ = RunStartupUpdateCheckAsync();
        }
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(2500);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null)
            {
                await await dispatcher.InvokeAsync(() => UpdateCoordinator.CheckForUpdatesAsync(silent: true));
            }
        }
        catch
        {
            // Ignore transient startup check errors or shutdown races.
        }
    }

    private void InitializeNavigation()
    {
        NavigationItems =
        [
            new NavigationViewItem
            {
                Content = "Dashboard",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Home24 },
                TargetPageType = typeof(DashboardPage)
            },
            new NavigationViewItem
            {
                Content = "Applications",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Apps24 },
                TargetPageType = typeof(ApplicationsPage)
            },
            new NavigationViewItem
            {
                Content = "Firewall",
                Icon = new SymbolIcon { Symbol = SymbolRegular.ShieldLock24 },
                TargetPageType = typeof(FirewallPage)
            },
            new NavigationViewItem
            {
                Content = "Connections",
                Icon = new SymbolIcon { Symbol = SymbolRegular.PlugConnected24 },
                TargetPageType = typeof(ConnectionsPage)
            },
            new NavigationViewItem
            {
                Content = "Quotas & Alerts",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Alert24 },
                TargetPageType = typeof(AlertsPage)
            },
            new NavigationViewItem
            {
                Content = "History",
                Icon = new SymbolIcon { Symbol = SymbolRegular.History24 },
                TargetPageType = typeof(HistoryPage)
            },
            new NavigationViewItem
            {
                Content = "Network Tools",
                Icon = new SymbolIcon { Symbol = SymbolRegular.GlobeSearch24 },
                TargetPageType = typeof(NetworkToolsPage)
            }
        ];

        NavigationFooter =
        [
            new NavigationViewItem
            {
                Content = "Settings",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Settings24 },
                TargetPageType = typeof(SettingsPage)
            }
        ];

        TrayMenuItems =
        [
            CreateTrayItem("Open NetPulse", (_, _) => RequestRestore?.Invoke()),
            CreateTrayItem("Dashboard", (_, _) =>
            {
                RequestRestore?.Invoke();
                _navigationService.Navigate(typeof(DashboardPage));
            }),
            CreateTrayItem("Firewall & Filters", (_, _) =>
            {
                RequestRestore?.Invoke();
                _navigationService.Navigate(typeof(FirewallPage));
            }),
            CreateTrayItem("Network Tools", (_, _) =>
            {
                RequestRestore?.Invoke();
                _navigationService.Navigate(typeof(NetworkToolsPage));
            }),
            CreateTrayItem("Quotas & Alerts", (_, _) =>
            {
                RequestRestore?.Invoke();
                _navigationService.Navigate(typeof(AlertsPage));
            }),
            CreateTrayItem("Toggle Panic Lockdown", (_, _) => _ = ToggleLockdownAsync()),
            CreateTrayItem("Check for Updates", (_, _) =>
            {
                RequestRestore?.Invoke();
                _ = UpdateCoordinator.CheckForUpdatesAsync(silent: false);
            }),
            CreateTrayItem("Exit NetPulse", (_, _) => RequestExit?.Invoke())
        ];
    }

    public event Action? RequestRestore;
    public event Action? RequestExit;

    [RelayCommand]
    private void RestartAsAdmin()
    {
        if (ElevationHelper.RestartAsAdministrator())
        {
            RequestExit?.Invoke();
        }
        else
        {
            _snackbarService.Show(
                "Elevation Canceled",
                "Administrator elevation was canceled or unavailable.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private void EnableDemoMode()
    {
        var settings = _settingsService.Load();
        settings.DemoMode = true;
        _settingsService.Save(settings);
        _trackerEngine.SetDemoMode(true);
        UpdateBannerVisibility();
        RefreshStatus();

        _snackbarService.Show(
            "Demo Mode Active",
            "Showing simulated Windows apps, live traffic curves, quotas, throttling, and firewall blocking.",
            ControlAppearance.Info,
            new SymbolIcon(SymbolRegular.Sparkle24),
            TimeSpan.FromSeconds(4));
    }

    [RelayCommand]
    private void DismissElevationBanner()
    {
        ShowElevationBanner = false;
    }

    [RelayCommand]
    private async Task ToggleLockdownAsync()
    {
        try
        {
            bool target = !_trackerEngine.IsLockdownActive;
            await _trackerEngine.SetLockdownModeAsync(target);
            RefreshStatus();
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
                "Lockdown Failed",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task DisableLockdownAsync()
    {
        if (_trackerEngine.IsLockdownActive)
        {
            await ToggleLockdownAsync();
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        await UpdateCoordinator.DownloadAndApplyUpdateAsync();
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        UpdateCoordinator.DismissBanner();
    }

    [RelayCommand]
    private async Task AllowPendingPromptAsync()
    {
        if (_activePrompt is null) return;
        try
        {
            await _trackerEngine.ResolvePendingPromptAsync(_activePrompt.ExePath, TrustDecision.Allowed);
            RefreshPendingPrompt();
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show("Administrator Required", ex.Message, ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task BlockPendingPromptAsync()
    {
        if (_activePrompt is null) return;
        try
        {
            await _trackerEngine.ResolvePendingPromptAsync(_activePrompt.ExePath, TrustDecision.Blocked);
            RefreshPendingPrompt();
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show("Administrator Required", ex.Message, ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task TempBlockPendingPromptAsync()
    {
        if (_activePrompt is null) return;
        try
        {
            await _trackerEngine.ResolvePendingPromptAsync(
                _activePrompt.ExePath,
                TrustDecision.Blocked,
                TimeSpan.FromHours(1));
            RefreshPendingPrompt();
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show("Administrator Required", ex.Message, ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
        }
    }

    public void UpdateBannerVisibility()
    {
        IsDemoMode = _trackerEngine.IsDemoMode;
        ShowElevationBanner = !_trackerEngine.IsElevated && !_trackerEngine.IsDemoMode;
    }

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(RefreshStatus);
    }

    private void OnEngineAlertRaised(object? sender, AlertEvent alert)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var appearance = alert.Severity switch
            {
                AlertSeverity.Critical => ControlAppearance.Danger,
                AlertSeverity.Warning => ControlAppearance.Caution,
                _ => ControlAppearance.Info
            };

            var icon = alert.Severity switch
            {
                AlertSeverity.Critical => SymbolRegular.ShieldError24,
                AlertSeverity.Warning => SymbolRegular.AlertUrgent24,
                _ => SymbolRegular.Info24
            };

            _snackbarService.Show(alert.Title, alert.Message, appearance, new SymbolIcon(icon), TimeSpan.FromSeconds(4));
        });
    }

    private void OnPendingPromptAdded(object? sender, PendingConnectPrompt prompt)
    {
        Application.Current?.Dispatcher.BeginInvoke(RefreshPendingPrompt);
    }

    private void RefreshPendingPrompt()
    {
        var prompts = _trackerEngine.GetPendingPrompts();
        _activePrompt = prompts.FirstOrDefault();
        HasPendingPrompt = _activePrompt is not null;

        if (_activePrompt is not null)
        {
            var more = prompts.Count > 1 ? $" (+{prompts.Count - 1} more in Quotas & Alerts)" : string.Empty;
            PendingPromptTitle = $"Ask-to-Connect: {_activePrompt.DisplayName}{more}";
            PendingPromptMessage = $"{_activePrompt.ExePath} • {_activePrompt.RemoteInfo}";
        }
    }

    private void RefreshStatus()
    {
        var stats = _trackerEngine.GetOverallStatistics();
        var unit = _settingsService.Load().SpeedUnit;

        LiveDownloadText = ByteFormatter.FormatSpeed(stats.LiveDownloadBps, unit);
        LiveUploadText = ByteFormatter.FormatSpeed(stats.LiveUploadBps, unit);
        MonitoringModeText = stats.MonitoringMode;
        IsDemoMode = _trackerEngine.IsDemoMode;
        IsLockdownActive = stats.IsLockdownActive;
        LockdownButtonText = IsLockdownActive ? "Lockdown ON" : "Lockdown";
        TrayTooltip = $"NetPulse ({stats.MonitoringMode})\n↓ {LiveDownloadText}  ↑ {LiveUploadText}" +
                      (IsLockdownActive ? "\n[PANIC LOCKDOWN ACTIVE]" : string.Empty);

        RefreshPendingPrompt();
    }

    private static System.Windows.Controls.MenuItem CreateTrayItem(string header, RoutedEventHandler onClick)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += onClick;
        return item;
    }
}
