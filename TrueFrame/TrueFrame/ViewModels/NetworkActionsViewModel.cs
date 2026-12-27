using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record NetActionRow(string Title, string Detail, string ActionText, bool IsRevert,
    string TweakId, RiskLevel Risk, string TradeOff, Action? Apply);

/// <summary>Per-adapter and IP stack changes: RSS, Realtek offloads, NetBIOS and interface metrics.</summary>
public sealed class NetworkActionsViewModel : ObservableObject
{
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly NetworkOptimizerService _nics;
    private readonly NetworkStackService _stack;
    private readonly UiText _text;
    private IReadOnlyList<NetActionRow> _rows = [];
    private string _status = "", _findings = "";
    private bool _busy;

    public NetworkActionsViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _backup = backup;
        _privileges = privileges;
        _tweakList = tweakList;
        _text = text;
        var guard = new AntiCheatGuardService();
        _nics = new NetworkOptimizerService(backup, guard);
        _stack = new NetworkStackService(_nics, backup, guard);
        RunCommand = new AsyncRelayCommand<NetActionRow>(RunAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        // Restore All Stock changes what these rows should offer.
        tweakList.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TweakListViewModel.BatchStatus) && !tweakList.IsBusy && _rows.Count > 0)
                RefreshCommand.Execute(null);
        };
    }

    public IAsyncRelayCommand<NetActionRow> RunCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IReadOnlyList<NetActionRow> Rows { get => _rows; private set => SetProperty(ref _rows, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Findings { get => _findings; private set => SetProperty(ref _findings, value); }
    public bool IsBusy => _busy;
    public string Heading => _text["ui.netact.heading"];
    public string RefreshText => _text["ui.netact.refresh"];

    private async Task RefreshAsync()
    {
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try
            {
                var (rows, findings) = await Task.Run(Read);
                Rows = rows;
                Findings = findings;
            }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex)
        {
            Rows = [];
            Status = _text["ui.netact.failed"] + " " + ex.Message;
        }
    }

    private (IReadOnlyList<NetActionRow>, string) Read()
    {
        var applied = _backup.GetEntries().SelectMany(e => e.Owners).ToHashSet();
        var rows = new List<NetActionRow>();
        foreach (var nic in _nics.Scan())
        {
            var plans = new List<(string Key, NicPlan Plan)> { ("rss", _nics.PlanRss(nic)) };
            if (nic.Realtek)
            {
                plans.Add(("lso", _nics.PlanLsoOff(nic)));
                plans.Add(("checksum", _nics.PlanChecksumOff(nic)));
            }
            foreach (var (key, plan) in plans)
                rows.Add(Row($"{_text["ui.netact." + key]}: {nic.Name}", plan.TweakId, plan.Risk, plan.Domain,
                    plan.Improves, plan.TradeOff, plan.Unavailable,
                    plan.Changes.Select(c => $"{c.Keyword}: {c.Before ?? "-"} \u2192 {c.After}").ToList(),
                    () => _nics.Apply(plan), applied));
        }
        foreach (var (key, plan) in new[] { ("netbios", _stack.PlanNetbiosOff()), ("metrics", _stack.PlanMetrics()) })
            rows.Add(Row(_text["ui.netact." + key], plan.TweakId, RiskLevel.Moderate, plan.Domain, plan.Improves,
                plan.TradeOff, plan.Unavailable,
                plan.Operations.Select(o => $"{o.Path} \\ {o.Name} = {o.Value.GetRawText()}").ToList(),
                () => _stack.Apply(plan), applied));
        return (rows, string.Join(Environment.NewLine, NetworkStackService.Findings(_stack.Audit())));
    }

    private NetActionRow Row(string title, string id, RiskLevel risk, TweakDomain domain, string improves,
        string tradeOff, string? unavailable, IReadOnlyList<string> changes, Action apply, HashSet<string> applied)
    {
        var lines = new List<string> { $"{risk} \u00B7 {domain}", improves, _text["ui.tweaks.tradeoff"] + " " + tradeOff };
        lines.AddRange(changes);
        string action = "";
        bool revert = false;
        if (!_privileges.CanWriteMachine) lines.Add("\U0001F512 " + PrivilegeService.AdminRequired);
        else if (applied.Contains(id)) (action, revert) = (_text["ui.tweaks.revert"], true);
        else if (unavailable is not null) lines.Add(unavailable);
        else if (changes.Count == 0) lines.Add(_text["ui.netact.already"]);
        else if (risk == RiskLevel.Experimental) lines.Add(_text["ui.tweaks.experimental"]);
        else action = _text["ui.tweaks.apply"];
        return new(title, string.Join(Environment.NewLine, lines), action, revert, id, risk, tradeOff,
            action.Length > 0 && !revert ? apply : null);
    }

    private async Task RunAsync(NetActionRow? row)
    {
        if (row is null || row.ActionText.Length == 0 || _tweakList.IsBusy) return;
        if (!row.IsRevert && row.Risk == RiskLevel.Advanced && MessageBox.Show(
                row.TradeOff + Environment.NewLine + Environment.NewLine + _text["ui.tweaks.confirm"], row.Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _busy = true;
        string outcome;
        try
        {
            await _tweakList.WriteLock.WaitAsync();
            try
            {
                var errors = await Task.Run(() =>
                {
                    if (row.IsRevert) return _backup.Revert(row.TweakId);
                    row.Apply!();
                    return new List<string>();
                });
                outcome = row.Title + ": " + (errors.Count == 0 ? _text["ui.netact.done"] : string.Join("; ", errors));
            }
            finally { _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { outcome = row.Title + ": " + ex.Message; }
        finally { _busy = false; }
        await RefreshAsync();
        Status = outcome;
    }
}
