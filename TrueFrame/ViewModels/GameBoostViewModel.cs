using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record PriorityChoice(RulePriority Value, string Label);

/// <summary>Editable copy of one background process rule.</summary>
public sealed class RuleRow
{
    public RuleRow() { }

    public RuleRow(ProcessRule source)
    {
        ProcessName = source.ProcessName;
        Priority = source.Priority;
        EcoQos = source.EcoQos;
        Affinity = source.AffinityMask == 0 ? "0" : "0x" + source.AffinityMask.ToString("X");
    }

    public string ProcessName { get; set; } = "";
    public RulePriority Priority { get; set; } = RulePriority.Unchanged;
    public bool EcoQos { get; set; }
    public string Affinity { get; set; } = "0";

    /// <summary>Null when the affinity text is not a non-negative number (decimal or 0x hex).</summary>
    public ProcessRule? ToRule()
    {
        var text = Affinity.Trim();
        long mask = 0;
        bool parsed = text.Length == 0
            || (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out mask)
                : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out mask));
        if (!parsed || mask < 0) return null;
        var name = ProcessName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return new ProcessRule { ProcessName = name, Priority = Priority, EcoQos = EcoQos, AffinityMask = mask };
    }
}

public sealed record ReflexChoice(ReflexState Value, string Label);

/// <summary>Editable copy of one profile.</summary>
public sealed class ProfileRow : ObservableObject
{
    private const int MaxRules = 50; // same limit as ProfileStoreService
    private readonly GameProfile _source;

    public ProfileRow(GameProfile source)
    {
        _source = source;
        HighPriority = source.HighPriority;
        Reflex = source.Reflex;
        DisableEcoQos = source.DisableEcoQos;
        TopologyAffinity = source.TopologyAffinity;
        ConsoleMode = source.ConsoleMode;
        Vibrance = source.Vibrance.ToString();
        Rules = new(source.BackgroundRules.Select(rule => new RuleRow(rule)));
        AddRuleCommand = new RelayCommand(() => Rules.Add(new RuleRow()), () => Rules.Count < MaxRules);
        RemoveRuleCommand = new RelayCommand<RuleRow>(rule => { if (rule is not null) Rules.Remove(rule); });
        Rules.CollectionChanged += (_, _) => AddRuleCommand.NotifyCanExecuteChanged();
    }

    public ObservableCollection<RuleRow> Rules { get; }
    public IRelayCommand AddRuleCommand { get; }
    public IRelayCommand<RuleRow> RemoveRuleCommand { get; }
    public string Title => _source.DisplayName.Length > 0
        ? $"{_source.DisplayName} ({_source.ProcessName})" : _source.ProcessName;
    public string ProcessName => _source.ProcessName;
    public ReflexState Reflex { get; set; }
    public bool HighPriority { get; set; }
    public bool DisableEcoQos { get; set; }
    public bool TopologyAffinity { get; set; }
    public bool ConsoleMode { get; set; }
    public string Vibrance { get; set; }

    /// <summary>Null when a number cannot be read; errorKey then names the message to show.</summary>
    public GameProfile? ToProfile(out string errorKey)
    {
        errorKey = "ui.boost.vibrance.tip";
        if (!int.TryParse(Vibrance.Trim(), out var vibrance)) return null;
        errorKey = "ui.boost.rule.affinity.tip";
        var rules = new List<ProcessRule>();
        foreach (var row in Rules)
        {
            if (row.ToRule() is not { } rule) return null;
            rules.Add(rule);
        }
        return _source with
        {
            Reflex = Reflex, HighPriority = HighPriority, DisableEcoQos = DisableEcoQos, TopologyAffinity = TopologyAffinity,
            ConsoleMode = ConsoleMode, Vibrance = vibrance, BackgroundRules = rules
        };
    }
}

/// <summary>Game Boost page: library scan, per-game profiles and the overlay cost meter.</summary>
public sealed class GameBoostViewModel : ObservableObject
{
    /// <summary>Set by the app before the page is shown.</summary>
    public DefenderExclusionViewModel? Exclusions { get; set; }

    private readonly ProfileStoreService _store;
    private readonly GameLibraryService _library;
    private readonly OverlayTaxService _overlays = new();
    private readonly UiText _text;
    private string _status = "", _overlayResult = "";

