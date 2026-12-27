using System.IO;
using System.Net;
using System.Net.Http;

namespace TrueFrame.Services;

public sealed record LoadResult(ProbeStats Latency, double Mbps, double AddedMs, string Grade);
public sealed record BufferbloatReport(ProbeStats Idle, LoadResult Download, LoadResult Upload, string Grade,
    IReadOnlyList<string> Advice);

/// <summary>
/// Latency under load against Cloudflare's speed-test endpoints (verify). Runs only when the user starts it and
/// can use up to 500 MB per direction, so warn on metered links. Changes nothing on the PC or router.
/// </summary>
public sealed class BufferbloatService(PingAndPacketLossMonitor monitor)
{
    private const string DownUrl = "https://speed.cloudflare.com/__down?bytes=25000000";
    private const string UpUrl = "https://speed.cloudflare.com/__up";
    private const long ByteCap = 500_000_000;
    private const int Streams = 6;
    private static readonly IPAddress Target = IPAddress.Parse("1.1.1.1");
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RampUp = TimeSpan.FromSeconds(2);

    public async Task<BufferbloatReport> RunAsync(CancellationToken token = default)
    {
        var idleSamples = await monitor.SampleAsync(Target, 25, Interval, token).ConfigureAwait(false);
        var idle = PingAndPacketLossMonitor.Summarize(idleSamples.Select(s => s.RoundTripMs).ToList());
        if (idle.Avg is not { } baseline) throw new InvalidOperationException("The ping target did not answer.");

        var down = await LoadedAsync(false, baseline, token).ConfigureAwait(false);
        var up = await LoadedAsync(true, baseline, token).ConfigureAwait(false);
        var grade = Grade(Math.Max(down.AddedMs, up.AddedMs));
        return new(idle, down, up, grade, Advise(down, up));
    }

    private async Task<LoadResult> LoadedAsync(bool upload, double baseline, CancellationToken token)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        long total = 0;
        string? failure = null;
        var start = DateTime.Now;
        var payload = new byte[1_000_000];

        async Task Stream()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (!stop.IsCancellationRequested && Interlocked.Read(ref total) < ByteCap)
                {
                    if (upload)
                    {
                        using var body = new ByteArrayContent(payload);
                        using var response = await http.PostAsync(UpUrl, body, stop.Token).ConfigureAwait(false);
                        response.EnsureSuccessStatusCode();
                        Interlocked.Add(ref total, payload.Length);
                    }
                    else
                    {
                        using var response = await http.GetAsync(DownUrl, HttpCompletionOption.ResponseHeadersRead, stop.Token)
                            .ConfigureAwait(false);
                        response.EnsureSuccessStatusCode();
                        using var content = await response.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
                        int read;
                        while (Interlocked.Read(ref total) < ByteCap &&
                               (read = await content.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) > 0)
                            Interlocked.Add(ref total, read);
                    }
                }
            }
            catch (OperationCanceledException) { } // the measurement ended, or the request timed out
            catch (Exception ex) when (ex is HttpRequestException or IOException) { failure = ex.Message; }
        }

        var streams = Enumerable.Range(0, Streams).Select(_ => Stream()).ToArray();
        var all = Task.WhenAll(streams);
        DateTime end;
        long bytes;
        IReadOnlyList<PingSample> samples;
        try
        {
            var sampling = monitor.SampleAsync(Target, 50, Interval, stop.Token);
            var first = await Task.WhenAny(sampling, all).ConfigureAwait(false);
            // If the load ended early, latency after that point is idle latency and is not counted.
            end = first == all ? DateTime.Now : DateTime.MaxValue;
            samples = await sampling.ConfigureAwait(false);
            if (end == DateTime.MaxValue) end = DateTime.Now;
            bytes = Interlocked.Read(ref total);
        }
        finally
        {
            stop.Cancel();
            await all.ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();

        var during = samples.Where(s => s.Time >= start + RampUp && s.Time <= end).Select(s => s.RoundTripMs).ToList();
        var stats = PingAndPacketLossMonitor.Summarize(during);
        if (bytes == 0 || stats.Avg is not { } loaded || stats.Received < 5)
            throw new InvalidOperationException(
                $"The {(upload ? "upload" : "download")} test could not load the link long enough. {failure}".Trim());
        double mbps = bytes * 8 / 1e6 / (end - start).TotalSeconds;
        double added = Math.Max(0, loaded - baseline);
        return new(stats, mbps, added, Grade(added));
    }

    public static string Grade(double addedMs) => addedMs switch
    {
        < 5 => "A+",
        < 30 => "A",
        < 60 => "B",
        < 200 => "C",
        < 400 => "D",
        _ => "F"
    };

    /// <summary>SQM shaper targets at 90-95% of the measured rate, in kbit/s as OpenWrt expects.</summary>
    public static IReadOnlyList<string> Advise(LoadResult down, LoadResult up)
    {
        if (Math.Max(down.AddedMs, up.AddedMs) < 30)
            return new[] { "Latency stays low under load. SQM is unlikely to help." };
        static string Range(double mbps) => $"{mbps * 900:0}-{mbps * 950:0} kbit/s";
        return new[]
        {
            "Enable SQM on the router (OpenWrt: luci-app-sqm, cake with piece_of_cake.qos).",
            $"Download (ingress) shaper: {Range(down.Mbps)}.",
            $"Upload (egress) shaper: {Range(up.Mbps)}.",
            "Set the link-layer overhead for your line type (PPPoE, VLAN, DOCSIS or DSL), then run this test again.",
            "Measure over Ethernet: Wi-Fi can be the bottleneck and give a wrong rate. The measured rate covers six streams and may be below line rate."
        };
    }
}
