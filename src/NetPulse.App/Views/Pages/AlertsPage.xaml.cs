using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class AlertsPage : Page, INavigableView<AlertsViewModel>
{
    public AlertsViewModel ViewModel { get; }

    public AlertsPage(AlertsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
