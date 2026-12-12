namespace NetPulse.Core.Models;

public sealed record ProcessMetadata(
    int ProcessId,
    string ProcessName,
    string ExePath,
    string DisplayName,
    string Publisher);

public sealed record ProcessTrafficDelta(
    int ProcessId,
    string ProcessName,
    string ExePath,
    string DisplayName,
    string Publisher,
    long BytesReceived,
    long BytesSent);
