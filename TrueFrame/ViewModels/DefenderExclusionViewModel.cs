using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Game Boost page: exclude one game folder from Defender scans, and undo it.</summary>
public sealed class DefenderExclusionViewModel : ObservableObject
{
    private readonly DefenderExclusionService _service;
    private readonly UiText _text;
    private readonly Func<string, bool> _confirm;
    private readonly bool _allowed;
    private string _folder = "", _status = "";
    private bool _busy;

    public DefenderExclusionViewModel(RegistryBackupService backup, PrivilegeService privileges, UiText text,
        Func<string, bool> confirm)
    {
        _service = new DefenderExclusionService(backup, new AntiCheatGuardService());
        _text = text;
        _confirm = confirm;
        _allowed = privileges.CanWriteMachine;
        AddCommand = new AsyncRelayCommand(AddAsync, () => _allowed && !_busy && Folder.Length > 0);
        RemoveCommand = new AsyncRelayCommand<string>(RemoveAsync, _ => _allowed && !_busy);
        Reload();
    }

    public ObservableCollection<string> Rows { get; } = new();
    public IAsyncRelayCommand AddCommand { get; }
    public IAsyncRelayCommand<string> RemoveCommand { get; }
    public string Folder
    {
        get => _folder;
        set { if (SetProperty(ref _folder, value.Trim())) AddCommand.NotifyCanExecuteChanged(); }
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    public string Heading => _text["ui.defender.heading"];
    public string Note => _text["ui.defender.note"];
    public string FolderLabel => _text["ui.defender.folder"];
    public string BrowseText => _text["ui.defender.browse"];
    public string AddText => _text["ui.defender.add"];
    public string RemoveText => _text["ui.defender.remove"];
    public string LockReason => _allowed ? "" : _text["ui.defender.locked"];

    private void Reload()
    {
        Rows.Clear();
        try
        {
            foreach (var folder in _service.List()) Rows.Add(folder);
        }
        catch (Exception ex) // an unreadable snapshot must not stop the page from opening
        {
            Status = ex.Message;
        }
    }

    private Task AddAsync()
    {
        var folder = Folder;
        if (DefenderExclusionService.Reject(folder) is { } reason)
        {
            Status = reason;
            return Task.CompletedTask;
        }
        if (!_confirm("ui.defender.confirm")) return Task.CompletedTask;
        return RunAsync(() =>
        {
            _service.Add(folder);
            return _text["ui.defender.added"];
        });
    }

    private Task RemoveAsync(string? folder) => folder is null ? Task.CompletedTask : RunAsync(() =>
    {
        var errors = _service.Remove(folder);
        return errors.Count == 0 ? _text["ui.defender.removed"] : string.Join(Environment.NewLine, errors);
    });

    private async Task RunAsync(Func<string> work)
    {
        if (_busy) return;
        Busy(true);
        Status = _text["ui.defender.working"];
        try { Status = await Task.Run(work); }
        catch (Exception ex) // tool, permission and Safe Mode errors are all shown to the user
        {
            Status = ex.Message;
        }
        finally
        {
            Busy(false);
            Reload();
        }
    }

    private void Busy(bool busy)
    {
        _busy = busy;
        AddCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }
}
