using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TrueFrame.Services;

/// <summary>Switches power plan and primary display refresh rate on AC/battery changes.</summary>
public sealed class PowerSourceService(string dataDirectory, NvApiService? nvidia = null) : IDisposable
{
    // TrueFrame's own plans, so the user's plans are never edited.
    private const string AcPlan = "7f1a2c10-5b0e-4c6a-9a51-0d2f6e8b1a01";
    private const string BatteryPlan = "7f1a2c10-5b0e-4c6a-9a51-0d2f6e8b1a02";
    private const string Ultimate = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    private const string Saver = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private bool? _onAc;
    private string? _originalPlan;
    private int _originalHz;
    public event Action<string>? Warning;

    public void Start()
    {
        if (_originalPlan is not null) return;
        _originalPlan = Regex.Match(PowerCfg("/getactivescheme"), "[0-9a-fA-F-]{36}").Value;
        _originalHz = Current().Frequency;
        var saved = Path.Combine(dataDirectory, "power_plan.txt");
        if (!File.Exists(saved) && _originalPlan is not (AcPlan or BatteryPlan)) File.WriteAllText(saved, _originalPlan);
        SystemEvents.PowerModeChanged += OnChanged;
        Update();
    }

    private void OnChanged(object sender, PowerModeChangedEventArgs e) => Update();

    private void Update()
    {
        if (!GetSystemPowerStatus(out var status) || status.AcLine > 1) return;
        bool ac = status.AcLine == 1;
        if (ac == _onAc) return;
        _onAc = ac;
        if (!ac && nvidia is not null) Try(nvidia.ResetClocks); // first: drop any overclock or undervolt
        Try(() => Activate(ac ? AcPlan : BatteryPlan, ac ? Ultimate : Saver, ac ? "0" : "80"));
        Try(() => SetRefresh(ac ? int.MaxValue : 60));
    }

    private static void Activate(string plan, string source, string epp)
    {
        if (!PowerCfg("/list").Contains(plan, StringComparison.OrdinalIgnoreCase))
        {
            PowerCfg("/duplicatescheme", source, plan);
            PowerCfg("/changename", plan, plan == AcPlan ? "TrueFrame Performance" : "TrueFrame Battery");
        }
        PowerCfg("/setacvalueindex", plan, "SUB_PROCESSOR", "PERFEPP", epp);
        PowerCfg("/setdcvalueindex", plan, "SUB_PROCESSOR", "PERFEPP", epp);
        PowerCfg("/setactive", plan);
    }

    public static bool OnBattery => GetSystemPowerStatus(out var status) && status.AcLine == 0;

    /// <summary>Re-activates the plan that was in use before TrueFrame switched.</summary>
    public static void RestoreSavedPlan(string dataDirectory)
    {
        var saved = Path.Combine(dataDirectory, "power_plan.txt");
        if (!File.Exists(saved)) return;
        PowerCfg("/setactive", File.ReadAllText(saved).Trim());
        File.Delete(saved);
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Warning?.Invoke(ex.Message); }
    }

    public void Dispose()
    {
        if (_originalPlan is null) return;
        SystemEvents.PowerModeChanged -= OnChanged;
        Try(() => RestoreSavedPlan(dataDirectory));
        Try(() => SetRefresh(_originalHz));
        _originalPlan = null;
        _onAc = null;
    }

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

    /// <summary>Current and highest refresh rate of the primary display at its current resolution.</summary>
    public static (int Width, int Height, int Current, int Max) ReadRefresh()
    {
        var current = Current();
        var candidate = current;
        int max = current.Frequency;
        for (int i = 0; EnumDisplaySettings(null, i, ref candidate); i++)
            if (candidate.Width == current.Width && candidate.Height == current.Height
                && candidate.Bits == current.Bits && candidate.Frequency > max)
                max = candidate.Frequency;
        return (current.Width, current.Height, current.Frequency, max);
    }

    private static DevMode Current()
    {
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        if (!EnumDisplaySettings(null, -1, ref mode)) throw new InvalidOperationException("No display mode.");
        return mode;
    }

    private static void SetRefresh(int limit)
    {
        var current = Current();
        var candidate = current;
        var best = current;
        best.Frequency = 0;
        for (int i = 0; EnumDisplaySettings(null, i, ref candidate); i++)
            if (candidate.Width == current.Width && candidate.Height == current.Height
                && candidate.Bits == current.Bits && candidate.Frequency <= limit
                && candidate.Frequency > best.Frequency)
                best = candidate;
        if (best.Frequency == 0 || best.Frequency == current.Frequency) return;
        if (ChangeDisplaySettingsEx(null, ref best, IntPtr.Zero, 0, IntPtr.Zero) != 0)
            throw new InvalidOperationException("Refresh rate change was rejected.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte AcLine, Flag, Percent, Saver; public int Life, FullLife; }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode, Size = 220)]
    private struct DevMode
    {
        [FieldOffset(68)] public short Size;
        [FieldOffset(168)] public int Bits;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? device, int index, ref DevMode mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? device, ref DevMode mode, IntPtr window, int flags, IntPtr param);
}
