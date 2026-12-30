using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>What the window and the tray share: single instance, log, crash recovery and the game watcher.
/// Uses no WPF types. Call everything except <see cref="Log"/> and <see cref="End"/> from the thread that acquired the instance.</summary>
public sealed partial class SessionRuntime
{
    private const string MutexName = @"Global\TrueFrame";
    private const string SignalName = @"Local\TrueFrame.Show";

    private Mutex? _instance;
    private EventWaitHandle? _signal;
    private RegisteredWaitHandle? _wait;
    private Action? _onSignal;
    private TimerAndStandbyRamService? _timer;
    private GameWatcherService? _watcher;
    private GpuTemperatureSource? _gpuTemperature;

    public PrivilegeService Privileges { get; private set; } = null!;
    public RegistryBackupService Backup { get; private set; } = null!;
    public NvApiService Nvidia { get; private set; } = null!;
    public ProcessRuleService Rules { get; private set; } = null!;
    public CrashWatchdogService Watchdog { get; private set; } = null!;
    public SessionSummaryService Sessions { get; private set; } = null!;
    public string? LogDirectory { get; private set; }
    public bool BoostPaused { get; private set; }
    /// <summary>Set by Restore All Stock; the watcher then stays stopped.</summary>
    public bool BoostLocked { get; private set; }

    public (IReadOnlyList<string> Games, DateTimeOffset? Since) Session =>
        _watcher?.Session ?? (Array.Empty<string>(), null);

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    public bool AcquireInstance()
    {
        try
        {
            var mutex = new Mutex(true, MutexName, out bool first);
            if (first) _instance = mutex;
            else mutex.Dispose();
            return first;
        }
        catch (UnauthorizedAccessException) { return false; } // held by an elevated instance
    }

    public void ReleaseInstance()
    {
        StopListening();
        _displayLayouts?.Dispose(); // reverts an unconfirmed layout
        DisposePanicHotkey(); // a successor must be able to register it
        _instance?.ReleaseMutex();
        _instance?.Dispose();
        _instance = null;
    }

    /// <summary>The callback runs on a thread-pool thread.</summary>
    public void ListenForSecondLaunch(Action onSignal)
    {
        StopListening();
        _onSignal = onSignal;
        try
        {
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
            _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => onSignal(), null,
                Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Log("Second-launch signal unavailable: " + ex.Message);
        }
    }

    private void StopListening()
    {
        _wait?.Unregister(null);
        _wait = null;
        _signal?.Dispose();
        _signal = null;
    }

