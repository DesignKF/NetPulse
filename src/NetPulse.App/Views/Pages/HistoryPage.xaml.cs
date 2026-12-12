using System.Windows.Controls;
using NetPulse.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace NetPulse.App.Views.Pages;

public partial class HistoryPage : Page, INavigableView<HistoryViewModel>
{
    public HistoryViewModel ViewModel { get; }

    public HistoryPage(HistoryViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
