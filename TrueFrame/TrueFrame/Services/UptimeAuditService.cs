using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TrueFrame.Services;

public sealed record UptimeAudit(TimeSpan Uptime, bool Stale, bool? FastStartup, bool? ModernStandby,
    IReadOnlyList<string> WakeDevices, string? WakeTimers, IReadOnlyList<string> Notes);

/// <summary>Read-only kernel uptime, Fast Startup and Modern Standby (S0ix) audit.</summary>
public sealed class UptimeAuditService(PrivilegeService privileges)
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    public UptimeAudit Run()
    {
        var notes = new List<string>();
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        bool? fast = Try(notes, "Fast Startup", () =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power");
            return key?.GetValue("HiberbootEnabled") is int value ? value != 0 : (bool?)null;
        });
        bool? modern = Try(notes, "Modern Standby", () =>
        {
            // SYSTEM_POWER_CAPABILITIES is 76 bytes; AoAc is the byte at offset 20.
            var caps = new byte[76];
            return GetPwrCapabilities(caps) ? caps[20] != 0 : (bool?)null;
        });
        var devices = Try(notes, "Wake devices", () => Lines(PowerCfg("/devicequery", "wake_armed"))
            .Where(l => !l.Equals("NONE", StringComparison.OrdinalIgnoreCase)).ToList()) ?? new List<string>();
        string? timers = null;
        if (privileges.IsElevated) timers = Try(notes, "Wake timers", () => PowerCfg("/waketimers").Trim());
        else notes.Add("Wake timers: Admin Required.");
        bool stale = uptime > StaleAfter;
        if (stale)
            notes.Add($"Kernel has run {uptime.Days} days." +
                (fast == true ? " Fast Startup keeps it alive across Shut down; use Restart." : " Restart to clear it."));
        return new UptimeAudit(uptime, stale, fast, modern, devices, timers, notes);
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static T? Try<T>(List<string> notes, string what, Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) { notes.Add($"{what}: {ex.Message}"); return default; }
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

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities([Out] byte[] capabilities);
}
