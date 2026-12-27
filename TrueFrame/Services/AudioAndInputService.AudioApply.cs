using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>P5.7.2: audio changes. Every write is snapshotted by RegistryBackupService.</summary>
public sealed partial class AudioAndInputService
{
    public const string Format48kId = "audio.format48k";
    public const string ExclusiveId = "audio.exclusive";
    public const string ApoBypassId = "audio.apoBypass";
    public const string LoudnessId = "audio.loudness";
    public const string EndpointDisableId = "audio.endpointDisable";
    public const string IdlePowerId = "audio.idlePower";
    public const string DuckingId = "audio.ducking";
    public const string AudioDgId = "audio.audiodg";

    private const string MediaClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}";
    private readonly RegistryBackupService _backup;

    public AudioAndInputService(RegistryBackupService backup) => _backup = backup;

    /// <summary>Playback and recording together. Bluetooth endpoints are skipped.</summary>
    public void Lock48k24(IEnumerable<AudioEndpoint> endpoints, bool antiCheatSafeMode) =>
        Apply(Format48kId, endpoints.Where(e => !e.IsBluetooth).Select(e =>
            Audio(e.Id, "format", Convert.ToBase64String(AudioNative.Build48k24(e.Id)))), antiCheatSafeMode);

    /// <summary>Allows exclusive mode; applications still choose whether to use it.</summary>
    public void AllowExclusive(IEnumerable<AudioEndpoint> endpoints, bool antiCheatSafeMode) =>
        Apply(ExclusiveId, endpoints.Select(e => Audio(e.Id, "exclusive", "1")), antiCheatSafeMode);

    public void BypassApo(IEnumerable<AudioEndpoint> endpoints, bool antiCheatSafeMode)
    {
        var list = endpoints.ToList();
        var conflict = list.FirstOrDefault(e => AudioNative.IsLoudnessOn(e.Id) == true);
        if (conflict is not null)
            throw new InvalidOperationException(
                $"Conflict: Loudness Equalization is on for {conflict.Name}. Revert or turn it off first.");
        Apply(ApoBypassId, list.Select(e => Audio(e.Id, "sysfx", "1")), antiCheatSafeMode);
    }

    public void EnableLoudness(AudioEndpoint endpoint, bool antiCheatSafeMode)
    {
        if (endpoint.IsCapture) throw new InvalidOperationException("Loudness Equalization is for playback devices.");
        if (AudioNative.IsSysFxDisabled(endpoint.Id))
            throw new InvalidOperationException("Conflict: enhancements are bypassed on this device. Revert the bypass first.");
        Apply(LoudnessId, new[] { Audio(endpoint.Id, "loudness", "1") }, antiCheatSafeMode);
    }

    public void DisableEndpoints(IEnumerable<AudioEndpoint> endpoints, bool antiCheatSafeMode)
    {
        var list = endpoints.ToList();
        if (list.Any(e => e.IsDefault || e.IsDefaultComms))
            throw new InvalidOperationException("A default device cannot be disabled.");
        Apply(EndpointDisableId, list.Select(e => Audio(e.Id, "visibility", "0")), antiCheatSafeMode);
    }

    /// <summary>ConservationIdleTime = 0, only on audio drivers that already have the value. Needs a reboot.</summary>
    public void DisableIdlePowerDown(bool antiCheatSafeMode)
    {
        var operations = new List<TweakOperation>();
        using var root = Registry.LocalMachine.OpenSubKey(MediaClass);
        foreach (var name in root?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            if (name.Length != 4 || !name.All(char.IsDigit)) continue;
            using var key = root!.OpenSubKey(name + @"\PowerSettings");
            var current = key?.GetValue("ConservationIdleTime");
            if (current is null) continue;
            var kind = key!.GetValueKind("ConservationIdleTime");
            operations.Add(new TweakOperation
            {
                Type = OperationType.Registry, Name = "ConservationIdleTime", ValueKind = kind,
                Path = $@"HKLM\{MediaClass}\{name}\PowerSettings",
                Value = current is byte[] bytes
                    ? JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[bytes.Length]))
                    : JsonSerializer.SerializeToElement(0)
            });
        }
        Apply(IdlePowerId, operations, antiCheatSafeMode, reboot: true);
    }

    /// <summary>"Do nothing" when Windows detects a call. Works for a standard user.</summary>
    public void DisableDucking(bool antiCheatSafeMode) =>
        Apply(DuckingId, new[]
        {
            new TweakOperation
            {
                Type = OperationType.Registry, Name = "UserDuckingPreference",
                Path = @"HKCU\Software\Microsoft\Multimedia\Audio",
                Value = JsonSerializer.SerializeToElement(3)
            }
        }, antiCheatSafeMode);

    /// <summary>High priority, off core 0, until audiodg restarts. Fails cleanly if Windows protects it.</summary>
    public void BoostAudioDg(bool antiCheatSafeMode) =>
        Apply(AudioDgId, new[] { Audio("audiodg", "process", AudioNative.HighPriorityOffCore0()) }, antiCheatSafeMode);

    public IReadOnlyList<string> RevertAudio(string tweakId) => _backup.Revert(tweakId);

    private static TweakOperation Audio(string path, string name, string value) => new()
    {
        Type = OperationType.AudioSetting, Path = path, Name = name,
        ValueKind = RegistryValueKind.String, Value = JsonSerializer.SerializeToElement(value)
    };

    private void Apply(string id, IEnumerable<TweakOperation> operations, bool antiCheatSafeMode, bool reboot = false)
    {
        var list = operations.ToList();
        if (list.Count == 0) throw new NotSupportedException("No device or driver supports this change.");
        _backup.Apply(new TweakDefinition
        {
            Id = id, NameKey = id + ".name", ImprovesText = id + ".improves", TradeOffText = id + ".tradeoff",
            Category = "Audio", Domain = TweakDomain.Audio, AntiCheatSafe = true, RequiresReboot = reboot,
            Operations = list
        }, antiCheatSafeMode);
    }
}
