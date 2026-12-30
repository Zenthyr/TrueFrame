using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Backups page: side-by-side .trueframe comparison. Nothing is applied or saved.</summary>
public sealed partial class BackupsViewModel
{
    private string _compareSummary = "";

    public CompareViewModel CompareTable { get; }
    public IAsyncRelayCommand CompareWithPcCommand { get; }
    public IAsyncRelayCommand CompareFilesCommand { get; }
    public string CompareSummary { get => _compareSummary; private set => SetProperty(ref _compareSummary, value); }
    public string CompareHeading => _text["ui.profile.compare"];
    public string CompareNote => _text["ui.profile.compare.note"];
    public string CompareWithPcText => _text["ui.profile.compare.pc"];
    public string CompareFilesText => _text["ui.profile.compare.files"];

    private Task CompareWithPcAsync() =>
        PickProfile("ui.profile.compare.pick") is { } picked ? CompareWithPcAsync(picked) : Task.CompletedTask;

    /// <summary>Also used by drag-and-drop. Read-only.</summary>
    public Task CompareWithPcAsync(string path) => RunAsync(async () =>
    {
        ClearComparison();
        var comparison = await Tweaks.CompareProfileAsync(path, Profiles());
        ShowComparison(comparison, FileTitle(path),
            $"{_text["ui.profile.compare.thispc"]} ({DateTime.Now:HH:mm})");
    });

    private Task CompareFilesAsync() => RunAsync(async () =>
    {
        var first = PickProfile("ui.profile.compare.first");
        if (first is null) return;
        var second = PickProfile("ui.profile.compare.second");
        if (second is null) return;
        ClearComparison();
        var comparison = await Tweaks.CompareProfileFilesAsync(first, second);
        ShowComparison(comparison, FileTitle(first), FileTitle(second));
    });

    private string? PickProfile(string titleKey)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = ProfileFilter, CheckFileExists = true, Title = _text[titleKey]
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static string FileTitle(string path) => ProfileDiff.Clean(System.IO.Path.GetFileName(path));

    private void ClearComparison()
    {
        CompareTable.Clear();
        CompareSummary = "";
    }

    private void ShowComparison(ProfileComparison comparison, string before, string after)
    {
        var rows = comparison.Result.Rows;
        CompareTable.ShowProfiles(rows, comparison.Names, before, after);
        var summary = string.Format(_text["ui.profile.compare.summary"],
            rows.Count(r => r.Outcome == ComparisonOutcome.Same), comparison.Result.Differences,
            comparison.Result.Unknown);
        CompareSummary = string.Join(Environment.NewLine, comparison.Errors.Prepend(summary));
        Status = "";
    }
}
