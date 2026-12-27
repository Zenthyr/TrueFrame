using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary><see cref="NeedsDevice"/> rows act on the audio device picked in the list.</summary>
public sealed record FixRow(string Id, string Title, string Note, bool CanApply, bool CanRevert, bool NeedsDevice,
    bool Confirm, Action<AudioAndInputService.AudioEndpoint?, bool> Apply);

/// <summary>Audio, USB power and input queue changes, each with its own revert.</summary>
public sealed class DeviceFixesViewModel : ObservableObject
{
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly AudioAndInputService _audio;
    private readonly LockPagesService _lockPages;
    private readonly UiText _text;
    private IReadOnlyList<FixRow> _rows = [];
    private IReadOnlyList<AudioAndInputService.AudioEndpoint> _devices = [];
    private AudioAndInputService.AudioEndpoint? _device;
    private string _status = "", _pageId = "";
    private bool _busy;

    public DeviceFixesViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _backup = backup;
        _privileges = privileges;
        _tweakList = tweakList;
        _text = text;
        _audio = new AudioAndInputService(backup);
        _lockPages = new LockPagesService(backup, privileges);
        ApplyCommand = new AsyncRelayCommand<FixRow>(row => RunAsync(row, revert: false));
        RevertCommand = new AsyncRelayCommand<FixRow>(row => RunAsync(row, revert: true));
        LoadDevicesCommand = new AsyncRelayCommand(LoadDevicesAsync);
    }

    public IAsyncRelayCommand<FixRow> ApplyCommand { get; }
    public IAsyncRelayCommand<FixRow> RevertCommand { get; }
    public IAsyncRelayCommand LoadDevicesCommand { get; }
    public IReadOnlyList<FixRow> Rows { get => _rows; private set => SetProperty(ref _rows, value); }
    public IReadOnlyList<AudioAndInputService.AudioEndpoint> Devices
    {
        get => _devices;
        private set => SetProperty(ref _devices, value);
    }
    public AudioAndInputService.AudioEndpoint? Device { get => _device; set => SetProperty(ref _device, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsBusy => _busy;
    public bool IsAudio => _pageId == "display_audio";
    public string Heading => _text["ui.fix.heading"];
    public string LoadDevicesText => _text["ui.fix.load"];
    public string DeviceLabel => _text["ui.fix.device"];
    public string ApplyText => _text["ui.tweaks.apply"];
    public string RevertText => _text["ui.tweaks.revert"];

    public void Show(string pageId)
    {
        _pageId = pageId;
        Status = "";
        OnPropertyChanged(nameof(IsAudio));
        Build();
    }

    private void Build()
    {
        try
        {
            var applied = _backup.GetEntries().SelectMany(e => e.Owners).ToHashSet();
            FixRow Row(string id, string key, bool needsAdmin, Action<AudioAndInputService.AudioEndpoint?, bool> apply,
                bool needsDevice = false, bool confirm = false)
            {
                bool locked = needsAdmin && !_privileges.CanWriteMachine;
                var note = _text[$"ui.fix.{key}.note"];
                if (locked) note += " \U0001F512 " + PrivilegeService.AdminRequired;
                return new(id, _text["ui.fix." + key], note, !locked, !locked && applied.Contains(id),
                    needsDevice, confirm, apply);
            }
            FixRow LockPagesRow()
            {
                var row = Row(LockPagesService.TweakId, "lockpages", true,
                    (_, safe) => _lockPages.Grant(safe), confirm: true);
                if (!row.CanApply || !_lockPages.IsGranted()) return row;
                return row with { CanApply = false, Note = row.Note + " " + _text["ui.fix.lockpages.granted"] };
            }
            Rows = _pageId switch
            {
                "windows" => [LockPagesRow()],
                "input_usb" =>
                [
                    Row(AudioAndInputService.UsbSuspendId, "usb_suspend", true,
                        (_, safe) => _audio.DisableUsbSuspend(new UsbDiagnosticsService().Scan(), safe)),
                    Row(AudioAndInputService.QueueSizeId, "queue", true,
                        (_, safe) => _audio.SetInputQueueSizes(safe), confirm: true),
                ],
                "display_audio" =>
                [
                    Row(AudioAndInputService.Format48kId, "format", false,
                        (d, safe) => _audio.Lock48k24([d!], safe), needsDevice: true),
                    Row(AudioAndInputService.ExclusiveId, "exclusive", false,
                        (d, safe) => _audio.AllowExclusive([d!], safe), needsDevice: true),
                    Row(AudioAndInputService.ApoBypassId, "apo", false,
                        (d, safe) => _audio.BypassApo([d!], safe), needsDevice: true),
                    Row(AudioAndInputService.LoudnessId, "loudness", false,
                        (d, safe) => _audio.EnableLoudness(d!, safe), needsDevice: true),
                    Row(AudioAndInputService.EndpointDisableId, "disable", false,
                        (d, safe) => _audio.DisableEndpoints([d!], safe), needsDevice: true, confirm: true),
                    Row(AudioAndInputService.IdlePowerId, "idle_power", true,
                        (_, safe) => _audio.DisableIdlePowerDown(safe)),
                    Row(AudioAndInputService.DuckingId, "ducking", false,
                        (_, safe) => _audio.DisableDucking(safe)),
                    Row(AudioAndInputService.AudioDgId, "audiodg", true,
                        (_, safe) => _audio.BoostAudioDg(safe)),
                ],
                _ => [],
            };
        }
        catch (Exception ex) // a damaged snapshot store must not close the window
        {
            Rows = [];
            Status = _text["ui.dev.failed"] + " " + ex.Message;
        }
    }

    private async Task LoadDevicesAsync()
    {
        try
        {
            var audit = await _audio.RunAudioAuditAsync();
            Devices = audit.Endpoints;
            Device = Devices.FirstOrDefault(d => d.IsDefault && !d.IsCapture);
        }
        catch (Exception ex) { Status = _text["ui.dev.failed"] + " " + ex.Message; }
    }

    private async Task RunAsync(FixRow? row, bool revert)
    {
        if (row is null || _busy || _tweakList.IsBusy) return;
        var device = Device;
        if (!revert && row.NeedsDevice && device is null)
        {
            Status = _text["ui.fix.pick"];
            return;
        }
        if (!revert && row.Confirm && MessageBox.Show(row.Note + Environment.NewLine + Environment.NewLine +
                (row.NeedsDevice ? device!.Name : ""), row.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _busy = true;
        var page = _pageId;
        string outcome;
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try
            {
                outcome = await Task.Run(() =>
                {
                    if (!revert)
                    {
                        row.Apply(device, new AntiCheatGuardService().SafeMode);
                        return _text["ui.fix.done"];
                    }
                    var errors = _backup.Revert(row.Id);
                    return errors.Count == 0 ? _text["ui.fix.reverted"] : string.Join("; ", errors);
                });
            }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { outcome = ex.Message; }
        finally { _busy = false; }
        if (page != _pageId) return;
        Build();
        Status = row.Title + ": " + outcome;
    }
}
