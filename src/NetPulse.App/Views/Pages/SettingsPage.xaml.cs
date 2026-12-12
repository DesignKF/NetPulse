using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class SettingsPage : Page, INavigableView<SettingsViewModel>
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
