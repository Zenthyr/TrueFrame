using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace TrueFrame.Services;

public sealed record InstalledDriver(string Inf, string Version);
public sealed record DriverRecord(string? PreviousInf, string? PreviousVersion, string? InstalledVersion);
public sealed record DriverInstallResult(bool RebootRequired, bool RestorePointCreated, string NextStep);

/// <summary>
/// Trims an NVIDIA-signed installer the user already downloaded and runs it. Admin only. The INF is never
/// edited, because that breaks the driver's catalog signature; enable MSI Mode after the reboot instead.
/// </summary>
public sealed class DriverStripperService(string systemDirectory, PrivilegeService privileges,
    RestorePointService restorePoints)
{
    public const string WhatItImproves = "Installs the display driver without telemetry and companion apps: fewer background processes.";
    public const string TradeOff = "No NVIDIA App, overlay, ShadowPlay or automatic driver updates.";

    private string Root => Path.Combine(systemDirectory, "driver");
    private string Extracted => Path.Combine(Root, "work");

    public CapabilityGate Gate() => privileges.Check(writesMachine: true, writesPerUser: false);

    private void RequireAdmin()
    {
        var gate = Gate();
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    /// <summary>Copies, verifies and unpacks the installer. Changes nothing outside TrueFrame's own store.</summary>
    public async Task<StripPlan> PrepareAsync(string installerPath, StripOptions options, CancellationToken token = default)
    {
        RequireAdmin();
        Directory.CreateDirectory(Root);
        SnapshotPolicy.RejectLinks(systemDirectory, Root, Extracted);
        if (Directory.Exists(Extracted)) Directory.Delete(Extracted, recursive: true);
        Directory.CreateDirectory(Extracted);
        // Verify the copy in the admin-only store, so the file cannot be swapped after the check.
        var copy = Path.Combine(Root, "installer.exe");
        File.Copy(installerPath, copy, overwrite: true);
        try
        {
            RequireNvidiaSignature(copy);
            var sevenZip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
            var code = File.Exists(sevenZip)
                ? await RunAsync(sevenZip, token, "x", copy, "-o" + Extracted, "-y")
                : await RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), token, "-xf", copy, "-C", Extracted);
            if (code != 0) throw new InvalidOperationException($"Extraction failed ({code}). Install 7-Zip and try again.");
        }
        finally { File.Delete(copy); }
        var plan = DriverStripPlanner.Create(Extracted, options);
        RequireNvidiaSignature(Path.Combine(Extracted, "setup.exe"));
        return plan;
    }

    public async Task<DriverInstallResult> InstallAsync(StripPlan plan, CancellationToken token = default)
    {
        RequireAdmin();
        if (PowerSourceService.OnBattery) throw new InvalidOperationException("Plug in the charger before installing a driver.");
        if (!string.Equals(plan.Directory, Extracted, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The plan does not belong to this service.", nameof(plan));
        var setup = Path.Combine(Extracted, "setup.exe");
        RequireNvidiaSignature(setup);

        var record = Load(systemDirectory) ?? await BackUpCurrentAsync(token);
        Save(systemDirectory, record);
        bool restorePoint = await restorePoints.CreateAsync("TrueFrame: before NVIDIA driver install");

        foreach (var name in plan.Remove)
        {
            var folder = Path.Combine(Extracted, Path.GetFileName(name));
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        DriverStripPlanner.CleanSetupConfig(Path.Combine(Extracted, "setup.cfg"));

        // No "-clean": it would erase the driver profiles the user already has.
        int exit = await RunAsync(setup, token, "-s", "-noreboot", "-noeula");
        if (exit is not (0 or 1))
            throw new InvalidOperationException($"NVIDIA setup failed ({exit}). The previous driver backup is kept.");
        Save(systemDirectory, record with { InstalledVersion = Current()?.Version });
        Directory.Delete(Extracted, recursive: true);
        return new(exit == 1, restorePoint, "Reboot, then enable MSI Mode for the GPU.");
    }

    /// <summary>Puts the pre-install driver back. Used by the UI and --restore-all.</summary>
    public static void Rollback(string systemDirectory)
    {
        var record = Load(systemDirectory);
        if (record is null) return;
        var current = Current();
        if (current?.Version == record.PreviousVersion) { File.Delete(RecordFile(systemDirectory)); return; }
        if (record.InstalledVersion is not null && current is not null && current.Version != record.InstalledVersion)
            throw new InvalidOperationException("The driver changed since TrueFrame installed it, so it was left alone.");

        var backup = Path.Combine(systemDirectory, "driver", "previous");
        SnapshotPolicy.RejectLinks(systemDirectory, backup);
        bool hasBackup = Directory.Exists(backup) && Directory.EnumerateFiles(backup, "*.inf", SearchOption.AllDirectories).Any();
        if (record.PreviousInf is not null && IsOem(record.PreviousInf) && !hasBackup)
            throw new InvalidOperationException("The driver backup is missing; use Device Manager or the restore point.");

        if (current is not null && IsOem(current.Inf)) PnpUtil("/delete-driver", current.Inf, "/uninstall", "/force");
        if (hasBackup) PnpUtil("/add-driver", Path.Combine(backup, "*.inf"), "/subdirs", "/install");
        File.Delete(RecordFile(systemDirectory));
    }

    private async Task<DriverRecord> BackUpCurrentAsync(CancellationToken token)
    {
        var current = Current();
        if (current is null || !IsOem(current.Inf)) return new(current?.Inf, current?.Version, null);
        var backup = Path.Combine(Root, "previous");
        SnapshotPolicy.RejectLinks(systemDirectory, Root, backup);
        Directory.CreateDirectory(backup);
        int code = await RunAsync(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), token,
            "/export-driver", current.Inf, backup);
        if (code != 0) throw new InvalidOperationException($"Could not back up the current driver ({code}); nothing was installed.");
        return new(current.Inf, current.Version, null);
    }

    private static InstalledDriver? Current()
    {
        using var search = new ManagementObjectSearcher(
            "SELECT DeviceID, InfName, DriverVersion FROM Win32_PnPSignedDriver WHERE DeviceClass='DISPLAY'");
        using var results = search.Get();
        foreach (var item in results.Cast<ManagementObject>())
            using (item)
                if (item["DeviceID"] is string id && id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
                    && item["InfName"] is string inf && item["DriverVersion"] is string version)
                    return new(inf, version);
        return null;
    }

    private static bool IsOem(string inf) =>
        inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(inf) == inf;

    private static string RecordFile(string systemDirectory) => Path.Combine(systemDirectory, "nvidia_driver.json");

    private static DriverRecord? Load(string systemDirectory)
    {
        var file = RecordFile(systemDirectory);
        SnapshotPolicy.RejectLinks(systemDirectory, file);
        return File.Exists(file) ? JsonSerializer.Deserialize<DriverRecord>(File.ReadAllText(file)) : null;
    }

    private static void Save(string systemDirectory, DriverRecord record)
    {
        var file = RecordFile(systemDirectory);
        SnapshotPolicy.RejectLinks(systemDirectory, file, file + ".tmp");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(record));
        File.Move(file + ".tmp", file, overwrite: true);
    }

    private static void PnpUtil(params string[] arguments)
    {
        int code = RunAsync(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), CancellationToken.None, arguments)
            .GetAwaiter().GetResult();
        if (code is not (0 or 3010)) // 3010: success, reboot required
            throw new InvalidOperationException($"pnputil {arguments[0]} failed ({code}).");
    }

    private static async Task<int> RunAsync(string file, CancellationToken token, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start " + file);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return process.ExitCode;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr File;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData, SipClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, in Guid action, ref WinTrustData data);

    /// <summary>Valid Authenticode signature, checked without network access, from NVIDIA.</summary>
    private static void RequireNvidiaSignature(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var info = new WinTrustFileInfo { Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            var data = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2, UnionChoice = 1, FileInfo = pointer,
                StateAction = 1, ProviderFlags = 0x1000 // cache-only URL retrieval
            };
            int result = WinVerifyTrust(new IntPtr(-1), action, ref data);
            data.StateAction = 2; // close
            _ = WinVerifyTrust(new IntPtr(-1), action, ref data);
            if (result != 0) throw new InvalidDataException($"Signature check failed (0x{result:X8}): {Path.GetFileName(path)}");
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
        using var certificate = X509Certificate.CreateFromSignedFile(path);
        if (!certificate.Subject.Contains("O=NVIDIA Corporation", StringComparison.Ordinal))
            throw new InvalidDataException("The installer is signed, but not by NVIDIA Corporation.");
    }
}

public sealed partial class NvApiService
{
    public void RevertStrippedDriver() => DriverStripperService.Rollback(Path.GetDirectoryName(_drsBackup)!);
}
