using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace TrueFrame.Services;

public sealed record DnsResult(string Name, IPAddress Server, ProbeStats Stats);

/// <summary>
/// Times real UDP DNS queries. It never changes the DNS server. There is no Winsock reset: it cannot be
/// undone from a snapshot.
/// </summary>
public sealed class DnsBenchmarkService
{
    private static readonly string[] Domains = { "google.com", "cloudflare.com", "microsoft.com", "steampowered.com", "riotgames.com" };

    public static IReadOnlyList<(string Name, IPAddress Server)> Servers()
    {
        var servers = new List<(string, IPAddress)>
        {
            ("Cloudflare", IPAddress.Parse("1.1.1.1")), ("Google", IPAddress.Parse("8.8.8.8")),
            ("Quad9", IPAddress.Parse("9.9.9.9"))
        };
        var current = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().DnsAddresses)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct();
        foreach (var address in current)
            if (servers.All(s => !s.Item2.Equals(address))) servers.Add(("Current (ISP or router)", address));
        return servers;
    }

    public async Task<IReadOnlyList<DnsResult>> RunAsync(int rounds = 4, CancellationToken token = default)
    {
        var results = new List<DnsResult>();
        foreach (var (name, server) in Servers())
        {
            var times = new List<double?>();
            for (int round = 0; round < rounds; round++)
                foreach (var domain in Domains)
                    times.Add(await QueryAsync(server, domain, token).ConfigureAwait(false));
            results.Add(new(name, server, PingAndPacketLossMonitor.Summarize(times)));
        }
        return results.OrderBy(r => r.Stats.LossPercent).ThenBy(r => r.Stats.Avg ?? double.MaxValue).ToList();
    }

    private static async Task<double?> QueryAsync(IPAddress server, string domain, CancellationToken token)
    {
        ushort id = (ushort)Random.Shared.Next(ushort.MaxValue);
        var query = BuildQuery(id, domain);
        using var udp = new UdpClient(server.AddressFamily);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1500);
        try
        {
            udp.Connect(server, 53);
            var watch = Stopwatch.StartNew();
            await udp.SendAsync(query, timeout.Token).ConfigureAwait(false);
            var reply = (await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false)).Buffer;
            return IsAnswer(reply, id) ? watch.Elapsed.TotalMilliseconds : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    /// <summary>A recursive A-record query.</summary>
    public static byte[] BuildQuery(ushort id, string domain)
    {
        using var packet = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1);
        packet.Write(header);
        foreach (var label in domain.Split('.'))
        {
            if (label.Length is 0 or > 63) throw new ArgumentException("Invalid domain name.", nameof(domain));
            packet.WriteByte((byte)label.Length);
            packet.Write(Encoding.ASCII.GetBytes(label));
        }
        packet.Write(new byte[] { 0, 0, 1, 0, 1 }); // root, type A, class IN
        return packet.ToArray();
    }

    /// <summary>Matching id, response bit set, no error code.</summary>
    public static bool IsAnswer(byte[] reply, ushort id) => reply.Length >= 12 &&
        BinaryPrimitives.ReadUInt16BigEndian(reply) == id && (reply[2] & 0x80) != 0 && (reply[3] & 0x0F) == 0;

    /// <summary>Clears the resolver cache; names are looked up again, so there is nothing to restore.</summary>
    public async Task FlushCacheAsync(CancellationToken token = default)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/flushdns")
        { UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ipconfig did not start.");
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"ipconfig /flushdns failed ({process.ExitCode}).");
    }
}
