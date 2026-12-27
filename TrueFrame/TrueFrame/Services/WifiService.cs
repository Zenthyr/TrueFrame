using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record AccessPoint(string Ssid, string Bssid, int Rssi, int FrequencyMhz, string Band, int Channel);
public sealed record WifiLink(DateTime Time, Guid Interface, string Ssid, string Bssid, int SignalQuality,
    int? Rssi, int? Channel, double RxMbps, double TxMbps);

/// <summary>
/// Wi-Fi driver settings and channel telemetry. Scanning uses wlanapi because netsh output is localized.
/// Scanning works without admin; Windows may require location permission (verify).
/// </summary>
public sealed class WifiService(NetworkOptimizerService network)
{
    private const int CurrentConnection = 7, AnyBssType = 3, BssEntrySize = 360, InterfaceInfoSize = 532;

    private static readonly (string[] Keywords, Func<string, int> Rank, string Label)[] Settings =
    {
        (new[] { "RoamingPreferredBandType", "PreferBand", "Dot11PreferBand" }, BandRank, "preferred band"),
        (new[] { "uAPSDSupport", "UapsdSupport", "WMMUAPSD" }, l => l.Contains("disable") ? 1 : 0, "U-APSD"),
        (new[] { "MIMOPowerSaveMode", "MIMOPowerSave", "SmpsMode" }, l => l.Contains("nosmps") ? 1 : 0, "MIMO power save")
    };

    private static int BandRank(string label) =>
        label.Contains("2.4") ? 0 : label.Contains("6g") ? 2 : label.Contains("5g") || label.Contains("5.2g") ? 1 : 0;

    /// <summary>
    /// Values are chosen from the driver's own option labels, so an unrecognised driver is left untouched.
    /// Roaming aggressiveness is the separate nic_roam tweak. Apply and revert through NetworkOptimizerService.
    /// </summary>
    public NicPlan Plan(NicInfo nic)
    {
        var changes = new List<NicChange>();
        var missing = new List<string>();
        if (nic.Wireless)
        {
            var path = nic.RegistryPath[(nic.RegistryPath.IndexOf('\\') + 1)..];
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path);
                foreach (var (keywords, rank, label) in Settings)
                {
                    var keyword = keywords.FirstOrDefault(nic.Declared.Contains);
                    using var choices = keyword is null ? null : key?.OpenSubKey($@"Ndi\Params\{keyword}\Enum");
                    var best = choices?.GetValueNames()
                        .Select(v => (Value: v, Rank: rank((choices.GetValue(v)?.ToString() ?? "").Replace(" ", "").ToLowerInvariant())))
                        .Where(c => c.Rank > 0).OrderByDescending(c => c.Rank).Select(c => c.Value).FirstOrDefault();
                    if (keyword is null || best is null) { missing.Add(label); continue; }
                    var before = key!.GetValue(keyword)?.ToString();
                    if (before != best) changes.Add(new(keyword, before, best));
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or System.IO.IOException)
            {
                return Result(new List<NicChange>(), "The adapter settings could not be read: " + ex.Message);
            }
        }
        return Result(changes, !nic.Wireless ? "Not a Wi-Fi adapter."
            : missing.Count == Settings.Length ? "The driver exposes none of these settings." : null);

