using System.Windows;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class SetupWindow : Window
{
    public SetupWindow(SetupViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnFinish(object sender, RoutedEventArgs e) => DialogResult = true;
}
