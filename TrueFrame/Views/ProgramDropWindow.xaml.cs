using System.Windows;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class ProgramDropWindow : Window
{
    private readonly ProgramDropViewModel _viewModel;

    /// <summary>True when the person asked to fill the program into game QoS.</summary>
    public bool QosChosen { get; private set; }

    public ProgramDropWindow(ProgramDropViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        // Do not close in the middle of a write.
        Closing += (_, e) => e.Cancel = _viewModel.IsBusy;
    }

    private void OnQos(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;
        QosChosen = true;
        Close();
    }
}
