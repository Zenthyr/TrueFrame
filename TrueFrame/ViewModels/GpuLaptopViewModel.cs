using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record LaptopRow(LaptopContext Context, string Name, string Detail, string LockReason, bool CanApply);

/// <summary>GPU and Laptop page: power profiles, PCIe link power saving and read-only GPU checks.</summary>
public sealed class GpuLaptopViewModel : ObservableObject
{
    private const string AspmId = "pcie:aspm-off";
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly NvApiService _nvidia;
    private readonly LaptopProfileService _laptop;
    private readonly PcieLinkService _pcie;
    private readonly GpuHealthService _health;
    private readonly AntiCheatGuardService _guard = new();
    private readonly UiText _text;
    private string _status = "", _power = "", _links = "", _sensors = "";
    private bool _busy;

    public GpuLaptopViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, NvApiService nvidia, UiText text,
        CrashWatchdogService watchdog)
    {
        _backup = backup;
        _privileges = privileges;
        _tweakList = tweakList;
        _nvidia = nvidia;
        _text = text;
        _laptop = new LaptopProfileService(backup.SystemStoreDirectory, privileges);
        _pcie = new PcieLinkService(new MsiModeAndIrqService(backup), backup);
        _health = new GpuHealthService(backup.UserStoreDirectory);
        CanWrite = privileges.CanWriteMachine;
        Driver = new GpuDriverViewModel(backup, privileges, tweakList, text);
        Audit = new GpuAuditViewModel(nvidia, backup.UserStoreDirectory, text);
        Tuning = new GpuTuningViewModel(nvidia, watchdog, privileges, tweakList, backup.SystemStoreDirectory, text);

        ApplyProfileCommand = new AsyncRelayCommand<LaptopRow>(ApplyProfileAsync, row => row?.CanApply == true);
        RevertProfileCommand = new AsyncRelayCommand(() => WriteAsync(RevertProfile), () => CanWrite);
        AspmOffCommand = new AsyncRelayCommand(() => WriteAsync(() =>
        {
            _pcie.TurnAspmOff(_guard.SafeMode);
            return _text["ui.gpu.done"];
        }), () => CanWrite);
        AspmRevertCommand = new AsyncRelayCommand(() => WriteAsync(RevertAspm), () => CanWrite);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        SensorsCommand = new AsyncRelayCommand(ReadSensorsAsync);
    }

    public bool CanWrite { get; }
    public bool IsBusy => _busy || Tuning.IsBusy || Driver.IsBusy;
    public GpuDriverViewModel Driver { get; }
    public GpuTuningViewModel Tuning { get; }
    public GpuAuditViewModel Audit { get; }
    public string LockReason => CanWrite ? "" : "\U0001F512 " + PrivilegeService.AdminRequired;
    public ObservableCollection<LaptopRow> Profiles { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Power { get => _power; private set => SetProperty(ref _power, value); }
    public string Links { get => _links; private set => SetProperty(ref _links, value); }
    public string Sensors { get => _sensors; private set => SetProperty(ref _sensors, value); }

    public IAsyncRelayCommand<LaptopRow> ApplyProfileCommand { get; }
    public IAsyncRelayCommand RevertProfileCommand { get; }
    public IAsyncRelayCommand AspmOffCommand { get; }
    public IAsyncRelayCommand AspmRevertCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand SensorsCommand { get; }

    public string ProfilesHeading => _text["ui.gpu.profiles"];
    public string ProfilesNote => _text["ui.gpu.profiles.note"];
    public string ApplyText => _text["ui.gpu.apply"];
    public string RevertText => _text["ui.gpu.revert"];
    public string PcieHeading => _text["ui.gpu.pcie"];
    public string AspmOffText => _text["ui.gpu.aspm.off"];
    public string AspmTip => _text["ui.gpu.aspm.tip"];
    public string AspmRevertText => _text["ui.gpu.aspm.revert"];
    public string HealthHeading => _text["ui.gpu.health"];
    public string HealthNote => _text["ui.gpu.health.note"];
    public string SensorsText => _text["ui.gpu.sensors"];
    public string RefreshText => _text["ui.gpu.refresh"];

    public void Show(string pageId)
    {
        if (pageId != "gpu_laptop") return;
        Tuning.Load(); // unsaved tune edits are dropped on page open
        RefreshCommand.Execute(null);
    }

    private async Task RefreshAsync()
    {
        try
        {
            Profiles.Clear();
            foreach (var p in LaptopProfileService.Profiles)
            {
                var gate = _laptop.Gate(p.Context);
                Profiles.Add(new LaptopRow(p.Context, p.Name,
                    $"{_text["ui.gpu.improves"]} {p.Improves} {_text["ui.gpu.tradeoff"]} {p.TradeOff}",
                    gate.Reason ?? "", gate.Allowed));
            }
            Power = await Task.Run(PowerSummary);
            Links = await Task.Run(PcieSummary);
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private string PowerSummary()
    {
        var lines = new List<string>
        {
            _text[PowerSourceService.OnBattery ? "ui.gpu.battery" : "ui.gpu.ac"]
        };
        try
        {
            int hz = FrameCap.PrimaryRefreshRate();
            lines.Add($"{_text["ui.gpu.cap"]} {FrameCap.ForRefreshRate(hz)} FPS ({hz} Hz)");
        }
        catch (Exception ex) { lines.Add(_text["ui.gpu.cap"] + " " + ex.Message); }
        return string.Join(Environment.NewLine, lines);
    }

    private string PcieSummary()
    {
        var lines = new List<string>();
        try
        {
            var links = _pcie.Scan();
            lines.AddRange(links.Select(l => $"{l.Kind}: {l.Name}. {l.Advice}"));
            if (links.Count == 0) lines.Add(_text["ui.gpu.pcie.none"]);
        }
        catch (Exception ex) { lines.Add(ex.Message); }
        try { lines.Add(_text[_pcie.IsAspmOff() ? "ui.gpu.aspm.isoff" : "ui.gpu.aspm.ison"]); }
        catch (Exception ex) { lines.Add(ex.Message); }
        return string.Join(Environment.NewLine, lines);
    }

    private async Task ReadSensorsAsync()
    {
        try
        {
            Sensors = _text["ui.gpu.reading"];
            Sensors = await Task.Run(ReadSensors);
        }
        catch (Exception ex) { Sensors = ex.Message; }
    }

    private string ReadSensors()
    {
        var lines = new List<string>();
        string? limit = null;
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll")))
        {
            try { limit = _nvidia.ActiveLimit; }
            catch (Exception ex) { lines.Add("PerfLimit: " + ex.Message); }
        }
        using var monitor = new HardwareMonitorService(_guard);
        var samples = GpuHealthService.Evaluate(monitor.Read(), limit);
        foreach (var s in samples)
        {
            string T(double? value) => value is { } v ? v.ToString("0") : "n/a";
            lines.Add($"{s.Gpu}: core {T(s.Core)} °C, hotspot {T(s.Hotspot)} °C, delta {T(s.Delta)}, " +
                $"load {T(s.Load)}%, {s.Verdict}, PerfLimit {s.PerfLimit ?? "n/a"}. {s.Note}");
        }
        if (samples.Count == 0) lines.Add(_text["ui.gpu.health.none"]);
        lines.Add(monitor.Status.Backend);
        lines.AddRange(monitor.Status.Unavailable);
        if (samples.Count > 0 && _privileges.CanWritePerUser)
        {
            try { _health.Record(samples); }
            catch (Exception ex) { lines.Add(ex.Message); }
        }
        return string.Join(Environment.NewLine, lines);
    }

    private Task ApplyProfileAsync(LaptopRow? row) => row is null ? Task.CompletedTask : WriteAsync(() =>
    {
        _laptop.Apply(row.Context);
        return _text["ui.gpu.done"] + " " + row.Name;
    });

    private string RevertProfile()
    {
        if (!File.Exists(Path.Combine(_backup.SystemStoreDirectory, "power_plan.txt")))
            return _text["ui.gpu.nothing"];
        _laptop.Revert();
        return _text["ui.gpu.reverted"];
    }

    private string RevertAspm()
    {
        if (!_backup.GetEntries().Any(e => e.Owners.Contains(AspmId))) return _text["ui.gpu.nothing"];
        var errors = _pcie.RevertAspm();
        return errors.Count == 0 ? _text["ui.gpu.reverted"] : string.Join("; ", errors);
    }

    private async Task WriteAsync(Func<string> action)
    {
        if (_busy || _tweakList.IsBusy) return;
        _busy = true;
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try { Status = await Task.Run(action); }
            finally { _tweakList.WriteLock.Release(); }
            Links = await Task.Run(PcieSummary);
        }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally { _busy = false; }
    }
}
