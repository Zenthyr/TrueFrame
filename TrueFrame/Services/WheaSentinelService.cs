using System.Diagnostics.Eventing.Reader;
using System.Xml;
using System.Xml.Linq;

namespace TrueFrame.Services;

public enum HardwareErrorKind { CpuCorrected, PcieCorrected, MemoryCorrected, Fatal, DisplayReset }

public sealed record HardwareError(DateTime Time, HardwareErrorKind Kind, int EventId, string? ApicId, string Advice);

/// <summary>Reads and watches WHEA-Logger and display-reset events. Read-only; works for a standard user.</summary>
public sealed class WheaSentinelService : IDisposable
{
    private const string Whea = "Microsoft-Windows-WHEA-Logger";
    private const string Filter =
        "(Provider[@Name='" + Whea + "'] and (EventID=17 or EventID=18 or EventID=19 or EventID=20 or EventID=47))" +
        " or (Provider[@Name='Display'] and EventID=4101)";
    private readonly object _gate = new();
    private EventLogWatcher? _watcher;

    public event Action<HardwareError>? Detected;
    public event Action<string>? Warning;

    /// <summary>Newest first. Throws InvalidOperationException if the log cannot be read, so "no errors" is never faked.</summary>
    public IReadOnlyList<HardwareError> History(TimeSpan window, int max = 200)
    {
        var query = new EventLogQuery("System", PathType.LogName,
            $"*[System[({Filter}) and TimeCreated[timediff(@SystemTime) <= {(long)window.TotalMilliseconds}]]]")
        { ReverseDirection = true };
        try
        {
            using var reader = new EventLogReader(query);
            var errors = new List<HardwareError>();
            while (errors.Count < max && reader.ReadEvent() is { } record)
                using (record)
                    if (Parse(record) is { } error) errors.Add(error);
            return errors;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The System event log could not be read: " + ex.Message, ex);
        }
    }

    public bool Start()
    {
        lock (_gate)
        {
            if (_watcher is not null) return true;
            EventLogWatcher? watcher = null;
            try
            {
                watcher = new EventLogWatcher(new EventLogQuery("System", PathType.LogName, $"*[System[{Filter}]]"));
                watcher.EventRecordWritten += OnWritten;
                watcher.Enabled = true;
                _watcher = watcher;
                return true;
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                watcher?.Dispose();
                Warning?.Invoke("Hardware error watch is off: " + ex.Message);
                return false;
            }
        }
    }

    private void OnWritten(object? sender, EventRecordWrittenEventArgs e)
    {
        if (e.EventException is not null)
        {
            Warning?.Invoke(e.EventException.Message);
            return;
        }
        if (e.EventRecord is not { } record) return;
        using (record)
            if (Parse(record) is { } error) Detected?.Invoke(error);
    }

    private static HardwareError? Parse(EventRecord record)
    {
        var kind = Classify(record.Id);
        if (kind is null) return null;
        return new(record.TimeCreated ?? DateTime.Now, kind.Value, record.Id,
            record.Id is 18 or 19 ? ApicId(record) : null, Advice(kind.Value));
    }

    public static HardwareErrorKind? Classify(int eventId) => eventId switch
    {
        19 => HardwareErrorKind.CpuCorrected,
        17 => HardwareErrorKind.PcieCorrected,
        47 => HardwareErrorKind.MemoryCorrected,
        18 or 20 => HardwareErrorKind.Fatal,
        4101 => HardwareErrorKind.DisplayReset,
        _ => null
    };

    public static string Advice(HardwareErrorKind kind) => kind switch
    {
        HardwareErrorKind.CpuCorrected => "CPU corrected an error. Undo the last Curve Optimizer, undervolt, overclock or XMP/EXPO change.",
        HardwareErrorKind.PcieCorrected => "PCIe corrected an error. Restore PCIe ASPM, reseat the device or lower the link generation.",
        HardwareErrorKind.MemoryCorrected => "Memory corrected an error. Relax RAM timings or turn XMP/EXPO off, then test the RAM.",
        HardwareErrorKind.Fatal => "Fatal hardware error. Return CPU, GPU and RAM to stock and check cooling and power.",
        HardwareErrorKind.DisplayReset => "The display driver reset. Undo the GPU overclock or undervolt first, then check the driver.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string? ApicId(EventRecord record)
    {
        try
        {
            return XDocument.Parse(record.ToXml()).Descendants()
                .FirstOrDefault(n => n.Name.LocalName == "Data" && (string?)n.Attribute("Name") == "ApicId")?.Value;
        }
        catch (Exception ex) when (ex is EventLogException or XmlException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_watcher is null) return;
            _watcher.EventRecordWritten -= OnWritten;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
