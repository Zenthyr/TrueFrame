using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed partial class SessionRuntime
{
    private PanicHotkey? _hotkey;
    private Action<IReadOnlyList<string>>? _onPanic;

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ResetDisplayMode(string? device, IntPtr mode, IntPtr window, uint flags, IntPtr parameter);

    /// <summary>Returns why the hotkey is unavailable, or null. Call on the UI or tray thread.</summary>
    public string? RegisterPanicHotkey(Action<IReadOnlyList<string>> report)
    {
        _onPanic = report;
        DisposePanicHotkey();
        try
        {
            _hotkey = new PanicHotkey(() => report(Panic()), ex => Log("Panic reset: " + ex.Message));
            return null;
        }
        catch (Win32Exception ex)
        {
            Log("Panic hotkey unavailable: " + ex.Message);
            return ex.Message;
        }
    }

    private void DisposePanicHotkey()
    {
        _hotkey?.Dispose();
        _hotkey = null;
    }

    public void PauseBoost()
    {
        if (BoostPaused) return;
        _watcher?.Stop(); // also undoes the boost of a running game
        BoostPaused = true;
    }

    /// <summary>Puts the desktop back now and keeps game boost paused. Every step runs; returns what failed.</summary>
    public IReadOnlyList<string> Panic()
    {
        var problems = new List<string>();
        void Step(string label, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                problems.Add($"{label}: {ex.Message}");
                Log($"Panic reset, {label}: {ex.Message}");
            }
        }

        Step("Game boost", PauseBoost);
        Step("Shell resume", GameWatcherService.ResumeShell);
        Step("Explorer", StartExplorerIfMissing);
        if (Privileges.CanWritePerUser) Step("Digital vibrance", Nvidia.RestoreVibrance);
        Step("Background processes", () =>
        {
            foreach (var message in Rules.Restore().Messages) Log(message);
        });
        Step("CPU idle states", () =>
        {
            foreach (var message in new IdleStateService(Backup, Privileges).Restore()) Log(message);
        });
        Step("Alert silence", () =>
        {
            foreach (var message in CreateAlertSilence().Stop()) Log(message);
        });
        Step("Display layout", () =>
        {
            foreach (var message in DisplayLayouts.RecoverPending()) Log(message);
        });
        Step("Display mode", () =>
        {
            // A null mode returns the primary display to its saved resolution and refresh rate.
            int result = ResetDisplayMode(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException($"Windows returned {result}.");
        });
        return problems;
    }

    private void StartExplorerIfMissing()
    {
        int session;
        using (var current = Process.GetCurrentProcess()) session = current.SessionId;
        bool running = false;
        foreach (var process in Process.GetProcessesByName("explorer"))
            using (process) running |= process.SessionId == session;
        if (running) return;
        // Started from an elevated process, the whole shell would run elevated.
        if (Privileges.IsElevated)
            throw new InvalidOperationException("Explorer is not running. Start it from Task Manager > Run new task.");
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var started = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
    }
}
