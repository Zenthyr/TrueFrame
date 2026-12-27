using System.Windows;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class BatchPreviewWindow : Window
{
    public BatchPreviewWindow(BatchPreview preview)
    {
        InitializeComponent();
        DataContext = preview;
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
