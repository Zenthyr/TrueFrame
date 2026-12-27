using System.Text.Json.Serialization;

namespace TrueFrame.Models;

/// <summary>Background processes are only ever lowered, so there is no raise option.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RulePriority { Unchanged, BelowNormal, Idle }

public sealed record ProcessRule
{
    /// <summary>Process name without ".exe".</summary>
    public required string ProcessName { get; init; }
    public RulePriority Priority { get; init; } = RulePriority.Unchanged;
    public bool EcoQos { get; init; }
    /// <summary>Logical processors the process may use; 0 leaves affinity alone.</summary>
    public long AffinityMask { get; init; }
}

/// <summary>The user's answer to "Is NVIDIA Reflex on in this game?". Unknown changes nothing.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReflexState { Unknown, On, Off }

public sealed record GameProfile
{
    /// <summary>Game process name without ".exe"; unique across profiles.</summary>
    public required string ProcessName { get; init; }
    public string DisplayName { get; init; } = "";
    public bool HighPriority { get; init; } = true;
    public bool DisableEcoQos { get; init; } = true;
    public bool TopologyAffinity { get; init; }
    public bool ConsoleMode { get; init; }
    public ReflexState Reflex { get; init; } = ReflexState.Unknown;
    /// <summary>Digital Vibrance while the game runs: 0 leaves it alone, otherwise 50 to 100.</summary>
    public int Vibrance { get; init; }
    public IReadOnlyList<ProcessRule> BackgroundRules { get; init; } = Array.Empty<ProcessRule>();
}

public sealed record ProfileDocument
{
    public const int CurrentVersion = 1;
    public int Version { get; init; } = CurrentVersion;
    public List<GameProfile> Profiles { get; init; } = new();
    /// <summary>Process names the library scan never offers.</summary>
    public List<string> Excluded { get; init; } = new();
    /// <summary>Extra folders whose subfolders are each scanned as one game.</summary>
    public List<string> GameFolders { get; init; } = new();
}
