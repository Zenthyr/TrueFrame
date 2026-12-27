using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed record TrayMenuItem(int Id, string Text, bool Enabled = true, bool Checked = false)
{
    public static readonly TrayMenuItem Separator = new(0, "");
}

/// <summary>Notification-area icon on a hidden Win32 window. Create, use and dispose on one thread that pumps messages.</summary>
public sealed class TrayIcon : IDisposable
{
    private const int WmDestroy = 0x0002, WmEndSession = 0x0016, WmNull = 0x0000, WmContextMenu = 0x007B,
        WmLButtonDblClk = 0x0203, WmRButtonUp = 0x0205, WmTray = 0x8000 + 1, WmSignal = 0x8000 + 2, WmNotice = 0x8000 + 3, WmTimer = 0x0113;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10;
    private const uint NiifNoSound = 0x10, NiifRespectQuietTime = 0x80;
    private const uint MfString = 0, MfGrayed = 1, MfChecked = 8, MfSeparator = 0x800;
    private const uint TpmRightButton = 2, TpmReturnCmd = 0x100, MsgfltAllow = 1;
    private const string ClassName = "TrueFrame.TrayWindow";

    private readonly WndProc _proc; // held so the native callback is not collected
    private readonly Func<IReadOnlyList<TrayMenuItem>> _menu;
    private readonly Action<int> _command;
    private readonly Action _open, _sessionEnding;
    private readonly Action<Exception> _error;
    private readonly IntPtr _instance = GetModuleHandle(null);
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _window;
    private string _tip;
    private bool _menuOpen;

    public TrayIcon(string tip, Func<IReadOnlyList<TrayMenuItem>> menu, Action<int> command, Action open,
        Action sessionEnding, Action<Exception> error)
    {
        _tip = tip;
        _menu = menu;
        _command = command;
        _open = open;
        _sessionEnding = sessionEnding;
        _error = error;
        _proc = Handle;
        var windowClass = new WindowClass
        {
            Size = Marshal.SizeOf<WindowClass>(),
            Proc = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = _instance,
            ClassName = ClassName,
        };
        if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        // A hidden top-level window: a message-only window would not receive TaskbarCreated.
        _window = CreateWindowEx(0, ClassName, "TrueFrame", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, _instance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
        {
            int code = Marshal.GetLastWin32Error();
            UnregisterClass(ClassName, _instance);
            throw new Win32Exception(code);
        }
        // Explorer is not elevated; let its broadcast reach an elevated TrueFrame.
        ChangeWindowMessageFilterEx(_window, _taskbarCreated, MsgfltAllow, IntPtr.Zero);
        Add(); // may fail at sign-in before the taskbar exists; TaskbarCreated adds it then
    }

    /// <summary>False while the taskbar has not accepted the icon.</summary>
    public bool Added { get; private set; }

    /// <summary>Raised on the icon's thread by the timer.</summary>
    public event Action? Tick;
    /// <summary>Raised on the icon's thread after <see cref="Signal"/>.</summary>
    public event Action? Signalled;

    /// <summary>Raised on the icon's thread after <see cref="SignalNotice"/>.</summary>
    public event Action? Noticed;

    /// <summary>Safe to call from any thread.</summary>
    public void SignalNotice()
    {
        if (_window != IntPtr.Zero) PostMessage(_window, WmNotice, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Safe to call from any thread.</summary>
    public void Signal() => PostMessage(_window, WmSignal, IntPtr.Zero, IntPtr.Zero);

    public void StartTimer(TimeSpan interval)
    {
        if (SetTimer(_window, (UIntPtr)1, (uint)interval.TotalMilliseconds, IntPtr.Zero) == UIntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void StopTimer() => KillTimer(_window, (UIntPtr)1);

    public void SetTip(string tip)
    {
        _tip = tip;
        var data = Data(NifTip);
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>Use to answer a menu click, or quietly after the last game has exited.</summary>
    public void Notify(string title, string message, bool quiet = false)
    {
        var data = Data(NifInfo);
        data.InfoTitle = Cut(title, 63);
        data.Info = Cut(message, 255);
        data.InfoFlags = quiet ? NiifNoSound | NiifRespectQuietTime : 0;
        Shell_NotifyIcon(NimModify, ref data);
    }

    private void Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip);
        data.CallbackMessage = WmTray;
        data.Icon = LoadIcon(IntPtr.Zero, 32512); // IDI_APPLICATION, shared, not destroyed
        Added = Shell_NotifyIcon(NimAdd, ref data);
    }

    private NotifyIconData Data(uint flags) => new()
    {
        Size = Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        Flags = flags,
        Tip = Cut(_tip, 127),
        Info = "",
        InfoTitle = "",
    };

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    private IntPtr Handle(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (message == WmTray)
            {
                int mouse = unchecked((int)lParam.ToInt64());
                if (mouse is WmRButtonUp or WmContextMenu) ShowMenu();
                else if (mouse == WmLButtonDblClk) _open();
                return IntPtr.Zero;
            }
            if (message is WmTimer or WmSignal)
            {
                if (message == WmTimer) Tick?.Invoke();
                else Signalled?.Invoke();
                return IntPtr.Zero;
            }
            if (message == WmNotice)
            {
                Noticed?.Invoke();
                return IntPtr.Zero;
            }
            if (message == _taskbarCreated && _taskbarCreated != 0) Add();
            else if (message == WmEndSession && wParam != IntPtr.Zero) _sessionEnding();
            else if (message == WmDestroy) return IntPtr.Zero;
        }
        catch (Exception ex) // an exception must not cross the native callback
        {
            _error(ex);
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (_menuOpen) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        int selected;
        _menuOpen = true;
        try
        {
            foreach (var item in _menu())
            {
                uint flags = item.Id == 0 ? MfSeparator
                    : MfString | (item.Enabled ? 0 : MfGrayed) | (item.Checked ? MfChecked : 0);
                AppendMenu(menu, flags, (UIntPtr)(uint)item.Id, item.Text);
            }
            GetCursorPos(out var point);
            SetForegroundWindow(_window); // otherwise the menu does not close on an outside click
            selected = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, point.X, point.Y, _window, IntPtr.Zero);
            PostMessage(_window, WmNull, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(menu);
            _menuOpen = false;
        }
        if (selected != 0) _command(selected);
    }

    public void Dispose()
    {
        if (_window == IntPtr.Zero) return;
        var data = Data(0);
        Shell_NotifyIcon(NimDelete, ref data);
        DestroyWindow(_window);
        _window = IntPtr.Zero;
        UnregisterClass(ClassName, _instance);
    }

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public uint Style;
        public IntPtr Proc;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public uint Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, IntPtr instance);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr status);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern UIntPtr SetTimer(IntPtr window, UIntPtr id, uint milliseconds, IntPtr callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr window, UIntPtr id);
}
