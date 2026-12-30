using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record ReportRow(BenchmarkReport Report, bool Imported = false)
{
    public string Text => $"{Report.Taken.LocalDateTime:yyyy-MM-dd HH:mm}  {Report.Game}  {Report.Label}: " +
        $"{Report.Stats.AverageFps:0} FPS, 1% {Report.Stats.Low1Fps:0}, 0.1% {Report.Stats.Low01Fps:0}";
}

/// <summary>Benchmarks page: PresentMon captures, before/after comparison and DPC latency trace.</summary>
public sealed class BenchmarksViewModel : ObservableObject
{
    private readonly PresentMonBenchmarkService _benchmark;
    private readonly DpcLatencyService _dpc;
    private readonly SpikeCorrelatorService _spikes;
    private readonly SessionSummaryService _sessions;
    private string _spikeResult = "";
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly AntiCheatGuardService _guard = new();
    private readonly UiText _text;
    private CancellationTokenSource? _cancel;
    private ReportRow? _before, _after;
    private string _presentMon = "", _process = "", _label = "", _seconds = "60";
    private string _status = "", _comparison = "", _latency = "";
    private bool _busy;
    private readonly List<ReportRow> _imported = new(); // this session only; nothing is written
    private string? _driverGame;
    private string _driverStatus = "";
    private const long MaxCsvBytes = 100L * 1024 * 1024;

