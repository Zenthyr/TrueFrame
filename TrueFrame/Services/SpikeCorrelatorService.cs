using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace TrueFrame.Services;

public sealed record SpikeCause(DateTime Time, double FrameMs, IReadOnlyList<string> CoincidedWith);

public sealed record SpikeReport(BenchmarkReport Benchmark, IReadOnlyList<SpikeCause> Spikes, string? Warning);

/// <summary>
/// Matches frame spikes (over 2x the median) with kernel ETW activity in the same 100 ms. A match is a
/// coincidence in time, not proof of cause. Driver DPC attribution is not done here. Admin only.
/// </summary>
public sealed class SpikeCorrelatorService(PresentMonBenchmarkService benchmark, PrivilegeService privileges,
    RegistryBackupService backup)
{
    private const long Bucket = TimeSpan.TicksPerMillisecond * 100;

    private sealed class Activity
    {
        public readonly Dictionary<long, long> DiskBytes = new();
        public readonly Dictionary<long, Dictionary<string, int>> Cpu = new();
        public readonly List<(DateTime Time, string Name)> Starts = new();
    }

    public async Task<SpikeReport> CaptureAsync(string presentMonPath, string processName, int seconds,
        CancellationToken token = default)
    {
        if (!privileges.IsElevated) throw new UnauthorizedAccessException("Admin Required for kernel tracing.");
        var csv = Path.Combine(backup.UserStoreDirectory, $"spikes-{Guid.NewGuid():N}.csv");
        var activity = new Activity();
        try
        {
            BenchmarkReport report;
            using (var session = new TraceEventSession("TrueFrame-Spikes"))
            {
                session.EnableKernelProvider(KernelTraceEventParser.Keywords.Process |
                    KernelTraceEventParser.Keywords.DiskIO | KernelTraceEventParser.Keywords.Profile);
                var kernel = session.Source.Kernel;
                kernel.ProcessStart += (ProcessTraceData e) => activity.Starts.Add((e.TimeStamp, e.ProcessName));
                void Disk(DiskIOTraceData e)
                {
                    var key = e.TimeStamp.Ticks / Bucket;
                    activity.DiskBytes[key] = activity.DiskBytes.GetValueOrDefault(key) + e.TransferSize;
                }
                kernel.DiskIORead += Disk;
                kernel.DiskIOWrite += Disk;
                kernel.PerfInfoSample += (SampledProfileTraceData e) =>
                {
                    if (e.ProcessID == 0) return; // idle
                    var key = e.TimeStamp.Ticks / Bucket;
                    if (!activity.Cpu.TryGetValue(key, out var map)) activity.Cpu[key] = map = new();
                    map[e.ProcessName] = map.GetValueOrDefault(e.ProcessName) + 1;
                };
                var processing = Task.Run(() => session.Source.Process(), CancellationToken.None);
                try
                {
                    report = await benchmark.CaptureAsync(presentMonPath, processName, "spikes", seconds, token, csv)
                        .ConfigureAwait(false);
                }
                finally
                {
                    session.Stop();
                    await processing.ConfigureAwait(false);
                }
            }
            return Correlate(report, File.ReadAllLines(csv), activity, Path.GetFileNameWithoutExtension(processName));
        }
        finally { File.Delete(csv); }
    }

    private static SpikeReport Correlate(BenchmarkReport report, string[] lines, Activity activity, string game)
    {
        var header = lines[0].Split(',');
        int Column(params string[] names) =>
            Array.FindIndex(header, h => names.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase));
        int time = Column("CPUStartDateTime"), frame = Column("MsBetweenPresents", "FrameTime");
        if (time < 0 || frame < 0)
            return new(report, Array.Empty<SpikeCause>(), "This PresentMon build wrote no date and time column.");

        var diskMedian = activity.DiskBytes.Count == 0 ? 0
            : activity.DiskBytes.Values.OrderBy(v => v).ElementAt(activity.DiskBytes.Count / 2);
        var diskLimit = Math.Max(diskMedian * 3, 4L * 1024 * 1024);
        var averageSamples = activity.Cpu.Values.SelectMany(m => m).GroupBy(p => p.Key)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Value) / (double)activity.Cpu.Count);

        var spikes = new List<SpikeCause>();
        var matchedWindow = 0;
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(',');
            if (cells.Length != header.Length ||
                !double.TryParse(cells[frame], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ||
                ms <= 2 * report.Stats.MedianFrameMs) continue;
            // Nanosecond fractions are cut to the 7 digits DateTime accepts. Treated as local time (verify).
            var text = Regex.Replace(cells[time], @"(\.\d{7})\d+", "$1");
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;

            var key = at.Ticks / Bucket;
            if (activity.Cpu.ContainsKey(key)) matchedWindow++;
            var found = new List<string>();
            for (var k = key - 1; k <= key + 1; k++)
            {
                if (activity.DiskBytes.GetValueOrDefault(k) > diskLimit)
                    found.Add($"disk burst ({activity.DiskBytes[k] / 1048576} MB in 100 ms)");
                if (!activity.Cpu.TryGetValue(k, out var map)) continue;
                var total = map.Values.Sum();
                foreach (var (name, count) in map)
                    if (!name.Equals(game, StringComparison.OrdinalIgnoreCase) && count >= total * 0.10 &&
                        count >= 2 * averageSamples[name])
                        found.Add($"CPU burst: {name}");
            }
            found.AddRange(activity.Starts.Where(s => Math.Abs((s.Time - at).TotalMilliseconds) <= 100)
                .Select(s => $"process started: {s.Name}"));
            spikes.Add(new(at, ms, found.Distinct().ToList()));
        }
        var warning = spikes.Count > 0 && matchedWindow == 0
            ? "Frame and trace timestamps did not line up, so no cause can be named."
            : null;
        return new(report, spikes, warning);
    }
}
