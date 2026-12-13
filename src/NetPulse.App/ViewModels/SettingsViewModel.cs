using System.Diagnostics;
using System.IO;
using System.Reflection;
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

public sealed partial class SettingsViewModel : ObservableObject, INavigationAware
{
    private readonly ISettingsService _settingsService;
    private readonly ITrafficRepository _repository;
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly IStartupManager _startupManager;
    private readonly ThemeManagerService _themeManager;
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly IContentDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;
    private readonly AppPaths _appPaths;

    private bool _suppressSave;

    public AppUpdateCoordinator UpdateCoordinator { get; }

    [ObservableProperty]
    private AppThemePreference _selectedTheme = AppThemePreference.Dark;

    [ObservableProperty]
    private SpeedDisplayUnit _selectedSpeedUnit = SpeedDisplayUnit.BytesPerSecond;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _startMinimized;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _enableAnimations = true;

    [ObservableProperty]
    private bool _excludeLoopbackTraffic = true;

    [ObservableProperty]
    private bool _resolveHostnames = true;

    [ObservableProperty]
    private bool _askToConnectEnabled;

    [ObservableProperty]
    private bool _askToConnectBlockUntilApproved;

    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    [ObservableProperty]
    private bool _demoMode;

    [ObservableProperty]
    private int _retentionDays = 365;

    [ObservableProperty]
    private string _databasePath = string.Empty;

    [ObservableProperty]
    private string _databaseSizeText = "0 B";

    [ObservableProperty]
    private string _editionBadgeText = "Installed Edition";

    [ObservableProperty]
    private string _appVersionText = "NetPulse v1.3.0";

    public IReadOnlyList<ThemeOption> ThemeOptions { get; } =
    [
        new(AppThemePreference.System, "Follow Windows 11"),
        new(AppThemePreference.Dark, "Dark"),
        new(AppThemePreference.Light, "Light")
    ];

    public IReadOnlyList<SpeedUnitOption> SpeedUnitOptions { get; } =
    [
        new(SpeedDisplayUnit.BytesPerSecond, "Bytes / sec (KB/s, MB/s)"),
        new(SpeedDisplayUnit.BitsPerSecond, "Bits / sec (Kbps, Mbps)")
    ];

    public IReadOnlyList<RetentionOption> RetentionOptions { get; } =
    [
        new(90, "90 Days"),
        new(365, "1 Year (365 Days)"),
        new(730, "2 Years (730 Days)"),
        new(0, "Unlimited (Keep Forever)")
    ];

    public SettingsViewModel(
        ISettingsService settingsService,
        ITrafficRepository repository,
        TrafficTrackerEngine trackerEngine,
        IStartupManager startupManager,
        ThemeManagerService themeManager,
        MainWindowViewModel mainWindowViewModel,
        AppUpdateCoordinator updateCoordinator,
        IContentDialogService dialogService,
        ISnackbarService snackbarService,
        AppPaths appPaths)
    {
        _settingsService = settingsService;
        _repository = repository;
        _trackerEngine = trackerEngine;
        _startupManager = startupManager;
        _themeManager = themeManager;
        _mainWindowViewModel = mainWindowViewModel;
        UpdateCoordinator = updateCoordinator;
        _dialogService = dialogService;
        _snackbarService = snackbarService;
        _appPaths = appPaths;

        EditionBadgeText = appPaths.ModeLabel;

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        AppVersionText = version is not null
            ? $"NetPulse v{version.Major}.{version.Minor}.{version.Build} ({appPaths.ModeLabel} • .NET 8)"
            : $"NetPulse v1.3.0 ({appPaths.ModeLabel})";

        LoadFromSettings();
    }

    public Task OnNavigatedToAsync()
    {
        LoadFromSettings();
        return Task.CompletedTask;
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        if (_suppressSave) return;
        _themeManager.ApplyTheme(value);
        SaveCurrentSettings();
    }

    partial void OnSelectedSpeedUnitChanged(SpeedDisplayUnit value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
    }

    partial void OnEnableAnimationsChanged(bool value)
    {
        if (_suppressSave) return;
        FluentMotion.IsEnabled = value;
        SaveCurrentSettings();
    }

    partial void OnExcludeLoopbackTrafficChanged(bool value)
    {
        if (_suppressSave) return;
        _trackerEngine.SetExcludeLoopback(value);
        SaveCurrentSettings();
    }

