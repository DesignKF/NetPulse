using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface INetworkDiagnosticsService
{
    Task<WhoisLookupResult> LookupWhoisAsync(string target, CancellationToken ct = default);

    Task<PingSummaryResult> PingAsync(
        string target,
        int count = 4,
        int timeoutMs = 2000,
        CancellationToken ct = default);

    Task<IReadOnlyList<TracerouteHopResult>> TracerouteAsync(
        string target,
        int maxHops = 20,
        int timeoutMs = 1500,
        IProgress<TracerouteHopResult>? progress = null,
        CancellationToken ct = default);
}
