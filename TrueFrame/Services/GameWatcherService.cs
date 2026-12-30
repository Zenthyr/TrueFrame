using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Applies a game's profile when it starts and undoes the session changes when the last game exits.
/// Uses WMI process events, or polling where this account may not subscribe to them.
/// </summary>
public sealed class GameWatcherService(TimerAndStandbyRamService timer, NvApiService? nvidia = null,
    ProfileStoreService? profileStore = null, ProcessRuleService? rules = null,
    IProcessAccess? processes = null, IdleStateService? idle = null,
    SessionSummaryService? summary = null, AlertSilenceService? silence = null) : IDisposable
{
    private static readonly string[] Shell = { "explorer", "SearchHost", "StartMenuExperienceHost", "WidgetService" };
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private readonly IProcessAccess _processes = processes ?? new WindowsProcessAccess();
    private readonly Dictionary<int, string> _running = new();
    private readonly object _gate = new();
    private Dictionary<string, GameProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private ManagementEventWatcher? _starts, _stops;
    private System.Threading.Timer? _poll;
    private bool _active, _shellSuspended, _idleOff;
    private DateTimeOffset _since;

    /// <summary>Games being boosted and when the current session began.</summary>
    public (IReadOnlyList<string> Games, DateTimeOffset? Since) Session
    {
        get
        {
            lock (_gate) return (_running.Values.Distinct().ToList(), _running.Count == 0 ? null : _since);
        }
    }

    public bool IsWatching
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    /// <summary>Extra process names without .exe that use the default boost and the settings below.</summary>
    public HashSet<string> Games { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ConsoleMode { get; set; }
    /// <summary>Digital Vibrance for games without a profile; 0 leaves it alone.</summary>
    public int GameVibrance { get; set; }
    public event Action<string>? Warning;

    public void ReloadProfiles()
    {
        if (profileStore is null) return;
        var loaded = profileStore.Load();
        foreach (var error in loaded.Errors) Warning?.Invoke(error);
        lock (_gate)
            _profiles = loaded.Profiles.ToDictionary(p => p.ProcessName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Does nothing, at no idle cost, when there is no profile or game to watch.</summary>
    public void Start()
    {
        ReloadProfiles();
        lock (_gate)
        {
            if (_running.Count == 0) RestoreIdleStates(); // left over from a crash
            if (_active || (_profiles.Count == 0 && Games.Count == 0)) return;
            _active = true;
        }
        try
        {
            _starts = Watch("Win32_ProcessStartTrace", OnStarted);
            _stops = Watch("Win32_ProcessStopTrace", OnStopped);
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            DisposeWatchers();
            Warning?.Invoke($"Process events unavailable, checking every {PollInterval.TotalSeconds:0} s: {ex.Message}");
            _poll = new System.Threading.Timer(_ => Poll(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _poll.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            return;
        }
        foreach (var process in Process.GetProcesses())
            using (process) OnStarted(process.Id);
    }

    private static ManagementEventWatcher Watch(string source, Action<int> handler)
    {
        var watcher = new ManagementEventWatcher($"SELECT * FROM {source}");
        watcher.EventArrived += (_, e) => handler(Convert.ToInt32(e.NewEvent["ProcessID"]));
        try { watcher.Start(); }
        catch
        {
            watcher.Dispose();
            throw;
        }
        return watcher;
    }

    private bool IsGame(string name) => _profiles.ContainsKey(name) || Games.Contains(name);

    private void Poll()
    {
        try
        {
            var current = new Dictionary<int, string>();
            foreach (var process in Process.GetProcesses())
                using (process)
                {
                    try { current[process.Id] = process.ProcessName; }
                    catch (InvalidOperationException) { } // exited while listing
                }
            lock (_gate)
            {
                if (!_active) return;
                // A different name under the same id means the game exited and the id was reused.
                foreach (var (id, name) in _running.ToList())
                    if (!current.TryGetValue(id, out var now) || now != name) OnStopped(id);
                foreach (var (id, name) in current)
                    if (IsGame(name) && !_running.ContainsKey(id)) OnStarted(id);
            }
        }
        catch (Exception ex) { Warning?.Invoke("Game check failed: " + ex.Message); } // timer must not throw
        finally
        {
            lock (_gate)
                if (_active) _poll?.Change(PollInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnStarted(int id)
    {
        lock (_gate)
        {
            if (!_active) return;
            try
            {
                // The trace event can truncate names, so look the process up.
                using var process = Process.GetProcessById(id);
                var name = process.ProcessName;
                using var current = Process.GetCurrentProcess();
                if (!IsGame(name) || _running.ContainsKey(id) || process.SessionId != current.SessionId) return;
                _running[id] = name;

                var profile = _profiles.GetValueOrDefault(name) ?? new GameProfile
                {
                    ProcessName = name, TopologyAffinity = true, ConsoleMode = ConsoleMode, Vibrance = GameVibrance
                };
                StartSession(id, profile);
                Boost(process, profile);
            }
            catch (ArgumentException) { } // already exited
            catch (Exception ex) { Warning?.Invoke($"Could not boost process {id}: {ex.Message}"); }
        }
    }

    private void StartSession(int id, GameProfile profile)
    {
        if (_running.Count == 1) _since = DateTimeOffset.Now;
        if (_running.Count == 1) Step(id, "timer", timer.Start);
        if (_running.Count == 1) Step(id, "session data", () => summary?.Begin(profile.ProcessName));
        if (_running.Count == 1 && silence is not null)
            Step(id, "alert silence", () =>
            {
                foreach (var note in silence.Start()) Warning?.Invoke(note);
            });
        if (nvidia is not null && profile.Vibrance > 0)
            Step(id, "vibrance", () => nvidia.SetVibrance(profile.Vibrance));
        // Suspend counts add up, so suspend once however many games start.
        if (profile.ConsoleMode && !_shellSuspended)
        {
            _shellSuspended = true;
            ForShell(h => Native.NtSuspendProcess(h));
        }
        if (!_idleOff && idle is not null)
            Step(id, "idle states", () =>
            {
                if (!idle.IsEnabledFor(profile.ProcessName)) return;
                idle.Disable(safeMode: true);
                _idleOff = true;
            });
        if (rules is not null && profile.BackgroundRules.Count > 0)
            Step(id, "background rules", () => Report(rules.Apply(profile)));
    }

    private void Boost(Process process, GameProfile profile)
    {
        // profiles.json is user-writable: never raise a process the user could not raise themselves.
        if (_processes.Get(process.Id) is not { Eligible: true })
        {
            Warning?.Invoke($"Not boosting {process.ProcessName}: elevated, protected, or not owned by you.");
            return;
        }
        // Separate steps: an anti-cheat may refuse one and allow another.
        if (profile.HighPriority)
            Step(process.Id, "priority", () => process.PriorityClass = ProcessPriorityClass.High);
        if (profile.DisableEcoQos)
            Step(process.Id, "EcoQoS", () => Native.DisableEcoQos(process.Handle));
        if (profile.TopologyAffinity)
            Step(process.Id, "affinity", () =>
            {
                long mask = CpuTopology.GameMask();
                if (mask != 0) process.ProcessorAffinity = (IntPtr)mask;
            });
    }

    private void Step(int id, string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Warning?.Invoke($"Could not set {what} for process {id}: {ex.Message}"); }
    }

    private void Report(ProcessRuleReport report)
    {
        foreach (var message in report.Messages) Warning?.Invoke(message);
    }

    private void OnStopped(int id)
    {
        lock (_gate)
        {
            if (_running.Remove(id) && _running.Count == 0) Release();
        }
    }

    private void Release()
    {
        timer.Stop();
        try { summary?.End(); }
        catch (Exception ex) { Warning?.Invoke($"Could not save session data: {ex.Message}"); }
        RestoreIdleStates();
        try
        {
            if (silence is not null)
                foreach (var error in silence.Stop()) Warning?.Invoke(error);
        }
        catch (Exception ex) { Warning?.Invoke($"Could not restore alerts: {ex.Message}"); }
        try { nvidia?.RestoreVibrance(); }
        catch (Exception ex) { Warning?.Invoke($"Could not restore vibrance: {ex.Message}"); }
        try { if (rules is not null) Report(rules.Restore()); }
        catch (Exception ex) { Warning?.Invoke($"Could not restore background processes: {ex.Message}"); }
        ResumeShell();
        _shellSuspended = false;
    }

    private void RestoreIdleStates()
    {
        try
        {
            if (idle is not null)
                foreach (var error in idle.Restore()) Warning?.Invoke(error);
            _idleOff = false;
        }
        catch (Exception ex) { Warning?.Invoke($"Could not restore CPU idle states: {ex.Message}"); }
    }

    public static void ResumeShell() => ForShell(h => Native.NtResumeProcess(h));

    private static void ForShell(Action<IntPtr> action)
    {
        int session = Process.GetCurrentProcess().SessionId;
        foreach (var process in Shell.SelectMany(n => Process.GetProcessesByName(n)))
            using (process)
                try { if (process.SessionId == session) action(process.Handle); }
                catch (Exception ex) { Debug.WriteLine(ex.Message); }
    }

    private void DisposeWatchers()
    {
        _starts?.Dispose();
        _stops?.Dispose();
        _starts = _stops = null;
    }

    /// <summary>Stops watching and undoes session changes. <see cref="Start"/> may be called again.</summary>
    public void Stop()
    {
        lock (_gate) _active = false;
        DisposeWatchers(); // outside the lock: an event handler may be waiting for it
        _poll?.Dispose();
        _poll = null;
        lock (_gate)
        {
            if (_running.Count == 0) return;
            _running.Clear();
            Release();
        }
    }

    public void Dispose() => Stop();
}
