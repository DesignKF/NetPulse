namespace NetPulse.Core.Services;

public enum AppInstallMode
{
    Installed = 0,
    Portable = 1
}

public sealed class AppPaths
{
    public AppInstallMode InstallMode { get; init; }
    public bool IsPortable => InstallMode == AppInstallMode.Portable;
    public string BaseDirectory { get; init; } = string.Empty;
    public string DataDirectory { get; init; } = string.Empty;
    public string SettingsFilePath { get; init; } = string.Empty;
    public string DatabaseFilePath { get; init; } = string.Empty;
    public string UpdatesDirectory { get; init; } = string.Empty;
    public bool StartMinimizedArg { get; init; }
    public bool RegisterAutoStartArg { get; init; }

    public string ModeLabel => IsPortable ? "Portable Edition" : "Installed Edition";

    public static AppPaths Resolve(
        string? baseDirectory = null,
        string[]? args = null,
        string? localAppDataOverride = null)
    {
        var resolvedBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        var argList = args ?? Array.Empty<string>();
        bool hasPortableArg = argList.Any(a =>
            string.Equals(a, "--portable", StringComparison.OrdinalIgnoreCase));
        bool startMinimizedArg = argList.Any(a =>
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        bool registerAutoStartArg = argList.Any(a =>
            string.Equals(a, "--register-autostart", StringComparison.OrdinalIgnoreCase));

        bool hasPortableMarker =
            File.Exists(Path.Combine(resolvedBase, "NetPulse.portable")) ||
            File.Exists(Path.Combine(resolvedBase, "portable.flag"));

        bool isPortable = hasPortableArg || hasPortableMarker;

        var localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataOverride;

        var dataDir = isPortable
            ? Path.Combine(resolvedBase, "Data")
            : Path.Combine(localAppData, "NetPulse");

        return new AppPaths
        {
            InstallMode = isPortable ? AppInstallMode.Portable : AppInstallMode.Installed,
            BaseDirectory = resolvedBase,
            DataDirectory = dataDir,
            SettingsFilePath = Path.Combine(dataDir, "settings.json"),
            DatabaseFilePath = Path.Combine(dataDir, "netpulse.db"),
            UpdatesDirectory = Path.Combine(dataDir, "Updates"),
            StartMinimizedArg = startMinimizedArg,
            RegisterAutoStartArg = registerAutoStartArg
        };
    }
}
