using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

public enum MoveState { Copying, Swapping, Done, Restoring }
public sealed record MovedFolder(string Id, string Source, string Destination, MoveState State, DateTimeOffset Moved);

/// <summary>Moves a game or cache folder to another drive and leaves a junction behind. Every step is journaled
/// first, so an interrupted move or restore can be reverted. Folder permissions (ACLs) are not copied.</summary>
public sealed class JunctionMoverService
{
    private const string Container = "TrueFrameMoved", OldSuffix = ".tf-old", RestoreSuffix = ".tf-restore";
    private static readonly string[] Blocked = ["Riot Vanguard", "Riot Games", "EasyAntiCheat", "BattlEye", "FACEIT", "WindowsApps"];
    // One move or revert at a time, so Restore All cannot rewrite the journal during a move.
    private static readonly object Gate = new();
    private readonly string _directory, _journal;
    private readonly PrivilegeService _privileges;

    public JunctionMoverService(string userStoreDirectory, PrivilegeService privileges)
    {
        _directory = userStoreDirectory;
        _journal = Path.Combine(userStoreDirectory, "junctions.json");
        _privileges = privileges;
    }

    public IReadOnlyList<MovedFolder> List() => File.Exists(_journal)
        ? JsonSerializer.Deserialize<List<MovedFolder>>(File.ReadAllText(_journal))
          ?? throw new InvalidDataException("The junction journal is damaged.")
        : [];

    public MovedFolder Move(string source, string destinationRoot, CancellationToken token = default)
    {
        lock (Gate) return MoveLocked(source, destinationRoot, token);
    }

