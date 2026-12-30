using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TrueFrame.Services;

public sealed record RouteRecord(DateTime Time, string Prefix, string Region, double? AvgMs, double LossPercent);
public sealed record RouteSummary(string Prefix, string Region, int Samples, double? MedianMs, double LossPercent,
    bool EveningCongestion);

/// <summary>
/// Local ping history per ISP prefix. Only a truncated prefix is stored, never a full address. Nothing is
/// uploaded and no "what is my IP" service is called.
/// </summary>
public sealed class RouteHistoryService(string userDirectory)
{
    private const int MaxRecords = 5000;
    private readonly string _file = Path.Combine(userDirectory, "route-history.json");
    private readonly object _gate = new();

    /// <summary>
    /// publicIp is what the user typed from the router page. Without it, the first public hop is used, which
    /// identifies the ISP's side of the link rather than the user's own address block.
    /// </summary>
    public RouteRecord Record(string region, IReadOnlyList<Hop> hops, IPAddress? publicIp = null)
    {
        if (hops.Count == 0) throw new ArgumentException("The trace is empty.", nameof(hops));
        var source = publicIp ?? hops.Select(h => h.Address).FirstOrDefault(a => a is not null && IsPublic(a));
        var prefix = source is null ? "unknown" : (publicIp is null ? "hop " : "") + Prefix(source);
        var end = hops[^1];
        var record = new RouteRecord(DateTime.Now, prefix, region,
            end.Destination ? end.Stats.Avg : null, end.Destination ? end.Stats.LossPercent : 100);
        lock (_gate)
        {
            var all = Load();
            all.Add(record);
            if (all.Count > MaxRecords) all.RemoveRange(0, all.Count - MaxRecords);
            Directory.CreateDirectory(userDirectory);
            SnapshotPolicy.RejectLinks(userDirectory, _file, _file + ".tmp");
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(all));
            File.Move(_file + ".tmp", _file, true);
        }
        return record;
    }

    /// <summary>Saved samples, for charts.</summary>
    public IReadOnlyList<RouteRecord> Records()
    {
        lock (_gate) return Load().ToList();
    }

    public IReadOnlyList<RouteSummary> Summaries()
    {
        lock (_gate) return Summarize(Load());
    }

    /// <summary>Evening is 19:00-23:59. Pings cannot say which submarine cable is at fault.</summary>
    public static IReadOnlyList<RouteSummary> Summarize(IReadOnlyList<RouteRecord> records) => records
        .GroupBy(r => (r.Prefix, r.Region))
        .Select(g =>
        {
            static double? Median(IEnumerable<RouteRecord> set)
            {
                var values = set.Select(r => r.AvgMs).OfType<double>().Order().ToList();
                return values.Count == 0 ? null : values[values.Count / 2];
            }
            var evening = g.Where(r => r.Time.Hour >= 19).ToList();
            var other = g.Where(r => r.Time.Hour < 19).ToList();
            double? late = Median(evening), rest = Median(other);
            bool congested = evening.Count >= 3 && other.Count >= 3 && late - rest >= 20 && late >= rest * 1.3;
            return new RouteSummary(g.Key.Prefix, g.Key.Region, g.Count(), Median(g), g.Average(r => r.LossPercent), congested);
        })
        .OrderBy(s => s.Region).ThenBy(s => s.LossPercent).ThenBy(s => s.MedianMs ?? double.MaxValue).ToList();

    public static string Prefix(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        bool v4 = address.AddressFamily == AddressFamily.InterNetwork;
        for (int i = v4 ? 3 : 6; i < bytes.Length; i++) bytes[i] = 0;
        return new IPAddress(bytes) + (v4 ? "/24" : "/48");
    }

    /// <summary>False for private, loopback, link-local and carrier-grade NAT addresses.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (b[0] & 0xE0) == 0x20;
        return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                 (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }

    // A corrupt file throws rather than being overwritten.
    private List<RouteRecord> Load() => File.Exists(_file)
        ? JsonSerializer.Deserialize<List<RouteRecord>>(File.ReadAllText(_file)) ?? new()
        : new();
}
