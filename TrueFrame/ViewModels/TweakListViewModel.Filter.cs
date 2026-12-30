using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed class FilterChipItem(TweakChip chip, string label, Action changed) : ObservableObject
{
    private bool _isChecked;
    public TweakChip Chip => chip;
    public string Label => label;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) changed();
        }
    }
}

/// <summary>Search, filter chips and favorites. Chip choices stay while moving between tweak pages.</summary>
public sealed partial class TweakListViewModel
{
    private IReadOnlyList<TweakRow> _allRows = [];
    private IReadOnlyList<FilterChipItem>? _chips;
    private string _searchText = "", _filterNote = "";
    private RelayCommand? _clearFilters;
    private AsyncRelayCommand<TweakRow>? _favorite;
    private bool? _battery;

    public IReadOnlyList<FilterChipItem> Chips => _chips ??= Enum.GetValues<TweakChip>()
        .Where(c => c != TweakChip.None)
        .Select(c => new FilterChipItem(c, text["ui.filter.chip." + c.ToString().ToLowerInvariant()], ApplyFilter))
        .ToList();

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? "")) ApplyFilter();
        }
    }

    public string FilterNote { get => _filterNote; private set => SetProperty(ref _filterNote, value); }
    public string SearchLabel => text["ui.filter.search"];
    public string ClearFiltersText => text["ui.filter.clear"];
    public IRelayCommand ClearFiltersCommand => _clearFilters ??= new(() =>
    {
        SearchText = "";
        foreach (var chip in Chips) chip.IsChecked = false;
    });
    public IAsyncRelayCommand<TweakRow> FavoriteCommand => _favorite ??= new(ToggleFavoriteAsync);

    private void ApplyFilter()
    {
        var selected = Chips.Where(c => c.IsChecked).Aggregate(TweakChip.None, (all, c) => all | c.Chip);
        var shown = _allRows.Where(r => TweakFilter.Matches(selected, r.Tags, SearchText, r.Name)).ToList();
        Rows = shown;
        FilterNote = shown.Count == _allRows.Count ? ""
            : $"{text["ui.filter.count"]} {shown.Count}/{_allRows.Count}";
    }

    private TweakChip TagsFor(TweakEngineService engine, TweakDefinition tweak, TweakState? state)
    {
        var tags = tweak.Risk switch
        {
            RiskLevel.Safe => TweakChip.Safe,
            RiskLevel.Moderate => TweakChip.Moderate,
            RiskLevel.Advanced => TweakChip.Advanced,
            _ => TweakChip.Experimental,
        };
        tags |= tweak.RequiresAdmin == true ? TweakChip.Admin : TweakChip.StandardUser;
        if (tweak.Domain is { } domain)
        {
            if (domain.HasFlag(TweakDomain.Udp)) tags |= TweakChip.Udp;
            if (domain.HasFlag(TweakDomain.Tcp)) tags |= TweakChip.Tcp;
        }
        if (tweak.RequiresReboot) tags |= TweakChip.NeedsReboot;
        if (tweak.AntiCheatSafe) tags |= TweakChip.AntiCheatSafe;
        if (tweak.IsFavorite) tags |= TweakChip.Starred;
        if (state == TweakState.Drifted) tags |= TweakChip.Drifted;
        try
        {
            if (engine.HasSnapshot(tweak.Id)) tags |= TweakChip.Modified;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); } // the row already shows the error
        if (state != TweakState.Unavailable
            && RecommendedPreset.Includes(tweak, _battery ??= RecommendedPreset.HasBattery()))
            tags |= TweakChip.Recommended;
        return tags;
    }

    private async Task ToggleFavoriteAsync(TweakRow? row)
    {
        if (row is null || _engine is not { } engine) return;
        var page = _pageId;
        TweakResult result;
        try
        {
            await _reading.WaitAsync(); // the catalog list must not change while rows are being read
            try { result = engine.SetFavorite(row.Id, !row.IsFavorite); }
            finally { _reading.Release(); }
        }
        catch (Exception ex) { result = new(row.Id, false, ex.Message); }
        if (page != _pageId) return;
        await LoadAsync(page);
        if (page == _pageId && !result.Success) Status = row.Name + ": " + result.Message;
    }
}
