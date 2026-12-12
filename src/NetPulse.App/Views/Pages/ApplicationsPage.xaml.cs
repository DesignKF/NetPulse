using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class ApplicationsPage : Page, INavigableView<ApplicationsViewModel>
{
    public ApplicationsViewModel ViewModel { get; }

    public ApplicationsPage(ApplicationsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
