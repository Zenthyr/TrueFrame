using System.Windows;
using Microsoft.Win32;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

/// <summary>Folder pickers only.</summary>
public partial class FolderMoverView : System.Windows.Controls.UserControl
{
    public FolderMoverView() => InitializeComponent();

    private void BrowseSource(object sender, RoutedEventArgs e)
    {
        if (DataContext is FolderMoverViewModel model && PickFolder() is { } folder) model.Source = folder;
    }

    private void BrowseDestination(object sender, RoutedEventArgs e)
    {
        if (DataContext is FolderMoverViewModel model && PickFolder() is { } folder) model.Destination = folder;
    }

    private static string? PickFolder()
    {
        var dialog = new OpenFolderDialog();
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
