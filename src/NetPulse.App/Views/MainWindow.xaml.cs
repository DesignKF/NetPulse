using System.ComponentModel;
using System.Windows;
using NetPulse.App.Services;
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
    private bool _allowClose;

    public MainWindowViewModel ViewModel { get; }

    public MainWindow(
        MainWindowViewModel viewModel,
        INavigationViewPageProvider navigationViewPageProvider,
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

        SetPageService(navigationViewPageProvider);
        navigationService.SetNavigationControl(RootNavigation);
        snackbarService.SetSnackbarPresenter(SnackbarPresenter);
        contentDialogService.SetDialogHost(RootContentDialog);

        FluentMotion.AttachWindowEntrance(this, ShellRoot);
        FluentMotion.AttachNavigationTransitions(RootNavigation);

        ViewModel.RequestRestore += RestoreWindow;
        ViewModel.RequestExit += ExitApplication;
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

    public void StartMinimizedToTray()
    {
        WindowState = WindowState.Minimized;
        ShowInTaskbar = false;
        Show();
        Hide();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
    }

    public void CloseWindow() => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        var settings = _settingsService.Load();
        if (!_allowClose && settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        TrayIcon.Dispose();
        base.OnClosing(e);
        Application.Current.Shutdown();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        TrayIcon.Dispose();
        Close();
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
        FluentMotion.PlaySubtleRestorePulse(ShellRoot);
    }
}
