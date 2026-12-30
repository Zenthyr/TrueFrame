using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Actions for a dropped program. Nothing is changed until a button is pressed.</summary>
public sealed class ProgramDropViewModel : ObservableObject
{
    private readonly string _path, _processName;
    private readonly ProfileStoreService _profiles;
    private readonly FsoService _fso;
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly SemaphoreSlim _writeLock;
    private readonly Func<string, string> _lookup;
    private readonly Action _profilesChanged;
    private bool _busy, _createdProfile, _hasProfile, _fsoOff, _fsoOwned;
    private string _status = "", _defender = "";

    public ProgramDropViewModel(string path, ProfileStoreService profiles, FsoService fso, RegistryBackupService backup,
        PrivilegeService privileges, SemaphoreSlim writeLock, Func<string, string> lookup, Action profilesChanged)
    {
        _path = path;
        _processName = Path.GetFileNameWithoutExtension(path);
        _profiles = profiles;
        _fso = fso;
        _backup = backup;
        _privileges = privileges;
        _writeLock = writeLock;
        _lookup = lookup;
        _profilesChanged = profilesChanged;
        CreateProfileCommand = new AsyncRelayCommand(CreateProfileAsync, () => !_busy && !_hasProfile);
        RemoveProfileCommand = new AsyncRelayCommand(RemoveProfileAsync, () => !_busy && _createdProfile);
        DisableFsoCommand = new AsyncRelayCommand(DisableFsoAsync,
            () => !_busy && !_fsoOff && _privileges.CanWritePerUser);
        RestoreFsoCommand = new AsyncRelayCommand(RestoreFsoAsync,
            () => !_busy && _fsoOwned && _privileges.CanWritePerUser);
    }

    public IAsyncRelayCommand CreateProfileCommand { get; }
    public IAsyncRelayCommand RemoveProfileCommand { get; }
    public IAsyncRelayCommand DisableFsoCommand { get; }
    public IAsyncRelayCommand RestoreFsoCommand { get; }

    public bool IsBusy => _busy;
    public string Title => Path.GetFileName(_path);
    public string ProfileNote => _lookup("ui.program.profile.note");
    public string CreateProfileText => _lookup("ui.program.profile.create");
    public string RemoveProfileText => _lookup("ui.program.profile.remove");
    public string FsoName => _lookup("ui.fso.name");
    public string FsoImproves => _lookup("ui.fso.improves");
    public string FsoTradeOff => _lookup("ui.fso.tradeoff");
    public string DisableFsoText => _lookup("ui.program.fso.disable");
    public string RestoreFsoText => _lookup("ui.program.fso.restore");
    public string QosText => _lookup("ui.program.qos");
    public string CloseText => _lookup("ui.glossary.window.close");
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Defender { get => _defender; private set => SetProperty(ref _defender, value); }

    /// <summary>Reads the current state. Changes nothing.</summary>
    public async Task LoadAsync()
    {
        await RunAsync(() => Task.CompletedTask);
        Defender = await Task.Run(ReadDefender);
    }

    private string ReadDefender()
    {
        if (!_privileges.IsElevated) return _lookup("ui.program.defender.admin");
        try
        {
            var folder = Path.GetDirectoryName(_path)!;
            return _lookup(DefenderExclusionNative.Read(folder)
                ? "ui.program.defender.excluded"
                : "ui.program.defender.scanned");
        }
        catch (Exception ex) { return _lookup("ui.program.defender.unknown") + " " + ex.Message; }
    }

    private void Refresh()
    {
        _hasProfile = _profiles.Load().Profiles
            .Any(p => p.ProcessName.Equals(_processName, StringComparison.OrdinalIgnoreCase));
        _fsoOwned = _backup.GetEntries().Any(e => e.Owners.Contains(FsoService.TweakId(_path)));
        _fsoOff = _fso.IsDisabled(_path);
    }

    private Task CreateProfileAsync() => RunAsync(() =>
    {
        var result = _profiles.Save(new GameProfile { ProcessName = _processName, DisplayName = _processName });
        Status = result.Message;
        if (result.Success)
        {
            _createdProfile = true;
            _profilesChanged();
        }
        return Task.CompletedTask;
    });

    private Task RemoveProfileAsync() => RunAsync(() =>
    {
        var result = _profiles.Remove(_processName);
        Status = result.Message;
        if (result.Success)
        {
            _createdProfile = false;
            _profilesChanged();
        }
        return Task.CompletedTask;
    });

    private Task DisableFsoAsync() => RunAsync(async () =>
    {
        var result = await LockedAsync(() => _fso.DisableFor(_path));
        Status = result.UndoError is { } error
            ? _lookup("ui.program.fso.done") + TweakEngineService.UndoNotSaved + error
            : _lookup("ui.program.fso.done");
    });

    private Task RestoreFsoAsync() => RunAsync(async () =>
    {
        var errors = await LockedAsync(() => _fso.Revert(_path));
        Status = errors.Count == 0 ? _lookup("ui.program.fso.restored") : string.Join("; ", errors);
    });

    private async Task<T> LockedAsync<T>(Func<T> action)
    {
        await _writeLock.WaitAsync();
        try { return await Task.Run(action); }
        finally { _writeLock.Release(); }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Notify();
        try
        {
            await action();
            Refresh();
        }
        catch (Exception ex) { Status = ex.Message; }
        finally
        {
            _busy = false;
            Notify();
        }
    }

    private void Notify()
    {
        CreateProfileCommand.NotifyCanExecuteChanged();
        RemoveProfileCommand.NotifyCanExecuteChanged();
        DisableFsoCommand.NotifyCanExecuteChanged();
        RestoreFsoCommand.NotifyCanExecuteChanged();
    }
}
