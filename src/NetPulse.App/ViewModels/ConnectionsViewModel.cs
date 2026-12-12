using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.App.Services;
using NetPulse.Core.Interfaces;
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
    private readonly ISnackbarService _snackbarService;

    private bool _isActivePage;

    [ObservableProperty]
    private ObservableCollection<ConnectionRowViewModel> _connections = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedProtocol = "All";

    [ObservableProperty]
    private string _selectedState = "All";

    [ObservableProperty]
    private bool _resolveHostnames = true;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private int _visibleCount;

    [ObservableProperty]
    private int _totalSocketsCount;

    [ObservableProperty]
    private bool _isEmpty;

    public IReadOnlyList<string> ProtocolOptions { get; } = ["All", "TCP", "UDP"];
    public IReadOnlyList<string> StateOptions { get; } = ["All", "ESTABLISHED", "LISTEN", "TIME_WAIT", "CLOSE_WAIT", "Active"];

    public ConnectionsViewModel(
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        AppIconCache iconCache,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _iconCache = iconCache;
        _snackbarService = snackbarService;

        ResolveHostnames = _settingsService.Load().ResolveHostnames;
        _trackerEngine.TickUpdated += OnEngineTickUpdated;
    }

    public Task OnNavigatedToAsync()
    {
        _isActivePage = true;
        ResolveHostnames = _settingsService.Load().ResolveHostnames;
        RefreshConnections();
        return Task.CompletedTask;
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
    }

    partial void OnSearchTextChanged(string value) => RefreshConnections();
    partial void OnSelectedProtocolChanged(string value) => RefreshConnections();
    partial void OnSelectedStateChanged(string value) => RefreshConnections();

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
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (!IsPaused)
        {
            RefreshConnections();
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        RefreshConnections(force: true);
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

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        if (!_isActivePage || IsPaused)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() => RefreshConnections());
    }

    private void RefreshConnections(bool force = false)
    {
        if (IsPaused && !force)
        {
            return;
        }

        var all = _trackerEngine.GetActiveConnections();
        TotalSocketsCount = all.Count;

        IEnumerable<Core.Models.ActiveConnection> query = all;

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

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            query = query.Where(c =>
                c.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteAddress.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteHostname.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.LocalEndpoint.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.RemotePort.ToString().Contains(term, StringComparison.Ordinal));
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
