using System.Globalization;
using System.Text;

namespace TrueFrame.Services;

/// <summary>Aliases are untranslated words a player may type. Name and text come from the language files.</summary>
public sealed record GlossaryTerm(string Id, params string[] Aliases)
{
    public string NameKey => "ui.glossary." + Id + ".name";
    public string TextKey => "ui.glossary." + Id + ".text";
}

public sealed record GlossaryEntry(string Id, string Name, string Text);

/// <summary>Plain-English (and Vietnamese) explanations of the terms used in the app.</summary>
public static class GlossaryService
{
    public static IReadOnlyList<GlossaryTerm> Terms { get; } =
    [
        new("msiMode", "MSI", "message signaled interrupts"),
        new("hpet", "high precision event timer"),
        new("dscp46", "DSCP", "QoS", "expedited forwarding"),
        new("bufferbloat", "SQM", "latency under load"),
        new("mtu", "path MTU", "PPPoE"),
        new("udpTcp", "UDP", "TCP"),
        new("rss", "receive side scaling"),
        new("jitter", "ping variation"),
        new("trefi", "refresh interval"),
        new("xmp", "EXPO", "memory profile"),
        new("independentFlip", "flip model", "present mode"),
        new("lows", "1% low", "0.1% low", "frame time"),
        new("dpc", "DPC latency", "ISR", "deferred procedure call"),
        new("aspm", "PCIe power saving"),
        new("rebar", "Resizable BAR", "Smart Access Memory"),
        new("hags", "GPU scheduling"),
        new("reflex", "NVIDIA Reflex", "render queue"),
        new("x3d", "V-Cache"),
        new("vbs", "HVCI", "memory integrity", "core isolation"),
        new("antiCheat", "Vanguard", "FACEIT", "EAC", "BattlEye"),
        new("gameDvr", "background recording", "Game Bar"),
        new("standby", "standby list", "purge RAM"),
        new("timer", "timer resolution"),
        new("fastStartup", "hybrid shutdown"),
        new("pollingRate", "Hz", "8000 Hz", "mouse"),
        new("hfp", "Bluetooth headset", "hands-free"),
        new("shaderCache", "shaders"),
        new("restorePoint", "System Restore")
    ];

    /// <summary>Ignores case and accents. Names and aliases that start with the query come first, then those
    /// that contain it, then matches in the explanation. An empty query returns every term by name.</summary>
    public static IReadOnlyList<GlossaryEntry> Search(string? query, Func<string, string> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var wanted = Fold(query?.Trim() ?? "");
        return Terms
            .Select(term =>
            {
                var entry = new GlossaryEntry(term.Id, lookup(term.NameKey), lookup(term.TextKey));
                var names = term.Aliases.Prepend(entry.Name).Select(Fold).ToList();
                var rank = wanted.Length == 0 || names.Any(n => n.StartsWith(wanted, StringComparison.Ordinal)) ? 0
                    : names.Any(n => n.Contains(wanted, StringComparison.Ordinal)) ? 1
                    : Fold(entry.Text).Contains(wanted, StringComparison.Ordinal) ? 2
                    : 3;
                return (Entry: entry, Rank: rank);
            })
            .Where(x => x.Rank < 3)
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => x.Entry)
            .ToList();
    }

    // "do tre" finds Vietnamese text written with accents.
    private static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(c);
            folded.Append(lower == '\u0111' ? 'd' : lower);
        }
        return folded.ToString();
    }
}
