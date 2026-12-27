using System.Diagnostics.Eventing.Reader;
using LibreHardwareMonitor.Hardware;

namespace TrueFrame.Services;

public enum AuditVerdict { Unknown, Clear, Suspect }

public sealed record ThrottleSample(double? CpuLoad, double? GpuLoad, double? CpuWatts, double? GpuWatts,
    double? CpuLimit, ulong CpuLimitFlags, double? PassiveLimit, BatteryState? Battery);

public sealed record ThrottleReport(int Samples, int LoadedSamples, AuditVerdict CpuThrottle, AuditVerdict BrickDrain,
    double? PeakEstimatedWatts, int FirmwareLimitEvents, string? GpuPerfLimit, IReadOnlyList<string> Findings);

/// <summary>Read-only throttle and charger audit. Changes nothing, so there is nothing to revert.</summary>
public sealed class ThrottleAuditService(HardwareMonitorService monitor)
{
    private const double Loaded = 70;
    private const int Needed = 3;
    private const double DriftLimit = 8;
    private readonly WindowsSensors _windows = new();

    public async Task<ThrottleReport> RunAsync(TimeSpan duration, TimeSpan interval, int? brickWatts = null,
        string? gpuPerfLimit = null, CancellationToken token = default)
    {
        if (interval < TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(interval));
        if (duration < interval * Needed) throw new ArgumentOutOfRangeException(nameof(duration));
        _windows.CpuLoad();
        var samples = new List<ThrottleSample>();
        for (var elapsed = interval; elapsed <= duration; elapsed += interval)
        {
            await Task.Delay(interval, token).ConfigureAwait(false);
            samples.Add(await Task.Run(Sample, token).ConfigureAwait(false));
        }
        var events = await Task.Run(() => FirmwareLimitEvents(TimeSpan.FromHours(24)), token).ConfigureAwait(false);
        return Evaluate(samples, events ?? 0, brickWatts, gpuPerfLimit);
    }

    private ThrottleSample Sample()
    {
        var readings = monitor.Read();
        double? Max(SensorType type, params string[] names) => readings
            .Where(r => r.Type == type && names.Contains(r.Name, StringComparer.OrdinalIgnoreCase))
            .Select(r => (double?)r.Value).Max();
        var cpu = WindowsSensors.Cpu();
        var passive = WindowsSensors.ThermalZones().Select(z => z.PassiveLimit).Where(p => p is > 0).Min();
        return new(_windows.CpuLoad(), Max(SensorType.Load, "GPU Core"),
            Max(SensorType.Power, "CPU Package", "Package"), Max(SensorType.Power, "GPU Package", "GPU Power"),
            cpu.PerformanceLimit, cpu.LimitFlags, passive, WindowsSensors.Battery());
    }

    /// <summary>Kernel-Processor-Power 37: firmware limited the CPU speed. Null if the log cannot be read.</summary>
    public static int? FirmwareLimitEvents(TimeSpan window)
    {
        var query = new EventLogQuery("System", PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-Kernel-Processor-Power'] and EventID=37 " +
            $"and TimeCreated[timediff(@SystemTime) <= {(long)window.TotalMilliseconds}]]]");
        try
        {
            using var reader = new EventLogReader(query);
            int count = 0;
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
                using (record) count++;
            return count;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static ThrottleReport Evaluate(IReadOnlyList<ThrottleSample> samples, int firmwareEvents,
        int? brickWatts = null, string? gpuPerfLimit = null)
    {
        var findings = new List<string>();
        var loaded = samples.Where(s => s.CpuLoad >= Loaded || s.GpuLoad >= Loaded).ToList();

        var throttle = AuditVerdict.Unknown;
        var measurable = loaded.Where(s => s.CpuLimit is not null || s.PassiveLimit is not null).ToList();
        if (measurable.Count >= Needed)
        {
            int capped = measurable.Count(s => s.CpuLimit < 99);
            int thermal = measurable.Count(s => s.PassiveLimit < 100);
            throttle = capped >= Needed || thermal >= Needed ? AuditVerdict.Suspect : AuditVerdict.Clear;
            if (thermal >= Needed) findings.Add("Thermal throttling: an ACPI zone limited performance under load. Check vents, fans and paste.");
            if (capped >= Needed)
                findings.Add($"CPU performance limit below 99% under load (flags 0x{measurable.Aggregate(0UL, (a, s) => a | s.CpuLimitFlags):X}). Causes include heat, firmware power limits or a power plan cap.");
        }
        else findings.Add("Not enough loaded samples for a throttle verdict; run it during a game or stress test.");
        if (firmwareEvents > 0) findings.Add($"Firmware limited CPU speed {firmwareEvents} time(s) in 24 h (System event 37).");

        double? peak = loaded.Where(s => s.CpuWatts is not null && s.GpuWatts is not null)
            .Select(s => s.CpuWatts + s.GpuWatts).Max();

        var brick = AuditVerdict.Unknown;
        var onAc = loaded.Where(s => s.Battery is { Present: true, OnAc: true }).ToList();
        if (onAc.Count >= Needed)
        {
            int draining = onAc.Count(s => s.Battery!.Discharging);
            brick = draining >= Needed ? AuditVerdict.Suspect : AuditVerdict.Clear;
            if (brick == AuditVerdict.Suspect)
            {
                var watts = onAc.Where(s => s.Battery!.Discharging).Select(s => s.Battery!.Watts).Max();
                findings.Add("Battery drains while plugged in under load" + (watts is null ? "." : $" (up to {watts:0} W).")
                    + " Use the original charger; an underpowered or USB-C charger causes this.");
            }
        }
        else findings.Add("Charger check needs a laptop on AC with at least three loaded samples.");

        if (brickWatts is > 0 && peak > brickWatts * 0.9)
            findings.Add($"CPU + GPU draw {peak:0} W is over 90% of the {brickWatts} W charger, before screen and board power.");
        else if (brickWatts is > 0 && peak is null)
            findings.Add("CPU package power is unavailable (Safe Mode or no driver), so charger headroom was not estimated.");
        if (!string.IsNullOrWhiteSpace(gpuPerfLimit)) findings.Add("GPU limit reason: " + gpuPerfLimit);
        findings.Add("PROCHOT and EDP current cannot be told apart without a kernel driver, so they are not reported.");

        return new(samples.Count, loaded.Count, throttle, brick, peak, firmwareEvents, gpuPerfLimit, findings);
    }

    /// <summary>Compares the oldest and newest under-load GPU temperatures. Room temperature also moves this.</summary>
    public static IReadOnlyList<string> ThermalDrift(IReadOnlyList<GpuHealth> history)
    {
        static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
        }
        var alerts = new List<string>();
        foreach (var gpu in history.Where(h => h.Core is not null).GroupBy(h => h.Gpu))
        {
            var ordered = gpu.OrderBy(h => h.Time).Select(h => h.Core!.Value).ToList();
            if (ordered.Count < 10) continue;
            double rise = Median(ordered.TakeLast(5)) - Median(ordered.Take(5));
            if (rise >= DriftLimit)
                alerts.Add($"{gpu.Key} runs {rise:0} °C hotter under load than its baseline. Check dust and thermal paste.");
        }
        return alerts;
    }
}