    public static bool SignalRunningInstance()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(SignalName, out var signal)) return false;
            using (signal)
            {
                AllowSetForegroundWindow(-1); // ASFW_ANY: pass on this process's foreground right
                return signal.Set();
            }
        }
        catch (UnauthorizedAccessException) { return false; } // the running copy is elevated
    }

    /// <summary>Releases the session so <paramref name="start"/> can launch a successor. If it does not,
    /// the session is taken back; <paramref name="lost"/> runs when another instance got there first.</summary>
    public bool HandOver(Func<bool> start, Action lost)
    {
        _watcher?.Stop(); // the successor must not find session changes still in place
        ReleaseInstance();
        bool started = false;
        try { return started = start(); }
        finally
        {
            if (!started)
            {
                if (!AcquireInstance()) lost();
                else
                {
                    if (_onSignal is { } onSignal) ListenForSecondLaunch(onSignal);
                    if (_onPanic is { } onPanic) RegisterPanicHotkey(onPanic);
                    ResumeWatcher();
                }
            }
        }
    }

    public void Initialize()
    {
        Privileges = new PrivilegeService();
        try { GameWatcherService.ResumeShell(); } // in case Console Mode was interrupted
        catch (Exception ex) { Debug.WriteLine(ex.Message); }
        Backup = new RegistryBackupService(Privileges);
        LogDirectory = Privileges.IsElevated ? Backup.SystemStoreDirectory : Backup.UserStoreDirectory;
        Nvidia = new NvApiService(Backup.SystemStoreDirectory, Backup.UserStoreDirectory);
        Rules = new ProcessRuleService(Backup.UserStoreDirectory, Privileges);
        var settings = new AppSettingsStore(Backup.UserStoreDirectory, Privileges);
        // Read when each game starts, so the Settings checkbox applies without a restart.
        var temperature = _gpuTemperature = new GpuTemperatureSource(Log);
        Sessions = new SessionSummaryService(Backup.UserStoreDirectory, temperature.Read, ProbeAsync,
            enabled: () => Privileges.CanWritePerUser && settings.Load(out _).PostGameSummary);
        Sessions.Completed += _ => temperature.Close();
    }

    /// <summary>One ping for the opt-in session summary. Null means it could not be sent.</summary>
    private static async Task<bool?> ProbeAsync()
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", 1000).ConfigureAwait(false);
            return reply.Status == IPStatus.Success;
        }
        catch (PingException) { return null; }
    }

    /// <summary>A crash during Auto-Bisect must not leave its test tweak applied.</summary>
    public void RecoverBisect() => TryRun("Auto-Bisect recovery", () =>
    {
        var bisect = new AutoBisectService(Backup, new AntiCheatGuardService(),
            new PresentMonBenchmarkService(Backup, Privileges));
        foreach (var message in bisect.RecoverPending()) Log(message);
    });

    /// <summary>Undoes what a crash left behind and arms the overclock watchdog.</summary>
    public void RecoverSession()
    {
        if (Privileges.CanWritePerUser) TryRun("Vibrance recovery", Nvidia.RestoreVibrance);
        TryRun("Background process recovery", () =>
        {
            foreach (var message in Rules.Restore().Messages) Log(message);
        });
        TryRun("Alert silence recovery", () =>
        {
            foreach (var message in CreateAlertSilence().Stop()) Log(message);
        });
        TryRun("CPU idle recovery", () =>
        {
            foreach (var message in new IdleStateService(Backup, Privileges).Restore()) Log(message);
        });
        var nvidia = Nvidia;
        Watchdog = new CrashWatchdogService(Backup.SystemStoreDirectory, resetGpuOffsets: () => Task.Run(nvidia.ResetClocks));
        nvidia.BeforeOverclock = Watchdog.Arm;
    }

    private AlertSilenceService CreateAlertSilence()
    {
        var settings = new AppSettingsStore(Backup.UserStoreDirectory, Privileges);
        return new(Backup, Privileges, new AntiCheatGuardService(), () => settings.Load(out _).AlertSilence);
    }

    /// <summary>Returns a notice for the user, or null.</summary>
    public async Task<string?> RecoverOverclockAsync()
    {
        try { return await Watchdog.RecoverAsync(); }
        catch (Exception ex) // for example a Standard User cannot reset GPU clocks
        {
            Log("Overclock recovery: " + ex.Message);
            return "An unconfirmed overclock could not be reset. Run TrueFrame as Administrator. " + ex.Message;
        }
    }

    /// <summary>A boosted game that is running now, or null.</summary>
    public string? RunningGame => _watcher?.Session.Games.FirstOrDefault();

    public void StartWatcher()
    {
        _timer = new TimerAndStandbyRamService
        {
            ThresholdMb = new AppSettingsStore(Backup.UserStoreDirectory, Privileges).Load(out _).Alerts.RamPurgeMb,
        };
        bool vibrance = Privileges.CanWritePerUser
            && File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));
        _watcher = new GameWatcherService(_timer, vibrance ? Nvidia : null,
            new ProfileStoreService(Backup.UserStoreDirectory, Privileges), Rules,
            idle: new IdleStateService(Backup, Privileges), summary: Sessions, silence: CreateAlertSilence());
        _watcher.Warning += Log;
        TryRun("Game watcher start", _watcher.Start);
    }

    public void ReloadProfiles() => TryRun("Profile reload", () =>
    {
        if (BoostLocked) return;
        _watcher?.ReloadProfiles();
        _watcher?.Start(); // does nothing if already running
    });

    public void ResumeWatcher()
    {
        if (!BoostPaused && !BoostLocked) _watcher?.Start();
    }

    public void ToggleBoost()
    {
        if (BoostLocked) return;
        if (BoostPaused)
        {
            BoostPaused = false;
            _watcher?.Start();
        }
        else
        {
            _watcher?.Stop(); // also undoes the boost of a running game
            BoostPaused = true;
        }
    }

    public void LockBoost()
    {
        BoostLocked = true;
        _watcher?.Stop(); // a running game cannot re-apply its boost
    }

    /// <summary>Restores vibrance, background processes and the shell. Safe to call more than once.</summary>
    public void End()
    {
        var watcher = Interlocked.Exchange(ref _watcher, null);
        var timer = Interlocked.Exchange(ref _timer, null);
        TryRun("Game session restore", () => watcher?.Dispose());
        TryRun("Timer restore", () => timer?.Dispose());
        TryRun("Session summary stop", () => Sessions?.Dispose());
        TryRun("GPU temperature stop", () => _gpuTemperature?.Dispose());
    }

    /// <summary>Cleanup steps must not stop each other or block startup.</summary>
    public void TryRun(string label, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log($"{label}: {ex.Message}"); }
    }

    public void Log(string message)
    {
        Debug.WriteLine(message);
        if (LogDirectory is null) return;
        try
        {
            var path = Path.Combine(LogDirectory, "app.log");
            SnapshotPolicy.RejectLinks(LogDirectory, path);
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
            {
                SnapshotPolicy.RejectLinks(LogDirectory, path + ".1");
                File.Move(path, path + ".1", overwrite: true); // keep one older file
            }
            File.AppendAllText(path, $"{DateTime.Now:s} {ReportExport.Redact(message)}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    /// <summary>Arguments for a successor process; the startup delay never carries over.</summary>
    public static IEnumerable<string> SuccessorArguments(bool keepTray)
    {
        var arguments = Environment.GetCommandLineArgs();
        var path = Environment.ProcessPath;
        // Under "dotnet TrueFrame.dll" the first argument is the dll and must be passed on.
        bool underDotnet = path is not null
            && Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        return arguments.Skip(underDotnet ? 0 : 1).Where(a =>
            !a.StartsWith(StartupService.DelayPrefix, StringComparison.OrdinalIgnoreCase)
            && (keepTray || !a.Equals("--tray", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Starts a copy with the main window at the same privilege level.</summary>
    public static bool StartWindowProcess()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unknown.");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        foreach (var argument in SuccessorArguments(keepTray: false)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        return process is not null;
    }
}
