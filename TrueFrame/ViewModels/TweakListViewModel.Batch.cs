using System.Windows;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record BatchItem(string Id, string Name, string TradeOff, string Operations);

public sealed record BatchPreview(string Title, IReadOnlyList<BatchItem> Items, string Skipped, string Note,
    string ConfirmText, string CancelText);

/// <summary>Window-wide actions: Apply All Safe and Recommended, Verify and Restore All Stock.</summary>
public sealed partial class TweakListViewModel
{
    private AsyncRelayCommand? _applySafe, _applyRecommended, _restoreAll, _verify;
    private string _batchStatus = "";
    private bool _batchRunning;

    /// <summary>Shows the preview and returns true only on confirmation.</summary>
    public Func<BatchPreview, bool> ConfirmBatch { get; set; } = _ => false;
    /// <summary>The same restore steps as --restore-all.</summary>
    public Func<Task<List<string>>>? RestoreEverything { get; set; }

    public IAsyncRelayCommand ApplySafeCommand => _applySafe ??= new(ApplySafeAsync);
    public IAsyncRelayCommand ApplyRecommendedCommand => _applyRecommended ??= new(ApplyRecommendedAsync);
    public string ApplyRecommendedText => text["ui.batch.apply_recommended"];
    public IAsyncRelayCommand RestoreAllCommand => _restoreAll ??= new(RestoreAllAsync);
    public IAsyncRelayCommand VerifyCommand => _verify ??= new(VerifyActiveAsync);
    public string VerifyText => text["ui.batch.verify"];
    public string ApplySafeText => text["ui.batch.apply_safe"];
    public string RestoreAllText => text["ui.batch.restore_all"];
    public string BatchStatus { get => _batchStatus; private set => SetProperty(ref _batchStatus, value); }
    public bool IsBusy => _batchRunning || RunCommand.IsRunning;

    private Task ApplySafeAsync() =>
        ApplyPlanAsync("ui.batch.apply_safe", "ui.batch.note", t => t.Risk == RiskLevel.Safe);

    private Task ApplyRecommendedAsync()
    {
        bool battery = RecommendedPreset.HasBattery();
        return ApplyPlanAsync("ui.batch.apply_recommended", "ui.batch.note_recommended",
            t => RecommendedPreset.Includes(t, battery));
    }

    private Task ApplyPlanAsync(string titleKey, string noteKey, Func<TweakDefinition, bool> include) =>
        RunBatchAsync(async () =>
    {
        BatchStatus = text["ui.tweaks.loading"];
        var (engine, items, skipped) = await LockedAsync(() => Task.Run(() => Plan(include)));
        if (items.Count == 0)
        {
            BatchStatus = text["ui.batch.nothing"] + " " + skipped;
            return;
        }
        if (!ConfirmBatch(new(text[titleKey], items, skipped, text[noteKey],
                $"{text["ui.tweaks.apply"]} ({items.Count})", text["ui.batch.cancel"])))
        {
            BatchStatus = "";
            return;
        }
        BatchStatus = text["ui.tweaks.applying"] + "…";
        var batch = await LockedAsync(() => engine.ApplyAsync(items.Select(i => i.Id)));
        foreach (var result in batch.Results.Where(r => r.Success))
            if (engine.Tweaks.First(t => t.Id == result.Id).RequiresReboot) ToggleRebootPending(result.Id);
        var failed = batch.Results.Where(r => !r.Success)
            .Select(r => items.First(i => i.Id == r.Id).Name + ": " + r.Message).ToList();
        var summary = $"{text["ui.batch.applied"]} {batch.Results.Count - failed.Count}/{batch.Results.Count}.";
        if (privileges.IsElevated && !batch.RestorePointCreated) summary += " " + text["ui.tweaks.no_restore_point"];
        var warnings = batch.Results.Where(r => r.Success && r.Message.Contains(TweakEngineService.UndoNotSaved))
            .Select(r => items.First(i => i.Id == r.Id).Name + ": " + r.Message);
        BatchStatus = string.Join(Environment.NewLine, failed.Concat(warnings).Prepend(summary));
    });

    private Task VerifyActiveAsync() => RunBatchAsync(async () =>
    {
        BatchStatus = text["ui.verify.running"];
        var (engine, report) = await LockedAsync(() => Task.Run(async () =>
        {
            var loaded = _engine ??= createEngine();
            return (loaded, await loaded.VerifyAsync());
        }));
        BatchStatus = DescribeVerify(engine, report);
    });

