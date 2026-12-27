using System.IO;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;

namespace TrueFrame.Services;

public enum HotspotVerdict { Unknown, Normal, Watch, High }

public sealed record GpuHealth(DateTimeOffset Time, string Gpu, double? Core, double? Hotspot, double? Delta,
    double? Load, HotspotVerdict Verdict, string? PerfLimit, string Note);

/// <summary>Core-to-hotspot delta and NVIDIA PerfLimit reason. The thresholds are rules of thumb.</summary>
public sealed class GpuHealthService(string userStoreDirectory)
{
    private const int Keep = 200;
    private readonly string _file = Path.Combine(userStoreDirectory, "gpu_health.json");

    public static IReadOnlyList<GpuHealth> Evaluate(IReadOnlyList<SensorReading> readings, string? perfLimit = null)
    {
        var results = new List<GpuHealth>();
        foreach (var gpu in readings.GroupBy(r => r.Hardware))
        {
            double? Find(SensorType type, string name) => gpu
                .Where(r => r.Type == type && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(r => (double?)r.Value).FirstOrDefault();
            var hot = Find(SensorType.Temperature, "GPU Hot Spot");
            var core = Find(SensorType.Temperature, "GPU Core");
            if (core is null) continue;
            var load = Find(SensorType.Load, "GPU Core");
            double? delta = hot - core;
            var verdict = delta is null || load is null or < 80 ? HotspotVerdict.Unknown
                : delta >= 30 ? HotspotVerdict.High
                : delta >= 20 ? HotspotVerdict.Watch : HotspotVerdict.Normal;
            string note = delta is null ? "This GPU reports no hotspot sensor."
                : verdict == HotspotVerdict.Unknown ? "Measure under load (80% or more)."
                : verdict == HotspotVerdict.High ? "Large gap: check cooler contact and thermal paste."
                : verdict == HotspotVerdict.Watch ? "Gap is elevated; compare again later."
                : "Gap is normal.";
            bool nvidia = gpu.Key.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            results.Add(new GpuHealth(DateTimeOffset.Now, gpu.Key, core, hot, delta, load, verdict,
                nvidia ? perfLimit : null, note));
        }
        return results;
    }

    /// <summary>Stores only under-load samples, so the history is comparable.</summary>
    public void Record(IReadOnlyList<GpuHealth> samples)
    {
        var usable = samples.Where(s => s.Verdict != HotspotVerdict.Unknown).ToList();
        if (usable.Count == 0) return;
        SnapshotPolicy.RejectLinks(userStoreDirectory, _file, _file + ".tmp");
        var history = History().Concat(usable).TakeLast(Keep).ToList();
        File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(history));
        File.Move(_file + ".tmp", _file, overwrite: true);
    }

    public IReadOnlyList<GpuHealth> History()
    {
        try
        {
            SnapshotPolicy.RejectLinks(userStoreDirectory, _file);
            return File.Exists(_file)
                ? JsonSerializer.Deserialize<List<GpuHealth>>(File.ReadAllText(_file)) ?? new()
                : new List<GpuHealth>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new List<GpuHealth>();
        }
    }
}