        NicPlan Result(IReadOnlyList<NicChange> list, string? reason) => new($"wifi:{nic.Id}", nic, list,
            RiskLevel.Moderate, TweakDomain.Udp | TweakDomain.Tcp,
            "Prefers 5/6 GHz and reduces Wi-Fi power-save delays.",
            "Higher battery use; shorter range on 5/6 GHz." +
            (missing.Count > 0 ? " Not offered by this driver: " + string.Join(", ", missing) + "." : ""), reason);
    }

    public void Apply(NicPlan plan) => network.Apply(plan);

    public IReadOnlyList<string> Revert(NicPlan plan) => network.Revert(plan);

    /// <summary>Scanning can itself cause a latency spike, so do not run it during a match.</summary>
    public async Task<IReadOnlyList<AccessPoint>> ScanAsync(CancellationToken token = default)
    {
        WithHandle(handle =>
        {
            foreach (var id in Interfaces(handle))
            {
                var guid = id;
                Check(WlanScan(handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            }
            return true;
        });
        await Task.Delay(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
        return WithHandle(handle => Interfaces(handle).SelectMany(id => BssList(handle, id))
            .GroupBy(a => a.Bssid).Select(g => g.First()).OrderByDescending(a => a.Rssi).ToList());
    }

    /// <summary>Connected links only. Reads cached data and does not start a scan.</summary>
    public IReadOnlyList<WifiLink> ReadLinks() => WithHandle(handle =>
    {
        var links = new List<WifiLink>();
        foreach (var id in Interfaces(handle))
        {
            var guid = id;
            uint code = WlanQueryInterface(handle, ref guid, CurrentConnection, IntPtr.Zero, out _, out var data, IntPtr.Zero);
            if (code == 5023) continue; // ERROR_INVALID_STATE: not connected
            Check(code);
            try
            {
                var ssid = Ssid(data, 520);
                var bssid = Mac(data, 560);
                var ap = BssList(handle, id).FirstOrDefault(a => a.Bssid == bssid);
                links.Add(new(DateTime.Now, id, ssid, bssid, Marshal.ReadInt32(data, 576), ap?.Rssi, ap?.Channel,
                    (uint)Marshal.ReadInt32(data, 580) / 1000.0, (uint)Marshal.ReadInt32(data, 584) / 1000.0));
            }
            finally { WlanFreeMemory(data); }
        }
        return links;
    });

    public static (string Band, int Channel) ChannelOf(int mhz) => mhz switch
    {
        2484 => ("2.4 GHz", 14),
        >= 2412 and <= 2472 => ("2.4 GHz", (mhz - 2407) / 5),
        5935 => ("6 GHz", 2),
        >= 5955 and <= 7115 => ("6 GHz", (mhz - 5950) / 5),
        >= 5000 and <= 5895 => ("5 GHz", (mhz - 5000) / 5),
        _ => ("Unknown", 0)
    };

    /// <summary>Compares primary channels only; channel width is not read, so wide-channel overlap can be missed.</summary>
    public static IReadOnlyList<string> Analyze(WifiLink link, IReadOnlyList<AccessPoint> networks)
    {
        var findings = new List<string>();
        var mine = networks.FirstOrDefault(a => a.Bssid == link.Bssid);
        if (mine is null) return new[] { "The connected access point is not in the scan results; scan again." };
        int sharing = networks.Count(a => a.Bssid != mine.Bssid && a.Band == mine.Band && a.Rssi >= -80 &&
            (mine.Band == "2.4 GHz" ? Math.Abs(a.Channel - mine.Channel) < 5 : a.Channel == mine.Channel));
        if (sharing > 0) findings.Add($"{sharing} nearby network(s) overlap channel {mine.Channel}. Try a quieter channel in the router.");
        if (mine.Band == "2.4 GHz") findings.Add("Connected on 2.4 GHz. Use 5 or 6 GHz if the signal allows.");
        if (mine.Band == "5 GHz" && mine.Channel is >= 52 and <= 144)
            findings.Add($"Channel {mine.Channel} is DFS: radar detection can force the router to move and drop packets.");
        if (mine.Rssi < -67) findings.Add($"Weak signal ({mine.Rssi} dBm). Move closer or use Ethernet.");
        return findings;
    }

    /// <summary>Flags signal drops, rate collapses and roams, and says whether a jitter spike happened nearby.</summary>
    public static IReadOnlyList<string> DetectDrops(IReadOnlyList<WifiLink> samples,
        IReadOnlyList<DateTime> jitterSpikes, TimeSpan window)
    {
        var findings = new List<string>();
        foreach (var group in samples.GroupBy(s => s.Interface))
        {
            var ordered = group.OrderBy(s => s.Time).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                WifiLink before = ordered[i - 1], now = ordered[i];
                var events = new List<string>();
                if (before.Bssid != now.Bssid) events.Add("roamed to another access point");
                else if (before.Channel is { } a && now.Channel is { } b && a != b) events.Add($"channel moved {a} to {b}");
                if (now.Rssi - before.Rssi <= -10) events.Add($"signal fell {before.Rssi} to {now.Rssi} dBm");
                if (now.TxMbps < before.TxMbps / 2) events.Add($"Tx rate fell {before.TxMbps:0} to {now.TxMbps:0} Mbps");
                if (now.RxMbps < before.RxMbps / 2) events.Add($"Rx rate fell {before.RxMbps:0} to {now.RxMbps:0} Mbps");
                if (events.Count == 0) continue;
                bool spike = jitterSpikes.Any(t => (t - now.Time).Duration() <= window);
                findings.Add($"{now.Time:HH:mm:ss} {string.Join(", ", events)}{(spike ? " (jitter spike at the same time)" : "")}.");
            }
        }
        return findings;
    }

    private static T WithHandle<T>(Func<IntPtr, T> use)
    {
        Check(WlanOpenHandle(2, IntPtr.Zero, out _, out var handle));
        try { return use(handle); }
        finally { WlanCloseHandle(handle, IntPtr.Zero); }
    }

    private static void Check(uint code)
    {
        if (code == 0) return;
        if (code == 5) throw new UnauthorizedAccessException("Windows blocked Wi-Fi details. Turn on Location in Settings > Privacy & security.");
        throw new Win32Exception((int)code); // includes a stopped WLAN AutoConfig service
    }

    private static List<Guid> Interfaces(IntPtr handle)
    {
        Check(WlanEnumInterfaces(handle, IntPtr.Zero, out var list));
        try
        {
            var ids = new List<Guid>();
            for (int i = 0, count = Marshal.ReadInt32(list); i < count; i++)
                ids.Add(Marshal.PtrToStructure<Guid>(list + 8 + i * InterfaceInfoSize));
            return ids;
        }
        finally { WlanFreeMemory(list); }
    }

    private static List<AccessPoint> BssList(IntPtr handle, Guid id)
    {
        Check(WlanGetNetworkBssList(handle, ref id, IntPtr.Zero, AnyBssType, false, IntPtr.Zero, out var list));
        try
        {
            var found = new List<AccessPoint>();
            for (int i = 0, count = Marshal.ReadInt32(list, 4); i < count; i++)
            {
                IntPtr entry = list + 8 + i * BssEntrySize;
                int mhz = Marshal.ReadInt32(entry, 92) / 1000;
                var (band, channel) = ChannelOf(mhz);
                found.Add(new(Ssid(entry, 0), Mac(entry, 40), Marshal.ReadInt32(entry, 56), mhz, band, channel));
            }
            return found;
        }
        finally { WlanFreeMemory(list); }
    }

    private static string Ssid(IntPtr data, int offset)
    {
        var bytes = new byte[Math.Clamp(Marshal.ReadInt32(data, offset), 0, 32)];
        Marshal.Copy(data + offset + 4, bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string Mac(IntPtr data, int offset)
    {
        var bytes = new byte[6];
        Marshal.Copy(data + offset, bytes, 0, 6);
        return Convert.ToHexString(bytes);
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiated, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(IntPtr handle, ref Guid id, IntPtr ssid, IntPtr ieData, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetNetworkBssList(IntPtr handle, ref Guid id, IntPtr ssid, int bssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr handle, ref Guid id, int opCode, IntPtr reserved,
        out uint size, out IntPtr data, IntPtr valueType);
}
