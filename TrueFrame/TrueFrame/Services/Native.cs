using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

internal static class Native
{
    [DllImport("ntdll.dll")] public static extern int NtSetTimerResolution(uint desired, bool set, out uint current);
    [DllImport("ntdll.dll")] public static extern int NtSetSystemInformation(int infoClass, ref int info, int length);
    [DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    public struct PowerThrottling { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);

    /// <summary>Opts the process out of EcoQoS execution-speed throttling.</summary>
    public static void DisableEcoQos(IntPtr process)
    {
        var state = new PowerThrottling { Version = 1, ControlMask = 1, StateMask = 0 };
        if (!SetProcessInformation(process, 4, ref state, Marshal.SizeOf<PowerThrottling>()))
            throw new System.ComponentModel.Win32Exception();
    }
}