    public GameBoostViewModel(ProfileStoreService store, PrivilegeService privileges, UiText text)
    {
        _store = store;
        _library = new GameLibraryService(store);
        _text = text;
        var gate = privileges.Check(writesMachine: false, writesPerUser: true);
        CanWrite = gate.Allowed;
        LockReason = gate.Reason ?? "";
        ScanCommand = new AsyncRelayCommand(ScanAsync);
        AddCommand = new RelayCommand<DetectedGame>(Add, _ => CanWrite);
        SaveCommand = new RelayCommand<ProfileRow>(Save, _ => CanWrite);
        RemoveCommand = new RelayCommand<ProfileRow>(Remove, _ => CanWrite);
        MeasureCommand = new AsyncRelayCommand(MeasureAsync);
        CanDriver = privileges.CanWriteMachine;
        CapCommand = Driver((nv, row) =>
        {
            var cap = nv.ApplyFrameCap(row.ProcessName, PowerSourceService.ReadRefresh().Item3);
            return string.Format(CultureInfo.CurrentCulture, _text["ui.boost.nv.capped"], cap);
        });
        UncapCommand = Driver((nv, row) => { nv.RevertFrameCap(row.ProcessName); return _text["ui.boost.nv.restored"]; });
        AnselOffCommand = Driver((nv, row) => { nv.DisableAnsel(row.ProcessName); return _text["ui.boost.nv.done"]; });
        AnselRestoreCommand = Driver((nv, row) => { nv.RevertAnsel(row.ProcessName); return _text["ui.boost.nv.restored"]; });
        ReflexCommand = Driver((nv, row) =>
        {
            if (row.ToProfile(out var errorKey) is not { } profile) return _text[errorKey];
            return _text[nv.ApplyReflexGuard(profile) ? "ui.boost.nv.done" : "ui.boost.nv.reflex.inactive"];
        });
    }

    private bool _driverBusy;

    /// <summary>Set by the app. Driver profile writes need administrator rights.</summary>
    public NvApiService? Nvidia { get; set; }
    public bool CanDriver { get; }
    public string DriverLock => CanDriver ? "" : PrivilegeService.AdminRequired;
    public IAsyncRelayCommand<ProfileRow> CapCommand { get; }
    public IAsyncRelayCommand<ProfileRow> UncapCommand { get; }
    public IAsyncRelayCommand<ProfileRow> AnselOffCommand { get; }
    public IAsyncRelayCommand<ProfileRow> AnselRestoreCommand { get; }
    public IAsyncRelayCommand<ProfileRow> ReflexCommand { get; }
    public string DriverHeading => _text["ui.boost.nv.heading"];
    public string CapText => _text["ui.boost.nv.cap"];
    public string CapTip => _text["ui.boost.nv.cap.tip"];
    public string UncapText => _text["ui.boost.nv.uncap"];
    public string AnselOffText => _text["ui.boost.nv.ansel.off"];
    public string AnselRestoreText => _text["ui.boost.nv.ansel.restore"];
    public string AnselTip => _text["ui.boost.nv.ansel.tip"];
    public string ReflexLabel => _text["ui.boost.nv.reflex"];
    public string ReflexApplyText => _text["ui.boost.nv.reflex.apply"];
    public string ReflexTip => _text["ui.boost.nv.reflex.tip"];
    public string RebarNote => _text["ui.boost.nv.rebar"];
    public IReadOnlyList<ReflexChoice> ReflexChoices =>
    [
        new(ReflexState.Unknown, _text["ui.boost.nv.reflex.unknown"]),
        new(ReflexState.On, _text["ui.boost.nv.reflex.on"]),
        new(ReflexState.Off, _text["ui.boost.nv.reflex.off"]),
    ];

    private IAsyncRelayCommand<ProfileRow> Driver(Func<NvApiService, ProfileRow, string> action) =>
        new AsyncRelayCommand<ProfileRow>(async row =>
        {
            if (row is null || _driverBusy || Nvidia is not { } nvidia) return;
            _driverBusy = true;
            try { Status = row.ProcessName + ": " + await Task.Run(() => action(nvidia, row)); }
            catch (Exception ex) { Status = row.ProcessName + ": " + ex.Message; }
            finally { _driverBusy = false; }
        }, _ => CanDriver);

