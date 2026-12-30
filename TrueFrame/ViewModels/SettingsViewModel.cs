using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>One entry of the theme list.</summary>
public sealed record ThemeChoice(string Id, string Label);

/// <summary>Settings page: text size, window memory, detected anti-cheat and the way to a clean uninstall.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettingsStore _store;
    private readonly UiText _text;
    private readonly StartupService _startup;
    private AppSettings _settings;
    private string _status, _antiCheat = "";

    public SettingsViewModel(AppSettingsStore store, UiText text, StartupService startup)
    {
        _startup = startup;
        _store = store;
        _text = text;
        _settings = store.Load(out _status);
    }

    public string StorageText => PortableMode.Current is { } location
        ? string.Format(_text[location.Choice switch
        {
            StorageChoice.Portable => "ui.settings.storage.portable",
            StorageChoice.BlockedByInstalledBackups => "ui.settings.storage.blocked",
            StorageChoice.PortableNotWritable => "ui.settings.storage.readonly",
            _ => "ui.settings.storage.installed"
        }], location.Directory)
        : "";
    public AppSettings Current => _settings;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string AntiCheat { get => _antiCheat; private set => SetProperty(ref _antiCheat, value); }

    public int FontScalePercent
    {
        get => _settings.FontScalePercent;
        set
        {
            if (value == _settings.FontScalePercent) return;
            Update(_settings with { FontScalePercent = Math.Clamp(value, 90, 150) });
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ThemeChoice> Themes =>
    [
        new("Dark", _text["ui.settings.theme.dark"]),
        new("Light", _text["ui.settings.theme.light"]),
        new("OLED", _text["ui.settings.theme.oled"]),
    ];

    public string Theme
    {
        get => _settings.Theme;
        set
        {
            if (value is null || value == _settings.Theme) return;
            Update(_settings with { Theme = value });
            OnPropertyChanged();
        }
    }

    public bool CompactDensity
    {
        get => _settings.CompactDensity;
        set
        {
            if (value == _settings.CompactDensity) return;
            Update(_settings with { CompactDensity = value });
            OnPropertyChanged();
        }
    }

    public string PostGameText => _text["ui.settings.postgame"];
    public string AlertSilenceText => _text["ui.alerts.enable"];
    public string AlertSilenceNote => _text["ui.alerts.note"];
    public string QuietHoursText => _text["ui.alerts.windows"];
    public string PostGameNote => _text["ui.settings.postgame.note"];

    private IRelayCommand? _openQuietHours;

    /// <summary>Windows' own automatic Do Not Disturb rules, for builds where toasts are not changed here.</summary>
    public IRelayCommand OpenQuietHoursCommand => _openQuietHours ??= new RelayCommand(() =>
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("ms-settings:quiethours") { UseShellExecute = true });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    });

    public bool AlertSilence
    {
        get => _settings.AlertSilence;
        set
        {
            if (value == _settings.AlertSilence) return;
            Update(_settings with { AlertSilence = value });
        }
    }

    public bool PostGameSummary
    {
        get => _settings.PostGameSummary;
        set
        {
            if (value == _settings.PostGameSummary) return;
            Update(_settings with { PostGameSummary = value });
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ThemeChoice> Languages => [new("en-US", "English"), new("vi-VN", "Tiếng Việt")];

    public string Language
    {
        get => _settings.Language;
        set
        {
            if (value is null || value == _settings.Language) return;
            Update(_settings with { Language = value });
            OnPropertyChanged();
        }
    }

    public string LanguageText => _text["ui.settings.language"];
    public string LanguageNote => _text["ui.settings.language.note"];
    public string ThemeText => _text["ui.settings.theme"];
    public string CompactText => _text["ui.settings.compact"];

    public bool RememberWindow
    {
        get => _settings.RememberWindow;
        set
        {
            if (value == _settings.RememberWindow) return;
            Update(_settings with { RememberWindow = value });
            OnPropertyChanged();
        }
    }

    public bool SimpleMode
    {
        get => _settings.SimpleMode;
        set
        {
            if (value == _settings.SimpleMode) return;
            Update(_settings with { SimpleMode = value });
            OnPropertyChanged();
        }
    }

    public string SimpleModeText => _text["ui.settings.simple"];

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            if (value == _settings.MinimizeToTray) return;
            Update(_settings with { MinimizeToTray = value });
            OnPropertyChanged();
        }
    }

    public bool StartWithWindows
    {
        get => _startup.IsEnabled;
        set
        {
            if (value == _startup.IsEnabled) return;
            Status = _startup.Set(value, out var error) ? "" : error;
            OnPropertyChanged(); // shows the real state again after a failure
        }
    }

    public bool CanStartWithWindows => _startup.Gate.Allowed;
    public string StartupText => _text["ui.settings.startup"];
    public string StartupNote => CanStartWithWindows ? _text["ui.settings.startup.note"] : _startup.Gate.Reason ?? "";
    public string MinimizeText => _text["ui.settings.minimizeToTray"];
    public string AppearanceHeading => _text["ui.settings.appearance"];
    public string FontText => _text["ui.settings.font"];
    public string RememberText => _text["ui.settings.remember"];
    public string SafetyHeading => _text["ui.settings.safety"];
    public string UninstallHeading => _text["ui.settings.uninstall"];
    public string UninstallNote => _text["ui.settings.uninstall.note"];
    public string BackupsText => _text["ui.settings.backups"];

    public void SaveWindow(double left, double top, double width, double height, bool maximized)
    {
        if (_settings.RememberWindow)
            Update(_settings with { Left = left, Top = top, Width = width, Height = height, Maximized = maximized });
    }

    public void Show(string pageId)
    {
        if (pageId != "settings") return;
        OnPropertyChanged(nameof(StartWithWindows)); // Restore All Stock may have removed it
        try
        {
            var found = new AntiCheatGuardService().Detect();
            AntiCheat = found.Count == 0 ? _text["ui.settings.ac.none"]
                : _text["ui.settings.ac.found"] + " " + string.Join(", ", found);
        }
        catch (Exception ex) { AntiCheat = ex.Message; }
    }

    /// <summary>Saved through this view model so a later settings change keeps the limits. Returns the error.</summary>
    public string SaveAlerts(AlertThresholds alerts)
    {
        Update(_settings with { Alerts = alerts });
        return Status;
    }

    private void Update(AppSettings settings)
    {
        _settings = settings;
        Status = _store.Save(settings, out var error) ? "" : error;
    }
}
