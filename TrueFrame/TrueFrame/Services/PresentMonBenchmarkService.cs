using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record BenchmarkReport(
    string Game, string Label, DateTimeOffset Taken, string GpuDriver, int Seconds, FrameStats Stats);

public sealed record BenchmarkDelta(
    double AverageFpsPercent, double Low1Percent, double Low01Percent, double StdDevPercent,
    bool Regressed, bool Improved);

/// <summary>Runs a user-supplied, Intel-signed PresentMon console. TrueFrame does not bundle or download it.</summary>
public sealed class PresentMonBenchmarkService
{
    public const string LogUsersId = "benchmark.performanceLogUsers";
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly string _reports;

    public PresentMonBenchmarkService(RegistryBackupService backup, PrivilegeService privileges)
    {
        _backup = backup;
        _privileges = privileges;
        _reports = Path.Combine(backup.UserStoreDirectory, "Benchmarks");
    }

    /// <summary>ETW capture needs an elevated process or Performance Log Users membership (verify).</summary>
    public bool CanCapture
    {
        get
        {
            if (_privileges.IsElevated) return true;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(new SecurityIdentifier("S-1-5-32-559"));
        }
    }

    public async Task<BenchmarkReport> CaptureAsync(
        string presentMonPath, string processName, string label, int seconds, CancellationToken token = default,
        string? keepCsvPath = null)
    {
        if (seconds is not (15 or 30 or 60))
            throw new ArgumentOutOfRangeException(nameof(seconds), "Use 15, 30 or 60 seconds.");
        if (processName.Length == 0 || processName != Path.GetFileName(processName))
            throw new ArgumentException("Give the game's file name, such as game.exe.", nameof(processName));
        if (!CanCapture)
            throw new UnauthorizedAccessException("Admin Required, or join Performance Log Users and sign in again.");

        Directory.CreateDirectory(_reports);
        var csv = Path.Combine(_reports, $"capture-{Guid.NewGuid():N}.csv");
        SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, _reports, csv);
        var path = Path.GetFullPath(presentMonPath);
        // Held open so the verified file cannot be replaced before it starts.
        using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        VerifyIntelSignature(path);

        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[]
                 {
                     "--process_name", processName, "--output_file", csv, "--timed", seconds.ToString(),
                     "--terminate_after_timed", "--no_console_stats", "--session_name", "TrueFrame",
                     "--stop_existing_session", "--v2_metrics"
                 })
            info.ArgumentList.Add(argument);
        if (keepCsvPath is not null) info.ArgumentList.Add("--date_time");

        using var process = Process.Start(info) ?? throw new InvalidOperationException("PresentMon did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds + 15));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            process.Kill();
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("PresentMon did not finish in time.");
        }
        await output.ConfigureAwait(false);
        var message = (await error.ConfigureAwait(false)).Trim();
        if (!File.Exists(csv))
            throw new InvalidOperationException(
                $"No frames were captured (exit {process.ExitCode}). Is the game running and rendering? {message}");
        try
        {
            if (keepCsvPath is not null) File.Copy(csv, keepCsvPath, true);
            var report = new BenchmarkReport(processName, label, DateTimeOffset.Now, GpuDriver(), seconds,
                PresentMonCsv.ParseFile(csv));
            File.WriteAllText(Path.Combine(_reports, $"report-{report.Taken:yyyyMMdd-HHmmss-fff}.json"),
                JsonSerializer.Serialize(report));
            return report;
        }
        finally { File.Delete(csv); }
    }

    public IReadOnlyList<BenchmarkReport> LoadReports()
    {
        var reports = new List<BenchmarkReport>();
        if (!Directory.Exists(_reports)) return reports;
        foreach (var file in Directory.EnumerateFiles(_reports, "report-*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<BenchmarkReport>(File.ReadAllText(file)) is { Stats: not null } r)
                    reports.Add(r);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Skipped {file}: {ex.Message}");
            }
        }
        return reports.OrderBy(r => r.Taken).ToList();
    }

    /// <summary>Changes within the noise threshold count as neither a win nor a regression.</summary>
    public static BenchmarkDelta Compare(FrameStats before, FrameStats after, double noisePercent = 3)
    {
        static double Change(double a, double b) => a == 0 ? 0 : (b - a) / a * 100;
        var average = Change(before.AverageFps, after.AverageFps);
        var low = Change(before.Low1Fps, after.Low1Fps);
        var regressed = average < -noisePercent || low < -noisePercent;
        return new BenchmarkDelta(average, low, Change(before.Low01Fps, after.Low01Fps),
            Change(before.FrameTimeStdDevMs, after.FrameTimeStdDevMs), regressed,
            !regressed && (average > noisePercent || low > noisePercent));
    }

    /// <summary>Warns when 1% lows fell against the last report of the same game on an older driver.</summary>
    public static string? DriverRegression(IReadOnlyList<BenchmarkReport> history, BenchmarkReport latest,
        double noisePercent = 3)
    {
        var previous = history.LastOrDefault(r => r.Taken < latest.Taken && r.GpuDriver != latest.GpuDriver &&
            r.Game.Equals(latest.Game, StringComparison.OrdinalIgnoreCase));
        if (previous is null) return null;
        var delta = Compare(previous.Stats, latest.Stats, noisePercent);
        return delta.Low1Percent < -noisePercent
            ? $"1% lows are {-delta.Low1Percent:F1}% lower than on driver {previous.GpuDriver}. " +
              "One capture is not proof: repeat the same scene before rolling back."
            : null;
    }

    public static string GpuDriver()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            using var results = searcher.Get();
            var list = new List<string>();
            foreach (ManagementBaseObject row in results)
                using (row) list.Add($"{row["Name"]} {row["DriverVersion"]}");
            return string.Join("; ", list.OrderBy(v => v));
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            return "unknown";
        }
    }

    /// <summary>One-time Admin step. Takes effect after the next sign-in; reverted by RevertUnlock.</summary>
    public void UnlockWithoutElevation(bool antiCheatSafeMode)
    {
        var gate = _privileges.Check(writesMachine: true, writesPerUser: true);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
        using var identity = WindowsIdentity.GetCurrent();
        _backup.Apply(new TweakDefinition
        {
            Id = LogUsersId, NameKey = LogUsersId + ".name", ImprovesText = LogUsersId + ".improves",
            TradeOffText = LogUsersId + ".tradeoff", Category = "Benchmarks", AntiCheatSafe = true,
            Operations = new[]
            {
                new TweakOperation
                {
                    Type = OperationType.GroupMember, Path = identity.User!.Value, Name = "S-1-5-32-559",
                    Value = JsonSerializer.SerializeToElement(true)
                }
            }
        }, antiCheatSafeMode);
    }

    public IReadOnlyList<string> RevertUnlock() => _backup.Revert(LogUsersId);

    private static void VerifyIntelSignature(string path)
    {
        var file = new TrustFileInfo { Size = (uint)Marshal.SizeOf<TrustFileInfo>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = pointer
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
                throw new InvalidOperationException("PresentMon's signature is missing or invalid.");
        }
        finally
        {
            Marshal.DestroyStructure<TrustFileInfo>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
#pragma warning disable SYSLIB0057 // signature validity is checked above; this only reads the signer
        using var signer = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
        if (!signer.Subject.Contains("O=Intel Corporation", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This file is not signed by Intel Corporation.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr Handle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
