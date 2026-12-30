namespace TrueFrame.Services;

[Flags]
public enum TweakChip
{
    None = 0, StandardUser = 1, Admin = 2, Safe = 4, Moderate = 8, Advanced = 16, Experimental = 32, Udp = 64,
    Tcp = 128, Modified = 256, NeedsReboot = 512, AntiCheatSafe = 1024, Starred = 2048, Drifted = 4096,
    Recommended = 8192
}

/// <summary>Chips in one group widen the result (OR); different groups and the other chips narrow it (AND).</summary>
public static class TweakFilter
{
    private static readonly TweakChip[] Groups =
    [
        TweakChip.StandardUser | TweakChip.Admin,
        TweakChip.Safe | TweakChip.Moderate | TweakChip.Advanced | TweakChip.Experimental,
        TweakChip.Udp | TweakChip.Tcp,
        TweakChip.Modified, TweakChip.NeedsReboot, TweakChip.AntiCheatSafe, TweakChip.Starred, TweakChip.Drifted,
        TweakChip.Recommended,
    ];

    public static bool Matches(TweakChip selected, TweakChip tags, string query, string name) =>
        Groups.All(group => (selected & group) == 0 || (selected & group & tags) != 0) && Fuzzy(query, name);

    /// <summary>Every typed character appears in the name in order; spaces are ignored.</summary>
    private static bool Fuzzy(string query, string name)
    {
        int at = 0;
        foreach (var c in query.Where(c => !char.IsWhiteSpace(c)))
        {
            at = name.IndexOf(c.ToString(), at, StringComparison.CurrentCultureIgnoreCase) + 1;
            if (at == 0) return false;
        }
        return true;
    }
}
