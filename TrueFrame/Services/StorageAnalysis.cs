using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace TrueFrame.Services;

public enum DriveMedia { Unknown, Hdd, Ssd }
public enum DriveBus { Other, Usb, Sata, Nvme }
public enum CacheState { Unknown, Disabled, Enabled }
public enum BypassIoState { Unknown, Supported, NotSupported }
public enum FindingSeverity { Info, Warning, Critical }

public sealed record NvmeHealth(
    byte CriticalWarning, int? TemperatureC, byte AvailableSparePercent, byte SpareThresholdPercent,
    byte PercentUsed, double TerabytesWritten, ulong PowerOnHours, ulong UnsafeShutdowns, ulong MediaErrors);

public sealed record ReliabilityData(
    int? TemperatureC, int? WearPercent, ulong? PowerOnHours, ulong? ReadErrors, ulong? WriteErrors);

public sealed record PhysicalDrive(
    int Number, string Model, DriveBus Bus, DriveMedia Media, bool? TrimSupported, CacheState WriteCache,
    bool? FlushingTurnedOff, NvmeHealth? Nvme, ReliabilityData? Reliability);

public sealed record StorageVolume(
    string Root, int? DiskNumber, long TotalBytes, long FreeBytes, BypassIoState BypassIo, string? BypassIoDetail);

public sealed record GameLocation(string Name, int? DiskNumber);

public sealed record StorageFinding(FindingSeverity Severity, string Code, string Message);

/// <summary>Parsing and rules for the storage audit. No Windows calls.</summary>
public static class StorageAnalysis
{
    public const int NvmeHealthLogLength = 512;
    private const double LowFreeRatio = 0.10; // rule of thumb
    private const int HotNvmeC = 70;          // rule of thumb; drive limits differ

