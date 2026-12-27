using System.IO;
using System.Net.NetworkInformation;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record NicInfo(string Id, string RegistryPath, string Name, bool Wireless, bool Realtek,
    IReadOnlyDictionary<string, string> Current, IReadOnlyDictionary<string, IReadOnlyList<int>> Options,
    IReadOnlySet<string> Declared);

public sealed record NicChange(string Keyword, string? Before, string After);

public sealed record NicPlan(string TweakId, NicInfo Nic, IReadOnlyList<NicChange> Changes, RiskLevel Risk,
    TweakDomain Domain, string Improves, string TradeOff, string? Unavailable);

/// <summary>
/// RSS queue placement and offload toggles. The other NIC settings (EEE, buffers, flow control, power) are the
/// nic_* entries in tweaks.json and are not repeated here. Reading works for a standard user; writing needs admin.
/// </summary>
public sealed class NetworkOptimizerService(RegistryBackupService backup, AntiCheatGuardService guard)
{
    private const string ClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const int PhysicalAdapter = 0x4;

    private static readonly string[] LsoKeywords = { "*LsoV2IPv4", "*LsoV2IPv6" };
    private static readonly string[] ChecksumKeywords =
    {
        "*IPChecksumOffloadIPv4", "*TCPChecksumOffloadIPv4", "*TCPChecksumOffloadIPv6",
        "*UDPChecksumOffloadIPv4", "*UDPChecksumOffloadIPv6"
    };
    private static readonly string[] RssKeywords =
        { "*RSS", "*NumRssQueues", "*RssBaseProcNumber", "*MaxRssProcessors", "*RssBaseProcGroup" };

