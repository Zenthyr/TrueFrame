using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>VRR frame cap: Hz - Hz²/3600, rounded down. Only useful with G-Sync/FreeSync and V-Sync active.</summary>
public static class FrameCap
{
    public static int ForRefreshRate(int hz)
    {
        if (hz is < 48 or > 1000) throw new ArgumentOutOfRangeException(nameof(hz), hz, "Refresh rate must be 48 to 1000 Hz.");
        return (int)Math.Floor(hz - (double)hz * hz / 3600);
    }

    /// <summary>Current refresh rate of the primary display, in the whole Hz that Windows reports.</summary>
    public static int PrimaryRefreshRate()
    {
        const int VRefresh = 116;
        nint dc = GetDC(0);
        if (dc == 0) throw new Win32Exception("No display device context.");
        try
        {
            int hz = GetDeviceCaps(dc, VRefresh);
            return hz > 1 ? hz : throw new InvalidOperationException("Windows did not report a refresh rate.");
        }
        finally { _ = ReleaseDC(0, dc); }
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(nint dc, int index);
}
