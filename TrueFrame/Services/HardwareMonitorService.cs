using LibreHardwareMonitor.Hardware;

namespace TrueFrame.Services;

public sealed record SensorReading(string Hardware, string Name, SensorType Type, float Value);
public sealed record SensorStatus(bool SafeMode, string Backend, IReadOnlyList<string> Unavailable);

public sealed class HardwareMonitorService : IDisposable
{
    private readonly Computer? _computer;
    private readonly WindowsSensors _windows = new();
    private readonly object _gate = new();
    private readonly List<string> _unavailable = new();
    private readonly bool _safeMode;
    private bool _closed;

    /// <remarks>
    /// In Safe Mode CPU, motherboard and memory sensors are not opened, because they can load a kernel
    /// driver (memory: SMBus DIMM sensors, verify). Windows APIs stand in for load and clock.
    /// </remarks>
    public HardwareMonitorService(AntiCheatGuardService guard)
    {
        _safeMode = guard.SafeMode;
        var computer = new Computer
        {
            IsGpuEnabled = true,
            IsMemoryEnabled = !_safeMode,
            IsCpuEnabled = !_safeMode,
            IsMotherboardEnabled = !_safeMode
        };
        try
        {
            computer.Open();
            _computer = computer;
        }
        catch (Exception ex) // the library surfaces many exception types from vendor DLLs
        {
            _unavailable.Add("Sensor library: " + ex.Message);
            try { computer.Close(); }
            catch (Exception close) { _unavailable.Add("Sensor library cleanup: " + close.Message); }
        }
        if (_safeMode) _unavailable.Add("CPU temperature, CPU power, fans and DIMM temperature (Safe Mode).");
        _windows.CpuLoad(); // primes the load delta
    }

    public SensorStatus Status
    {
        get
        {
            lock (_gate)
                return new(_safeMode, _computer is null ? "Windows APIs"
                    : _safeMode ? "GPU vendor APIs + Windows APIs" : "LibreHardwareMonitor", _unavailable.ToList());
        }
    }

    public IReadOnlyList<SensorReading> Read()
    {
        lock (_gate)
        {
            var readings = new List<SensorReading>();
            if (_closed) return readings;
            if (_computer is not null)
                foreach (var hardware in _computer.Hardware) Collect(hardware, readings);
            if (_safeMode || _computer is null) AddFallback(readings);
            return readings;
        }
    }

    private void AddFallback(List<SensorReading> into)
    {
        if (_windows.CpuLoad() is { } load) into.Add(new("Windows CPU", "CPU Total", SensorType.Load, (float)load));
        if (WindowsSensors.Cpu().ClockMhz is { } clock)
            into.Add(new("Windows CPU", "CPU Effective Clock", SensorType.Clock, (float)clock));
        if (WindowsSensors.MemoryLoad() is { } memory)
            into.Add(new("Windows Memory", "Memory", SensorType.Load, (float)memory));
    }

    private void Collect(IHardware hardware, List<SensorReading> into)
    {
        try
        {
            hardware.Update();
            foreach (var s in hardware.Sensors)
                if (s.Value is { } value && s.SensorType is SensorType.Temperature or SensorType.Power
                    or SensorType.Clock or SensorType.Fan or SensorType.Load)
                    into.Add(new(hardware.Name, s.Name, s.SensorType, value));
        }
        catch (Exception ex)
        {
            var note = hardware.Name + ": " + ex.Message;
            if (!_unavailable.Contains(note)) _unavailable.Add(note);
        }
        foreach (var sub in hardware.SubHardware) Collect(sub, into);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _computer?.Close();
        }
    }
}
