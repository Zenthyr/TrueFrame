using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TrueFrame.ViewModels;

namespace TrueFrame.Views;

public partial class SimpleView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public SimpleView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await TickAsync();
        // No polling unless this view is on screen.
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible)
            {
                _timer.Stop();
                return;
            }
            _timer.Start();
            await TickAsync();
        };
    }

    private async Task TickAsync()
    {
        if (DataContext is SimpleViewModel viewModel
            && Window.GetWindow(this) is { IsVisible: true, WindowState: not WindowState.Minimized })
            await viewModel.TickAsync(); // handles its own errors
    }
}
