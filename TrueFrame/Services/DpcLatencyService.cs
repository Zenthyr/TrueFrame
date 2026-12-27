using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace TrueFrame.Services;

/// <summary>
/// Real-time ETW capture of DPC and ISR durations per driver. Read-only: changes no Windows setting,
/// so there is nothing to snapshot. Admin only.
/// </summary>
public sealed class DpcLatencyService(PrivilegeService privileges)
{
    public const int MinimumSeconds = 10;
    public const int MaximumSeconds = 120;
    private const string SessionName = "TrueFrame-Dpc";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<DpcReport> CaptureAsync(int seconds, CancellationToken token = default)
    {
        if (!privileges.IsElevated) throw new UnauthorizedAccessException("Admin Required for DPC tracing.");
        if (seconds is < MinimumSeconds or > MaximumSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Choose 10 to 120 seconds.");
        // A second session with the same name would stop the first one.
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("A DPC capture is already running.");
        try
        {
            return await RunAsync(seconds, token).ConfigureAwait(false);
        }
        catch (COMException error)
        {
            throw new InvalidOperationException($"Kernel tracing failed: {error.Message}", error);
        }
        finally { _gate.Release(); }
    }

    private static async Task<DpcReport> RunAsync(int seconds, CancellationToken token)
    {
        var dpc = new Dictionary<ulong, RoutineStats>();
        var isr = new Dictionary<ulong, RoutineStats>();
        var modules = new List<KernelModule>();
        var capturedAt = DateTime.Now;
        var clock = new Stopwatch();
        long lost;

        using (var session = new TraceEventSession(SessionName))
        {
            session.BufferSizeMB = 128;
            session.EnableKernelProvider(
                KernelTraceEventParser.Keywords.DeferedProcedureCalls |
                KernelTraceEventParser.Keywords.Interrupt |
                KernelTraceEventParser.Keywords.ImageLoad);

            static void Record(Dictionary<ulong, RoutineStats> target, KernelCallKind kind, ulong routine, double ms)
            {
                if (ms < 0 || !double.IsFinite(ms)) return;
                if (!target.TryGetValue(routine, out var stats)) target[routine] = stats = new RoutineStats();
                stats.Add(kind, ms);
            }

            void Dpc(DPCTraceData e) => Record(dpc, KernelCallKind.Dpc, e.Routine, e.ElapsedTimeMSec);
            void Image(ImageLoadTraceData e)
            {
                // Kernel-space images only; user DLLs never run DPCs or ISRs.
                if (e.ImageBase >= 0xFFFF_0000_0000_0000UL && e.ImageSize > 0)
                    modules.Add(new KernelModule(e.FileName, e.ImageBase, (ulong)e.ImageSize));
            }

            var kernel = session.Source.Kernel;
            kernel.PerfInfoDPC += Dpc;
            kernel.PerfInfoThreadedDPC += Dpc;
            kernel.PerfInfoTimerDPC += Dpc;
            kernel.PerfInfoISR += (ISRTraceData e) =>
                Record(isr, KernelCallKind.Isr, e.Routine, e.ElapsedTimeMSec);
            kernel.ImageDCStart += Image;
            kernel.ImageDCStop += Image;
            kernel.ImageLoad += Image;

            // Handlers all run on this one thread, so the collections need no locks.
            var processing = Task.Run(() => session.Source.Process(), CancellationToken.None);
            clock.Start();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
            }
            finally
            {
                clock.Stop();
                lost = session.EventsLost;
                session.Stop();
                await processing.ConfigureAwait(false);
            }
        }

        return DpcAnalysis.Build(dpc, isr, modules, clock.Elapsed.TotalSeconds,
            Environment.ProcessorCount, lost, capturedAt);
    }
}
