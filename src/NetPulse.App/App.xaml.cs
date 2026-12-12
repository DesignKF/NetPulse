using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetPulse.App.Services;
using NetPulse.App.ViewModels;
using NetPulse.App.Views;
using NetPulse.App.Views.Pages;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Services;
using NetPulse.Core.Storage;
using NetPulse.Windows.Firewall;
using NetPulse.Windows.Monitoring;
using NetPulse.Windows.System;
using Wpf.Ui;
using Wpf.Ui.DependencyInjection;

namespace NetPulse.App;

public partial class App : Application
{
    private static readonly IHost HostInstance = Host.CreateDefaultBuilder()
        .ConfigureServices((_, services) =>
        {
            services.AddNavigationViewPageProvider();

            // Hosted lifecycle
            services.AddHostedService<ApplicationHostService>();

            // WPF-UI services
            services.AddSingleton<INavigationService, NavigationService>();
            services.AddSingleton<ISnackbarService, SnackbarService>();
            services.AddSingleton<IContentDialogService, ContentDialogService>();

            // Core & Windows services
            services.AddSingleton<ISettingsService>(_ => new JsonSettingsService());
            services.AddSingleton<ITrafficRepository>(_ => new SqliteTrafficRepository());
            services.AddSingleton<IDnsResolver>(_ => new CachedDnsResolver());
            services.AddSingleton<IProcessMetadataProvider, WindowsProcessMetadataProvider>();
            services.AddSingleton<IConnectionInspector, WindowsConnectionInspector>();
            services.AddSingleton<IFirewallController, WindowsFirewallController>();
            services.AddSingleton<IBandwidthThrottleController, WindowsQosThrottleController>();
            services.AddSingleton<IStartupManager, RegistryStartupManager>();
            services.AddSingleton<IUpdateApplier, WindowsUpdateApplier>();
            services.AddSingleton<IUpdateService>(sp =>
            {
                var ver = typeof(App).Assembly.GetName().Version;
                var versionStr = ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.2.0";
                return new GitHubUpdateService(versionStr, sp.GetRequiredService<ISettingsService>());
            });
            services.AddSingleton<SimulatedNetworkMonitor>();

            services.AddSingleton<INetworkTrafficMonitor>(sp =>
                ElevationHelper.IsAdministrator()
                    ? new EtwNetworkMonitor(sp.GetRequiredService<IProcessMetadataProvider>())
                    : new InterfaceFallbackMonitor(
                        sp.GetRequiredService<IConnectionInspector>(),
                        sp.GetRequiredService<IProcessMetadataProvider>()));

            services.AddSingleton<TrafficTrackerEngine>(sp => new TrafficTrackerEngine(
                sp.GetRequiredService<ITrafficRepository>(),
                sp.GetRequiredService<IFirewallController>(),
                sp.GetRequiredService<INetworkTrafficMonitor>(),
                sp.GetRequiredService<IConnectionInspector>(),
                sp.GetRequiredService<ISettingsService>(),
                ElevationHelper.IsAdministrator(),
                sp.GetRequiredService<SimulatedNetworkMonitor>(),
                throttleController: sp.GetRequiredService<IBandwidthThrottleController>()));

            // UI utilities
            services.AddSingleton<AppIconCache>();
            services.AddSingleton<ThemeManagerService>();
            services.AddSingleton<AppUpdateCoordinator>();

            // Windows & Pages
            services.AddSingleton<INavigationWindow, MainWindow>();
            services.AddSingleton<MainWindowViewModel>();

            services.AddSingleton<DashboardPage>();
            services.AddSingleton<DashboardViewModel>();
            services.AddSingleton<ApplicationsPage>();
            services.AddSingleton<ApplicationsViewModel>();
            services.AddSingleton<FirewallPage>();
            services.AddSingleton<FirewallViewModel>();
            services.AddSingleton<ConnectionsPage>();
            services.AddSingleton<ConnectionsViewModel>();
            services.AddSingleton<AlertsPage>();
            services.AddSingleton<AlertsViewModel>();
            services.AddSingleton<HistoryPage>();
            services.AddSingleton<HistoryViewModel>();
            services.AddSingleton<SettingsPage>();
            services.AddSingleton<SettingsViewModel>();
        })
        .Build();

    public static IServiceProvider Services => HostInstance.Services;

    private async void OnStartup(object sender, StartupEventArgs e)
    {
        var settings = Services.GetRequiredService<ISettingsService>().Load();
        FluentMotion.IsEnabled = settings.EnableAnimations;
        FluentMotion.InitializeGlobalEffects();

        await HostInstance.StartAsync();
    }

    private async void OnExit(object sender, ExitEventArgs e)
    {
        await HostInstance.StopAsync(TimeSpan.FromSeconds(5));
        HostInstance.Dispose();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep app responsive and prevent silent crashes on transient UI exceptions.
        e.Handled = true;
    }
}
