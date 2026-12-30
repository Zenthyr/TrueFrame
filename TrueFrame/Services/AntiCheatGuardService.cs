using Microsoft.Win32;

namespace TrueFrame.Services;

/// <summary>Single source of truth for Anti-Cheat Safe Mode.</summary>
public sealed class AntiCheatGuardService
{
    private static readonly (string Product, string[] Services)[] Known =
    {
        ("Riot Vanguard", new[] { "vgc", "vgk" }),
        ("FACEIT", new[] { "FACEIT", "FACEITService" }),
        ("Easy Anti-Cheat", new[] { "EasyAntiCheat", "EasyAntiCheat_EOS" }),
        ("BattlEye", new[] { "BEService" }),
        ("Ricochet", new[] { "atvi-randgrid_sr", "atvi-randgrid_msstore" })
    };

    /// <summary>The user's own switch. On by default, since detection cannot see every anti-cheat.</summary>
    public bool UserEnabled { get => _userEnabled ?? UserDefault; set => _userEnabled = value; }

    /// <summary>The saved switch, used by every instance that was not set directly.</summary>
    public static bool UserDefault { get; set; } = true;

    private bool? _userEnabled;

    /// <summary>Installed anti-cheats, re-read on each call so a new install is picked up.</summary>
    public IReadOnlyList<string> Detect() =>
        Known.Where(k => k.Services.Any(Installed)).Select(k => k.Product).ToList();

    /// <summary>Blocked drivers some other program has registered on this PC. Detection only.</summary>
    public IReadOnlyList<string> DetectBlockedDrivers() =>
        DriverGuard.Blocked.Where(b => b.Services.Any(Installed)).Select(b => b.Product).ToList();

    /// <summary>A detected anti-cheat keeps Safe Mode on even if the user switched it off.</summary>
    public bool SafeMode => UserEnabled || Detect().Count > 0;

    private static bool Installed(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service);
        return key is not null;
    }
}
