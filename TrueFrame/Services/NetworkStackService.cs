using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record HygienePlan(string TweakId, IReadOnlyList<TweakOperation> Operations, TweakDomain Domain,
    string Improves, string TradeOff, string? Unavailable);

public sealed record IpInterface(string Name, bool Physical, bool Up, uint Metric);

/// <summary>Per-adapter NetBIOS and IPv4/IPv6 metric hygiene. Machine-wide values are tweaks.json entries.</summary>
public sealed class NetworkStackService(NetworkOptimizerService network, RegistryBackupService backup,
    AntiCheatGuardService guard)
{
    private const string Services = @"SYSTEM\CurrentControlSet\Services\";
    private const int WiredMetric = 10, WirelessMetric = 30;

    public HygienePlan PlanNetbiosOff()
    {
        var operations = new List<TweakOperation>();
        foreach (var nic in network.Scan())
        {
            var path = $@"{Services}NetBT\Parameters\Interfaces\Tcpip_{nic.Id}";
            using var key = Registry.LocalMachine.OpenSubKey(path);
            if (key is null || key.GetValue("NetbiosOptions") is 2) continue;
            operations.Add(Dword(path, "NetbiosOptions", 2));
        }
        return new("stack:netbios", operations, TweakDomain.Udp | TweakDomain.Tcp,
            "Stops NetBIOS name broadcasts on physical adapters. A security gain; no measurable latency gain.",
            "Old NAS devices and printers found by NetBIOS name may disappear.", null);
    }

    public HygienePlan PlanMetrics()
    {
        var nics = network.Scan();
        bool both = nics.Any(n => n.Wireless) && nics.Any(n => !n.Wireless);
        var operations = new List<TweakOperation>();
        if (both)
            foreach (var nic in nics)
                foreach (var stack in new[] { "Tcpip", "Tcpip6" })
                {
                    var path = $@"{Services}{stack}\Parameters\Interfaces\{nic.Id}";
                    int metric = nic.Wireless ? WirelessMetric : WiredMetric;
                    using var key = Registry.LocalMachine.OpenSubKey(path);
                    if (key is null || (key.GetValue("InterfaceMetric") is int now && now == metric)) continue;
                    operations.Add(Dword(path, "InterfaceMetric", metric));
                }
        return new("stack:metrics", operations, TweakDomain.Udp | TweakDomain.Tcp,
            "Ethernet is preferred over Wi-Fi when both are connected.",
            "Fixed metrics replace automatic ones. Takes effect after a reboot (verify).",
            both ? null : "Needs both a wired and a Wi-Fi adapter.");
    }

    /// <summary>Read-only; works for a standard user. Empty when Windows does not answer.</summary>
    public IReadOnlyList<IpInterface> Audit()
    {
        var physical = network.Scan().Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byIndex = new Dictionary<int, NetworkInterface>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try { byIndex[adapter.GetIPProperties().GetIPv4Properties().Index] = adapter; }
            catch (NetworkInformationException) { } // IPv4 is not bound to this adapter
        }
        var result = new List<IpInterface>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\StandardCimv2",
                "SELECT InterfaceIndex, InterfaceMetric FROM MSFT_NetIPInterface WHERE AddressFamily = 2");
            using var rows = searcher.Get();
            foreach (ManagementBaseObject row in rows)
                using (row)
                    if (byIndex.TryGetValue(Convert.ToInt32(row["InterfaceIndex"]), out var adapter))
                        result.Add(new(adapter.Name, physical.Contains(adapter.Id),
                            adapter.OperationalStatus == OperationalStatus.Up, Convert.ToUInt32(row["InterfaceMetric"])));
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            result.Clear();
        }
        return result;
    }

    /// <summary>Virtual and VPN adapters are reported, never changed: their routes are often intentional.</summary>
    public static IReadOnlyList<string> Findings(IReadOnlyList<IpInterface> interfaces)
    {
        var up = interfaces.Where(i => i.Up).ToList();
        if (!up.Any(i => i.Physical)) return Array.Empty<string>();
        uint best = up.Where(i => i.Physical).Min(i => i.Metric);
        return up.Where(i => !i.Physical && i.Metric <= best)
            .Select(i => $"{i.Name} (metric {i.Metric}) ranks at or above your physical adapter ({best}). If it is an unused VPN or virtual switch, disable it.")
            .ToList();
    }

    public void Apply(HygienePlan plan)
    {
        if (plan.Unavailable is not null) throw new InvalidOperationException(plan.Unavailable);
        if (plan.Operations.Count == 0) return;
        backup.Apply(new TweakDefinition
        {
            Id = plan.TweakId, NameKey = plan.TweakId, Category = "Network", Risk = RiskLevel.Moderate,
            Domain = plan.Domain, AntiCheatSafe = true, RequiresReboot = true, RequiresAdmin = true,
            Operations = plan.Operations
        }, guard.SafeMode);
    }

    public IReadOnlyList<string> Revert(HygienePlan plan) => backup.Revert(plan.TweakId);

    private static TweakOperation Dword(string path, string name, int value) => new()
    {
        Type = OperationType.Registry, Path = @"HKLM\" + path, Name = name,
        ValueKind = RegistryValueKind.DWord, Value = JsonSerializer.SerializeToElement(value)
    };
}
