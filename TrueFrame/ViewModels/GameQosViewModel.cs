using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Per-game DSCP policy and firewall rule, plus the Delivery Optimization cap.</summary>
public sealed class GameQosViewModel : ObservableObject
{
    private readonly RegistryBackupService _backup;
    private readonly TweakListViewModel _tweakList;
    private readonly QosFirewallService _qos;
    private readonly DeliveryThrottleService _throttle;
    private readonly UiText _text;
    private string _programPath = "", _status = "";
    private bool _busy;

    public GameQosViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _backup = backup;
        _tweakList = tweakList;
        _text = text;
        var guard = new AntiCheatGuardService();
        _qos = new QosFirewallService(backup, guard);
        _throttle = new DeliveryThrottleService(backup, guard);
        CanWrite = privileges.CanWriteMachine;

        BrowseCommand = new RelayCommand(Browse);
        CheckCommand = new AsyncRelayCommand(() => RunAsync(Check));
        AddDscpCommand = Write(() => { _qos.ApplyDscp(ExeName()); return Done(); });
        RemoveDscpCommand = Write(() => Remove("qos:" + ExeName().ToLowerInvariant(),
            () => _qos.RevertDscp(ExeName())));
        AddFirewallCommand = Write(() => { _qos.ApplyFirewall(ProgramPath.Trim()); return Done(); },
            "ui.qos.firewall.confirm");
        RemoveFirewallCommand = Write(() => Remove("firewall:" + ProgramPath.Trim().ToLowerInvariant(),
            () => _qos.RevertFirewall(ProgramPath.Trim())));
        ThrottleOnCommand = Write(() => { _throttle.Begin(); return Done(); });
        ThrottleOffCommand = Write(() => Remove("session:do-throttle", _throttle.End));
    }

    public bool CanWrite { get; }
    public string ProgramPath { get => _programPath; set => SetProperty(ref _programPath, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsBusy => _busy;

    public IRelayCommand BrowseCommand { get; }
    public IAsyncRelayCommand CheckCommand { get; }
    public IAsyncRelayCommand AddDscpCommand { get; }
    public IAsyncRelayCommand RemoveDscpCommand { get; }
    public IAsyncRelayCommand AddFirewallCommand { get; }
    public IAsyncRelayCommand RemoveFirewallCommand { get; }
    public IAsyncRelayCommand ThrottleOnCommand { get; }
    public IAsyncRelayCommand ThrottleOffCommand { get; }

    public string Heading => _text["ui.qos.heading"];
    public string PathLabel => _text["ui.qos.path"];
    public string BrowseText => _text["ui.qos.browse"];
    public string CheckText => _text["ui.qos.check"];
    public string AddDscpText => _text["ui.qos.dscp.add"];
    public string RemoveDscpText => _text["ui.qos.dscp.remove"];
    public string AddFirewallText => _text["ui.qos.firewall.add"];
    public string RemoveFirewallText => _text["ui.qos.firewall.remove"];
    public string ThrottleOnText => _text["ui.qos.throttle.on"];
    public string ThrottleOffText => _text["ui.qos.throttle.off"];
    public string Notes => string.Join(Environment.NewLine,
        "DSCP: " + QosFirewallService.DscpImproves + " " + QosFirewallService.DscpTradeOff,
        "Firewall: " + QosFirewallService.FirewallImproves + " " + QosFirewallService.FirewallTradeOff,
        _text["ui.qos.throttle.note"],
        CanWrite ? "" : "\U0001F512 " + PrivilegeService.AdminRequired).TrimEnd();

    private void Browse()
    {
        var dialog = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog() == true) ProgramPath = dialog.FileName;
    }

    private IAsyncRelayCommand Write(Func<string> action, string? confirmKey = null) =>
        new AsyncRelayCommand(async () =>
        {
            if (confirmKey is not null && MessageBox.Show(_text[confirmKey], Heading, MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await RunAsync(action);
        }, () => CanWrite);

    private async Task RunAsync(Func<string> action)
    {
        if (_busy || _tweakList.IsBusy) return;
        _busy = true;
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try { Status = await Task.Run(action); }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { Status = _text["ui.qos.failed"] + " " + ex.Message; }
        finally { _busy = false; }
    }

    private string ExeName() => Path.GetFileName(ProgramPath.Trim());

    private string Done() => _text["ui.qos.done"];

    /// <summary>Reverting an id with no snapshot would look like success, so it is checked first.</summary>
    private string Remove(string id, Func<IReadOnlyList<string>> revert)
    {
        if (!_backup.GetEntries().Any(e => e.Owners.Contains(id))) return _text["ui.qos.nothing"];
        var errors = revert();
        return errors.Count == 0 ? _text["ui.qos.removed"] : string.Join("; ", errors);
    }

    private string Check()
    {
        var status = _qos.Status(ExeName());
        var lines = new List<string>
        {
            _text[status.NlaBypassed ? "ui.qos.nla.on" : "ui.qos.nla.off"],
            _backup.GetEntries().Any(e => e.Owners.Contains("qos:" + ExeName().ToLowerInvariant()))
                ? _text["ui.qos.dscp.present"] : _text["ui.qos.dscp.absent"],
        };
        if (status.OtherPolicies.Count > 0)
            lines.Add(_text["ui.qos.others"] + " " + string.Join(", ", status.OtherPolicies));
        return string.Join(Environment.NewLine, lines);
    }
}
