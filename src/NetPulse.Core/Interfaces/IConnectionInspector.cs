using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IConnectionInspector
{
    IReadOnlyList<ActiveConnection> GetActiveConnections();
}
