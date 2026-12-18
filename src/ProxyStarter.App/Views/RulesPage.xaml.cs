using System.Windows.Controls;
using System.Windows.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.ViewModels;

namespace ProxyStarter.App.Views;

public partial class RulesPage : Page
{
    public RulesPage(RulesViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        Loaded += (_, _) => (DataContext as IPageLifecycleAware)?.OnPageActivated();
        Unloaded += (_, _) => (DataContext as IPageLifecycleAware)?.OnPageDeactivated();
    }

    private void OnContentPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        MouseWheelScrollHelper.HandlePreviewMouseWheel(this, e);
    }
}
