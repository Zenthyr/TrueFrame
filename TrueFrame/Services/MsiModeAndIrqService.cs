using System.Management;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record PciDevice(string Id, string Name, string Kind, bool MsiDeclared, bool MsiEnabled);

public sealed class MsiModeAndIrqService(RegistryBackupService backup)
{
    private const string Enum = @"SYSTEM\CurrentControlSet\Enum\";
    private const string Interrupts = @"\Device Parameters\Interrupt Management";

    public IReadOnlyList<PciDevice> Scan()
    {
        using var search = new ManagementObjectSearcher(
            "SELECT PNPDeviceID, Name, PNPClass, Service FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'PCI%'");
        using var results = search.Get();
        var devices = new List<PciDevice>();
        foreach (var item in results.Cast<ManagementObject>())
        {
            var service = item["Service"] as string ?? "";
            var kind = item["PNPClass"] as string == "Display" ? "GPU"
                : service.Equals("stornvme", StringComparison.OrdinalIgnoreCase) ? "NVMe"
                : service.Equals("USBXHCI", StringComparison.OrdinalIgnoreCase) ? "USB"
                : item["PNPClass"] as string == "Net" ? "NIC" : null;
            if (kind is null) continue;
            var id = (string)item["PNPDeviceID"];
            using var key = Registry.LocalMachine.OpenSubKey(
                Enum + id + Interrupts + @"\MessageSignaledInterruptProperties");
            devices.Add(new(id, item["Name"] as string ?? id, kind, key is not null,
                key?.GetValue("MSISupported") is 1));
        }
        return devices;
    }

    public void EnableMsi(PciDevice device, bool safeMode)
    {
        // Forcing MSI on a driver that never declared it can stop Windows booting.
        if (!device.MsiDeclared) throw new NotSupportedException("This driver does not declare MSI support.");
        Apply(device, "msi", safeMode,
            Op(device, "MessageSignaledInterruptProperties", "MSISupported", RegistryValueKind.DWord, 1));
    }

    public void Pin(PciDevice device, long mask, bool safeMode)
    {
        if (device.Kind == "NVMe") throw new NotSupportedException("NVMe spreads queues across cores; not pinned.");
        if (mask == 0) throw new ArgumentException("Select at least one processor.");
        Apply(device, "affinity", safeMode,
            Op(device, "Affinity Policy", "DevicePolicy", RegistryValueKind.DWord, 4),
            Op(device, "Affinity Policy", "AssignmentSetOverride", RegistryValueKind.Binary, BitConverter.GetBytes(mask)));
    }

    public List<string> Revert(PciDevice device) =>
        backup.Revert($"msi:{device.Id}").Concat(backup.Revert($"affinity:{device.Id}")).ToList();

    private static TweakOperation Op(PciDevice d, string sub, string name, RegistryValueKind kind, object value) => new()
    {
        Type = OperationType.Registry, Path = $@"HKLM\{Enum}{d.Id}{Interrupts}\{sub}",
        Name = name, ValueKind = kind, Value = JsonSerializer.SerializeToElement(value, value.GetType())
    };

    private void Apply(PciDevice d, string action, bool safeMode, params TweakOperation[] ops) =>
        backup.Apply(new TweakDefinition
        {
            Id = $"{action}:{d.Id}", NameKey = action, AntiCheatSafe = true,
            RequiresReboot = true, Operations = ops
        }, safeMode);
}
