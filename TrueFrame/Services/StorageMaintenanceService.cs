using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

public sealed record CacheTarget(string Id, string Name, string Path, bool NeedsAdmin, TimeSpan MinimumAge);

public sealed record CachePreview(CacheTarget Target, long Files, long Bytes, string? BlockedReason);

public sealed record PurgeResult(string Id, long FilesDeleted, long BytesDeleted, long Skipped, string? Error);

public sealed record RetrimResult(bool Succeeded, string Output);

/// <summary>
/// Shader cache and temp purge, SSD retrim and the driver-change cache prompt. Deleted files cannot be
/// restored: show <see cref="Preview"/> and get confirmation before calling <see cref="PurgeAsync"/>.
/// </summary>
public sealed class StorageMaintenanceService(PrivilegeService privileges, RegistryBackupService backup)
{
    private const uint Delete = 0x00010000, ReadAttributes = 0x80, ShareReadWriteDelete = 0x7, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;
    private const string DisplayClass =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length,
        uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, byte[] info,
        int size);

    public static IReadOnlyList<CacheTarget> Targets()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var list = new List<CacheTarget>();
        void Add(string id, string name, string root, string relative, bool admin, TimeSpan age)
        {
            // An empty known folder would turn the target into a relative path.
            if (root.Length > 0) list.Add(new(id, name, Path.Combine(root, relative), admin, age));
        }
        var none = TimeSpan.Zero;
        Add("nv_dx", "NVIDIA DirectX cache", local, @"NVIDIA\DXCache", false, none);
        Add("nv_gl", "NVIDIA OpenGL cache", local, @"NVIDIA\GLCache", false, none);
        Add("nv_driver", "NVIDIA per-driver cache", profile,
            @"AppData\LocalLow\NVIDIA\PerDriverVersion\DXCache", false, none);
        Add("amd_dx", "AMD DirectX cache", local, @"AMD\DxCache", false, none);
        Add("amd_dxc", "AMD DirectX 12 cache", local, @"AMD\DxcCache", false, none);
        Add("amd_vk", "AMD Vulkan cache", local, @"AMD\VkCache", false, none);
        Add("d3ds", "DirectX shader cache", local, "D3DSCache", false, none);
        Add("user_temp", "User temp files older than 24 h", local, "Temp", false,
            StorageMaintenanceRules.TempMinimumAge);
        Add("windows_temp", "Windows temp files older than 24 h", windows, "Temp", true,
            StorageMaintenanceRules.TempMinimumAge);
        return list;
    }

    private string? Blocker(CacheTarget target) =>
        privileges.Check(writesMachine: target.NeedsAdmin, writesPerUser: !target.NeedsAdmin) is
            { Allowed: false } gate ? gate.Reason : null;

    /// <summary>Dry run: counts what a purge would try to delete. Missing folders are left out.</summary>
    public IReadOnlyList<CachePreview> Preview(CancellationToken token = default)
    {
        var previews = new List<CachePreview>();
        foreach (var target in Targets())
        {
            if (!Directory.Exists(target.Path)) continue;
            var blocked = Blocker(target);
            long files = 0, bytes = 0;
            if (blocked is null)
            {
                try
                {
                    if (HasLink(target.Path)) blocked = "This folder is a link and is left alone.";
                    else
                        foreach (var item in Walk(target.Path, token))
                            if (item is FileInfo file && StorageMaintenanceRules.IsOldEnough(
                                    file.CreationTimeUtc, file.LastWriteTimeUtc, target.MinimumAge, DateTime.UtcNow))
                            {
                                files++;
                                bytes += file.Length;
                            }
                }
                catch (IOException error) { blocked = error.Message; }
                catch (UnauthorizedAccessException) { blocked = PrivilegeService.AdminRequired; }
            }
            previews.Add(new(target, files, bytes, blocked));
        }
        return previews;
    }

    /// <summary>Only IDs from <see cref="Targets"/> are accepted; no caller-supplied path is ever deleted.</summary>
    public Task<IReadOnlyList<PurgeResult>> PurgeAsync(IReadOnlyCollection<string> ids,
        CancellationToken token = default) =>
        Task.Run<IReadOnlyList<PurgeResult>>(() =>
        {
            var results = new List<PurgeResult>();
            foreach (var target in Targets().Where(t => ids.Contains(t.Id)))
            {
                token.ThrowIfCancellationRequested();
                results.Add(Purge(target, token));
            }
            return results;
        }, token);

    private PurgeResult Purge(CacheTarget target, CancellationToken token)
    {
        long files = 0, bytes = 0, skipped = 0;
        PurgeResult Result(string? error) => new(target.Id, files, bytes, skipped, error);
        if (Blocker(target) is { } reason) return Result(reason);
        try
        {
            if (!Directory.Exists(target.Path)) return Result(null);
            if (HasLink(target.Path)) return Result("This folder is a link and is left alone.");

            string? root;
            using (var handle = Open(target.Path, ReadAttributes)) root = handle.IsInvalid ? null : FinalPath(handle);
            if (root is null) return Result("The folder could not be opened.");

            var folders = new List<DirectoryInfo>();
            foreach (var item in Walk(target.Path, token))
            {
                if (item is DirectoryInfo folder)
                {
                    folders.Add(folder);
                    continue;
                }
                var file = (FileInfo)item;
                try
                {
                    if (!StorageMaintenanceRules.IsOldEnough(file.CreationTimeUtc, file.LastWriteTimeUtc,
                            target.MinimumAge, DateTime.UtcNow)) continue;
                    var length = file.Length;
                    if (TryDelete(file.FullName, root))
                    {
                        files++;
                        bytes += length;
                    }
                    else skipped++; // in use, denied or moved
                }
                catch (IOException) { skipped++; } // vanished while scanning
            }

            // Children were listed after their parents, so reverse order empties the tree from the bottom.
            for (var i = folders.Count - 1; i >= 0; i--)
            {
                var folder = folders[i];
                // Write time is ignored here because deleting the files has just changed it.
                if (StorageMaintenanceRules.IsOldEnough(folder.CreationTimeUtc, folder.CreationTimeUtc,
                        target.MinimumAge, DateTime.UtcNow))
                    TryDelete(folder.FullName, root); // fails harmlessly when not empty
            }
            return Result(null);
        }
        catch (IOException error) { return Result(error.Message); }
        catch (UnauthorizedAccessException) { return Result("Access denied."); }
    }

    /// <summary>Lists files and folders without ever entering or returning a link.</summary>
    private static IEnumerable<FileSystemInfo> Walk(string root, CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = pending.Pop();
            List<FileSystemInfo> children;
            try { children = current.EnumerateFileSystemInfos("*", options).ToList(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (child is DirectoryInfo directory) pending.Push(directory);
                yield return child;
            }
        }
    }

    private static bool HasLink(string path)
    {
        for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static SafeFileHandle Open(string path, uint access) =>
        CreateFile(path, access, ShareReadWriteDelete, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }

    /// <summary>
    /// Deletes through one handle after checking where it really points, so a folder swapped for a
    /// junction mid-purge cannot redirect an elevated delete outside the target.
    /// </summary>
    private static bool TryDelete(string path, string finalRoot)
    {
        using var handle = Open(path, Delete | ReadAttributes);
        if (handle.IsInvalid) return false;
        if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0) return false;
        if (FinalPath(handle) is not { } real || !StorageMaintenanceRules.IsInside(finalRoot, real)) return false;
        return SetFileInformationByHandle(handle, FileDispositionInfo, new byte[] { 1 }, 1);
    }

    /// <summary>Runs "defrag X: /L" (retrim only, no defragmentation). Admin only.</summary>
    public async Task<RetrimResult> RetrimAsync(StorageVolume volume, IReadOnlyList<PhysicalDrive> drives,
        CancellationToken token = default)
    {
        if (!privileges.IsElevated) return new(false, PrivilegeService.AdminRequired);
        if (StorageMaintenanceRules.RetrimBlocker(volume, drives) is { } blocker) return new(false, blocker);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "defrag.exe"),
            $"{volume.Root[0]}: /L")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        try
        {
            using var process = Process.Start(start);
            if (process is null) return new(false, "defrag.exe did not start.");
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return new(process.ExitCode == 0, output.Trim());
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { } // already exited
                catch (Win32Exception) { }
                token.ThrowIfCancellationRequested();
                return new(false, "Retrim took longer than 10 minutes and was stopped.");
            }
        }
        catch (Win32Exception error) { return new(false, error.Message); }
    }

    private string MarkerPath => Path.Combine(backup.UserStoreDirectory, "gpu-driver.json");

    /// <summary>True when a display driver changed since <see cref="AcknowledgeDriver"/> was last called.</summary>
    public bool ShouldOfferPurgeAfterDriverChange() =>
        StorageMaintenanceRules.DriverChanged(ReadMarker(), ReadDrivers());

    /// <summary>Call after the person answers the prompt, and once on first run to set the baseline.</summary>
    public bool AcknowledgeDriver()
    {
        if (!privileges.CanWritePerUser) return false;
        var drivers = ReadDrivers();
        if (drivers.Count == 0) return false;
        try
        {
            Directory.CreateDirectory(backup.UserStoreDirectory);
            var temporary = MarkerPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(drivers));
            File.Move(temporary, MarkerPath, overwrite: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private Dictionary<string, string>? ReadMarker()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(MarkerPath)); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, string> ReadDrivers()
    {
        var drivers = new Dictionary<string, string>();
        try
        {
            using var parent = Registry.LocalMachine.OpenSubKey(DisplayClass);
            if (parent is null) return drivers;
            foreach (var name in parent.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsAsciiDigit)))
            {
                using var key = parent.OpenSubKey(name);
                if (key?.GetValue("DriverDesc") is string description &&
                    key.GetValue("DriverVersion") is string version)
                    drivers[description] = version;
            }
        }
        catch (SecurityException) { }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return drivers;
    }
}