    partial void OnResolveHostnamesChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
    }

    partial void OnAskToConnectEnabledChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
        _ = _trackerEngine.SetAskToConnectAsync(value, AskToConnectBlockUntilApproved);
    }

    partial void OnAskToConnectBlockUntilApprovedChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
        _ = _trackerEngine.SetAskToConnectAsync(AskToConnectEnabled, value);
    }

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
    }

    partial void OnDemoModeChanged(bool value)
    {
        if (_suppressSave) return;
        _trackerEngine.SetDemoMode(value);
        _mainWindowViewModel.UpdateBannerVisibility();
        SaveCurrentSettings();
    }

    partial void OnRetentionDaysChanged(int value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();
        _ = _repository.PruneOldDataAsync(value);
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_suppressSave) return;
        try
        {
            var exePath = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _startupManager.SetEnabled(value, exePath, StartMinimized ? "--minimized" : null);
            }
            SaveCurrentSettings();
        }
        catch (Exception ex)
        {
            _snackbarService.Show(
                "Startup Setting Failed",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    partial void OnStartMinimizedChanged(bool value)
    {
        if (_suppressSave) return;
        SaveCurrentSettings();

        if (!StartWithWindows)
        {
            return;
        }

        try
        {
            var exePath = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _startupManager.SetEnabled(true, exePath, value ? "--minimized" : null);
            }
        }
        catch (Exception ex)
        {
            _snackbarService.Show(
                "Startup Argument Update Failed",
                ex.Message,
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_appPaths.DataDirectory))
            {
                Directory.CreateDirectory(_appPaths.DataDirectory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = _appPaths.DataDirectory,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            _snackbarService.Show(
                "Unable to Open Data Folder",
                ex.Message,
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        await UpdateCoordinator.CheckForUpdatesAsync(silent: false);
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        await UpdateCoordinator.DownloadAndApplyUpdateAsync();
    }

    [RelayCommand]
    private async Task ExportAllHistoryAsync()
    {
        await _trackerEngine.FlushPendingAsync();
        var apps = await _repository.GetAppUsageAsync(null, null);

        var dialog = new SaveFileDialog
        {
            Title = "Export All-Time Usage Backup",
            Filter = "JSON files (*.json)|*.json|CSV files (*.csv)|*.csv",
            FileName = $"netpulse-alltime-{DateTime.Now:yyyyMMdd}.json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string content = dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            ? DataExporter.ExportAppsToCsv(apps)
            : DataExporter.ExportAppsToJson(apps);

        await File.WriteAllTextAsync(dialog.FileName, content);

        _snackbarService.Show(
            "Export Complete",
            $"Exported {apps.Count} tracked applications.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "Clear All Traffic History?",
            Content = "This permanently deletes all recorded bandwidth history from your local SQLite database. Firewall block rules will be preserved.",
            PrimaryButtonText = "Clear History",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        var result = await _dialogService.ShowAsync(dialog, CancellationToken.None);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        await _trackerEngine.ClearHistoryAsync();
        DatabaseSizeText = ByteFormatter.FormatBytes(_repository.GetDatabaseSizeBytes());

        _snackbarService.Show(
            "History Cleared",
            "All recorded network usage history has been reset.",
            ControlAppearance.Info,
            new SymbolIcon(SymbolRegular.Delete24),
            TimeSpan.FromSeconds(3));
    }

    private void LoadFromSettings()
    {
        _suppressSave = true;
        try
        {
            var s = _settingsService.Load();
            SelectedTheme = s.Theme;
            SelectedSpeedUnit = s.SpeedUnit;
            StartWithWindows = _startupManager.IsEnabled();
            StartMinimized = s.StartMinimized;
            MinimizeToTray = s.MinimizeToTray;
            EnableAnimations = s.EnableAnimations;
            FluentMotion.IsEnabled = s.EnableAnimations;
            ExcludeLoopbackTraffic = s.ExcludeLoopbackTraffic;
            ResolveHostnames = s.ResolveHostnames;
            AskToConnectEnabled = s.AskToConnectEnabled;
            AskToConnectBlockUntilApproved = s.AskToConnectBlockUntilApproved;
            AutoCheckUpdates = s.AutoCheckUpdates;
            DemoMode = _trackerEngine.IsDemoMode;
            RetentionDays = s.RetentionDays;
            DatabasePath = _repository.DatabasePath;
            DatabaseSizeText = ByteFormatter.FormatBytes(_repository.GetDatabaseSizeBytes());
        }
        finally
        {
            _suppressSave = false;
        }
    }

    private void SaveCurrentSettings()
    {
        var current = _settingsService.Load();
        current.Theme = SelectedTheme;
        current.SpeedUnit = SelectedSpeedUnit;
        current.StartWithWindows = StartWithWindows;
        current.StartMinimized = StartMinimized;
        current.MinimizeToTray = MinimizeToTray;
        current.EnableAnimations = EnableAnimations;
        current.ExcludeLoopbackTraffic = ExcludeLoopbackTraffic;
        current.ResolveHostnames = ResolveHostnames;
        current.AskToConnectEnabled = AskToConnectEnabled;
        current.AskToConnectBlockUntilApproved = AskToConnectBlockUntilApproved;
        current.AutoCheckUpdates = AutoCheckUpdates;
        current.DemoMode = DemoMode;
        current.RetentionDays = RetentionDays;
        _settingsService.Save(current);
    }

    public sealed record ThemeOption(AppThemePreference Value, string Label);
    public sealed record SpeedUnitOption(SpeedDisplayUnit Value, string Label);
    public sealed record RetentionOption(int Days, string Label);
}
