using System.IO;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>Inbound allow rules behind OperationType.FirewallRule, through the HNetCfg COM API.</summary>
internal static class FirewallRuleNative
{
    private const string Prefix = "TrueFrame ";
    private const int Inbound = 1, Allow = 1, DomainAndPrivate = 1 | 2;

    public static bool Exists(string name)
    {
        dynamic policy = Create("HNetCfg.FwPolicy2");
        try
        {
            foreach (dynamic rule in policy.Rules)
                if (string.Equals((string)rule.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        finally { Marshal.FinalReleaseComObject(policy); }
    }

    /// <summary>protocol is "TCP" or "UDP".</summary>
    public static void Add(string name, string protocol, string program)
    {
        CheckName(name);
        int number = protocol switch
        {
            "TCP" => 6,
            "UDP" => 17,
            _ => throw new NotSupportedException($"Unsupported protocol '{protocol}'.")
        };
        if (!Path.IsPathFullyQualified(program) || !File.Exists(program))
            throw new FileNotFoundException("The game executable was not found.", program);
        Remove(name);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        dynamic rule = Create("HNetCfg.FWRule");
        try
        {
            rule.Name = name;
            rule.Description = "Created by TrueFrame. Removed by revert.";
            rule.ApplicationName = program;
            rule.Protocol = number;
            rule.Direction = Inbound;
            rule.Action = Allow;
            rule.Profiles = DomainAndPrivate;
            rule.Enabled = true;
            policy.Rules.Add(rule);
        }
        finally
        {
            Marshal.FinalReleaseComObject(rule);
            Marshal.FinalReleaseComObject(policy);
        }
    }

    /// <summary>Removes only rules TrueFrame named. Does nothing if the rule is already gone.</summary>
    public static void Remove(string name)
    {
        CheckName(name);
        if (!Exists(name)) return;
        dynamic policy = Create("HNetCfg.FwPolicy2");
        try { policy.Rules.Remove(name); }
        finally { Marshal.FinalReleaseComObject(policy); }
    }

    private static void CheckName(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{name}' is not a TrueFrame firewall rule.");
    }

    private static object Create(string progId) => Activator.CreateInstance(
        Type.GetTypeFromProgID(progId) ?? throw new NotSupportedException("Windows Firewall API is unavailable."))!;
}
