using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>NVIDIA driver stripper: pick an installer, review the dry run, install, or roll back.</summary>
public sealed class GpuDriverViewModel : ObservableObject
{
    private readonly DriverStripperService _stripper;
    private readonly TweakListViewModel _tweakList;
    private readonly string _systemStore;
    private readonly UiText _text;
    private StripPlan? _plan;
    private string _installer = "", _status = "", _preview = "";
    private bool _removePhysX, _removeHdAudio, _removeAnsel = true, _busy;

    public GpuDriverViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _tweakList = tweakList;
        _systemStore = backup.SystemStoreDirectory;
        _text = text;
        _stripper = new DriverStripperService(_systemStore, privileges, new RestorePointService());
        var gate = _stripper.Gate();
        CanWrite = gate.Allowed;
        LockReason = gate.Reason ?? "";
        BrowseCommand = new RelayCommand(Browse, () => CanWrite && !_busy);
        PrepareCommand = new AsyncRelayCommand(PrepareAsync, () => CanWrite && !_busy && _installer.Length > 0);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => CanWrite && !_busy && _plan is not null);
        RollbackCommand = new AsyncRelayCommand(RollbackAsync, () => CanWrite && !_busy);
    }

    public bool CanWrite { get; }
    public bool IsBusy => _busy;
    public bool CanEdit => CanWrite && !_busy;
    public string LockReason { get; }
    public string Installer { get => _installer; private set => SetProperty(ref _installer, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Preview { get => _preview; private set => SetProperty(ref _preview, value); }

    // A changed option makes the dry run stale, so it must be prepared again.
    public bool RemovePhysX { get => _removePhysX; set { if (SetProperty(ref _removePhysX, value)) Discard(); } }
    public bool RemoveHdAudio { get => _removeHdAudio; set { if (SetProperty(ref _removeHdAudio, value)) Discard(); } }
    public bool RemoveAnsel { get => _removeAnsel; set { if (SetProperty(ref _removeAnsel, value)) Discard(); } }

    public IRelayCommand BrowseCommand { get; }
    public IAsyncRelayCommand PrepareCommand { get; }
    public IAsyncRelayCommand InstallCommand { get; }
    public IAsyncRelayCommand RollbackCommand { get; }

    public string Heading => _text["ui.driver.heading"];
    public string Note => DriverStripperService.WhatItImproves + " " + _text["ui.gpu.tradeoff"] + " "
        + DriverStripperService.TradeOff + " " + _text["ui.driver.note"];
    public string BrowseText => _text["ui.driver.browse"];
    public string PhysXText => _text["ui.driver.physx"];
    public string PhysXTip => _text["ui.driver.physx.tip"];
    public string HdAudioText => _text["ui.driver.audio"];
    public string HdAudioTip => _text["ui.driver.audio.tip"];
    public string AnselText => _text["ui.driver.ansel"];
    public string AnselTip => _text["ui.driver.ansel.tip"];
    public string PrepareText => _text["ui.driver.prepare"];
    public string InstallText => _text["ui.driver.install"];
    public string RollbackText => _text["ui.driver.rollback"];

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "NVIDIA installer (*.exe)|*.exe" };
        if (dialog.ShowDialog() != true) return;
        Installer = dialog.FileName;
        Discard();
    }

    private void Discard()
    {
        _plan = null;
        Preview = "";
        Notify();
    }

    private Task PrepareAsync()
    {
        var options = new StripOptions(RemovePhysX, RemoveHdAudio, RemoveAnsel);
        var path = Installer;
        return RunAsync("ui.driver.preparing", async () =>
        {
            _plan = null;
            var plan = await Task.Run(() => _stripper.PrepareAsync(path, options));
            _plan = plan;
            Preview = $"{_text["ui.driver.keep"]} {string.Join(", ", plan.Keep)}{Environment.NewLine}" +
                $"{_text["ui.driver.remove"]} {string.Join(", ", plan.Remove)}";
            return _text["ui.driver.ready"];
        });
    }

    private Task InstallAsync()
    {
        if (_plan is not { } plan || !Confirm("ui.driver.confirm")) return Task.CompletedTask;
        return RunAsync("ui.driver.installing", async () =>
        {
            // The package folder is trimmed during install, so any outcome needs a new dry run.
            _plan = null;
            var result = await Task.Run(() => _stripper.InstallAsync(plan));
            var lines = new List<string> { result.NextStep };
            if (result.RebootRequired) lines.Add(_text["ui.driver.reboot"]);
            if (!result.RestorePointCreated) lines.Add(_text["ui.driver.norestorepoint"]);
            return string.Join(Environment.NewLine, lines);
        });
    }

    private Task RollbackAsync()
    {
        if (!File.Exists(Path.Combine(_systemStore, "nvidia_driver.json")))
        {
            Status = _text["ui.gpu.nothing"];
            return Task.CompletedTask;
        }
        if (!Confirm("ui.driver.rollback.confirm")) return Task.CompletedTask;
        return RunAsync("ui.driver.rollingback", async () =>
        {
            await Task.Run(() => DriverStripperService.Rollback(_systemStore));
            return _text["ui.driver.rolledback"];
        });
    }

    private bool Confirm(string key) => MessageBox.Show(_text[key], Heading,
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task RunAsync(string progressKey, Func<Task<string>> action)
    {
        if (_busy || _tweakList.IsBusy) return;
        _busy = true;
        Status = _text[progressKey];
        Notify();
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try { Status = await action(); }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally
        {
            _busy = false;
            Notify();
        }
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(CanEdit));
        BrowseCommand.NotifyCanExecuteChanged();
        PrepareCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }
}
