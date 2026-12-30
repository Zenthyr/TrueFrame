using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record MovedRow(string Id, string Title, string Detail);

/// <summary>Storage page: move a game or cache folder to another drive, and move it back.</summary>
public sealed class FolderMoverViewModel : ObservableObject
{
    private readonly JunctionMoverService _mover;
    private readonly UiText _text;
    private readonly Func<string, bool> _confirm;
    private readonly bool _allowed;
    private CancellationTokenSource? _cancel;
    private string _source = "", _destination = "", _status = "";
    private bool _busy;

    public FolderMoverViewModel(JunctionMoverService mover, PrivilegeService privileges, UiText text,
        Func<string, bool> confirm)
    {
        _mover = mover;
        _text = text;
        _confirm = confirm;
        // The move journal is user-writable, so an elevated process takes no file operations from it.
        _allowed = !privileges.IsElevated && privileges.CanWritePerUser;
        MoveCommand = new AsyncRelayCommand(MoveAsync,
            () => _allowed && !IsBusy && Source.Length > 0 && Destination.Length > 0);
        RevertCommand = new AsyncRelayCommand<MovedRow>(RevertAsync, _ => _allowed && !IsBusy);
        CancelCommand = new RelayCommand(() => _cancel?.Cancel(), () => _cancel is not null);
        Reload();
    }

    public ObservableCollection<MovedRow> Rows { get; } = new();
    public IAsyncRelayCommand MoveCommand { get; }
    public IAsyncRelayCommand<MovedRow> RevertCommand { get; }
    public IRelayCommand CancelCommand { get; }

    public string Source { get => _source; set { if (SetProperty(ref _source, value.Trim())) Refresh(); } }
    public string Destination { get => _destination; set { if (SetProperty(ref _destination, value.Trim())) Refresh(); } }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsIdle => !IsBusy;
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            Refresh();
        }
    }

    public string Heading => _text["ui.mover.heading"];
    public string Note => _text["ui.mover.note"];
    public string SourceLabel => _text["ui.mover.source"];
    public string DestinationLabel => _text["ui.mover.destination"];
    public string BrowseText => _text["ui.mover.browse"];
    public string MoveText => _text["ui.mover.move"];
    public string CancelText => _text["ui.mover.cancel"];
    public string RevertText => _text["ui.mover.revert"];
    public string LockReason => _allowed ? "" : _text["ui.mover.locked"];

    private void Refresh()
    {
        MoveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void Reload()
    {
        Rows.Clear();
        try
        {
            foreach (var moved in _mover.List())
                Rows.Add(new(moved.Id, $"{moved.Source} → {moved.Destination}",
                    _text[moved.State == MoveState.Done ? "ui.mover.moved" : "ui.mover.interrupted"]));
        }
        catch (Exception ex) // a damaged or unreadable journal must not stop the Storage page from opening
        {
            Status = ex.Message;
        }
    }

    private Task MoveAsync()
    {
        if (!_confirm("ui.mover.confirm")) return Task.CompletedTask;
        string source = Source, destination = Destination;
        return RunAsync(true, token => _mover.Move(source, destination, token), "ui.mover.done");
    }

    private Task RevertAsync(MovedRow? row) => row is null ? Task.CompletedTask
        : RunAsync(false, _ => _mover.Revert(row.Id), "ui.mover.reverted");

    private async Task RunAsync(bool cancellable, Action<CancellationToken> work, string done)
    {
        if (IsBusy) return;
        using var source = new CancellationTokenSource();
        _cancel = cancellable ? source : null;
        IsBusy = true;
        Status = _text["ui.mover.working"];
        try
        {
            await Task.Run(() => work(source.Token));
            Status = _text[done];
        }
        catch (OperationCanceledException) { Status = _text["ui.mover.cancelled"]; }
        catch (Exception ex) // file, permission, journal and rollback errors are all shown to the user
        {
            Status = ex is AggregateException all ? all.Flatten().Message : ex.Message;
        }
        finally
        {
            _cancel = null;
            IsBusy = false;
            Reload();
            Refresh();
        }
    }
}
