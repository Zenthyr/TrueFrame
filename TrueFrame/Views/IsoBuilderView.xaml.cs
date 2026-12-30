using System.Windows;
using Microsoft.Win32;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

/// <summary>File pickers only. Drag and drop is left out: Windows blocks it into an elevated window.</summary>
public partial class IsoBuilderView : System.Windows.Controls.UserControl
{
    public IsoBuilderView() => InitializeComponent();

    private void BrowseIso(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Windows ISO (*.iso)|*.iso" };
        if (DataContext is IsoBuilderViewModel model && dialog.ShowDialog() == true) model.Source = dialog.FileName;
    }

    private void BrowseSource(object sender, RoutedEventArgs e)
    {
        if (DataContext is IsoBuilderViewModel model && PickFolder() is { } folder) model.Source = folder;
    }

    private void BrowseWork(object sender, RoutedEventArgs e)
    {
        if (DataContext is IsoBuilderViewModel model && PickFolder() is { } folder) model.WorkDirectory = folder;
    }

    private static string? PickFolder()
    {
        var dialog = new OpenFolderDialog();
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
