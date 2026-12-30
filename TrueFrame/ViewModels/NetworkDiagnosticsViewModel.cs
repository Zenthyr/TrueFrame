using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>
/// Network checks that change no Windows settings. A path trace to a listed target adds one record to the local
/// route history. One test runs at a time.
/// </summary>
public sealed class NetworkDiagnosticsViewModel : ObservableObject
{
    private readonly PingAndPacketLossMonitor _monitor = new();
    private readonly DnsBenchmarkService _dns = new();
    private readonly WifiService _wifi;
    private readonly UiText _text;
    private readonly RouteHistoryService _history;
    private readonly PrivilegeService _privileges;
    private string _routerWan = "";
    private CancellationTokenSource? _running;
    private string _target = "1.1.1.1";
    private string _report = "";

    public NetworkDiagnosticsViewModel(WifiService wifi, UiText text, RouteHistoryService history,
        PrivilegeService privileges)
    {
        _history = history;
        _privileges = privileges;
        _wifi = wifi;
        _text = text;
        Targets = PingAndPacketLossMonitor.Hubs.Select(h => h.Host).Prepend("1.1.1.1").ToList();
        PingCommand = Command(PingAsync);
        PathCommand = Command(PathAsync, heavy: true);
        MtuCommand = Command(MtuAsync, heavy: true);
        BufferbloatCommand = Command(BufferbloatAsync, heavy: true);
        DnsCommand = Command(DnsAsync, heavy: true);
        WifiCommand = Command(WifiAsync);
        NatCommand = Command(NatAsync);
        HistoryCommand = Command(HistoryAsync);
        CancelCommand = new RelayCommand(() => _running?.Cancel(), () => _running is not null);
    }

    public IReadOnlyList<string> Targets { get; }
    public string Target { get => _target; set => SetProperty(ref _target, value); }
    public string RouterWan { get => _routerWan; set => SetProperty(ref _routerWan, value ?? ""); }
    public string Report { get => _report; private set => SetProperty(ref _report, value); }

    public IAsyncRelayCommand PingCommand { get; }
    public IAsyncRelayCommand PathCommand { get; }
    public IAsyncRelayCommand MtuCommand { get; }
    public IAsyncRelayCommand BufferbloatCommand { get; }
    public IAsyncRelayCommand DnsCommand { get; }
    public IAsyncRelayCommand WifiCommand { get; }
    public IAsyncRelayCommand NatCommand { get; }
    public IAsyncRelayCommand HistoryCommand { get; }
    public IRelayCommand CancelCommand { get; }

    public string Heading => _text["ui.net.heading"];
    public string Note => _text["ui.net.note"];
    public string TargetLabel => _text["ui.net.target"];
    public string PingText => _text["ui.net.ping"];
    public string PathText => _text["ui.net.path"];
    public string MtuText => _text["ui.net.mtu"];
    public string BufferbloatText => _text["ui.net.bufferbloat"];
    public string DnsText => _text["ui.net.dns"];
    public string WifiText => _text["ui.net.wifi"];
    public string WanLabel => _text["ui.net.wan"];
    public string NatText => _text["ui.net.nat"];
    public string HistoryText => _text["ui.net.history"];
    public string CancelText => _text["ui.batch.cancel"];

    /// <summary>A running game, so heavy tests can stay out of its way.</summary>
    public Func<string?> RunningGame { get; set; } = () => null;

    private IAsyncRelayCommand Command(Func<CancellationToken, Task> test, bool heavy = false) =>
        new AsyncRelayCommand(() => RunAsync(test, heavy), () => _running is null);

    private async Task RunAsync(Func<CancellationToken, Task> test, bool heavy)
    {
        if (_running is not null) return;
        using var source = _running = new CancellationTokenSource();
        Refresh();
        Report = _text["ui.net.running"];
        try
        {
            if (!heavy) await test(source.Token);
            else if (await GameGuard.RunAsync(RunningGame, source, test) is { } game)
                Report = string.Format(_text["ui.game.paused"], game);
        }
        catch (OperationCanceledException) { Report = _text["ui.net.cancelled"]; }
        catch (Exception ex) { Report = _text["ui.net.failed"] + " " + ex.Message; }
        finally
        {
            _running = null;
            Refresh();
        }
    }

