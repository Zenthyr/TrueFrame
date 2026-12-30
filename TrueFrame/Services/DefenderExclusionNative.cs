using System.Diagnostics;
using System.IO;

namespace TrueFrame.Services;

/// <summary>
/// One Defender path exclusion behind OperationType.DefenderExclusion, through the MpPreference cmdlets.
/// Needs Administrator. The folder travels in an environment variable, so it is never parsed as script.
/// </summary>
internal static class DefenderExclusionNative
{
    public static bool Read(string folder)
    {
        var output = Run(folder, "[string](@((Get-MpPreference).ExclusionPath) -contains $env:TF_PATH)").Trim();
        return bool.TryParse(output, out var excluded) ? excluded
            : throw new NotSupportedException($"Cannot read the Defender exclusions: '{output}'.");
    }

    public static void Write(string folder, bool excluded) => Run(folder,
        (excluded ? "Add-MpPreference" : "Remove-MpPreference") + " -ExclusionPath $env:TF_PATH");

    private static string Run(string folder, string command)
    {
        var info = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["TF_PATH"] = folder;
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + command })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(true);
            throw new TimeoutException("The Defender command did not finish.");
        }
        return process.ExitCode == 0 ? output.Result : throw new InvalidOperationException(
            "Defender command failed (another antivirus or a policy may be in control): " + error.Result.Trim());
    }
}
