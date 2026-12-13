using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface ISettingsService
{
    UserSettings Load();
    void Save(UserSettings settings);
}

public interface IStartupManager
{
    bool IsEnabled();
    void SetEnabled(bool enabled, string executablePath, string? arguments = null);
}
