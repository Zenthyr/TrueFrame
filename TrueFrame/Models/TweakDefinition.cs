using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace TrueFrame.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RiskLevel { Safe, Moderate, Advanced, Experimental }

/// <summary>How well the claimed effect is supported, strongest first.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EvidenceTier { Measured, Documented, Anecdotal, Placebo }

/// <summary>What a tweak affects. Network tweaks say whether they act on UDP, TCP or both.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TweakDomain
{
    None = 0, Cpu = 1, Gpu = 2, Memory = 4, Kernel = 8, Display = 16,
    Audio = 32, Input = 64, Storage = 128, Udp = 256, Tcp = 512
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OperationType { Registry, Service, ScheduledTask, BcdEdit, PowerSetting, UserRight, NetSetting, FirewallRule, AudioSetting, GroupMember, MemoryCompression, DefenderExclusion, DisplayLayout, SystemSoundsMute }

public sealed record TweakOperation
{
    public required OperationType Type { get; init; }
    /// <summary>Registry key (HKLM\... or HKCU\...), service name, or task path. Unused for BcdEdit.</summary>
    public string Path { get; init; } = "";
    /// <summary>Registry value name or BCD element.</summary>
    public string Name { get; init; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RegistryValueKind ValueKind { get; init; } = RegistryValueKind.DWord;
    /// <summary>Number, string, string[], base64 (Binary), service start 2-4, or task enabled bool.</summary>
    public required JsonElement Value { get; init; }
    /// <summary>Skip on adapters whose driver lacks this setting.</summary>
    public bool OnlyIfPresent { get; init; }
}

public sealed record TweakDefinition
{
    public required string Id { get; init; }
    public required string NameKey { get; init; }
    public string DescriptionKey { get; init; } = "";
    public string Category { get; init; } = "";
    public RiskLevel Risk { get; init; } = RiskLevel.Moderate;
    /// <summary>Defaults to false so an unreviewed tweak is blocked in Safe Mode.</summary>
    public bool AntiCheatSafe { get; init; }
    public bool RequiresReboot { get; init; }
    /// <summary>Noticeable, Situational or Unproven.</summary>
    public string Effect { get; init; } = "Unproven";
    public required IReadOnlyList<TweakOperation> Operations { get; init; }

    // Mandatory for catalog entries (SnapshotPolicy.RejectDefinition); optional for generated ones.
    public TweakDomain? Domain { get; init; }
    public EvidenceTier? Evidence { get; init; }
    public bool? RequiresAdmin { get; init; }
    /// <summary>Localization key for "What it improves".</summary>
    public string ImprovesText { get; init; } = "";
    /// <summary>Localization key for "Trade-off / What it breaks".</summary>
    public string TradeOffText { get; init; } = "";
    /// <summary>User preference from the user store, never from tweaks.json.</summary>
    [JsonIgnore]
    public bool IsFavorite { get; init; }
}