    private void Refresh()
    {
        foreach (var command in new[] { PingCommand, PathCommand, MtuCommand, BufferbloatCommand, DnsCommand, WifiCommand,
            NatCommand, HistoryCommand })
            command.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private async Task<IPAddress> ResolveAsync(CancellationToken token)
    {
        var host = Target.Trim();
        return await PingAndPacketLossMonitor.ResolveAsync(host, AddressFamily.InterNetwork, token)
            ?? throw new InvalidOperationException(_text["ui.net.unresolved"] + " " + host);
    }

    private static string Stats(ProbeStats s) =>
        $"sent {s.Sent}, received {s.Received}, loss {s.LossPercent:0.#}%, " +
        $"min/avg/max {Ms(s.Min)}/{Ms(s.Avg)}/{Ms(s.Max)} ms, jitter {Ms(s.Jitter)} ms";

    private static string Ms(double? value) => value?.ToString("0.#") ?? "-";

    private async Task PingAsync(CancellationToken token)
    {
        var address = await ResolveAsync(token);
        var samples = await _monitor.SampleAsync(address, 50, TimeSpan.FromMilliseconds(200), token);
        var stats = PingAndPacketLossMonitor.Summarize(samples.Select(s => s.RoundTripMs).ToList());
        var spikes = PingAndPacketLossMonitor.SpikeTimes(samples);
        Report = $"{address}{Environment.NewLine}{Stats(stats)}{Environment.NewLine}" +
            $"Spikes or lost replies: {spikes.Count}" +
            string.Concat(spikes.Select(t => $"{Environment.NewLine}  {t:HH:mm:ss}"));
    }

    private async Task PathAsync(CancellationToken token)
    {
        var wan = ParseWan();
        var target = Target.Trim();
        var address = await ResolveAsync(token);
        static string Table(IReadOnlyList<Hop> hops) => string.Join(Environment.NewLine, hops.Select(h =>
            $"{h.Number,2}  {h.Address?.ToString() ?? "*",-15}  loss {h.Stats.LossPercent,5:0.#}%  avg {Ms(h.Stats.Avg),6} ms"));
        var progress = new Progress<IReadOnlyList<Hop>>(hops =>
        {
            if (!token.IsCancellationRequested) Report = Table(hops);
        });
        var result = await _monitor.TraceAsync(address, progress: progress, token: token);
        var text = Table(result) + Environment.NewLine + Environment.NewLine + PingAndPacketLossMonitor.Diagnose(result);
        token.ThrowIfCancellationRequested();
        Report = text + Environment.NewLine + Environment.NewLine + await SaveRouteAsync(target, result, wan);
    }

    /// <summary>Only listed targets are saved, so a host name the user typed is never written to disk.</summary>
    private async Task<string> SaveRouteAsync(string target, IReadOnlyList<Hop> hops, IPAddress? wan)
    {
        var region = target == "1.1.1.1" ? "Cloudflare 1.1.1.1" : PingAndPacketLossMonitor.Hubs
            .FirstOrDefault(h => h.Host.Equals(target, StringComparison.OrdinalIgnoreCase))?.Region;
        if (region is null) return _text["ui.net.history.custom"];
        // An unanswered target may only be ignoring ping, so it is not recorded as 100% loss.
        if (hops.Count == 0 || !hops[^1].Destination) return _text["ui.net.history.not_reached"];
        if (!_privileges.CanWritePerUser) return _text["ui.net.history.readonly"];
        try
        {
            var publicWan = wan is not null && RouteHistoryService.IsPublic(wan) ? wan : null;
            var record = await Task.Run(() => _history.Record(region, hops, publicWan));
            return $"{_text["ui.net.history.saved"]} {record.Region}, {record.Prefix}";
        }
        catch (Exception ex) { return _text["ui.net.history.failed"] + " " + ex.Message; }
    }

    private IPAddress? ParseWan()
    {
        var value = RouterWan.Trim();
        if (value.Length == 0) return null;
        if (value.Split('.').Length == 4 && IPAddress.TryParse(value, out var address) &&
            address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            // 0.x, loopback, link-local and multicast mean the router has no usable WAN address.
            if (!(b[0] is 0 or 127 || b[0] >= 224 || (b[0] == 169 && b[1] == 254))) return address;
        }
        throw new InvalidOperationException(_text["ui.net.wan.invalid"]);
    }

    private async Task NatAsync(CancellationToken token)
    {
        var wan = ParseWan();
        IReadOnlyList<Hop> hops = Array.Empty<Hop>();
        if (wan is null)
        {
            var target = IPAddress.Parse("1.1.1.1");
            hops = await _monitor.TraceAsync(target, rounds: 3, token: token);
        }
        Report = string.Join(Environment.NewLine, NatDiagnostics.Analyze(hops, wan));
    }

    private async Task HistoryAsync(CancellationToken token)
    {
        var rows = await Task.Run(() => _history.Summaries(), token);
        if (rows.Count == 0)
        {
            Report = _text["ui.net.history.empty"];
            return;
        }
        var text = new StringBuilder().AppendLine(_text["ui.net.history.header"]).AppendLine();
        foreach (var row in rows)
        {
            text.AppendLine($"{row.Region} | {row.Prefix} | n={row.Samples} | {Ms(row.MedianMs)} ms | {row.LossPercent:0.#}%");
            if (row.EveningCongestion) text.AppendLine("  " + _text["ui.net.history.congested"]);
        }
        Report = text.ToString();
    }

    private async Task MtuAsync(CancellationToken token)
    {
        var result = await _monitor.FindMtuAsync(await ResolveAsync(token), token);
        Report = $"MTU: {result.Mtu?.ToString() ?? "-"}{Environment.NewLine}{result.Advice}";
    }

    private async Task BufferbloatAsync(CancellationToken token)
    {
        if (MessageBox.Show(_text["ui.net.bufferbloat.confirm"], _text["ui.net.bufferbloat"], MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            Report = _text["ui.net.cancelled"];
            return;
        }
        var report = await new BufferbloatService(_monitor).RunAsync(token);
        var text = new StringBuilder()
            .AppendLine($"Grade: {report.Grade}")
            .AppendLine($"Idle: {Stats(report.Idle)}")
            .AppendLine($"Download: {report.Download.Mbps:0.#} Mbps, +{report.Download.AddedMs:0} ms")
            .AppendLine($"Upload: {report.Upload.Mbps:0.#} Mbps, +{report.Upload.AddedMs:0} ms")
            .AppendLine();
        foreach (var line in BufferbloatService.Advise(report.Download, report.Upload)) text.AppendLine(line);
        Report = text.ToString();
    }

    private async Task DnsAsync(CancellationToken token)
    {
        var results = await _dns.RunAsync(token: token);
        Report = string.Join(Environment.NewLine, results.Select(r =>
            $"{r.Name} ({r.Server}): {Stats(r.Stats)}"));
    }

    private async Task WifiAsync(CancellationToken token)
    {
        var links = await Task.Run(() => _wifi.ReadLinks(), token);
        if (links.Count == 0)
        {
            Report = _text["ui.net.no_wifi"];
            return;
        }
        var networks = await _wifi.ScanAsync(token);
        var text = new StringBuilder();
        foreach (var link in links)
        {
            text.AppendLine($"{link.Ssid}: signal {link.SignalQuality}%");
            foreach (var finding in WifiService.Analyze(link, networks)) text.AppendLine("  " + finding);
        }
        Report = text.ToString();
    }
}
