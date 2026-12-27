using CommunityToolkit.Mvvm.ComponentModel;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record PaletteCommand(string Title, string Hint, bool Enabled, Action Run);

/// <summary>The Ctrl+K list: filters and ranks a fixed set of commands.</summary>
public sealed class CommandPaletteViewModel : ObservableObject
{
    private readonly IReadOnlyList<PaletteCommand> _all;
    private IReadOnlyList<PaletteCommand> _results;
    private PaletteCommand? _selected;
    private string _query = "";

    public CommandPaletteViewModel(IReadOnlyList<PaletteCommand> commands, string searchText)
    {
        _all = commands;
        _results = commands;
        _selected = commands.Count > 0 ? commands[0] : null;
        SearchText = searchText;
    }

    public string SearchText { get; }
    public IReadOnlyList<PaletteCommand> Results { get => _results; private set => SetProperty(ref _results, value); }
    public PaletteCommand? Selected { get => _selected; set => SetProperty(ref _selected, value); }

    public string Query
    {
        get => _query;
        set
        {
            if (!SetProperty(ref _query, value)) return;
            Results = _all.Select(command => (command, score: CommandSearch.Score(command.Title, value)))
                .Where(item => item.score is not null)
                .OrderByDescending(item => item.score)
                .Select(item => item.command)
                .ToList();
            Selected = Results.Count > 0 ? Results[0] : null;
        }
    }

    public void Move(int step)
    {
        if (Results.Count == 0) return;
        int index = -1;
        for (int i = 0; i < Results.Count; i++)
            if (ReferenceEquals(Results[i], Selected)) index = i;
        Selected = Results[Math.Clamp(index + step, 0, Results.Count - 1)];
    }
}
