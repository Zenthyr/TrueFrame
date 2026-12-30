using System.Collections.ObjectModel;
using System.IO;
using System.Management;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record HealthRow(string Name, CheckStatus Status, string StatusText, string Glyph, string Detail, string PageIndex);

/// <summary>Read-only health check. The score uses only checks that returned a real result.</summary>
public sealed class OverviewViewModel : ObservableObject
{
    private readonly PrivilegeService _privileges;
    private readonly AntiCheatGuardService _guard;
    private readonly RegistryBackupService _backup;
    private readonly UiText _text;
    private string _score = "—", _status = "";
    private int _passed, _attention, _unknown;
    private bool _busy;

    public OverviewViewModel(PrivilegeService privileges, AntiCheatGuardService guard, RegistryBackupService backup, UiText text)
    {
        _privileges = privileges;
        _guard = guard;
        _backup = backup;
        _text = text;
        RunCommand = new AsyncRelayCommand(RunAsync, () => !_busy);
        BufferbloatCommand = new AsyncRelayCommand(BufferbloatAsync, () => !_busy);
        CancelBufferbloatCommand = BufferbloatCommand.CreateCancelCommand();
        CopyReportCommand = new RelayCommand(CopyReport, CanReport);
        ExportReportCommand = new RelayCommand(ExportReport, CanReport);
    }

