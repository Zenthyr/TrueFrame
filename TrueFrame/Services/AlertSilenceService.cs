using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Opt-in: while a game runs, mutes the System Sounds session and, on tested builds only, turns toasts
/// off. Both are saved first, restored when the last game exits, and restored at next start after a crash.
/// </summary>
public sealed class AlertSilenceService(RegistryBackupService backup, PrivilegeService privileges,
    AntiCheatGuardService guard, Func<bool> enabled)
{
    public const string TweakId = "alerts:silence";

    /// <summary>Add a Windows build number only after toasts go off and come back on real hardware.</summary>
    private static readonly int[] ToastTestedBuilds = [];

    public static bool ToastsSupported => ToastTestedBuilds.Contains(Environment.OSVersion.Version.Build);

    /// <summary>Does nothing unless the setting is on. Returns what could not be silenced.</summary>
    public IReadOnlyList<string> Start()
    {
        if (!enabled() || !privileges.CanWritePerUser) return [];
        var notes = new List<string>();
        var operations = new List<TweakOperation>();
        try
        {
            operations.Add(new TweakOperation
            {
                Type = OperationType.SystemSoundsMute, Path = SystemSoundsNative.DefaultDeviceId(), Name = "mute",
                Value = JsonSerializer.SerializeToElement(true),
            });
        }
        catch (COMException ex) { notes.Add("System sounds were not muted: " + ex.Message); }
        if (ToastsSupported)
            operations.Add(new TweakOperation
            {
                Type = OperationType.Registry,
                Path = @"HKCU\Software\Microsoft\Windows\CurrentVersion\PushNotifications",
                Name = "ToastEnabled", ValueKind = RegistryValueKind.DWord,
                Value = JsonSerializer.SerializeToElement(0),
            });
        if (operations.Count == 0) return notes;
        backup.Apply(new TweakDefinition
        {
            Id = TweakId, NameKey = TweakId, Category = "Audio", Risk = RiskLevel.Safe,
            Domain = TweakDomain.Audio, AntiCheatSafe = true, RequiresAdmin = false,
            Operations = [.. operations],
        }, guard.SafeMode);
        return notes;
    }

    /// <summary>Restores what Start saved. Safe to call when nothing is silenced. Returns what failed.</summary>
    public IReadOnlyList<string> Stop() =>
        backup.GetEntries().Any(e => e.Owners.Contains(TweakId)) ? backup.Revert(TweakId) : [];
}
