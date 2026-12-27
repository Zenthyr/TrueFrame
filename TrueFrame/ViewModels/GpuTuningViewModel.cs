using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Editable text for one saved tune. Empty offsets mean 0; empty voltage and target mean no undervolt.</summary>
public sealed class TuneRow(GpuSlot slot, string name, GpuTune tune)
{
    public GpuSlot Slot { get; } = slot;
    public string Name { get; } = name;
    public string Core { get; set; } = tune.CoreOffsetMHz.ToString();
    public string Memory { get; set; } = tune.MemoryOffsetMHz.ToString();
    public string Voltage { get; set; } = tune.MilliVolts?.ToString() ?? "";
    public string Target { get; set; } = tune.TargetMHz?.ToString() ?? "";

    public GpuTune? ToTune()
    {
        static bool Offset(string text, out int value)
        {
            value = 0;
            return string.IsNullOrWhiteSpace(text) || int.TryParse(text.Trim(), out value);
        }
        static bool Optional(string text, out uint? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!uint.TryParse(text.Trim(), out var number)) return false;
            value = number;
            return true;
        }
        return Offset(Core, out var core) && Offset(Memory, out var memory)
            && Optional(Voltage, out var voltage) && Optional(Target, out var target)
            ? new GpuTune(core, memory, voltage, target) : null;
    }
}

/// <summary>NVIDIA tuning: two saved tunes with Confirm-Keep, V/F curve, Force P0 and the driver profile.</summary>
public sealed class GpuTuningViewModel : ObservableObject
{
    private readonly NvApiService _nvidia;
    private readonly TweakListViewModel _tweakList;
    private readonly GpuTuningService _tuning;
    private readonly UiText _text;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private string _status = "", _curve = "";
    private bool _busy;

