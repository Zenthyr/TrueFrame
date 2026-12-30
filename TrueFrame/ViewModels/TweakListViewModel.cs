using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record TweakDetail(string Meta, string Improves, string TradeOff, string LockReason,
    string Operations);

public sealed record TweakRow(string Id, string ActionText, bool IsRevert, string Name, string RiskText, string RiskColor, string StateText,
    string StateColor, string Tooltip, TweakDetail Info)
{
    public TweakChip Tags { get; init; }
    public bool IsFavorite { get; init; }
    public string FavoriteLabel { get; init; } = "";
    public string Star => IsFavorite ? "\u2605" : "\u2606";
}

/// <summary>Catalog tweaks of the selected page, with per-tweak apply and revert.</summary>
public sealed partial class TweakListViewModel(Func<TweakEngineService> createEngine, PrivilegeService privileges,
    UiText text) : ObservableObject
{
    private const string Green = "#22C55E", Amber = "#F59E0B", Orange = "#F97316", Red = "#EF4444",
        Grey = "#94A3B8", Blue = "#38BDF8";

    private static readonly Dictionary<string, string[]> Categories = new()
    {
        ["windows"] = ["Privacy", "Tasks", "Services", "NTFS", "Boot", "Power", "Visual"],
        ["game_boost"] = ["Gaming", "MMCSS", "Timer"],
        ["network"] = ["Network"],
        ["input_usb"] = ["Input"],
    };

    private readonly SemaphoreSlim _reading = new(1, 1);
    private TweakEngineService? _engine;
    private int _request;
    private IReadOnlyList<TweakRow> _rows = [];
    private string _message = "";
    private bool _needsAdmin;
    private string _pageId = "";
    private string _status = "";
    private AsyncRelayCommand<TweakRow>? _runCommand;

    private TweakRow? _selected;
    private RelayCommand<TweakRow>? _inspectCommand;
    private RelayCommand? _closeCommand;

    public IRelayCommand<TweakRow> InspectCommand => _inspectCommand ??= new(row => Selected = row);
    public IRelayCommand CloseInspectorCommand => _closeCommand ??= new(() => Selected = null);
    public TweakRow? Selected
    {
        get => _selected;
        private set
        {
            if (SetProperty(ref _selected, value)) OnPropertyChanged(nameof(IsInspectorOpen));
        }
    }
    public bool IsInspectorOpen => Selected is not null;
    public string CloseText => text["ui.inspector.close"];
    public string ImprovesHeading => text["ui.tweaks.improves"];
    public string TradeOffHeading => text["ui.tweaks.tradeoff"];
    public string ChangesHeading => text["ui.inspector.changes"];
    public IAsyncRelayCommand<TweakRow> RunCommand => _runCommand ??= new(RunAsync);
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    /// <summary>Shared by every screen that reads or writes tracked settings.</summary>
    public SemaphoreSlim WriteLock => _reading;

    public static bool Handles(string pageId) => Categories.ContainsKey(pageId);

    public IReadOnlyList<TweakRow> Rows { get => _rows; private set => SetProperty(ref _rows, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public bool NeedsAdmin { get => _needsAdmin; private set => SetProperty(ref _needsAdmin, value); }
    public string AdminBanner => text["ui.tweaks.admin_banner"];
    public string RelaunchText => text["ui.relaunch"];

    /// <summary>Reads states off the UI thread. A newer call replaces the result of an older one.</summary>
    public Task ShowAsync(string pageId)
    {
        _pageId = pageId;
        Status = "";
        Selected = null;
        return LoadAsync(pageId);
    }

    private async Task LoadAsync(string pageId)
    {
        int request = ++_request;
        _allRows = [];
        Rows = [];
        FilterNote = "";
        NeedsAdmin = false;
        Message = "";
        if (!Categories.TryGetValue(pageId, out var categories)) return;
        Message = text["ui.tweaks.loading"];
        try
        {
            await _reading.WaitAsync();
            try
            {
                if (request != _request) return;
                var (rows, needsAdmin) = await Task.Run(() => Read(categories));
                if (request != _request) return;
                _allRows = rows;
                ApplyFilter();
                EnsureRebootLoaded();
                NotifyReboot();
                if (Selected is { } open) Selected = rows.FirstOrDefault(r => r.Id == open.Id);
                NeedsAdmin = needsAdmin;
                Message = rows.Count == 0 ? text["ui.tweaks.none"] : "";
            }
            finally { _reading.Release(); }
        }
        catch (Exception ex) // a damaged catalog or snapshot store must not close the window
        {
            if (request != _request) return;
            Selected = null;
            Message = text["ui.tweaks.failed"] + " " + ex.Message;
        }
    }

    private async Task RunAsync(TweakRow? row)
    {
        if (row is null || _engine is not { } engine) return;
        var page = _pageId;
        string outcome;
        try
        {
            var tweak = engine.Tweaks.First(t => t.Id == row.Id);
            if (!row.IsRevert && tweak.Risk == RiskLevel.Advanced && MessageBox.Show(
                    text[tweak.TradeOffText] + Environment.NewLine + Environment.NewLine + text["ui.tweaks.confirm"],
                    row.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            Status = text[row.IsRevert ? "ui.tweaks.reverting" : "ui.tweaks.applying"] + " " + row.Name;
            TweakResult result;
            bool noRestorePoint = false;
            await _reading.WaitAsync(); // never read states while they are being written
            try
            {
                if (row.IsRevert) result = await Task.Run(() => engine.Revert(row.Id));
                else
                {
                    var batch = await engine.ApplyAsync([row.Id]);
                    result = batch.Results[0];
                    noRestorePoint = privileges.IsElevated && !batch.RestorePointCreated;
                }
            }
            finally { _reading.Release(); }
            if (result.Success && tweak.RequiresReboot)
            {
                ToggleRebootPending(row.Id);
                NotifyReboot();
            }
            outcome = row.Name + ": " + result.Message;
            if (result.Success && noRestorePoint) outcome += " " + text["ui.tweaks.no_restore_point"];
        }
        catch (Exception ex)
        {
            outcome = row.Name + ": " + ex.Message;
        }
        // A failed write can be partial, so the rows are read again either way.
        if (page != _pageId) return;
        await LoadAsync(page);
        if (page == _pageId) Status = outcome;
    }

    private (IReadOnlyList<TweakRow>, bool) Read(string[] categories)
    {
        var engine = _engine ??= createEngine();
        bool safeMode = new AntiCheatGuardService().SafeMode;
        bool needsAdmin = false;
        var rows = new List<TweakRow>();
        foreach (var tweak in engine.Tweaks.Where(t => categories.Contains(t.Category)))
        {
            var gate = engine.Gate(tweak.Id);
            needsAdmin |= !gate.Allowed && gate.Reason == PrivilegeService.AdminRequired && !privileges.IsElevated;
            var (risk, riskColor) = tweak.Risk switch
            {
                RiskLevel.Safe => ("\u2713 ", Green),
                RiskLevel.Moderate => ("\u25B2 ", Amber),
                RiskLevel.Advanced => ("\u25A0 ", Orange),
                _ => ("\u2715 ", Red),
            };
            string state, color, detail = "";
            bool canApply = false, canRevert = false;
            TweakState? observed = null;
            try
            {
                // Revert stays available under an anti-cheat block or when the hardware is absent.
                canRevert = gate.Allowed && engine.HasSnapshot(tweak.Id);
                if (!gate.Allowed)
                {
                    state = "\U0001F512 " + (gate.Reason == PrivilegeService.AdminRequired
                        ? PrivilegeService.AdminRequired : text["ui.state.locked"]);
                    color = Grey;
                    detail = gate.Reason!;
                }
                else if (safeMode && !tweak.AntiCheatSafe)
                {
                    state = "\U0001F512 " + text["ui.state.anticheat"];
                    color = Grey;
                    detail = text["ui.state.anticheat.detail"];
                }
                else
                {
                    var current = engine.GetState(tweak.Id);
                    observed = current;
                    canApply = current == TweakState.NotApplied && tweak.Risk != RiskLevel.Experimental;
                    (state, color) = current switch
                    {
                    TweakState.Applied => ("\u2713 " + text["ui.state.applied"], Green),
                    TweakState.Drifted => ("\u25B2 " + text["ui.state.drifted"], Amber),
                    TweakState.Unavailable => ("\u2014 " + text["ui.state.unavailable"], Grey),
                    TweakState.Locked => ("\U0001F512 " + text["ui.state.locked"], Grey),
                    _ => ("\u25CB " + text["ui.state.not_applied"], Blue),
                    };
                }
            }
            catch (Exception ex) // one unreadable value must not hide the other rows
            {
                (state, color, detail) = ("? " + text["ui.state.unknown"], Grey, ex.Message);
            }
            var lines = new List<string>
            {
                text["ui.tweaks.improves"] + " " + text[tweak.ImprovesText],
                text["ui.tweaks.tradeoff"] + " " + text[tweak.TradeOffText],
            };
            if (tweak.RequiresReboot) lines.Add(text["ui.tweaks.reboot"]);
            if (tweak.Risk == RiskLevel.Experimental) lines.Add(text["ui.tweaks.experimental"]);
            if (detail.Length > 0) lines.Add(detail);
            if (_rebootPending.Contains(tweak.Id))
                (state, color) = ("\u21BB " + text["ui.state.reboot"], Amber);
            var action = canRevert ? text["ui.tweaks.revert"] : canApply ? text["ui.tweaks.apply"] : "";
            rows.Add(new TweakRow(tweak.Id, action, canRevert, text[tweak.NameKey], risk + text["ui.risk." + tweak.Risk.ToString().ToLowerInvariant()],
                riskColor, state, color, string.Join(Environment.NewLine, lines),
                Describe(tweak, detail))
            {
                Tags = TagsFor(engine, tweak, observed),
                IsFavorite = tweak.IsFavorite,
                FavoriteLabel = text[tweak.IsFavorite ? "ui.favorite.remove" : "ui.favorite.add"],
            });
        }
        return (rows, needsAdmin);
    }

    private TweakDetail Describe(TweakDefinition tweak, string lockReason)
    {
        string YesNo(bool value) => text[value ? "ui.yes" : "ui.no"];
        var meta = string.Join(Environment.NewLine,
            $"{text["ui.inspector.risk"]} {text["ui.risk." + tweak.Risk.ToString().ToLowerInvariant()]}",
            $"{text["ui.inspector.domain"]} {tweak.Domain}",
            $"{text["ui.inspector.evidence"]} {tweak.Evidence}",
            $"{text["ui.inspector.admin"]} {YesNo(tweak.RequiresAdmin == true)}",
            $"{text["ui.inspector.anticheat"]} {YesNo(tweak.AntiCheatSafe)}",
            $"{text["ui.inspector.reboot"]} {YesNo(tweak.RequiresReboot)}");
        var operations = tweak.Operations.Select(op =>
            $"{op.Type}: {string.Join(" \u2192 ", new[] { op.Path, op.Name }.Where(p => p.Length > 0))} = {op.Value.GetRawText()}"
            + (op.Type == OperationType.Registry ? $" ({op.ValueKind})" : ""));
        return new(meta, text[tweak.ImprovesText], text[tweak.TradeOffText], lockReason,
            string.Join(Environment.NewLine + Environment.NewLine, operations));
    }
}
