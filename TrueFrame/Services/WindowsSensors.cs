using System.Management;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed record CpuCounters(double? ClockMhz, double? PerformanceLimit, ulong LimitFlags);
public sealed record ThermalZone(string Name, double? Celsius, double? PassiveLimit, ulong ThrottleReasons);
public sealed record BatteryState(bool Present, bool OnAc, bool Charging, bool Discharging, double? Watts);

/// <summary>Driver-free telemetry from documented Windows APIs. Works for a standard user; a missing source yields null.</summary>
public sealed class WindowsSensors
{
    private long _idle, _kernel, _user;

    /// <summary>Total CPU load since the previous call; null on the first call.</summary>
    public double? CpuLoad()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        bool first = _kernel == 0 && _user == 0;
        long total = kernel - _kernel + (user - _user), idleDelta = idle - _idle;
        (_idle, _kernel, _user) = (idle, kernel, user);
        return first || total <= 0 ? null : Math.Clamp(100.0 * (total - idleDelta) / total, 0, 100);
    }

    public static double? MemoryLoad()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? status.Load : null;
    }

    public static CpuCounters Cpu()
    {
        var rows = Query("SELECT Name, ProcessorFrequency, PercentProcessorPerformance, PercentPerformanceLimit, PerformanceLimitFlags FROM Win32_PerfFormattedData_Counters_ProcessorInformation")
            .Where(r => !(r["Name"] as string ?? "").EndsWith("_Total", StringComparison.Ordinal)).ToList();
        var clocks = rows.Select(r => Number(r, "ProcessorFrequency") * Number(r, "PercentProcessorPerformance") / 100)
            .OfType<double>().Where(v => v > 0).ToList();
        var limits = rows.Select(r => Number(r, "PercentPerformanceLimit")).OfType<double>().ToList();
        ulong flags = rows.Aggregate(0UL, (all, r) => all | (ulong)(Number(r, "PerformanceLimitFlags") ?? 0));
        return new(clocks.Count > 0 ? clocks.Average() : null, limits.Count > 0 ? limits.Min() : null, flags);
    }

    /// <summary>ACPI zones are firmware-defined and are not the CPU package temperature.</summary>
    public static IReadOnlyList<ThermalZone> ThermalZones() =>
        Query("SELECT Name, HighPrecisionTemperature, PercentPassiveLimit, ThrottleReasons FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation")
            .Select(r =>
            {
                double? celsius = Number(r, "HighPrecisionTemperature") / 10 - 273.15; // tenths of kelvin
                if (celsius is <= 0 or > 125) celsius = null;
                return new ThermalZone(r["Name"] as string ?? "Zone", celsius, Number(r, "PercentPassiveLimit"),
                    (ulong)(Number(r, "ThrottleReasons") ?? 0));
            }).ToList();

    public static BatteryState? Battery()
    {
        const int SystemBatteryState = 5;
        if (CallNtPowerInformation(SystemBatteryState, IntPtr.Zero, 0, out var s, (uint)Marshal.SizeOf<NativeBattery>()) != 0)
            return null;
        // Rate is signed milliwatts; 0x80000000 means unknown.
        double? watts = s.Rate is 0 or int.MinValue ? null : Math.Abs((double)s.Rate) / 1000;
        return new(s.BatteryPresent != 0, s.AcOnLine != 0, s.Charging != 0, s.Discharging != 0, watts);
    }

    private static List<Dictionary<string, object?>> Query(string wql)
    {
        var rows = new List<Dictionary<string, object?>>();
        try
        {
            using var searcher = new ManagementObjectSearcher(wql);
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
                using (item)
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in item.Properties) row[p.Name] = p.Value;
                    rows.Add(row);
                }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            rows.Clear();
        }
        return rows;
    }

    private static double? Number(Dictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var v) && v is not null ? Convert.ToDouble(v) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBattery
    {
        public byte AcOnLine, BatteryPresent, Charging, Discharging, Spare1, Spare2, Spare3, Tag;
        public uint MaxCapacity, RemainingCapacity;
        public int Rate;
        public uint EstimatedTime, DefaultAlert1, DefaultAlert2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, uint inputSize,
        out NativeBattery output, uint outputSize);
}
