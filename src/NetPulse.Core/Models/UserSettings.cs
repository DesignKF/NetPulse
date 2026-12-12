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
    public bool MinimizeToTray { get; set; } = true;
    public bool ExcludeLoopbackTraffic { get; set; } = true;
    public bool ResolveHostnames { get; set; } = true;
    public bool DemoMode { get; set; }
    public int RetentionDays { get; set; } = 365;
}
