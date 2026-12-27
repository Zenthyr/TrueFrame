using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Null means not measured. Temperatures are GPU core; throttle and frametime have no data source yet.</summary>
public sealed record SessionSummary(string Game, DateTimeOffset Started, TimeSpan Duration, double? AverageTemp,
    double? MaxTemp, int PingsSent, int PingsLost, int LossSpikes, int? ThrottleEvents, double? WorstFrameMs);

/// <summary>Opt-in, offline post-game data. Nothing is shown during the game.</summary>
public sealed class SessionSummaryService(string dataDirectory, Func<double?>? temperature = null,
    Func<Task<bool?>>? probe = null, TimeSpan? interval = null, Func<bool>? enabled = null) : IDisposable
{
    private const int Keep = 50;
    private readonly object _gate = new();
    private readonly List<double> _temps = new();
    private System.Threading.Timer? _timer;
    private string? _game;
    private DateTimeOffset _started;
    private int _sent, _lost, _spikes, _busy, _session;
    private bool _losing;
    private string FilePath => Path.Combine(dataDirectory, "sessions.json");

    public bool Enabled { get; set; }
    public event Action<SessionSummary>? Completed;

    public void Begin(string game)
    {
        lock (_gate)
        {
            if (_game is not null || !(enabled?.Invoke() ?? Enabled)) return;
            _game = game;
            _started = DateTimeOffset.Now;
            _temps.Clear();
            _sent = _lost = _spikes = 0;
            _losing = false;
            _session++;
            var period = interval ?? TimeSpan.FromSeconds(5);
            _timer = new System.Threading.Timer(_ => _ = SampleAsync(), null, period, period);
        }
    }

    public async Task SampleAsync()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            int session;
            double? t = null;
            bool? reply = null;
            lock (_gate)
            {
                if (_game is null) return;
                session = _session;
                // Read under the lock, so no read can start after End and reopen the sensor.
                try { t = temperature?.Invoke(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            }
            try { if (probe is not null) reply = await probe(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            lock (_gate)
            {
                if (_game is null || session != _session) return;
                if (t is { } value) _temps.Add(value);
                if (reply is not { } ok) return;
                _sent++;
                if (!ok) { _lost++; if (!_losing) _spikes++; }
                _losing = !ok;
            }
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    public SessionSummary? End()
    {
        SessionSummary summary;
        lock (_gate)
        {
            if (_game is null) return null;
            _timer?.Dispose();
            _timer = null;
            summary = new SessionSummary(_game, _started, DateTimeOffset.Now - _started,
                _temps.Count == 0 ? null : _temps.Average(), _temps.Count == 0 ? null : _temps.Max(),
                _sent, _lost, _spikes, null, null);
            _game = null;
            var history = Load().Append(summary).TakeLast(Keep).ToList();
            Directory.CreateDirectory(dataDirectory);
            SnapshotPolicy.RejectLinks(dataDirectory, FilePath, FilePath + ".tmp");
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(history));
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
        }
        Completed?.Invoke(summary);
        return summary;
    }

    public IReadOnlyList<SessionSummary> Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<List<SessionSummary>>(File.ReadAllText(FilePath)) ?? new()
                : new List<SessionSummary>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new List<SessionSummary>();
        }
    }

    public void Dispose() { _timer?.Dispose(); _timer = null; }
}
