using System.ComponentModel;
using System.IO;
using System.Security;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record StorageTuningResult(bool Succeeded, string Message);

/// <summary>
/// Applies and reverts the fixed pagefile and NVMe power tweaks. Every change goes through
/// <see cref="RegistryBackupService"/>, so --restore-all and undo cover it. Admin only.
/// </summary>
public sealed class StorageTuningService(PrivilegeService privileges, RegistryBackupService backup)
{
    public static int RecommendedPagefileMb() =>
        StorageTuningPlan.RecommendedPagefileMb(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>Current PagingFiles lines for the preview; null when they cannot be read.</summary>
    public IReadOnlyList<string>? CurrentPagingFiles()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(StorageTuningPlan.MemoryKey[@"HKLM\".Length..]);
            return key?.GetValue("PagingFiles") as string[];
        }
        catch (SecurityException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }

    public StorageTuningResult ApplyPagefile(StorageVolume volume, IReadOnlyList<PhysicalDrive> drives,
        int sizeMb, bool antiCheatSafeMode)
    {
        if (!privileges.IsElevated) return new(false, PrivilegeService.AdminRequired);
        if (StorageTuningPlan.PagefileBlocker(volume, drives, sizeMb) is { } blocker) return new(false, blocker);
        return Apply(StorageTuningPlan.Pagefile(volume.Root[0], sizeMb), antiCheatSafeMode);
    }

    public StorageTuningResult ApplyNvmePowerLock(IReadOnlyList<PhysicalDrive> drives, bool antiCheatSafeMode) =>
        ApplyPower(drives, StorageTuningPlan.NvmePowerLock, antiCheatSafeMode);

    public StorageTuningResult ApplyNvmePermissiveMode(IReadOnlyList<PhysicalDrive> drives,
        bool antiCheatSafeMode) =>
        ApplyPower(drives, StorageTuningPlan.NvmePermissiveMode, antiCheatSafeMode);

    public StorageTuningResult Revert(string id)
    {
        if (id is not (StorageTuningPlan.PagefileId or StorageTuningPlan.NvmeLockId or StorageTuningPlan.NoppmeId))
            return new(false, "Unknown storage tweak.");
        // The machine snapshot store is unreadable without elevation, so this must not report success.
        if (!privileges.IsElevated) return new(false, PrivilegeService.AdminRequired);
        try
        {
            var errors = backup.Revert(id);
            if (errors.Count > 0) return new(false, string.Join("; ", errors));
            return new(true, id == StorageTuningPlan.PagefileId ? "Reverted; reboot needed." : "Reverted.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
            or UnauthorizedAccessException or Win32Exception)
        {
            return new(false, error.Message);
        }
    }

    private StorageTuningResult ApplyPower(IReadOnlyList<PhysicalDrive> drives,
        Func<Guid, TweakDefinition> build, bool antiCheatSafeMode)
    {
        if (!privileges.IsElevated) return new(false, PrivilegeService.AdminRequired);
        if (!drives.Any(d => d.Bus == DriveBus.Nvme)) return new(false, "No NVMe drive was found.");
        try
        {
            var tweak = build(PowerPlanNative.ActiveScheme());
            // Not every driver or Windows build registers all of these settings.
            var present = tweak.Operations.Where(o => PowerPlanNative.ReadAc(o.Path) is not null).ToList();
            return present.Count == 0
                ? new(false, "This power plan has no such NVMe setting.")
                : Apply(tweak with { Operations = present }, antiCheatSafeMode);
        }
        catch (Win32Exception error) { return new(false, error.Message); }
    }

    private StorageTuningResult Apply(TweakDefinition tweak, bool antiCheatSafeMode)
    {
        try
        {
            backup.Apply(tweak, antiCheatSafeMode); // snapshots first, rolls back on failure
            return new(true, tweak.RequiresReboot ? "Applied; reboot needed." : "Applied.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
            or UnauthorizedAccessException or Win32Exception or SecurityException)
        {
            return new(false, error.Message);
        }
    }
}
