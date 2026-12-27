using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TrueFrame.Services;

public sealed record PollingStats(
    int Samples, double EstimatedHz, int NominalHz, double P50Ms, double P95Ms, double P99Ms,
    double MaxMs, double JitterMs, double LatePercent);

/// <summary>
/// Times WM_INPUT mouse movement on its own thread. These are delivery times seen by this process,
/// not USB wire times. Start replaces any other raw mouse registration in this process.
/// </summary>
public sealed class RawMouseAnalyzer : IDisposable
{
    private const int WmInput = 0x00FF;
    private const double IdleMs = 50; // longer gaps mean the mouse stopped
    private const int Capacity = 100_000;
    private readonly object _gate = new();
    private readonly Dictionary<IntPtr, (long Last, Queue<double> Intervals)> _devices = new();
    private readonly IntPtr _buffer = Marshal.AllocHGlobal(64);
    private Thread? _thread;
    private Dispatcher? _dispatcher;
    private bool _disposed;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_thread is not null) return;
        lock (_gate) _devices.Clear();
        using var ready = new ManualResetEventSlim();
        Exception? failure = null;
        _thread = new Thread(() =>
        {
            HwndSource? source = null;
            try
            {
                source = new HwndSource(new HwndSourceParameters("TrueFrameRawMouse")
                {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0 // message-only window
                });
                source.AddHook(Hook);
                Register(0x00000100, source.Handle); // RIDEV_INPUTSINK
                _dispatcher = Dispatcher.CurrentDispatcher;
            }
            catch (Exception ex) { failure = ex; }
            finally { ready.Set(); }
            if (failure is null) Dispatcher.Run();
            source?.Dispose();
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        if (failure is null) return;
        _thread.Join();
        _thread = null;
        throw new InvalidOperationException("Raw input could not be started: " + failure.Message, failure);
    }

    public void Stop()
    {
        if (_thread is null) return;
        _dispatcher?.Invoke(() =>
        {
            try { Register(0x00000001, IntPtr.Zero); } // RIDEV_REMOVE
            catch (Win32Exception ex) { Debug.WriteLine(ex.Message); }
        });
        _dispatcher?.InvokeShutdown();
        _thread.Join();
        _thread = null;
        _dispatcher = null;
    }

    /// <summary>Statistics for the mouse with the most samples, or null before 100 movements.</summary>
    public PollingStats? Snapshot()
    {
        double[] intervals;
        lock (_gate)
            intervals = _devices.Values.OrderByDescending(d => d.Intervals.Count)
                .Select(d => d.Intervals.ToArray()).FirstOrDefault() ?? Array.Empty<double>();
        return Compute(intervals);
    }

    public static PollingStats? Compute(IReadOnlyList<double> intervalsMs)
    {
        if (intervalsMs.Count < 100) return null;
        var sorted = intervalsMs.OrderBy(v => v).ToArray();
        double Percentile(double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];
        var median = Percentile(0.50);
        var hz = median > 0 ? 1000 / median : 0;
        var nominal = new[] { 125, 250, 500, 1000, 2000, 4000, 8000 }
            .OrderBy(r => Math.Abs(Math.Log(r / Math.Max(hz, 1)))).First();
        var mean = sorted.Average();
        var jitter = Math.Sqrt(sorted.Sum(v => (v - mean) * (v - mean)) / sorted.Length);
        var late = sorted.Count(v => v > 1.5 * 1000 / nominal) * 100.0 / sorted.Length;
        return new PollingStats(sorted.Length, hz, nominal, median, Percentile(0.95), Percentile(0.99),
            sorted[^1], jitter, late);
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmInput) return IntPtr.Zero;
        var now = Stopwatch.GetTimestamp();
        uint size = 64;
        // x64 layout: 24-byte header, then RAWMOUSE with lLastX at +12 and lLastY at +16.
        var read = GetRawInputData(lParam, 0x10000003, _buffer, ref size, 24);
        if (read == uint.MaxValue || read < 44 || Marshal.ReadInt32(_buffer, 0) != 0) return IntPtr.Zero;
        if (Marshal.ReadInt32(_buffer, 36) == 0 && Marshal.ReadInt32(_buffer, 40) == 0) return IntPtr.Zero;
        var device = Marshal.ReadIntPtr(_buffer, 8);
        lock (_gate)
        {
            if (!_devices.TryGetValue(device, out var state)) state = (0, new Queue<double>());
            var ms = (now - state.Last) * 1000.0 / Stopwatch.Frequency;
            if (state.Last != 0 && ms <= IdleMs)
            {
                state.Intervals.Enqueue(ms);
                if (state.Intervals.Count > Capacity) state.Intervals.Dequeue();
            }
            _devices[device] = (now, state.Intervals);
        }
        return IntPtr.Zero;
    }

    private static void Register(uint flags, IntPtr target)
    {
        var devices = new[] { new RawInputDevice { UsagePage = 1, Usage = 2, Flags = flags, Target = target } };
        if (!RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        Marshal.FreeHGlobal(_buffer);
        _disposed = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint headerSize);
}
