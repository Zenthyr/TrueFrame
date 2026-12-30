using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record SnapshotRow(string Id, string Title, string Detail);

/// <summary>Backups page: saved pre-change values, single revert, Restore All Stock and restore points.</summary>
public sealed partial class BackupsViewModel : ObservableObject
{
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly RestorePointService _restorePoints = new();
    private readonly UiText _text;
    private string _status = "", _empty = "";
    private bool _busy, _visible;
    private int _historyRequest;
    private string _historyMessage = "", _bookmarkMessage = "", _bookmarkName = "";
    private int _bookmarkRequest;

    public BackupsViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _backup = backup;
        _privileges = privileges;
        Tweaks = tweakList;
        _text = text;
        RevertCommand = new AsyncRelayCommand<SnapshotRow>(RevertAsync, _ => !_busy);
        RestoreAllCommand = new AsyncRelayCommand(RestoreAllAsync, () => !_busy);
        PointCommand = new AsyncRelayCommand(CreatePointAsync, () => !_busy && privileges.CanWriteMachine);
        RefreshCommand = new RelayCommand(Reload, () => !_busy);
        UndoCommand = new AsyncRelayCommand<UndoRow>(UndoAsync, _ => !_busy);
        RedoCommand = new AsyncRelayCommand(() => RunAsync(async () =>
        {
            await Tweaks.RedoCommand.ExecuteAsync(null);
            Status = Tweaks.BatchStatus;
        }), () => !_busy);
        SaveBookmarkCommand = new AsyncRelayCommand(() => RunAsync(async () =>
        {
            await Tweaks.SaveBookmarkAsync(BookmarkName);
            Status = Tweaks.BatchStatus;
        }), () => !_busy);
        RestoreBookmarkCommand = new AsyncRelayCommand<BookmarkRow>(row => row is null ? Task.CompletedTask
            : RunAsync(async () =>
            {
                await Tweaks.RestoreBookmarkAsync(row);
                Status = Tweaks.BatchStatus;
            }), _ => !_busy);
        DeleteBookmarkCommand = new AsyncRelayCommand<BookmarkRow>(row => row is null ? Task.CompletedTask
            : RunAsync(async () =>
            {
                await Tweaks.DeleteBookmarkAsync(row);
                Status = Tweaks.BatchStatus;
            }), _ => !_busy);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => !_busy);
        RecoveryCommand = new AsyncRelayCommand(() => RunAsync(SaveRecoverySheetAsync), () => !_busy);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => !_busy);
        CompareTable = new CompareViewModel(text);
        CompareWithPcCommand = new AsyncRelayCommand(() => CompareWithPcAsync(), () => !_busy);
        CompareFilesCommand = new AsyncRelayCommand(CompareFilesAsync, () => !_busy);
        // Ctrl+Z, Ctrl+Y and the palette can change the snapshot while this page is open.
        tweakList.BatchFinished += () => { if (_visible && !_busy) Reload(); };
    }

    public TweakListViewModel Tweaks { get; }
    public IAsyncRelayCommand RecoveryCommand { get; }
    public string RecoveryText => _text["ui.recovery.button"];

    private async Task SaveRecoverySheetAsync()
    {
        try
        {
            var file = await Task.Run(() => RecoverySheet.Save(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                RecoverySheet.Build(Environment.ProcessPath ?? "TrueFrame.exe",
                    Environment.GetCommandLineArgs().Contains(PortableMode.Switch, StringComparer.OrdinalIgnoreCase),
                    _privileges.IsElevated, _backup.GetEntries(), DateTimeOffset.Now)));
            Status = string.Format(_text["ui.recovery.done"], file);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            Status = ex.Message;
        }
    }
    public bool IsBusy => _busy;
    public string LockReason => _privileges.CanWriteMachine ? "" : _text["ui.backups.limited"];
    public ObservableCollection<SnapshotRow> Rows { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Empty { get => _empty; private set => SetProperty(ref _empty, value); }

    public IAsyncRelayCommand<SnapshotRow> RevertCommand { get; }
    public IAsyncRelayCommand RestoreAllCommand { get; }
    public IAsyncRelayCommand PointCommand { get; }
    public IRelayCommand RefreshCommand { get; }

    public ObservableCollection<UndoRow> History { get; } = new();
    public IAsyncRelayCommand<UndoRow> UndoCommand { get; }
    public string HistoryMessage { get => _historyMessage; private set => SetProperty(ref _historyMessage, value); }
    public string HistoryHeading => _text["ui.undo.heading"];
    public string HistoryNote => _text["ui.undo.note"];
    public string UndoText => _text["ui.undo.button"];

    public IAsyncRelayCommand RedoCommand { get; }
    public string RedoText => _text["ui.redo.button"];

    public ObservableCollection<BookmarkRow> Bookmarks { get; } = new();
    public IAsyncRelayCommand SaveBookmarkCommand { get; }
    public IAsyncRelayCommand<BookmarkRow> RestoreBookmarkCommand { get; }
    public IAsyncRelayCommand<BookmarkRow> DeleteBookmarkCommand { get; }
    public string BookmarkName { get => _bookmarkName; set => SetProperty(ref _bookmarkName, value); }
    public string BookmarkMessage { get => _bookmarkMessage; private set => SetProperty(ref _bookmarkMessage, value); }
    public string BookmarkHeading => _text["ui.bookmark.heading"];
    public string BookmarkNote => _text["ui.bookmark.note"];
    public string BookmarkNameLabel => _text["ui.bookmark.name"];
    public string BookmarkSaveText => _text["ui.bookmark.save"];
    public string BookmarkRestoreText => _text["ui.bookmark.restore"];
    public string BookmarkDeleteText => _text["ui.bookmark.delete"];

    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand ImportCommand { get; }
    public string ExportText => _text["ui.profile.export"];
    public string ImportText => _text["ui.profile.import"];

    public string Heading => _text["ui.backups.heading"];
    public string Note => _text["ui.backups.note"];
    public string RevertText => _text["ui.backups.revert"];
    public string RestoreAllText => Tweaks.RestoreAllText;
    public string PointText => _text["ui.backups.point"];
    public string RefreshText => _text["ui.gpu.refresh"];

    public void Show(string pageId)
    {
        _visible = pageId == "backups";
        if (_visible && !_busy) Reload();
    }

    private async Task LoadHistoryAsync()
    {
        int request = ++_historyRequest;
        try
        {
            var (rows, errors) = await Tweaks.ReadUndoHistoryAsync();
            if (request != _historyRequest) return;
            History.Clear();
            foreach (var row in rows) History.Add(row);
            HistoryMessage = errors.Count > 0 ? string.Join(Environment.NewLine, errors)
                : rows.Count == 0 ? _text["ui.undo.empty"] : "";
        }
        catch (Exception ex)
        {
            if (request != _historyRequest) return;
            History.Clear();
            HistoryMessage = ex.Message;
        }
    }

    private async Task LoadBookmarksAsync()
    {
        int request = ++_bookmarkRequest;
        try
        {
            var (rows, errors) = await Tweaks.ReadBookmarksAsync();
            if (request != _bookmarkRequest) return;
            Bookmarks.Clear();
            foreach (var row in rows) Bookmarks.Add(row);
            BookmarkMessage = errors.Count > 0 ? string.Join(Environment.NewLine, errors)
                : rows.Count == 0 ? _text["ui.bookmark.empty"] : "";
        }
        catch (Exception ex)
        {
            if (request != _bookmarkRequest) return;
            Bookmarks.Clear();
            BookmarkMessage = ex.Message;
        }
    }

    private const string ProfileFilter = "TrueFrame profile (*.trueframe)|*.trueframe";

    private ProfileStoreService Profiles() => new(_backup.UserStoreDirectory, _privileges);

    private Task ExportAsync() => RunAsync(async () =>
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = ProfileFilter, FileName = "my-setup.trueframe" };
        if (dialog.ShowDialog() != true) return;
        await Tweaks.ExportProfileAsync(dialog.FileName, Profiles());
        Status = Tweaks.BatchStatus;
    });

    private Task ImportAsync() => RunAsync(async () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = ProfileFilter, CheckFileExists = true };
        if (dialog.ShowDialog() != true) return;
        await Tweaks.ImportProfileAsync(dialog.FileName, Profiles());
        Status = Tweaks.BatchStatus;
    });

    private Task UndoAsync(UndoRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await Tweaks.UndoCommand.ExecuteAsync(row);
        Status = Tweaks.BatchStatus;
    });

    private void Reload()
    {
        _ = LoadHistoryAsync(); // handles its own errors
        _ = LoadBookmarksAsync(); // handles its own errors
        try
        {
            var rows = _backup.GetEntries()
                .SelectMany(entry => entry.Owners.Select(owner => (Owner: owner, Entry: entry)))
                .GroupBy(pair => pair.Owner)
                .OrderBy(group => group.Key)
                .Select(group => new SnapshotRow(group.Key, $"{group.Key} ({group.Count()})",
                    string.Join(Environment.NewLine, group.Select(pair => Describe(pair.Entry)))))
                .ToList();
            Rows.Clear();
            foreach (var row in rows) Rows.Add(row);
            Empty = rows.Count == 0 ? _text["ui.backups.empty"] : "";
        }
        catch (Exception ex)
        {
            Rows.Clear();
            Empty = "";
            Status = ex.Message;
        }
    }

    private string Describe(SnapshotEntry entry)
    {
        var before = !entry.ExistedBefore ? _text["ui.backups.absent"] : entry.Value?.ToString() ?? "";
        return $"{entry.Type}: {entry.Path} {entry.Name}. {_text["ui.backups.before"]} {before}";
    }

    private Task RevertAsync(SnapshotRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await Tweaks.WriteLock.WaitAsync();
        try
        {
            var errors = await Task.Run(() => _backup.Revert(row.Id));
            Status = errors.Count == 0 ? _text["ui.gpu.reverted"] : string.Join(Environment.NewLine, errors);
        }
        finally { Tweaks.WriteLock.Release(); }
    });

    // Reuses the tweak pages' flow: confirmation, watcher stop, full restore and reboot tracking.
    private Task RestoreAllAsync() => RunAsync(async () =>
    {
        await Tweaks.RestoreAllCommand.ExecuteAsync(null);
        Status = Tweaks.BatchStatus;
    });

    private Task CreatePointAsync() => RunAsync(async () =>
    {
        Status = _text["ui.bench.working"];
        var created = await _restorePoints.CreateAsync("TrueFrame: manual restore point");
        Status = _text[created ? "ui.backups.point.done" : "ui.backups.point.failed"];
    });

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || Tweaks.IsBusy) return;
        _busy = true;
        Notify();
        try { await action(); }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally
        {
            _busy = false;
            Reload();
            Notify();
        }
    }

    private void Notify()
    {
        RevertCommand.NotifyCanExecuteChanged();
        RestoreAllCommand.NotifyCanExecuteChanged();
        PointCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        SaveBookmarkCommand.NotifyCanExecuteChanged();
        RestoreBookmarkCommand.NotifyCanExecuteChanged();
        DeleteBookmarkCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        RecoveryCommand.NotifyCanExecuteChanged();
        ImportCommand.NotifyCanExecuteChanged();
        CompareWithPcCommand.NotifyCanExecuteChanged();
        CompareFilesCommand.NotifyCanExecuteChanged();
    }
}
