namespace NetPulse.Core.Models;

public sealed class AppFirewallRule
{
    public string ExePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool BlockOutbound { get; set; }
    public bool BlockInbound { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public string? Notes { get; set; }

    public bool IsBlockingAny => BlockOutbound || BlockInbound;
}
