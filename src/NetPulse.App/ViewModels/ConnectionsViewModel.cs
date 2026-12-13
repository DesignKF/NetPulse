using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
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

public sealed partial class ConnectionsViewModel : ObservableObject, INavigationAware
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly AppIconCache _iconCache;
    private readonly NetworkToolsViewModel _networkToolsViewModel;
    private readonly INavigationService _navigationService;
    private readonly IContentDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;

    private bool _isActivePage;

    [ObservableProperty]
    private ObservableCollection<ConnectionRowViewModel> _connections = [];

    [ObservableProperty]
    private ObservableCollection<ConnectionHistoryRowViewModel> _historyEntries = [];

    [ObservableProperty]
    private bool _showHistoryView;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedProtocol = "All";

    [ObservableProperty]
    private string _selectedState = "All";

    [ObservableProperty]
    private string _selectedZone = "All Zones";

    [ObservableProperty]
    private bool _resolveHostnames = true;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private int _visibleCount;

    [ObservableProperty]
    private int _totalSocketsCount;

    [ObservableProperty]
    private int _historyCount;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _isHistoryEmpty;

    public IReadOnlyList<string> ProtocolOptions { get; } = ["All", "TCP", "UDP"];
    public IReadOnlyList<string> StateOptions { get; } = ["All", "ESTABLISHED", "LISTEN", "TIME_WAIT", "CLOSE_WAIT", "Active"];
    public IReadOnlyList<string> ZoneOptions { get; } = ["All Zones", "Internet", "Local LAN", "Loopback"];

    public ConnectionsViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        AppIconCache iconCache,
        NetworkToolsViewModel networkToolsViewModel,
        INavigationService navigationService,
        IContentDialogService dialogService,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _iconCache = iconCache;
        _networkToolsViewModel = networkToolsViewModel;
        _navigationService = navigationService;
        _dialogService = dialogService;
        _snackbarService = snackbarService;

        ResolveHostnames = _settingsService.Load().ResolveHostnames;
        _trackerEngine.TickUpdated += OnEngineTickUpdated;
    }

    public async Task OnNavigatedToAsync()
    {
        _isActivePage = true;
        ResolveHostnames = _settingsService.Load().ResolveHostnames;
        RefreshConnections();
        if (ShowHistoryView)
        {
            await RefreshHistoryAsync();
        }
    }

    public Task OnNavigatedFromAsync()
    {
        _isActivePage = false;
        return Task.CompletedTask;
    }

    public void FilterByApp(string processOrAppName)
    {
        SearchText = processOrAppName;
        RefreshConnections();
        if (ShowHistoryView)
        {
            _ = RefreshHistoryAsync();
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        RefreshConnections();
        if (ShowHistoryView) _ = RefreshHistoryAsync();
    }

    partial void OnSelectedProtocolChanged(string value)
    {
        RefreshConnections();
        if (ShowHistoryView) _ = RefreshHistoryAsync();
    }

    partial void OnSelectedStateChanged(string value) => RefreshConnections();

    partial void OnSelectedZoneChanged(string value)
    {
        RefreshConnections();
        if (ShowHistoryView) _ = RefreshHistoryAsync();
    }

    partial void OnResolveHostnamesChanged(bool value)
    {
        var settings = _settingsService.Load();
        if (settings.ResolveHostnames != value)
        {
            settings.ResolveHostnames = value;
            _settingsService.Save(settings);
        }
        RefreshConnections();
    }

    [RelayCommand]
    private void SelectLiveTab()
    {
        ShowHistoryView = false;
        RefreshConnections(force: true);
    }

    [RelayCommand]
    private async Task SelectHistoryTabAsync()
    {
        ShowHistoryView = true;
        await RefreshHistoryAsync();
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (!IsPaused)
        {
            RefreshConnections();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (ShowHistoryView)
        {
            await RefreshHistoryAsync();
        }
        else
        {
            RefreshConnections(force: true);
        }
    }

    [RelayCommand]
    private void CopyRemote(ConnectionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(row.RemoteEndpoint);
            _snackbarService.Show(
                "Copied Remote Endpoint",
                row.RemoteEndpoint,
                ControlAppearance.Info,
                new SymbolIcon(SymbolRegular.Copy24),
                TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore clipboard lock errors.
        }
    }

    [RelayCommand]
    private void InspectHost(ConnectionRowViewModel? row)
    {
        if (row is null) return;
        var target = !string.IsNullOrWhiteSpace(row.RemoteAddress) && row.RemoteAddress != "*"
            ? row.RemoteAddress
            : row.RemoteHostDisplay;
        if (string.IsNullOrWhiteSpace(target) || target == "*")
        {
            return;
        }

        _networkToolsViewModel.InspectHostAndLookup(target);
        _navigationService.Navigate(typeof(NetworkToolsPage));
    }

    [RelayCommand]
    private void InspectHistoryHost(ConnectionHistoryRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.RemoteAddress)) return;
        _networkToolsViewModel.InspectHostAndLookup(row.RemoteAddress);
        _navigationService.Navigate(typeof(NetworkToolsPage));
    }

    [RelayCommand]
    private async Task BlockRemoteIpAsync(ConnectionRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.RemoteAddress) || row.RemoteAddress == "*")
        {
            _snackbarService.Show(
                "Cannot Block Endpoint",
                "Select a connection with a valid remote IP address.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(3));
            return;
        }

        try
        {
            await _trackerEngine.QuickBlockRemoteIpAsync(
                row.RemoteAddress,
                row.RemotePort > 0 ? row.RemotePort : null,
                row.ExePath,
                row.DisplayName);
            RefreshConnections(force: true);

            _snackbarService.Show(
                "Remote IP Blocked",
                $"Added firewall filter blocking {row.DisplayName} → {row.RemoteEndpoint}.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.ShieldLock24),
                TimeSpan.FromSeconds(4));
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
                "Filter Error",
                ex.Message,
                ControlAppearance.Danger,
                new SymbolIcon(SymbolRegular.DismissCircle24),
                TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task TerminateConnectionAsync(ConnectionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var (ok, msg) = await _trackerEngine.TryTerminateConnectionAsync(row.Source);
        RefreshConnections(force: true);

        _snackbarService.Show(
            ok ? "Connection Terminated" : "Unable to Terminate Socket",
            msg,
            ok ? ControlAppearance.Warning : ControlAppearance.Caution,
            new SymbolIcon(ok ? SymbolRegular.PlugDisconnected24 : SymbolRegular.Warning24),
            TimeSpan.FromSeconds(4));
    }

    [RelayCommand]
    private async Task ToggleBlockAppAsync(ConnectionRowViewModel? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.ExePath))
        {
            return;
        }

        try
        {
            bool shouldBlock = !row.IsBlocked;
            await _trackerEngine.SetAppBlockAsync(row.ExePath, row.DisplayName, shouldBlock, shouldBlock);
            RefreshConnections(force: true);

            _snackbarService.Show(
                shouldBlock ? "Application Blocked" : "Application Unblocked",
                $"{row.DisplayName} {(shouldBlock ? "blocked" : "unblocked")}.",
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

    [RelayCommand]
    private async Task ExportConnectionHistoryAsync()
    {
        var entries = await _trackerEngine.GetConnectionHistoryAsync(2000);
        var dialog = new SaveFileDialog
        {
            Title = "Export Connection History to CSV",
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"netpulse-connections-{DateTime.Now:yyyyMMdd}.csv"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var csv = DataExporter.ExportConnectionHistoryToCsv(entries);
        await File.WriteAllTextAsync(dialog.FileName, csv);

        _snackbarService.Show(
            "Connection History Exported",
            $"Saved {entries.Count} connection records to {Path.GetFileName(dialog.FileName)}.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ClearConnectionHistoryAsync()
    {
        var confirm = new ContentDialog
        {
            Title = "Clear Connection History Log?",
            Content = "This permanently deletes recorded remote endpoint connection history while preserving per-app traffic totals and firewall rules.",
            PrimaryButtonText = "Clear Log",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        var result = await _dialogService.ShowAsync(confirm, CancellationToken.None);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        await _trackerEngine.ClearConnectionHistoryAsync();
        await RefreshHistoryAsync();

        _snackbarService.Show(
            "Connection History Cleared",
            "Recorded remote host history has been reset.",
            ControlAppearance.Info,
            new SymbolIcon(SymbolRegular.Delete24),
            TimeSpan.FromSeconds(3));
    }

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        if (!_isActivePage || ShowHistoryView || IsPaused)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() => RefreshConnections());
    }

    private async Task RefreshHistoryAsync()
    {
        var entries = await _trackerEngine.GetConnectionHistoryAsync(500);
        IEnumerable<ConnectionHistoryEntry> query = entries;

        if (SelectedProtocol == "TCP")
        {
            query = query.Where(c => c.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase));
        }
        else if (SelectedProtocol == "UDP")
        {
            query = query.Where(c => c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedZone, "All Zones", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(c => string.Equals(c.ZoneLabel, SelectedZone, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            query = query.Where(c =>
                c.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteAddress.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteHostname.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemotePort.ToString(CultureInfo.InvariantCulture).Contains(term, StringComparison.Ordinal));
        }

        var rows = query.Select(c => new ConnectionHistoryRowViewModel
        {
            DisplayName = c.DisplayName,
            ExePath = c.ExePath,
            Icon = _iconCache.GetIcon(c.ExePath),
            Protocol = c.Protocol,
            RemoteAddress = c.RemoteAddress,
            RemoteEndpoint = c.RemoteEndpoint,
            RemoteHostDisplay = c.RemoteHostDisplay,
            ZoneLabel = c.ZoneLabel,
            IsInternetZone = c.Zone == NetworkZone.Internet,
            HitCount = c.HitCount,
            LastSeenText = c.LastSeenUtc.ToLocalTime().ToString("MMM dd HH:mm:ss", CultureInfo.InvariantCulture)
        }).ToList();

        HistoryEntries = new ObservableCollection<ConnectionHistoryRowViewModel>(rows);
        HistoryCount = rows.Count;
        IsHistoryEmpty = rows.Count == 0;
    }

    private void RefreshConnections(bool force = false)
    {
        if (IsPaused && !force)
        {
            return;
        }

        var all = _trackerEngine.GetActiveConnections();
        TotalSocketsCount = all.Count;

        IEnumerable<ActiveConnection> query = all;

        if (SelectedProtocol == "TCP")
        {
            query = query.Where(c => c.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase));
        }
        else if (SelectedProtocol == "UDP")
        {
            query = query.Where(c => c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedState, "All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(c => string.Equals(c.State, SelectedState, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedZone, "All Zones", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(c => string.Equals(c.ZoneLabel, SelectedZone, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            query = query.Where(c =>
                c.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteAddress.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteHostname.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.LocalEndpoint.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemotePort.ToString(CultureInfo.InvariantCulture).Contains(term, StringComparison.Ordinal));
        }

        var rows = query
            .OrderByDescending(c => string.Equals(c.State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.RemoteAddress, StringComparer.OrdinalIgnoreCase)
            .Select(c => ConnectionRowViewModel.FromModel(c, _iconCache))
            .ToList();

        Connections = new ObservableCollection<ConnectionRowViewModel>(rows);
        VisibleCount = rows.Count;
        IsEmpty = rows.Count == 0;
    }
}

public sealed class ConnectionHistoryRowViewModel
{
    public string DisplayName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Protocol { get; init; } = string.Empty;
    public string RemoteAddress { get; init; } = string.Empty;
    public string RemoteEndpoint { get; init; } = string.Empty;
    public string RemoteHostDisplay { get; init; } = string.Empty;
    public string ZoneLabel { get; init; } = "Any";
    public bool IsInternetZone { get; init; }
    public long HitCount { get; init; }
    public string LastSeenText { get; init; } = string.Empty;
}
