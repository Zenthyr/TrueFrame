using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record SimplePill(LaptopContext Context, string Title, string Tip, bool Enabled, bool IsSelected);

/// <summary>Simple mode: score ring, three actions, one live strip and four power profiles.</summary>
public sealed class SimpleViewModel : ObservableObject
{
    private const string PingTarget = "1.1.1.1";
    // Circumference of the ring's centre line, in stroke widths: pi * (180 - 12) / 12.
    private const double RingLength = Math.PI * 168 / 12;
    private static readonly (LaptopContext Context, string Key)[] Offered =
    [
        (LaptopContext.Quiet, "simple.pill.quiet"), (LaptopContext.Balanced, "simple.pill.balanced"),
        (LaptopContext.Competitive, "simple.pill.competitive"), (LaptopContext.Streamer, "simple.pill.streamer"),
    ];

    private readonly ShellViewModel _shell;
    private readonly SessionRuntime _runtime;
    private readonly UiText _text;
    private readonly LaptopProfileService _laptop;
    private readonly WindowsSensors _sensors = new();
    private IReadOnlyList<SimplePill> _pills = [];
    private DoubleCollection _ring = new() { 0, 1000 };
    private LaptopContext? _selected;
    private string _game = "", _metrics = "", _message = "";
    private bool _showPing, _ticking;

    public SimpleViewModel(ShellViewModel shell, SessionRuntime runtime, UiText text)
    {
        _shell = shell;
        _runtime = runtime;
        _text = text;
        _laptop = new LaptopProfileService(runtime.Backup.SystemStoreDirectory, runtime.Privileges);
        ApplyProfileCommand = new RelayCommand<SimplePill>(ApplyProfile);
        RevertProfileCommand = new RelayCommand(RevertProfile, () => _selected is not null);
        ProModeCommand = new RelayCommand(() => shell.Settings.SimpleMode = false);
        shell.Overview.PropertyChanged += OnOverviewChanged;
        BuildPills();
        UpdateRing();
    }

    public ShellViewModel Shell => _shell;
    public OverviewViewModel Overview => _shell.Overview;
    public TweakListViewModel TweakList => _shell.TweakList;
    public IRelayCommand<SimplePill> ApplyProfileCommand { get; }
    public IRelayCommand RevertProfileCommand { get; }
    public IRelayCommand ProModeCommand { get; }

    public string ProModeText => _text["simple.pro"];
    public string ProfilesText => _text["simple.profiles"];
    public string RevertText => _text["tray.revertPlan"];
    public string BoostText => _text["simple.boost"];
    public string PingText => $"{_text["simple.ping"]} ({PingTarget})";

    public IReadOnlyList<SimplePill> Pills { get => _pills; private set => SetProperty(ref _pills, value); }
    public DoubleCollection Ring { get => _ring; private set => SetProperty(ref _ring, value); }
    public string Game { get => _game; private set => SetProperty(ref _game, value); }
    public string Metrics { get => _metrics; private set => SetProperty(ref _metrics, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public bool ShowPing { get => _showPing; set => SetProperty(ref _showPing, value); }
    public bool CanBoost => !_runtime.BoostLocked;

    public bool BoostOn
    {
        get => !_runtime.BoostPaused && !_runtime.BoostLocked;
        set
        {
            if (value == BoostOn) return;
            try { _runtime.ToggleBoost(); }
            catch (Exception ex) { Message = ex.Message; }
            OnPropertyChanged();
        }
    }

    /// <summary>Refreshes the live strip. The view calls this only while it is on screen.</summary>
    public async Task TickAsync()
    {
        if (_ticking) return;
        _ticking = true;
        try
        {
            var (games, since) = _runtime.Session;
            Game = games.Count == 0 ? _text["simple.nogame"]
                : string.Format(_text["simple.active"], string.Join(", ", games),
                    since is { } start ? (DateTimeOffset.Now - start).ToString(@"hh\:mm\:ss") : "—");
            OnPropertyChanged(nameof(BoostOn)); // the tray, palette or panic key may have changed it
            OnPropertyChanged(nameof(CanBoost));

            var (cpu, ram, temperature) = await Task.Run(() => (_sensors.CpuLoad(), WindowsSensors.MemoryLoad(),
                WindowsSensors.ThermalZones().Select(zone => zone.Celsius).Max()));
            var parts = new List<string>
            {
                $"CPU {Number(cpu, "%")}",
                $"RAM {Number(ram, "%")}",
                $"{_text["simple.thermal"]} {Number(temperature, " °C")}",
            };
            if (ShowPing) parts.Add($"Ping {await PingAsync()}");
            Metrics = string.Join("   ·   ", parts);
        }
        catch (Exception ex) { Metrics = ex.Message; }
        finally { _ticking = false; }
    }

    private static string Number(double? value, string unit) => value is { } number ? $"{number:0}{unit}" : "n/a";

    private static async Task<string> PingAsync()
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(PingTarget, 1000);
            return reply.Status == IPStatus.Success ? $"{reply.RoundtripTime} ms" : reply.Status.ToString();
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException)
        {
            return "n/a";
        }
    }

    private void OnOverviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OverviewViewModel.Score)) UpdateRing();
    }

    private void UpdateRing()
    {
        double fraction = double.TryParse(_shell.Overview.Score, out var score) ? Math.Clamp(score / 100, 0, 1) : 0;
        Ring = new DoubleCollection { fraction * RingLength, 1000 };
    }

    private void BuildPills() => Pills = Offered.Select(offered =>
    {
        var profile = LaptopProfileService.Profiles.First(p => p.Context == offered.Context);
        var gate = _laptop.Gate(offered.Context);
        string tip = $"{profile.Improves} {profile.TradeOff}" + (gate.Allowed ? "" : $" {gate.Reason}");
        string title = _text[offered.Key] + (_shell.IsElevated ? "" : $" ({_text["tray.admin"]})");
        return new SimplePill(offered.Context, title, tip, gate.Allowed, _selected == offered.Context);
    }).ToList();

    private void ApplyProfile(SimplePill? pill)
    {
        if (pill is null || _shell.IsBusy) return;
        try
        {
            var gate = _laptop.Gate(pill.Context);
            if (!gate.Allowed) Message = gate.Reason ?? _text["tray.admin"];
            else
            {
                _laptop.Apply(pill.Context);
                _selected = pill.Context;
                Message = "";
            }
        }
        catch (Exception ex) { Message = ex.Message; }
        BuildPills();
        RevertProfileCommand.NotifyCanExecuteChanged();
    }

    private void RevertProfile()
    {
        try
        {
            _laptop.Revert();
            _selected = null;
            Message = "";
        }
        catch (Exception ex) { Message = ex.Message; }
        BuildPills();
        RevertProfileCommand.NotifyCanExecuteChanged();
    }
}
