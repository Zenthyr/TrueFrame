using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TrueFrame.Services;

public sealed record IsoBuildOptions
{
    /// <summary>A Windows .iso file, or the root folder of already mounted or extracted media.</summary>
    public required string Source { get; init; }
    /// <summary>A new or empty folder on a local NTFS drive.</summary>
    public required string WorkDirectory { get; init; }
    public required int ImageIndex { get; init; }
    public bool IncludeThisPcDrivers { get; init; } = true;
    /// <summary>Null or empty leaves the choice to Windows Setup.</summary>
    public string? Locale { get; init; }
    public string? TimeZone { get; init; }
    public string? ComputerName { get; init; }
}

public sealed record IsoEdition(int Index, string Name);

/// <summary>
/// The pure parts of the ISO builder. The answer file never touches disks, accounts, passwords, TPM,
/// Secure Boot, Defender or the EULA: those stay with Windows Setup.
/// </summary>
public static partial class IsoBuildPlan
{
    [GeneratedRegex(@"^[a-z]{2,3}(-[A-Z][a-z]{3})?-[A-Z]{2}$")]
    private static partial Regex LocaleName();

    [GeneratedRegex(@"^(?![0-9]+$)[A-Za-z0-9-]{1,15}$")]
    private static partial Regex MachineName();

    /// <summary>Null when the options are usable; otherwise what is wrong. Reads nothing.</summary>
    public static string? Reject(IsoBuildOptions o)
    {
        if (!Path.IsPathFullyQualified(o.Source)) return "The source needs a full path.";
        if (!Path.IsPathFullyQualified(o.WorkDirectory) || o.WorkDirectory.StartsWith(@"\\", StringComparison.Ordinal))
            return "The work folder needs a full path on a local drive.";
        if (o.ImageIndex < 1) return "Choose a Windows edition.";
        if (Inside(o.WorkDirectory, o.Source) || Inside(o.Source, o.WorkDirectory))
            return "The source and the work folder must be separate.";
        if (!string.IsNullOrEmpty(o.Locale) && !LocaleName().IsMatch(o.Locale)) return "Use a locale such as en-US.";
        if (!string.IsNullOrEmpty(o.ComputerName) && !MachineName().IsMatch(o.ComputerName))
            return "A computer name has 1 to 15 letters, digits or hyphens, and is not only digits.";
        if (o.TimeZone is { Length: > 0 } zone && (zone.Length > 64 || zone.Any(char.IsControl)))
            return "The time zone name is not valid.";
        return null;
    }

    private static bool Inside(string child, string parent) =>
        (Path.TrimEndingDirectorySeparator(child) + Path.DirectorySeparatorChar).StartsWith(
            Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the output of dism /English /Get-WimInfo.</summary>
    public static IReadOnlyList<IsoEdition> ParseEditions(string output)
    {
        var editions = new List<IsoEdition>();
        int index = 0;
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            if (parts[0] == "Index") int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out index);
            else if (parts[0] == "Name" && index > 0)
            {
                editions.Add(new(index, parts[1]));
                index = 0;
            }
        }
        return editions;
    }

    /// <summary>Null when nothing was asked for, so no answer file is written.</summary>
    public static XDocument? AnswerFile(IsoBuildOptions o)
    {
        XNamespace ns = "urn:schemas-microsoft-com:unattend";
        XElement Component(string name, params object[] content) => new(ns + "component",
            new XAttribute("name", name), new XAttribute("processorArchitecture", "amd64"),
            new XAttribute("publicKeyToken", "31bf3856ad364e35"), new XAttribute("language", "neutral"),
            new XAttribute("versionScope", "nonSxS"), content);
        XElement Pass(string pass, XElement component) =>
            new(ns + "settings", new XAttribute("pass", pass), component);

        var passes = new List<XElement>();
        var machine = new List<XElement>();
        if (!string.IsNullOrEmpty(o.ComputerName)) machine.Add(new(ns + "ComputerName", o.ComputerName));
        if (!string.IsNullOrEmpty(o.TimeZone)) machine.Add(new(ns + "TimeZone", o.TimeZone));
        if (machine.Count > 0)
            passes.Add(Pass("specialize", Component("Microsoft-Windows-Shell-Setup", machine)));
        if (!string.IsNullOrEmpty(o.Locale))
            passes.Add(Pass("oobeSystem", Component("Microsoft-Windows-International-Core",
                new XElement(ns + "InputLocale", o.Locale), new XElement(ns + "SystemLocale", o.Locale),
                new XElement(ns + "UserLocale", o.Locale))));
        return passes.Count == 0 ? null
            : new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(ns + "unattend", passes));
    }

    /// <summary>Run from the media folder, so the boot file paths never need quoting.</summary>
    public static string[] OscdimgArguments(string outputIso) =>
    [
        "-m", "-o", "-u2", "-udfver102",
        @"-bootdata:2#p0,e,bboot\etfsboot.com#pEF,e,befi\microsoft\boot\efisys.bin",
        ".", outputIso,
    ];
}
