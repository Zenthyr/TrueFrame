using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Smart Reboot Queue: one Now / Later / After Game prompt after a batch, and a Restart button.</summary>
public sealed partial class TweakListViewModel
{
    // Reboot tweaks changed an odd number of times since boot, so they differ from what Windows loaded.
    private readonly HashSet<string> _rebootPending = [];
    private readonly HashSet<string> _queuedNow = [];
    private bool _rebootLoaded, _asking;
    private RelayCommand? _restart;
    private DispatcherTimer? _afterGame;
    private AfterGameGate _gameGate = new();
    private string _rebootWait = "";

    /// <summary>Shows the prompt. The second argument says whether After Game can be offered.</summary>
    public Func<string, bool, RebootChoice> AskReboot { get; set; } = (_, _) => RebootChoice.Later;
    /// <summary>Running games, or null while they cannot be detected.</summary>
    public Func<IReadOnlyList<string>?> RunningGames { get; set; } = () => null;

    public bool HasRebootPending => _rebootPending.Count > 0;
    public string RebootText => _rebootPending.Count == 0 ? ""
        : $"\u21BB {text["ui.tweaks.reboot_pending"]} {_rebootPending.Count}{_rebootWait}";
    public string RestartText => text["ui.reboot.now"];
    public IRelayCommand RestartCommand => _restart ??= new(AskRestart);

    /// <summary>Call after a successful apply or revert. A change that was undone needs no reboot.</summary>
    private void ToggleRebootPending(string id)
    {
        EnsureRebootLoaded();
        if (_rebootPending.Remove(id)) _queuedNow.Remove(id);
        else
        {
            _rebootPending.Add(id);
            _queuedNow.Add(id);
        }
        _engine?.SaveRebootQueue(_rebootPending);
    }

    private void EnsureRebootLoaded()
    {
        if (_rebootLoaded || _engine is not { } engine) return;
        _rebootLoaded = true;
        _rebootPending.UnionWith(engine.LoadRebootQueue());
    }

    private void NotifyReboot()
    {
        if (_rebootPending.Count == 0) StopWaiting();
        OnPropertyChanged(nameof(RebootText));
        OnPropertyChanged(nameof(HasRebootPending));
    }

    private void AskRestart()
    {
        if (_asking || _rebootPending.Count == 0) return;
        _asking = true;
        try
        {
            StopWaiting();
            var games = RunningGames();
            var choice = AskReboot(text["ui.reboot.confirm"] + " " + _rebootPending.Count, games is not null);
            if (choice == RebootChoice.Now) Restart();
            else if (choice == RebootChoice.AfterGame) WaitForGame(games);
            NotifyReboot();
        }
        finally { _asking = false; }
    }

    // Only prompts again; it never restarts by itself. The timer exists only while waiting.
    private void WaitForGame(IReadOnlyList<string>? games)
    {
        _gameGate = new();
        _gameGate.Check(games);
        _rebootWait = " \u00B7 " + text["ui.reboot.waiting"];
        _afterGame = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _afterGame.Tick += (_, _) =>
        {
            if (!IsBusy && _gameGate.Check(RunningGames())) AskRestart();
        };
        _afterGame.Start();
    }

    private void StopWaiting()
    {
        _afterGame?.Stop();
        _afterGame = null;
        _rebootWait = "";
    }

    private void Restart()
    {
        try
        {
            // Full path, so an elevated process never runs another shutdown.exe. No /f: open apps can block it.
            using var process = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r /t 0")
            { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) { BatchStatus = text["ui.reboot.failed"] + " " + ex.Message; }
    }
}
