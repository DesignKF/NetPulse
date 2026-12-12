using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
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

public sealed partial class HistoryViewModel : ObservableObject, INavigationAware
{
    private readonly ITrafficRepository _repository;
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISettingsService _settingsService;
    private readonly AppIconCache _iconCache;
    private readonly ISnackbarService _snackbarService;

    private bool _isLoading;

    [ObservableProperty]
    private TimeRange _selectedPeriod = TimeRange.Last30Days;

    [ObservableProperty]
    private AppFilterOption? _selectedAppFilter;

    [ObservableProperty]
    private ObservableCollection<AppFilterOption> _appFilterOptions = [];

    [ObservableProperty]
    private IReadOnlyList<UsageBucket> _chartBuckets = Array.Empty<UsageBucket>();

    [ObservableProperty]
    private ObservableCollection<AppRowViewModel> _periodTopApps = [];

    [ObservableProperty]
    private string _periodDownloadedText = "0 B";

    [ObservableProperty]
    private string _periodUploadedText = "0 B";

    [ObservableProperty]
    private string _periodTotalText = "0 B";

    [ObservableProperty]
    private string _peakBucketText = "—";

    [ObservableProperty]
    private string _chartTitle = "Daily Bandwidth Usage (Last 30 Days)";

    public IReadOnlyList<PeriodOption> PeriodOptions { get; } =
    [
        new(TimeRange.Today, "Today (Hourly)"),
        new(TimeRange.Last7Days, "Last 7 Days"),
        new(TimeRange.Last30Days, "Last 30 Days"),
        new(TimeRange.Last12Months, "Last 12 Months"),
        new(TimeRange.AllTime, "All Time")
    ];

    public HistoryViewModel(
        ITrafficRepository repository,
        TrafficTrackerEngine trackerEngine,
        ISettingsService settingsService,
        AppIconCache iconCache,
        ISnackbarService snackbarService)
    {
        _repository = repository;
        _trackerEngine = trackerEngine;
        _settingsService = settingsService;
        _iconCache = iconCache;
        _snackbarService = snackbarService;

        AppFilterOptions = [new AppFilterOption(null, "All Applications")];
        SelectedAppFilter = AppFilterOptions[0];
    }

