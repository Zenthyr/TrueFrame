namespace TrueFrame.Services;

/// <summary>
/// Keeps heavy tests out of a running game: refuses to start one, and cancels one when a game starts.
/// Polls only while a test runs, so it costs nothing when idle.
/// </summary>
public static class GameGuard
{
    private static readonly TimeSpan DefaultPoll = TimeSpan.FromSeconds(2);

    /// <summary>The game that blocked or stopped the test, or null when the result is usable.</summary>
    public static async Task<string?> RunAsync(Func<string?> runningGame, CancellationTokenSource cancel,
        Func<CancellationToken, Task> test, TimeSpan? poll = null)
    {
        if (runningGame() is { } running) return running;
        string? stoppedBy = null;
        using var done = new CancellationTokenSource();

        async Task WatchAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(poll ?? DefaultPoll, done.Token);
                    if (runningGame() is not { } game) continue;
                    stoppedBy = game;
                    cancel.Cancel();
                    return;
                }
            }
            catch (OperationCanceledException) { } // the test finished first
        }

        var watch = WatchAsync();
        try { await test(cancel.Token); }
        catch (Exception) when (stoppedBy is not null) { } // whatever the cancelled test threw
        finally
        {
            done.Cancel();
            await watch;
        }
        return stoppedBy;
    }

    /// <summary>The same for a test that returns a value; the value is only set when Game is null.</summary>
    public static async Task<(string? Game, T? Result)> MeasureAsync<T>(Func<string?> runningGame,
        CancellationTokenSource cancel, Func<CancellationToken, Task<T>> test, TimeSpan? poll = null)
    {
        T? result = default;
        var game = await RunAsync(runningGame, cancel, async token => result = await test(token), poll);
        return game is null ? (null, result) : (game, default);
    }
}
