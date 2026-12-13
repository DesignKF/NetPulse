using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IConnectionTerminator
{
    bool TryTerminateConnection(ActiveConnection connection, out string message);
}
