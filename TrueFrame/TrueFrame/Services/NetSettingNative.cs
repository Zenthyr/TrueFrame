using System.Diagnostics;
using System.IO;

namespace TrueFrame.Services;

/// <summary>
/// TCP settings behind OperationType.NetSetting. Reads use Get-NetTCPSetting, whose enum names are not
/// localized; writes use netsh. Path is "internet" (template) or "global".
/// </summary>
internal static class NetSettingNative
{
    private static readonly Dictionary<string, (string Path, string[] Values)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["congestionprovider"] = ("internet", new[] { "ctcp", "cubic", "bbr2", "dctcp", "newreno" }),
        ["ecncapability"] = ("global", new[] { "enabled", "disabled" }),
        ["timestamps"] = ("global", new[] { "enabled", "disabled", "allowed" })
    };

    public static string Read(string path, string name)
    {
        Validate(path, name, null);
        // The property name comes from the fixed list above, never from input.
        var property = name.ToLowerInvariant() switch
        {
            "congestionprovider" => "CongestionProvider",
            "ecncapability" => "EcnCapability",
            _ => "Timestamps"
        };
        var value = Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile", "-NonInteractive", "-Command",
            $"$ErrorActionPreference='Stop'; [string](Get-NetTCPSetting -SettingName Internet).{property}")
            .Trim().ToLowerInvariant();
        // A value that cannot be written back is never overwritten.
        Validate(path, name, value);
        return value;
    }

    public static void Write(string path, string name, string value)
    {
        Validate(path, name, value);
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        var setting = $"{name.ToLowerInvariant()}={value.ToLowerInvariant()}";
        if (path == "global") Run(netsh, "int", "tcp", "set", "global", setting);
        else Run(netsh, "int", "tcp", "set", "supplemental", "template=internet", setting);
    }

    private static void Validate(string path, string name, string? value)
    {
        if (!Known.TryGetValue(name, out var known) || known.Path != path)
            throw new NotSupportedException($"Unknown TCP setting '{path}/{name}'.");
        if (value is not null && !known.Values.Contains(value, StringComparer.OrdinalIgnoreCase))
            throw new NotSupportedException($"Cannot safely back up or write {name} value '{value}'.");
    }

    private static string Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{exe} did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(true);
            throw new TimeoutException($"{Path.GetFileName(exe)} did not finish.");
        }
        return process.ExitCode == 0 ? output.Result
            : throw new InvalidOperationException($"{Path.GetFileName(exe)}: {error.Result.Trim()} {output.Result.Trim()}");
    }
}
