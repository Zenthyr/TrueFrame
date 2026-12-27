using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

public sealed record PsoBackupInfo(string GpuDriver, DateTimeOffset Taken, int Files, int Skipped);

/// <summary>
/// Backs up and restores per-user DirectX and Vulkan shader caches. Restore only adds missing files, only on the
/// same GPU driver, and can be reverted. A driver may still ignore restored caches (verify).
/// </summary>
public sealed class PsoCacheService(string userStoreDirectory, PrivilegeService privileges)
{
    private static readonly string[] Caches =
        ["D3DSCache", @"NVIDIA\DXCache", @"NVIDIA\GLCache", @"AMD\DxCache", @"AMD\DxcCache", @"AMD\VkCache"];

    private readonly string _root = Path.Combine(userStoreDirectory, "PsoBackup");
    private readonly string _added = Path.Combine(userStoreDirectory, "pso-restored.json");

    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private string Files => Path.Combine(_root, "files");
    private string Info => Path.Combine(_root, "info.json");

    public PsoBackupInfo? Current() => File.Exists(Info)
        ? JsonSerializer.Deserialize<PsoBackupInfo>(File.ReadAllText(Info))
        : null;

    /// <summary>Replaces the previous backup. Writes only inside TrueFrame's own data folder.</summary>
    public PsoBackupInfo Backup(CancellationToken token = default)
    {
        Demand();
        RejectLinked(_root);
        var next = Path.Combine(userStoreDirectory, "PsoBackup.new");
        RejectLinked(next);
        if (Directory.Exists(next)) Directory.Delete(next, recursive: true);
        int copied = 0, skipped = 0;
        foreach (var cache in Caches)
            foreach (var file in Enumerate(Path.Combine(LocalData, cache)))
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(next, "files", cache, Path.GetRelativePath(Path.Combine(LocalData, cache), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                try { File.Copy(file, target); copied++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(target)) File.Delete(target); // never keep a partial file
                    skipped++;
                }
            }
        if (copied == 0) throw new IOException("No shader cache files could be copied.");
        var info = new PsoBackupInfo(PresentMonBenchmarkService.GpuDriver(), DateTimeOffset.Now, copied, skipped);
        File.WriteAllText(Path.Combine(next, "info.json"), JsonSerializer.Serialize(info));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        Directory.Move(next, _root);
        return info;
    }

    public int Restore(CancellationToken token = default)
    {
        Demand();
        var info = Current() ?? throw new InvalidOperationException("There is no shader cache backup.");
        if (info.GpuDriver != PresentMonBenchmarkService.GpuDriver())
            throw new InvalidOperationException("The GPU driver changed since the backup; old caches are not restored.");
        if (File.Exists(_added)) throw new InvalidOperationException("A restore is already applied. Revert it first.");
        RejectLinked(_root);

        var missing = Enumerate(Files).Select(f => Path.GetRelativePath(Files, f))
            .Where(r => IsCachePath(r) && !File.Exists(Path.Combine(LocalData, r))).ToList();
        Write(missing); // journaled before any cache file is created
        int restored = 0;
        foreach (var relative in missing)
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(LocalData, relative);
            RejectLinked(Path.GetDirectoryName(target)!);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try { File.Copy(Path.Combine(Files, relative), target); restored++; }
            catch (IOException ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
        return restored;
    }

    /// <summary>Removes the files a restore added. Files in use stay journaled for another try.</summary>
    public List<string> RestoreAll()
    {
        var errors = new List<string>();
        if (!File.Exists(_added)) return errors;
        Demand();
        var added = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_added))
            ?? throw new InvalidDataException("The shader cache journal is damaged.");
        var left = new List<string>();
        foreach (var relative in added)
        {
            if (!IsCachePath(relative)) { errors.Add($"Ignored unexpected path: {relative}"); continue; }
            var target = Path.Combine(LocalData, relative);
            try
            {
                RejectLinked(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) File.Delete(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                left.Add(relative);
                errors.Add($"{relative}: {ex.Message}");
            }
        }
        if (left.Count == 0) File.Delete(_added);
        else Write(left);
        return errors;
    }

    private static bool IsCachePath(string relative) =>
        !Path.IsPathRooted(relative) && !relative.Split('\\', '/').Contains("..")
        && Caches.Any(c => relative.StartsWith(c + "\\", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Enumerate(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        RejectLinked(folder);
        return Directory.EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        });
    }

    private static void RejectLinked(string path)
    {
        for (var d = new DirectoryInfo(path); d is not null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"{d.FullName} is a link.");
    }

    private void Demand()
    {
        var gate = privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    private void Write(List<string> added)
    {
        Directory.CreateDirectory(userStoreDirectory);
        SnapshotPolicy.RejectLinks(userStoreDirectory, _added, _added + ".tmp");
        File.WriteAllText(_added + ".tmp", JsonSerializer.Serialize(added));
        File.Move(_added + ".tmp", _added, overwrite: true);
    }
}
