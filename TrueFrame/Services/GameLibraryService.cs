using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record DetectedGame(string Name, string ProcessName, string ExecutablePath, string Source);
public sealed record LibraryScanResult(IReadOnlyList<DetectedGame> Games, IReadOnlyList<string> Errors);

/// <summary>Finds installed games. Reads only, so it works without admin rights.</summary>
public sealed class GameLibraryService(ProfileStoreService profiles)
{
    private const int MaxDepth = 4; // reaches Unreal's Game\Project\Binaries\Win64
    private const int MaxExecutables = 500;

    // Executables that are never the game: launchers, installers, helpers, anti-cheat and video tools.
    private static readonly string[] ExcludedParts =
    {
        "unins", "setup", "install", "redist", "vcredist", "dxsetup", "dotnet", "crash", "report",
        "launcher", "updater", "helper", "easyanticheat", "beservice", "battleye", "vgtray",
        "faceit", "prereq", "cefprocess", "subprocess", "benchmark"
    };

    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "steamservice", "Battle.net", "Agent", "RiotClientServices",
        "RiotClientUx", "EADesktop", "UbisoftConnect", "upc", "GameBar",
        "Adobe Premiere Pro", "AfterFX", "Resolve", "obs64", "vegas", "CapCut", "Discord"
    };

    public static bool IsExcluded(string processName, IEnumerable<string>? userExcluded = null) =>
        ExcludedNames.Contains(processName)
        || ExcludedParts.Any(p => processName.Contains(p, StringComparison.OrdinalIgnoreCase))
        || (userExcluded?.Contains(processName, StringComparer.OrdinalIgnoreCase) ?? false);

    public LibraryScanResult Scan()
    {
        var errors = new List<string>();
        var games = new List<DetectedGame>();
        var settings = profiles.LoadLibrarySettings();
        if (settings.Problem is not null) errors.Add(settings.Problem);

        void Add(string source, string name, string directory, string? executable = null)
        {
            try
            {
                var path = executable is not null && File.Exists(executable)
                    && !IsExcluded(Path.GetFileNameWithoutExtension(executable), settings.Excluded)
                    ? executable : FindExecutable(directory, name, settings.Excluded);
                if (path is null) return;
                var process = Path.GetFileNameWithoutExtension(path);
                if (ProfileStoreService.Validate(new GameProfile { ProcessName = process }) is null)
                    games.Add(new(name, process, path, source));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                errors.Add($"{source} '{name}': {ex.Message}");
            }
        }

        void Source(string label, Action scan)
        {
            try { scan(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or System.Security.SecurityException or ArgumentException or InvalidOperationException)
            {
                errors.Add($"{label}: {ex.Message}");
            }
        }

        Source("Steam", () => ScanSteam(Add));
        Source("Epic", () => ScanEpic(Add));
        Source("Riot", () => ScanRiot(Add));
        Source("Installed programs", () => ScanUninstallKeys(Add));
        Source("Xbox", () =>
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                foreach (var folder in Folders(Path.Combine(drive.RootDirectory.FullName, "XboxGames")))
                    Add("Xbox", Path.GetFileName(folder), Path.Combine(folder, "Content"));
        });
        Source("Custom folders", () =>
        {
            foreach (var root in settings.Folders)
                foreach (var folder in Folders(root))
                    Add("Custom", Path.GetFileName(folder), folder);
        });

        return new(games.DistinctBy(g => g.ProcessName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), errors);
    }

    /// <summary>Creates a profile with the default boost. An existing profile is left as it is.</summary>
    public ProfileSaveResult AddToProfiles(DetectedGame game) =>
        profiles.Load().Profiles.Any(p => p.ProcessName.Equals(game.ProcessName, StringComparison.OrdinalIgnoreCase))
            ? new(false, "This game already has a profile.")
            : profiles.Save(new GameProfile { ProcessName = game.ProcessName, DisplayName = game.Name });

    /// <summary>Calls back when a game folder appears or disappears in a custom folder. Dispose to stop.</summary>
    public IDisposable Watch(Action changed)
    {
        var watchers = new Watchers();
        foreach (var folder in profiles.LoadLibrarySettings().Folders.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.DirectoryName };
            watcher.Created += (_, _) => changed();
            watcher.Deleted += (_, _) => changed();
            watcher.Renamed += (_, _) => changed();
            watcher.EnableRaisingEvents = true;
            watchers.Items.Add(watcher);
        }
        return watchers;
    }

    private sealed class Watchers : IDisposable
    {
        public List<FileSystemWatcher> Items { get; } = new();
        public void Dispose() { foreach (var item in Items) item.Dispose(); Items.Clear(); }
    }

    /// <summary>The likeliest game binary: an Unreal shipping build, then a folder-name match, then the largest.</summary>
    public static string? FindExecutable(string directory, string gameName, IEnumerable<string> userExcluded)
    {
        if (!Directory.Exists(directory)) return null;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = MaxDepth, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive
        };
        var excluded = userExcluded.ToList();
        static string Plain(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());
        var wanted = Plain(gameName);
        return Directory.EnumerateFiles(directory, "*.exe", options).Take(MaxExecutables)
            .Where(f => !IsExcluded(Path.GetFileNameWithoutExtension(f), excluded))
            .OrderByDescending(f => Path.GetFileNameWithoutExtension(f).EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => Plain(Path.GetFileNameWithoutExtension(f)).Equals(wanted, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();
    }

    /// <summary>Values of one key in Valve's text format, with its doubled backslashes undone.</summary>
    public static IEnumerable<string> VdfValues(string text, string key) =>
        Regex.Matches(text, $"\"{Regex.Escape(key)}\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.Replace(@"\\", @"\"));

    private static IEnumerable<string> Folders(string root) =>
        Directory.Exists(root) ? Directory.EnumerateDirectories(root) : Array.Empty<string>();

    private static void ScanSteam(Action<string, string, string, string?> add)
    {
        using var user = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
        var steam = user?.GetValue("SteamPath") as string ?? machine?.GetValue("InstallPath") as string;
        if (steam is null) return;
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steam) };
        var index = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(index))
            foreach (var path in VdfValues(File.ReadAllText(index), "path")) libraries.Add(Path.GetFullPath(path));
        foreach (var apps in libraries.Select(l => Path.Combine(l, "steamapps")).Where(Directory.Exists))
            foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var text = File.ReadAllText(manifest);
                if (VdfValues(text, "name").FirstOrDefault() is { } name
                    && VdfValues(text, "installdir").FirstOrDefault() is { } folder)
                    add("Steam", name, Path.Combine(apps, "common", folder), null);
            }
    }

    private static void ScanEpic(Action<string, string, string, string?> add)
    {
        var manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests)) return;
        foreach (var file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            string? Get(string key) => json.RootElement.TryGetProperty(key, out var v) ? v.GetString() : null;
            if (Get("DisplayName") is not { } name || Get("InstallLocation") is not { } folder) continue;
            add("Epic", name, folder, Get("LaunchExecutable") is { } exe ? Path.Combine(folder, exe) : null);
        }
    }

    private static void ScanRiot(Action<string, string, string, string?> add)
    {
        var metadata = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Riot Games", "Metadata");
        foreach (var product in Folders(metadata))
            foreach (var file in Directory.EnumerateFiles(product, "*.product_settings.yaml"))
            {
                var match = Regex.Match(File.ReadAllText(file), "product_install_full_path:\\s*\"?([^\"\\r\\n]+)");
                if (!match.Success) continue;
                var folder = match.Groups[1].Value.Trim();
                // The install folder is often just "live"; the metadata folder is named like "valorant.live".
                add("Riot", Path.GetFileName(product).Split('.')[0].Replace('_', ' '), folder, null);
            }
    }

    // Battle.net, Ubisoft and EA games register themselves as installed programs.
    private static void ScanUninstallKeys(Action<string, string, string, string?> add)
    {
        (string Publisher, string Source)[] publishers =
            { ("Blizzard", "Battle.net"), ("Ubisoft", "Ubisoft"), ("Electronic Arts", "EA App") };
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var list = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (list is null) continue;
            foreach (var id in list.GetSubKeyNames())
            {
                using var key = list.OpenSubKey(id);
                if (key?.GetValue("Publisher") is not string publisher
                    || key.GetValue("DisplayName") is not string name
                    || key.GetValue("InstallLocation") is not string { Length: > 3 } folder) continue;
                var source = publishers.FirstOrDefault(p => publisher.Contains(p.Publisher, StringComparison.OrdinalIgnoreCase)).Source;
                if (source is not null && !IsExcluded(name)) add(source, name, folder.Trim('"'), null);
            }
        }
    }
}
