using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class FirewallPage : Page, INavigableView<FirewallViewModel>
{
    public FirewallViewModel ViewModel { get; }

    public FirewallPage(FirewallViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
