using System.IO;

namespace TrueFrame.Services;

public enum StorageChoice { Installed, Portable, BlockedByInstalledBackups, PortableNotWritable }

public sealed record StorageLocation(string Directory, StorageChoice Choice);

/// <summary>
/// Picks the per-user store. Portable mode is requested by --portable or a TrueFrame.portable file beside
/// the program, and stays on while the TrueFrameData folder exists. The admin store never moves: an
/// elevated process must not trust a folder that a standard user can write.
/// </summary>
public static class PortableMode
{
    public const string Switch = "--portable";
    public const string MarkerFile = "TrueFrame.portable";
    public const string DataFolder = "TrueFrameData";

    private static readonly string[] RestoreRecords =
    [
        "snapshot.json", "junctions.json", "engine-configs.json", "process_state.json",
        "vibrance.json", "nvidia_drs.json", "nvidia_games.json", "nvidia_p0.json"
    ];

    /// <summary>Set once at startup, for the Settings page.</summary>
    public static StorageLocation? Current { get; private set; }

    public static StorageLocation Resolve(string installedDirectory)
    {
        var program = AppContext.BaseDirectory;
        var data = Path.Combine(program, DataFolder);
        bool inUse = System.IO.Directory.Exists(data);
        bool requested = inUse
            || File.Exists(Path.Combine(program, MarkerFile))
            || Environment.GetCommandLineArgs().Contains(Switch, StringComparer.OrdinalIgnoreCase);

        if (!requested) return Current = new(installedDirectory, StorageChoice.Installed);
        // Switching away from records not yet restored would hide them from --restore-all.
        if (!inUse && HasRestoreRecords(installedDirectory))
            return Current = new(installedDirectory, StorageChoice.BlockedByInstalledBackups);
        if (!TryPrepare(data)) return Current = new(installedDirectory, StorageChoice.PortableNotWritable);
        return Current = new(data, StorageChoice.Portable);
    }

    private static bool HasRestoreRecords(string directory)
    {
        if (!System.IO.Directory.Exists(directory)) return false;
        try
        {
            foreach (var name in RestoreRecords)
            {
                var file = Path.Combine(directory, name);
                if (File.Exists(file) && File.ReadAllText(file).Trim() is not ("" or "[]" or "{}")) return true;
            }
            // Shader cache backups describe themselves with an info.json in a subfolder.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            return System.IO.Directory.EnumerateFiles(directory, "info.json", options).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // unreadable records count as records
        }
    }

    private static bool TryPrepare(string directory)
    {
        try
        {
            SnapshotPolicy.RejectLinks(directory);
            System.IO.Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                       FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }
}
