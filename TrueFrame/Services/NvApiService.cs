using System.IO;
using System.Reflection;
using System.Text.Json;
using NvAPIWrapper.Display;
using NvAPIWrapper.GPU;
using NvAPIWrapper.DRS;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;

namespace TrueFrame.Services;

public sealed record CurvePoint(int Index, uint MilliVolts, uint MHz);

public sealed partial class NvApiService(string systemDirectory, string userDirectory)
{
    private static readonly Dictionary<uint, uint> Profile = new()
    {
        [0x00AC8497] = 0xFFFFFFFF, // shader cache size: unlimited
        [0x1057EB71] = 1,          // power management: prefer maximum performance
        [0x00CE2691] = 0x14,       // texture filtering: high performance
        [0x007BA09E] = 1           // max pre-rendered frames: 1 (Low Latency "On")
    };
    private readonly string _drsBackup = Path.Combine(systemDirectory, "nvidia_drs.json");
    private readonly string _vibranceFile = Path.Combine(userDirectory, "vibrance.json");
    // 0.1.0 location; readable only when elevated, and removed after the first save.
    private readonly string _legacyVibranceFile = Path.Combine(systemDirectory, "vibrance.json");

    /// <summary>Set to CrashWatchdogService.Arm.</summary>
    public Action? BeforeOverclock { get; set; }

    private static PhysicalGPU Gpu => PhysicalGPU.GetPhysicalGPUs().FirstOrDefault()
        ?? throw new InvalidOperationException("No NVIDIA GPU found.");

    public string ActiveLimit => Gpu.PerformanceControl.CurrentActiveLimit.ToString();

    public void ApplyOffsets(int coreMHz, int memoryMHz)
    {
        if (coreMHz is < 0 or > 250) throw new ArgumentOutOfRangeException(nameof(coreMHz));
        if (memoryMHz is < 0 or > 1200) throw new ArgumentOutOfRangeException(nameof(memoryMHz));
        RequireAc();
        var gpu = Gpu;
        BeforeOverclock?.Invoke();
        WriteOffsets(gpu, coreMHz, memoryMHz);
    }

    private static void RequireAc()
    {
        if (PowerSourceService.OnBattery) throw new InvalidOperationException("Plug in the charger before overclocking.");
    }

    private static void WriteOffsets(PhysicalGPU gpu, int coreMHz, int memoryMHz)
    {
        PerformanceStates20ClockEntryV1 Clock(PublicClockDomain domain, int mhz) =>
            new(domain, new PerformanceStates20ParameterDelta(mhz * 1000));
        var state = new PerformanceStates20InfoV1.PerformanceState20(
            PerformanceStateId.P0_3DPerformance,
            new[] { Clock(PublicClockDomain.Graphics, coreMHz), Clock(PublicClockDomain.Memory, memoryMHz) },
            Array.Empty<PerformanceStates20BaseVoltageEntryV1>());
        GPUApi.SetPerformanceStates20(gpu.Handle, new PerformanceStates20InfoV1(new[] { state }, 2, 0));
    }

    public IReadOnlyList<CurvePoint> ReadCurve()
    {
        var points = GPUApi.GetVFPCurve(Gpu.Handle).GPUCurveEntries
            .Select((e, i) => new CurvePoint(i, e.VoltageInMicroV / 1000, e.FrequencyInkHz / 1000))
            .Where(p => p.MilliVolts > 0 && p.MHz > 0).ToList();
        return points.Count > 0 ? points
            : throw new NotSupportedException("This driver/GPU does not expose a V/F curve.");
    }

    /// <summary>Raises the point at the given voltage to the target and flattens everything above it.</summary>
    public void Undervolt(uint milliVolts, uint targetMHz)
    {
        RequireAc();
        var gpu = Gpu;
        var curve = ReadCurve();
        var table = GPUApi.GetClockBoostTable(gpu.Handle); // keeps the driver's masks
        var points = curve.Select(p => new VfPoint(p.Index, p.MilliVolts, p.MHz,
            (int)table.GPUDeltas[p.Index].FrequencyDeltaInkHz)).ToList();
        var changes = VfCurve.Plan(points, milliVolts, targetMHz);
        BeforeOverclock?.Invoke();
        foreach (var (index, value) in changes) SetDelta(table.GPUDeltas, index, value);
        GPUApi.SetClockBoostTable(gpu.Handle, table);
    }

    private static void SetDelta(PrivateClockBoostTableV1.GPUDelta[] deltas, int index, int kHz)
    {
        object boxed = deltas[index];
        typeof(PrivateClockBoostTableV1.GPUDelta)
            .GetField("_FrequencyDeltaInkHz", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, kHz);
        deltas[index] = (PrivateClockBoostTableV1.GPUDelta)boxed;
    }

