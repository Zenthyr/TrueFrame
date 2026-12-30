using System.IO;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>A dropped file opens the matching page with the file filled in. Nothing is applied or run.</summary>
public sealed partial class ShellViewModel
{
    // Indexes into the page list, as used by OpenPageCommand.
    private const string NetworkPage = "4", BenchmarksPage = "7", BackupsPage = "9", ToolsPage = "10";

    /// <summary>Set at startup; opens the chooser for a dropped program.</summary>
    public Action<string>? ProgramDropped { get; set; }

    public void FillQos(string path)
    {
        OpenPage(NetworkPage);
        GameQos.ProgramPath = path;
        StatusText = _text["ui.drop.program"];
    }

    public async Task HandleDropAsync(IReadOnlyList<string>? paths)
    {
        var drop = DropRouter.Route(paths);
        if (drop.Refusal != DropRefusal.None)
        {
            StatusText = _text[drop.Refusal == DropRefusal.TooMany ? "ui.drop.toomany" : "ui.drop.unsupported"];
            return;
        }
        if (IsBusy || Tools.Iso.IsBusy)
        {
            StatusText = _text["ui.drop.busy"];
            return;
        }
        if (!File.Exists(drop.Path))
        {
            StatusText = _text["ui.drop.missing"];
            return;
        }
        switch (drop.Kind)
        {
            case DropKind.Program:
                StatusText = "";
                ProgramDropped?.Invoke(drop.Path);
                break;
            case DropKind.Profile:
                OpenPage(BackupsPage);
                StatusText = _text["ui.drop.profile"];
                await Backups.CompareWithPcAsync(drop.Path);
                break;
            case DropKind.CaptureCsv:
                OpenPage(BenchmarksPage);
                StatusText = _text["ui.drop.csv"];
                await Benchmarks.ImportFileAsync(drop.Path);
                break;
            case DropKind.DiskImage:
                OpenPage(ToolsPage);
                Tools.IsoOpen = true;
                Tools.Iso.Source = drop.Path;
                StatusText = _text["ui.drop.iso"];
                break;
        }
    }
}
