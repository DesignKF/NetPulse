using Microsoft.Win32;
using NetPulse.Core.Models;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetPulse.App.Services;

public sealed class ThemeManagerService
{
    public void ApplyTheme(AppThemePreference preference)
    {
        var resolved = preference switch
        {
            AppThemePreference.Light => ApplicationTheme.Light,
            AppThemePreference.Dark => ApplicationTheme.Dark,
            AppThemePreference.System => DetectSystemTheme(),
            _ => ApplicationTheme.Dark
        };

        ApplicationThemeManager.Apply(resolved, WindowBackdropType.Mica, updateAccent: true);
    }

    private static ApplicationTheme DetectSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0 ? ApplicationTheme.Dark : ApplicationTheme.Light;
            }
        }
        catch
        {
            // Default to dark theme.
        }

        return ApplicationTheme.Dark;
    }
}