    /// <summary>A count per status, then every tweak that is not confirmed active.</summary>
    private string DescribeVerify(TweakEngineService engine, VerifyReport report)
    {
        string Label(VerifyStatus status) => text["ui.verify." + status.ToString().ToLowerInvariant()];
        var lines = new List<string>();
        if (report.Results.Count == 0) lines.Add(text["ui.verify.none"]);
        else
        {
            var counts = report.Results.GroupBy(r => r.Status).OrderBy(g => g.Key)
                .Select(g => $"{Label(g.Key)}: {g.Count()}");
            lines.Add($"{text["ui.verify.summary"]} {report.Results.Count}. {string.Join(", ", counts)}");
        }
        foreach (var result in report.Results.Where(r => r.Status != VerifyStatus.Active))
        {
            var tweak = engine.Tweaks.FirstOrDefault(t => t.Id == result.Id);
            lines.Add($"{(tweak is null ? result.Id : text[tweak.NameKey])}: {Label(result.Status)}");
            lines.AddRange(result.Details.Select(d => "    " + d));
        }
        if (report.MachineStoreSkipped) lines.Add(text["ui.verify.skipped"]);
        return string.Join(Environment.NewLine, lines);
    }

    private Task RestoreAllAsync() => RunBatchAsync(async () =>
    {
        if (RestoreEverything is not { } restore) return;
        if (MessageBox.Show(text["ui.batch.restore_confirm"], text["ui.batch.restore_all"], MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        BatchStatus = text["ui.tweaks.reverting"] + "…";
        var errors = await LockedAsync(async () =>
        {
            var reboot = await Task.Run(SnapshotsNeedingReboot); // read before they are removed
            var result = await restore();
            var left = await Task.Run(() => SnapshotsNeedingReboot());
            // A tweak that still has saved state was not fully restored, so it stays marked.
            foreach (var id in reboot)
                if (left.Contains(id)) _rebootPending.Add(id);
                else ToggleRebootPending(id);
            _engine?.SaveRebootQueue(_rebootPending);
            return result;
        });
        BatchStatus = errors.Count == 0 ? text["ui.batch.restored"]
            : string.Join(Environment.NewLine, errors.Prepend(text["ui.batch.restore_partial"]));
    });

    private async Task RunBatchAsync(Func<Task> action)
    {
        if (IsBusy) return;
        _batchRunning = true;
        _queuedNow.Clear();
        try { await action(); }
        catch (Exception ex) { BatchStatus = text["ui.batch.failed"] + " " + ex.Message; }
        finally
        {
            _batchRunning = false;
            NotifyReboot();
            await LoadAsync(_pageId);
            BatchFinished?.Invoke();
            if (_queuedNow.Count > 0) AskRestart(); // one prompt for the whole batch; No means later
        }
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> action)
    {
        await _reading.WaitAsync();
        try { return await action(); }
        finally { _reading.Release(); }
    }

    private List<string> SnapshotsNeedingReboot()
    {
        try
        {
            var engine = _engine ??= createEngine();
            return engine.Tweaks.Where(t => t.RequiresReboot && engine.HasSnapshot(t.Id)).Select(t => t.Id).ToList();
        }
        catch (Exception ex) // a damaged store must not block the restore
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            return [];
        }
    }

    /// <summary>Picks included tweaks that are allowed here and not yet applied by TrueFrame.</summary>
    private (TweakEngineService, List<BatchItem>, string) Plan(Func<TweakDefinition, bool> include)
    {
        var engine = _engine ??= createEngine();
        bool safeMode = new AntiCheatGuardService().SafeMode;
        var items = new List<BatchItem>();
        var skipped = new Dictionary<string, int>();
        void Skip(string key) => skipped[key] = skipped.GetValueOrDefault(key) + 1;
        foreach (var tweak in engine.Tweaks.Where(include))
        {
            try
            {
                if (!engine.Gate(tweak.Id).Allowed) Skip("ui.state.locked");
                else if (safeMode && !tweak.AntiCheatSafe) Skip("ui.state.anticheat");
                else
                {
                    var state = engine.GetState(tweak.Id);
                    if (state == TweakState.NotApplied)
                        items.Add(new(tweak.Id, text[tweak.NameKey], text[tweak.TradeOffText],
                            Describe(tweak, "").Operations));
                    else Skip(state switch
                    {
                        TweakState.Applied => "ui.state.applied",
                        TweakState.Drifted => "ui.state.drifted",
                        TweakState.Unavailable => "ui.state.unavailable",
                        _ => "ui.state.locked",
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
                Skip("ui.state.unknown");
            }
        }
        var summary = skipped.Count == 0 ? ""
            : text["ui.batch.skipped"] + " " + string.Join(", ", skipped.Select(p => $"{text[p.Key]}: {p.Value}"));
        return (engine, items, summary);
    }
}
