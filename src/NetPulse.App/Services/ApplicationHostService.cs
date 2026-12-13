using System.Windows;
using Microsoft.Extensions.Hosting;
using NetPulse.App.Views;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Services;
using Wpf.Ui;

namespace NetPulse.App.Services;

public sealed class ApplicationHostService(
    IServiceProvider serviceProvider,
    TrafficTrackerEngine trackerEngine,
    ISettingsService settingsService,
    ThemeManagerService themeManager,
    AppPaths appPaths) : IHostedService
{
    private INavigationWindow? _navigationWindow;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = settingsService.Load();
        themeManager.ApplyTheme(settings.Theme);

        try
        {
            await trackerEngine.StartAsync(cancellationToken);
        }
        catch
        {
            // Fall back to Demo Mode if ETW session startup is blocked by host policy.
            trackerEngine.SetDemoMode(true);
            try
            {
                await trackerEngine.StartAsync(cancellationToken);
            }
            catch
            {
                // Still show the UI so the user can inspect settings/history.
            }
        }

        await HandleActivationAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await trackerEngine.StopAsync(cancellationToken);
    }

    private async Task HandleActivationAsync()
    {
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!Application.Current.Windows.OfType<MainWindow>().Any())
            {
                var settings = settingsService.Load();
                _navigationWindow = (serviceProvider.GetService(typeof(INavigationWindow)) as INavigationWindow)!;
                if ((appPaths.StartMinimizedArg || settings.StartMinimized) && _navigationWindow is MainWindow mainWindow)
                {
                    mainWindow.StartMinimizedToTray();
                }
                else
                {
                    _navigationWindow.ShowWindow();
                }
                _ = _navigationWindow.Navigate(typeof(DashboardPage));
            }
        });
    }
}
