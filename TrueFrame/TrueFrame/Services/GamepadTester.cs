using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed record StickDrift(double CenterPercent, double PeakPercent, int SuggestedDeadzonePercent);

public sealed record GamepadState(ushort Buttons, byte LeftTrigger, byte RightTrigger,
    short LeftX, short LeftY, short RightX, short RightY, uint Packet);

/// <summary>XInput controllers only (index 0-3). Controllers without XInput support are not seen.</summary>
public sealed class GamepadTester
{
    public GamepadState? Read(uint index) =>
        XInputGetState(index, out var s) == 0
            ? new GamepadState(s.Buttons, s.LeftTrigger, s.RightTrigger, s.LeftX, s.LeftY, s.RightX, s.RightY, s.Packet)
            : null;

    /// <summary>Leave both sticks untouched for the whole test.</summary>
    public Task<(StickDrift Left, StickDrift Right)> MeasureDriftAsync(uint index, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            var left = new List<(double X, double Y)>();
            var right = new List<(double X, double Y)>();
            for (var i = 0; i < 300; i++)
            {
                var s = Read(index) ?? throw new InvalidOperationException("The controller is not connected.");
                left.Add((s.LeftX / 32768.0, s.LeftY / 32768.0));
                right.Add((s.RightX / 32768.0, s.RightY / 32768.0));
                await Task.Delay(10, token).ConfigureAwait(false);
            }
            return (Drift(left), Drift(right));
        }, token);

    /// <summary>
    /// Rotate a stick during the two seconds. The rate is a lower bound: XInput only shows changed states.
    /// Uses one CPU core while it runs.
    /// </summary>
    public Task<double> MeasureUpdateRateAsync(uint index, CancellationToken token = default) =>
        Task.Run(() =>
        {
            var last = (Read(index) ?? throw new InvalidOperationException("The controller is not connected.")).Packet;
            var changes = 0;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < 2)
            {
                token.ThrowIfCancellationRequested();
                var s = Read(index) ?? throw new InvalidOperationException("The controller was disconnected.");
                if (s.Packet != last) { changes++; last = s.Packet; }
                Thread.SpinWait(50);
            }
            return changes / clock.Elapsed.TotalSeconds;
        }, token);

    public static StickDrift Drift(IReadOnlyList<(double X, double Y)> samples)
    {
        if (samples.Count == 0) throw new ArgumentException("No samples.", nameof(samples));
        double x = samples.Average(s => s.X), y = samples.Average(s => s.Y);
        var center = Math.Sqrt(x * x + y * y) * 100;
        var peak = samples.Max(s => Math.Sqrt(s.X * s.X + s.Y * s.Y)) * 100;
        return new StickDrift(center, peak, (int)Math.Min(100, Math.Ceiling(peak) + 2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short LeftX;
        public short LeftY;
        public short RightX;
        public short RightY;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint index, out XInputState state);
}
