using System.IO;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>Start with Windows: one per-user Run value, recorded in the snapshot store before it is written.</summary>
public sealed class StartupService(RegistryBackupService backup, PrivilegeService privileges)
{
    public const string Id = "startup.tray";
    public const string DelayPrefix = "--delay=";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TrueFrame";
    private const int DelaySeconds = 30, MaxDelaySeconds = 300;

    public CapabilityGate Gate => privileges.Check(writesMachine: false, writesPerUser: true);

    /// <summary>True only when the Run value starts this copy of TrueFrame.</summary>
    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return Gate.Allowed && key?.GetValue(ValueName) as string is { } value
                    && value.Equals(Command(), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException
                or IOException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>The delay asked for on the command line, or zero.</summary>
    public static TimeSpan Delay(IEnumerable<string> arguments)
    {
        foreach (var argument in arguments)
            if (argument.StartsWith(DelayPrefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(argument.AsSpan(DelayPrefix.Length), out int seconds))
                return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, MaxDelaySeconds));
        return TimeSpan.Zero;
    }

    /// <summary>Returns false with the reason instead of throwing.</summary>
    public bool Set(bool enabled, out string error)
    {
        error = "";
        try
        {
            var gate = Gate;
            if (!gate.Allowed)
            {
                error = gate.Reason ?? PrivilegeService.AdminRequired;
                return false;
            }
            if (enabled)
            {
                backup.Apply(Definition(Command()), antiCheatSafeMode: false);
                return true;
            }
            if (!backup.GetEntries().Any(entry => entry.Owners.Contains(Id)))
            {
                error = "TrueFrame has no record of this entry. Turn it off in Task Manager > Startup apps.";
                return false;
            }
            var errors = backup.Revert(Id);
            error = string.Join(" ", errors);
            return errors.Count == 0;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string Command()
    {
        var path = Environment.ProcessPath;
        if (path is null || Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Start TrueFrame from TrueFrame.exe to use this setting.");
        bool portable = Environment.GetCommandLineArgs().Contains("--portable", StringComparer.OrdinalIgnoreCase);
        return $"\"{path}\" --tray {DelayPrefix}{DelaySeconds}{(portable ? " --portable" : "")}";
    }

    private static TweakDefinition Definition(string command) => new()
    {
        Id = Id,
        NameKey = "ui.settings.startup",
        AntiCheatSafe = true,
        Operations = new[]
        {
            new TweakOperation
            {
                Type = OperationType.Registry,
                Path = @"HKCU\" + RunKey,
                Name = ValueName,
                ValueKind = RegistryValueKind.String,
                Value = JsonSerializer.SerializeToElement(command),
            },
        },
    };
}
