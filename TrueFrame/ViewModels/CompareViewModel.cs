using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>One shown line. Outcome drives the color; Mark and OutcomeText say the same without color.</summary>
public sealed record CompareLine(
    string Label, string Before, string After, string Delta, string Mark, string OutcomeText,
    ComparisonOutcome Outcome)
{
    public string AccessibleText => $"{Label}: {Before}, {After}. {Delta} {OutcomeText}";
}

/// <summary>A read-only side-by-side table.</summary>
public sealed class CompareViewModel : ObservableObject
{
    private readonly UiText _text;
    private string _beforeHeading = "", _afterHeading = "";
    private bool _hasRows;
    private string _changeHeading = "";

    public CompareViewModel(UiText text) => _text = text;

    public ObservableCollection<CompareLine> Lines { get; } = new();
    public bool HasRows { get => _hasRows; private set => SetProperty(ref _hasRows, value); }
    public string BeforeHeading { get => _beforeHeading; private set => SetProperty(ref _beforeHeading, value); }
    public string AfterHeading { get => _afterHeading; private set => SetProperty(ref _afterHeading, value); }
    public string MetricHeading => _text["ui.compare.metric"];
    public string ChangeHeading { get => _changeHeading; private set => SetProperty(ref _changeHeading, value); }
    public string ResultHeading => _text["ui.compare.result"];

    public void Clear()
    {
        Lines.Clear();
        HasRows = false;
    }

    public void Show(IReadOnlyList<ComparisonRow> rows, string beforeHeading, string afterHeading)
    {
        Lines.Clear();
        BeforeHeading = beforeHeading;
        AfterHeading = afterHeading;
        ChangeHeading = _text["ui.compare.change"];
        foreach (var row in rows)
            Lines.Add(new CompareLine(
                _text[row.LabelKey],
                row.ValuesAreKeys ? _text[row.Before] : row.Before,
                row.ValuesAreKeys ? _text[row.After] : row.After,
                row.Delta, Mark(row), _text["ui.compare.outcome." + row.Outcome], row.Outcome));
        HasRows = Lines.Count > 0;
    }

    /// <summary>.trueframe rows. They have no numbers, so the change column stays empty.</summary>
    public void ShowProfiles(IReadOnlyList<ProfileCompareRow> rows, IReadOnlyDictionary<string, string> names,
        string beforeHeading, string afterHeading)
    {
        Lines.Clear();
        BeforeHeading = beforeHeading;
        AfterHeading = afterHeading;
        ChangeHeading = "";
        foreach (var row in rows)
        {
            var section = _text["ui.compare.section." + row.Section];
            var name = row.Section == ProfileSection.Tweak && names.TryGetValue(row.Name, out var shown)
                ? shown : row.Name;
            var mark = row.Outcome switch
            {
                ComparisonOutcome.Same => "=",
                ComparisonOutcome.Unknown => "?",
                _ => "\u2260",
            };
            Lines.Add(new CompareLine(
                name.Length == 0 ? section : $"{section}: {name}", _text[row.LeftKey], _text[row.RightKey], "",
                mark, _text["ui.compare.outcome." + row.Outcome], row.Outcome));
        }
        HasRows = Lines.Count > 0;
    }

    // Arrows show which way the number moved; the color and text say whether that is good.
    private static string Mark(ComparisonRow row) => row.Outcome switch
    {
        ComparisonOutcome.Same => "=",
        ComparisonOutcome.Unknown => "?",
        _ when row.Delta.StartsWith('+') => "\u25B2",
        _ when row.Delta.Length > 0 && row.Delta != ComparisonRows.Missing => "\u25BC",
        ComparisonOutcome.Better => "\u2713",
        ComparisonOutcome.Worse => "!",
        _ => "\u2260",
    };
}
