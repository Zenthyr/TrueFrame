using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>P5.8: input changes and advice. Mouse, keyboard and hotkey tweaks live in tweaks.json.</summary>
public sealed partial class AudioAndInputService
{
    public const string QueueSizeId = "input.queueSize";
    public const string UsbSuspendId = "input.usbSuspend";

    public sealed record SaturationAdvice(double MinimumInchesPerSecond, bool SaturatesAtSpeed, string Message);

    public sealed record FeatureGate(bool Available, string Reason);

    /// <summary>Class driver queue length. No measured latency gain; a small queue can drop events.</summary>
    public void SetInputQueueSizes(bool antiCheatSafeMode, int size = 50)
    {
        if (size is < 32 or > 50) throw new ArgumentOutOfRangeException(nameof(size), "Use 32 to 50.");
        ApplyInput(QueueSizeId, new[]
        {
            Dword(@"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize", size),
            Dword(@"HKLM\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters", "KeyboardDataQueueSize", size)
        }, antiCheatSafeMode);
    }

    /// <summary>Turns off idle suspend on mice, keyboards and audio devices whose driver already has the value.</summary>
    public void DisableUsbSuspend(IEnumerable<UsbDevice> devices, bool antiCheatSafeMode)
    {
        const UsbKind wanted = UsbKind.Mouse | UsbKind.Keyboard | UsbKind.Audio;
        var operations = new List<TweakOperation>();
        foreach (var device in devices.Where(d => (d.Kind & wanted) != 0))
        {
            var sub = $@"SYSTEM\CurrentControlSet\Enum\{device.Id}\Device Parameters";
            using var key = Registry.LocalMachine.OpenSubKey(sub);
            if (key is null) continue;
            foreach (var name in new[] { "EnhancedPowerManagementEnabled", "AllowIdleIrpInD3" })
            {
                if (key.GetValue(name) is null) continue;
                var kind = key.GetValueKind(name);
                if (kind is not (RegistryValueKind.DWord or RegistryValueKind.Binary)) continue;
                operations.Add(new TweakOperation
                {
                    Type = OperationType.Registry, Path = @"HKLM\" + sub, Name = name, ValueKind = kind,
                    Value = kind == RegistryValueKind.DWord
                        ? JsonSerializer.SerializeToElement(0)
                        : JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[((byte[])key.GetValue(name)!).Length]))
                });
            }
        }
        ApplyInput(UsbSuspendId, operations, antiCheatSafeMode);
    }

    public IReadOnlyList<string> RevertInput(string tweakId) => _backup.Revert(tweakId);

    /// <summary>One report needs at least one count, so speed (in/s) x DPI must reach the polling rate.</summary>
    public static SaturationAdvice CheckSaturation(int dpi, int pollingHz, double inchesPerSecond)
    {
        if (dpi <= 0 || pollingHz <= 0 || inchesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(dpi), "DPI and polling rate must be positive.");
        var minimum = (double)pollingHz / dpi;
        var saturates = inchesPerSecond >= minimum;
        var message = saturates
            ? $"{dpi} DPI fills {pollingHz} Hz at {inchesPerSecond:F1} in/s."
            : $"{dpi} DPI needs {minimum:F1} in/s to fill {pollingHz} Hz. Slower movement sends fewer reports; raise DPI or lower the rate.";
        return new SaturationAdvice(minimum, saturates, message);
    }

    /// <summary>Controller overclocking needs a filter driver such as hidusbf, so it is never offered.</summary>
    public static FeatureGate ControllerPollingOverride(bool antiCheatSafeMode) => new(false,
        antiCheatSafeMode
            ? "Disabled by Anti-Cheat Safe Mode: it needs an unsigned or filter driver."
            : "Not offered: it needs a third-party filter driver, which TrueFrame never installs.");

    private static TweakOperation Dword(string path, string name, int value) => new()
    {
        Type = OperationType.Registry, Path = path, Name = name, Value = JsonSerializer.SerializeToElement(value)
    };

    private void ApplyInput(string id, IEnumerable<TweakOperation> operations, bool antiCheatSafeMode)
    {
        var list = operations.ToList();
        if (list.Count == 0) throw new NotSupportedException("No device or driver supports this change.");
        _backup.Apply(new TweakDefinition
        {
            Id = id, NameKey = id + ".name", ImprovesText = id + ".improves", TradeOffText = id + ".tradeoff",
            Category = "Input", Domain = TweakDomain.Input, Risk = RiskLevel.Advanced,
            AntiCheatSafe = true, RequiresReboot = true, Operations = list
        }, antiCheatSafeMode);
    }
}
