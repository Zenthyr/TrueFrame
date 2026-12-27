using System.Windows;
using TrueFrame.Services;

namespace TrueFrame;

/// <summary>Minimize to tray and second launch while the window process runs.</summary>
public partial class App : ITrayShell
{
    private TrayController? _tray;

    private void HookMinimizeToTray(Views.MainWindow window, ViewModels.SettingsViewModel settings, UiText text)
    {
        window.StateChanged += (_, _) =>
        {
            // An open dialog keeps the window on the taskbar, so the dialog cannot get lost.
            if (window.WindowState != WindowState.Minimized || !settings.Current.MinimizeToTray
                || window.OwnedWindows.Count > 0 || _tray is not null) return;
            _runtime.TryRun("Minimize to tray", () =>
            {
                _tray = new TrayController(_runtime, text, this);
                if (_tray.Added) window.Hide();
                else StopTray(); // without an icon the window must stay reachable
            });
        };
    }

    private void ShowFromTray()
    {
        if (MainWindow is not Views.MainWindow window) return;
        _runtime.TryRun("Show window", () =>
        {
            StopTray();
            window.Show();
            window.WindowState = window.RestoreState;
            window.Activate();
        });
    }

    private void StopTray()
    {
        var tray = Interlocked.Exchange(ref _tray, null);
        _runtime.TryRun("Tray icon removal", () => tray?.Dispose());
    }

    // Deferred: the tray window must not be destroyed inside its own message handler.
    void ITrayShell.Open() => Dispatcher.BeginInvoke(ShowFromTray);

    void ITrayShell.Exit() => Dispatcher.BeginInvoke(() => Shutdown());

    void ITrayShell.Elevate(Action<string> report) => Dispatcher.BeginInvoke(() =>
    {
        var result = RelaunchAsAdministrator(out var error);
        if (result != RelaunchResult.Started && error is not null) report(error);
    });
}
