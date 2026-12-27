using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>Global Ctrl+Shift+F12 on a message-only window. Create and dispose on one thread that pumps messages.</summary>
public sealed class PanicHotkey : IDisposable
{
    private const string ClassName = "TrueFrame.PanicWindow";
    private const int WmHotkey = 0x0312, Id = 1;
    private const uint ModControl = 2, ModShift = 4, ModNoRepeat = 0x4000, VkF12 = 0x7B;
    private static readonly IntPtr MessageOnly = new(-3);

    private readonly WndProc _proc; // held so the native callback is not collected
    private readonly Action _pressed;
    private readonly Action<Exception> _error;
    private readonly IntPtr _instance = GetModuleHandle(null);
    private IntPtr _window;

    /// <summary>Throws <see cref="Win32Exception"/> when the key combination is taken.</summary>
    public PanicHotkey(Action pressed, Action<Exception> error)
    {
        _pressed = pressed;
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
        _window = CreateWindowEx(0, ClassName, "", 0, 0, 0, 0, 0, MessageOnly, IntPtr.Zero, _instance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
        {
            int code = Marshal.GetLastWin32Error();
            UnregisterClass(ClassName, _instance);
            throw new Win32Exception(code);
        }
        if (!RegisterHotKey(_window, Id, ModControl | ModShift | ModNoRepeat, VkF12))
        {
            int code = Marshal.GetLastWin32Error();
            Destroy();
            throw new Win32Exception(code);
        }
    }

    private IntPtr Handle(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message != WmHotkey) return DefWindowProc(window, message, wParam, lParam);
        try { _pressed(); }
        catch (Exception ex) { _error(ex); } // an exception must not cross the native callback
        return IntPtr.Zero;
    }

    private void Destroy()
    {
        DestroyWindow(_window);
        _window = IntPtr.Zero;
        UnregisterClass(ClassName, _instance);
    }

    public void Dispose()
    {
        if (_window == IntPtr.Zero) return;
        UnregisterHotKey(_window, Id);
        Destroy();
    }

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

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
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
}
