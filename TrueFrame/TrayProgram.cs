using System.Runtime.InteropServices;
using TrueFrame.Services;

namespace TrueFrame;

/// <summary>The --tray process: a plain Win32 message loop. Nothing here may touch a WPF type.</summary>
internal sealed class TrayProgram : ITrayShell
{
    private readonly SessionRuntime _runtime = new();

    public static int Run(string[] args)
    {
        var program = new TrayProgram();
        try { return program.Start(args); }
        catch (Exception ex)
        {
            program._runtime.Log("Tray failed: " + ex);
            MessageBox(IntPtr.Zero, ex.Message, "TrueFrame", 0x10); // MB_ICONERROR
            return 1;
        }
    }

    private int Start(string[] args)
    {
        var delay = StartupService.Delay(args);
        if (delay > TimeSpan.Zero) Thread.Sleep(delay); // before the mutex, so a manual start still works
        if (!_runtime.AcquireInstance()) return 0; // a second --tray start stays silent
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            _runtime.Log("Fatal error: " + e.ExceptionObject);
            _runtime.End(); // best effort; the next start also recovers
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _runtime.Log("Unobserved task error: " + e.Exception);
            e.SetObserved();
        };
        try
        {
            _runtime.Initialize();
            _runtime.RecoverBisect();
            _runtime.RecoverSession();
            _runtime.RecoverDisplayLayout();
            using var tray = new TrayController(_runtime, UiText.Load(), this); // before the slower steps
            _runtime.ListenForSecondLaunch(tray.Signal);
            _runtime.StartWatcher();
            var text = UiText.Load();
            _runtime.RegisterPanicHotkey(problems =>
            {
                if (problems.Count > 0) tray.Report(text["panic.failed"] + " " + string.Join(" ", problems));
            });
            // No synchronization context on this thread, so blocking here cannot deadlock.
            if (_runtime.RecoverOverclockAsync().GetAwaiter().GetResult() is { } notice)
                MessageBox(IntPtr.Zero, notice, "TrueFrame crash watchdog", 0x30); // MB_ICONWARNING
            int result;
            while ((result = GetMessage(out var message, IntPtr.Zero, 0, 0)) != 0)
            {
                if (result == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
            return 0;
        }
        finally
        {
            _runtime.End();
            _runtime.ReleaseInstance(); // does nothing after a hand-over
        }
    }

    public void Open()
    {
        if (_runtime.HandOver(SessionRuntime.StartWindowProcess, Exit)) Exit();
    }

    public void Elevate(Action<string> report)
    {
        string? error = null;
        bool handedOver = _runtime.HandOver(() => PrivilegeService.RelaunchAsAdministrator(
            SessionRuntime.SuccessorArguments(keepTray: true), out error) == RelaunchResult.Started, Exit);
        if (handedOver) Exit();
        else if (error is not null) report(error);
    }

    public void Exit() => PostQuitMessage(0);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Reserved;
    }

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, IntPtr window, uint first, uint last);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}
