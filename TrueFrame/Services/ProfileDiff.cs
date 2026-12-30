using System.Text;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record ProfileDiffResult(string Report, int Differences, int Unknown)
{
    /// <summary>The same comparison, one row per item, with matches. Left is the file, right is this PC.</summary>
    public IReadOnlyList<ProfileCompareRow> Rows { get; init; } = [];
}

/// <summary>
/// Compares a .trueframe document with what this PC has. Pure: reads nothing and writes nothing.
/// </summary>
public static class ProfileDiff
{
    /// <param name="catalog">Every built-in tweak id.</param>
    /// <param name="applied">Catalog ids with a saved pre-change state.</param>
    /// <param name="stateOf">Live state of one catalog id.</param>
    /// <param name="localProfiles">Null when this session cannot read the desktop user's profiles.</param>
    public static ProfileDiffResult Compare(TrueFrameDocument file, IReadOnlyCollection<string> catalog,
        IReadOnlyCollection<string> applied, Func<string, TweakState> stateOf,
        IReadOnlyList<GameProfile>? localProfiles)
    {
        var lines = new StringBuilder();
        int differences = 0, unknown = 0, matches = 0;
        var rows = new List<ProfileCompareRow>();

        void Differ(string mark, string text)
        {
            differences++;
            lines.AppendLine($"  {mark} {Clean(text)}");
        }
        void CannotCheck(string text)
        {
            unknown++;
            lines.AppendLine($"  ? {Clean(text)}");
        }

        lines.AppendLine("Tweaks (+ in file only, - on this PC only, ~ changed, ? not checked)");
        var wanted = file.Tweaks.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var id in wanted)
        {
            if (!catalog.Contains(id))
            {
                rows.Add(Row(ProfileSection.Tweak, id, Included, "notInVersion", ComparisonOutcome.Changed));
                Differ("+", $"{id}: not in this version of TrueFrame");
                continue;
            }
            var state = stateOf(id);
            rows.Add(state switch
            {
                TweakState.Applied => Row(ProfileSection.Tweak, id, Included, "applied", ComparisonOutcome.Same),
                TweakState.NotApplied => Row(ProfileSection.Tweak, id, Included, "notApplied", ComparisonOutcome.Changed),
                TweakState.Drifted => Row(ProfileSection.Tweak, id, Included, "drifted", ComparisonOutcome.Changed),
                TweakState.Unavailable => Row(ProfileSection.Tweak, id, Included, "unavailable", ComparisonOutcome.Unknown),
                _ => Row(ProfileSection.Tweak, id, Included, "locked", ComparisonOutcome.Unknown),
            });
            switch (state)
            {
                case TweakState.Applied: matches++; break;
                case TweakState.NotApplied: Differ("+", $"{id}: not applied by TrueFrame on this PC"); break;
                case TweakState.Drifted: Differ("~", $"{id}: applied, then changed outside TrueFrame"); break;
                case TweakState.Unavailable: CannotCheck($"{id}: not available on this hardware or Windows"); break;
                default: CannotCheck($"{id}: locked in this session (it may need Administrator)"); break;
            }
        }
        var inFile = wanted.ToHashSet(StringComparer.Ordinal);
        foreach (var id in applied.Where(id => !inFile.Contains(id)).Order(StringComparer.Ordinal))
        {
            rows.Add(Row(ProfileSection.Tweak, id, NotIncluded, "applied", ComparisonOutcome.Changed));
            Differ("-", $"{id}: applied here, not in the file");
        }

        lines.AppendLine("Game profiles");
        if (localProfiles is null)
        {
            rows.Add(Row(ProfileSection.GameProfile, "", "notCompared", "otherUser", ComparisonOutcome.Unknown));
            CannotCheck("not compared: this session belongs to a different user than the desktop");
        }
        else
        {
            var local = localProfiles.ToDictionary(p => p.ProcessName, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in file.GameProfiles)
            {
                if (!seen.Add(profile.ProcessName)) continue;
                var name = profile.ProcessName;
                if (!local.TryGetValue(name, out var mine))
                {
                    rows.Add(Row(ProfileSection.GameProfile, name, Included, NotIncluded, ComparisonOutcome.Changed));
                    Differ("+", name);
                }
                else if (Shape(mine) != Shape(profile))
                {
                    rows.Add(Row(ProfileSection.GameProfile, name, Included, "settingsDiffer", ComparisonOutcome.Changed));
                    Differ("~", $"{name}: settings differ");
                }
                else
                {
                    rows.Add(Row(ProfileSection.GameProfile, name, Included, Included, ComparisonOutcome.Same));
                    matches++;
                }
            }
            foreach (var name in local.Keys.Where(n => !seen.Contains(n)).Order(StringComparer.OrdinalIgnoreCase))
            {
                rows.Add(Row(ProfileSection.GameProfile, name, NotIncluded, Included, ComparisonOutcome.Changed));
                Differ("-", name);
            }
        }

        lines.Append($"Result: {matches} match, {differences} differ, {unknown} not checked.");
        return new(lines.ToString(), differences, unknown) { Rows = rows };
    }

    /// <summary>Two files side by side. Nothing on this PC is read.</summary>
    public static IReadOnlyList<ProfileCompareRow> CompareFiles(TrueFrameDocument left, TrueFrameDocument right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var rows = new List<ProfileCompareRow>();

        var leftIds = left.Tweaks.ToHashSet(StringComparer.Ordinal);
        var rightIds = right.Tweaks.ToHashSet(StringComparer.Ordinal);
        foreach (var id in leftIds.Union(rightIds).Order(StringComparer.Ordinal))
        {
            bool a = leftIds.Contains(id), b = rightIds.Contains(id);
            rows.Add(Row(ProfileSection.Tweak, id, a ? Included : NotIncluded, b ? Included : NotIncluded,
                a && b ? ComparisonOutcome.Same : ComparisonOutcome.Changed));
        }

        static Dictionary<string, GameProfile> ByName(TrueFrameDocument file) => file.GameProfiles
            .GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var first = ByName(left);
        var second = ByName(right);
        foreach (var name in first.Keys.Union(second.Keys, StringComparer.OrdinalIgnoreCase)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            bool a = first.TryGetValue(name, out var one), b = second.TryGetValue(name, out var two);
            var same = a && b && Shape(one!) == Shape(two!);
            rows.Add(Row(ProfileSection.GameProfile, name, a ? Included : NotIncluded,
                !b ? NotIncluded : a && !same ? "settingsDiffer" : Included,
                same ? ComparisonOutcome.Same : ComparisonOutcome.Changed));
        }
        return rows;
    }

    private const string Included = "included";
    private const string NotIncluded = "notIncluded";

    private static ProfileCompareRow Row(
        ProfileSection section, string name, string left, string right, ComparisonOutcome outcome) =>
        new(section, Clean(name), "ui.compare.value." + left, "ui.compare.value." + right, outcome);

    /// <summary>Text from a file must not send control sequences to the console.</summary>
    public static string Clean(string text) =>
        new(text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c)
            == System.Globalization.UnicodeCategory.Format ? '?' : c).ToArray());

    // The export may blank the display name, and process names ignore case.
    private static string Shape(GameProfile profile) => JsonSerializer.Serialize(
        profile with { ProcessName = profile.ProcessName.ToUpperInvariant(), DisplayName = "" });
}
