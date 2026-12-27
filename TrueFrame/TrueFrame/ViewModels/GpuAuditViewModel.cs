using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Read-only checks: throttle and charger audit, hardware error log and BIOS playbook.</summary>
public sealed class GpuAuditViewModel : ObservableObject
{
    private static readonly TimeSpan AuditLength = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(2);
    private readonly NvApiService _nvidia;
    private readonly GpuHealthService _health;
    private readonly AntiCheatGuardService _guard = new();
    private readonly UiText _text;
    private CancellationTokenSource? _cancel;
    private BiosAudit? _bios;
    private string _audit = "", _errors = "", _playbook = "", _brickWatts = "";

    public GpuAuditViewModel(NvApiService nvidia, string userStoreDirectory, UiText text)
    {
        _nvidia = nvidia;
        _text = text;
        _health = new GpuHealthService(userStoreDirectory);
        AuditCommand = new AsyncRelayCommand(RunAuditAsync);
        CancelCommand = new RelayCommand(() => _cancel?.Cancel());
        ErrorsCommand = new AsyncRelayCommand(ReadErrorsAsync);
        PlaybookCommand = new AsyncRelayCommand(BuildPlaybookAsync);
        ExportCommand = new RelayCommand(Export, () => _bios is not null);
    }

    /// <summary>Optional charger rating in watts, typed by the user.</summary>
    public string BrickWatts { get => _brickWatts; set => SetProperty(ref _brickWatts, value); }
    public string Audit { get => _audit; private set => SetProperty(ref _audit, value); }
    public string Errors { get => _errors; private set => SetProperty(ref _errors, value); }
    public string Playbook { get => _playbook; private set => SetProperty(ref _playbook, value); }

    public IAsyncRelayCommand AuditCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand ErrorsCommand { get; }
    public IAsyncRelayCommand PlaybookCommand { get; }
    public IRelayCommand ExportCommand { get; }

    public string AuditHeading => _text["ui.audit.heading"];
    public string AuditNote => _text["ui.audit.note"];
    public string BrickText => _text["ui.audit.brick"];
    public string AuditText => _text["ui.audit.run"];
    public string CancelText => _text["ui.audit.cancel"];
    public string ErrorsHeading => _text["ui.audit.errors"];
    public string ErrorsText => _text["ui.audit.errors.read"];
    public string PlaybookHeading => _text["ui.audit.bios"];
    public string PlaybookNote => _text["ui.audit.bios.note"];
    public string PlaybookText => _text["ui.audit.bios.build"];
    public string ExportText => _text["ui.audit.bios.export"];

    private async Task RunAuditAsync()
    {
        int? watts = null;
        if (!string.IsNullOrWhiteSpace(BrickWatts))
        {
            if (!int.TryParse(BrickWatts.Trim(), out var value) || value <= 0)
            {
                Audit = _text["ui.tune.badnumber"];
                return;
            }
            watts = value;
        }
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        try
        {
            Audit = _text["ui.audit.running"];
            Audit = await Task.Run(() => AuditAsync(watts, cancel.Token));
        }
        catch (OperationCanceledException) { Audit = _text["ui.audit.cancelled"]; }
        catch (Exception ex) { Audit = ex.Message; }
        finally { _cancel = null; }
    }

    private async Task<string> AuditAsync(int? watts, CancellationToken token)
    {
        var lines = new List<string>();
        string? limit = null;
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll")))
        {
            try { limit = _nvidia.ActiveLimit; }
            catch (Exception ex) { lines.Add("PerfLimit: " + ex.Message); }
        }
        using var monitor = new HardwareMonitorService(_guard);
        var report = await new ThrottleAuditService(monitor)
            .RunAsync(AuditLength, SampleEvery, watts, limit, token);
        lines.Add($"{_text["ui.audit.samples"]} {report.LoadedSamples} / {report.Samples}");
        lines.Add($"CPU throttle: {report.CpuThrottle}. Charger drain: {report.BrickDrain}.");
        lines.Add($"Firmware limit events: {report.FirmwareLimitEvents}. GPU PerfLimit: {report.GpuPerfLimit ?? "n/a"}.");
        if (report.PeakEstimatedWatts is { } peak) lines.Add($"Peak estimated power: {peak:0} W.");
        lines.AddRange(report.Findings);
        try { lines.AddRange(ThrottleAuditService.ThermalDrift(_health.History())); }
        catch (Exception ex) { lines.Add(ex.Message); }
        return string.Join(Environment.NewLine, lines);
    }

    private async Task ReadErrorsAsync()
    {
        try
        {
            Errors = await Task.Run(() =>
            {
                using var sentinel = new WheaSentinelService();
                var found = sentinel.History(TimeSpan.FromDays(30), 50);
                return found.Count == 0 ? _text["ui.audit.errors.none"]
                    : string.Join(Environment.NewLine, found.Select(e =>
                        $"{e.Time:yyyy-MM-dd HH:mm} {e.Kind} (ID {e.EventId}). {e.Advice}"));
            });
        }
        catch (Exception ex) { Errors = ex.Message; }
    }

    private async Task BuildPlaybookAsync()
    {
        try
        {
            var audit = await Task.Run(() => new BiosAuditService(_guard).Audit());
            var steps = BiosPlaybook.Generate(audit);
            _bios = audit;
            Playbook = steps.Count == 0 ? _text["ui.audit.bios.none"]
                : string.Join(Environment.NewLine + Environment.NewLine, steps.Select(s =>
                    $"[{s.Section}] {s.Title}{Environment.NewLine}{s.Action}{Environment.NewLine}" +
                    $"{_text["ui.gpu.tradeoff"]} {s.TradeOff}"));
        }
        catch (Exception ex)
        {
            _bios = null;
            Playbook = ex.Message;
        }
        ExportCommand.NotifyCanExecuteChanged();
    }

    private void Export()
    {
        if (_bios is null) return;
        // Export never overwrites, so the dialog must not offer to.
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "TrueFrame-BIOS-Playbook.md", Filter = "Markdown (*.md)|*.md", OverwritePrompt = false
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            BiosPlaybook.Export(_bios, dialog.FileName);
            Playbook = _text["ui.audit.bios.saved"] + Environment.NewLine + Playbook;
        }
        catch (Exception ex) { Playbook = ex.Message + Environment.NewLine + Playbook; }
    }
}
