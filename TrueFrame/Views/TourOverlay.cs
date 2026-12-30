using System.Windows.Automation;
using System.Windows.Threading;
using TrueFrame.Services;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using CombinedGeometry = System.Windows.Media.CombinedGeometry;
using FrameworkElement = System.Windows.FrameworkElement;
using GeometryCombineMode = System.Windows.Media.GeometryCombineMode;
using Grid = System.Windows.Controls.Grid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Key = System.Windows.Input.Key;
using KeyboardNavigation = System.Windows.Input.KeyboardNavigation;
using KeyboardNavigationMode = System.Windows.Input.KeyboardNavigationMode;
using Path = System.Windows.Shapes.Path;
using Rect = System.Windows.Rect;
using RectangleGeometry = System.Windows.Media.RectangleGeometry;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using Thickness = System.Windows.Thickness;
using VerticalAlignment = System.Windows.VerticalAlignment;
using WrapPanel = System.Windows.Controls.WrapPanel;

namespace TrueFrame.Views;

/// <summary>Dims the app, leaves a hole over the current menu entry and explains it. Built in code so the
/// main window layout is untouched. It reads and changes no Windows state.</summary>
public sealed class TourOverlay : Grid
{
    private readonly TourModel _model = new();
    private readonly Func<string, string> _lookup;
    private readonly Action<TourStep> _show;
    private readonly Func<TourOverlay, Rect?> _target;
    private readonly Action _finished;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Path _shade = new() { Fill = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)) };
    private readonly TextBlock _title = new() { FontSize = 16, FontWeight = System.Windows.FontWeights.SemiBold };
    private readonly TextBlock _text = new() { Margin = new Thickness(0, 8, 0, 12), TextWrapping = System.Windows.TextWrapping.Wrap };
    private readonly Button _back, _pause, _next;
    private bool _done;

    public TourOverlay(Func<string, string> lookup, Action<TourStep> show, Func<TourOverlay, Rect?> target, Action finished)
    {
        _lookup = lookup;
        _show = show;
        _target = target;
        _finished = finished;

        _back = NewButton("ui.tour.back", () => { _model.Back(); Render(); });
        _pause = NewButton("ui.tour.pause", TogglePause);
        _next = NewButton("ui.tour.next", () => { _model.Next(); Render(); });
        var skip = NewButton("ui.tour.skip", Finish);

        var buttons = new WrapPanel();
        buttons.Children.Add(_back);
        buttons.Children.Add(_pause);
        buttons.Children.Add(_next);
        buttons.Children.Add(skip);
        var content = new StackPanel();
        content.Children.Add(_title);
        content.Children.Add(_text);
        content.Children.Add(buttons);
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        _title.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        _text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var card = new Border
        {
            Width = 380,
            Padding = new Thickness(18),
            CornerRadius = new System.Windows.CornerRadius(8),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);

        Children.Add(_shade);
        Children.Add(card);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Finish();
        };
        SizeChanged += (_, _) => Cut();
        Loaded += (_, _) =>
        {
            Render();
            _timer.Start();
            _next.Focus();
        };
        Unloaded += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => { if (_model.Tick()) Render(); };
    }

    private Button NewButton(string key, Action action)
    {
        var button = new Button { Margin = new Thickness(0, 0, 8, 8), Content = _lookup(key) };
        button.Click += (_, _) => action();
        return button;
    }

    private void TogglePause()
    {
        _model.IsPaused = !_model.IsPaused;
        _pause.Content = _lookup(_model.IsPaused ? "ui.tour.resume" : "ui.tour.pause");
    }

    private void Render()
    {
        if (_model.IsFinished)
        {
            Finish();
            return;
        }
        var step = _model.Current;
        _show(step);
        _title.Text = $"{_lookup(step.TitleKey)} ({_model.Index + 1}/{TourModel.Steps.Count})";
        _text.Text = _lookup(step.TextKey);
        _back.IsEnabled = _model.CanGoBack;
        // The new page has to be laid out before its menu entry can be measured.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Cut);
    }

    private void Cut()
    {
        var all = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        _shade.Data = _target(this) is { } hole
            ? new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(hole, 6, 6))
            : all;
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        _timer.Stop();
        _model.Skip();
        _finished();
    }
}
