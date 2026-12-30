namespace TrueFrame.Services;

/// <summary>PageIndex is the value OpenPageCommand takes.</summary>
public sealed record TourStep(string Id, string PageIndex)
{
    public string TitleKey => "ui.tour." + Id + ".title";
    public string TextKey => "ui.tour." + Id + ".text";
}

/// <summary>The 30-second tour: six steps of five seconds. Pure state; the window supplies a one-second timer.</summary>
public sealed class TourModel
{
    public const int SecondsPerStep = 5;

    private int _elapsed;

    public static IReadOnlyList<TourStep> Steps { get; } =
    [
        new("overview", "0"),
        new("windows", "1"),
        new("gameBoost", "2"),
        new("benchmarks", "7"),
        new("backups", "9"),
        new("settings", "11")
    ];

    public int Index { get; private set; }
    public bool IsFinished { get; private set; }

    /// <summary>Stops the automatic advance, for people who need longer to read.</summary>
    public bool IsPaused { get; set; }

    public TourStep Current => Steps[Index];
    public bool CanGoBack => !IsFinished && Index > 0;

    /// <summary>One second has passed. True when the step or the finished state changed.</summary>
    public bool Tick()
    {
        if (IsFinished || IsPaused || ++_elapsed < SecondsPerStep) return false;
        Next();
        return true;
    }

    public void Next()
    {
        if (IsFinished) return;
        _elapsed = 0;
        if (Index == Steps.Count - 1) IsFinished = true;
        else Index++;
    }

    public void Back()
    {
        if (!CanGoBack) return;
        _elapsed = 0;
        Index--;
    }

    public void Skip() => IsFinished = true;

    public void Reset()
    {
        _elapsed = 0;
        Index = 0;
        IsFinished = false;
        IsPaused = false;
    }
}
