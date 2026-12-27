using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Drivers TrueFrame never installs, configures or loads, whether Safe Mode is on or off.
/// WinRing0 is kept out of the process by LibreHardwareMonitorLib 0.9.5+, which uses PawnIO instead.
/// </summary>
public static class DriverGuard
{
    /// <summary>Product name and the service names it registers.</summary>
    public static readonly IReadOnlyList<(string Product, string[] Services)> Blocked = new (string, string[])[]
    {
        ("WinRing0", new[] { "WinRing0_1_2_0", "WinRing0x64", "WinRing0" }),
        ("hidusbf", new[] { "hidusbf" })
    };

    /// <summary>True if the operation names a blocked driver in its path, value name or data.</summary>
    public static bool IsBlocked(TweakOperation op)
    {
        string?[] fields = { op.Path, op.Name, op.Value.ToString() };
        return Blocked.Any(b => fields.Any(f =>
            f is not null && f.Contains(b.Product, StringComparison.OrdinalIgnoreCase)));
    }
}
