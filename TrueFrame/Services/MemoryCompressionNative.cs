using System.Diagnostics;
using System.IO;

namespace TrueFrame.Services;

/// <summary>
/// Windows memory compression behind OperationType.MemoryCompression, through the MMAgent cmdlets.
/// Needs Administrator and the SysMain service. A change takes full effect after a reboot.
/// </summary>
internal static class MemoryCompressionNative
{
    public static bool Read() =>
        Parse(Run("$ProgressPreference='SilentlyContinue'; [string](Get-MMAgent).MemoryCompression"));

    public static void Write(bool enabled) =>
        Run((enabled ? "Enable-MMAgent" : "Disable-MMAgent") + " -MemoryCompression");

    /// <summary>Anything but True or False is refused, so an unknown state is never overwritten.</summary>
    internal static bool Parse(string output) => bool.TryParse(output.Trim(), out var enabled) ? enabled
        : throw new NotSupportedException($"Cannot read the memory compression state: '{output.Trim()}'.");

    private static string Run(string command)
    {
        var info = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; " + command })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(true);
            throw new TimeoutException("The memory compression command did not finish.");
        }
        return process.ExitCode == 0 ? output.Result : throw new InvalidOperationException(
            "Memory compression command failed. The SysMain service must be running; if it was just re-enabled, "
            + "reboot, then apply or restore again. " + error.Result.Trim());
    }
}