    public async Task OnNavigatedToAsync()
    {
        await _trackerEngine.FlushPendingAsync();
        await LoadHistoryAsync();
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    partial void OnSelectedPeriodChanged(TimeRange value) => _ = LoadHistoryAsync();
    partial void OnSelectedAppFilterChanged(AppFilterOption? value)
    {
        if (!_isLoading)
        {
            _ = LoadHistoryAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await _trackerEngine.FlushPendingAsync();
        await LoadHistoryAsync();
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Historical Usage to CSV",
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"netpulse-history-{SelectedPeriod.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd}.csv"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var csv = DataExporter.ExportHistoryToCsv(ChartBuckets);
        await File.WriteAllTextAsync(dialog.FileName, csv);

        _snackbarService.Show(
            "History Exported (CSV)",
            $"Saved {ChartBuckets.Count} periods to {Path.GetFileName(dialog.FileName)}.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ExportJsonAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Historical Usage to JSON",
            Filter = "JSON files (*.json)|*.json",
            FileName = $"netpulse-history-{SelectedPeriod.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd}.json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var json = DataExporter.ExportHistoryToJson(ChartBuckets);
        await File.WriteAllTextAsync(dialog.FileName, json);

        _snackbarService.Show(
            "History Exported (JSON)",
            $"Saved {ChartBuckets.Count} periods to {Path.GetFileName(dialog.FileName)}.",
            ControlAppearance.Success,
            new SymbolIcon(SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(3));
    }

    private async Task LoadHistoryAsync()
    {
        if (_isLoading)
        {
            return;
        }

        _isLoading = true;
        try
        {
            var unit = _settingsService.Load().SpeedUnit;
            var allTimeApps = await _repository.GetAppUsageAsync(null, null);

            var currentExe = SelectedAppFilter?.ExePath;
            var filterList = new List<AppFilterOption> { new(null, "All Applications") };
            filterList.AddRange(allTimeApps.Select(a => new AppFilterOption(a.ExePath, a.DisplayName)));
            AppFilterOptions = new ObservableCollection<AppFilterOption>(filterList);
            SelectedAppFilter = filterList.FirstOrDefault(x =>
                string.Equals(x.ExePath, currentExe, StringComparison.OrdinalIgnoreCase)) ?? filterList[0];

            var nowUtc = DateTime.UtcNow;
            var (fromUtc, toUtc) = SelectedPeriod switch
            {
                TimeRange.Today => (DateTime.Today.ToUniversalTime(), nowUtc),
                TimeRange.Last7Days => (DateTime.UtcNow.Date.AddDays(-6), nowUtc),
                TimeRange.Last30Days => (DateTime.UtcNow.Date.AddDays(-29), nowUtc),
                TimeRange.Last12Months => (DateTime.UtcNow.Date.AddDays(-364), nowUtc),
                _ => (DateTime.UtcNow.Date.AddDays(-730), nowUtc)
            };

            var granularity = SelectedPeriod == TimeRange.Today ? BucketGranularity.Hour : BucketGranularity.Day;
            var rawBuckets = await _repository.GetUsageHistoryAsync(
                granularity,
                fromUtc,
                toUtc,
                SelectedAppFilter?.ExePath);

            var formattedBuckets = BuildDisplayBuckets(rawBuckets, SelectedPeriod, fromUtc, toUtc);
            ChartBuckets = formattedBuckets;

            long dl = formattedBuckets.Sum(b => b.BytesReceived);
            long ul = formattedBuckets.Sum(b => b.BytesSent);
            PeriodDownloadedText = ByteFormatter.FormatBytes(dl);
            PeriodUploadedText = ByteFormatter.FormatBytes(ul);
            PeriodTotalText = ByteFormatter.FormatBytes(dl + ul);

            var peak = formattedBuckets.OrderByDescending(b => b.TotalBytes).FirstOrDefault();
            PeakBucketText = peak is { TotalBytes: > 0 }
                ? $"{peak.Label} ({ByteFormatter.FormatBytes(peak.TotalBytes)})"
                : "—";

            ChartTitle = SelectedPeriod switch
            {
                TimeRange.Today => "Hourly Bandwidth Usage (Today)",
                TimeRange.Last7Days => "Daily Bandwidth Usage (Last 7 Days)",
                TimeRange.Last30Days => "Daily Bandwidth Usage (Last 30 Days)",
                TimeRange.Last12Months => "Monthly Bandwidth Usage (Last 12 Months)",
                _ => "Monthly Bandwidth Usage (All Time)"
            };

            var (boundFrom, boundTo) = TrafficTrackerEngine.GetUtcBounds(SelectedPeriod);
            var appsInPeriod = await _trackerEngine.GetAppUsageAsync(
                SelectedPeriod == TimeRange.Session ? TimeRange.Today : SelectedPeriod,
                AppSortField.TotalBytes,
                descending: true);

            PeriodTopApps = new ObservableCollection<AppRowViewModel>(
                appsInPeriod.Take(10).Select(a => AppRowViewModel.FromSummary(a, _iconCache, unit)));
            _ = boundFrom;
            _ = boundTo;
        }
        finally
        {
            _isLoading = false;
        }
    }

    private static List<UsageBucket> BuildDisplayBuckets(
        IReadOnlyList<UsageBucket> rawBuckets,
        TimeRange period,
        DateTime fromUtc,
        DateTime toUtc)
    {
        if (period == TimeRange.Today)
        {
            var byHour = rawBuckets.ToDictionary(
                b => new DateTime(b.BucketUtc.Year, b.BucketUtc.Month, b.BucketUtc.Day, b.BucketUtc.Hour, 0, 0, DateTimeKind.Utc));

            var result = new List<UsageBucket>();
            var start = new DateTime(fromUtc.Year, fromUtc.Month, fromUtc.Day, fromUtc.Hour, 0, 0, DateTimeKind.Utc);
            var end = new DateTime(toUtc.Year, toUtc.Month, toUtc.Day, toUtc.Hour, 0, 0, DateTimeKind.Utc);
            for (var cursor = start; cursor <= end; cursor = cursor.AddHours(1))
            {
                if (byHour.TryGetValue(cursor, out var hit))
                {
                    result.Add(hit);
                }
                else
                {
                    result.Add(new UsageBucket(cursor, cursor.ToLocalTime().ToString("HH:00", CultureInfo.InvariantCulture), 0, 0));
                }
            }
            return result;
        }

        if (period is TimeRange.Last7Days or TimeRange.Last30Days)
        {
            int days = period == TimeRange.Last7Days ? 7 : 30;
            var byDay = rawBuckets.ToDictionary(b => b.BucketUtc.Date);
            var result = new List<UsageBucket>(days);
            var startDate = DateTime.UtcNow.Date.AddDays(-(days - 1));
            for (int i = 0; i < days; i++)
            {
                var d = startDate.AddDays(i);
                if (byDay.TryGetValue(d, out var hit))
                {
                    result.Add(hit);
                }
                else
                {
                    result.Add(new UsageBucket(d, d.ToString("MMM dd", CultureInfo.InvariantCulture), 0, 0));
                }
            }
            return result;
        }

        // Last12Months or AllTime -> group by calendar month
        var grouped = rawBuckets
            .GroupBy(b => new DateTime(b.BucketUtc.Year, b.BucketUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc))
            .OrderBy(g => g.Key)
            .Select(g => new UsageBucket(
                g.Key,
                g.Key.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                g.Sum(x => x.BytesReceived),
                g.Sum(x => x.BytesSent)))
            .ToList();

        return grouped;
    }

    public sealed record PeriodOption(TimeRange Value, string Label);
    public sealed record AppFilterOption(string? ExePath, string Label);
}