    public IAsyncRelayCommand RunCommand { get; }
    public IAsyncRelayCommand BufferbloatCommand { get; }
    public System.Windows.Input.ICommand CancelBufferbloatCommand { get; }
    public RelayCommand CopyReportCommand { get; }
    public RelayCommand ExportReportCommand { get; }
    public string CopyReportText => _text["ui.overview.report.copy"];
    public string ExportReportText => _text["ui.overview.report.export"];
    public string BufferbloatText => _text["ui.overview.bufferbloat"];
    public string BufferbloatTip => _text["ui.overview.bufferbloat.tip"];
    public string CancelText => _text["ui.overview.cancel"];
    public ObservableCollection<HealthRow> Priorities { get; } = [];
    public ObservableCollection<HealthRow> Checks { get; } = [];
    public string Score { get => _score; private set => SetProperty(ref _score, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public int Passed { get => _passed; private set => SetProperty(ref _passed, value); }
    public int Attention { get => _attention; private set => SetProperty(ref _attention, value); }
    public int Unknown { get => _unknown; private set => SetProperty(ref _unknown, value); }
    public string RunText => _text["ui.overview.run"];
    public string ScoreLabel => _text["ui.overview.score"];
    public string PassedLabel => _text["ui.overview.passed"];
    public string AttentionLabel => _text["ui.overview.attention"];
    public string UnknownLabel => _text["ui.overview.unknown"];
    public string PrioritiesLabel => _text["ui.overview.priorities"];
    public string ChecksLabel => _text["ui.overview.checks"];
    public string OpenText => _text["ui.overview.open"];

    /// <summary>A running game, so heavy checks can stay out of its way.</summary>
    public Func<string?> RunningGame { get; set; } = () => null;

    private async Task RunAsync()
    {
        if (RunningGame() is { } running)
        {
            Status = string.Format(_text["ui.game.paused"], running);
            return;
        }
        SetBusy(true);
        Status = _text["ui.overview.running"];
        Score = "—";
        Passed = Attention = Unknown = 0;
        Priorities.Clear();
        Checks.Clear();
        try
        {
            var ready = new MatchReadyService().RunAsync();
            var system = Task.Run(SystemChecks);
            var mtu = MtuAsync();
            var all = new List<(ReadyCheck Check, string Page)>();
            all.AddRange((await ready).Where(c => c.Name != "Temperature").Select(c => (c, PageFor(c.Name))));
            all.AddRange(await system);
            all.Add(await mtu);

            foreach (var (check, page) in all) Checks.Add(ToRow(check, page));
            Recount();
        }
        catch (Exception ex)
        {
            Status = _text["ui.overview.failed"] + " " + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RunCommand.NotifyCanExecuteChanged();
        BufferbloatCommand.NotifyCanExecuteChanged();
        CopyReportCommand.NotifyCanExecuteChanged();
        ExportReportCommand.NotifyCanExecuteChanged();
    }

    private bool CanReport() => !_busy && Checks.Count > 0;

    private SupportReport BuildReport() => new(
        typeof(OverviewViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown",
        "Windows " + Environment.OSVersion.Version, Score, DateTimeOffset.Now,
        Checks.Select(c => new Services.ReportRow(c.Name, c.StatusText, c.Detail)).ToList());

    private void CopyReport()
    {
        try
        {
            System.Windows.Clipboard.SetText(ReportExport.ToMarkdown(BuildReport()));
            Status = _text["ui.overview.report.copied"];
        }
        catch (System.Runtime.InteropServices.ExternalException ex) // another program holds the clipboard
        {
            Status = _text["ui.overview.report.failed"] + " " + ex.Message;
        }
    }

    private void ExportReport()
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"TrueFrame-report-{DateTime.Now:yyyyMMdd-HHmm}",
            Filter = "HTML (*.html)|*.html|JSON (*.json)|*.json|CSV (*.csv)|*.csv",
            AddExtension = true
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var report = BuildReport();
            var content = dialog.FilterIndex switch
            {
                2 => ReportExport.ToJson(report),
                3 => ReportExport.ToCsv(report),
                _ => ReportExport.ToHtml(report)
            };
            File.WriteAllText(dialog.FileName, content, new System.Text.UTF8Encoding(dialog.FilterIndex == 3));
            Status = _text["ui.overview.report.saved"];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = _text["ui.overview.report.failed"] + " " + ex.Message;
        }
    }

    private HealthRow ToRow(ReadyCheck check, string page) => new(check.Name, check.Status,
        _text["ui.overview.status." + check.Status.ToString().ToLowerInvariant()],
        check.Status switch
        {
            CheckStatus.Pass => "\uE73E",
            CheckStatus.Warn => "\uE7BA",
            CheckStatus.Fail => "\uEA39",
            _ => "\uE9CE"
        }, check.Detail, page);

    private void Recount()
    {
        Priorities.Clear();
        foreach (var row in Checks.Where(r => r.Status is CheckStatus.Fail or CheckStatus.Warn)
                     .OrderByDescending(r => r.Status == CheckStatus.Fail).Take(3))
            Priorities.Add(row);
        Passed = Checks.Count(r => r.Status == CheckStatus.Pass);
        Attention = Checks.Count(r => r.Status is CheckStatus.Fail or CheckStatus.Warn);
        Unknown = Checks.Count(r => r.Status == CheckStatus.Unknown);
        int known = Passed + Attention;
        int warnings = Checks.Count(r => r.Status == CheckStatus.Warn);
        Score = DiagnosticsReportService.HealthScore(Passed, warnings, Attention - warnings)?.ToString() ?? "—";
        Status = string.Format(_text["ui.overview.done"], known, Checks.Count, DateTime.Now.ToString("t"));
    }

    // Started only by its own button: it saturates the connection and uses a lot of data.
    private async Task BufferbloatAsync(CancellationToken token)
    {
        SetBusy(true);
        Status = _text["ui.overview.bufferbloat.running"];
        try
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            var test = new BufferbloatService(new PingAndPacketLossMonitor());
            var (game, report) = await GameGuard.MeasureAsync(RunningGame, source, t => test.RunAsync(t));
            if (game is not null)
            {
                Status = string.Format(_text["ui.game.paused"], game);
                return;
            }
            double added = Math.Max(report!.Download.AddedMs, report.Upload.AddedMs);
            var check = new ReadyCheck("Bufferbloat",
                added < 30 ? CheckStatus.Pass : added < 100 ? CheckStatus.Warn : CheckStatus.Fail,
                $"Grade {report.Grade}: {added:0} ms added under load.");
            foreach (var old in Checks.Where(r => r.Name == "Bufferbloat").ToList()) Checks.Remove(old);
            Checks.Add(ToRow(check, "4"));
            Recount();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = _text["ui.overview.cancelled"];
        }
        catch (Exception ex)
        {
            Status = _text["ui.overview.failed"] + " " + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private static async Task<(ReadyCheck, string)> MtuAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await new PingAndPacketLossMonitor().FindMtuAsync(IPAddress.Parse("1.1.1.1"), limit.Token);
            var status = result.Mtu is not { } mtu ? CheckStatus.Unknown : mtu >= 1492 ? CheckStatus.Pass : CheckStatus.Warn;
            var detail = result.Mtu is 1492 ? "Path MTU is 1492, which is normal for PPPoE." : result.Advice;
            return (new ReadyCheck("Path MTU", status, detail), "4");
        }
        catch (Exception ex)
        {
            return (new ReadyCheck("Path MTU", CheckStatus.Unknown, ex.Message), "4");
        }
    }

    // Values are indexes into the shell page list, passed to OpenPageCommand.
    private static string PageFor(string name) => name switch
    {
        "Network" or "Ping" => "4",
        "Bluetooth mic" => "5",
        "Disk space" => "8",
        "Power" => "3",
        "Windows Update" => "",
        _ => "4"
    };

    private List<(ReadyCheck, string)> SystemChecks()
    {
        var rows = new List<(ReadyCheck, string)>();
        try
        {
            var modules = new BiosAuditService(_guard).Audit().Modules;
            rows.Add((modules.Count switch
            {
                0 => new ReadyCheck("Memory modules", CheckStatus.Unknown, "No module information."),
                1 => new ReadyCheck("Memory modules", CheckStatus.Warn, "One module reported; this is usually single-channel."),
                _ => new ReadyCheck("Memory modules", CheckStatus.Pass, $"{modules.Count} modules reported; channel mode is not verified.")
            }, "10"));
            var rated = modules.Where(m => m.RatedMts > 0 && m.ConfiguredMts > 0).ToList();
            var slow = rated.FirstOrDefault(m => m.ConfiguredMts < m.RatedMts);
            rows.Add((rated.Count == 0
                ? new ReadyCheck("Memory speed", CheckStatus.Unknown, "No speed information.")
                : slow is not null
                    ? new ReadyCheck("Memory speed", CheckStatus.Warn, $"Running at {slow.ConfiguredMts} of {slow.RatedMts} MT/s. Check XMP/EXPO in the BIOS.")
                    : new ReadyCheck("Memory speed", CheckStatus.Pass, "Matches the SMBIOS rated speed. This does not prove XMP/EXPO is on."), "10"));
        }
        catch (Exception ex) { rows.Add((new ReadyCheck("Memory", CheckStatus.Unknown, ex.Message), "10")); }

        try
        {
            var uptime = new UptimeAuditService(_privileges).Run();
            rows.Add((new ReadyCheck("Uptime", uptime.Stale ? CheckStatus.Warn : CheckStatus.Pass,
                $"{uptime.Uptime.TotalDays:0.0} days since the kernel started."), ""));
        }
        catch (Exception ex) { rows.Add((new ReadyCheck("Uptime", CheckStatus.Unknown, ex.Message), "")); }

        rows.Add((GameDvr(), "1"));
        rows.AddRange(HardwareChecks());
        rows.Add((DefenderExclusions(), ""));
        rows.Add((DriverRegression(), "7"));
        rows.AddRange(TweakChecks());
        return rows;
    }

    // Each source is isolated, so one failing driver or API only marks its own rows Unknown.
    private List<(ReadyCheck, string)> HardwareChecks()
    {
        var rows = new List<(ReadyCheck, string)>();
        try
        {
            using var monitor = new HardwareMonitorService(_guard);
            var readings = monitor.Read();
            rows.Add((MatchReadyService.Hottest(readings) is { } t
                ? new ReadyCheck("Temperature",
                    t >= 90 ? CheckStatus.Fail : t >= 80 ? CheckStatus.Warn : CheckStatus.Pass,
                    $"Hottest sensor {t:0} °C at the time of the check.")
                : new ReadyCheck("Temperature", CheckStatus.Unknown, "No sensor reading."), "3"));
            var gpus = GpuHealthService.Evaluate(readings);
            var worst = gpus.OrderByDescending(g => g.Verdict).FirstOrDefault();
            rows.Add((worst is null
                ? new ReadyCheck("GPU hotspot", CheckStatus.Unknown, "No GPU temperature sensor.")
                : new ReadyCheck("GPU hotspot", worst.Verdict switch
                {
                    HotspotVerdict.High => CheckStatus.Fail,
                    HotspotVerdict.Watch => CheckStatus.Warn,
                    HotspotVerdict.Normal => CheckStatus.Pass,
                    _ => CheckStatus.Unknown
                }, $"{worst.Gpu}: {worst.Note}"), "3"));
        }
        catch (Exception ex)
        {
            rows.Add((new ReadyCheck("Sensors", CheckStatus.Unknown, ex.Message), "3"));
        }

        try
        {
            var links = new PcieLinkService(new MsiModeAndIrqService(_backup), _backup).Scan();
            var narrow = links.Where(l => l.Status == PcieLinkStatus.ReducedWidth).ToList();
            var known = links.Count(l => l.Status != PcieLinkStatus.Unknown);
            rows.Add((narrow.Count > 0
                ? new ReadyCheck("PCIe link width", CheckStatus.Warn, "Below maximum width: "
                    + string.Join(", ", narrow.Select(l => $"{l.Name} x{l.CurrentWidth} of x{l.MaxWidth}"))
                    + ". Slot wiring or lane sharing can make this normal.")
                : known == 0
                    ? new ReadyCheck("PCIe link width", CheckStatus.Unknown, "No link information.")
                    : new ReadyCheck("PCIe link width", CheckStatus.Pass,
                        $"{known} link(s) at full width. Link speed is not scored because it drops at idle."), "3"));
        }
        catch (Exception ex)
        {
            rows.Add((new ReadyCheck("PCIe link width", CheckStatus.Unknown, ex.Message), "3"));
        }

        try
        {
            var devices = new UsbDiagnosticsService().Scan();
            var rf = UsbDiagnosticsService.Analyze(devices).Where(x => x.Code == "usb.rf").ToList();
            rows.Add((devices.Count == 0
                ? new ReadyCheck("Wireless receiver", CheckStatus.Unknown, "No USB devices reported.")
                : rf.Count > 0
                    ? new ReadyCheck("Wireless receiver", CheckStatus.Warn, string.Join(" ", rf.Select(x => x.Message)))
                    : new ReadyCheck("Wireless receiver", CheckStatus.Pass,
                        "No receiver recognized by name shares a hub with a USB 3 device."), "6"));
        }
        catch (Exception ex)
        {
            rows.Add((new ReadyCheck("Wireless receiver", CheckStatus.Unknown, ex.Message), "6"));
        }
        return rows;
    }

    private List<(ReadyCheck, string)> TweakChecks()
    {
        try
        {
            var engine = new TweakEngineService(_backup, new RestorePointService(), _guard, _privileges);
            var drift = DiagnosticsReportService.ScanDrift(engine);
            var conflicts = DiagnosticsReportService.FindConflicts(engine.Tweaks.Where(t =>
                engine.Gate(t.Id).Allowed && engine.HasSnapshot(t.Id)));
            string skipped = drift.Unreadable.Count + drift.Errors.Count is var missed and > 0
                ? $" {missed} tweak(s) could not be read." : "";
            var driftCheck = drift.Drifted.Count > 0
                ? new ReadyCheck("Tweak drift", CheckStatus.Warn,
                    $"Changed since applied: {string.Join(", ", drift.Drifted)}.{skipped}")
                : drift.Applied == 0
                    ? new ReadyCheck("Tweak drift", CheckStatus.Unknown, "No applied tweaks to verify." + skipped)
                    : new ReadyCheck("Tweak drift", CheckStatus.Pass, $"{drift.Applied} applied tweak(s) checked.{skipped}");
            var conflictCheck = conflicts.Count > 0
                ? new ReadyCheck("Tweak conflicts", CheckStatus.Warn, "Applied tweaks disagree: "
                    + string.Join("; ", conflicts.Select(c => string.Join(" / ", c.TweakIds))) + ".")
                : drift.Applied == 0
                    ? new ReadyCheck("Tweak conflicts", CheckStatus.Unknown, "No applied tweaks to compare.")
                    : new ReadyCheck("Tweak conflicts", CheckStatus.Pass, "No conflicts among readable applied tweaks.");
            return [(driftCheck, "1"), (conflictCheck, "1")];
        }
        catch (Exception ex)
        {
            return [(new ReadyCheck("Tweak drift", CheckStatus.Unknown, ex.Message), "1")];
        }
    }

    private ReadyCheck DefenderExclusions()
    {
        const string name = "Defender exclusions";
        if (!_privileges.IsElevated) return new ReadyCheck(name, CheckStatus.Unknown, "Admin Required.");
        try
        {
            var games = new GameLibraryService(new ProfileStoreService(_backup.UserStoreDirectory, _privileges)).Scan().Games;
            if (games.Count == 0) return new ReadyCheck(name, CheckStatus.Unknown, "No games found.");
            var excluded = new List<string>();
            using var search = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender",
                "SELECT ExclusionPath FROM MSFT_MpPreference");
            using var results = search.Get();
            foreach (ManagementBaseObject item in results)
                using (item)
                    if (item["ExclusionPath"] is string[] paths)
                        excluded.AddRange(paths.Select(p => Environment.ExpandEnvironmentVariables(p).TrimEnd('\\')));
            int open = games.Count(g => !excluded.Any(p =>
                g.ExecutablePath.Equals(p, StringComparison.OrdinalIgnoreCase)
                || g.ExecutablePath.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)));
            return open == 0
                ? new ReadyCheck(name, CheckStatus.Pass, $"All {games.Count} detected games are excluded.")
                : new ReadyCheck(name, CheckStatus.Warn, $"{open} of {games.Count} detected games are not excluded. "
                    + "Excluding can reduce loading stutter, but Defender then skips those files for malware.");
        }
        catch (Exception ex)
        {
            return new ReadyCheck(name, CheckStatus.Unknown, ex.Message);
        }
    }

    private ReadyCheck DriverRegression()
    {
        const string name = "Driver regression";
        try
        {
            var reports = new PresentMonBenchmarkService(_backup, _privileges).LoadReports()
                .OrderBy(r => r.Taken).ToList();
            var latest = reports.GroupBy(r => r.Game, StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
                .Where(l => reports.Any(r => r.Taken < l.Taken && r.GpuDriver != l.GpuDriver
                    && r.Game.Equals(l.Game, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (latest.Count == 0)
                return new ReadyCheck(name, CheckStatus.Unknown, "Needs captures of one game on two drivers.");
            var warnings = latest
                .Select(l => (l.Game, Text: PresentMonBenchmarkService.DriverRegression(reports, l)))
                .Where(w => w.Text is not null).Select(w => $"{w.Game}: {w.Text}").ToList();
            return warnings.Count > 0
                ? new ReadyCheck(name, CheckStatus.Warn, string.Join(" ", warnings))
                : new ReadyCheck(name, CheckStatus.Pass, $"No 1% low drop in {latest.Count} compared game(s).");
        }
        catch (Exception ex)
        {
            return new ReadyCheck(name, CheckStatus.Unknown, ex.Message);
        }
    }

    private ReadyCheck GameDvr()
    {
        // When elevated as another account, HKCU is not the desktop user's hive.
        if (!_privileges.CanWritePerUser)
            return new ReadyCheck("Game DVR", CheckStatus.Unknown, PrivilegeService.DifferentUser);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore");
            return key?.GetValue("GameDVR_Enabled") is int value
                ? new ReadyCheck("Game DVR", value == 0 ? CheckStatus.Pass : CheckStatus.Warn,
                    value == 0 ? "Off." : "On. Background capture can cost frame time.")
                : new ReadyCheck("Game DVR", CheckStatus.Unknown, "Setting not found.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return new ReadyCheck("Game DVR", CheckStatus.Unknown, ex.Message);
        }
    }
}
