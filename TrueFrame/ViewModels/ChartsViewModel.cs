using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record ChartLine(string Label, IReadOnlyList<ChartPoint> Points);
/// <summary>Summary repeats the latest values as text, so a chart never relies on color alone.</summary>
public sealed record ChartCard(string Title, string Unit, ChartKind Kind, IReadOnlyList<ChartLine> Lines,
    string Summary, bool HasData);

/// <summary>Benchmarks page: charts of the local history. Nothing leaves the PC.</summary>
public sealed class ChartsViewModel : ObservableObject
{
    private const int MaxLines = 8;

    private readonly Func<ChartSet> _build;
    private readonly UiText _text;
    private string _status = "", _changes = "";
    private bool _busy;

    public ChartsViewModel(Func<ChartSet> build, UiText text)
    {
        _build = build;
        _text = text;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !_busy);
    }

    public ObservableCollection<ChartCard> Cards { get; } = new();
    public IAsyncRelayCommand RefreshCommand { get; }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Changes { get => _changes; private set => SetProperty(ref _changes, value); }
    public string Heading => _text["ui.charts.heading"];
    public string Note => _text["ui.charts.note"];
    public string RefreshText => _text["ui.charts.refresh"];
    public string RefreshTip => _text["ui.charts.refresh.tip"];

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshCommand.NotifyCanExecuteChanged();
        Status = _text["ui.charts.working"];
        try
        {
            var set = await Task.Run(_build);
            Cards.Clear();
            foreach (var data in new[] { set.Fps, set.Bisect, set.Thermal, set.Ping, set.Loss })
                Cards.Add(Card(data));
            Changes = set.Changes.Count == 0 ? "" : _text["ui.charts.changes"] + Environment.NewLine +
                string.Join(Environment.NewLine, set.Changes.Select(c => string.Format(_text["ui.charts.change"],
                    c.Game, c.FromLabel, c.ToLabel, c.Delta.AverageFpsPercent, c.Delta.Low1Percent)));
            Status = "";
        }
        catch (Exception ex) // history files are user-writable; a bad one must not close the app
        {
            Status = ex.Message;
        }
        finally
        {
            _busy = false;
            RefreshCommand.NotifyCanExecuteChanged();
        }
    }

    private ChartCard Card(ChartData data)
    {
        // Newest first, so the cap drops the histories that have not changed for longest.
        var lines = data.Series
            .OrderByDescending(s => s.Points[^1].Time)
            .Take(MaxLines)
            .Select(s => new ChartLine($"{s.Group} {_text[s.MetricKey]}".Trim(), s.Points))
            .ToList();
        var summary = lines.Select(l => string.Format(_text["ui.charts.latest"], l.Label, l.Points[^1].Value,
            data.Unit, l.Points[^1].Time)).ToList();
        if (data.Series.Count > MaxLines)
            summary.Add(string.Format(_text["ui.charts.more"], MaxLines, data.Series.Count));
        if (data.Problem is not null) summary.Add(data.Problem);
        else if (lines.Count == 0) summary.Add(_text["ui.charts.empty"]);
        return new(_text[data.TitleKey], data.Unit, data.Kind, lines,
            string.Join(Environment.NewLine, summary), lines.Count > 0);
    }
}
