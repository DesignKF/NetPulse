using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;

namespace NetPulse.App.ViewModels;

public sealed partial class NetworkToolsViewModel : ObservableObject, INavigationAware
{
    private readonly INetworkDiagnosticsService _diagnosticsService;
    private readonly TrafficTrackerEngine _trackerEngine;
    private readonly ISnackbarService _snackbarService;

    private CancellationTokenSource? _activeCts;

    [ObservableProperty]
    private string _targetHostOrIp = "1.1.1.1";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "Enter a remote IP address or hostname, or launch Info View from Connections.";

    [ObservableProperty]
    private bool _hasWhoisResult;

    [ObservableProperty]
    private string _whoisResolvedIp = "-";

    [ObservableProperty]
    private string _whoisReverseDns = "-";

    [ObservableProperty]
    private string _whoisZoneLabel = "Any";

    [ObservableProperty]
    private string _whoisOrganization = "-";

    [ObservableProperty]
    private string _whoisNetworkName = "-";

    [ObservableProperty]
    private string _whoisHandle = "-";

    [ObservableProperty]
    private string _whoisCidr = "-";

    [ObservableProperty]
    private string _whoisCountry = "-";

    [ObservableProperty]
    private string _whoisAbuseEmail = "-";

    [ObservableProperty]
    private string _whoisStatus = "-";

    [ObservableProperty]
    private string _whoisRawSummary = string.Empty;

    [ObservableProperty]
    private bool _hasPingResult;

    [ObservableProperty]
    private string _pingStatsSummary = "-";

    [ObservableProperty]
    private ObservableCollection<PingHopResult> _pingReplies = [];

    [ObservableProperty]
    private ObservableCollection<TracerouteHopResult> _tracerouteHops = [];

    [ObservableProperty]
    private bool _hasTracerouteHops;

    public NetworkToolsViewModel(
        INetworkDiagnosticsService diagnosticsService,
        TrafficTrackerEngine trackerEngine,
        ISnackbarService snackbarService)
    {
        _diagnosticsService = diagnosticsService;
        _trackerEngine = trackerEngine;
        _snackbarService = snackbarService;
    }

