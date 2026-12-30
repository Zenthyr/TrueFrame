namespace TrueFrame.Services;

public enum RebootChoice { Now, Later, AfterGame }

/// <summary>
/// Decides when "After Game" may prompt again: a game was seen and then none for two checks in a row,
/// so a watcher restart or a quick relaunch does not count as the game ending.
/// </summary>
public sealed class AfterGameGate
{
    private bool _seen;
    private int _empty;

    /// <param name="games">Running games, or null while games cannot be detected.</param>
    public bool Check(IReadOnlyList<string>? games)
    {
        if (games is null || games.Count > 0)
        {
            _seen |= games is not null;
            _empty = 0;
            return false;
        }
        return _seen && ++_empty >= 2;
    }
}
