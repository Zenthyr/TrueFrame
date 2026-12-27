using System.Diagnostics;
using System.Management;
using System.Text.RegularExpressions;

namespace TrueFrame.Services;

/// <summary>What one overlay or background app uses. GPU figures are null when Windows offers no counters.</summary>
public sealed record OverlayCost(string Product, int Processes, double CpuPercent, double RamMb,
    double? GpuPercent, double? VramMb);

public sealed record OverlaySample(int ProcessId, string Product, double CpuPercent, double RamMb);

/// <summary>
/// Measures resource use of known overlays while a game runs. Read-only, no admin rights. It does not
/// measure frame-time impact, which needs a frame capture with the app open and closed.
/// </summary>
public sealed class OverlayTaxService
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Discord"] = "Discord", ["steamwebhelper"] = "Steam Web Helper", ["Spotify"] = "Spotify",
        ["wallpaper32"] = "Wallpaper Engine", ["wallpaper64"] = "Wallpaper Engine",
        ["Overwolf"] = "Overwolf", ["OverwolfBrowser"] = "Overwolf",
        ["NVIDIA Overlay"] = "NVIDIA overlay", ["NVIDIA Share"] = "NVIDIA overlay",
        ["GameBar"] = "Xbox Game Bar", ["GameBarFTServer"] = "Xbox Game Bar",
        ["obs64"] = "OBS", ["iCUE"] = "iCUE", ["ArmouryCrate"] = "Armoury Crate", ["RazerAppEngine"] = "Razer Synapse"
    };

    public async Task<IReadOnlyList<OverlayCost>> MeasureAsync(TimeSpan window, CancellationToken cancel = default)
    {
        var before = CpuTimes();
        var clock = Stopwatch.StartNew();
        await Task.Delay(window, cancel);
        double available = clock.Elapsed.TotalMilliseconds * Environment.ProcessorCount;
        var samples = CpuTimes().Where(p => before.ContainsKey(p.Key))
            .Select(p => new OverlaySample(p.Key, p.Value.Product,
                Math.Max(0, (p.Value.Cpu - before[p.Key].Cpu).TotalMilliseconds) * 100 / available, p.Value.RamMb))
            .ToList();
        return await Task.Run(() => Aggregate(samples,
            Counters("GPUEngine", "UtilizationPercentage"), Counters("GPUProcessMemory", "DedicatedUsage")), cancel);
    }

    private static Dictionary<int, (string Product, TimeSpan Cpu, double RamMb)> CpuTimes()
    {
        var times = new Dictionary<int, (string, TimeSpan, double)>();
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                try
                {
                    if (Known.TryGetValue(process.ProcessName, out var product))
                        times[process.Id] = (product, process.TotalProcessorTime, process.WorkingSet64 / 1048576.0);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        return times;
    }

    /// <summary>Counter values summed per process id, or null if the counters cannot be read.</summary>
    private static Dictionary<int, double>? Counters(string set, string property)
    {
        try
        {
            using var search = new ManagementObjectSearcher(
                $"SELECT Name, {property} FROM Win32_PerfFormattedData_GPUPerformanceCounters_{set}");
            using var results = search.Get();
            var totals = new Dictionary<int, double>();
            foreach (var item in results.Cast<ManagementObject>())
            {
                if (ProcessIdOf(item["Name"] as string) is not { } id) continue;
                totals[id] = totals.GetValueOrDefault(id) + Convert.ToDouble(item[property]);
            }
            return totals;
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException) { return null; }
    }

    /// <summary>GPU counter instances are named like "pid_1234_luid_..._engtype_3D".</summary>
    public static int? ProcessIdOf(string? instance) =>
        instance is not null && Regex.Match(instance, @"^pid_(\d+)_") is { Success: true } match
            && int.TryParse(match.Groups[1].Value, out int id) ? id : null;

    public static IReadOnlyList<OverlayCost> Aggregate(IReadOnlyList<OverlaySample> samples,
        IReadOnlyDictionary<int, double>? gpu, IReadOnlyDictionary<int, double>? vramBytes) =>
        samples.GroupBy(s => s.Product).Select(g => new OverlayCost(g.Key, g.Count(),
            g.Sum(s => s.CpuPercent), g.Sum(s => s.RamMb),
            gpu is null ? null : Math.Min(100, g.Sum(s => gpu.TryGetValue(s.ProcessId, out var v) ? v : 0)),
            vramBytes is null ? null : g.Sum(s => vramBytes.TryGetValue(s.ProcessId, out var v) ? v : 0) / 1048576.0))
        .OrderByDescending(c => c.CpuPercent + (c.GpuPercent ?? 0)).ToList();
}
