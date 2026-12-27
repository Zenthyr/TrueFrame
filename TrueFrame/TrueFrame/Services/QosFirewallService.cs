using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record QosStatus(bool NlaBypassed, IReadOnlyList<string> OtherPolicies);

/// <summary>
/// DSCP 46 policy per game (the Group Policy registry format, so rollback covers it) and optional inbound
/// allow rules. Writing needs admin; reading status does not. No game process is opened.
/// </summary>
public sealed class QosFirewallService(RegistryBackupService backup, AntiCheatGuardService guard)
{
    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows\QoS";
    private const string NlaKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\QoS";
    private const string NlaValue = "Do not use NLA";

    public const string DscpImproves = "Marks the game's packets DSCP 46 (UDP and TCP) so a router or Wi-Fi that honours it can queue them first.";
    public const string DscpTradeOff = "No effect if the router ignores DSCP; ISPs usually strip it. Takes effect after a policy refresh or reboot (verify).";
    public const string FirewallImproves = "Lets peers connect to a game you host.";
    public const string FirewallTradeOff = "Opens inbound ports for this program on private and domain networks. It does not lower ping.";

    public void ApplyDscp(string exeName)
    {
        CheckExeName(exeName);
        var key = $@"HKLM\{Policies}\TrueFrame_{exeName}";
        var values = new (string Name, string Value)[]
        {
            ("Version", "1.0"), ("Application Name", exeName), ("Protocol", "*"),
            ("Local Port", "*"), ("Remote Port", "*"), ("Local IP", "*"), ("Local IP Prefix Length", "*"),
            ("Remote IP", "*"), ("Remote IP Prefix Length", "*"), ("DSCP Value", "46"), ("Throttle Rate", "-1")
        };
        var operations = values.Select(v => Text(key, v.Name, v.Value)).ToList();
        // Without this, policies are ignored on networks that are not domain-joined.
        operations.Add(Text(@"HKLM\" + NlaKey, NlaValue, "1"));
        Apply("qos:" + exeName.ToLowerInvariant(), TweakDomain.Udp | TweakDomain.Tcp, operations);
    }

    public IReadOnlyList<string> RevertDscp(string exeName) => backup.Revert("qos:" + exeName.ToLowerInvariant());

    public void ApplyFirewall(string programPath)
    {
        CheckExeName(Path.GetFileName(programPath));
        if (!Path.IsPathFullyQualified(programPath) || !File.Exists(programPath))
            throw new FileNotFoundException("The game executable was not found.", programPath);
        var operations = new[] { "UDP", "TCP" }.Select(protocol => new TweakOperation
        {
            Type = OperationType.FirewallRule, Path = RuleName(programPath, protocol), Name = protocol,
            ValueKind = RegistryValueKind.String, Value = JsonSerializer.SerializeToElement(programPath)
        }).ToList();
        Apply(FirewallId(programPath), TweakDomain.Udp | TweakDomain.Tcp, operations);
    }

    public IReadOnlyList<string> RevertFirewall(string programPath) => backup.Revert(FirewallId(programPath));

    public QosStatus Status(string exeName)
    {
        CheckExeName(exeName);
        using var nla = Registry.LocalMachine.OpenSubKey(NlaKey);
        var others = new List<string>();
        using var root = Registry.LocalMachine.OpenSubKey(Policies);
        foreach (var name in root?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            using var policy = root!.OpenSubKey(name);
            if (name.Equals("TrueFrame_" + exeName, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(policy?.GetValue("Application Name") as string, exeName, StringComparison.OrdinalIgnoreCase))
                others.Add(name);
        }
        return new(nla?.GetValue(NlaValue) as string == "1", others);
    }

    private void Apply(string id, TweakDomain domain, IReadOnlyList<TweakOperation> operations) =>
        backup.Apply(new TweakDefinition
        {
            Id = id, NameKey = id, Category = "Network", Risk = RiskLevel.Moderate, Domain = domain,
            AntiCheatSafe = true, RequiresAdmin = true, Operations = operations
        }, guard.SafeMode);

    private static string FirewallId(string programPath) => "firewall:" + programPath.ToLowerInvariant();

    /// <summary>The path hash keeps two games with the same file name apart.</summary>
    private static string RuleName(string programPath, string protocol)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(programPath.ToLowerInvariant())))[..8];
        return $"TrueFrame {protocol} {Path.GetFileName(programPath)} {hash}";
    }

    private static void CheckExeName(string exeName)
    {
        if (!exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Expected a program file name such as game.exe.", nameof(exeName));
    }

    private static TweakOperation Text(string path, string name, string value) => new()
    {
        Type = OperationType.Registry, Path = path, Name = name,
        ValueKind = RegistryValueKind.String, Value = JsonSerializer.SerializeToElement(value)
    };
}
