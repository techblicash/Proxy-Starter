using System.Windows.Controls;
using System.Windows.Input;
using ProxyStarter.App.ViewModels;

namespace ProxyStarter.App.Views;

public partial class VpnPage : Page
{
    public VpnPage(VpnViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnProfileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is VpnViewModel viewModel && viewModel.EditSelectedCommand.CanExecute(null))
        {
            viewModel.EditSelectedCommand.Execute(null);
        }
    }
}
