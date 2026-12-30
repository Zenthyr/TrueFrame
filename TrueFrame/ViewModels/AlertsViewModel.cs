using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed class AlertLimitRow(string id, string label) : ObservableObject
{
    private string _value = "";
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string Value { get => _value; set => SetProperty(ref _value, value); }
}

/// <summary>Edits the alert limits (Settings) and lists what is over them (Overview).</summary>
public sealed class AlertsViewModel : ObservableObject
{
    private readonly Func<AlertThresholds> _load;
    private readonly Func<AlertThresholds, string> _save;
    private readonly Func<AlertReadResult> _read;
    private readonly UiText _text;
    private string _status = "", _checkStatus = "";
    private bool _busy, _hasNotices;

    public AlertsViewModel(SettingsViewModel settings, Func<AlertReadResult> read, UiText text)
        : this(() => settings.Current.Alerts, settings.SaveAlerts, read, text) { }

    internal AlertsViewModel(Func<AlertThresholds> load, Func<AlertThresholds, string> save,
        Func<AlertReadResult> read, UiText text)
    {
        _load = load;
        _save = save;
        _read = read;
        _text = text;
        foreach (var id in new[] { "gpuTemp", "hotspotDelta", "ramPurge", "ping", "loss", "uptime", "disk" })
            Limits.Add(new(id, text["ui.alertlimits." + id]));
        SaveCommand = new RelayCommand(Save);
        CheckCommand = new AsyncRelayCommand(CheckAsync, () => !_busy);
        Load();
    }

    public ObservableCollection<AlertLimitRow> Limits { get; } = new();
    public ObservableCollection<string> Notices { get; } = new();
    public IRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand CheckCommand { get; }

    public bool HasNotices { get => _hasNotices; private set => SetProperty(ref _hasNotices, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string CheckStatus { get => _checkStatus; private set => SetProperty(ref _checkStatus, value); }
    public string Heading => _text["ui.alertlimits.heading"];
    public string Note => _text["ui.alertlimits.note"];
    public string SaveText => _text["ui.alertlimits.save"];
    public string SaveTip => _text["ui.alertlimits.save.tip"];
    public string NoticesHeading => _text["ui.alertlimits.notices"];
    public string CheckText => _text["ui.alertlimits.check"];
    public string CheckTip => _text["ui.alertlimits.check.tip"];

    /// <summary>Shows the saved values again, dropping unsaved typing.</summary>
    public void Load()
    {
        var t = _load();
        var values = new[] { t.GpuTempC, t.HotspotDeltaC, t.RamPurgeMb, t.PingMs, t.LossPercent, t.UptimeDays, t.DiskFreeGb };
        for (int i = 0; i < values.Length; i++) Limits[i].Value = values[i].ToString(CultureInfo.CurrentCulture);
    }

    private void Save()
    {
        var values = new int[Limits.Count];
        for (int i = 0; i < Limits.Count; i++)
            if (!int.TryParse(Limits[i].Value, NumberStyles.Integer, CultureInfo.CurrentCulture, out values[i]))
            {
                Status = string.Format(_text["ui.alertlimits.invalid"], Limits[i].Label);
                return;
            }
        var wanted = new AlertThresholds
        {
            GpuTempC = values[0], HotspotDeltaC = values[1], RamPurgeMb = values[2], PingMs = values[3],
            LossPercent = values[4], UptimeDays = values[5], DiskFreeGb = values[6],
        };
        var clamped = wanted.Clamp();
        var error = _save(clamped);
        Load();
        Status = error.Length > 0 ? error
            : _text[clamped == wanted ? "ui.alertlimits.saved" : "ui.alertlimits.clamped"];
    }

    private async Task CheckAsync()
    {
        if (_busy) return;
        _busy = true;
        CheckCommand.NotifyCanExecuteChanged();
        try
        {
            var limits = _load();
            var result = await Task.Run(_read);
            Notices.Clear();
            foreach (var alert in AlertEvaluator.Evaluate(result.Readings, limits))
                Notices.Add(string.Format(_text[alert.MessageKey], alert.Value, alert.Limit, alert.Subject));
            HasNotices = Notices.Count > 0;
            var lines = new List<string>(result.Errors);
            if (!HasNotices) lines.Insert(0, _text["ui.alertlimits.none"]);
            CheckStatus = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            CheckStatus = ex.Message;
        }
        finally
        {
            _busy = false;
            CheckCommand.NotifyCanExecuteChanged();
        }
    }
}
