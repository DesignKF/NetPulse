namespace NetPulse.Core.Models;

public enum TimeRange
{
    Session,
    Today,
    Last7Days,
    Last30Days,
    Last12Months,
    AllTime
}

public enum LiveWindow
{
    OneMinute = 60,
    FiveMinutes = 300,
    FifteenMinutes = 900
}
