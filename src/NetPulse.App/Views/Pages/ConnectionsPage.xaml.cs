using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class ConnectionsPage : Page, INavigableView<ConnectionsViewModel>
{
    public ConnectionsViewModel ViewModel { get; }

    public ConnectionsPage(ConnectionsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
