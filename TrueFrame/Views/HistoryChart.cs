using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using TrueFrame.Services;
using TrueFrame.ViewModels;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using ToolTip = System.Windows.Controls.ToolTip;

namespace TrueFrame.Views;

/// <summary>Small line or grouped-bar chart. Series differ by color, dash pattern and marker shape.</summary>
public sealed class HistoryChart : FrameworkElement
{
    private const double PlotHeight = 180, Left = 52, Top = 14, Bottom = 22, LegendRow = 18;

    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(nameof(Card),
        typeof(ChartCard), typeof(HistoryChart), new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(nameof(GridBrush),
        typeof(Brush), typeof(HistoryChart), new FrameworkPropertyMetadata(Brushes.Gray,
            FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(HistoryChart), new FrameworkPropertyMetadata(Brushes.Gray,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    private static readonly Brush[] Colors =
    [
        Frozen(0x38, 0xBD, 0xF8), Frozen(0xF5, 0x9E, 0x0B), Frozen(0x22, 0xC5, 0x5E), Frozen(0xF4, 0x72, 0xB6),
        Frozen(0xA7, 0x8B, 0xFA), Frozen(0xEA, 0xB3, 0x08), Frozen(0x2D, 0xD4, 0xBF), Frozen(0xF8, 0x71, 0x71),
    ];

    private readonly List<(Point Position, string Text)> _hits = new();
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };

    public ChartCard? Card
    {
        get => (ChartCard?)GetValue(CardProperty);
        set => SetValue(CardProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        int lines = Card?.Lines.Count ?? 0;
        return new Size(width, lines == 0 ? 0 : PlotHeight + Bottom + lines * LegendRow);
    }

    protected override void OnRender(DrawingContext dc)
    {
        _hits.Clear();
        var card = Card;
        if (card is null || card.Lines.Count == 0 || ActualWidth <= Left + 20) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // lets the mouse be tracked

        var points = card.Lines.SelectMany(l => l.Points).ToList();
        if (points.Count == 0) return;
        double low = points.Min(p => p.Value), high = points.Max(p => p.Value);
        if (card.Kind == ChartKind.Bar || card.Unit == "%") low = Math.Min(0, low);
        if (high - low < 1e-9) { high += 1; low = Math.Max(0, low - 1); }

        double right = ActualWidth - 8, floor = PlotHeight, width = right - Left;
        double Y(double value) => floor - (value - low) / (high - low) * (floor - Top);
        var grid = new Pen(GridBrush, 1);
        for (int i = 0; i <= 4; i++)
        {
            double value = low + (high - low) * i / 4, y = Y(value);
            dc.DrawLine(grid, new Point(Left, y), new Point(right, y));
            Text(dc, value.ToString("0.#", CultureInfo.CurrentCulture), new Point(0, y - 8));
        }

        if (card.Kind == ChartKind.Bar) Bars(dc, card, width, floor, Y);
        else Lines(dc, card, width, Y);

        var first = points.Min(p => p.Time);
        var last = points.Max(p => p.Time);
        Text(dc, first.ToString("d", CultureInfo.CurrentCulture), new Point(Left, floor + 4));
        if (last.Date != first.Date)
        {
            var label = Format(last.ToString("d", CultureInfo.CurrentCulture));
            dc.DrawText(label, new Point(right - label.Width, floor + 4));
        }

        for (int i = 0; i < card.Lines.Count; i++)
        {
            double y = PlotHeight + Bottom + i * LegendRow + LegendRow / 2;
            var brush = Colors[i % Colors.Length];
            dc.DrawLine(Stroke(i), new Point(Left, y), new Point(Left + 24, y));
            Marker(dc, i, brush, new Point(Left + 12, y));
            Text(dc, card.Lines[i].Label, new Point(Left + 32, y - 8));
        }
    }

    private void Lines(DrawingContext dc, ChartCard card, double width, Func<double, double> y)
    {
        var all = card.Lines.SelectMany(l => l.Points).ToList();
        long start = all.Min(p => p.Time).Ticks, span = all.Max(p => p.Time).Ticks - start;
        double X(DateTime time) => span == 0 ? Left + width / 2 : Left + 6 + (time.Ticks - start) / (double)span * (width - 12);
        for (int i = 0; i < card.Lines.Count; i++)
        {
            var pen = Stroke(i);
            Point? previous = null;
            foreach (var point in card.Lines[i].Points)
            {
                var here = new Point(X(point.Time), y(point.Value));
                if (previous is { } from) dc.DrawLine(pen, from, here);
                Marker(dc, i, Colors[i % Colors.Length], here);
                _hits.Add((here, Describe(card, card.Lines[i], point)));
                previous = here;
            }
        }
    }

    private void Bars(DrawingContext dc, ChartCard card, double width, double floor, Func<double, double> y)
    {
        var runs = card.Lines.SelectMany(l => l.Points).Select(p => p.Time).Distinct().Order().ToList();
        double group = width / runs.Count, bar = Math.Max(2, Math.Min(28, group * 0.8 / card.Lines.Count));
        for (int i = 0; i < card.Lines.Count; i++)
        {
            foreach (var point in card.Lines[i].Points)
            {
                double x = Left + runs.IndexOf(point.Time) * group + (group - bar * card.Lines.Count) / 2 + i * bar;
                double top = y(point.Value);
                var area = new Rect(x, top, Math.Max(1, bar - 2), Math.Max(0, floor - top));
                dc.DrawRectangle(Colors[i % Colors.Length], null, area);
                var middle = new Point(x + bar / 2, top);
                if (point.Value > 0) Marker(dc, i, Colors[i % Colors.Length], new Point(middle.X, top - 6));
                _hits.Add((middle, Describe(card, card.Lines[i], point)));
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var mouse = e.GetPosition(this);
        var nearest = _hits.OrderBy(h => (h.Position - mouse).LengthSquared).FirstOrDefault();
        if (nearest.Text is null || (nearest.Position - mouse).Length > 24)
        {
            _tip.IsOpen = false;
            return;
        }
        if (!Equals(_tip.Content, nearest.Text))
        {
            _tip.IsOpen = false; // reopen at the new mouse position
            _tip.Content = nearest.Text;
        }
        _tip.IsOpen = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _tip.IsOpen = false;
    }

    private static string Describe(ChartCard card, ChartLine line, ChartPoint point) =>
        $"{line.Label}\n{point.Value.ToString("0.##", CultureInfo.CurrentCulture)} {card.Unit}\n" +
        point.Time.ToString("g", CultureInfo.CurrentCulture) +
        (point.Detail.Length > 0 ? "\n" + point.Detail : "");

    private static Pen Stroke(int index) => new(Colors[index % Colors.Length], 2)
    {
        DashStyle = (index % 4) switch
        {
            1 => DashStyles.Dash,
            2 => DashStyles.Dot,
            3 => DashStyles.DashDot,
            _ => DashStyles.Solid,
        },
    };

    // Eight series: four shapes, filled for the first four and hollow for the rest.
    private static void Marker(DrawingContext dc, int index, Brush brush, Point at)
    {
        var fill = index % 8 < 4 ? brush : null;
        var pen = new Pen(brush, 1.5);
        switch (index % 4)
        {
            case 0:
                dc.DrawEllipse(fill, pen, at, 3.5, 3.5);
                break;
            case 1:
                dc.DrawRectangle(fill, pen, new Rect(at.X - 3.5, at.Y - 3.5, 7, 7));
                break;
            case 2:
                Polygon(dc, fill, pen, new(at.X, at.Y - 4.5), new(at.X + 4.5, at.Y + 3.5), new(at.X - 4.5, at.Y + 3.5));
                break;
            default:
                Polygon(dc, fill, pen, new(at.X, at.Y - 4.5), new(at.X + 4.5, at.Y), new(at.X, at.Y + 4.5),
                    new(at.X - 4.5, at.Y));
                break;
        }
    }

    private static void Polygon(DrawingContext dc, Brush? fill, Pen pen, params Point[] corners)
    {
        var shape = new StreamGeometry();
        using (var context = shape.Open())
        {
            context.BeginFigure(corners[0], isFilled: true, isClosed: true);
            context.PolyLineTo(corners[1..], isStroked: true, isSmoothJoin: false);
        }
        shape.Freeze();
        dc.DrawGeometry(fill, pen, shape);
    }

    private FormattedText Format(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        11, Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void Text(DrawingContext dc, string text, Point at) => dc.DrawText(Format(text), at);

    private static Brush Frozen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
