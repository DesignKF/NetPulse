using CommunityToolkit.Mvvm.ComponentModel;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Windows.System;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace NetPulse.App.Services;

public sealed partial class AppUpdateCoordinator : ObservableObject
{
    private readonly IUpdateService _updateService;
    private readonly IUpdateApplier _updateApplier;
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISnackbarService _snackbarService;

    [ObservableProperty]
    private string _currentVersion;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _showUpdateBanner;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _statusText = "Ready to check for updates";

    [ObservableProperty]
    private string _latestVersionText = string.Empty;

    [ObservableProperty]
    private string _releaseNotes = string.Empty;

    [ObservableProperty]
    private string _bannerTitle = string.Empty;

    [ObservableProperty]
    private string _bannerMessage = string.Empty;

    [ObservableProperty]
    private UpdateCheckResult? _latestResult;

    public event Action? RequestAppExit;

    public AppUpdateCoordinator(
        IUpdateService updateService,
        IUpdateApplier updateApplier,
        TrafficTrackerEngine trackerEngine,
        ISnackbarService snackbarService)
    {
        _updateService = updateService;
        _updateApplier = updateApplier;
        _trackerEngine = trackerEngine;
        _snackbarService = snackbarService;
        _currentVersion = $"v{updateService.CurrentVersion}";
    }

    public async Task CheckForUpdatesAsync(bool silent = false)
    {
        if (IsChecking || IsDownloading)
        {
            return;
        }

        IsChecking = true;
        StatusText = "Checking GitHub Releases...";

        try
        {
            var result = await _updateService.CheckForUpdatesAsync();
            LatestResult = result;

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                IsUpdateAvailable = false;
                StatusText = $"Check failed: {result.ErrorMessage}";
                if (!silent)
                {
                    _snackbarService.Show(
                        "Update Check Failed",
                        result.ErrorMessage,
                        ControlAppearance.Caution,
                        new SymbolIcon(SymbolRegular.Warning24),
                        TimeSpan.FromSeconds(4));
                }
                return;
            }

            if (result.IsUpdateAvailable)
            {
                IsUpdateAvailable = true;
                ShowUpdateBanner = true;
                LatestVersionText = $"v{result.LatestVersion}";
                ReleaseNotes = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                    ? "New release available on GitHub."
                    : result.ReleaseNotes.Trim();

                var sizePart = result.AssetSizeBytes > 0
                    ? $" ({ByteFormatter.FormatBytes(result.AssetSizeBytes)})"
                    : string.Empty;
                var actionHint = result.AssetKind == UpdateAssetKind.InstallerExecutable
                    ? $"download{sizePart}, verify SHA-256, run silent setup, and relaunch automatically."
                    : $"download{sizePart}, verify SHA-256, swap the portable executable, and relaunch automatically.";
                StatusText = $"Update v{result.LatestVersion} available{sizePart}";
                BannerTitle = $"NetPulse v{result.LatestVersion} Is Available";
                BannerMessage = $"You are running v{result.CurrentVersion}. Click Update & Restart Now to {actionHint}";

                await _trackerEngine.RecordExternalAlertAsync(new AlertEvent
                {
                    Category = AlertCategory.UpdateAvailable,
                    Severity = AlertSeverity.Info,
                    Title = $"NetPulse v{result.LatestVersion} Available",
                    Message = $"Release {result.ReleaseName} is ready for automatic update."
                });
            }
            else
            {
                IsUpdateAvailable = false;
                ShowUpdateBanner = false;
                LatestVersionText = $"v{result.LatestVersion}";
                ReleaseNotes = result.ReleaseNotes;
                StatusText = $"Up to date (v{result.CurrentVersion})";

                if (!silent)
                {
                    _snackbarService.Show(
                        "NetPulse Is Up to Date",
                        $"Running latest version v{result.CurrentVersion}.",
                        ControlAppearance.Success,
                        new SymbolIcon(SymbolRegular.CheckmarkCircle24),
                        TimeSpan.FromSeconds(3));
                }
            }
        }
        finally
        {
            IsChecking = false;
        }
    }

    public async Task DownloadAndApplyUpdateAsync()
    {
        if (IsDownloading || LatestResult is not { IsUpdateAvailable: true } update)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl))
        {
            _snackbarService.Show(
                "No Windows Executable Asset",
                "This GitHub release does not contain a downloadable Windows .exe asset yet.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(4));
            return;
        }

        IsDownloading = true;
        DownloadProgressPercent = 0;

        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                DownloadProgressPercent = p.ProgressPercent;
                StatusText = p.StatusText;
                BannerMessage = p.StatusText;
            });

            var downloadedPath = await _updateService.DownloadUpdateAsync(update, progress);

            StatusText = "Flushing telemetry and restarting NetPulse...";
            await _trackerEngine.StopAsync();

            if (_updateApplier.ApplyUpdateAndRestart(downloadedPath, ElevationHelper.IsAdministrator(), out var err, update.AssetKind))
            {
                RequestAppExit?.Invoke();
            }
            else
            {
                await _trackerEngine.StartAsync();
                StatusText = $"Install failed: {err ?? "Unknown error"}";
                _snackbarService.Show(
                    "Update Install Failed",
                    err ?? "Unable to apply downloaded update.",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.DismissCircle24),
                    TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Update failed: {ex.Message}";
            _snackbarService.Show(
                "Update Failed",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            IsDownloading = false;
        }
    }

    public void DismissBanner()
    {
        ShowUpdateBanner = false;
    }
}
