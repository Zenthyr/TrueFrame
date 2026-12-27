using System.IO;
using System.Reflection;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public enum BisectOutcome { Kept, Reverted, Skipped, Failed }

public sealed record BisectResult(
    string TweakId, BisectOutcome Outcome, BenchmarkDelta? Delta, double? DisplayLatencyPercent, string Note);

/// <summary>
/// Tests one Advanced or Experimental tweak at a time against a fresh baseline and keeps only wins above
/// the noise threshold. Tweaks that need a reboot cannot be tested in one session.
/// </summary>
public sealed class AutoBisectService(RegistryBackupService backup, AntiCheatGuardService guard,
    PresentMonBenchmarkService benchmark)
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);
    private string PendingFile => Path.Combine(backup.UserStoreDirectory, "bisect-pending.txt");

    public static IReadOnlyList<TweakDefinition> LoadCandidates()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tweaks.json")
            ?? throw new InvalidOperationException("tweaks.json is missing from the build.");
        return JsonSerializer.Deserialize<List<TweakDefinition>>(stream)!
            .Where(t => SnapshotPolicy.RejectDefinition(t) is null &&
                t.Risk is RiskLevel.Advanced or RiskLevel.Experimental)
            .ToList();
    }

    /// <summary>Reverts a tweak left applied by a crash during a test.</summary>
    public IReadOnlyList<string> RecoverPending()
    {
        if (!File.Exists(PendingFile)) return Array.Empty<string>();
        SnapshotPolicy.RejectLinks(backup.UserStoreDirectory, PendingFile);
        var errors = backup.Revert(File.ReadAllText(PendingFile).Trim());
        if (errors.Count == 0) File.Delete(PendingFile);
        return errors;
    }

    public async Task<IReadOnlyList<BisectResult>> RunAsync(
        IEnumerable<TweakDefinition> candidates, string presentMonPath, string processName, int seconds = 30,
        int runs = 3, double noisePercent = 3, IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (runs < 1) throw new ArgumentOutOfRangeException(nameof(runs));
        var left = RecoverPending();
        if (left.Count > 0) throw new InvalidOperationException("A previous test is not reverted: " + string.Join(" ", left));

        var results = new List<BisectResult>();
        foreach (var tweak in candidates)
        {
            token.ThrowIfCancellationRequested();
            var skip = tweak.RequiresReboot ? "Needs a reboot."
                : tweak.Operations.Any(o => o.OnlyIfPresent) ? "Depends on the adapter; apply it from its own page."
                : guard.SafeMode && !tweak.AntiCheatSafe ? "Blocked by Anti-Cheat Safe Mode."
                : backup.GetEntries().Any(e => e.Owners.Contains(tweak.Id)) ? "Already applied; revert it first."
                : null;
            if (skip is not null) { results.Add(new(tweak.Id, BisectOutcome.Skipped, null, null, skip)); continue; }

            var keep = false;
            var applied = false;
            try
            {
                progress?.Report($"{tweak.Id}: baseline. Keep the same game scene.");
                var before = await MeasureAsync(presentMonPath, processName, seconds, runs, token).ConfigureAwait(false);
                SnapshotPolicy.RejectLinks(backup.UserStoreDirectory, PendingFile);
                File.WriteAllText(PendingFile, tweak.Id);
                backup.Apply(tweak, guard.SafeMode);
                applied = true;
                await Task.Delay(Settle, token).ConfigureAwait(false);
                progress?.Report($"{tweak.Id}: testing.");
                var after = await MeasureAsync(presentMonPath, processName, seconds, runs, token).ConfigureAwait(false);
                var delta = PresentMonBenchmarkService.Compare(before, after, noisePercent);
                double? latency = before.DisplayLatencyMs is > 0 && after.DisplayLatencyMs is not null
                    ? (after.DisplayLatencyMs - before.DisplayLatencyMs) / before.DisplayLatencyMs * 100 : null;
                keep = delta.Improved;
                results.Add(new(tweak.Id, keep ? BisectOutcome.Kept : BisectOutcome.Reverted, delta, latency,
                    keep ? "Above the noise threshold." : delta.Regressed ? "Made it worse." : "No measurable change."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results.Add(new(tweak.Id, BisectOutcome.Failed, null, null, ex.Message));
            }
            finally
            {
                if (applied && !keep)
                {
                    var errors = backup.Revert(tweak.Id);
                    if (errors.Count > 0)
                        throw new InvalidOperationException($"{tweak.Id} could not be reverted: {string.Join(" ", errors)}");
                }
                if (File.Exists(PendingFile)) File.Delete(PendingFile);
            }
        }
        var log = Path.Combine(backup.UserStoreDirectory, $"bisect-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(log, JsonSerializer.Serialize(results));
        return results;
    }

    // The median of each metric across runs, so one odd run does not decide.
    private async Task<FrameStats> MeasureAsync(string path, string process, int seconds, int runs,
        CancellationToken token)
    {
        var all = new List<FrameStats>();
        for (var i = 0; i < runs; i++)
            all.Add((await benchmark.CaptureAsync(path, process, "bisect", seconds, token).ConfigureAwait(false)).Stats);
        double Median(Func<FrameStats, double> pick)
        {
            var v = all.Select(pick).OrderBy(x => x).ToArray();
            return (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
        }
        return all[0] with
        {
            AverageFps = Median(s => s.AverageFps), Low1Fps = Median(s => s.Low1Fps),
            Low01Fps = Median(s => s.Low01Fps), FrameTimeStdDevMs = Median(s => s.FrameTimeStdDevMs),
            DisplayLatencyMs = all.All(s => s.DisplayLatencyMs is not null)
                ? Median(s => s.DisplayLatencyMs!.Value) : null
        };
    }
}