    public IReadOnlyList<NicInfo> Scan()
    {
        var wireless = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nics = new List<NicInfo>();
        using var root = Registry.LocalMachine.OpenSubKey(ClassPath);
        if (root is null) return nics;
        foreach (var index in root.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsAsciiDigit)))
        {
            try
            {
                using var key = root.OpenSubKey(index);
                if (key?.GetValue("NetCfgInstanceId") is not string id) continue;
                if (key.GetValue("Characteristics") is not int flags || (flags & PhysicalAdapter) == 0) continue;

                var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in RssKeywords.Concat(LsoKeywords).Concat(ChecksumKeywords))
                    if (key.GetValue(name) is { } value) current[name] = value.ToString()!;

                var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var options = new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase);
                using (var parameters = key.OpenSubKey(@"Ndi\Params"))
                    foreach (var name in parameters?.GetSubKeyNames() ?? Array.Empty<string>())
                    {
                        declared.Add(name);
                        using var choices = parameters!.OpenSubKey(name + @"\Enum");
                        if (choices is not null)
                            options[name] = choices.GetValueNames()
                                .Select(v => int.TryParse(v, out var n) ? n : -1).Where(n => n >= 0).Order().ToList();
                    }

                var description = key.GetValue("DriverDesc") as string ?? "Network adapter";
                nics.Add(new(id, $@"HKLM\{ClassPath}\{index}", description, wireless.Contains(id),
                    description.Contains("Realtek", StringComparison.OrdinalIgnoreCase), current, options, declared));
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                // An adapter key this user cannot read is left out of the list.
            }
        }
        return nics;
    }

    /// <summary>Base processor is the first thread of the second physical core, so core 0 is left alone.</summary>
    public static (int Base, int Processors)? ChooseRss(IReadOnlyList<CpuTopology.Core> cores)
    {
        if (cores.Count < 4) return null;
        var firstThreads = cores.Select(c => System.Numerics.BitOperations.TrailingZeroCount(c.Mask)).Order().ToList();
        return (firstThreads[1], Math.Min(4, cores.Count - 1));
    }

    public NicPlan PlanRss(NicInfo nic)
    {
        NicPlan Result(IReadOnlyList<NicChange> changes, string? reason) => new($"rss:{nic.Id}", nic, changes,
            RiskLevel.Advanced, TweakDomain.Udp | TweakDomain.Tcp | TweakDomain.Cpu,
            "Keeps network receive work off core 0, where many interrupts already run.",
            "Gain is situational. The adapter restarts after reboot; a wrong layout can lower throughput.", reason);

        if (!nic.Declared.Contains("*RSS")) return Result(Array.Empty<NicChange>(), "The driver does not offer RSS.");
        if (ChooseRss(CpuTopology.Cores()) is not { } rss)
            return Result(Array.Empty<NicChange>(), "Needs at least four physical cores.");

        var wanted = new Dictionary<string, int>
        {
            ["*RSS"] = 1, ["*RssBaseProcNumber"] = rss.Base,
            ["*MaxRssProcessors"] = rss.Processors, ["*RssBaseProcGroup"] = 0
        };
        if (nic.Options.TryGetValue("*NumRssQueues", out var queues)
            && queues.Where(q => q > 0 && q <= rss.Processors).ToList() is { Count: > 0 } allowed)
            wanted["*NumRssQueues"] = allowed.Max();
        return Result(Changes(nic, wanted.ToDictionary(p => p.Key, p => p.Value.ToString())), null);
    }

    public NicPlan PlanLsoOff(NicInfo nic) => PlanOffload(nic, "lso", LsoKeywords, RiskLevel.Advanced, TweakDomain.Tcp,
        "Works around Realtek LSO bugs that stall TCP uploads. It does nothing for UDP game traffic.",
        "Raises CPU use during large TCP transfers.");

    public NicPlan PlanChecksumOff(NicInfo nic) => PlanOffload(nic, "checksum", ChecksumKeywords, RiskLevel.Experimental,
        TweakDomain.Udp | TweakDomain.Tcp,
        "Only for diagnosing corrupted or dropped packets on a faulty Realtek driver.",
        "Raises CPU use and usually gives no latency gain.");

    private static NicPlan PlanOffload(NicInfo nic, string prefix, string[] keywords, RiskLevel risk,
        TweakDomain domain, string improves, string tradeOff)
    {
        var present = keywords.Where(nic.Declared.Contains).ToList();
        var reason = !nic.Realtek ? "Offered for Realtek adapters only."
            : present.Count == 0 ? "The driver does not offer this setting." : null;
        var changes = reason is null ? Changes(nic, present.ToDictionary(k => k, _ => "0")) : new List<NicChange>();
        return new($"{prefix}:{nic.Id}", nic, changes, risk, domain, improves, tradeOff, reason);
    }

    private static List<NicChange> Changes(NicInfo nic, IReadOnlyDictionary<string, string> wanted) => wanted
        .Select(p => new NicChange(p.Key, nic.Current.GetValueOrDefault(p.Key), p.Value))
        .Where(c => c.Before != c.After).ToList();

    /// <summary>Snapshots the old values, then writes. Takes effect after a reboot.</summary>
    public void Apply(NicPlan plan)
    {
        if (plan.Unavailable is not null) throw new InvalidOperationException(plan.Unavailable);
        if (plan.Changes.Count == 0) return;
        backup.Apply(new TweakDefinition
        {
            Id = plan.TweakId, NameKey = plan.TweakId, Category = "Network", Risk = plan.Risk, Domain = plan.Domain,
            AntiCheatSafe = true, RequiresReboot = true, RequiresAdmin = true,
            Operations = plan.Changes.Select(c => new TweakOperation
            {
                Type = OperationType.Registry, Path = plan.Nic.RegistryPath, Name = c.Keyword,
                ValueKind = RegistryValueKind.String, Value = JsonSerializer.SerializeToElement(c.After)
            }).ToList()
        }, guard.SafeMode);
    }

    public IReadOnlyList<string> Revert(NicPlan plan) => backup.Revert(plan.TweakId);
}
