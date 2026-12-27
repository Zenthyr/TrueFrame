using System.Globalization;
using System.IO;
using System.Text;

namespace TrueFrame.Services;

public enum Bottleneck { Unknown, GpuBound, Mixed, CpuOrCapBound }

public sealed record FrameStats(
    int Frames, double AverageFps, double Low1Fps, double Low01Fps, double FrameTimeStdDevMs,
    double MedianFrameMs, int Spikes, double? CpuBusyMs, double? GpuBusyMs, double? PresentApiMs,
    double? DisplayLatencyMs, string PresentMode, Bottleneck Bottleneck);

/// <summary>Reads PresentMon 1.x and 2.x CSV. Columns are found by name; "NA" cells are ignored.</summary>
public static class PresentMonCsv
{
    public static FrameStats ParseFile(string path) => Parse(File.ReadLines(path));

    public static FrameStats Parse(IEnumerable<string> lines)
    {
        using var rows = lines.GetEnumerator();
        if (!rows.MoveNext()) throw new InvalidDataException("The CSV file is empty.");
        var header = Split(rows.Current);
        int Column(params string[] names) =>
            header.FindIndex(h => names.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase));

        var frame = Column("MsBetweenPresents", "FrameTime");
        if (frame < 0) throw new InvalidDataException("This is not a PresentMon CSV: no frame time column.");
        int cpu = Column("MsCPUBusy", "CPUBusy"), gpu = Column("MsGPUBusy", "GPUBusy"),
            api = Column("MsInPresentAPI"), latency = Column("DisplayLatency", "MsUntilDisplayed"),
            mode = Column("PresentMode"), chain = Column("SwapChainAddress");

        // A game can have several swap chains; only the busiest one is measured.
        var chains = new Dictionary<string, List<List<string>>>();
        while (rows.MoveNext())
        {
            var cells = Split(rows.Current);
            if (cells.Count != header.Count) continue; // truncated last line
            var id = chain < 0 ? "" : cells[chain];
            if (!chains.TryGetValue(id, out var list)) chains[id] = list = new();
            list.Add(cells);
        }
        var data = chains.Values.OrderByDescending(c => c.Count).FirstOrDefault() ?? new();

        static double? Number(List<string> cells, int column) =>
            column >= 0 && double.TryParse(cells[column], NumberStyles.Float, CultureInfo.InvariantCulture,
                out var v) && double.IsFinite(v) ? v : null;
        double? Mean(int column)
        {
            var values = data.Select(c => Number(c, column)).OfType<double>().ToList();
            return values.Count == 0 ? null : values.Average();
        }

        var times = data.Select(c => Number(c, frame)).OfType<double>().Where(v => v > 0).ToArray();
        if (times.Length < 100) throw new InvalidDataException("Fewer than 100 frames were captured.");
        var sorted = times.OrderBy(v => v).ToArray();
        var median = sorted[sorted.Length / 2];
        var mean = times.Average();
        // "Low" FPS is the frame rate of the average of the slowest 1% (or 0.1%) of frames.
        double Low(double share) => 1000 / sorted.TakeLast(Math.Max(1, (int)(sorted.Length * share))).Average();

        var gpuMs = Mean(gpu);
        var ratio = gpuMs / mean;
        var bottleneck = ratio is null ? Bottleneck.Unknown
            : ratio >= 0.9 ? Bottleneck.GpuBound
            : ratio < 0.75 ? Bottleneck.CpuOrCapBound : Bottleneck.Mixed;
        var presentMode = mode < 0 ? ""
            : data.GroupBy(c => c[mode]).OrderByDescending(g => g.Count()).First().Key;

        return new FrameStats(times.Length, 1000 / mean, Low(0.01), Low(0.001),
            Math.Sqrt(times.Sum(v => (v - mean) * (v - mean)) / times.Length), median,
            times.Count(v => v > 2 * median), Mean(cpu), gpuMs, Mean(api), Mean(latency), presentMode, bottleneck);
    }

    private static List<string> Split(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') quoted = !quoted;
            else if (ch == ',' && !quoted) { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString());
        return cells;
    }
}
