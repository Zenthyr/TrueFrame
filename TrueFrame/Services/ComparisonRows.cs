using System.Globalization;

namespace TrueFrame.Services;

public enum ComparisonOutcome { Same, Better, Worse, Changed, Unknown }

/// <summary>One side-by-side line. LabelKey is a language-file key; Before, After and Delta are display text,
/// except when ValuesAreKeys is true, where Before and After are language-file keys too.</summary>
public sealed record ComparisonRow(
    string LabelKey, string Before, string After, string Delta, ComparisonOutcome Outcome,
    bool ValuesAreKeys = false);

public sealed record DriverComparison(
    BenchmarkReport Before, BenchmarkReport After, IReadOnlyList<ComparisonRow> Rows);

public enum ProfileSection { Tweak, GameProfile }

/// <summary>Name is a tweak id or process name, already cleaned. LeftKey and RightKey are language-file keys.</summary>
public sealed record ProfileCompareRow(
    ProfileSection Section, string Name, string LeftKey, string RightKey, ComparisonOutcome Outcome);

public static class ComparisonRows
{
    public const string Missing = "\u2014";
    private const string Prefix = "ui.compare.row.";

    private enum Direction { HigherIsBetter, LowerIsBetter, Neutral }

    public static IReadOnlyList<ComparisonRow> Frames(
        FrameStats before, FrameStats after, double noisePercent = 3, IFormatProvider? format = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        format ??= CultureInfo.CurrentCulture;

        ComparisonRow Row(string id, double? a, double? b, Direction direction, string digits = "F1") =>
            Number(Prefix + id, a, b, direction, noisePercent, digits, format);

        return
        [
            Row("frames", before.Frames, after.Frames, Direction.Neutral, "F0"),
            Row("averageFps", before.AverageFps, after.AverageFps, Direction.HigherIsBetter),
            Row("low1Fps", before.Low1Fps, after.Low1Fps, Direction.HigherIsBetter),
            Row("low01Fps", before.Low01Fps, after.Low01Fps, Direction.HigherIsBetter),
            Row("medianFrameMs", before.MedianFrameMs, after.MedianFrameMs, Direction.LowerIsBetter, "F2"),
            Row("stdDevMs", before.FrameTimeStdDevMs, after.FrameTimeStdDevMs, Direction.LowerIsBetter, "F2"),
            Spikes(before, after, noisePercent, format),
            Row("cpuBusyMs", before.CpuBusyMs, after.CpuBusyMs, Direction.Neutral, "F2"),
            Row("gpuBusyMs", before.GpuBusyMs, after.GpuBusyMs, Direction.Neutral, "F2"),
            Row("presentApiMs", before.PresentApiMs, after.PresentApiMs, Direction.Neutral, "F2"),
            Row("displayLatencyMs", before.DisplayLatencyMs, after.DisplayLatencyMs, Direction.LowerIsBetter, "F2"),
            Text(Prefix + "presentMode", before.PresentMode, after.PresentMode),
            Text(Prefix + "bottleneck",
                "ui.compare.bottleneck." + before.Bottleneck,
                "ui.compare.bottleneck." + after.Bottleneck) with { ValuesAreKeys = true },
        ];
    }

    /// <summary>Newest capture of a game against the newest earlier capture of it on a different GPU driver.
    /// Returns null when there is no such pair or a driver could not be read.</summary>
    public static DriverComparison? Drivers(
        IReadOnlyList<BenchmarkReport> history, string game, double noisePercent = 3,
        IFormatProvider? format = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        static bool Known(BenchmarkReport r) =>
            !string.IsNullOrWhiteSpace(r.GpuDriver) && r.GpuDriver != "unknown";

        var runs = history
            .Where(r => Known(r) && r.Game.Equals(game, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Taken)
            .ToList();
        if (runs.Count == 0) return null;
        var latest = runs[^1];
        var previous = runs.LastOrDefault(r => r.GpuDriver != latest.GpuDriver);
        if (previous is null) return null;

        var rows = new List<ComparisonRow> { Text(Prefix + "gpuDriver", previous.GpuDriver, latest.GpuDriver) };
        rows.AddRange(Frames(previous.Stats, latest.Stats, noisePercent, format));
        return new DriverComparison(previous, latest, rows);
    }

    /// <summary>Spikes are compared per 1000 frames so that captures of different length stay comparable.
    /// A difference under 0.5 per 1000 frames counts as noise.</summary>
    private static ComparisonRow Spikes(
        FrameStats before, FrameStats after, double noisePercent, IFormatProvider format)
    {
        double? a = before.Frames > 0 ? before.Spikes * 1000d / before.Frames : null;
        double? b = after.Frames > 0 ? after.Spikes * 1000d / after.Frames : null;
        var row = Number(Prefix + "spikesPer1000", a, b, Direction.LowerIsBetter, noisePercent, "F2", format);
        return a is { } x && b is { } y && Math.Abs(y - x) < 0.5
            ? row with { Outcome = ComparisonOutcome.Same }
            : row;
    }

    private static ComparisonRow Number(
        string key, double? before, double? after, Direction direction, double noisePercent,
        string digits, IFormatProvider format)
    {
        double? a = before is { } x && double.IsFinite(x) ? x : null;
        double? b = after is { } y && double.IsFinite(y) ? y : null;
        var left = a?.ToString(digits, format) ?? Missing;
        var right = b?.ToString(digits, format) ?? Missing;
        if (a is not { } from || b is not { } to)
            return new ComparisonRow(key, left, right, Missing, ComparisonOutcome.Unknown);

        double? percent = from == 0 ? null : (to - from) / Math.Abs(from) * 100;
        var delta = percent is { } p
            ? (p > 0 ? "+" : "") + p.ToString("F1", format) + "%"
            : to == from ? 0d.ToString("F1", format) + "%" : Missing;

        var same = percent is { } change ? Math.Abs(change) <= noisePercent : to == from;
        var outcome = same ? ComparisonOutcome.Same
            : direction == Direction.Neutral ? ComparisonOutcome.Changed
            : (to > from) == (direction == Direction.HigherIsBetter) ? ComparisonOutcome.Better
            : ComparisonOutcome.Worse;
        return new ComparisonRow(key, left, right, delta, outcome);
    }

    private static ComparisonRow Text(string key, string? before, string? after)
    {
        var a = string.IsNullOrWhiteSpace(before) ? Missing : before;
        var b = string.IsNullOrWhiteSpace(after) ? Missing : after;
        var outcome = a == Missing || b == Missing ? ComparisonOutcome.Unknown
            : a.Equals(b, StringComparison.OrdinalIgnoreCase) ? ComparisonOutcome.Same
            : ComparisonOutcome.Changed;
        return new ComparisonRow(key, a, b, "", outcome);
    }
}
