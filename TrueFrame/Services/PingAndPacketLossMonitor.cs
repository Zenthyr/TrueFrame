using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TrueFrame.Services;

/// <summary>A null RoundTripMs means the probe was lost.</summary>
public sealed record PingSample(DateTime Time, double? RoundTripMs);
public sealed record ProbeStats(int Sent, int Received, double LossPercent, double? Min, double? Avg, double? Max, double? Jitter);
public sealed record Hop(int Number, IPAddress? Address, ProbeStats Stats, bool Destination);
public sealed record Hub(string Region, string Host);
public sealed record FamilyRace(ProbeStats? IPv4, ProbeStats? IPv6, string Verdict);
public sealed record ReorderResult(int Received, int Reordered, ProbeStats Stats);
public sealed record MtuResult(int? Mtu, string Advice);

/// <summary>
/// User-mode network probes; no admin needed and nothing on the PC is changed. Traffic goes only to the chosen
/// target, and only when the user starts a test.
/// </summary>
public sealed class PingAndPacketLossMonitor
{
    private const int TimeoutMs = 1000;
    private const int HeaderBytes = 28; // IPv4 + ICMP

    /// <summary>Cloud endpoints near common game regions. They are not game servers and may ignore ping.</summary>
    public static readonly IReadOnlyList<Hub> Hubs = new[]
    {
        new Hub("Singapore", "dynamodb.ap-southeast-1.amazonaws.com"),
        new Hub("Hong Kong", "dynamodb.ap-east-1.amazonaws.com"),
        new Hub("Tokyo", "dynamodb.ap-northeast-1.amazonaws.com"),
        new Hub("Frankfurt", "dynamodb.eu-central-1.amazonaws.com"),
        new Hub("US-East", "dynamodb.us-east-1.amazonaws.com")
    };

    public static async Task<IPAddress?> ResolveAsync(string host, AddressFamily family, CancellationToken token = default)
    {
        try { return (await Dns.GetHostAddressesAsync(host, family, token).ConfigureAwait(false)).FirstOrDefault(); }
        catch (SocketException) { return null; }
    }

    /// <summary>Times with a stopwatch: Windows reports 0 ms for TTL-expired replies.</summary>
    private static async Task<(IPStatus Status, IPAddress? From, double Ms)> ProbeAsync(
        IPAddress target, int ttl, int payload, bool dontFragment)
    {
        using var ping = new Ping();
        var watch = Stopwatch.StartNew();
        try
        {
            var reply = await ping.SendPingAsync(target, TimeoutMs, new byte[payload],
                new PingOptions(ttl, dontFragment)).ConfigureAwait(false);
            return (reply.Status, reply.Address, watch.Elapsed.TotalMilliseconds);
        }
        catch (PingException) { return (IPStatus.Unknown, null, 0); }
    }

