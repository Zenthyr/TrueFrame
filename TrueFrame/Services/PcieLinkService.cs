using System.Runtime.InteropServices;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public enum PcieLinkStatus { Ok, ReducedWidth, SpeedBelowMax, Unknown }

public sealed record PcieLink(string Id, string Name, string Kind,
    uint? CurrentGen, uint? MaxGen, uint? CurrentWidth, uint? MaxWidth)
{
    public PcieLinkStatus Status => PcieLinkService.Evaluate(CurrentGen, MaxGen, CurrentWidth, MaxWidth);

    public string Advice => Status switch
    {
        PcieLinkStatus.Ok => "Running at the device's maximum width and generation.",
        PcieLinkStatus.ReducedWidth => $"x{CurrentWidth} of x{MaxWidth}. Check the slot, riser and M.2 lane sharing in the board manual.",
        PcieLinkStatus.SpeedBelowMax => $"Gen{CurrentGen} of Gen{MaxGen}. Links slow down at idle; check again under load.",
        _ => "Windows did not report the link for this device."
    };
}

/// <summary>Reads negotiated PCIe links (no admin needed) and turns PCIe power saving off (admin).</summary>
public sealed class PcieLinkService(MsiModeAndIrqService devices, RegistryBackupService backup)
{
    private const string AspmTweakId = "pcie:aspm-off";
    private const string PciExpressSubgroup = "501a4d13-42af-4429-9fd1-a8218c268e20";
    private const string LinkStateSetting = "ee12f906-d277-404b-b6da-e5fa1a576df5";
    private const uint DevPropTypeUInt32 = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey { public Guid FormatId; public uint PropertyId; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key,
        out uint propertyType, out uint buffer, ref uint bufferSize, uint flags);

    /// <summary>GPU, NVMe, NIC and USB controllers. A device without PCIe data reads as Unknown.</summary>
    public IReadOnlyList<PcieLink> Scan() => devices.Scan().Select(d =>
    {
        bool found = CM_Locate_DevNodeW(out uint node, d.Id, 0) == 0;
        // DEVPKEY_PciDevice: 9 current speed, 10 current width, 11 max speed, 12 max width.
        uint? Get(uint id) => found ? Read(node, id) : null;
        return new PcieLink(d.Id, d.Name, d.Kind, Get(9), Get(11), Get(10), Get(12));
    }).ToList();

    public static PcieLinkStatus Evaluate(uint? currentGen, uint? maxGen, uint? currentWidth, uint? maxWidth)
    {
        if (currentGen is null or 0 || maxGen is null or 0 || currentWidth is null or 0 || maxWidth is null or 0)
            return PcieLinkStatus.Unknown;
        if (currentWidth < maxWidth) return PcieLinkStatus.ReducedWidth;
        return currentGen < maxGen ? PcieLinkStatus.SpeedBelowMax : PcieLinkStatus.Ok;
    }

    /// <summary>True when the active plan has Link State Power Management off on AC.</summary>
    public bool IsAspmOff() => PowerPlanNative.ReadAc(PathFor(PowerPlanNative.ActiveScheme())) == 0;

    /// <summary>Changes the active plan's AC value only. The old value is saved first.</summary>
    public void TurnAspmOff(bool safeMode) => backup.Apply(new TweakDefinition
    {
        Id = AspmTweakId,
        NameKey = AspmTweakId,
        Risk = RiskLevel.Safe,
        AntiCheatSafe = true,
        RequiresAdmin = true,
        Domain = TweakDomain.Kernel,
        ImprovesText = "Removes the wake-up delay of PCIe L0s/L1 power saving on AC power.",
        TradeOffText = "Higher idle power and heat. Applies to the current power plan only; firmware settings can override it.",
        Operations = new[]
        {
            new TweakOperation
            {
                Type = OperationType.PowerSetting, Path = PathFor(PowerPlanNative.ActiveScheme()),
                Name = "AC", Value = JsonSerializer.SerializeToElement(0u)
            }
        }
    }, safeMode);

    /// <summary>Restores every plan this changed. Empty means fully restored.</summary>
    public List<string> RevertAspm() => backup.Revert(AspmTweakId);

    private static string PathFor(Guid scheme) => $@"{scheme}\{PciExpressSubgroup}\{LinkStateSetting}";

    private static uint? Read(uint node, uint propertyId)
    {
        var key = new DevPropKey
        {
            FormatId = new Guid("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62"),
            PropertyId = propertyId
        };
        uint size = sizeof(uint);
        uint result = CM_Get_DevNode_PropertyW(node, ref key, out uint type, out uint value, ref size, 0);
        return result == 0 && type == DevPropTypeUInt32 ? value : null;
    }
}
