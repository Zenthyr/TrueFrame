using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    /// <summary>The last state that was not minimized.</summary>
    public System.Windows.WindowState RestoreState { get; private set; }

    public MainWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        var settings = viewModel.Settings;
        RestoreBoundsFrom(settings.Current);
        RestoreState = WindowState;
        StateChanged += (_, _) =>
        {
            if (WindowState != System.Windows.WindowState.Minimized) RestoreState = WindowState;
        };
        ThemeService.Apply(settings.Current, this);
        AllowDrop = true;
        PreviewDragOver += OnFileDragOver;
        PreviewDrop += OnFileDrop;
        Loaded += (_, _) => ApplyScale(settings.FontScalePercent);
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.Theme) or nameof(SettingsViewModel.CompactDensity))
                ThemeService.Apply(settings.Current, this);
            if (e.PropertyName == nameof(SettingsViewModel.FontScalePercent)) ApplyScale(settings.FontScalePercent);
        };
        Closed += (_, _) =>
        {
            var bounds = RestoreBounds; // the normal size, even when maximized or minimized
            if (!bounds.IsEmpty)
                settings.SaveWindow(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                    RestoreState == System.Windows.WindowState.Maximized);
        };
        // Closing in the middle of a batch would leave it half done.
        Closing += (_, e) => e.Cancel = viewModel.IsBusy;
    }

    // Only file drags are taken over, so text can still be dragged into text boxes.
    private static void OnFileDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        e.Effects = System.Windows.DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnFileDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        e.Handled = true;
        try
        {
            var paths = e.Data.GetData(System.Windows.DataFormats.FileDrop) as string[];
            await ((ShellViewModel)DataContext).HandleDropAsync(paths);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "TrueFrame");
        }
    }

    private void ApplyScale(int percent)
    {
        if (Content is System.Windows.FrameworkElement root)
            root.LayoutTransform = new System.Windows.Media.ScaleTransform(percent / 100.0, percent / 100.0);
    }

    // A position from a monitor that is gone would put the window out of reach, so it is ignored.
    private void RestoreBoundsFrom(Services.AppSettings saved)
    {
        if (!saved.RememberWindow || saved.Left is not { } left || saved.Top is not { } top
            || saved.Width is not { } width || saved.Height is not { } height) return;
        var screens = new System.Windows.Rect(System.Windows.SystemParameters.VirtualScreenLeft,
            System.Windows.SystemParameters.VirtualScreenTop, System.Windows.SystemParameters.VirtualScreenWidth,
            System.Windows.SystemParameters.VirtualScreenHeight);
        if (width < MinWidth || height < MinHeight
            || !screens.Contains(new System.Windows.Point(left + width / 2, top + 20))) return;
        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (left, top, width, height);
        if (saved.Maximized) WindowState = System.Windows.WindowState.Maximized;
    }
}
