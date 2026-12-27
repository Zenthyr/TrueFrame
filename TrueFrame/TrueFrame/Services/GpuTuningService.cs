using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

public enum GpuSlot { MaxClocks, ThermalLock }

/// <summary>Either a core offset or an undervolt point, never both.</summary>
public sealed record GpuTune(int CoreOffsetMHz = 0, int MemoryOffsetMHz = 0, uint? MilliVolts = null, uint? TargetMHz = null)
{
    public string? Error() =>
        CoreOffsetMHz is < 0 or > 250 ? "Core offset must be 0 to 250 MHz."
        : MemoryOffsetMHz is < 0 or > 1200 ? "Memory offset must be 0 to 1200 MHz."
        : MilliVolts.HasValue != TargetMHz.HasValue ? "An undervolt needs both voltage and frequency."
        : MilliVolts.HasValue && CoreOffsetMHz != 0 ? "Use a core offset or an undervolt, not both."
        : null;
}

/// <summary>Two saved GPU tunes, applied with a 15 s Confirm-Keep. Values are the user's own; none are preset.</summary>
public sealed class GpuTuningService(NvApiService nvidia, CrashWatchdogService watchdog,
    PrivilegeService privileges, string systemStoreDirectory) : IDisposable
{
    private readonly string _file = Path.Combine(systemStoreDirectory, "gpu_tunes.json");

    public ConfirmKeep Confirmation { get; } = new();

    public CapabilityGate Gate() => privileges.Check(writesMachine: true, writesPerUser: false);

    public IReadOnlyDictionary<GpuSlot, GpuTune> Load()
    {
        if (!File.Exists(_file)) return new Dictionary<GpuSlot, GpuTune>();
        return JsonSerializer.Deserialize<Dictionary<GpuSlot, GpuTune>>(File.ReadAllText(_file))
            ?? new Dictionary<GpuSlot, GpuTune>();
    }

    public void Save(GpuSlot slot, GpuTune tune)
    {
        Require();
        if (tune.Error() is { } error) throw new ArgumentException(error, nameof(tune));
        var all = new Dictionary<GpuSlot, GpuTune>(Load()) { [slot] = tune };
        File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(all));
        File.Move(_file + ".tmp", _file, overwrite: true);
    }

    /// <summary>Starts from stock clocks. Reverting also returns to stock, not to another tool's offsets.</summary>
    public void Apply(GpuSlot slot)
    {
        Require();
        if (!Load().TryGetValue(slot, out var tune)) throw new InvalidOperationException($"{slot} has no saved values.");
        if (tune.Error() is { } error) throw new InvalidOperationException(error);
        Confirmation.Run(() =>
        {
            nvidia.ResetClocks();
            nvidia.ApplyOffsets(tune.CoreOffsetMHz, tune.MemoryOffsetMHz);
            if (tune is { MilliVolts: { } mv, TargetMHz: { } mhz }) nvidia.Undervolt(mv, mhz);
        }, Stock);
    }

    public bool Keep() => Confirmation.Keep(); // the crash watchdog still runs its own 60 s window

    public void Stock()
    {
        Require();
        nvidia.ResetClocks();
        watchdog.ConfirmStable();
    }

    private void Require()
    {
        var gate = Gate();
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    public void Dispose() => Confirmation.Dispose();
}