    public BenchmarksViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _benchmark = new PresentMonBenchmarkService(backup, privileges);
        _dpc = new DpcLatencyService(privileges);
        _spikes = new SpikeCorrelatorService(_benchmark, privileges, backup);
        _sessions = new SessionSummaryService(backup.UserStoreDirectory); // read only here
        _privileges = privileges;
        _tweakList = tweakList;
        _text = text;
        Bisect = new BisectViewModel(this, backup, privileges, tweakList, _benchmark, text);
        BrowseCommand = new RelayCommand(Browse);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => !_busy);
        RunTable = new CompareViewModel(text);
        DriverTable = new CompareViewModel(text);
        CaptureCommand = new AsyncRelayCommand(CaptureAsync, () => !_busy);
        TraceCommand = new AsyncRelayCommand(TraceAsync, () => !_busy && CanWrite);
        SpikeCommand = new AsyncRelayCommand(FindSpikesAsync, () => !_busy && CanTraceSpikes);
        CancelCommand = new RelayCommand(() => _cancel?.Cancel());
        UnlockCommand = new AsyncRelayCommand(() => ChangeAccessAsync(() =>
        {
            _benchmark.UnlockWithoutElevation(_guard.SafeMode);
            return _text["ui.bench.unlocked"];
        }), () => !_busy && CanWrite);
        LockCommand = new AsyncRelayCommand(() => ChangeAccessAsync(() =>
        {
            var errors = _benchmark.RevertUnlock();
            return errors.Count == 0 ? _text["ui.bench.locked"] : string.Join("; ", errors);
        }), () => !_busy && CanWrite);
    }

    public bool CanWrite => _privileges.CanWriteMachine;
    public bool IsBusy => _busy || Bisect.IsBusy;
    private bool CanTraceSpikes => CanWrite && _privileges.CanWritePerUser;
    public ObservableCollection<string> Sessions { get; } = new();
    public IAsyncRelayCommand SpikeCommand { get; }
    public string SpikeResult { get => _spikeResult; private set => SetProperty(ref _spikeResult, value); }
    public string SpikeText => _text["ui.bench.spike.run"];
    public string SpikeNote => _text["ui.bench.spike.note"];
    public string SessionsHeading => _text["ui.bench.sessions"];
    public string SessionsNote => _text["ui.bench.sessions.note"];
    public BisectViewModel Bisect { get; }
    public string LockReason => CanWrite ? "" : "\U0001F512 " + PrivilegeService.AdminRequired;
    public ObservableCollection<ReportRow> Reports { get; } = new();

    public string PresentMonPath { get => _presentMon; set => SetProperty(ref _presentMon, value); }
    public string ProcessName { get => _process; set => SetProperty(ref _process, value); }
    public string Label { get => _label; set => SetProperty(ref _label, value); }
    public string Seconds { get => _seconds; set => SetProperty(ref _seconds, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Comparison { get => _comparison; private set => SetProperty(ref _comparison, value); }
    public string Latency { get => _latency; private set => SetProperty(ref _latency, value); }
    public ReportRow? Before { get => _before; set { if (SetProperty(ref _before, value)) Compare(); } }
    public ReportRow? After { get => _after; set { if (SetProperty(ref _after, value)) Compare(); } }

    public IRelayCommand BrowseCommand { get; }
    public IAsyncRelayCommand ImportCommand { get; }
    public CompareViewModel RunTable { get; }
    public CompareViewModel DriverTable { get; }
    public ObservableCollection<string> DriverGames { get; } = new();
    public string? DriverGame { get => _driverGame; set { if (SetProperty(ref _driverGame, value)) CompareDrivers(); } }
    public string DriverStatus { get => _driverStatus; private set => SetProperty(ref _driverStatus, value); }
    public string ImportText => _text["ui.bench.import"];
    public string ImportTip => _text["ui.bench.import.tip"];
    public string DriversHeading => _text["ui.bench.drivers"];
    public string DriversNote => _text["ui.bench.drivers.note"];
    public string DriverGameText => _text["ui.bench.drivers.game"];
    public IAsyncRelayCommand CaptureCommand { get; }
    public IAsyncRelayCommand TraceCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand UnlockCommand { get; }
    public IAsyncRelayCommand LockCommand { get; }

    public string CaptureHeading => _text["ui.bench.capture"];
    public string CaptureNote => _text["ui.bench.capture.note"];
    public string BrowseText => _text["ui.bench.browse"];
    public string ProcessText => _text["ui.bench.process"];
    public string LabelText => _text["ui.bench.label"];
    public string SecondsText => _text["ui.bench.seconds"];
    public string CaptureText => _text["ui.bench.run"];
    public string CancelText => _text["ui.audit.cancel"];
    public string UnlockText => _text["ui.bench.unlock"];
    public string UnlockTip => _text["ui.bench.unlock.tip"];
    public string LockText => _text["ui.bench.lock"];
    public string CompareHeading => _text["ui.bench.compare"];
    public string BeforeText => _text["ui.bench.before"];
    public string AfterText => _text["ui.bench.after"];
    public string LatencyHeading => _text["ui.bench.dpc"];
    public string LatencyNote => _text["ui.bench.dpc.note"];
    public string TraceText => _text["ui.bench.dpc.run"];

    public void Show(string pageId)
    {
        if (pageId != "benchmarks" || _busy) return;
        Bisect.Load();
        Reload();
    }

    private void ReloadSessions()
    {
        Sessions.Clear();
        foreach (var s in _sessions.Load().Reverse())
        {
            var temp = s.AverageTemp is { } average && s.MaxTemp is { } max ? $"{average:0}/{max:0} °C" : "-";
            Sessions.Add($"{s.Started.LocalDateTime:yyyy-MM-dd HH:mm}  {s.Game}  {s.Duration.TotalMinutes:0} min  |  " +
                $"{_text["ui.bench.sessions.temp"]} {temp}  |  {_text["ui.bench.sessions.lost"]} {s.PingsLost}/{s.PingsSent}" +
                $"  |  {_text["ui.bench.sessions.bursts"]} {s.LossSpikes}");
        }
    }

    private async Task FindSpikesAsync()
    {
        var path = PresentMonPath.Trim();
        var process = ProcessName.Trim();
        if (path.Length == 0 || process.Length == 0 || !int.TryParse(Seconds.Trim(), out var seconds) || seconds <= 0)
        {
            Status = _text["ui.bench.missing"];
            return;
        }
        await RunAsync("ui.bench.capturing", async token =>
        {
            SpikeResult = "";
            var result = await Task.Run(() => _spikes.CaptureAsync(path, process, seconds, token), token);
            Reload();
            var lines = new List<string> { $"{_text["ui.bench.spike.count"]} {result.Spikes.Count}" };
            if (result.Warning is not null) lines.Add(result.Warning);
            if (result.Spikes.Count > 50) lines.Add(_text["ui.bench.spike.worst"]);
            lines.AddRange(result.Spikes.OrderByDescending(x => x.FrameMs).Take(50).Select(x =>
                $"{x.Time:HH:mm:ss.fff}  {x.FrameMs:0.0} ms  " + (x.CoincidedWith.Count == 0
                    ? _text["ui.bench.spike.none"] : string.Join("; ", x.CoincidedWith))));
            SpikeResult = string.Join(Environment.NewLine, lines);
            Status = "";
        });
    }

    private void Reload()
    {
        ReloadSessions();
        try
        {
            Reports.Clear();
            foreach (var report in _benchmark.LoadReports().OrderByDescending(r => r.Taken))
                Reports.Add(new ReportRow(report));
            foreach (var row in _imported) Reports.Add(row);
            ReloadDriverGames();
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "PresentMon (*.exe)|*.exe" };
        if (dialog.ShowDialog() == true) PresentMonPath = dialog.FileName;
    }

    private async Task CaptureAsync()
    {
        var path = PresentMonPath.Trim();
        var process = ProcessName.Trim();
        var label = Label.Trim();
        if (path.Length == 0 || process.Length == 0 || !int.TryParse(Seconds.Trim(), out var seconds) || seconds <= 0)
        {
            Status = _text["ui.bench.missing"];
            return;
        }
        await RunAsync("ui.bench.capturing", async token =>
        {
            if (!_benchmark.CanCapture) throw new UnauthorizedAccessException(_text["ui.bench.noaccess"]);
            var report = await Task.Run(() => _benchmark.CaptureAsync(path, process, label, seconds, token), token);
            Reload();
            var warning = PresentMonBenchmarkService.DriverRegression(
                Reports.Where(r => !r.Imported).Select(r => r.Report).ToList(), report);
            var s = report.Stats;
            var lines = new List<string>
            {
                new ReportRow(report).Text,
                $"{s.Frames} frames, {s.Spikes} spikes, {s.PresentMode}, {s.Bottleneck}"
            };
            if (s.DisplayLatencyMs is { } ms) lines.Add($"Display latency: {ms:0.0} ms");
            if (warning is not null) lines.Add(warning);
            Status = string.Join(Environment.NewLine, lines);
        });
    }

    private Task TraceAsync() => RunAsync("ui.bench.tracing", async token =>
    {
        var report = await Task.Run(() => _dpc.CaptureAsync(30, token), token);
        var lines = new List<string> { report.Verdict };
        lines.AddRange(report.Warnings);
        lines.AddRange(report.Drivers.Take(10).Select(d =>
            $"{d.Driver}: DPC max {d.DpcMaxUs:0} us ({d.DpcOver100Us} over 100 us), ISR max {d.IsrMaxUs:0} us, " +
            $"CPU {d.CpuPercent:0.00}%. {d.Hint}"));
        Latency = string.Join(Environment.NewLine, lines);
        Status = "";
    });

    private void Compare()
    {
        if (Before is null || After is null)
        {
            RunTable.Clear();
            Comparison = "";
            return;
        }
        RunTable.Show(ComparisonRows.Frames(Before.Report.Stats, After.Report.Stats),
            _text["ui.bench.before"], _text["ui.bench.after"]);
        var d = PresentMonBenchmarkService.Compare(Before.Report.Stats, After.Report.Stats);
        var verdict = _text[d.Regressed ? "ui.bench.worse" : d.Improved ? "ui.bench.better" : "ui.bench.noise"];
        Comparison = $"{verdict}{Environment.NewLine}FPS {d.AverageFpsPercent:+0.0;-0.0;0}%, " +
            $"1% {d.Low1Percent:+0.0;-0.0;0}%, 0.1% {d.Low01Percent:+0.0;-0.0;0}%, " +
            $"{_text["ui.bench.stddev"]} {d.StdDevPercent:+0.0;-0.0;0}%";
        if (Before.Report.Game != After.Report.Game)
            Comparison += Environment.NewLine + _text["ui.bench.different"];
    }

    private void ReloadDriverGames()
    {
        var keep = DriverGame;
        DriverGames.Clear();
        foreach (var game in Reports.Where(r => !r.Imported).Select(r => r.Report.Game)
                     .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            DriverGames.Add(game);
        DriverGame = DriverGames.FirstOrDefault(g => g.Equals(keep, StringComparison.OrdinalIgnoreCase))
            ?? DriverGames.FirstOrDefault();
        CompareDrivers(); // the captures may have changed while the game stayed the same
    }

    private void CompareDrivers()
    {
        var result = DriverGame is null ? null : ComparisonRows.Drivers(
            Reports.Where(r => !r.Imported).Select(r => r.Report).ToList(), DriverGame);
        if (result is null)
        {
            DriverTable.Clear();
            DriverStatus = _text["ui.bench.drivers.none"];
            return;
        }
        DriverStatus = "";
        DriverTable.Show(result.Rows, $"{result.Before.Taken.LocalDateTime:yyyy-MM-dd HH:mm}",
            $"{result.After.Taken.LocalDateTime:yyyy-MM-dd HH:mm}");
    }

    private async Task ImportAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "PresentMon CSV (*.csv)|*.csv" };
        if (dialog.ShowDialog() != true) return;
        await ImportFileAsync(dialog.FileName);
    }

    /// <summary>Also used by drag-and-drop.</summary>
    public async Task ImportFileAsync(string path)
    {
        await RunAsync("ui.bench.working", async token =>
        {
            var row = await Task.Run(() =>
            {
                var file = new System.IO.FileInfo(path);
                if (file.Length > MaxCsvBytes)
                    throw new System.IO.InvalidDataException(_text["ui.bench.import.toolarge"]);
                var report = new BenchmarkReport(System.IO.Path.GetFileNameWithoutExtension(path), "CSV",
                    new DateTimeOffset(file.LastWriteTime), "unknown", 0, PresentMonCsv.ParseFile(path));
                return new ReportRow(report, Imported: true);
            }, token);
            _imported.Add(row);
            Reports.Insert(0, row);
            Status = _text["ui.bench.imported"];
        });
    }

    private Task ChangeAccessAsync(Func<string> change) => RunAsync("ui.bench.working", async _ =>
    {
        await _tweakList.WriteLock.WaitAsync();
        try { Status = await Task.Run(change); }
        finally { _tweakList.WriteLock.Release(); }
    });

    private async Task RunAsync(string progressKey, Func<CancellationToken, Task> action)
    {
        if (IsBusy || _tweakList.IsBusy) return;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _busy = true;
        Status = _text[progressKey];
        Notify();
        try { await action(cancel.Token); }
        catch (OperationCanceledException) { Status = _text["ui.audit.cancelled"]; }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally
        {
            _busy = false;
            _cancel = null;
            Notify();
        }
    }

    private void Notify()
    {
        CaptureCommand.NotifyCanExecuteChanged();
        ImportCommand.NotifyCanExecuteChanged();
        TraceCommand.NotifyCanExecuteChanged();
        SpikeCommand.NotifyCanExecuteChanged();
        UnlockCommand.NotifyCanExecuteChanged();
        LockCommand.NotifyCanExecuteChanged();
    }
}
