using System.Management;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed record MemoryModule(string Slot, string Bank, string Part, ulong Bytes, uint RatedMts, uint ConfiguredMts, uint SmbiosType);
public sealed record GpuBar(string Name, string Vendor, ulong? LargestBarBytes, bool? Above4G, bool ActiveDisplay);
public sealed record BiosAudit(string Board, string BiosVersion, string Cpu, string CpuVendor, bool Laptop,
    IReadOnlyList<MemoryModule> Modules, uint? Slots, IReadOnlyList<GpuBar> Gpus, bool? VbsRunning, bool? HvciRunning,
    bool AntiCheatSafeMode);

/// <summary>Read-only SMBIOS, WMI and PnP audit. Writes nothing; unknown values stay null. No serial numbers are read.</summary>
public sealed class BiosAuditService(AntiCheatGuardService guard)
{
    public BiosAudit Audit()
    {
        var board = Query("SELECT Manufacturer, Product FROM Win32_BaseBoard").FirstOrDefault();
        var bios = Query("SELECT SMBIOSBIOSVersion FROM Win32_BIOS").FirstOrDefault();
        var cpu = Query("SELECT Name, Manufacturer FROM Win32_Processor").FirstOrDefault();
        var modules = Query("SELECT DeviceLocator, BankLabel, PartNumber, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory")
            .Select(r => new MemoryModule(Text(r, "DeviceLocator"), Text(r, "BankLabel"), Text(r, "PartNumber"),
                (ulong)Number(r, "Capacity"), (uint)Number(r, "Speed"), (uint)Number(r, "ConfiguredClockSpeed"),
                (uint)Number(r, "SMBIOSMemoryType"))).ToList();
        var slots = (uint)Query("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray").Sum(r => (double)Number(r, "MemoryDevices"));
        var gpus = Query("SELECT Name, PNPDeviceID, CurrentHorizontalResolution FROM Win32_VideoController")
            .Where(r => Text(r, "PNPDeviceID").StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
            .Select(r =>
            {
                var id = Text(r, "PNPDeviceID");
                var vendor = id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                    : id.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? "AMD"
                    : id.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? "Intel" : "Other";
                var bar = LargestBar(id);
                return new GpuBar(Text(r, "Name"), vendor, bar?.Size, bar is null ? null : bar.Value.Base >= 1UL << 32,
                    Number(r, "CurrentHorizontalResolution") > 0);
            }).ToList();
        var guardState = Query("SELECT VirtualizationBasedSecurityStatus, SecurityServicesRunning FROM Win32_DeviceGuard",
            @"root\Microsoft\Windows\DeviceGuard").FirstOrDefault();
        bool? vbs = guardState is null ? null : Number(guardState, "VirtualizationBasedSecurityStatus") == 2;
        bool? hvci = guardState?.GetValueOrDefault("SecurityServicesRunning") is Array services
            ? services.Cast<object>().Any(s => Convert.ToInt32(s) == 2) : null;

        return new(
            board is null ? "Unknown board" : $"{Text(board, "Manufacturer")} {Text(board, "Product")}".Trim(),
            bios is null ? "Unknown" : Text(bios, "SMBIOSBIOSVersion"),
            cpu is null ? "Unknown CPU" : Text(cpu, "Name"),
            cpu is null ? "Unknown" : Text(cpu, "Manufacturer"),
            WindowsSensors.Battery()?.Present == true,
            modules, slots == 0 ? null : slots, gpus, vbs, hvci, guard.SafeMode);
    }

    private static List<Dictionary<string, object?>> Query(string wql, string scope = @"root\cimv2")
    {
        var rows = new List<Dictionary<string, object?>>();
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
                using (item)
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in item.Properties) row[p.Name] = p.Value;
                    rows.Add(row);
                }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            rows.Clear();
        }
        return rows;
    }

    private static string Text(Dictionary<string, object?> row, string name) => row.GetValueOrDefault(name)?.ToString()?.Trim() ?? "";

    private static double Number(Dictionary<string, object?> row, string name) =>
        row.GetValueOrDefault(name) is { } value ? Convert.ToDouble(value) : 0;

    /// <summary>Largest memory range Windows allocated to the device.</summary>
    private static (ulong Base, ulong Size)? LargestBar(string deviceId)
    {
        const uint AllocLogConf = 2, ResTypeMem = 1, ResTypeMemLarge = 7;
        if (CM_Locate_DevNodeW(out uint node, deviceId, 0) != 0) return null;
        if (CM_Get_First_Log_Conf(out IntPtr config, node, AllocLogConf) != 0) return null;
        (ulong Base, ulong Size)? best = null;
        IntPtr current = config;
        try
        {
            while (CM_Get_Next_Res_Des(out IntPtr next, current, 0, out uint type, 0) == 0)
            {
                if (current != config) CM_Free_Res_Des_Handle(current);
                current = next;
                if (type is not (ResTypeMem or ResTypeMemLarge)) continue;
                if (CM_Get_Res_Des_Data_Size(out uint length, current, 0) != 0 || length < 24) continue;
                var data = new byte[length];
                if (CM_Get_Res_Des_Data(current, data, length, 0) != 0) continue;
                // MEM_DES and MEM_LARGE_DES: count, type, then 64-bit base and end.
                ulong start = BitConverter.ToUInt64(data, 8), end = BitConverter.ToUInt64(data, 16);
                if (end > start && (best is null || end - start + 1 > best.Value.Size)) best = (start, end - start + 1);
            }
        }
        finally
        {
            if (current != config) CM_Free_Res_Des_Handle(current);
            CM_Free_Log_Conf_Handle(config);
        }
        return best;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_First_Log_Conf(out IntPtr logConf, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Next_Res_Des(out IntPtr resDes, IntPtr current, uint forResource, out uint resourceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Res_Des_Data_Size(out uint size, IntPtr resDes, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Res_Des_Data(IntPtr resDes, [Out] byte[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Free_Res_Des_Handle(IntPtr resDes);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Free_Log_Conf_Handle(IntPtr logConf);
}
