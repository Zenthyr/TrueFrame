using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed class CandidateRow(TweakDefinition tweak, string name, string detail, string lockReason)
{
    public TweakDefinition Tweak { get; } = tweak;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public string LockReason { get; } = lockReason;
    public bool CanSelect => LockReason.Length == 0;
    public bool Selected { get; set; }
}

/// <summary>Auto-Bisect: applies one tweak at a time and keeps it only if PresentMon shows a gain.</summary>
public sealed class BisectViewModel : ObservableObject
{
    private const int Runs = 3;
    private readonly BenchmarksViewModel _owner;
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly PresentMonBenchmarkService _benchmark;
    private readonly AutoBisectService _bisect;
    private readonly UiText _text;
    private readonly List<string> _kept = new();
    private CancellationTokenSource? _cancel;
    private string _status = "", _results = "";
    private bool _busy;

    public BisectViewModel(BenchmarksViewModel owner, RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, PresentMonBenchmarkService benchmark, UiText text)
    {
        _owner = owner;
        _backup = backup;
        _privileges = privileges;
        _tweakList = tweakList;
        _benchmark = benchmark;
        _text = text;
        _bisect = new AutoBisectService(backup, new AntiCheatGuardService(), benchmark);
        RunCommand = new AsyncRelayCommand(RunAsync, () => !_busy);
        CancelCommand = new RelayCommand(() => _cancel?.Cancel());
        RevertCommand = new AsyncRelayCommand(RevertKeptAsync, () => !_busy && _kept.Count > 0);
    }

    public bool IsBusy => _busy;
    public bool CanEdit => !_busy;
    public ObservableCollection<CandidateRow> Candidates { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Results { get => _results; private set => SetProperty(ref _results, value); }

    public IAsyncRelayCommand RunCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand RevertCommand { get; }

    public string Heading => _text["ui.bisect.heading"];
    public string Note => _text["ui.bisect.note"];
    public string RunText => _text["ui.bisect.run"];
    public string CancelText => _text["ui.audit.cancel"];
    public string RevertText => _text["ui.bisect.revert"];

    public void Load()
    {
        if (_busy || Candidates.Count > 0) return;
        try
        {
            foreach (var t in AutoBisectService.LoadCandidates())
            {
                var reason = t.RequiresReboot ? _text["ui.bisect.reboot"]
                    : t.RequiresAdmin != false && !_privileges.CanWriteMachine ? PrivilegeService.AdminRequired
                    : "";
                var detail = $"{t.Risk}. {_text["ui.gpu.improves"]} {_text[t.ImprovesText]} " +
                    $"{_text["ui.gpu.tradeoff"]} {_text[t.TradeOffText]}";
                Candidates.Add(new CandidateRow(t, _text[t.NameKey], detail, reason));
            }
            if (Candidates.Count == 0) Status = _text["ui.bisect.none"];
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task RunAsync()
    {
        if (_busy || _owner.IsBusy || _tweakList.IsBusy) return;
        var path = _owner.PresentMonPath.Trim();
        var process = _owner.ProcessName.Trim();
        var chosen = Candidates.Where(c => c.Selected && c.CanSelect).Select(c => c.Tweak).ToList();
        if (path.Length == 0 || process.Length == 0 || !int.TryParse(_owner.Seconds.Trim(), out var seconds)
            || seconds <= 0 || chosen.Count == 0)
        {
            Status = _text["ui.bisect.missing"];
            return;
        }
        var minutes = Math.Ceiling(chosen.Count * 2 * Runs * seconds / 60.0);
        if (MessageBox.Show($"{_text["ui.bisect.confirm"]} {minutes} min.", Heading, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        SetBusy(true);
        Results = "";
        var progress = new Progress<string>(message => { if (_busy) Status = message; });
        var final = "";
        try
        {
            if (!_benchmark.CanCapture) throw new UnauthorizedAccessException(_text["ui.bench.noaccess"]);
            await _tweakList.WriteLock.WaitAsync();
            try
            {
                var results = await Task.Run(() => _bisect.RunAsync(chosen, path, process, seconds, Runs,
                    progress: progress, token: cancel.Token));
                _kept.AddRange(results.Where(x => x.Outcome == BisectOutcome.Kept).Select(x => x.TweakId));
                Results = string.Join(Environment.NewLine, results.Select(Describe));
                final = _text["ui.bisect.done"];
            }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (OperationCanceledException) { final = _text["ui.bisect.cancelled"]; }
        catch (Exception ex) { final = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally
        {
            _cancel = null;
            SetBusy(false);
            Status = final;
            _owner.Show("benchmarks"); // the test captures are part of the history
        }
    }

    private string Describe(BisectResult result)
    {
        var name = Candidates.FirstOrDefault(c => c.Tweak.Id == result.TweakId)?.Name ?? result.TweakId;
        var line = $"{name}: {result.Outcome}. {result.Note}";
        if (result.Delta is { } d) line += $" FPS {d.AverageFpsPercent:+0.0;-0.0;0}%, 1% {d.Low1Percent:+0.0;-0.0;0}%";
        if (result.DisplayLatencyPercent is { } l) line += $", latency {l:+0.0;-0.0;0}%";
        return line;
    }

    private async Task RevertKeptAsync()
    {
        if (_busy || _owner.IsBusy || _tweakList.IsBusy) return;
        SetBusy(true);
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try
            {
                var errors = await Task.Run(() =>
                {
                    var failed = new List<string>();
                    foreach (var id in _kept.ToArray())
                    {
                        var messages = _backup.Revert(id);
                        if (messages.Count == 0) _kept.Remove(id);
                        else failed.AddRange(messages);
                    }
                    return failed;
                });
                Status = errors.Count == 0 ? _text["ui.gpu.reverted"] : string.Join("; ", errors);
            }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        OnPropertyChanged(nameof(CanEdit));
        RunCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
    }
}
