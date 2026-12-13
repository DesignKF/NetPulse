using NetPulse.Core.Services;

namespace NetPulse.Core.Models;

public enum FilterRuleAction
{
    Block = 0,
    Allow = 1
}

public enum FilterRuleDirection
{
    Both = 0,
    Outbound = 1,
    Inbound = 2
}

public enum FilterRuleProtocol
{
    Any = 0,
    Tcp = 1,
    Udp = 2
}

[Flags]
public enum ScheduleDays
{
    None = 0,
    Sunday = 1,
    Monday = 2,
    Tuesday = 4,
    Wednesday = 8,
    Thursday = 16,
    Friday = 32,
    Saturday = 64,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekends = Saturday | Sunday,
    EveryDay = Sunday | Monday | Tuesday | Wednesday | Thursday | Friday | Saturday
}

public sealed class CustomFilterRule
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = "All Applications";
    public string RemoteAddresses { get; set; } = string.Empty;
    public string RemotePorts { get; set; } = string.Empty;
    public FilterRuleProtocol Protocol { get; set; } = FilterRuleProtocol.Any;
    public NetworkZone Zone { get; set; } = NetworkZone.Any;
    public FilterRuleDirection Direction { get; set; } = FilterRuleDirection.Both;
    public FilterRuleAction Action { get; set; } = FilterRuleAction.Block;
    public bool IsEnabled { get; set; } = true;
    public bool ScheduleEnabled { get; set; }
    public ScheduleDays ScheduleDays { get; set; } = ScheduleDays.EveryDay;
    public int ScheduleStartMinutes { get; set; }
    public int ScheduleEndMinutes { get; set; } = 1439;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    // Runtime computed field
    public bool IsCurrentlyActive { get; set; }

    public bool IsAllApps => string.IsNullOrWhiteSpace(ExePath);

    public string MatchSummary
    {
        get
        {
            var parts = new List<string>
            {
                IsAllApps ? "All Apps" : DisplayName
            };

            if (!string.IsNullOrWhiteSpace(RemoteAddresses))
            {
                parts.Add($"IP: {RemoteAddresses}");
            }
            else if (Zone != NetworkZone.Any)
            {
                parts.Add($"Zone: {NetworkZoneClassifier.FormatLabel(Zone)}");
            }

            if (!string.IsNullOrWhiteSpace(RemotePorts))
            {
                parts.Add($"Port: {RemotePorts}");
            }

            parts.Add($"Proto: {Protocol.ToString().ToUpperInvariant()}");
            parts.Add($"Dir: {Direction}");
            return string.Join(" • ", parts);
        }
    }

    public string ScheduleSummary =>
        ScheduleEvaluator.FormatSummary(ScheduleEnabled, ScheduleDays, ScheduleStartMinutes, ScheduleEndMinutes);
}
