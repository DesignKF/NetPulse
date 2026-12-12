namespace NetPulse.Core.Models;

public enum TrustDecision
{
    Unknown = 0,
    Allowed = 1,
    Blocked = 2
}

public sealed record AppTrustRecord(
    string ExePath,
    string DisplayName,
    TrustDecision Decision,
    DateTime DecidedUtc);

public sealed class PendingConnectPrompt
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string RemoteInfo { get; init; } = string.Empty;
    public DateTime DetectedUtc { get; init; } = DateTime.UtcNow;
}
