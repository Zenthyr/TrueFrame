using System.Windows;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record BookmarkRow(Guid Id, string Title, string Detail);

/// <summary>Redo and named bookmarks, shared by Ctrl+Y, the command palette and the Backups page.</summary>
public sealed partial class TweakListViewModel
{
    private AsyncRelayCommand? _redo;

    /// <summary>Re-applies the most recently undone batch. Always asks first.</summary>
    public IAsyncRelayCommand RedoCommand => _redo ??= new(RedoBatchAsync);

    public async Task<(IReadOnlyList<BookmarkRow> Rows, IReadOnlyList<string> Errors)> ReadBookmarksAsync()
    {
        var (engine, list) = await LockedAsync(() => Task.Run(() =>
        {
            var current = _engine ??= createEngine();
            return (current, current.GetBookmarks());
        }));
        var rows = list.Bookmarks.Select(b => new BookmarkRow(b.Id,
            $"{b.Name}  ({b.Time.LocalDateTime:yyyy-MM-dd HH:mm})",
            string.Join(Environment.NewLine, (b.MachineIds ?? Array.Empty<string>())
                .Concat(b.PerUserIds ?? Array.Empty<string>())
                .Select(id => TweakName(engine, id))
                .DefaultIfEmpty(text["ui.bookmark.stock"])))).ToList();
        return (rows, list.Errors);
    }

    public Task SaveBookmarkAsync(string name) => RunBatchAsync(async () =>
    {
        var result = await LockedAsync(() => Task.Run(() => (_engine ??= createEngine()).SaveBookmark(name)));
        BatchStatus = result.Message;
    });

    public Task DeleteBookmarkAsync(BookmarkRow row) => RunBatchAsync(async () =>
    {
        if (!Confirm(text["ui.bookmark.delete.confirm"] + Environment.NewLine + row.Title, text["ui.bookmark.delete"]))
        {
            BatchStatus = "";
            return;
        }
        var result = await LockedAsync(() => Task.Run(() => (_engine ??= createEngine()).DeleteBookmark(row.Id)));
        BatchStatus = result.Message;
    });

    /// <summary>Shows what would change, then restores only after a Yes.</summary>
    public Task RestoreBookmarkAsync(BookmarkRow row) => RunBatchAsync(async () =>
    {
        var (engine, plan) = await LockedAsync(() => Task.Run(() =>
        {
            var current = _engine ??= createEngine();
            return (current, current.PlanBookmark(row.Id));
        }));
        if (plan.Revert.Count + plan.Apply.Count == 0)
        {
            BatchStatus = string.Join(Environment.NewLine, plan.Notes.Prepend(text["ui.bookmark.nochange"]));
            return;
        }
        var lines = new List<string> { text["ui.bookmark.restore.confirm"] + " " + row.Title };
        void Section(string key, IReadOnlyList<string> ids)
        {
            if (ids.Count == 0) return;
            lines.Add("");
            lines.Add(text[key]);
            lines.AddRange(ids.Select(id => TweakName(engine, id)));
        }
        Section("ui.bookmark.list.revert", plan.Revert);
        Section("ui.bookmark.list.apply", plan.Apply);
        if (plan.Notes.Count > 0) lines.Add("");
        lines.AddRange(plan.Notes);
        if (!Confirm(string.Join(Environment.NewLine, lines), text["ui.bookmark.restore"]))
        {
            BatchStatus = "";
            return;
        }
        BatchStatus = text["ui.bookmark.working"];
        var result = await LockedAsync(() => engine.RestoreBookmarkAsync(row.Id));
        ShowResults(engine, "ui.bookmark.done", result.Results, result.Notes);
    });

    private Task RedoBatchAsync() => RunBatchAsync(async () =>
    {
        var (engine, history) = await LockedAsync(() => Task.Run(() =>
        {
            var current = _engine ??= createEngine();
            return (current, current.GetRedoHistory());
        }));
        var batch = history.Batches.FirstOrDefault();
        if (batch is null)
        {
            BatchStatus = string.Join(Environment.NewLine, history.Errors.Prepend(text["ui.redo.nothing"]));
            return;
        }
        var question = text["ui.redo.confirm"] + Environment.NewLine + Environment.NewLine + Names(engine, batch);
        if (!Confirm(question, text["ui.redo.button"]))
        {
            BatchStatus = "";
            return;
        }
        BatchStatus = text["ui.bookmark.working"];
        var result = await LockedAsync(() => engine.RedoAsync());
        ShowResults(engine, "ui.redo.done", result.Results, result.Errors);
    });

    private static bool Confirm(string question, string title) =>
        MessageBox.Show(question, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            == MessageBoxResult.Yes;

    private string TweakName(TweakEngineService engine, string id) =>
        engine.Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak ? text[tweak.NameKey] : id;

    private void ShowResults(TweakEngineService engine, string doneKey, IReadOnlyList<TweakResult> results,
        IReadOnlyList<string> notes)
    {
        var lines = new List<string> { $"{text[doneKey]} {results.Count(r => r.Success)}/{results.Count}." };
        foreach (var item in results)
        {
            if (!item.Success) lines.Add($"{TweakName(engine, item.Id)}: {item.Message}");
            else if (engine.Tweaks.FirstOrDefault(t => t.Id == item.Id)?.RequiresReboot == true)
                ToggleRebootPending(item.Id);
        }
        lines.AddRange(notes);
        BatchStatus = string.Join(Environment.NewLine, lines);
    }
}
