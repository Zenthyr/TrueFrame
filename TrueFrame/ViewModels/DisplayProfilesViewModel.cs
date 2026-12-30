using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record DisplayProfileRow(DisplayProfile Profile, string Name, string Detail, bool Available);

/// <summary>Display &amp; Audio page: save, apply and undo multi-monitor layouts. Needs no elevation.</summary>
public sealed class DisplayProfilesViewModel : ObservableObject
{
    private readonly DisplayLayoutSwitcher _switcher;
    private readonly DisplayProfileService _store;
    private readonly UiText _text;
    private readonly Func<string, bool> _confirm;
    private readonly bool _allowed;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private string _name = "", _status = "", _countdown = "";
    private bool _busy, _pending, _canRevertOriginal;

    public DisplayProfilesViewModel(DisplayLayoutSwitcher switcher, DisplayProfileService store,
        PrivilegeService privileges, UiText text, Func<string, bool> confirm)
    {
        _switcher = switcher;
        _store = store;
        _text = text;
        _confirm = confirm;
        _allowed = privileges.CanWritePerUser;
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => Idle && Name.Length > 0);
        ApplyCommand = new AsyncRelayCommand<DisplayProfileRow>(ApplyAsync, row => Idle && row is { Available: true });
        DeleteCommand = new AsyncRelayCommand<DisplayProfileRow>(DeleteAsync, row => Idle && row is not null);
        KeepCommand = new AsyncRelayCommand(KeepAsync, () => !_busy && IsPending);
        RevertCommand = new AsyncRelayCommand(RevertAsync, () => !_busy && IsPending);
        OriginalCommand = new AsyncRelayCommand(OriginalAsync, () => Idle && _canRevertOriginal);
        SettingsCommand = new RelayCommand(OpenSettings);
        _switcher.Reverted += message => OnUi(() =>
        {
            IsPending = false;
            Status = message;
            Refresh(keepStatus: true);
        });
    }

    private bool Idle => _allowed && !_busy && !IsPending;

    public ObservableCollection<DisplayProfileRow> Rows { get; } = new();
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand<DisplayProfileRow> ApplyCommand { get; }
    public IAsyncRelayCommand<DisplayProfileRow> DeleteCommand { get; }
    public IAsyncRelayCommand KeepCommand { get; }
    public IAsyncRelayCommand RevertCommand { get; }
    public IAsyncRelayCommand OriginalCommand { get; }
    public IRelayCommand SettingsCommand { get; }

    public string Name
    {
        get => _name;
        set { if (SetProperty(ref _name, value)) SaveCommand.NotifyCanExecuteChanged(); }
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Countdown { get => _countdown; private set => SetProperty(ref _countdown, value); }
    public bool IsBusy => _busy || IsPending;
    public bool IsPending
    {
        get => _pending;
        private set
        {
            if (!SetProperty(ref _pending, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            Notify();
        }
    }
    public int MaxNameLength => DisplayProfileService.MaxNameLength;

    public string Heading => _text["ui.display.heading"];
    public string Note => _text["ui.display.note"];
    public string NameLabel => _text["ui.display.name"];
    public string SaveText => _text["ui.display.save"];
    public string ApplyText => _text["ui.display.apply"];
    public string DeleteText => _text["ui.display.delete"];
    public string KeepText => _text["ui.display.keep"];
    public string RevertText => _text["ui.display.revert"];
    public string OriginalText => _text["ui.display.original"];
    public string SettingsText => _text["ui.display.settings"];
    public string LockReason => _allowed ? "" : _text["ui.display.locked"];

    /// <summary>Reloads profiles and which monitors are plugged in.</summary>
    public void Refresh() => Refresh(keepStatus: false);

    private void Refresh(bool keepStatus)
    {
        Rows.Clear();
        try
        {
            var profiles = _store.Load(out var error);
            IReadOnlySet<string>? connected = null;
            string problem = error;
            try { connected = DisplayProfileService.ConnectedDevicePaths(); }
            catch (Exception ex) { problem = ex.Message; } // e.g. remote desktop
            foreach (var profile in profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                IReadOnlyList<string> missing = connected is null
                    ? [] : DisplayProfileService.Missing(profile, connected);
                var detail = Describe(profile);
                if (missing.Count > 0)
                    detail += Environment.NewLine + _text["ui.display.missing"] + " " + string.Join(", ", missing);
                Rows.Add(new(profile, profile.Name, detail, connected is not null && missing.Count == 0));
            }
            _canRevertOriginal = _switcher.CanRevertToOriginal;
            if (!keepStatus)
                Status = problem.Length > 0 ? problem : Rows.Count == 0 ? _text["ui.display.empty"] : "";
        }
        catch (Exception ex) // an unreadable snapshot must not stop the page from opening
        {
            Status = ex.Message;
        }
        Notify();
    }

    private static string Describe(DisplayProfile profile) => string.Join(Environment.NewLine,
        profile.Outputs.Select(o =>
            $"{o.Name}: {o.Width}×{o.Height}, {o.RefreshHz:0.##} Hz{(o.IsPrimary ? " ★" : "")}"));

    private Task SaveAsync()
    {
        var name = Name.Trim();
        if (name.Length == 0) return Task.CompletedTask;
        if (Rows.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
            !_confirm(string.Format(_text["ui.display.replace"], name))) return Task.CompletedTask;
        return RunAsync(() => _store.Save(DisplayProfileService.Capture(name), out var error)
            ? _text["ui.display.saved"] : error);
    }

    private Task DeleteAsync(DisplayProfileRow? row)
    {
        if (row is null || !_confirm(string.Format(_text["ui.display.confirmDelete"], row.Name)))
            return Task.CompletedTask;
        return RunAsync(() => _store.Delete(row.Name, out var error) ? _text["ui.display.deleted"] : error);
    }

    private async Task ApplyAsync(DisplayProfileRow? row)
    {
        if (row is null || !Idle) return;
        IReadOnlyList<string> changes;
        try
        {
            changes = DisplayProfileService.Differences(row.Profile, DisplayProfileService.Capture("now"));
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            return;
        }
        if (changes.Count == 0)
        {
            Status = _text["ui.display.inUse"];
            return;
        }
        var question = _text["ui.display.confirmApply"] + Environment.NewLine + Environment.NewLine +
            string.Join(Environment.NewLine, changes);
        if (!_confirm(question)) return;
        await RunAsync(() => string.Join(Environment.NewLine, _switcher.Apply(row.Profile)));
        if (_switcher.Pending)
        {
            IsPending = true;
            await CountDownAsync();
        }
    }

    /// <summary>Display only; the revert itself is timed by ConfirmKeep, off the UI thread.</summary>
    private async Task CountDownAsync()
    {
        var clock = Stopwatch.StartNew();
        while (IsPending && _switcher.Pending)
        {
            int left = Math.Max(0, (int)Math.Ceiling((ConfirmKeep.DefaultWindow - clock.Elapsed).TotalSeconds));
            Countdown = string.Format(_text["ui.display.countdown"], left);
            await Task.Delay(250);
        }
        if (!IsPending) return;
        IsPending = false;
        Refresh(keepStatus: true);
    }

    private Task KeepAsync() => FinishAsync(() =>
    {
        if (!_switcher.Keep(out var warning)) return _text["ui.display.expired"];
        return warning.Length > 0 ? warning : _text["ui.display.kept"];
    });

    private Task RevertAsync() => FinishAsync(() =>
        _switcher.RevertNow() ? _text["ui.display.reverted"] : _text["ui.display.expired"]);

    private async Task FinishAsync(Func<string> work)
    {
        await RunAsync(work, reload: false);
        IsPending = _switcher.Pending; // a failed revert stays pending so it can be retried
        Refresh(keepStatus: true);
    }

    private Task OriginalAsync()
    {
        if (!_confirm(_text["ui.display.confirmOriginal"])) return Task.CompletedTask;
        return RunAsync(() =>
        {
            var errors = _switcher.RevertToOriginal();
            return errors.Count == 0 ? _text["ui.display.reverted"] : string.Join(Environment.NewLine, errors);
        });
    }

    private void OpenSettings()
    {
        try { DisplayLayoutSwitcher.OpenWindowsDisplaySettings(); }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task RunAsync(Func<string> work, bool reload = true)
    {
        if (_busy) return;
        Busy(true);
        Status = _text["ui.display.working"];
        try { Status = await Task.Run(work); }
        catch (Exception ex) // display, permission and Safe Mode errors are all shown to the user
        {
            Status = ex.Message;
        }
        finally
        {
            Busy(false);
            if (reload) Refresh(keepStatus: true);
        }
    }

    private void Busy(bool busy)
    {
        _busy = busy;
        OnPropertyChanged(nameof(IsBusy));
        Notify();
    }

    private void Notify()
    {
        SaveCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        KeepCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        OriginalCommand.NotifyCanExecuteChanged();
    }

    private void OnUi(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }
}
