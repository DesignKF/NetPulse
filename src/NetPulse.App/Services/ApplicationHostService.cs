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
    ThemeManagerService themeManager) : IHostedService
{
    private INavigationWindow? _navigationWindow;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = settingsService.Load();
        themeManager.ApplyTheme(settings.Theme);

        await trackerEngine.StartAsync(cancellationToken);

        await HandleActivationAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await trackerEngine.StopAsync(cancellationToken);
    }

    private Task HandleActivationAsync()
    {
        if (!Application.Current.Windows.OfType<MainWindow>().Any())
        {
            _navigationWindow = (serviceProvider.GetService(typeof(INavigationWindow)) as INavigationWindow)!;
            _navigationWindow.ShowWindow();
            _ = _navigationWindow.Navigate(typeof(DashboardPage));
        }

        return Task.CompletedTask;
    }
}