    public async Task<IReadOnlyList<PingSample>> SampleAsync(IPAddress target, int count, TimeSpan interval,
        CancellationToken token = default)
    {
        var samples = new List<PingSample>(count);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var time = DateTime.Now;
            var probe = await ProbeAsync(target, 128, 32, false).ConfigureAwait(false);
            samples.Add(new(time, probe.Status == IPStatus.Success ? probe.Ms : null));
            await Task.Delay(interval, token).ConfigureAwait(false);
        }
        return samples;
    }

    public static ProbeStats Summarize(IReadOnlyList<double?> times)
    {
        var got = times.OfType<double>().ToList();
        double loss = times.Count == 0 ? 0 : 100.0 * (times.Count - got.Count) / times.Count;
        double? jitter = got.Count < 2 ? null : got.Zip(got.Skip(1), (a, b) => Math.Abs(b - a)).Average();
        return got.Count == 0 ? new(times.Count, 0, loss, null, null, null, null)
            : new(times.Count, got.Count, loss, got.Min(), got.Average(), got.Max(), jitter);
    }

    /// <summary>Lost probes and round trips well above the median; feeds the Wi-Fi drop correlation.</summary>
    public static IReadOnlyList<DateTime> SpikeTimes(IReadOnlyList<PingSample> samples)
    {
        var got = samples.Select(s => s.RoundTripMs).OfType<double>().Order().ToList();
        double limit = got.Count == 0 ? double.MaxValue : got[got.Count / 2] + Math.Max(20, got[got.Count / 2] * 0.5);
        return samples.Where(s => s.RoundTripMs is null || s.RoundTripMs > limit).Select(s => s.Time).ToList();
    }

    /// <summary>MTR-style: every hop is probed once per round. progress receives the table after each round.</summary>
    public async Task<IReadOnlyList<Hop>> TraceAsync(IPAddress target, int rounds = 20, int maxHops = 30,
        IProgress<IReadOnlyList<Hop>>? progress = null, CancellationToken token = default)
    {
        var times = Enumerable.Range(0, maxHops).Select(_ => new List<double?>()).ToArray();
        var addresses = new IPAddress?[maxHops];
        int last = maxHops, destination = -1;
        IReadOnlyList<Hop> table = Array.Empty<Hop>();
        for (int round = 0; round < rounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var pending = new List<Task<(IPStatus Status, IPAddress? From, double Ms)>>();
            for (int ttl = 1; ttl <= last; ttl++)
            {
                pending.Add(ProbeAsync(target, ttl, 32, false));
                await Task.Delay(30, token).ConfigureAwait(false); // pacing limits ICMP rate limiting
            }
            var replies = await Task.WhenAll(pending).ConfigureAwait(false);
            for (int i = 0; i < replies.Length; i++)
            {
                bool answered = replies[i].Status is IPStatus.Success or IPStatus.TtlExpired or IPStatus.TimeExceeded;
                times[i].Add(answered ? replies[i].Ms : null);
                if (answered) addresses[i] = replies[i].From;
                if (replies[i].Status == IPStatus.Success && (destination < 0 || i < destination)) destination = i;
            }
            if (destination >= 0) last = destination + 1;
            table = Enumerable.Range(0, last)
                .Select(i => new Hop(i + 1, addresses[i], Summarize(times[i]), i == destination)).ToList();
            progress?.Report(table);
            await Task.Delay(500, token).ConfigureAwait(false);
        }
        return table;
    }

    /// <summary>Loss at a middle hop that does not continue to the end is usually ICMP rate limiting.</summary>
    public static string Diagnose(IReadOnlyList<Hop> hops)
    {
        if (hops.Count == 0 || !hops[^1].Destination)
            return "The target did not answer ping; per-hop loss cannot be judged.";
        var end = hops[^1].Stats;
        if (end.LossPercent >= 2)
        {
            int start = hops.Count - 1;
            while (start > 0 && hops[start - 1].Stats.LossPercent >= 2) start--;
            var where = start == 0 ? "at the first hop (your Wi-Fi, cable or router)"
                : $"from hop {start + 1} ({hops[start].Address?.ToString() ?? "no reply"})";
            return $"{end.LossPercent:0.#}% loss reaches the target, starting {where}.";
        }
        var jumps = hops.Zip(hops.Skip(1), (a, b) => (Hop: b, Rise: b.Stats.Avg - a.Stats.Avg))
            .Where(j => j.Rise > 40).ToList();
        if (jumps.Count == 0) return "No end-to-end loss and no large latency step.";
        var worst = jumps.MaxBy(j => j.Rise);
        return $"No end-to-end loss. Largest latency step (+{worst.Rise:0} ms) is at hop {worst.Hop.Number}; long-distance links add this normally.";
    }

    public async Task<FamilyRace> RaceAsync(string host, int count = 20, CancellationToken token = default)
    {
        async Task<ProbeStats?> Measure(AddressFamily family)
        {
            var address = await ResolveAsync(host, family, token).ConfigureAwait(false);
            if (address is null) return null;
            var samples = await SampleAsync(address, count, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
            return Summarize(samples.Select(s => s.RoundTripMs).ToList());
        }
        var v4 = await Measure(AddressFamily.InterNetwork).ConfigureAwait(false);
        var v6 = await Measure(AddressFamily.InterNetworkV6).ConfigureAwait(false);
        var verdict = v4?.Avg is not { } a || v6?.Avg is not { } b ? "Only one or neither family answered, so there is no comparison."
            : Math.Abs(a - b) < 5 ? "IPv4 and IPv6 are within 5 ms; leave both enabled."
            : $"{(a < b ? "IPv4" : "IPv6")} is {Math.Abs(a - b):0} ms faster to this host. Games choose their own family.";
        return new(v4, v6, verdict);
    }

    /// <summary>Approximate: counts replies that arrive after a later probe's reply by more than 5 ms.</summary>
    public async Task<ReorderResult> ReorderAsync(IPAddress target, int count = 100, CancellationToken token = default)
    {
        var clock = Stopwatch.StartNew();
        var pending = new List<Task<(double? Arrival, double? Ms)>>(count);
        async Task<(double? Arrival, double? Ms)> One()
        {
            var probe = await ProbeAsync(target, 128, 32, false).ConfigureAwait(false);
            return probe.Status == IPStatus.Success ? (clock.Elapsed.TotalMilliseconds, probe.Ms) : (null, null);
        }
        for (int i = 0; i < count; i++)
        {
            pending.Add(One());
            await Task.Delay(20, token).ConfigureAwait(false);
        }
        var results = await Task.WhenAll(pending).ConfigureAwait(false);
        return new(results.Count(r => r.Arrival is not null),
            CountReordered(results.Select(r => r.Arrival).ToList(), 5),
            Summarize(results.Select(r => r.Ms).ToList()));
    }

    /// <summary>Arrival times in send order.</summary>
    public static int CountReordered(IReadOnlyList<double?> arrivals, double toleranceMs)
    {
        int reordered = 0;
        double earliestLater = double.MaxValue;
        for (int i = arrivals.Count - 1; i >= 0; i--)
        {
            if (arrivals[i] is not { } time) continue;
            if (time - earliestLater > toleranceMs) reordered++;
            earliestLater = Math.Min(earliestLater, time);
        }
        return reordered;
    }

    /// <summary>Finds the largest IPv4 packet that passes with Don't Fragment set.</summary>
    public async Task<MtuResult> FindMtuAsync(IPAddress target, CancellationToken token = default)
    {
        if (target.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("The MTU audit needs an IPv4 address.", nameof(target));
        async Task<bool> Fits(int mtu)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var probe = await ProbeAsync(target, 128, mtu - HeaderBytes, true).ConfigureAwait(false);
                if (probe.Status == IPStatus.Success) return true;
                if (probe.Status == IPStatus.PacketTooBig) return false;
            }
            return false;
        }
        if (!await Fits(576).ConfigureAwait(false))
            return new(null, "The target does not answer ping, so the MTU cannot be measured. Try another target.");
        if (await Fits(1500).ConfigureAwait(false))
            return new(1500, "Path MTU is 1500. No change needed.");
        int low = 576, high = 1499;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (await Fits(middle).ConfigureAwait(false)) low = middle;
            else high = middle - 1;
        }
        var cause = low == 1492 ? " This is typical for PPPoE." : low < 1492 ? " A VPN, tunnel or VLAN may be in the path." : "";
        return new(low, $"Path MTU is {low}.{cause} Set the router's WAN MTU to {low}; test another target before changing it.");
    }
}
