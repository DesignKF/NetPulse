namespace NetPulse.Core.Models;

public enum AppThemePreference
{
    System,
    Dark,
    Light
}

public enum SpeedDisplayUnit
{
    BytesPerSecond,
    BitsPerSecond
}

public sealed class UserSettings
{
    public AppThemePreference Theme { get; set; } = AppThemePreference.Dark;
    public SpeedDisplayUnit SpeedUnit { get; set; } = SpeedDisplayUnit.BytesPerSecond;
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool EnableAnimations { get; set; } = true;
    public bool ExcludeLoopbackTraffic { get; set; } = true;
    public bool ResolveHostnames { get; set; } = true;
    public bool DemoMode { get; set; }
    public int RetentionDays { get; set; } = 365;
    public bool BlockerEnabled { get; set; } = true;
    public bool LimiterEnabled { get; set; } = true;
    public bool SchedulerEnabled { get; set; } = true;
    public bool AskToConnectEnabled { get; set; }
    public bool AskToConnectBlockUntilApproved { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public bool AutoDownloadUpdates { get; set; }
    public string UpdateRepoOwner { get; set; } = "DesignKF";
    public string UpdateRepoName { get; set; } = "NetPulse";
}
