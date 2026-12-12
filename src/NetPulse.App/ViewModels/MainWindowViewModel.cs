using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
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
    private ObservableCollection<object> _navigationItems = [];

    [ObservableProperty]
    private ObservableCollection<object> _navigationFooter = [];

    [ObservableProperty]
    private ObservableCollection<System.Windows.Controls.MenuItem> _trayMenuItems = [];

    public MainWindowViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        INavigationService navigationService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _navigationService = navigationService;
        _snackbarService = snackbarService;

        InitializeNavigation();
        UpdateBannerVisibility();

        _trackerEngine.TickUpdated += OnEngineTickUpdated;
        RefreshStatus();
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
                Content = "History",
                Icon = new SymbolIcon { Symbol = SymbolRegular.History24 },
                TargetPageType = typeof(HistoryPage)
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
            CreateTrayItem("Firewall Rules", (_, _) =>
            {
                RequestRestore?.Invoke();
                _navigationService.Navigate(typeof(FirewallPage));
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
            "Showing simulated Windows apps, live traffic curves, and firewall blocking.",
            ControlAppearance.Info,
            new SymbolIcon(SymbolRegular.Sparkle24),
            TimeSpan.FromSeconds(4));
    }

    [RelayCommand]
    private void DismissElevationBanner()
    {
        ShowElevationBanner = false;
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

    private void RefreshStatus()
    {
        var stats = _trackerEngine.GetOverallStatistics();
        var unit = _settingsService.Load().SpeedUnit;

        LiveDownloadText = ByteFormatter.FormatSpeed(stats.LiveDownloadBps, unit);
        LiveUploadText = ByteFormatter.FormatSpeed(stats.LiveUploadBps, unit);
        MonitoringModeText = stats.MonitoringMode;
        IsDemoMode = _trackerEngine.IsDemoMode;
        TrayTooltip = $"NetPulse ({stats.MonitoringMode})\n↓ {LiveDownloadText}  ↑ {LiveUploadText}";
    }

    private static System.Windows.Controls.MenuItem CreateTrayItem(string header, RoutedEventHandler onClick)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += onClick;
        return item;
    }
}
