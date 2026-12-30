using System.IO;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>Rules deciding which store an entry belongs to and what a user-writable store may change.</summary>
public static class SnapshotPolicy
{
    private const string UsersPrefix = @"HKU\";

    /// <summary>True for a registry value inside the given user's own hive.</summary>
    public static bool IsPerUser(OperationType type, string path, string userSid) =>
        type is OperationType.DisplayLayout or OperationType.SystemSoundsMute || // the user's own session
        type == OperationType.Registry &&
        path.StartsWith(UsersPrefix + userSid + @"\", StringComparison.OrdinalIgnoreCase);

    public static bool IsOtherUser(string path, string userSid) =>
        path.StartsWith(UsersPrefix, StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith(UsersPrefix + userSid + @"\", StringComparison.OrdinalIgnoreCase);

    /// <summary>What a tweak definition writes, before HKCU is pinned to a SID or adapters are expanded.</summary>
    public static (bool Machine, bool PerUser) Scope(IEnumerable<TweakOperation> operations)
    {
        bool machine = false, perUser = false;
        foreach (var op in operations)
        {
            if (op.Type is OperationType.DisplayLayout or OperationType.SystemSoundsMute || op.Type == OperationType.Registry &&
                op.Path.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase)) perUser = true;
            else machine = true;
        }
        return (machine, perUser);
    }

    /// <summary>Null when a catalog entry is consistent; otherwise what is wrong with it.</summary>
    public static string? RejectDefinition(TweakDefinition tweak)
    {
        if (tweak.Domain is null || tweak.Evidence is null || tweak.RequiresAdmin is null)
            return "Domain, Evidence and RequiresAdmin are required";
        if (string.IsNullOrWhiteSpace(tweak.ImprovesText) || string.IsNullOrWhiteSpace(tweak.TradeOffText))
            return "ImprovesText and TradeOffText are required";
        var (machine, _) = Scope(tweak.Operations);
        if (tweak.RequiresAdmin is var declared && declared != machine)
            return $"RequiresAdmin is {declared} but its operations say {machine}";
        return null;
    }

    /// <summary>Null when a user-store entry is acceptable; otherwise why it is rejected.</summary>
    public static string? RejectUserEntry(SnapshotEntry? entry, string userSid)
    {
        if (entry is null || entry.Path is null || entry.Name is null || entry.Owners is null)
            return "malformed entry";
        if (entry.Type == OperationType.SystemSoundsMute)
            return entry is { Name: "mute", ExistingAncestor: null } && !IsOtherUser(entry.Path, userSid)
                ? null : "malformed sound entry";
        if (entry.Type == OperationType.DisplayLayout)
            return entry is { Path: "display", Name: "layout", ExistingAncestor: null } ? null : "malformed display entry";
        if (IsOtherUser(entry.Path, userSid))
            return "belongs to another user";
        if (!IsPerUser(entry.Type, entry.Path, userSid))
            return "the user store may only change per-user registry values";

        var key = entry.Path[UsersPrefix.Length..];
        if (key.Split('\\').Any(part => part.Length == 0))
            return "malformed key path";

        // The ancestor bounds key deletion during restore, so it must stay inside this hive.
        var ancestor = entry.ExistingAncestor;
        if (ancestor is null) return null;
        bool insideHive = ancestor.Equals(userSid, StringComparison.OrdinalIgnoreCase) ||
            ancestor.StartsWith(userSid + @"\", StringComparison.OrdinalIgnoreCase);
        bool parentOfKey = key.Equals(ancestor, StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith(ancestor + @"\", StringComparison.OrdinalIgnoreCase);
        return insideHive && parentOfKey ? null : "invalid ancestor key";
    }

    /// <summary>Throws if a path is a junction or symbolic link, which could redirect an elevated write.</summary>
    public static void RejectLinks(params string[] paths)
    {
        foreach (var path in paths)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"{path} is a link. Delete it and retry.");
        }
    }
}
