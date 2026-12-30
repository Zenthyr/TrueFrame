using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed class KnownGoodRowViewModel(KnownGoodResetRow row, string title, string setting, string change,
    string note, Action selectionChanged) : ObservableObject
{
    private bool _selected;

    public KnownGoodResetRow Row { get; } = row;
    public string Title { get; } = title;
    public string Setting { get; } = setting;
    public string Change { get; } = change;
    public string Note { get; } = note;
    public bool CanSelect => Row.Action != KnownGoodResetAction.Blocked;
    public bool IsSelected
    {
        get => _selected;
        set { if (SetProperty(ref _selected, value && CanSelect)) selectionChanged(); }
    }
}

/// <summary>Backups page: save a known-good baseline, see what differs, reset the selected rows, undo.</summary>
public sealed class KnownGoodViewModel : ObservableObject
{
    private readonly KnownGoodService _knownGood;
    private readonly KnownGoodResetService _reset;
    private readonly UiText _text;
    private readonly Func<string, string> _tweakName;
    private readonly Func<string, bool> _confirm;
    private string _status = "", _summary = "";
    private bool _busy;

    public KnownGoodViewModel(KnownGoodService knownGood, KnownGoodResetService reset, UiText text,
        Func<string, string> tweakName, Func<string, bool> confirm)
    {
        _knownGood = knownGood;
        _reset = reset;
        _text = text;
        _tweakName = tweakName;
        _confirm = confirm;
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !_busy);
        CompareCommand = new AsyncRelayCommand(CompareAsync, () => !_busy);
        ResetCommand = new AsyncRelayCommand(ResetAsync, () => !_busy && Rows.Any(r => r.IsSelected));
        UndoCommand = new AsyncRelayCommand<KnownGoodUndoRow>(UndoAsync, row => !_busy && row is not null);
        UndoAllCommand = new AsyncRelayCommand(UndoAllAsync, () => !_busy && Undoable.Count > 0);
    }

    public ObservableCollection<KnownGoodRowViewModel> Rows { get; } = new();
    public ObservableCollection<KnownGoodUndoRow> Undoable { get; } = new();
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand CompareCommand { get; }
    public IAsyncRelayCommand ResetCommand { get; }
    public IAsyncRelayCommand<KnownGoodUndoRow> UndoCommand { get; }
    public IAsyncRelayCommand UndoAllCommand { get; }

    public bool IsBusy => _busy;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public string Heading => _text["ui.knowngood.heading"];
    public string Note => _text["ui.knowngood.note"];
    public string SaveText => _text["ui.knowngood.save"];
    public string SaveTip => _text["ui.knowngood.save.tip"];
    public string CompareText => _text["ui.knowngood.compare"];
    public string CompareTip => _text["ui.knowngood.compare.tip"];
    public string ResetText => _text["ui.knowngood.reset"];
    public string ResetTip => _text["ui.knowngood.reset.tip"];
    public string UndoHeading => _text["ui.knowngood.undo.heading"];
    public string UndoText => _text["ui.knowngood.undo"];
    public string UndoAllText => _text["ui.knowngood.undoall"];

    /// <summary>Called when the page opens. A compare runs only when the person asks.</summary>
    public void Refresh()
    {
        if (_busy) return;
        try { Fill(_reset.Undoable()); }
        catch (Exception ex) { Status = ex.Message; } // an unreadable snapshot must not stop the page
    }

    private Task SaveAsync()
    {
        if (!_confirm(_text["ui.knowngood.save.confirm"])) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            var result = await Task.Run(() => _knownGood.Save());
            Rows.Clear();
            Summary = "";
            var lines = new List<string>
            {
                result.Success ? string.Format(_text["ui.knowngood.saved"], result.Saved) : result.Message
            };
            if (result.Unread.Count > 0)
            {
                lines.Add(string.Format(_text["ui.knowngood.unread"], result.Unread.Count));
                lines.AddRange(result.Unread);
            }
            Status = string.Join(Environment.NewLine, lines);
        });
    }

    private Task CompareAsync() => RunAsync(async () =>
    {
        await LoadAsync();
        Status = "";
    });

    private async Task LoadAsync()
    {
        var (report, rows) = await Task.Run(() =>
        {
            var compared = _knownGood.Compare();
            var preview = compared.Baseline is null ? [] : _reset.Preview();
            return (compared, preview.Select(Row).ToList());
        });
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        if (report.Baseline is not { } baseline)
        {
            Summary = report.Problem ?? _text["ui.knowngood.none"];
            return;
        }
        var lines = new List<string>
        {
            string.Format(_text["ui.knowngood.summary"], baseline.SavedAt.LocalDateTime, baseline.Build,
                rows.Count,
                report.Items.Count(i => i.Status == KnownGoodStatus.Same),
                report.Items.Count(i => i.Status == KnownGoodStatus.NotInBaseline),
                report.Items.Count(i => i.Status == KnownGoodStatus.NotRead))
        };
        if (report.BuildChanged) lines.Add(_text["ui.knowngood.buildchanged"]);
        if (report.EditionChanged) lines.Add(_text["ui.knowngood.editionchanged"]);
        Summary = string.Join(Environment.NewLine, lines);
    }

    private KnownGoodRowViewModel Row(KnownGoodResetRow row)
    {
        var item = row.Item;
        var notes = new List<string>();
        if (row.Reason.Length > 0) notes.Add(row.Reason);
        if (item.PolicyValue) notes.Add(_text["ui.knowngood.policy"]);
        if (row.NeedsReboot) notes.Add(_text["ui.knowngood.reboot"]);
        if (row.Action == KnownGoodResetAction.Delete) notes.Add(_text["ui.knowngood.delete"]);
        return new(row, string.Join(", ", item.TweakIds.Select(_tweakName)),
            $"{item.Operation.Path} {item.Operation.Name}".Trim(),
            string.Format(_text["ui.knowngood.change"], Show(item.Current), Show(item.Saved)),
            string.Join(" ", notes), () => ResetCommand.NotifyCanExecuteChanged());
    }

    private string Show(KnownGoodValue? value) =>
        value is { Existed: true, Value: { } json } ? json.GetRawText() : _text["ui.knowngood.notset"];

    private Task ResetAsync()
    {
        var selected = Rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return Task.CompletedTask;
        var diff = string.Join(Environment.NewLine + Environment.NewLine,
            selected.Select(r => $"{r.Title}\n{r.Setting}\n{r.Change}"));
        if (!_confirm(string.Format(_text["ui.knowngood.reset.confirm"], selected.Count) + "\n\n" + diff))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            var results = await Task.Run(() => _reset.Reset(selected.Select(r => r.Row).ToList()));
            var lines = new List<string>
            {
                string.Format(_text["ui.knowngood.resetdone"], results.Count(r => r.Success), results.Count)
            };
            lines.AddRange(results.Where(r => r.Message.Length > 0).Select(r =>
                $"{selected.First(s => s.Row.Key == r.Key).Setting}: {r.Message}"));
            if (results.Any(r => r.Success && selected.First(s => s.Row.Key == r.Key).Row.NeedsReboot))
                lines.Add(_text["ui.knowngood.reboot"]);
            await LoadAsync();
            Status = string.Join(Environment.NewLine, lines);
        });
    }

    private Task UndoAsync(KnownGoodUndoRow? row) =>
        row is null ? Task.CompletedTask : UndoWithAsync(() => _reset.UndoOwner(row.Owner));

    private Task UndoAllAsync() => UndoWithAsync(_reset.UndoAll);

    private Task UndoWithAsync(Func<IReadOnlyList<string>> undo) => RunAsync(async () =>
    {
        var errors = await Task.Run(undo);
        Rows.Clear();
        Summary = "";
        Status = errors.Count == 0 ? _text["ui.knowngood.undone"] : string.Join(Environment.NewLine, errors);
    });

    private void Fill(IReadOnlyList<KnownGoodUndoRow> rows)
    {
        Undoable.Clear();
        foreach (var row in rows) Undoable.Add(row);
        UndoAllCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy) return;
        Busy(true);
        Status = _text["ui.knowngood.working"];
        try { await work(); }
        catch (Exception ex) // file, tool, permission and Safe Mode errors are all shown to the user
        {
            Status = ex.Message;
        }
        finally
        {
            Busy(false);
            Refresh();
        }
    }

    private void Busy(bool busy)
    {
        _busy = busy;
        OnPropertyChanged(nameof(IsBusy));
        SaveCommand.NotifyCanExecuteChanged();
        CompareCommand.NotifyCanExecuteChanged();
        ResetCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
        UndoAllCommand.NotifyCanExecuteChanged();
    }
}
