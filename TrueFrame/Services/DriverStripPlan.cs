using System.IO;
using System.Xml.Linq;

namespace TrueFrame.Services;

/// <summary>Optional removals. PhysX is needed by older games; HD Audio carries HDMI/DisplayPort sound.</summary>
public sealed record StripOptions(bool RemovePhysX = false, bool RemoveHdAudio = false, bool RemoveAnsel = true);

/// <summary>The dry run: what stays and what goes. Folder names are relative to Directory.</summary>
public sealed record StripPlan(string Directory, IReadOnlyList<string> Keep, IReadOnlyList<string> Remove);

public static class DriverStripPlanner
{
    // Only known folders are removed; unknown ones stay. Display.Optimus and Display.NvContainer
    // (Control Panel) are deliberately absent. Names (verify) against each driver branch.
    private static readonly string[] Bloat =
    {
        "Display.GFExperience", "GFExperience", "GFExperience.NvStreamSrv", "NvApp", "NvApp.MessageBus",
        "NvBackend", "NvContainer", "NvTelemetry", "ShadowPlay", "ShieldWirelessController", "NvVAD", "NvvHCI",
        "Update.Core", "Display.Update", "FrameViewSDK", "Display.3DVision", "NV3DVision", "NV3DVisionUSB.Driver",
        "LEDVisualizer", "nodejs"
    };

    private static readonly string[] ConsentFiles = { "EulaHtmlFile", "FunctionalConsentFile", "PrivacyPolicyFile" };

    public static StripPlan Create(string directory, StripOptions options)
    {
        foreach (var required in new[] { "Display.Driver", "NVI2" })
            if (!Directory.Exists(Path.Combine(directory, required)))
                throw new InvalidDataException($"Not an NVIDIA display driver package: {required} is missing.");
        foreach (var required in new[] { "setup.exe", "setup.cfg" })
            if (!File.Exists(Path.Combine(directory, required)))
                throw new InvalidDataException($"Not an NVIDIA display driver package: {required} is missing.");

        var remove = new HashSet<string>(Bloat, StringComparer.OrdinalIgnoreCase);
        if (options.RemovePhysX) remove.Add("PhysX");
        if (options.RemoveHdAudio) remove.Add("HDAudio");
        if (options.RemoveAnsel) { remove.Add("Ansel"); remove.Add("NvCamera"); }

        var folders = Directory.GetDirectories(directory).Select(d => Path.GetFileName(d)!)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new(directory, folders.Where(f => !remove.Contains(f)).ToList(), folders.Where(remove.Contains).ToList());
    }

    /// <summary>Drops the consent-file entries that stop a silent install of a trimmed package (verify).</summary>
    public static void CleanSetupConfig(string path)
    {
        var document = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        document.Descendants("file")
            .Where(f => ConsentFiles.Any(c => ((string?)f.Attribute("name"))?.Contains(c, StringComparison.Ordinal) == true))
            .Remove();
        document.Save(path, SaveOptions.DisableFormatting);
    }
}
