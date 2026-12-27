namespace TrueFrame.Services;

/// <summary>Applies a risky change and reverts it unless <see cref="Keep"/> is called in time.</summary>
public sealed class ConfirmKeep(TimeSpan? window = null) : IDisposable
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private Action? _revert;
    private System.Threading.Timer? _timer;
    private int _generation;

    public bool Pending { get { lock (_gate) return _revert is not null; } }
    /// <summary>Raised after a timed revert, or with the reason it failed.</summary>
    public event Action<string>? Reverted;

    public void Run(Action apply, Action revert)
    {
        lock (_gate)
        {
            if (_revert is not null) throw new InvalidOperationException("Keep or revert the pending change first.");
            try { apply(); }
            catch
            {
                revert(); // undo a partial apply
                throw;
            }
            _revert = revert;
            int generation = ++_generation;
            _timer = new System.Threading.Timer(_ => Expire(generation), null,
                window ?? DefaultWindow, Timeout.InfiniteTimeSpan);
        }
    }

    public bool Keep()
    {
        lock (_gate)
        {
            if (_revert is null) return false;
            Clear();
            return true;
        }
    }

    /// <summary>If the revert throws, the change stays pending so it can be retried.</summary>
    public bool RevertNow()
    {
        lock (_gate)
        {
            if (_revert is null) return false;
            _revert();
            Clear();
            return true;
        }
    }

    private void Expire(int generation)
    {
        string message;
        lock (_gate)
        {
            if (generation != _generation || _revert is null) return;
            try
            {
                RevertNow();
                message = "Not confirmed: the change was reverted.";
            }
            catch (Exception ex) { message = "Automatic revert failed: " + ex.Message; }
        }
        Reverted?.Invoke(message);
    }

    private void Clear()
    {
        _timer?.Dispose();
        _timer = null;
        _revert = null;
        _generation++;
    }

    public void Dispose()
    {
        try { RevertNow(); }
        catch (Exception ex) { Reverted?.Invoke("Revert failed: " + ex.Message); }
    }
}
