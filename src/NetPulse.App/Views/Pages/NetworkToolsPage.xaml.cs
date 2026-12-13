using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class NetworkToolsPage : Page, INavigableView<NetworkToolsViewModel>
{
    public NetworkToolsViewModel ViewModel { get; }

    public NetworkToolsPage(NetworkToolsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
