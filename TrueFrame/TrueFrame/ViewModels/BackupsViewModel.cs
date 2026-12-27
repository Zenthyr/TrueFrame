using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record SnapshotRow(string Id, string Title, string Detail);

/// <summary>Backups page: saved pre-change values, single revert, Restore All Stock and restore points.</summary>
public sealed class BackupsViewModel : ObservableObject
{
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly RestorePointService _restorePoints = new();
    private readonly UiText _text;
    private string _status = "", _empty = "";
    private bool _busy, _visible;
    private int _historyRequest;
    private string _historyMessage = "";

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
        // Ctrl+Z and the palette can change the snapshot while this page is open.
        tweakList.BatchFinished += () => { if (_visible && !_busy) Reload(); };
    }

    public TweakListViewModel Tweaks { get; }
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

    private Task UndoAsync(UndoRow? row) => row is null ? Task.CompletedTask : RunAsync(async () =>
    {
        await Tweaks.UndoCommand.ExecuteAsync(row);
        Status = Tweaks.BatchStatus;
    });

    private void Reload()
    {
        _ = LoadHistoryAsync(); // handles its own errors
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
    }
}
