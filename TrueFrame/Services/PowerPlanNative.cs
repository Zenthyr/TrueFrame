using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>AC value of one power-plan setting. A path is "scheme\subgroup\setting" (three GUIDs).</summary>
internal static class PowerPlanNative
{
    private const uint FileNotFound = 2;

    // powrprof functions return the Win32 error code; they do not use SetLastError.
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootKey, out IntPtr activeScheme);
    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr rootKey, ref Guid scheme);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootKey, ref Guid scheme, ref Guid subGroup, ref Guid setting, out uint index);
    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootKey, ref Guid scheme, ref Guid subGroup, ref Guid setting, uint index);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static Guid ActiveScheme()
    {
        Check(PowerGetActiveScheme(IntPtr.Zero, out var pointer));
        try { return Marshal.PtrToStructure<Guid>(pointer); }
        finally { LocalFree(pointer); }
    }

    /// <summary>Null when the plan or setting does not exist.</summary>
    public static uint? ReadAc(string path)
    {
        var (scheme, sub, setting) = Parse(path);
        uint result = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out uint index);
        if (result == FileNotFound) return null;
        Check(result);
        return index;
    }

    public static void WriteAc(string path, uint index)
    {
        var (scheme, sub, setting) = Parse(path);
        Check(PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, index));
        // A change to the active plan takes effect only when the plan is activated again.
        if (scheme == ActiveScheme()) Check(PowerSetActiveScheme(IntPtr.Zero, ref scheme));
    }

    private static (Guid, Guid, Guid) Parse(string path)
    {
        var p = path.Split('\\');
        return p.Length == 3 ? (Guid.Parse(p[0]), Guid.Parse(p[1]), Guid.Parse(p[2]))
            : throw new ArgumentException($"Not a power setting path: {path}");
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new Win32Exception((int)result);
    }
}
