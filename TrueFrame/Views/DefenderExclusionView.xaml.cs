using System.Windows;
using Microsoft.Win32;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

/// <summary>Folder picker only.</summary>
public partial class DefenderExclusionView : System.Windows.Controls.UserControl
{
    public DefenderExclusionView() => InitializeComponent();

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (DataContext is DefenderExclusionViewModel model && dialog.ShowDialog() == true)
            model.Folder = dialog.FolderName;
    }
}
