using CommunityToolkit.Mvvm.ComponentModel;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record SetupGenreOption(SetupGenre Value, string Label);

/// <summary>State of the first-run setup window. It only collects answers.</summary>
public sealed partial class SetupViewModel : ObservableObject
{
    private readonly SetupContext _context;
    private readonly Func<string, string> _lookup;

    [ObservableProperty]
    private bool _laptop;

    [ObservableProperty]
    private bool _antiCheatSafeMode;

    [ObservableProperty]
    private SetupGenre _genre;

    [ObservableProperty]
    private bool _simpleMode;

    public SetupViewModel(SetupContext context, AppSettings settings, Func<string, string> lookup)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(lookup);
        _context = context;
        _lookup = lookup;
        var start = SetupAnswers.Defaults(context, settings);
        _laptop = start.Laptop;
        _antiCheatSafeMode = start.AntiCheatSafeMode;
        _genre = start.Genre;
        _simpleMode = start.SimpleMode;
        Genres =
        [
            new(SetupGenre.CompetitiveShooter, lookup("ui.setup.genre.shooter")),
            new(SetupGenre.Moba, lookup("ui.setup.genre.moba")),
            new(SetupGenre.Other, lookup("ui.setup.genre.other"))
        ];
    }

    public IReadOnlyList<SetupGenreOption> Genres { get; }
    public SetupAnswers Answers => new SetupAnswers(Laptop, AntiCheatSafeMode, Genre, SimpleMode).Enforce(_context);
    public bool CanChangeSafeMode => !_context.AntiCheatDetected;

    public string Title => _lookup("ui.setup.title");
    public string LaptopText => _lookup("ui.setup.laptop");
    public string ModeText => _lookup(_context.IsElevated ? "ui.setup.admin" : "ui.setup.standard");
    public string SafeModeText => _lookup("ui.setup.safemode");
    public string SafeModeNote => _lookup(_context.AntiCheatDetected ? "ui.setup.safemode.locked" : "ui.setup.safemode.note");
    public string GenreText => _lookup("ui.setup.genre");
    public string SimpleText => _lookup("ui.setup.simple");
    public string SuggestionText =>
        _lookup(Answers.Suggest() == SetupPreset.Competitive ? "ui.setup.suggest.competitive" : "ui.setup.suggest.balanced");
    public string FinishText => _lookup("ui.setup.finish");
    public string SkipText => _lookup("ui.setup.skip");

    partial void OnLaptopChanged(bool value) => OnPropertyChanged(nameof(SuggestionText));

    partial void OnGenreChanged(SetupGenre value) => OnPropertyChanged(nameof(SuggestionText));
}
