using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.App.Services;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class AlertsViewModel : ObservableObject, INavigationAware
{
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly AppIconCache _iconCache;
    private readonly ISnackbarService _snackbarService;
    private readonly List<string> _lastTargetExePaths = [];

    private bool _isActivePage;
    private bool _isRefreshing;
    private int _ticksSinceRefresh;

    [ObservableProperty]
    private ObservableCollection<PendingPromptRowViewModel> _pendingPrompts = [];

    [ObservableProperty]
    private bool _hasPendingPrompts;

    [ObservableProperty]
    private ObservableCollection<QuotaRowViewModel> _quotas = [];

    [ObservableProperty]
    private bool _hasQuotas;

    [ObservableProperty]
    private ObservableCollection<AlertRowViewModel> _alerts = [];

    [ObservableProperty]
    private bool _hasAlerts;

    [ObservableProperty]
    private ObservableCollection<QuotaTargetOption> _quotaTargets = [];

    [ObservableProperty]
    private QuotaTargetOption? _selectedQuotaTarget;

    [ObservableProperty]
    private QuotaPeriod _newQuotaPeriod = QuotaPeriod.Daily;

    [ObservableProperty]
    private string _newQuotaLimitValue = "5";

    [ObservableProperty]
    private string _newQuotaUnit = "GB";

    [ObservableProperty]
    private int _newQuotaWarnPercent = 80;

    [ObservableProperty]
    private QuotaExceedActionOption _selectedExceedActionOption;

    public IReadOnlyList<QuotaPeriodOption> QuotaPeriodOptions { get; } =
    [
        new(QuotaPeriod.Daily, "Daily"),
        new(QuotaPeriod.Weekly, "Weekly"),
        new(QuotaPeriod.Monthly, "Monthly")
    ];

    public IReadOnlyList<string> QuotaUnitOptions { get; } = ["MB", "GB"];

    public IReadOnlyList<QuotaExceedActionOption> QuotaExceedActionOptions { get; } =
    [
        new("alert", "Alert Only", QuotaExceedAction.AlertOnly, 0),
        new("throttle256k", "Auto-Throttle (256 KB/s)", QuotaExceedAction.AutoThrottle, 256 * 1024L),
        new("throttle1m", "Auto-Throttle (1 MB/s)", QuotaExceedAction.AutoThrottle, 1024 * 1024L),
        new("block", "Auto-Block App", QuotaExceedAction.AutoBlock, 0)
    ];

    public AlertsViewModel(
        TrafficTrackerEngine trackerEngine,
        AppIconCache iconCache,
        ISnackbarService snackbarService)
    {
        _trackerEngine = trackerEngine;
        _iconCache = iconCache;
        _snackbarService = snackbarService;

        QuotaTargets = [new QuotaTargetOption(string.Empty, "Global (All System Traffic)")];
        SelectedQuotaTarget = QuotaTargets[0];
        _selectedExceedActionOption = QuotaExceedActionOptions[3]; // Auto-Block App default

        _trackerEngine.TickUpdated += OnEngineTickUpdated;
        _trackerEngine.AlertRaised += OnEngineAlertRaised;
        _trackerEngine.PendingPromptAdded += OnEnginePendingPromptAdded;
    }

    public async Task OnNavigatedToAsync()
    {
        _isActivePage = true;
        _ticksSinceRefresh = 0;
        await _trackerEngine.EvaluateQuotasAsync();
        await RefreshAllAsync();
    }

    public Task OnNavigatedFromAsync()
    {
        _isActivePage = false;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _ticksSinceRefresh = 0;
        await _trackerEngine.EvaluateQuotasAsync();
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task AddQuotaAsync()
    {
        if (!double.TryParse(NewQuotaLimitValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericLimit) ||
            numericLimit <= 0)
        {
            _snackbarService.Show(
                "Invalid Quota Limit",
                "Please enter a positive numeric limit (for example 500 MB or 5 GB).",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24),
                TimeSpan.FromSeconds(3));
            return;
        }

        long multiplier = string.Equals(NewQuotaUnit, "GB", StringComparison.OrdinalIgnoreCase)
            ? 1024L * 1024L * 1024L
            : 1024L * 1024L;
        long limitBytes = (long)(numericLimit * multiplier);

        var target = SelectedQuotaTarget ?? new QuotaTargetOption(string.Empty, "Global (All System Traffic)");
        bool isGlobal = string.IsNullOrWhiteSpace(target.ExePath);
        var chosenAction = isGlobal
            ? QuotaExceedAction.AlertOnly
            : SelectedExceedActionOption.Action;

        var quota = new DataQuota
        {
            ExePath = target.ExePath,
            DisplayName = target.DisplayName,
            Period = NewQuotaPeriod,
            LimitBytes = limitBytes,
            WarnPercent = Math.Clamp(NewQuotaWarnPercent, 10, 99),
            AutoBlockOnExceed = chosenAction == QuotaExceedAction.AutoBlock,
            ExceedAction = chosenAction,
            ThrottleBytesPerSecOnExceed = SelectedExceedActionOption.ThrottleBytesPerSec > 0
                ? SelectedExceedActionOption.ThrottleBytesPerSec
                : 256 * 1024L,
            IsEnabled = true,
            CreatedUtc = DateTime.UtcNow
        };

        await _trackerEngine.SaveQuotaAsync(quota);
        await RefreshAllAsync();

        _snackbarService.Show(
            "Quota Saved",
            $"{quota.Period} limit of {ByteFormatter.FormatBytes(quota.LimitBytes)} saved for {quota.DisplayName}.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ToggleQuotaEnabledAsync(QuotaRowViewModel? row)
    {
        if (row is null) return;
        var model = row.Source;
        model.IsEnabled = !model.IsEnabled;
        await _trackerEngine.SaveQuotaAsync(model);
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task DeleteQuotaAsync(QuotaRowViewModel? row)
    {
        if (row is null) return;
        await _trackerEngine.DeleteQuotaAsync(row.Id);
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task AllowPromptAsync(PendingPromptRowViewModel? row)
    {
        if (row is null) return;
        await _trackerEngine.ResolvePendingPromptAsync(row.ExePath, TrustDecision.Allowed);
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task BlockPromptAsync(PendingPromptRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.ResolvePendingPromptAsync(row.ExePath, TrustDecision.Blocked);
            await RefreshAllAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show("Administrator Required", ex.Message, ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task TempBlockPromptAsync(PendingPromptRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _trackerEngine.ResolvePendingPromptAsync(row.ExePath, TrustDecision.Blocked, TimeSpan.FromHours(1));
            await RefreshAllAsync();
        }
        catch (UnauthorizedAccessException ex)
        {
            _snackbarService.Show("Administrator Required", ex.Message, ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
        }
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        await _trackerEngine.MarkAllAlertsReadAsync();
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task ClearAlertsAsync()
    {
        await _trackerEngine.ClearAlertsAsync();
        await RefreshAllAsync();
    }

    private void OnEngineTickUpdated(object? sender, EventArgs e)
    {
        if (!_isActivePage) return;
        if (++_ticksSinceRefresh < 5) return;
        _ticksSinceRefresh = 0;
        Application.Current?.Dispatcher.BeginInvoke(() => _ = RefreshAllAsync());
    }

    private void OnEngineAlertRaised(object? sender, AlertEvent e)
    {
        if (!_isActivePage) return;
        _ticksSinceRefresh = 0;
        Application.Current?.Dispatcher.BeginInvoke(() => _ = RefreshAllAsync());
    }

    private void OnEnginePendingPromptAdded(object? sender, PendingConnectPrompt e)
    {
        if (!_isActivePage) return;
        _ticksSinceRefresh = 0;
        Application.Current?.Dispatcher.BeginInvoke(() => _ = RefreshAllAsync());
    }

    private async Task RefreshAllAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        try
        {
            var apps = await _trackerEngine.GetAppUsageAsync(TimeRange.AllTime, AppSortField.TotalBytes, descending: true);
            var currentTargetExe = SelectedQuotaTarget?.ExePath ?? string.Empty;

            var targets = new List<QuotaTargetOption> { new(string.Empty, "Global (All System Traffic)") };
            foreach (var app in apps)
            {
                if (app.ExePath.StartsWith("System::", StringComparison.Ordinal) ||
                    app.ExePath.StartsWith("pid://", StringComparison.Ordinal) ||
                    app.ExePath.StartsWith("process://", StringComparison.Ordinal))
                {
                    continue;
                }
                targets.Add(new QuotaTargetOption(app.ExePath, app.DisplayName));
            }

            var targetPaths = targets.Select(t => t.ExePath).ToList();
            if (QuotaTargets.Count == 0 || !targetPaths.SequenceEqual(_lastTargetExePaths, StringComparer.OrdinalIgnoreCase))
            {
                _lastTargetExePaths.Clear();
                _lastTargetExePaths.AddRange(targetPaths);
                QuotaTargets = new ObservableCollection<QuotaTargetOption>(targets);
                SelectedQuotaTarget = targets.FirstOrDefault(t =>
                    string.Equals(t.ExePath, currentTargetExe, StringComparison.OrdinalIgnoreCase)) ?? targets[0];
            }

            var prompts = _trackerEngine.GetPendingPrompts()
                .Select(p => new PendingPromptRowViewModel
                {
                    ExePath = p.ExePath,
                    DisplayName = p.DisplayName,
                    RemoteInfo = p.RemoteInfo,
                    DetectedText = p.DetectedUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Icon = _iconCache.GetIcon(p.ExePath)
                })
                .ToList();
            PendingPrompts = new ObservableCollection<PendingPromptRowViewModel>(prompts);
            HasPendingPrompts = prompts.Count > 0;

            var quotaRows = _trackerEngine.GetQuotas()
                .Select(q => new QuotaRowViewModel
                {
                    Id = q.Id,
                    Source = q,
                    DisplayName = q.DisplayName,
                    ExePath = q.ExePath,
                    Icon = string.IsNullOrWhiteSpace(q.ExePath) ? _iconCache.GetDefaultIcon() : _iconCache.GetIcon(q.ExePath),
                    PeriodText = q.Period.ToString(),
                    ProgressValue = Math.Clamp(q.PercentUsed, 0, 100),
                    PercentText = $"{q.PercentUsed:0.#}%",
                    UsageSummaryText = $"{ByteFormatter.FormatBytes(q.CurrentBytes)} / {ByteFormatter.FormatBytes(q.LimitBytes)}",
                    AutoBlockText = q.IsGlobal
                        ? "Alert Only"
                        : q.EffectiveExceedAction switch
                        {
                            QuotaExceedAction.AutoBlock => "Auto-Block Enabled",
                            QuotaExceedAction.AutoThrottle => $"Auto-Throttle ({ByteFormatter.FormatSpeed(q.ThrottleBytesPerSecOnExceed)})",
                            _ => "Alert Only"
                        },
                    IsEnabled = q.IsEnabled,
                    Status = q.Status
                })
                .ToList();
            Quotas = new ObservableCollection<QuotaRowViewModel>(quotaRows);
            HasQuotas = quotaRows.Count > 0;

            var alertRows = (await _trackerEngine.GetAlertsAsync(150))
                .Select(a => new AlertRowViewModel
                {
                    Title = a.Title,
                    Message = a.Message,
                    TimestampText = a.TimestampUtc.ToLocalTime().ToString("MMM dd HH:mm:ss", CultureInfo.InvariantCulture),
                    Severity = a.Severity,
                    IsRead = a.IsRead
                })
                .ToList();
            Alerts = new ObservableCollection<AlertRowViewModel>(alertRows);
            HasAlerts = alertRows.Count > 0;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    public sealed record QuotaTargetOption(string ExePath, string DisplayName);
    public sealed record QuotaPeriodOption(QuotaPeriod Value, string Label);
    public sealed record QuotaExceedActionOption(string Id, string Label, QuotaExceedAction Action, long ThrottleBytesPerSec);
}

public sealed class PendingPromptRowViewModel
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string RemoteInfo { get; init; } = string.Empty;
    public string DetectedText { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
}

public sealed class QuotaRowViewModel
{
    public long Id { get; init; }
    public DataQuota Source { get; init; } = new();
    public string DisplayName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string PeriodText { get; init; } = string.Empty;
    public double ProgressValue { get; init; }
    public string PercentText { get; init; } = "0%";
    public string UsageSummaryText { get; init; } = string.Empty;
    public string AutoBlockText { get; init; } = string.Empty;
    public bool IsEnabled { get; init; }
    public QuotaStatus Status { get; init; }
    public bool IsWarning => Status == QuotaStatus.Warning;
    public bool IsExceeded => Status == QuotaStatus.Exceeded;
}

public sealed class AlertRowViewModel
{
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string TimestampText { get; init; } = string.Empty;
    public AlertSeverity Severity { get; init; }
    public bool IsRead { get; init; }
    public bool IsWarning => Severity == AlertSeverity.Warning;
    public bool IsCritical => Severity == AlertSeverity.Critical;
}