    /// <summary>Set by the app so the game watcher picks up saved changes.</summary>
    public Action? ProfilesChanged { get; set; }
    public bool CanWrite { get; }
    public string LockReason { get; }
    public ObservableCollection<ProfileRow> Profiles { get; } = new();
    public ObservableCollection<DetectedGame> Found { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string OverlayResult { get => _overlayResult; private set => SetProperty(ref _overlayResult, value); }

    public IAsyncRelayCommand ScanCommand { get; }
    public IRelayCommand<DetectedGame> AddCommand { get; }
    public IRelayCommand<ProfileRow> SaveCommand { get; }
    public IRelayCommand<ProfileRow> RemoveCommand { get; }
    public IAsyncRelayCommand MeasureCommand { get; }

    public string ProfilesHeading => _text["ui.boost.profiles"];
    public string LibraryHeading => _text["ui.boost.library"];
    public string OverlayHeading => _text["ui.boost.overlay"];
    public string ScanText => _text["ui.boost.scan"];
    public string AddText => _text["ui.boost.add"];
    public string SaveText => _text["ui.boost.save"];
    public string RemoveText => _text["ui.boost.remove"];
    public string MeasureText => _text["ui.boost.measure"];
    public string HighPriorityText => _text["ui.boost.priority"];
    public string HighPriorityTip => _text["ui.boost.priority.tip"];
    public string EcoText => _text["ui.boost.eco"];
    public string EcoTip => _text["ui.boost.eco.tip"];
    public string AffinityText => _text["ui.boost.affinity"];
    public string AffinityTip => _text["ui.boost.affinity.tip"];
    public string ConsoleText => _text["ui.boost.console"];
    public string ConsoleTip => _text["ui.boost.console.tip"];
    public string VibranceText => _text["ui.boost.vibrance"];
    public string VibranceTip => _text["ui.boost.vibrance.tip"];
    public string OverlayNote => _text["ui.boost.overlay.note"];
    public string RulesText => _text["ui.boost.rules"];
    public string AddRuleText => _text["ui.boost.rule.add"];
    public string RemoveRuleText => _text["ui.boost.rule.remove"];
    public string RuleNameText => _text["ui.boost.rule.name"];
    public string RulePriorityText => _text["ui.boost.rule.priority"];
    public string RuleEcoText => _text["ui.boost.rule.eco"];
    public string RuleAffinityText => _text["ui.boost.rule.affinity"];
    public string RuleNameTip => _text["ui.boost.rule.name.tip"];
    public string RulePriorityTip => _text["ui.boost.rule.priority.tip"];
    public string RuleEcoTip => _text["ui.boost.rule.eco.tip"];
    public string RuleAffinityTip => _text["ui.boost.rule.affinity.tip"];
    public string RulesNote => _text["ui.boost.rules.note"];
    public IReadOnlyList<PriorityChoice> Priorities =>
    [
        new(RulePriority.Unchanged, _text["ui.boost.rule.unchanged"]),
        new(RulePriority.BelowNormal, _text["ui.boost.rule.below"]),
        new(RulePriority.Idle, _text["ui.boost.rule.idle"]),
    ];
    public string EmptyText => Profiles.Count == 0 ? _text["ui.boost.empty"] : "";

    public void Show(string pageId)
    {
        if (pageId == "game_boost") Reload();
    }

    // Unsaved edits are dropped on reload, so this runs only on page open and after a change.
    private void Reload()
    {
        try
        {
            var loaded = _store.Load();
            Profiles.Clear();
            foreach (var profile in loaded.Profiles) Profiles.Add(new ProfileRow(profile));
            Status = string.Join(Environment.NewLine, loaded.Errors);
        }
        catch (Exception ex) { Status = ex.Message; }
        OnPropertyChanged(nameof(EmptyText));
    }

    private async Task ScanAsync()
    {
        try
        {
            var result = await Task.Run(_library.Scan);
            Found.Clear();
            foreach (var game in result.Games) Found.Add(game);
            var lines = new List<string> { $"{result.Games.Count} {_text["ui.boost.found"]}" };
            lines.AddRange(result.Errors);
            Status = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    // Only the affected row changes, so unsaved edits on other profiles are kept.
    private void Add(DetectedGame? game)
    {
        if (game is null) return;
        Apply(() => _library.AddToProfiles(game), () =>
        {
            var added = _store.Load().Profiles.FirstOrDefault(p =>
                p.ProcessName.Equals(game.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (added is not null) Profiles.Add(new ProfileRow(added));
        });
    }

    private void Save(ProfileRow? row)
    {
        if (row is null) return;
        if (row.ToProfile(out var errorKey) is { } profile) Apply(() => _store.Save(profile), () => { });
        else Status = _text[errorKey];
    }

    private void Remove(ProfileRow? row)
    {
        if (row is not null) Apply(() => _store.Remove(row.ProcessName), () => Profiles.Remove(row));
    }

    private void Apply(Func<ProfileSaveResult> change, Action updateList)
    {
        try
        {
            var result = change();
            if (result.Success)
            {
                updateList();
                OnPropertyChanged(nameof(EmptyText));
                ProfilesChanged?.Invoke();
            }
            Status = result.Message;
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task MeasureAsync()
    {
        try
        {
            OverlayResult = _text["ui.boost.measuring"];
            var costs = await _overlays.MeasureAsync(TimeSpan.FromSeconds(5));
            OverlayResult = costs.Count == 0 ? _text["ui.boost.overlay.none"]
                : string.Join(Environment.NewLine, costs.Select(c =>
                    $"{c.Product}: CPU {c.CpuPercent:0.0}%, RAM {c.RamMb:0} MB, " +
                    $"GPU {(c.GpuPercent is { } g ? g.ToString("0.0") + "%" : "n/a")}, " +
                    $"VRAM {(c.VramMb is { } v ? v.ToString("0") + " MB" : "n/a")}"));
        }
        catch (Exception ex) { OverlayResult = ex.Message; }
    }
}
