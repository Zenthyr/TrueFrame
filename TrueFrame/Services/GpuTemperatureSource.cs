using LibreHardwareMonitor.Hardware;

namespace TrueFrame.Services;

/// <summary>
/// GPU core temperature for the opt-in session summary. Only the GPU group is opened, on the first read, and it is
/// closed when the session ends. No CPU, motherboard or memory sensor is touched.
/// </summary>
public sealed class GpuTemperatureSource(Action<string>? log = null) : IDisposable
{
    private readonly object _gate = new();
    private Computer? _computer;
    private bool _failed, _disposed;

    /// <summary>The hottest GPU core in °C, or null when no GPU reports one.</summary>
    public double? Read()
    {
        lock (_gate)
        {
            if (_disposed || _failed) return null;
            try
            {
                if (_computer is null)
                {
                    var computer = new Computer { IsGpuEnabled = true };
                    computer.Open();
                    _computer = computer;
                }
                double? hottest = null;
                foreach (var hardware in _computer.Hardware)
                {
                    hardware.Update();
                    foreach (var sensor in hardware.Sensors)
                        if (sensor.SensorType == SensorType.Temperature && sensor.Name == "GPU Core" &&
                            sensor.Value is { } value && value > 0 && (hottest is null || value > hottest))
                            hottest = value;
                }
                return hottest;
            }
            catch (Exception ex) // vendor DLLs surface many exception types
            {
                _failed = true; // one log line per session, not one every 5 seconds
                log?.Invoke("GPU temperature: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>Releases the sensor library. A later <see cref="Read"/> opens it again.</summary>
    public void Close()
    {
        lock (_gate)
        {
            var computer = _computer;
            _computer = null;
            _failed = false;
            try { computer?.Close(); }
            catch (Exception ex) { log?.Invoke("GPU temperature cleanup: " + ex.Message); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Close();
            _disposed = true;
        }
    }
}