    public GpuTuningViewModel(NvApiService nvidia, CrashWatchdogService watchdog, PrivilegeService privileges,
        TweakListViewModel tweakList, string systemStoreDirectory, UiText text)
    {
        _nvidia = nvidia;
        _tweakList = tweakList;
        _text = text;
        _tuning = new GpuTuningService(nvidia, watchdog, privileges, systemStoreDirectory);
        bool hasNvidia = File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));
        var gate = _tuning.Gate();
        CanWrite = hasNvidia && gate.Allowed;
        LockReason = !hasNvidia ? text["ui.tune.nonvidia"] : gate.Reason ?? "";

        SaveCommand = new AsyncRelayCommand<TuneRow>(row => SaveAsync(row), _ => CanWrite);
        ApplyCommand = new AsyncRelayCommand<TuneRow>(ApplyAsync, _ => CanWrite);
        KeepCommand = new RelayCommand(Keep, () => CanWrite);
        StockCommand = new AsyncRelayCommand(() => RunAsync(() =>
        {
            if (!_tuning.Confirmation.RevertNow()) _tuning.Stock();
            return _text["ui.tune.stocked"];
        }), () => CanWrite);
        CurveCommand = new AsyncRelayCommand(ReadCurveAsync, () => hasNvidia);
        P0Command = Change(() => _nvidia.ApplyForceP0(), "ui.gpu.done");
        P0RevertCommand = Change(() => _nvidia.RevertForceP0(), "ui.tune.restored");
        ProfileCommand = Change(() => _nvidia.ApplyDriverProfile(), "ui.gpu.done");
        ProfileRevertCommand = Change(() => _nvidia.RevertDriverProfile(), "ui.tune.restored");

        // Raised on a timer thread.
        _tuning.Confirmation.Reverted += message =>
        {
            if (_ui is null) Status = message;
            else _ui.Post(_ => Status = message, null);
        };
        // Closing the app reverts a change that was never confirmed.
        if (System.Windows.Application.Current is { } app) app.Exit += (_, _) => _tuning.Dispose();
    }

    public bool CanWrite { get; }
    public bool IsBusy => _busy;
    public string LockReason { get; }
    public ObservableCollection<TuneRow> Tunes { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Curve { get => _curve; private set => SetProperty(ref _curve, value); }

    public IAsyncRelayCommand<TuneRow> SaveCommand { get; }
    public IAsyncRelayCommand<TuneRow> ApplyCommand { get; }
    public IRelayCommand KeepCommand { get; }
    public IAsyncRelayCommand StockCommand { get; }
    public IAsyncRelayCommand CurveCommand { get; }
    public IAsyncRelayCommand P0Command { get; }
    public IAsyncRelayCommand P0RevertCommand { get; }
    public IAsyncRelayCommand ProfileCommand { get; }
    public IAsyncRelayCommand ProfileRevertCommand { get; }

    public string Heading => _text["ui.tune.heading"];
    public string Note => _text["ui.tune.note"];
    public string CoreText => _text["ui.tune.core"];
    public string MemoryText => _text["ui.tune.memory"];
    public string VoltageText => _text["ui.tune.voltage"];
    public string TargetText => _text["ui.tune.target"];
    public string SaveText => _text["ui.boost.save"];
    public string ApplyText => _text["ui.gpu.apply"];
    public string ApplyTip => _text["ui.tune.apply.tip"];
    public string KeepText => _text["ui.tune.keep"];
    public string StockText => _text["ui.tune.stock"];
    public string CurveText => _text["ui.tune.curve"];
    public string DriverHeading => _text["ui.tune.driver"];
    public string P0Text => _text["ui.tune.p0"];
    public string P0Tip => _text["ui.tune.p0.tip"];
    public string P0RevertText => _text["ui.tune.p0.revert"];
    public string ProfileText => _text["ui.tune.profile"];
    public string ProfileTip => _text["ui.tune.profile.tip"];
    public string ProfileRevertText => _text["ui.tune.profile.revert"];

    public void Load()
    {
        try
        {
            var saved = _tuning.Load();
            Tunes.Clear();
            foreach (var slot in new[] { GpuSlot.MaxClocks, GpuSlot.ThermalLock })
                Tunes.Add(new TuneRow(slot,
                    _text[slot == GpuSlot.MaxClocks ? "ui.tune.max" : "ui.tune.thermal"],
                    saved.TryGetValue(slot, out var tune) ? tune : new GpuTune()));
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private IAsyncRelayCommand Change(Action action, string doneKey) =>
        new AsyncRelayCommand(() => RunAsync(() =>
        {
            action();
            return _text[doneKey];
        }), () => CanWrite);

    private Task SaveAsync(TuneRow? row)
    {
        if (row is null) return Task.CompletedTask;
        if (row.ToTune() is not { } tune)
        {
            Status = _text["ui.tune.badnumber"];
            return Task.CompletedTask;
        }
        return RunAsync(() =>
        {
            _tuning.Save(row.Slot, tune);
            return _text["ui.tune.saved"];
        });
    }

    // Apply saves first, so what is on screen is what reaches the GPU.
    private Task ApplyAsync(TuneRow? row)
    {
        if (row is null) return Task.CompletedTask;
        if (row.ToTune() is not { } tune)
        {
            Status = _text["ui.tune.badnumber"];
            return Task.CompletedTask;
        }
        return RunAsync(() =>
        {
            if (_tuning.Confirmation.Pending) throw new InvalidOperationException(_text["ui.tune.pending"]);
            _tuning.Save(row.Slot, tune);
            _tuning.Apply(row.Slot);
            return _text["ui.tune.confirm"];
        });
    }

    private void Keep()
    {
        try { Status = _text[_tuning.Keep() ? "ui.tune.kept" : "ui.tune.nothing"]; }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task ReadCurveAsync()
    {
        try
        {
            var points = await Task.Run(_nvidia.ReadCurve);
            Curve = string.Join(Environment.NewLine, points.Select(p => $"{p.MilliVolts} mV: {p.MHz} MHz"));
        }
        catch (Exception ex) { Curve = ex.Message; }
    }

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
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally { _busy = false; }
    }
}
