using TrueFrame.ViewModels;
using DependencyObject = System.Windows.DependencyObject;
using FrameworkElement = System.Windows.FrameworkElement;
using Grid = System.Windows.Controls.Grid;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using Rect = System.Windows.Rect;
using UIElement = System.Windows.UIElement;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;

namespace TrueFrame.Views;

public partial class MainWindow
{
    private bool _touring;

    /// <summary>Lays the tour over the window content and puts everything back when it ends.</summary>
    public void StartTour()
    {
        var shell = (ShellViewModel)DataContext;
        // Simple Mode has no page menu to point at.
        if (_touring || shell.Settings.Current.SimpleMode || Content is not UIElement original) return;
        _touring = true;
        var previous = shell.SelectedPage;
        var host = new Grid();
        Content = null;
        host.Children.Add(original);
        var overlay = new TourOverlay(
            key => shell.Settings.Text(key),
            step => shell.OpenPageCommand.Execute(step.PageIndex),
            layer => MenuEntryBounds(original, layer, shell.SelectedPage),
            () =>
            {
                host.Children.Clear();
                Content = original;
                shell.SelectedPage = previous;
                shell.Settings.MarkTourSeen();
                _touring = false;
            });
        host.Children.Add(overlay);
        Content = host;
    }

    private static Rect? MenuEntryBounds(DependencyObject root, FrameworkElement layer, object page)
    {
        if (FindEntry(root, page) is not { IsVisible: true } entry) return null;
        entry.BringIntoView();
        return entry.TransformToVisual(layer).TransformBounds(new Rect(entry.RenderSize));
    }

    private static ListBoxItem? FindEntry(DependencyObject node, object page)
    {
        if (node is ListBoxItem item && ReferenceEquals(item.DataContext, page)) return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindEntry(VisualTreeHelper.GetChild(node, i), page) is { } found) return found;
        return null;
    }
}
