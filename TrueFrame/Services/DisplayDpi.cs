using System.ComponentModel;

namespace TrueFrame.Services;

/// <summary>
/// Per-monitor scaling through undocumented DisplayConfig calls (approved exception, spec corrections B.3).
/// Off on every build that has not been tested on real hardware.
/// </summary>
internal static class DisplayDpi
{
    /// <summary>Add a Windows build number only after set, read-back and revert pass on real hardware.</summary>
    private static readonly int[] TestedBuilds = [];
    private static readonly int[] Percents = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    public static bool Supported => TestedBuilds.Contains(Environment.OSVersion.Version.Build);

    // Windows counts in steps from the recommended scale; -minimum is the recommended index.
    public static int? PercentFor(int minimum, int current)
    {
        long index = (long)current - minimum;
        return index >= 0 && index < Percents.Length ? Percents[index] : null;
    }

    public static int? RelativeFor(int percent, int minimum, int maximum)
    {
        int index = Array.IndexOf(Percents, percent);
        if (index < 0) return null;
        int relative = index + minimum;
        return relative >= minimum && relative <= maximum ? relative : null;
    }

    public static int? Read(DisplayConfigNative.Luid adapter, uint sourceId) =>
        Supported && DisplayConfigNative.GetDpiScale(adapter, sourceId, out var scale) == 0
            ? PercentFor(scale.Minimum, scale.Current) : null;

    /// <summary>Sets the scale and reads it back. Throws when Windows did not accept it.</summary>
    public static void Write(DisplayConfigNative.Luid adapter, uint sourceId, int percent)
    {
        if (!Supported) throw new NotSupportedException("Set scaling in Windows display settings on this build.");
        int result = DisplayConfigNative.GetDpiScale(adapter, sourceId, out var scale);
        if (result != 0) throw new Win32Exception(result);
        int relative = RelativeFor(percent, scale.Minimum, scale.Maximum)
            ?? throw new NotSupportedException($"This display does not offer {percent}% scaling.");
        if (relative == scale.Current) return;
        result = DisplayConfigNative.SetDpiScale(adapter, sourceId, relative);
        if (result != 0) throw new Win32Exception(result);
        if (Read(adapter, sourceId) != percent)
            throw new InvalidOperationException($"Windows did not keep {percent}% scaling.");
    }
}