    private MovedFolder MoveLocked(string source, string destinationRoot, CancellationToken token)
    {
        Demand();
        source = Normalize(source);
        destinationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        CheckSource(source);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (List().Any(m => Overlaps(m.Source, source))) throw new InvalidOperationException("This folder overlaps one already moved.");
        var drive = new DriveInfo(Path.GetPathRoot(destinationRoot)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new InvalidOperationException("The destination must be a fixed NTFS drive.");
        if (Overlaps(source, destinationRoot)) throw new InvalidOperationException("Source and destination overlap.");
        RejectLinkedPath(destinationRoot);
        long size = Measure(source).Bytes;
        if (drive.AvailableFreeSpace < size + size / 20) throw new IOException("Not enough free space on the destination.");
        if (Directory.Exists(source + OldSuffix) || Directory.Exists(source + RestoreSuffix))
            throw new IOException("A leftover temporary folder exists next to the source.");

        var id = Guid.NewGuid().ToString("N");
        var entry = new MovedFolder(id, source, Path.Combine(destinationRoot, Container, id, Path.GetFileName(source)),
            MoveState.Copying, DateTimeOffset.Now);
        Save(entry); // the pre-edit state is on disk before any file is touched
        try
        {
            Copy(source, entry.Destination, token);
            Save(entry = entry with { State = MoveState.Swapping });
            Directory.Move(source, source + OldSuffix); // fails while the game has files open
            CreateJunction(source, entry.Destination);
            Save(entry = entry with { State = MoveState.Done });
        }
        catch (Exception failure)
        {
            try { Revert(id); }
            catch (Exception rollback) { throw new AggregateException("Move failed and rollback is incomplete.", failure, rollback); }
            throw;
        }
        // The junction is live. A leftover old copy only costs space, so it must not undo the move.
        try { Delete(source + OldSuffix); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Old copy left at {source + OldSuffix}: {ex.Message}");
        }
        return entry;
    }

    public void Revert(string id)
    {
        lock (Gate) RevertLocked(id);
    }

    private void RevertLocked(string id)
    {
        Demand();
        var entry = List().FirstOrDefault(m => m.Id == id);
        if (entry is null) return;
        var source = Normalize(entry.Source);
        CheckSource(source);
        var expected = Path.Combine(Container, entry.Id, Path.GetFileName(source));
        if (!Guid.TryParseExact(entry.Id, "N", out _) || !Path.IsPathFullyQualified(entry.Destination)
            || Path.GetFullPath(entry.Destination) != entry.Destination
            || !entry.Destination.EndsWith(Path.DirectorySeparatorChar + expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The journal entry has an unexpected destination.");

        var info = new DirectoryInfo(source);
        bool link = info.Exists && info.LinkTarget is not null;
        bool real = info.Exists && info.LinkTarget is null;
        if (link && !string.Equals(Path.TrimEndingDirectorySeparator(info.LinkTarget!), entry.Destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{source} now points somewhere else. Nothing was changed.");

        if (entry.State is MoveState.Copying or MoveState.Swapping)
        {
            // The original is complete: either still in place or renamed to .tf-old.
            if (Directory.Exists(source + OldSuffix))
            {
                if (link) Directory.Delete(source);
                else if (real) throw new IOException($"Both {source} and its old copy exist. Check them by hand.");
                Directory.Move(source + OldSuffix, source);
            }
            else if (!real) throw new IOException($"The original folder {source} is missing. The copy was kept.");
        }
        else if (real)
        {
            // After an interrupted restore the real folder is complete. Otherwise something replaced the junction.
            if (entry.State != MoveState.Restoring)
                throw new InvalidOperationException($"{source} is no longer a junction. Both copies were kept.");
        }
        else
        {
            var temp = source + RestoreSuffix;
            // Without the junction, a Restoring entry already holds a verified temporary copy.
            if (link || entry.State != MoveState.Restoring || !Directory.Exists(temp))
            {
                if (Directory.Exists(temp)) Delete(temp);
                var drive = new DriveInfo(Path.GetPathRoot(source)!);
                if (drive.AvailableFreeSpace < Measure(entry.Destination).Bytes)
                    throw new IOException("Not enough free space to move the folder back.");
                Copy(entry.Destination, temp, default);
                Save(entry = entry with { State = MoveState.Restoring });
                if (link) Directory.Delete(source); // removes only the junction
            }
            Directory.Move(temp, source);
        }

        var parent = Path.GetDirectoryName(entry.Destination)!;
        if (Directory.Exists(parent))
        {
            RejectLinkedPath(parent);
            Delete(parent);
        }
        Write(List().Where(m => m.Id != id));
    }

    public List<string> RestoreAll()
    {
        var errors = new List<string>();
        foreach (var entry in List())
        {
            try { Revert(entry.Id); }
            catch (Exception ex) { errors.Add($"{entry.Source}: {ex.Message}"); }
        }
        return errors;
    }

    private void Demand()
    {
        // The journal is in the user store, so an elevated process must not take file operations from it.
        if (_privileges.IsElevated)
            throw new UnauthorizedAccessException(
                "Moved folders are handled only without Administrator. Run TrueFrame as a standard user and restore again.");
        var gate = _privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Overlaps(string a, string b) =>
        (a + "\\").StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase)
        || (b + "\\").StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase);

    private static void CheckSource(string source)
    {
        if (source.StartsWith(@"\\", StringComparison.Ordinal) || source == Path.GetPathRoot(source))
            throw new InvalidOperationException("Choose a folder on a local drive, not a drive root or network path.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Overlaps(windows, source)) throw new InvalidOperationException("Windows folders cannot be moved.");
        Environment.SpecialFolder[] roots =
        [
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData
        ];
        foreach (var root in roots.Select(Environment.GetFolderPath))
            if ((root + "\\").StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{source} is a system or profile root.");
        if (source.Split('\\').Any(part => Blocked.Contains(part, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Anti-cheat and Store folders cannot be moved.");
        var parent = Path.GetDirectoryName(source);
        if (parent is not null) RejectLinkedPath(parent);
    }

    private static void RejectLinkedPath(string path)
    {
        for (var d = new DirectoryInfo(path); d is not null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"{d.FullName} is a link. Choose the real folder.");
    }

    // Links and anti-cheat folders inside the tree are refused before anything is copied or followed.
    private static (long Bytes, int Files) Measure(string root)
    {
        long bytes = 0;
        int files = 0;
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (pending.TryPop(out var directory))
            foreach (var item in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException($"{item.FullName} is a link or cloud file; this folder cannot be moved.");
                if (item is DirectoryInfo child)
                {
                    if (Blocked.Contains(child.Name, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"{child.FullName} belongs to anti-cheat; this folder cannot be moved.");
                    pending.Push(child);
                }
                else { bytes += ((FileInfo)item).Length; files++; }
            }
        return (bytes, files);
    }

    private static void Copy(string from, string to, CancellationToken token)
    {
        var before = Measure(from);
        Directory.CreateDirectory(to);
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var directory in Directory.EnumerateDirectories(from, "*", all))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", all))
        {
            token.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: false);
        }
        if (Measure(to) != before || Measure(from) != before)
            throw new IOException("The copy does not match; the folder may have changed while copying.");
    }

    private static void Delete(string root)
    {
        Measure(root); // never delete through a link
        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos("*",
                     new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            item.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(root, recursive: true);
    }

    private void Save(MovedFolder entry) => Write(List().Where(m => m.Id != entry.Id).Append(entry));

    private void Write(IEnumerable<MovedFolder> entries)
    {
        var list = entries.ToList();
        Directory.CreateDirectory(_directory);
        SnapshotPolicy.RejectLinks(_directory, _journal, _journal + ".tmp");
        File.WriteAllText(_journal + ".tmp", JsonSerializer.Serialize(list));
        File.Move(_journal + ".tmp", _journal, overwrite: true);
    }

    private static void CreateJunction(string link, string target)
    {
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target), print = Encoding.Unicode.GetBytes(target);
        int dataLength = 8 + substitute.Length + 2 + print.Length + 2;
        if (dataLength + 8 > 16 * 1024) throw new PathTooLongException(target);
        var buffer = new byte[8 + dataLength];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0); // IO_REPARSE_TAG_MOUNT_POINT
        BitConverter.GetBytes((ushort)dataLength).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16);
        print.CopyTo(buffer, 16 + substitute.Length + 2);

        Directory.CreateDirectory(link);
        try
        {
            // GENERIC_WRITE, OPEN_EXISTING, BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            using var handle = CreateFileW(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            Directory.Delete(link);
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