    public Task OnNavigatedToAsync() => Task.CompletedTask;

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    public void InspectHostAndLookup(string hostOrIp)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp))
        {
            return;
        }

        TargetHostOrIp = NetworkDiagnosticsService.ExtractHostOrIp(hostOrIp);
        _ = RunWhoisAsync();
    }

    [RelayCommand]
    private async Task RunWhoisAsync()
    {
        var target = TargetHostOrIp?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            ShowCaution("Target Required", "Please enter an IP address or domain name.");
            return;
        }

        CancelRunningTask();
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        StatusMessage = $"Looking up RDAP / WHOIS registration for {target}...";

        try
        {
            var result = await _diagnosticsService.LookupWhoisAsync(target, cts.Token);
            HasWhoisResult = true;
            WhoisResolvedIp = string.IsNullOrWhiteSpace(result.ResolvedIp) ? "-" : result.ResolvedIp;
            WhoisReverseDns = string.IsNullOrWhiteSpace(result.ReverseDns) ? "-" : result.ReverseDns;
            WhoisZoneLabel = NetworkZoneClassifier.FormatLabel(result.Zone);
            WhoisOrganization = string.IsNullOrWhiteSpace(result.Organization) ? "-" : result.Organization;
            WhoisNetworkName = string.IsNullOrWhiteSpace(result.NetworkName) ? "-" : result.NetworkName;
            WhoisHandle = string.IsNullOrWhiteSpace(result.Handle) ? "-" : result.Handle;
            WhoisCidr = string.IsNullOrWhiteSpace(result.Cidr) ? "-" : result.Cidr;
            WhoisCountry = string.IsNullOrWhiteSpace(result.Country) ? "-" : result.Country;
            WhoisAbuseEmail = string.IsNullOrWhiteSpace(result.AbuseEmail) ? "-" : result.AbuseEmail;
            WhoisStatus = string.IsNullOrWhiteSpace(result.Status) ? "-" : result.Status;

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                WhoisRawSummary = result.ErrorMessage;
                StatusMessage = result.ErrorMessage;
            }
            else
            {
                WhoisRawSummary = result.RawSummary;
                StatusMessage = $"WHOIS / RDAP lookup completed for {WhoisResolvedIp}.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Diagnostic lookup canceled.";
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RunPingAsync()
    {
        var target = TargetHostOrIp?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            ShowCaution("Target Required", "Please enter an IP address or hostname to ping.");
            return;
        }

        CancelRunningTask();
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        PingReplies = [];
        HasPingResult = false;
        StatusMessage = $"Sending 4 ICMP echo requests to {target}...";

        try
        {
            var summary = await _diagnosticsService.PingAsync(target, count: 4, timeoutMs: 2000, cts.Token);
            PingReplies = new ObservableCollection<PingHopResult>(summary.Replies);
            HasPingResult = summary.Replies.Count > 0;

            if (!string.IsNullOrWhiteSpace(summary.ErrorMessage))
            {
                PingStatsSummary = summary.ErrorMessage;
                StatusMessage = summary.ErrorMessage;
            }
            else
            {
                PingStatsSummary =
                    $"Sent {summary.Sent} • Received {summary.Received} • Loss {summary.PacketLossPercent:0.#}% • " +
                    $"Min {summary.MinMs} ms • Avg {summary.AverageMs:0.#} ms • Max {summary.MaxMs} ms";
                StatusMessage = $"Ping completed ({summary.Received}/{summary.Sent} replies from {summary.ResolvedIp}).";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Ping canceled.";
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RunTracerouteAsync()
    {
        var target = TargetHostOrIp?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            ShowCaution("Target Required", "Please enter an IP address or hostname to trace.");
            return;
        }

        CancelRunningTask();
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        TracerouteHops = [];
        HasTracerouteHops = false;
        StatusMessage = $"Tracing route to {target} (max 20 hops)...";

        try
        {
            var progress = new Progress<TracerouteHopResult>(hop =>
            {
                TracerouteHops.Add(hop);
                HasTracerouteHops = true;
            });

            var hops = await _diagnosticsService.TracerouteAsync(target, maxHops: 20, timeoutMs: 1200, progress, cts.Token);
            StatusMessage = $"Traceroute completed in {hops.Count} hop(s).";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Traceroute canceled.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Traceroute failed: {ex.Message}";
            ShowCaution("Traceroute Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelDiagnostics()
    {
        CancelRunningTask();
    }

    [RelayCommand]
    private async Task BlockTargetIpAsync()
    {
        var ipToBlock = WhoisResolvedIp != "-" && !string.IsNullOrWhiteSpace(WhoisResolvedIp)
            ? WhoisResolvedIp
            : NetworkDiagnosticsService.ExtractHostOrIp(TargetHostOrIp);

        if (string.IsNullOrWhiteSpace(ipToBlock))
        {
            ShowCaution("Invalid IP", "Run a lookup or enter a valid IP address to block.");
            return;
        }

        try
        {
            await _trackerEngine.QuickBlockRemoteIpAsync(ipToBlock);
            _snackbarService.Show(
                "Remote IP Blocked",
                $"Created firewall filter blocking {ipToBlock} across all applications.",
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.ShieldLock24),
                TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            ShowCaution("Unable to Block IP", ex.Message);
        }
    }

    [RelayCommand]
    private void CopyReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NetPulse Network Diagnostic Report — Target: {TargetHostOrIp}");
        if (HasWhoisResult)
        {
            sb.AppendLine("--- WHOIS / RDAP ---");
            sb.AppendLine(WhoisRawSummary);
        }
        if (HasPingResult)
        {
            sb.AppendLine("--- PING ---");
            sb.AppendLine(PingStatsSummary);
            foreach (var r in PingReplies)
            {
                sb.AppendLine($"#{r.Sequence}: {r.ReplyAddress} {r.RoundtripMs} ms ({r.Status})");
            }
        }
        if (HasTracerouteHops)
        {
            sb.AppendLine("--- TRACEROUTE ---");
            foreach (var h in TracerouteHops)
            {
                sb.AppendLine($"Hop {h.HopNumber}: {h.Address} ({h.Hostname}) {h.RoundtripMs} ms [{h.Status}]");
            }
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            _snackbarService.Show(
                "Report Copied",
                "Network diagnostic details copied to clipboard.",
                ControlAppearance.Info,
                new SymbolIcon(SymbolRegular.Copy24),
                TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore clipboard contention.
        }
    }

    private void CancelRunningTask()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation race.
        }
    }

    private void ShowCaution(string title, string message) =>
        _snackbarService.Show(title, message, ControlAppearance.Caution, new SymbolIcon(SymbolRegular.Warning24), TimeSpan.FromSeconds(4));
}
