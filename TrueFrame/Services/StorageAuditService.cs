using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

public sealed record StorageReport(
    DateTime CapturedAt, IReadOnlyList<PhysicalDrive> Drives, IReadOnlyList<StorageVolume> Volumes,
    bool? NtfsTrimEnabled, IReadOnlyList<StorageFinding> Findings, IReadOnlyList<string> Notes);

/// <summary>
/// Read-only storage audit: drive type, TRIM, write cache, NVMe health, BypassIO and game install drives.
/// Changes nothing, so there is nothing to snapshot. Standard User gets everything Windows allows.
/// </summary>
public sealed partial class StorageAuditService(PrivilegeService privileges)
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint ShareReadWriteDelete = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;
    private const uint VolumeNameGuid = 0x1;
    private const int PropertyDevice = 0, PropertyWriteCache = 4, PropertySeekPenalty = 7,
        PropertyTrim = 8, PropertyProtocolSpecific = 50;
    private const int MaximumDrives = 32;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length,
        uint flags);

    public async Task<StorageReport> AuditAsync(IReadOnlyList<DetectedGame> games, CancellationToken token = default)
    {
        var notes = new List<string>();
        var drives = await Task.Run(() => ReadDrives(notes, token), token).ConfigureAwait(false);

        var trimOutput = await RunFsutilAsync("behavior query DisableDeleteNotify", token).ConfigureAwait(false);
        var trim = trimOutput is null ? null : StorageAnalysis.ParseNtfsTrim(trimOutput);
        if (trim is null) notes.Add("The Windows TRIM setting could not be read.");

        var volumes = new List<StorageVolume>();
        foreach (var info in DriveInfo.GetDrives())
        {
            token.ThrowIfCancellationRequested();
            if (info.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            try
            {
                if (!info.IsReady) continue;
                var bypass = BypassIoState.Unknown;
                string? detail = null;
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && info.DriveType == DriveType.Fixed)
                {
                    detail = await RunFsutilAsync($"bypassIo state {info.Name}", token).ConfigureAwait(false);
                    if (detail is not null) bypass = StorageAnalysis.ParseBypassIo(detail);
                }
                volumes.Add(new(info.Name, DiskNumberOf(info.Name), info.TotalSize, info.AvailableFreeSpace,
                    bypass, detail?.Trim()));
            }
            catch (IOException error) { notes.Add($"{info.Name} could not be read: {error.Message}"); }
            catch (UnauthorizedAccessException) { notes.Add($"{info.Name}: access denied."); }
        }

        var locations = games
            .Select(g => new GameLocation(g.Name, DiskNumberOf(Path.GetDirectoryName(g.ExecutablePath))))
            .ToList();
        var unknown = locations.Count(l => l.DiskNumber is null);
        if (unknown > 0) notes.Add($"The drive for {unknown} game(s) could not be determined.");
        if (!privileges.IsElevated)
            notes.Add("Admin Required for some drive health counters.");

        return new StorageReport(DateTime.Now, drives, volumes, trim,
            StorageAnalysis.Evaluate(drives, volumes, locations, trim), notes);
    }

    private List<PhysicalDrive> ReadDrives(List<string> notes, CancellationToken token)
    {
        var drives = new List<PhysicalDrive>();
        for (var number = 0; number < MaximumDrives; number++)
        {
            token.ThrowIfCancellationRequested();
            var path = $@"\\.\PhysicalDrive{number}";
            using var query = Open(path, 0, 0);
            if (query.IsInvalid) continue; // numbers can have gaps

            var descriptor = QueryProperty(query, PropertyDevice, 1024);
            if (descriptor is null)
            {
                notes.Add($"Disk {number} did not answer a property query.");
                continue;
            }
            var (model, bus) = StorageAnalysis.ParseDeviceDescriptor(descriptor);

            var seek = QueryProperty(query, PropertySeekPenalty, 12);
            var media = seek is null ? DriveMedia.Unknown : seek[8] != 0 ? DriveMedia.Hdd : DriveMedia.Ssd;
            var trimData = QueryProperty(query, PropertyTrim, 12);
            bool? trimSupported = trimData is null ? null : trimData[8] != 0;

            var cache = CacheState.Unknown;
            bool? flushingOff = null;
            if (QueryProperty(query, PropertyWriteCache, 28) is { } write)
            {
                cache = BinaryPrimitives.ReadInt32LittleEndian(write.AsSpan(12, 4)) switch
                {
                    1 => CacheState.Disabled,
                    2 => CacheState.Enabled,
                    _ => CacheState.Unknown
                };
                flushingOff = write[25] != 0; // UserDefinedPowerProtection
            }

            NvmeHealth? nvme = null;
            if (bus == DriveBus.Nvme)
            {
                nvme = ReadNvmeHealth(path, out var error);
                if (nvme is null) notes.Add($"Disk {number}: NVMe health not read ({error}).");
            }

            ReliabilityData? reliability = null;
            if (privileges.IsElevated) reliability = ReadReliability(number, notes);

            drives.Add(new(number, model, bus, media, trimSupported, cache, flushingOff, nvme, reliability));
        }
        if (drives.Count == 0) notes.Add("No physical drive could be queried.");
        return drives;
    }

    private NvmeHealth? ReadNvmeHealth(string path, out string error)
    {
        error = "";
        var access = privileges.IsElevated ? GenericRead | GenericWrite : 0;
        using var device = Open(path, access, 0);
        if (device.IsInvalid)
        {
            error = new Win32Exception().Message;
            return null;
        }

        // STORAGE_PROPERTY_QUERY (8 bytes) + STORAGE_PROTOCOL_SPECIFIC_DATA (40 bytes) + log page.
        const int header = 8, specific = 40;
        var buffer = new byte[header + specific + StorageAnalysis.NvmeHealthLogLength];
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), value);
        Put(0, PropertyProtocolSpecific);
        Put(header, 3);       // ProtocolTypeNvme
        Put(header + 4, 2);   // NVMeDataTypeLogPage
        Put(header + 8, 2);   // health information log
        Put(header + 16, specific);
        Put(header + 20, StorageAnalysis.NvmeHealthLogLength);

        if (!DeviceIoControl(device, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length,
                out var returned, IntPtr.Zero))
        {
            error = new Win32Exception().Message;
            return null;
        }
        if (returned < buffer.Length)
        {
            error = "short reply";
            return null;
        }
        var health = StorageAnalysis.ParseNvmeHealth(buffer.AsSpan(header + specific));
        if (health is null) error = "empty log";
        return health;
    }

    private static SafeFileHandle Open(string path, uint access, uint flags) =>
        CreateFile(path, access, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);

    private static byte[]? QueryProperty(SafeFileHandle device, int property, int size)
    {
        var input = new byte[12]; // PropertyId, QueryType 0 (standard), padding
        BinaryPrimitives.WriteInt32LittleEndian(input, property);
        var output = new byte[size];
        // Some drivers return fewer bytes than the padded structure size.
        var minimum = property == PropertyDevice ? 32 : property == PropertyWriteCache ? 27 : 9;
        return DeviceIoControl(device, IoctlStorageQueryProperty, input, input.Length, output, output.Length,
            out var returned, IntPtr.Zero) && returned >= minimum
            ? output
            : null;
    }

    /// <summary>Follows junctions and mounted folders to the volume, then asks for its disk number.</summary>
    private static int? DiskNumberOf(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        using var directory = Open(folder, 0, BackupSemantics);
        if (directory.IsInvalid) return null;

        var buffer = new char[32768];
        var length = GetFinalPathNameByHandle(directory, buffer, (uint)buffer.Length, VolumeNameGuid);
        if (length == 0 || length >= buffer.Length) return null;
        var final = new string(buffer, 0, (int)length); // \\?\Volume{guid}\folder
        var brace = final.IndexOf('}');
        if (brace < 0) return null;

        using var volume = Open(final[..(brace + 1)], 0, 0);
        if (volume.IsInvalid) return null;
        var output = new byte[12]; // STORAGE_DEVICE_NUMBER
        return DeviceIoControl(volume, IoctlStorageGetDeviceNumber, null, 0, output, output.Length,
            out var returned, IntPtr.Zero) && returned >= 8
            ? BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(4, 4))
            : null;
    }

    private static async Task<string?> RunFsutilAsync(string arguments, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "fsutil.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                // fsutil prints "not supported" answers with a failing exit code, so keep any text.
                return string.IsNullOrWhiteSpace(output) ? null : output;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { } // already exited
                catch (Win32Exception) { }
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (Win32Exception) { return null; }
    }
}
