namespace TrueFrame.Services;

public enum KernelCallKind { Dpc, Isr }

public sealed record KernelModule(string Path, ulong Base, ulong Size);

/// <summary>Running totals for one routine address. Durations are in milliseconds.</summary>
public sealed class RoutineStats
{
    public const double DpcGuidelineMs = 0.100; // Microsoft driver guidance (verify)
    public const double IsrGuidelineMs = 0.025; // Microsoft driver guidance (verify)

    public long Count { get; private set; }
    public double TotalMs { get; private set; }
    public double MaxMs { get; private set; }
    public long OverGuideline { get; private set; }
    public long Over1Ms { get; private set; }

    public void Add(KernelCallKind kind, double ms)
    {
        Count++;
        TotalMs += ms;
        MaxMs = Math.Max(MaxMs, ms);
        if (ms > (kind == KernelCallKind.Dpc ? DpcGuidelineMs : IsrGuidelineMs)) OverGuideline++;
        if (ms > 1.0) Over1Ms++;
    }

    public void Merge(RoutineStats other)
    {
        Count += other.Count;
        TotalMs += other.TotalMs;
        MaxMs = Math.Max(MaxMs, other.MaxMs);
        OverGuideline += other.OverGuideline;
        Over1Ms += other.Over1Ms;
    }
}

public sealed record DriverLatency(
    string Driver, long DpcCount, double DpcTotalMs, double DpcMaxUs, long DpcOver100Us,
    long IsrCount, double IsrTotalMs, double IsrMaxUs, long IsrOver25Us, long Over1Ms,
    double CpuPercent, string? Hint);

public sealed record DpcReport(
    DateTime CapturedAt, double Seconds, IReadOnlyList<DriverLatency> Drivers, string Verdict,
    IReadOnlyList<string> Warnings);

/// <summary>Maps routine addresses to kernel modules and ranks them. No Windows calls.</summary>
public static class DpcAnalysis
{
    public const string Unresolved = "(unresolved)";

    private static readonly Dictionary<string, string> Hints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nvlddmkm.sys"] = "NVIDIA display driver. Compare with another driver version.",
        ["amdkmdag.sys"] = "AMD display driver. Compare with another driver version.",
        ["dxgkrnl.sys"] = "Windows graphics kernel, often working for the GPU driver.",
        ["ndis.sys"] = "Network framework. The cause is usually the NIC or Wi-Fi driver under it.",
        ["tcpip.sys"] = "Network stack. Check NIC drivers, VPNs and network filters.",
        ["hdaudbus.sys"] = "HD Audio bus. Check audio and GPU HDMI audio drivers.",
        ["acpi.sys"] = "Firmware and power events. Check BIOS updates and battery or vendor tools.",
        ["storport.sys"] = "Storage framework. Check the NVMe or SATA driver and drive firmware.",
        ["stornvme.sys"] = "Windows NVMe driver. Check drive firmware and power settings.",
        ["usbxhci.sys"] = "USB host controller. Check chipset drivers and connected devices.",
        ["wdf01000.sys"] = "Driver framework working for another driver; it is not the root cause by itself.",
        ["ntoskrnl.exe"] = "Windows kernel, including timers. It is not a removable driver."
    };

    public static DpcReport Build(
        IReadOnlyDictionary<ulong, RoutineStats> dpc, IReadOnlyDictionary<ulong, RoutineStats> isr,
        IEnumerable<KernelModule> modules, double seconds, int processors, long eventsLost, DateTime capturedAt)
    {
        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (processors <= 0) throw new ArgumentOutOfRangeException(nameof(processors));

        var byBase = new Dictionary<ulong, KernelModule>();
        foreach (var module in modules)
            if (module.Size > 0) byBase[module.Base] = module;
        var sorted = byBase.Values.OrderBy(m => m.Base).ToArray();
        var bases = sorted.Select(m => m.Base).ToArray();

        string Name(ulong address)
        {
            var index = Array.BinarySearch(bases, address);
            if (index < 0) index = ~index - 1;
            if (index < 0 || address - sorted[index].Base >= sorted[index].Size) return Unresolved;
            var path = sorted[index].Path;
            var name = path[(path.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
            return name.Length == 0 ? Unresolved : name;
        }

        var totals = new Dictionary<string, (RoutineStats Dpc, RoutineStats Isr)>(StringComparer.OrdinalIgnoreCase);
        void Fold(IReadOnlyDictionary<ulong, RoutineStats> source, KernelCallKind kind)
        {
            foreach (var (address, stats) in source)
            {
                var name = Name(address);
                if (!totals.TryGetValue(name, out var pair)) totals[name] = pair = (new(), new());
                (kind == KernelCallKind.Dpc ? pair.Dpc : pair.Isr).Merge(stats);
            }
        }
        Fold(dpc, KernelCallKind.Dpc);
        Fold(isr, KernelCallKind.Isr);

        var drivers = totals.Select(p => new DriverLatency(
                p.Key, p.Value.Dpc.Count, p.Value.Dpc.TotalMs, p.Value.Dpc.MaxMs * 1000, p.Value.Dpc.OverGuideline,
                p.Value.Isr.Count, p.Value.Isr.TotalMs, p.Value.Isr.MaxMs * 1000, p.Value.Isr.OverGuideline,
                p.Value.Dpc.Over1Ms + p.Value.Isr.Over1Ms,
                (p.Value.Dpc.TotalMs + p.Value.Isr.TotalMs) / (seconds * 1000 * processors) * 100,
                Hints.GetValueOrDefault(p.Key)))
            .OrderByDescending(d => d.Over1Ms)
            .ThenByDescending(d => Math.Max(d.DpcMaxUs, d.IsrMaxUs))
            .ThenByDescending(d => d.DpcTotalMs + d.IsrTotalMs)
            .ToList();

        var warnings = new List<string>();
        if (eventsLost > 0) warnings.Add($"{eventsLost} trace events were lost, so counts are low.");
        if (drivers.Count > 0 && drivers.All(d => d.Driver == Unresolved))
            warnings.Add("No driver names could be resolved from this capture.");
        else if (drivers.Any(d => d.Driver == Unresolved))
            warnings.Add("Some routines could not be matched to a driver.");

        string verdict;
        var worst = drivers.FirstOrDefault(d => d.Over1Ms > 0);
        if (drivers.Count == 0)
            verdict = "No DPC or ISR events were recorded, so nothing can be concluded.";
        else if (worst is not null)
            verdict = $"{worst.Driver} ran longer than 1 ms {worst.Over1Ms} time(s). " +
                      "This can disturb frame or audio timing, but one capture does not prove the cause.";
        else if (drivers.Any(d => d.DpcOver100Us + d.IsrOver25Us > 0))
            verdict = "Some routines ran over the guideline durations, but none ran longer than 1 ms.";
        else
            verdict = "No routine ran over the guideline durations in this capture.";

        return new DpcReport(capturedAt, seconds, drivers, verdict, warnings);
    }
}
