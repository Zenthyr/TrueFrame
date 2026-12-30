using System.Runtime.InteropServices;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// The "Apply All Recommended" rule: Safe or Moderate tweaks with a stated effect and documented or measured
/// evidence. On a PC with a battery, tweaks that give up power saving are left out.
/// </summary>
public static class RecommendedPreset
{
    private static readonly HashSet<string> CostsBattery = ["nic_eee", "nic_power"];

    public static bool Includes(TweakDefinition tweak, bool hasBattery) =>
        tweak.Risk is RiskLevel.Safe or RiskLevel.Moderate
        && tweak.Effect != "Unproven"
        && tweak.Evidence is EvidenceTier.Measured or EvidenceTier.Documented
        && !(hasBattery && (tweak.Category == "Power" || CostsBattery.Contains(tweak.Id)));

    /// <summary>False when Windows cannot tell. A UPS can also report a battery.</summary>
    public static bool HasBattery() =>
        GetSystemPowerStatus(out var status) && status.BatteryFlag is not (128 or 255);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
