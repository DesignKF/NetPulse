using System.Net.NetworkInformation;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Windows.Monitoring;

public sealed class InterfaceFallbackMonitor : INetworkTrafficMonitor
{
    private readonly IConnectionInspector _connectionInspector;
    private readonly IProcessMetadataProvider _processMetadata;
    private readonly object _lock = new();

    private long _lastTotalReceived;
    private long _lastTotalSent;
    private bool _hasBaseline;

    public InterfaceFallbackMonitor(
        IConnectionInspector connectionInspector,
        IProcessMetadataProvider processMetadata)
    {
        _connectionInspector = connectionInspector;
        _processMetadata = processMetadata;
    }

    public string ModeName => "Standard (Non-Admin)";
    public bool IsRunning { get; private set; }
    public bool ExcludeLoopbackTraffic { get; set; } = true;

    public void Start()
    {
        lock (_lock)
        {
            var (recv, sent) = ReadTotalAdapterBytes();
            _lastTotalReceived = recv;
            _lastTotalSent = sent;
            _hasBaseline = true;
            IsRunning = true;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            IsRunning = false;
            _hasBaseline = false;
        }
    }

    public IReadOnlyList<ProcessTrafficDelta> DrainDeltas()
    {
        lock (_lock)
        {
            if (!IsRunning)
            {
                return Array.Empty<ProcessTrafficDelta>();
            }

            var (currentRecv, currentSent) = ReadTotalAdapterBytes();
            if (!_hasBaseline)
            {
                _lastTotalReceived = currentRecv;
                _lastTotalSent = currentSent;
                _hasBaseline = true;
                return Array.Empty<ProcessTrafficDelta>();
            }

            var deltaRecv = Math.Max(0, currentRecv - _lastTotalReceived);
            var deltaSent = Math.Max(0, currentSent - _lastTotalSent);
            _lastTotalReceived = currentRecv;
            _lastTotalSent = currentSent;

            if (deltaRecv == 0 && deltaSent == 0)
            {
                return Array.Empty<ProcessTrafficDelta>();
            }

            // Without Administrator privileges, Windows restricts per-PID ETW network tracing.
            // Attribute NIC interface deltas across active outbound/established processes so users
            // can still see overall throughput and active apps before elevating.
            var active = _connectionInspector.GetActiveConnections()
                .Where(c => string.Equals(c.State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(c.ExePath))
                .GroupBy(c => c.ExePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    First = g.First(),
                    Weight = g.Count()
                })
                .ToList();

            if (active.Count == 0)
            {
                var sys = _processMetadata.Resolve(4);
                return new[]
                {
                    new ProcessTrafficDelta(
                        sys.ProcessId,
                        sys.ProcessName,
                        sys.ExePath,
                        "System Network Total",
                        sys.Publisher,
                        deltaRecv,
                        deltaSent)
                };
            }

            double totalWeight = active.Sum(a => a.Weight);
            var list = new List<ProcessTrafficDelta>(active.Count);
            long assignedRecv = 0;
            long assignedSent = 0;

            for (int i = 0; i < active.Count; i++)
            {
                var item = active[i];
                long r;
                long s;
                if (i == active.Count - 1)
                {
                    r = Math.Max(0, deltaRecv - assignedRecv);
                    s = Math.Max(0, deltaSent - assignedSent);
                }
                else
                {
                    var share = item.Weight / totalWeight;
                    r = (long)(deltaRecv * share);
                    s = (long)(deltaSent * share);
                    assignedRecv += r;
                    assignedSent += s;
                }

                if (r > 0 || s > 0)
                {
                    list.Add(new ProcessTrafficDelta(
                        item.First.ProcessId,
                        item.First.ProcessName,
                        item.First.ExePath,
                        item.First.DisplayName,
                        string.Empty,
                        r,
                        s));
                }
            }

            return list;
        }
    }

    public NetworkInterfaceInfo GetPrimaryInterface() => NetworkInterfaceHelper.GetPrimaryInterface();

    private (long Received, long Sent) ReadTotalAdapterBytes()
    {
        long totalRecv = 0;
        long totalSent = 0;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (ExcludeLoopbackTraffic && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var stats = nic.GetIPStatistics();
                totalRecv += stats.BytesReceived;
                totalSent += stats.BytesSent;
            }
        }
        catch
        {
            // Ignore transient NIC enumeration errors.
        }

        return (totalRecv, totalSent);
    }

    public void Dispose() => Stop();
}
