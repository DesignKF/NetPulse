using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface INetworkTrafficMonitor : IDisposable
{
    string ModeName { get; }
    bool IsRunning { get; }
    bool ExcludeLoopbackTraffic { get; set; }

    void Start();
    void Stop();
    IReadOnlyList<ProcessTrafficDelta> DrainDeltas();
    NetworkInterfaceInfo GetPrimaryInterface();
}
