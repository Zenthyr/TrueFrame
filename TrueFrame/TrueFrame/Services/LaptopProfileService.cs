using System.Diagnostics;
using System.IO;

namespace TrueFrame.Services;

public enum LaptopContext { Quiet, Balanced, Competitive, HotWeather, Streamer }

/// <param name="Epp">Energy Performance Preference, 0 (performance) to 100 (efficiency).</param>
/// <param name="MaxCpu">Maximum processor state in percent; 99 stops turbo on most machines.</param>
public sealed record LaptopProfile(LaptopContext Context, Guid Plan, string Name, int Epp, int MaxCpu,
    bool RequiresAc, string Improves, string TradeOff);

/// <summary>Switches between TrueFrame's own power plans; the user's plans are never edited.</summary>
public sealed class LaptopProfileService(string systemStoreDirectory, PrivilegeService privileges)
{
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";

    public static readonly IReadOnlyList<LaptopProfile> Profiles = new[]
    {
        Make(LaptopContext.Quiet, 3, "Quiet / Study", 80, 99, false, "Heat, noise and battery life.", "Lower peak CPU speed."),
        Make(LaptopContext.Balanced, 4, "Balanced Everyday", 50, 100, false, "Normal responsiveness.", "No gaming-specific gain."),
        Make(LaptopContext.Competitive, 5, "Competitive Ranked", 0, 100, true, "CPU ramps to speed faster.", "More heat and fan noise."),
        Make(LaptopContext.HotWeather, 6, "Hot-Weather Thermal Lock", 60, 99, false, "Fewer thermal spikes.", "No CPU turbo; lower FPS in CPU-bound games."),
        Make(LaptopContext.Streamer, 7, "Streamer", 25, 100, true, "Sustained clocks for game plus encoder.", "Does not reserve OBS cores or VRAM.")
    };

    private static LaptopProfile Make(LaptopContext context, int id, string name, int epp, int max, bool ac,
        string improves, string tradeOff) =>
        new(context, new Guid($"7f1a2c10-5b0e-4c6a-9a51-0d2f6e8b1a0{id}"), name, epp, max, ac, improves, tradeOff);

    public CapabilityGate Gate(LaptopContext context)
    {
        var gate = privileges.Check(writesMachine: true, writesPerUser: false);
        if (!gate.Allowed) return gate;
        return Profiles.Single(p => p.Context == context).RequiresAc && PowerSourceService.OnBattery
            ? new CapabilityGate(false, "Plug in the charger first.")
            : gate;
    }

    public void Apply(LaptopContext context)
    {
        var gate = Gate(context);
        if (!gate.Allowed) throw new InvalidOperationException(gate.Reason);
        var profile = Profiles.Single(p => p.Context == context);
        var plan = profile.Plan.ToString();

        // Record the pre-edit plan once, before any change.
        var saved = Path.Combine(systemStoreDirectory, "power_plan.txt");
        if (!File.Exists(saved))
        {
            var active = System.Text.RegularExpressions.Regex.Match(PowerCfg("/getactivescheme"), "[0-9a-fA-F-]{36}").Value;
            if (!Guid.TryParse(active, out var original)) throw new InvalidOperationException("Active power plan not found.");
            if (!active.StartsWith("7f1a2c10-5b0e-4c6a-9a51-", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(saved, original.ToString());
            else throw new InvalidOperationException("A TrueFrame plan is active with no saved original; pick a Windows plan first.");
        }
        if (!PowerCfg("/list").Contains(plan, StringComparison.OrdinalIgnoreCase))
        {
            PowerCfg("/duplicatescheme", Balanced, plan);
            PowerCfg("/changename", plan, "TrueFrame " + profile.Name);
        }
        foreach (var verb in new[] { "/setacvalueindex", "/setdcvalueindex" })
        {
            PowerCfg(verb, plan, "SUB_PROCESSOR", "PERFEPP", profile.Epp.ToString());
            PowerCfg(verb, plan, "SUB_PROCESSOR", "PROCTHROTTLEMAX", profile.MaxCpu.ToString());
        }
        PowerCfg("/setactive", plan);
    }

    public void Revert() => PowerSourceService.RestoreSavedPlan(systemStoreDirectory);

    private static string PowerCfg(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException("powercfg failed: " + output);
    }
}
