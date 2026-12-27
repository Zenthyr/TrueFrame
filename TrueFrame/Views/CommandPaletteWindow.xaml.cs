using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class CommandPaletteWindow : Window
{
    private readonly CommandPaletteViewModel _viewModel;

    /// <summary>The command to run after the dialog has closed.</summary>
    public PaletteCommand? Chosen { get; private set; }

    public CommandPaletteWindow(CommandPaletteViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        Loaded += (_, _) => Search.Focus();
        PreviewKeyDown += OnKey;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: DialogResult = false; break;
            case Key.Enter: Choose(); break;
            case Key.Down: _viewModel.Move(1); break;
            case Key.Up: _viewModel.Move(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is { } item) List.ScrollIntoView(item);
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => Choose();

    private void Choose()
    {
        if (_viewModel.Selected is not { Enabled: true } command) return;
        Chosen = command;
        DialogResult = true;
    }
}