    /// <summary>Zeroes clock offsets and curve deltas. Used by the crash watchdog and --restore-all.</summary>
    public void ResetClocks()
    {
        var gpu = Gpu;
        WriteOffsets(gpu, 0, 0);
        PrivateClockBoostTableV1 table;
        try { table = GPUApi.GetClockBoostTable(gpu.Handle); }
        catch (NvAPIWrapper.Native.Exceptions.NVIDIAApiException) { return; } // no curve on this GPU
        for (int i = 0; i < table.GPUDeltas.Length; i++) SetDelta(table.GPUDeltas, i, 0);
        GPUApi.SetClockBoostTable(gpu.Handle, table);
    }

    /// <summary>50 = NVIDIA default, 100 = maximum. Originals are on disk, so a crash cannot lose them.</summary>
    public void SetVibrance(int percent)
    {
        percent = Math.Clamp(percent, 50, 100);
        var displays = Display.GetDisplays();
        var saved = LoadVibrance();
        foreach (var d in displays) saved.TryAdd(d.Name, d.DigitalVibranceControl.CurrentLevel);
        SaveVibrance(saved);
        foreach (var d in displays)
        {
            var dvc = d.DigitalVibranceControl;
            dvc.CurrentLevel = dvc.DefaultLevel + (dvc.MaximumLevel - dvc.DefaultLevel) * (percent - 50) / 50;
        }
    }

    public void RestoreVibrance()
    {
        var saved = LoadVibrance();
        if (saved.Count == 0) return;
        foreach (var d in Display.GetDisplays())
            if (saved.Remove(d.Name, out int level)) d.DigitalVibranceControl.CurrentLevel = level;
        // Keep levels for unplugged monitors until they return.
        SaveVibrance(saved);
    }

    private Dictionary<string, int> LoadVibrance()
    {
        SnapshotPolicy.RejectLinks(userDirectory, _vibranceFile);
        var file = File.Exists(_vibranceFile) ? _vibranceFile : _legacyVibranceFile;
        return File.Exists(file)
            ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(file))! : new();
    }

    private void SaveVibrance(Dictionary<string, int> saved)
    {
        SnapshotPolicy.RejectLinks(userDirectory, _vibranceFile);
        if (saved.Count == 0) File.Delete(_vibranceFile);
        else File.WriteAllText(_vibranceFile, JsonSerializer.Serialize(saved));
        if (File.Exists(_legacyVibranceFile)) File.Delete(_legacyVibranceFile);
    }

    private const uint CudaForceP2 = 0x50166C5E; // 0 = off, so compute work keeps P0 memory clocks
    private string ForceP0Backup => Path.Combine(systemDirectory, "nvidia_p0.json");

    /// <summary>Admin only. Trade-off: some overclocks that are stable in P2 crash compute apps in P0.</summary>
    public void ApplyForceP0()
    {
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = session.CurrentGlobalProfile;
        if (!File.Exists(ForceP0Backup)) // keep the first, original value
        {
            var original = profile.Settings.FirstOrDefault(s => s.SettingId == CudaForceP2)?.CurrentValue as uint?;
            File.WriteAllText(ForceP0Backup, JsonSerializer.Serialize(new Dictionary<uint, uint?> { [CudaForceP2] = original }));
        }
        profile.SetSetting(CudaForceP2, 0u);
        session.Save();
    }

    public void RevertForceP0()
    {
        if (!File.Exists(ForceP0Backup)) return;
        var original = JsonSerializer.Deserialize<Dictionary<uint, uint?>>(File.ReadAllText(ForceP0Backup))!;
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = session.CurrentGlobalProfile;
        if (original[CudaForceP2] is { } value) profile.SetSetting(CudaForceP2, value);
        else if (profile.Settings.Any(s => s.SettingId == CudaForceP2)) profile.DeleteSetting(CudaForceP2);
        session.Save();
        File.Delete(ForceP0Backup);
    }

    public void ApplyDriverProfile()
    {
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = session.CurrentGlobalProfile;
        if (!File.Exists(_drsBackup)) // never overwrite the first, original values
        {
            var original = Profile.Keys.ToDictionary(id => id,
                id => profile.Settings.FirstOrDefault(s => s.SettingId == id)?.CurrentValue as uint?);
            File.WriteAllText(_drsBackup, JsonSerializer.Serialize(original));
        }
        foreach (var (id, value) in Profile) profile.SetSetting(id, value);
        session.Save();
    }

    public void RevertDriverProfile()
    {
        if (!File.Exists(_drsBackup)) return;
        var original = JsonSerializer.Deserialize<Dictionary<uint, uint?>>(File.ReadAllText(_drsBackup))!;
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = session.CurrentGlobalProfile;
        foreach (var (id, value) in original)
            if (value is { } v) profile.SetSetting(id, v);
            else if (profile.Settings.Any(s => s.SettingId == id)) profile.DeleteSetting(id);
        session.Save();
        File.Delete(_drsBackup);
    }
}
