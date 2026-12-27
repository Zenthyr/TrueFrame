using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

public sealed record AppSettings
{
    public int FontScalePercent { get; init; } = 100;
    public bool RememberWindow { get; init; } = true;
    public double? Left { get; init; }
    public double? Top { get; init; }
    public double? Width { get; init; }
    public double? Height { get; init; }
    public bool Maximized { get; init; }
    public bool MinimizeToTray { get; init; }
    public bool SimpleMode { get; init; }
    public bool PostGameSummary { get; init; }
    public string Theme { get; init; } = "Dark";
    public bool CompactDensity { get; init; }
    public string Language { get; init; } = "en-US";
}

/// <summary>TrueFrame's own preferences in the per-user store. Changes no Windows state.</summary>
public sealed class AppSettingsStore(string userStoreDirectory, PrivilegeService privileges)
{
    private string FilePath => Path.Combine(userStoreDirectory, "settings.json");

    /// <summary>A missing or damaged file gives the defaults; error says why when it is damaged.</summary>
    public AppSettings Load(out string error)
    {
        error = "";
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            SnapshotPolicy.RejectLinks(userStoreDirectory, FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            return settings with
            {
                FontScalePercent = Math.Clamp(settings.FontScalePercent, 90, 150),
                Language = settings.Language == "vi-VN" ? "vi-VN" : "en-US",
                Theme = settings.Theme is "Light" or "OLED" ? settings.Theme : "Dark",
            };
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new AppSettings();
        }
    }

    /// <summary>Returns false with the reason instead of throwing.</summary>
    public bool Save(AppSettings settings, out string error)
    {
        var gate = privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed)
        {
            error = gate.Reason ?? "";
            return false;
        }
        try
        {
            Directory.CreateDirectory(userStoreDirectory);
            var temp = FilePath + ".tmp";
            SnapshotPolicy.RejectLinks(userStoreDirectory, FilePath, temp);
            File.WriteAllText(temp, JsonSerializer.Serialize(settings));
            File.Move(temp, FilePath, overwrite: true);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
