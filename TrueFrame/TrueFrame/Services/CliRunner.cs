using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>
/// --benchmark SECONDS [--spikes] --process game.exe --presentmon PATH
/// --bisect [--seconds N] --process game.exe --presentmon PATH
/// </summary>
public static class CliRunner
{
    public static bool IsRequested(string[] args) => args.Any(a =>
        a.Equals("--benchmark", StringComparison.OrdinalIgnoreCase) ||
        a.Equals("--bisect", StringComparison.OrdinalIgnoreCase));

    public static async Task<int> RunAsync(string[] args, RegistryBackupService backup, PrivilegeService privileges)
    {
        string? Value(string flag)
        {
            var i = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var process = Value("--process") ?? throw new ArgumentException("Missing --process game.exe");
        var presentMon = Value("--presentmon") ?? throw new ArgumentException("Missing --presentmon PATH");
        var benchmark = new PresentMonBenchmarkService(backup, privileges);
        var options = new JsonSerializerOptions { WriteIndented = true };
        var failed = false;
        string output;

        if (args.Contains("--bisect", StringComparer.OrdinalIgnoreCase))
        {
            var bisect = new AutoBisectService(backup, new AntiCheatGuardService(), benchmark);
            var seconds = int.TryParse(Value("--seconds"), out var s) ? s : 30;
            var results = await bisect.RunAsync(AutoBisectService.LoadCandidates(), presentMon, process, seconds,
                progress: new Progress<string>(Console.WriteLine));
            failed = results.Any(r => r.Outcome == BisectOutcome.Failed);
            output = JsonSerializer.Serialize(results, options);
        }
        else
        {
            if (!int.TryParse(Value("--benchmark"), out var seconds))
                throw new ArgumentException("Use --benchmark 15, 30 or 60.");
            output = args.Contains("--spikes", StringComparer.OrdinalIgnoreCase)
                ? JsonSerializer.Serialize(await new SpikeCorrelatorService(benchmark, privileges, backup)
                    .CaptureAsync(presentMon, process, seconds), options)
                : JsonSerializer.Serialize(
                    await benchmark.CaptureAsync(presentMon, process, "cli", seconds), options);
        }
        Console.WriteLine(output);
        // An elevated process does not write into the user-writable store for this.
        var directory = privileges.IsElevated ? backup.SystemStoreDirectory : backup.UserStoreDirectory;
        File.WriteAllText(Path.Combine(directory, "cli-result.json"), output);
        return failed ? 1 : 0;
    }
}