    /// <summary>Parses NVMe log page 02h (SMART / Health Information).</summary>
    public static NvmeHealth? ParseNvmeHealth(ReadOnlySpan<byte> log)
    {
        if (log.Length < NvmeHealthLogLength || log[..NvmeHealthLogLength].IndexOfAnyExcept((byte)0) < 0)
            return null;

        static ulong Counter(ReadOnlySpan<byte> source, int offset) =>
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset + 8, 8)) != 0
                ? ulong.MaxValue
                : BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8));

        int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log.Slice(1, 2));
        return new NvmeHealth(
            log[0], kelvin == 0 ? null : kelvin - 273, log[3], log[4], log[5],
            Counter(log, 48) * 512_000d / 1e12, // one data unit is 1000 x 512 bytes
            Counter(log, 128), Counter(log, 144), Counter(log, 160));
    }

    /// <summary>Reads the product name from a STORAGE_DEVICE_DESCRIPTOR. The serial number is never read.</summary>
    public static (string Model, DriveBus Bus) ParseDeviceDescriptor(ReadOnlySpan<byte> data)
    {
        if (data.Length < 32) return ("", DriveBus.Other);

        static string Text(ReadOnlySpan<byte> source, int offset)
        {
            if (offset <= 0 || offset >= source.Length) return "";
            var rest = source[offset..];
            var end = rest.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end < 0 ? rest : rest[..end]).Trim();
        }

        var vendor = Text(data, BinaryPrimitives.ReadInt32LittleEndian(data.Slice(12, 4)));
        var product = Text(data, BinaryPrimitives.ReadInt32LittleEndian(data.Slice(16, 4)));
        var bus = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(28, 4)) switch
        {
            7 => DriveBus.Usb,
            11 => DriveBus.Sata,
            17 => DriveBus.Nvme,
            _ => DriveBus.Other
        };
        return ($"{vendor} {product}".Trim(), bus);
    }

    /// <summary>Returns true when TRIM is on for NTFS, false when off, null when not readable.</summary>
    public static bool? ParseNtfsTrim(string output)
    {
        var match = Regex.Match(output, @"NTFS\s+DisableDeleteNotify\s*=\s*([01])", RegexOptions.IgnoreCase);
        if (!match.Success)
            match = Regex.Match(output, @"^\s*DisableDeleteNotify\s*=\s*([01])",
                RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value == "0" : null;
    }

    /// <summary>English fsutil output only; any other wording is reported as Unknown.</summary>
    public static BypassIoState ParseBypassIo(string output)
    {
        if (output.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("not currently supported", StringComparison.OrdinalIgnoreCase))
            return BypassIoState.NotSupported;
        return output.Contains("is currently supported", StringComparison.OrdinalIgnoreCase)
            ? BypassIoState.Supported
            : BypassIoState.Unknown;
    }

    public static IReadOnlyList<StorageFinding> Evaluate(
        IReadOnlyList<PhysicalDrive> drives, IReadOnlyList<StorageVolume> volumes,
        IReadOnlyList<GameLocation> games, bool? ntfsTrim)
    {
        var found = new List<StorageFinding>();
        void Add(FindingSeverity severity, string code, string message) => found.Add(new(severity, code, message));

        if (ntfsTrim == false)
            Add(FindingSeverity.Warning, "trim_off",
                "TRIM is turned off in Windows. SSD write speed can drop over time.");

        foreach (var drive in drives)
        {
            var label = $"Disk {drive.Number} ({(drive.Model.Length == 0 ? "unknown model" : drive.Model)})";
            if (drive.FlushingTurnedOff == true)
                Add(FindingSeverity.Warning, "flush_off",
                    $"{label}: write-cache flushing is turned off. A power cut can lose or corrupt data.");
            if (drive.Nvme is { } nvme)
            {
                if (nvme.CriticalWarning != 0)
                    Add(FindingSeverity.Critical, "nvme_critical",
                        $"{label}: the drive reports a critical warning (0x{nvme.CriticalWarning:X2}). Back up now.");
                if (nvme.AvailableSparePercent < nvme.SpareThresholdPercent)
                    Add(FindingSeverity.Critical, "nvme_spare",
                        $"{label}: spare capacity is below the maker's threshold. Back up now.");
                if (nvme.PercentUsed >= 90)
                    Add(FindingSeverity.Warning, "nvme_wear",
                        $"{label}: {nvme.PercentUsed}% of rated endurance is used.");
                if (nvme.MediaErrors > 0)
                    Add(FindingSeverity.Warning, "nvme_media",
                        $"{label}: {nvme.MediaErrors} media error(s) recorded.");
                if (nvme.TemperatureC >= HotNvmeC)
                    Add(FindingSeverity.Warning, "nvme_hot",
                        $"{label}: {nvme.TemperatureC} °C. The drive may slow itself down.");
            }
            if (drive.Reliability is { } counters)
            {
                if (counters.ReadErrors > 0 || counters.WriteErrors > 0)
                    Add(FindingSeverity.Warning, "disk_errors", $"{label}: uncorrected read or write errors recorded.");
                if (drive.Nvme is null && counters.WearPercent >= 90)
                    Add(FindingSeverity.Warning, "disk_wear", $"{label}: wear is at {counters.WearPercent}%.");
            }
        }

        foreach (var volume in volumes)
            if (volume.TotalBytes > 0 && (double)volume.FreeBytes / volume.TotalBytes < LowFreeRatio)
                Add(FindingSeverity.Warning, "low_space",
                    $"{volume.Root} has less than 10% free. Updates and shader caches need room.");

        foreach (var game in games)
        {
            var drive = drives.FirstOrDefault(d => d.Number == game.DiskNumber);
            if (drive is null) continue;
            if (drive.Bus == DriveBus.Usb)
                Add(FindingSeverity.Warning, "game_usb",
                    $"{game.Name} is on a USB drive. Loading and asset streaming can stutter.");
            else if (drive.Media == DriveMedia.Hdd)
                Add(FindingSeverity.Warning, "game_hdd",
                    $"{game.Name} is on a hard disk. Move it to an SSD for faster loading and streaming.");
        }

        return found.OrderByDescending(f => f.Severity).ToList();
    }
}
