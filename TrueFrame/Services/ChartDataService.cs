using System.Globalization;
using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

public enum ChartKind { Line, Bar }
public sealed record ChartPoint(DateTime Time, double Value, string Detail);
/// <summary>Group is user data (game, GPU, ISP prefix); MetricKey is a localization key.</summary>
public sealed record ChartSeries(string Group, string MetricKey, IReadOnlyList<ChartPoint> Points);
public sealed record ChartData(string TitleKey, string Unit, ChartKind Kind, IReadOnlyList<ChartSeries> Series,
    string? Problem);
/// <summary>The last two captures of one game. Capture conditions are not controlled, so it shows no cause.</summary>
public sealed record FpsChange(string Game, string FromLabel, string ToLabel, BenchmarkDelta Delta);
public sealed record ChartSet(ChartData Fps, IReadOnlyList<FpsChange> Changes, ChartData Bisect, ChartData Thermal,
    ChartData Ping, ChartData Loss);

/// <summary>Turns the local history files into chart series. Read-only and offline.</summary>
public sealed class ChartDataService(Func<IReadOnlyList<BenchmarkReport>> reports,
    Func<IReadOnlyList<GpuHealth>> health, Func<IReadOnlyList<RouteRecord>> routes, string userStoreDirectory)
{
    private const int MaxPoints = 100;
    private const int MaxLogBytes = 1024 * 1024;

    public ChartSet Build(CancellationToken token = default)
    {
        IReadOnlyList<FpsChange> changes = [];
        var fps = Chart("ui.charts.fps", "FPS", ChartKind.Line, () =>
        {
            var games = reports().Where(r => r?.Stats is not null && !string.IsNullOrEmpty(r.Game))
                .GroupBy(r => r.Game, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Game: g.Key, Runs: g.OrderBy(r => r.Taken).ToList())).ToList();
            changes = games.Where(g => g.Runs.Count > 1).Select(g => new FpsChange(g.Game, g.Runs[^2].Label,
                g.Runs[^1].Label, PresentMonBenchmarkService.Compare(g.Runs[^2].Stats, g.Runs[^1].Stats))).ToList();
            return games.SelectMany(g => new[]
            {
                Series(g.Game, "ui.charts.fps.average", g.Runs.Select(r => Point(r.Taken, r.Stats.AverageFps, r))),
                Series(g.Game, "ui.charts.fps.low1", g.Runs.Select(r => Point(r.Taken, r.Stats.Low1Fps, r))),
            });
        });
        token.ThrowIfCancellationRequested();

        var bisect = Chart("ui.charts.bisect", "tweaks", ChartKind.Bar, BisectSeries);
        token.ThrowIfCancellationRequested();

        var thermal = Chart("ui.charts.thermal", "°C", ChartKind.Line, () => health()
            .Where(h => h?.Gpu is not null).GroupBy(h => h.Gpu)
            .SelectMany(g => new[]
            {
                Series(g.Key, "ui.charts.thermal.core", g.OrderBy(h => h.Time).Where(h => h.Core is not null)
                    .Select(h => new ChartPoint(h.Time.LocalDateTime, h.Core!.Value, h.Note ?? ""))),
                Series(g.Key, "ui.charts.thermal.hotspot", g.OrderBy(h => h.Time).Where(h => h.Hotspot is not null)
                    .Select(h => new ChartPoint(h.Time.LocalDateTime, h.Hotspot!.Value, h.Note ?? ""))),
            }));
        token.ThrowIfCancellationRequested();

        List<RouteRecord>? records = null;
        List<RouteRecord> Records() => records ??= routes()
            .Where(r => r?.Prefix is not null && r.Region is not null).OrderBy(r => r.Time).ToList();

        var ping = Chart("ui.charts.ping", "ms", ChartKind.Line, () => Records().GroupBy(r => $"{r.Prefix} → {r.Region}")
            .Select(g => Series(g.Key, "ui.charts.ping.average", g.Where(r => r.AvgMs is not null)
                .Select(r => new ChartPoint(r.Time, r.AvgMs!.Value, "")))));
        var loss = Chart("ui.charts.loss", "%", ChartKind.Line, () => Records().GroupBy(r => $"{r.Prefix} → {r.Region}")
            .Select(g => Series(g.Key, "ui.charts.loss.percent",
                g.Select(r => new ChartPoint(r.Time, r.LossPercent, "")))));

        return new(fps, changes, bisect, thermal, ping, loss);
    }

    // One bar per outcome per run; the run time comes from the log's file name.
    private IEnumerable<ChartSeries> BisectSeries()
    {
        var runs = new List<(DateTime Time, List<BisectResult> Results)>();
        if (Directory.Exists(userStoreDirectory))
            foreach (var file in Directory.EnumerateFiles(userStoreDirectory, "bisect-*.json"))
            {
                var stamp = Path.GetFileNameWithoutExtension(file)["bisect-".Length..];
                if (!DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var time)) continue;
                try
                {
                    if (new FileInfo(file).Length > MaxLogBytes) continue;
                    if (JsonSerializer.Deserialize<List<BisectResult>>(File.ReadAllText(file)) is { } results)
                        runs.Add((time, results.Where(r => r is not null).ToList()));
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Skipped {file}: {ex.Message}");
                }
            }
        runs.Sort((a, b) => a.Time.CompareTo(b.Time));
        return Enum.GetValues<BisectOutcome>().Select(outcome => Series("",
            "ui.charts.bisect." + outcome.ToString().ToLowerInvariant(),
            runs.Select(run => new ChartPoint(run.Time, run.Results.Count(r => r.Outcome == outcome),
                string.Join(", ", run.Results.Where(r => r.Outcome == outcome).Select(r => r.TweakId))))));
    }

    private static ChartPoint Point(DateTimeOffset taken, double value, BenchmarkReport report) =>
        new(taken.LocalDateTime, value, $"{report.Label} · {report.GpuDriver}");

    private static ChartSeries Series(string group, string metric, IEnumerable<ChartPoint> points) =>
        new(group, metric, points.Where(p => double.IsFinite(p.Value)).TakeLast(MaxPoints).ToList());

    // One unreadable source must not blank the other charts.
    private static ChartData Chart(string title, string unit, ChartKind kind, Func<IEnumerable<ChartSeries>> build)
    {
        try { return new(title, unit, kind, build().Where(s => s.Points.Count > 0).ToList(), null); }
        catch (Exception ex) { return new(title, unit, kind, [], ex.Message); }
    }
}
