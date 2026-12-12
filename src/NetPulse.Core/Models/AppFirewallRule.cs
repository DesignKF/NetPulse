namespace NetPulse.Core.Models;

public sealed class AppFirewallRule
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool BlockOutbound { get; set; }
    public bool BlockInbound { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public string? Notes { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool UntilRestart { get; set; }

    public bool IsBlockingAny => BlockOutbound || BlockInbound;
    public bool IsTemporary => UntilRestart || ExpiresAtUtc.HasValue;

    public bool IsExpired(DateTime utcNow) =>
        ExpiresAtUtc.HasValue && ExpiresAtUtc.Value <= utcNow;
}
