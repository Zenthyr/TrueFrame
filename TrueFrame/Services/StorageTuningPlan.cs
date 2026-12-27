using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>Builds the fixed pagefile and NVMe power tweaks and their limits. No Windows calls.</summary>
public static class StorageTuningPlan
{
    public const string PagefileId = "storage_fixed_pagefile";
    public const string NvmeLockId = "nvme_power_lock";
    public const string NoppmeId = "nvme_noppme";
    public const int MinimumPagefileMb = 1024;
    public const int MaximumPagefileMb = 65536;
    public const long FreeSpaceMarginBytes = 10L * 1024 * 1024 * 1024; // rule of thumb

    public const string MemoryKey =
        @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

    private const string DiskSubgroup = "0012ee47-9041-4b5d-9b77-535fba8b1442";
    private const string PrimaryIdleTimeout = "d639518a-e56d-4345-8af2-b9f32fb26109";
    private const string PrimaryTolerance = "fc95af4d-40e7-4b6d-835a-56d131dbc80e";
    private const string SecondaryTolerance = "dbc9e238-6de9-49e3-92cd-8c2b4946b472";
    private const string Noppme = "fc7372b6-ab2d-43ee-8797-15e9841f2cca";

    /// <summary>Rule of thumb: RAM plus pagefile near 48 GB, with the file between 8 and 32 GB.</summary>
    public static int RecommendedPagefileMb(long ramBytes)
    {
        if (ramBytes <= 0) throw new ArgumentOutOfRangeException(nameof(ramBytes));
        var ramGb = (int)Math.Round(ramBytes / (1024d * 1024 * 1024));
        return Math.Clamp(48 - ramGb, 8, 32) * 1024;
    }

    public static string? PagefileBlocker(StorageVolume volume, IReadOnlyList<PhysicalDrive> drives, int sizeMb)
    {
        if (sizeMb is < MinimumPagefileMb or > MaximumPagefileMb) return "Choose 1 GB to 64 GB.";
        if (volume.Root.Length < 2 || !char.IsAsciiLetter(volume.Root[0]) || volume.Root[1] != ':')
            return "The pagefile needs a lettered volume.";
        var drive = drives.FirstOrDefault(d => d.Number == volume.DiskNumber);
        if (drive is null) return "The drive behind this volume is unknown.";
        if (drive.Bus == DriveBus.Usb) return "Do not put the pagefile on a USB drive.";
        if (drive.Media != DriveMedia.Ssd) return "Put the fixed pagefile on an SSD.";
        return volume.FreeBytes < sizeMb * 1024L * 1024 + FreeSpaceMarginBytes
            ? "Not enough free space: the file size plus 10 GB is needed."
            : null;
    }

    public static TweakDefinition Pagefile(char driveLetter, int sizeMb)
    {
        if (!char.IsAsciiLetter(driveLetter)) throw new ArgumentOutOfRangeException(nameof(driveLetter));
        if (sizeMb is < MinimumPagefileMb or > MaximumPagefileMb)
            throw new ArgumentOutOfRangeException(nameof(sizeMb));
        var line = $@"{char.ToUpperInvariant(driveLetter)}:\pagefile.sys {sizeMb} {sizeMb}";
        return Define(PagefileId, RiskLevel.Moderate, EvidenceTier.Anecdotal, TweakDomain.Storage | TweakDomain.Memory,
            reboot: true, new[]
            {
                new TweakOperation
                {
                    Type = OperationType.Registry, Path = MemoryKey, Name = "PagingFiles",
                    ValueKind = RegistryValueKind.MultiString,
                    Value = JsonSerializer.SerializeToElement(new[] { line })
                }
            });
    }

    /// <summary>Idle timeout and latency tolerances set to 0 on AC, so the drive stays awake (verify).</summary>
    public static TweakDefinition NvmePowerLock(Guid scheme) =>
        Define(NvmeLockId, RiskLevel.Advanced, EvidenceTier.Anecdotal, TweakDomain.Storage, reboot: false, new[]
        {
            Power(scheme, PrimaryIdleTimeout, 0),
            Power(scheme, PrimaryTolerance, 0),
            Power(scheme, SecondaryTolerance, 0)
        });

    /// <summary>Permissive mode. The spec lists it, but it does not stop the drive from sleeping.</summary>
    public static TweakDefinition NvmePermissiveMode(Guid scheme) =>
        Define(NoppmeId, RiskLevel.Advanced, EvidenceTier.Placebo, TweakDomain.Storage, reboot: false,
            new[] { Power(scheme, Noppme, 1) });

    private static TweakOperation Power(Guid scheme, string setting, uint value) => new()
    {
        Type = OperationType.PowerSetting,
        Path = $@"{scheme:D}\{DiskSubgroup}\{setting}",
        Value = JsonSerializer.SerializeToElement(value),
        OnlyIfPresent = true
    };

    private static TweakDefinition Define(string id, RiskLevel risk, EvidenceTier evidence, TweakDomain domain,
        bool reboot, IReadOnlyList<TweakOperation> operations) => new()
    {
        Id = id,
        NameKey = $"tweak.{id}",
        Category = "Storage",
        Risk = risk,
        AntiCheatSafe = true,
        RequiresReboot = reboot,
        Effect = "Unproven",
        Domain = domain,
        Evidence = evidence,
        RequiresAdmin = true,
        ImprovesText = $"tweak.{id}.improves",
        TradeOffText = $"tweak.{id}.tradeoff",
        Operations = operations
    };
}
