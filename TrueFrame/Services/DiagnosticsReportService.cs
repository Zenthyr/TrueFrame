using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record TweakConflict(string Target, IReadOnlyList<string> TweakIds);
public sealed record DriftReport(IReadOnlyList<string> Drifted, IReadOnlyList<string> Unreadable,
    IReadOnlyList<string> Errors, int Applied);

/// <summary>Read-only health score, tweak conflict and drift checks.</summary>
public static class DiagnosticsReportService
{
    /// <summary>Pass = 1, warning = 0.5, fail = 0. Null when no check returned a result.</summary>
    public static int? HealthScore(int passed, int warnings, int failed)
    {
        int known = passed + warnings + failed;
        return known <= 0 ? null : (int)Math.Round(100.0 * (passed + 0.5 * warnings) / known);
    }

    /// <summary>Tweaks that write different values to the same setting.</summary>
    public static IReadOnlyList<TweakConflict> FindConflicts(IEnumerable<TweakDefinition> tweaks) => tweaks
        .SelectMany(t => t.Operations.Select(op => (t.Id, op)))
        .GroupBy(x => $"{x.op.Type}|{x.op.Path}|{x.op.Name}", StringComparer.OrdinalIgnoreCase)
        .Where(g => g.Select(x => x.op.Value.GetRawText()).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        .Select(g => new TweakConflict(g.Key, g.Select(x => x.Id).Distinct().ToList()))
        .Where(c => c.TweakIds.Count > 1)
        .ToList();

    /// <summary>
    /// Applied tweaks whose values changed since, for example after a Windows update. This is not a comparison
    /// with stock Windows: the catalog holds no stock values.
    /// </summary>
    public static DriftReport ScanDrift(TweakEngineService engine)
    {
        var drifted = new List<string>();
        var unreadable = new List<string>();
        var errors = new List<string>();
        int applied = 0;
        foreach (var tweak in engine.Tweaks)
        {
            try
            {
                if (!engine.Gate(tweak.Id).Allowed) { unreadable.Add(tweak.Id); continue; }
                if (!engine.HasSnapshot(tweak.Id)) continue;
                applied++;
                if (engine.GetState(tweak.Id) == TweakState.Drifted) drifted.Add(tweak.Id);
            }
            catch (Exception ex) { errors.Add($"{tweak.Id}: {ex.Message}"); }
        }
        return new(drifted, unreadable, errors, applied);
    }
}
