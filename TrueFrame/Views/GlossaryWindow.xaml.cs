using System.Windows;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class GlossaryWindow : Window
{
    public GlossaryWindow(GlossaryViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        Loaded += (_, _) => Search.Focus();
    }
}
