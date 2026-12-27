namespace TrueFrame.Services;

/// <summary>Pure rules for storage maintenance. No Windows calls.</summary>
public static class StorageMaintenanceRules
{
    public const long UnlimitedCacheMinimumFreeBytes = 20L * 1024 * 1024 * 1024; // rule of thumb
    public static readonly TimeSpan TempMinimumAge = TimeSpan.FromHours(24);

    /// <summary>True only for a path strictly below the root, using Windows separators.</summary>
    public static bool IsInside(string root, string path)
    {
        if (root.Length == 0) return false;
        var prefix = root.TrimEnd('\\') + "\\";
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOldEnough(DateTime createdUtc, DateTime writtenUtc, TimeSpan minimumAge, DateTime nowUtc) =>
        minimumAge <= TimeSpan.Zero ||
        (nowUtc - createdUtc >= minimumAge && nowUtc - writtenUtc >= minimumAge);

    /// <summary>A first run (nothing saved) or an unreadable current list is not a change.</summary>
    public static bool DriverChanged(IReadOnlyDictionary<string, string>? saved,
        IReadOnlyDictionary<string, string> current) =>
        saved is not null && current.Any(p => !saved.TryGetValue(p.Key, out var old) || old != p.Value);

    public static string? UnlimitedCacheWarning(long freeBytes) =>
        freeBytes < UnlimitedCacheMinimumFreeBytes
            ? "Less than 20 GB is free on the cache drive. Do not set Shader Cache Size to Unlimited."
            : null;

    public static string? RetrimBlocker(StorageVolume volume, IReadOnlyList<PhysicalDrive> drives)
    {
        if (volume.Root.Length < 2 || !char.IsAsciiLetter(volume.Root[0]) || volume.Root[1] != ':')
            return "Only lettered volumes can be retrimmed.";
        var drive = drives.FirstOrDefault(d => d.Number == volume.DiskNumber);
        if (drive is null) return "The drive behind this volume is unknown.";
        if (drive.Media != DriveMedia.Ssd) return "Retrim applies to SSDs only.";
        return drive.TrimSupported == false ? "This drive does not report TRIM support." : null;
    }
}
