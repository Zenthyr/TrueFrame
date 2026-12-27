using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Caps Delivery Optimization while a game runs, through its policy values. Call Begin on game start, End on
/// exit, and End again at startup to clean up after a crash. --restore-all also reverts it. Needs admin.
/// </summary>
public sealed class DeliveryThrottleService(RegistryBackupService backup, AntiCheatGuardService guard)
{
    private const string Id = "session:do-throttle";
    private const string Policy = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization";

    public void Begin() => backup.Apply(new TweakDefinition
    {
        Id = Id, NameKey = Id, Category = "Network", Risk = RiskLevel.Safe, AntiCheatSafe = true,
        Domain = TweakDomain.Tcp, RequiresAdmin = true,
        Operations = new[] { Percent("DOPercentageMaxBackgroundBandwidth", 5), Percent("DOPercentageMaxForegroundBandwidth", 10) }
    }, guard.SafeMode);

    public IReadOnlyList<string> End() => backup.Revert(Id);

    private static TweakOperation Percent(string name, int value) => new()
    {
        Type = OperationType.Registry, Path = Policy, Name = name,
        ValueKind = RegistryValueKind.DWord, Value = JsonSerializer.SerializeToElement(value)
    };
}
