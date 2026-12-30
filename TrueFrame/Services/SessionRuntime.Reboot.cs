namespace TrueFrame.Services;

public sealed partial class SessionRuntime
{
    /// <summary>Null while no watcher is running: boost paused or locked, or nothing to watch.</summary>
    public IReadOnlyList<string>? RunningGames() =>
        _watcher is { IsWatching: true } watcher ? watcher.Session.Games : null;
}
