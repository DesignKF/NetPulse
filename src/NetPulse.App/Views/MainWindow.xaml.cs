using System.ComponentModel;
using System.Windows;
using NetPulse.App.ViewModels;
using NetPulse.Core.Interfaces;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetPulse.App.Views;

public partial class MainWindow : FluentWindow, INavigationWindow
{
    private readonly ISettingsService _settingsService;

    public MainWindowViewModel ViewModel { get; }

    public MainWindow(
        MainWindowViewModel viewModel,
        INavigationService navigationService,
        ISnackbarService snackbarService,
        IContentDialogService contentDialogService,
        ISettingsService settingsService)
    {
        ViewModel = viewModel;
        _settingsService = settingsService;
        DataContext = this;

        SystemThemeWatcher.Watch(this);
        InitializeComponent();

        navigationService.SetNavigationControl(RootNavigation);
        snackbarService.SetSnackbarPresenter(SnackbarPresenter);
        contentDialogService.SetDialogHost(RootContentDialog);

        ViewModel.RequestRestore += RestoreWindow;
    }

    public INavigationView GetNavigation() => RootNavigation;

    public bool Navigate(Type pageType) => RootNavigation.Navigate(pageType);

    public void SetPageService(INavigationViewPageProvider navigationViewPageProvider) =>
        RootNavigation.SetPageProviderService(navigationViewPageProvider);

    public void SetServiceProvider(IServiceProvider serviceProvider)
    {
        // Handled through DI-registered INavigationViewPageProvider.
    }

    public void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void CloseWindow() => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        var settings = _settingsService.Load();
        if (settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
        Application.Current.Shutdown();
    }

    private void OnTrayLeftDoubleClick(Wpf.Ui.Tray.Controls.NotifyIcon sender, RoutedEventArgs e)
    {
        RestoreWindow();
    }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }
}
