using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TrueFrame.Services;

public sealed record IsoBuildResult(bool Success, string Message, string? MediaFolder = null, string? IsoFile = null);

/// <summary>
/// Builds custom Windows install media with dism.exe and pnputil.exe. Writes only inside the chosen work
/// folder and changes no setting of this PC, so there is nothing to snapshot. Needs Administrator.
/// </summary>
public sealed class IsoBuilderService(PrivilegeService privileges)
{
    private const long RequiredBytes = 30L * 1024 * 1024 * 1024;

    private static string System32(string file) => Path.Combine(Environment.SystemDirectory, file);
    private static string Dism => System32("dism.exe");

    /// <summary>oscdimg ships with the Windows ADK; TrueFrame does not bundle it.</summary>
    public static string? FindOscdimg()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe");
        return File.Exists(path) ? path : null;
    }

    public async Task<IReadOnlyList<IsoEdition>> ListEditionsAsync(string source, CancellationToken token = default)
    {
        Demand();
        return await WithMediaAsync(source, async root => IsoBuildPlan.ParseEditions(await RunAsync(Dism, null, token,
            "/English", "/Get-WimInfo", "/WimFile:" + InstallImage(root))), token);
    }

    public async Task<IsoBuildResult> BuildAsync(IsoBuildOptions options, IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        try
        {
            Demand();
            if (IsoBuildPlan.Reject(options) is { } reason) return new(false, reason);
            var work = Path.GetFullPath(options.WorkDirectory);
            for (var level = work; level is not null; level = Path.GetDirectoryName(level))
                SnapshotPolicy.RejectLinks(level);
            if (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
                return new(false, "The work folder must be empty.");
            var drive = new DriveInfo(Path.GetPathRoot(work)!);
            if (drive.DriveType == DriveType.Network || drive.DriveFormat != "NTFS")
                return new(false, "The work folder must be on a local NTFS drive.");
            if (drive.AvailableFreeSpace < RequiredBytes) return new(false, "At least 30 GB of free space is needed.");

            var media = Path.Combine(work, "media");
            var mount = Path.Combine(work, "mount");
            var drivers = Path.Combine(work, "drivers");
            Protect(work);
            // Checked again: something may have been added before the folder was locked.
            if (Directory.EnumerateFileSystemEntries(work).Any()) return new(false, "The work folder must be empty.");
            Directory.CreateDirectory(media);
            Directory.CreateDirectory(mount);

            await WithMediaAsync(options.Source, async root =>
            {
                progress?.Report("Copying the install media");
                await Task.Run(() => CopyMedia(root, media, token), token);
                progress?.Report("Extracting the chosen edition");
                await RunAsync(Dism, null, token, "/Export-Image", "/SourceImageFile:" + InstallImage(root),
                    $"/SourceIndex:{options.ImageIndex}",
                    "/DestinationImageFile:" + Path.Combine(media, "sources", "install.wim"), "/Compress:max");
                return true;
            }, token);

            if (options.IncludeThisPcDrivers)
            {
                progress?.Report("Exporting this PC's drivers");
                Directory.CreateDirectory(drivers);
                await RunAsync(System32("pnputil.exe"), null, token, "/export-driver", "*", drivers);
                progress?.Report("Adding drivers to Windows");
                await AddDriversAsync(Path.Combine(media, "sources", "install.wim"), 1, mount, drivers, token);
                progress?.Report("Adding drivers to Windows Setup");
                await AddDriversAsync(Path.Combine(media, "sources", "boot.wim"), 2, mount, drivers, token);
            }

            if (IsoBuildPlan.AnswerFile(options) is { } answer)
                answer.Save(Path.Combine(media, "autounattend.xml"));

            if (FindOscdimg() is not { } oscdimg)
                return new(true, "The media folder is ready. Install the Windows ADK Deployment Tools to make an "
                    + ".iso, or copy the folder to a FAT32 USB drive after checking that no file exceeds 4 GB.", media);
            progress?.Report("Writing the ISO file");
            var iso = Path.Combine(work, "TrueFrame-Windows.iso");
            await RunAsync(oscdimg, media, token, IsoBuildPlan.OscdimgArguments(iso));
            return new(true, "The ISO file is ready.", media, iso);
        }
        catch (OperationCanceledException) { return new(false, "Cancelled. The work folder can be deleted."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// Administrators and SYSTEM may write; other users may only read. Stops a non-elevated process from
    /// adding drivers or files before they are built into the image.
    /// </summary>
    private static void Protect(string work)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(administrators); // the creator would otherwise keep the right to change permissions
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(SecurityIdentifier who, FileSystemRights rights) => security.AddAccessRule(new(who, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        Allow(administrators, FileSystemRights.FullControl);
        Allow(new(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(new(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
        var directory = new DirectoryInfo(work);
        if (directory.Exists) directory.SetAccessControl(security);
        else directory.Create(security);
    }

    private void Demand()
    {
        var gate = privileges.Check(writesMachine: true, writesPerUser: false);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    private static string InstallImage(string root)
    {
        foreach (var name in new[] { "install.wim", "install.esd" })
        {
            var path = Path.Combine(root, "sources", name);
            if (File.Exists(path)) return path;
        }
        throw new InvalidOperationException("No sources\\install.wim or install.esd in the source.");
    }

    private static async Task AddDriversAsync(string image, int index, string mount, string drivers,
        CancellationToken token)
    {
        File.SetAttributes(image, FileAttributes.Normal);
        try
        {
            await RunAsync(Dism, null, token, "/Mount-Image", "/ImageFile:" + image, $"/Index:{index}",
                "/MountDir:" + mount);
            await RunAsync(Dism, null, token, "/Image:" + mount, "/Add-Driver", "/Driver:" + drivers, "/Recurse");
            await RunAsync(Dism, null, token, "/Unmount-Image", "/MountDir:" + mount, "/Commit");
        }
        catch (Exception ex)
        {
            // A cancelled or failed step must not leave the image mounted without saying so.
            if (await DiscardAsync(mount)) throw;
            throw new InvalidOperationException(ex.Message + " The image may still be mounted. Do not delete the "
                + $"work folder. Run as Administrator: dism /Unmount-Image /MountDir:\"{mount}\" /Discard", ex);
        }
    }

    /// <summary>True when nothing is mounted at the folder afterwards.</summary>
    private static async Task<bool> DiscardAsync(string mount)
    {
        try
        {
            await RunAsync(Dism, null, CancellationToken.None, "/Unmount-Image", "/MountDir:" + mount, "/Discard");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine(ex.Message);
        }
        // The discard also fails when the mount never happened, so ask DISM what is mounted.
        try
        {
            var mounted = await RunAsync(Dism, null, CancellationToken.None, "/English", "/Get-MountedImageInfo");
            return !mounted.Contains(mount, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine(ex.Message);
            return false; // unknown is treated as mounted
        }
    }

    private static void CopyMedia(string source, string destination, CancellationToken token)
    {
        var options = new EnumerationOptions
        { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            // The chosen edition is exported separately.
            if (relative.Equals(Path.Combine("sources", "install.wim"), StringComparison.OrdinalIgnoreCase)
                || relative.Equals(Path.Combine("sources", "install.esd"), StringComparison.OrdinalIgnoreCase))
                continue;
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            File.SetAttributes(target, FileAttributes.Normal); // media files are read-only
        }
    }

    /// <summary>Mounts an .iso for the duration of the action; one the user mounted stays mounted.</summary>
    private static async Task<T> WithMediaAsync<T>(string source, Func<string, Task<T>> action, CancellationToken token)
    {
        if (Directory.Exists(source)) return await action(source);
        if (!File.Exists(source) || !source.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a Windows .iso file or a media folder.");
        bool attached = (await PowerShellAsync(source, "(Get-DiskImage -ImagePath $env:TF_ISO).Attached", token))
            .Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!attached) await PowerShellAsync(source, "Mount-DiskImage -ImagePath $env:TF_ISO | Out-Null", token);
            var letter = (await PowerShellAsync(source,
                "(Get-DiskImage -ImagePath $env:TF_ISO | Get-Volume).DriveLetter", token)).Trim();
            if (letter.Length != 1 || !char.IsAsciiLetter(letter[0]))
                throw new InvalidOperationException("The ISO was mounted without a drive letter.");
            return await action(letter + @":\");
        }
        finally
        {
            if (!attached)
            {
                try { await PowerShellAsync(source, "Dismount-DiskImage -ImagePath $env:TF_ISO | Out-Null",
                    CancellationToken.None); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex.Message); }
            }
        }
    }

    // The path travels in an environment variable, so it is never parsed as script.
    private static Task<string> PowerShellAsync(string iso, string command, CancellationToken token)
    {
        var info = new ProcessStartInfo(System32(@"WindowsPowerShell\v1.0\powershell.exe"));
        info.Environment["TF_ISO"] = iso;
        return StartAsync(info, token, "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + command);
    }

    private static Task<string> RunAsync(string exe, string? directory, CancellationToken token,
        params string[] args) =>
        StartAsync(new ProcessStartInfo(exe) { WorkingDirectory = directory ?? Environment.SystemDirectory },
            token, args);

    private static async Task<string> StartAsync(ProcessStartInfo info, CancellationToken token, params string[] args)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"{info.FileName} did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        var text = await output;
        // 3010 means success with a reboot pending.
        if (process.ExitCode is 0 or 3010) return text;
        var detail = (await error + " " + text).Trim();
        throw new InvalidOperationException($"{Path.GetFileName(info.FileName)} failed ({process.ExitCode}): "
            + detail[Math.Max(0, detail.Length - 500)..]);
    }
}
