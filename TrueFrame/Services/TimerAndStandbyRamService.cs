using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed class TimerAndStandbyRamService : IDisposable
{
    private Timer? _monitor;
    private bool _highResolution;
    public int ThresholdMb { get; set; } = 2048;
    public string? LastError { get; private set; }

    public void Start()
    {
        // Windows 10 2004+: this mainly affects the calling process unless the
        // Windows 11 GlobalTimerResolutionRequests registry value is set.
        _highResolution = Native.NtSetTimerResolution(5000, true, out _) >= 0;
        _monitor ??= new Timer(_ => Check(), null, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    public void Stop()
    {
        _monitor?.Dispose();
        _monitor = null;
        if (_highResolution) Native.NtSetTimerResolution(5000, false, out _);
        _highResolution = false;
    }

    private void Check()
    {
        try
        {
            // "Available" memory includes standby pages, so read the free list instead.
            using var search = new ManagementObjectSearcher(
                "SELECT FreeAndZeroPageListBytes FROM Win32_PerfRawData_PerfOS_Memory");
            using var results = search.Get();
            ulong free = results.Cast<ManagementObject>()
                .Select(o => Convert.ToUInt64(o["FreeAndZeroPageListBytes"])).First();
            if (free < (ulong)ThresholdMb << 20) Purge();
        }
        catch (Exception ex) { LastError = ex.Message; } // a timer thread must not throw
    }

    /// <summary>Drops the standby list. Admin only.</summary>
    public void Purge() => MemoryListCommand(4, "Standby purge");

    /// <summary>Writes modified pages to disk so they become standby pages. Admin only.</summary>
    public void FlushModified() => MemoryListCommand(3, "Modified list flush");

    private static void MemoryListCommand(int command, string label)
    {
        EnablePrivilege("SeProfileSingleProcessPrivilege");
        int status = Native.NtSetSystemInformation(80, ref command, sizeof(int));
        if (status < 0) throw new InvalidOperationException($"{label} failed: 0x{status:X8}");
    }

    private static readonly string[] NeverTrim =
    {
        "csrss", "dwm", "explorer", "audiodg", "fontdrvhost", "winlogon", "lsass",
        "vgc", "vgtray", "faceit", "faceitservice", "faceitclient",
        "easyanticheat", "easyanticheat_eos", "beservice"
    };

    public static bool MayTrim(string name, IEnumerable<string> keep) =>
        !NeverTrim.Concat(keep.Select(Path.GetFileNameWithoutExtension))
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Empties the working sets of this session's background processes, for use before a game starts.
    /// The pages fault back in when used, so it is never run on a timer. Returns how many were trimmed.
    /// </summary>
    public int TrimBackgroundWorkingSets(IReadOnlyCollection<string> keepExecutables)
    {
        using var self = Process.GetCurrentProcess();
        GetWindowThreadProcessId(GetForegroundWindow(), out uint foreground);
        int trimmed = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == self.Id || process.Id == foreground || process.SessionId != self.SessionId
                        || !MayTrim(process.ProcessName, keepExecutables)) continue;
                    // PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION
                    var handle = OpenProcess(0x1100, false, process.Id);
                    if (handle == IntPtr.Zero) continue; // protected or elevated: leave it
                    try { if (EmptyWorkingSet(handle)) trimmed++; }
                    finally { CloseHandle(handle); }
                }
                catch (InvalidOperationException) { } // exited while we looked at it
            }
        }
        return trimmed;
    }

    /// <summary>The system timer resolution in milliseconds right now, or null if unreadable.</summary>
    public static double? CurrentResolutionMs() =>
        NtQueryTimerResolution(out _, out _, out uint current) >= 0 ? current / 10000.0 : null;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint minimum, out uint maximum, out uint current);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    public void Dispose() => Stop();

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Privilege { public int Count; public long Luid; public int Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref Privilege state,
        int length, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private static void EnablePrivilege(string name)
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        if (!OpenProcessToken(self.Handle, 0x28, out var token)) throw new System.ComponentModel.Win32Exception();
        try
        {
            var state = new Privilege { Count = 1, Attributes = 2 };
            if (!LookupPrivilegeValue(null, name, out state.Luid)
                || !AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero)
                || Marshal.GetLastWin32Error() != 0)
                throw new System.ComponentModel.Win32Exception();
        }
        finally { CloseHandle(token); }
    }
}
