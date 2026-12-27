using System.Net.NetworkInformation;

namespace TrueFrame.Services;

/// <summary>What the menu needs from whoever hosts the tray icon.</summary>
public interface ITrayShell
{
    void Open();
    void Exit();
    void Elevate(Action<string> report);
}

/// <summary>Tray quick-menu. Create, use and dispose on one thread that pumps messages.</summary>
public sealed class TrayController : IDisposable
{
    private const int CmdOpen = 1, CmdBoost = 2, CmdPurge = 3, CmdQuiet = 4, CmdBalanced = 5,
        CmdCompetitive = 6, CmdRevertPlan = 7, CmdPing = 8, CmdElevate = 9, CmdExit = 10;
    private const string PingTarget = "1.1.1.1";

    private readonly SessionRuntime _runtime;
    private readonly UiText _text;
    private readonly ITrayShell _shell;
    private readonly LaptopProfileService _laptop;
    private readonly TrayIcon _icon;
    private readonly System.Collections.Concurrent.ConcurrentQueue<SessionSummary> _finished = new();
    private LaptopContext? _context;
    private Task<string>? _ping;
    private bool _pinned;

    public TrayController(SessionRuntime runtime, UiText text, ITrayShell shell)
    {
        _runtime = runtime;
        _text = text;
        _shell = shell;
        _laptop = new LaptopProfileService(runtime.Backup.SystemStoreDirectory, runtime.Privileges);
        _icon = new TrayIcon("TrueFrame", Menu, Command, shell.Open, runtime.End, ex => runtime.Log("Tray: " + ex.Message));
        _icon.Tick += OnTick;
        _icon.Signalled += shell.Open;
        _icon.Noticed += ShowSummaries;
        runtime.Sessions.Completed += OnSessionCompleted;
    }

    public bool Added => _icon.Added;

    /// <summary>Safe from any thread; the shell's Open then runs on the tray thread.</summary>
    public void Signal() => _icon.Signal();

    private IReadOnlyList<TrayMenuItem> Menu()
    {
        var privileges = _runtime.Privileges;
        string adminNote = privileges.IsElevated ? "" : $" ({_text["tray.admin"]})";
        TrayMenuItem Profile(int id, LaptopContext context, string key) =>
            new(id, _text[key] + adminNote, _laptop.Gate(context).Allowed, _context == context);

        var items = new List<TrayMenuItem>
        {
            new(CmdOpen, _text["tray.open"]),
            TrayMenuItem.Separator,
            new(CmdBoost, _text["tray.boost"], !_runtime.BoostLocked, !_runtime.BoostPaused && !_runtime.BoostLocked),
            new(CmdPurge, _text["tray.purge"] + adminNote, privileges.IsElevated),
            TrayMenuItem.Separator,
            Profile(CmdQuiet, LaptopContext.Quiet, "tray.quiet"),
            Profile(CmdBalanced, LaptopContext.Balanced, "tray.balanced"),
            Profile(CmdCompetitive, LaptopContext.Competitive, "tray.competitive"),
            new(CmdRevertPlan, _text["tray.revertPlan"], _context is not null),
            TrayMenuItem.Separator,
            new(CmdPing, $"{_text["tray.ping"]} ({PingTarget})", Checked: _pinned),
        };
        if (!privileges.IsElevated) items.Add(new(CmdElevate, _text["tray.elevate"]));
        items.Add(TrayMenuItem.Separator);
        items.Add(new(CmdExit, _text["tray.exit"]));
        return items;
    }

    private void Command(int id)
    {
        try
        {
            switch (id)
            {
                case CmdOpen: _shell.Open(); break;
                case CmdBoost: _runtime.ToggleBoost(); break;
                case CmdPurge: Purge(); break;
                case CmdQuiet: Apply(LaptopContext.Quiet); break;
                case CmdBalanced: Apply(LaptopContext.Balanced); break;
                case CmdCompetitive: Apply(LaptopContext.Competitive); break;
                case CmdRevertPlan: RevertPlan(); break;
                case CmdPing: TogglePing(); break;
                case CmdElevate: _shell.Elevate(Report); break;
                case CmdExit:
                    if (_context is not null) RevertPlan(); // on failure the tray stays open and says why
                    _shell.Exit(); // exiting restores the game session
                    break;
            }
        }
        catch (Exception ex)
        {
            _runtime.Log("Tray action: " + ex.Message);
            Report(ex.Message);
        }
    }

    public void Report(string message) => _icon.Notify("TrueFrame", message);

    // Raised on a thread-pool thread; the icon is only touched on its own thread.
    private void OnSessionCompleted(SessionSummary summary)
    {
        _finished.Enqueue(summary);
        _icon.SignalNotice();
    }

    private void ShowSummaries()
    {
        while (_finished.TryDequeue(out var s))
        {
            var temp = s.AverageTemp is { } average && s.MaxTemp is { } max ? $"{average:0}/{max:0} °C" : "-";
            _icon.Notify($"TrueFrame - {s.Game}",
                $"{s.Duration.TotalMinutes:0} min | {_text["ui.bench.sessions.temp"]} {temp} | " +
                $"{_text["ui.bench.sessions.lost"]} {s.PingsLost}/{s.PingsSent}", quiet: true);
        }
    }

    private void Purge()
    {
        using var purger = new TimerAndStandbyRamService(); // a new instance, so LastError is from this run
        purger.Purge();
        Report(purger.LastError ?? _text["tray.purged"]);
    }

    private void Apply(LaptopContext context)
    {
        var gate = _laptop.Gate(context);
        if (!gate.Allowed)
        {
            Report(gate.Reason ?? _text["tray.admin"]);
            return;
        }
        _laptop.Apply(context);
        _context = context;
    }

    private void RevertPlan()
    {
        _laptop.Revert();
        _context = null;
    }

    private void TogglePing()
    {
        _pinned = !_pinned;
        _ping = null;
        if (_pinned)
        {
            _icon.SetTip($"TrueFrame - {PingTarget}: ...");
            _icon.StartTimer(TimeSpan.FromSeconds(5));
            OnTick();
        }
        else
        {
            _icon.StopTimer();
            _icon.SetTip("TrueFrame");
        }
    }

    // Runs on the tray thread: show the finished probe, then start the next one.
    private void OnTick()
    {
        if (!_pinned || _ping is { IsCompleted: false }) return;
        if (_ping is { IsCompletedSuccessfully: true }) _icon.SetTip($"TrueFrame - {PingTarget}: {_ping.Result}");
        _ping = PingAsync();
    }

    private static async Task<string> PingAsync()
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(PingTarget, 2000).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? $"{reply.RoundtripTime} ms" : reply.Status.ToString();
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException)
        {
            return ex.InnerException?.Message ?? ex.Message;
        }
    }

    public void Dispose()
    {
        _runtime.Sessions.Completed -= OnSessionCompleted;
        _icon.StopTimer();
        _icon.Dispose();
    }
}
