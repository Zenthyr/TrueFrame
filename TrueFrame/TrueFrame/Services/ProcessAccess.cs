using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

/// <summary>Power-throttling state. Null elsewhere means it could not be read.</summary>
public readonly record struct EcoState(uint ControlMask, uint StateMask);

/// <summary>
/// <see cref="Eligible"/> is true only for a non-elevated process of this user in this session, which
/// is a process the user could change without TrueFrame.
/// </summary>
public sealed record ProcessInfo(int Id, string Name, long StartTicks, bool Eligible,
    ProcessPriorityClass Priority, long AffinityMask, long SystemAffinityMask, EcoState? Eco);

public interface IProcessAccess
{
    IReadOnlyList<ProcessInfo> Find(string name);
    /// <summary>Null when the process has exited or cannot be queried.</summary>
    ProcessInfo? Get(int id);
    void SetPriority(int id, long startTicks, ProcessPriorityClass priority);
    void SetAffinity(int id, long startTicks, long mask);
    void SetEco(int id, long startTicks, EcoState state);
}

internal sealed class WindowsProcessAccess : IProcessAccess
{
    private const uint QueryLimited = 0x1000;  // PROCESS_QUERY_LIMITED_INFORMATION
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;
    private const int PowerThrottling = 4;     // ProcessPowerThrottling

    [StructLayout(LayoutKind.Sequential)]
    private struct ThrottlingState { public uint Version; public uint ControlMask; public uint StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int infoClass, out uint info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out nuint mask, out nuint systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessInformation(
        SafeProcessHandle process, int infoClass, ref ThrottlingState info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        SafeProcessHandle process, int infoClass, ref ThrottlingState info, int size);

    public IReadOnlyList<ProcessInfo> Find(string name)
    {
        var found = new List<ProcessInfo>();
        foreach (var process in Process.GetProcessesByName(name))
            using (process)
                if (Get(process.Id) is { } info) found.Add(info);
        return found;
    }

    public ProcessInfo? Get(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            using var handle = OpenProcess(QueryLimited, false, id);
            if (handle.IsInvalid) return null;
            uint priority = GetPriorityClass(handle);
            if (priority == 0 || !GetProcessAffinityMask(handle, out var mask, out var system)) return null;

            var state = new ThrottlingState { Version = 1 };
            EcoState? eco = GetProcessInformation(handle, PowerThrottling, ref state, Marshal.SizeOf<ThrottlingState>())
                ? new EcoState(state.ControlMask, state.StateMask) : null;

            using var current = Process.GetCurrentProcess();
            bool eligible = process.SessionId == current.SessionId && IsOwnUnelevated(handle);
            return new ProcessInfo(id, process.ProcessName, process.StartTime.ToUniversalTime().Ticks, eligible,
                (ProcessPriorityClass)priority, unchecked((long)mask), unchecked((long)system), eco);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null; // exited, or access refused
        }
    }

    private static bool IsOwnUnelevated(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token)
        {
            if (!GetTokenInformation(token, TokenElevation, out uint elevated, sizeof(uint), out _) || elevated != 0)
                return false;
            bool added = false;
            try
            {
                token.DangerousAddRef(ref added);
                using var owner = new WindowsIdentity(token.DangerousGetHandle());
                using var me = WindowsIdentity.GetCurrent();
                return owner.User is not null && owner.User.Equals(me.User!);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException) { return false; }
            finally { if (added) token.DangerousRelease(); }
        }
    }

    public void SetPriority(int id, long startTicks, ProcessPriorityClass priority)
    {
        using var process = Pin(id, startTicks);
        process.PriorityClass = priority;
    }

    public void SetAffinity(int id, long startTicks, long mask)
    {
        using var process = Pin(id, startTicks);
        process.ProcessorAffinity = (IntPtr)mask;
    }

    public void SetEco(int id, long startTicks, EcoState eco)
    {
        using var process = Pin(id, startTicks);
        var state = new ThrottlingState { Version = 1, ControlMask = eco.ControlMask, StateMask = eco.StateMask };
        if (!SetProcessInformation(process.SafeHandle, PowerThrottling, ref state, Marshal.SizeOf<ThrottlingState>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // Holding the handle stops the process id being reused between the check and the change.
    private static Process Pin(int id, long startTicks)
    {
        var process = Process.GetProcessById(id);
        try
        {
            _ = process.SafeHandle;
            if (process.StartTime.ToUniversalTime().Ticks != startTicks)
                throw new InvalidOperationException("The process has exited.");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}
