using System.Collections.Concurrent;
using System.Net;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Windows.Monitoring;

public sealed class EtwNetworkMonitor : INetworkTrafficMonitor
{
    public const string SessionName = "NetPulse-Network-Monitor";

    private readonly IProcessMetadataProvider _processMetadata;
    private readonly ConcurrentDictionary<int, PidTrafficCounter> _counters = new();
    private readonly object _lifecycleLock = new();

    private TraceEventSession? _session;
    private Thread? _processingThread;
    private volatile bool _isRunning;

    public EtwNetworkMonitor(IProcessMetadataProvider processMetadata)
    {
        _processMetadata = processMetadata;
    }

    public string ModeName => "Live ETW (Admin)";
    public bool IsRunning => _isRunning;
    public bool ExcludeLoopbackTraffic { get; set; } = true;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_isRunning)
            {
                return;
            }

            StopStaleSession();

            _session = new TraceEventSession(SessionName)
            {
                StopOnDispose = true
            };
            _session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);

            var source = _session.Source;

            source.Kernel.TcpIpSend += data =>
                Record(data.ProcessID, data.size, isSend: true, data.saddr, data.daddr);
            source.Kernel.TcpIpRecv += data =>
                Record(data.ProcessID, data.size, isSend: false, data.saddr, data.daddr);
            source.Kernel.TcpIpSendIPV6 += data =>
                Record(data.ProcessID, data.size, isSend: true, data.saddr, data.daddr);
            source.Kernel.TcpIpRecvIPV6 += data =>
                Record(data.ProcessID, data.size, isSend: false, data.saddr, data.daddr);

            source.Kernel.UdpIpSend += data =>
                Record(data.ProcessID, data.size, isSend: true, data.saddr, data.daddr);
            source.Kernel.UdpIpRecv += data =>
                Record(data.ProcessID, data.size, isSend: false, data.saddr, data.daddr);
            source.Kernel.UdpIpSendIPV6 += data =>
                Record(data.ProcessID, data.size, isSend: true, data.saddr, data.daddr);
            source.Kernel.UdpIpRecvIPV6 += data =>
                Record(data.ProcessID, data.size, isSend: false, data.saddr, data.daddr);

            _isRunning = true;

            _processingThread = new Thread(() =>
            {
                try
                {
                    source.Process();
                }
                catch
                {
                    // Expected when the ETW session is stopped during shutdown.
                }
                finally
                {
                    _isRunning = false;
                }
            })
            {
                IsBackground = true,
                Name = "NetPulse-ETW-Consumer"
            };
            _processingThread.Start();
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _isRunning = false;

            try
            {
                _session?.Stop(noThrow: true);
            }
            catch
            {
                // Ignore cleanup errors.
            }

            try
            {
                _session?.Dispose();
            }
            catch
            {
                // Ignore cleanup errors.
            }
            finally
            {
                _session = null;
            }

            if (_processingThread is { IsAlive: true })
            {
                _processingThread.Join(TimeSpan.FromSeconds(2));
            }
            _processingThread = null;
        }
    }

    public IReadOnlyList<ProcessTrafficDelta> DrainDeltas()
    {
        if (_counters.IsEmpty)
        {
            return Array.Empty<ProcessTrafficDelta>();
        }

        var deltas = new List<ProcessTrafficDelta>(_counters.Count);
        foreach (var kvp in _counters)
        {
            var received = Interlocked.Exchange(ref kvp.Value.BytesReceived, 0);
            var sent = Interlocked.Exchange(ref kvp.Value.BytesSent, 0);

            if (received <= 0 && sent <= 0)
            {
                continue;
            }

            var meta = _processMetadata.Resolve(kvp.Key);
            deltas.Add(new ProcessTrafficDelta(
                meta.ProcessId,
                meta.ProcessName,
                meta.ExePath,
                meta.DisplayName,
                meta.Publisher,
                received,
                sent));
        }

        return deltas;
    }

    public NetworkInterfaceInfo GetPrimaryInterface() => NetworkInterfaceHelper.GetPrimaryInterface();

    private void Record(int processId, int size, bool isSend, IPAddress? saddr, IPAddress? daddr)
    {
        if (size <= 0)
        {
            return;
        }

        if (ExcludeLoopbackTraffic &&
            ((saddr is not null && IPAddress.IsLoopback(saddr)) ||
             (daddr is not null && IPAddress.IsLoopback(daddr))))
        {
            return;
        }

        int pid = processId >= 0 ? processId : 4; // Attribute unresolved kernel/driver packets to System (PID 4).

        var counter = _counters.GetOrAdd(pid, static _ => new PidTrafficCounter());
        if (isSend)
        {
            Interlocked.Add(ref counter.BytesSent, size);
        }
        else
        {
            Interlocked.Add(ref counter.BytesReceived, size);
        }
    }

    private static void StopStaleSession()
    {
        try
        {
            using var existing = TraceEventSession.GetActiveSession(SessionName);
            existing?.Stop(noThrow: true);
        }
        catch
        {
            // No active session or insufficient permissions.
        }
    }

    public void Dispose() => Stop();

    private sealed class PidTrafficCounter
    {
        public long BytesReceived;
        public long BytesSent;
    }
}
