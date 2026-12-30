using System.Windows;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record UndoRow(Guid Id, string Title, string Detail);

/// <summary>Batch undo, shared by Ctrl+Z, the command palette and the Backups page.</summary>
public sealed partial class TweakListViewModel
{
    private AsyncRelayCommand<UndoRow>? _undo;

    /// <summary>Undoes the given batch, or the newest one when the parameter is null. Always asks first.</summary>
    public IAsyncRelayCommand<UndoRow> UndoCommand => _undo ??= new(UndoBatchAsync);

    /// <summary>Raised after any window-wide action, so other pages can reload.</summary>
    public event Action? BatchFinished;

    public async Task<(IReadOnlyList<UndoRow> Rows, IReadOnlyList<string> Errors)> ReadUndoHistoryAsync()
    {
        var (engine, history) = await LoadHistoryAsync();
        var rows = history.Batches.Select(b => new UndoRow(b.Id,
            $"{b.Time.LocalDateTime:yyyy-MM-dd HH:mm}  ({b.TweakIds.Count} {text["ui.undo.count"]})",
            Names(engine, b))).ToList();
        return (rows, history.Errors);
    }

    private Task<(TweakEngineService, UndoHistory)> LoadHistoryAsync() => LockedAsync(() => Task.Run(() =>
    {
        var engine = _engine ??= createEngine();
        return (engine, engine.GetUndoHistory());
    }));

    private string Names(TweakEngineService engine, UndoBatch batch) => string.Join(Environment.NewLine,
        batch.TweakIds.Select(id => Name(engine, id)));

    private string Name(TweakEngineService engine, string id) =>
        id == DisplayLayoutSwitcher.TweakId ? text["ui.undo.displayLayout"]
        : FsoService.Owns(id)
            ? $"{text["ui.fso.name"]}: {System.IO.Path.GetFileName(id[FsoService.OwnerPrefix.Length..])}"
        : TweakEngineService.IsReset(id) ? $"{text["ui.undo.knownGood"]}: {engine.SettingLabel(id)}"
        : engine.Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak ? text[tweak.NameKey] : id;

    private Task UndoBatchAsync(UndoRow? row) => RunBatchAsync(async () =>
    {
        var (engine, history) = await LoadHistoryAsync();
        var batch = row is null ? history.Batches.FirstOrDefault()
            : history.Batches.FirstOrDefault(b => b.Id == row.Id);
        if (batch is null)
        {
            BatchStatus = string.Join(Environment.NewLine, history.Errors.Prepend(text["ui.undo.nothing"]));
            return;
        }
        var question = text["ui.undo.confirm"] + Environment.NewLine + Environment.NewLine + Names(engine, batch);
        if (MessageBox.Show(question, text["ui.undo.button"], MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            BatchStatus = "";
            return;
        }
        BatchStatus = text["ui.tweaks.reverting"] + "…";
        var result = await LockedAsync(() => engine.UndoAsync(batch.Id));
        var lines = new List<string>
        {
            $"{text["ui.undo.done"]} {result.Results.Count(r => r.Success)}/{result.Results.Count}."
        };
        foreach (var item in result.Results)
        {
            var tweak = engine.Tweaks.FirstOrDefault(t => t.Id == item.Id);
            if (!item.Success) lines.Add($"{Name(engine, item.Id)}: {item.Message}");
            else if (tweak?.RequiresReboot == true) ToggleRebootPending(item.Id);
        }
        lines.AddRange(result.Errors);
        BatchStatus = string.Join(Environment.NewLine, lines);
    });
}
