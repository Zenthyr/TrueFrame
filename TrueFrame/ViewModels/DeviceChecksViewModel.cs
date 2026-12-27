using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Read-only mouse, USB and audio checks. Nothing on the PC is changed.</summary>
public sealed class DeviceChecksViewModel : ObservableObject
{
    private const int PollSeconds = 10;
    private readonly AudioAndInputService _audio;
    private readonly UiText _text;
    private string _report = "", _pageId = "";
    private string _dpi = "800", _hz = "1000", _speed = "2";
    private bool _running;

    public DeviceChecksViewModel(RegistryBackupService backup, UiText text)
    {
        _audio = new AudioAndInputService(backup);
        _text = text;
        PollingCommand = Command(PollingAsync);
        UsbCommand = Command(UsbAsync);
        AudioCommand = Command(AudioAsync);
        SaturationCommand = new RelayCommand(Saturation);
        DisplayCommand = new RelayCommand(Display);
        DriftCommand = Command(DriftAsync);
        PadRateCommand = Command(PadRateAsync);
    }

    public IAsyncRelayCommand PollingCommand { get; }
    public IAsyncRelayCommand UsbCommand { get; }
    public IAsyncRelayCommand AudioCommand { get; }
    public IRelayCommand SaturationCommand { get; }
    public IRelayCommand DisplayCommand { get; }
    public IAsyncRelayCommand DriftCommand { get; }
    public IAsyncRelayCommand PadRateCommand { get; }
    public string DriftText => _text["ui.dev.gamepad.drift"];
    public string PadRateText => _text["ui.dev.gamepad.rate"];
    public string PadNote => _text["ui.dev.gamepad.override"];
    public string DisplayText => _text["ui.dev.display"];

    public bool IsInput => _pageId == "input_usb";
    public bool IsAudio => _pageId == "display_audio";
    public string Report { get => _report; private set => SetProperty(ref _report, value); }
    public string Dpi { get => _dpi; set => SetProperty(ref _dpi, value); }
    public string Hz { get => _hz; set => SetProperty(ref _hz, value); }
    public string Speed { get => _speed; set => SetProperty(ref _speed, value); }

    public string Heading => _text["ui.dev.heading"];
    public string PollingText => _text["ui.dev.polling"];
    public string UsbText => _text["ui.dev.usb"];
    public string AudioText => _text["ui.dev.audio"];
    public string DpiLabel => _text["ui.dev.dpi"];
    public string HzLabel => _text["ui.dev.hz"];
    public string SpeedLabel => _text["ui.dev.speed"];
    public string SaturationText => _text["ui.dev.saturation"];

    public void Show(string pageId)
    {
        if (pageId == _pageId) return;
        _pageId = pageId;
        if (!_running) Report = "";
        OnPropertyChanged(nameof(IsInput));
        OnPropertyChanged(nameof(IsAudio));
    }

    private IAsyncRelayCommand Command(Func<Task<string>> check) =>
        new AsyncRelayCommand(() => RunAsync(check), () => !_running);

    private async Task RunAsync(Func<Task<string>> check)
    {
        if (_running) return;
        _running = true;
        Refresh();
        var page = _pageId;
        string result;
        try { result = await check(); }
        catch (Exception ex) { result = _text["ui.dev.failed"] + " " + ex.Message; }
        _running = false;
        Refresh();
        Report = page == _pageId ? result : ""; // a result for another page would be misleading
    }

    private void Refresh()
    {
        PollingCommand.NotifyCanExecuteChanged();
        UsbCommand.NotifyCanExecuteChanged();
        AudioCommand.NotifyCanExecuteChanged();
        DriftCommand.NotifyCanExecuteChanged();
        PadRateCommand.NotifyCanExecuteChanged();
    }

    private async Task<string> PollingAsync()
    {
        using var analyzer = new RawMouseAnalyzer();
        analyzer.Start();
        for (int left = PollSeconds; left > 0; left--)
        {
            Report = $"{_text["ui.dev.move"]} {left}";
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        var stats = analyzer.Snapshot();
        analyzer.Stop();
        if (stats is null) return _text["ui.dev.too_few"];
        return string.Join(Environment.NewLine,
            $"Estimated rate: {stats.EstimatedHz:0} Hz (nominal {stats.NominalHz} Hz), {stats.Samples} samples",
            $"Interval p50 / p95 / p99 / max: {stats.P50Ms:0.###} / {stats.P95Ms:0.###} / {stats.P99Ms:0.###} / {stats.MaxMs:0.###} ms",
            $"Jitter: {stats.JitterMs:0.###} ms, late reports: {stats.LatePercent:0.#}%",
            _text["ui.dev.polling.note"]);
    }

    private async Task<string> UsbAsync() => await Task.Run(() =>
    {
        var devices = new UsbDiagnosticsService().Scan();
        var text = new StringBuilder();
        foreach (var controller in devices.GroupBy(d => d.ControllerName))
        {
            text.AppendLine(controller.Key);
            foreach (var device in controller)
                text.AppendLine($"  {device.Name} ({device.Kind}){(device.BehindExternalHub ? ", behind external hub" : "")}");
        }
        text.AppendLine();
        var findings = UsbDiagnosticsService.Analyze(devices);
        if (findings.Count == 0) text.AppendLine(_text["ui.dev.no_findings"]);
        foreach (var finding in findings) text.AppendLine("\u25B2 " + finding.Message);
        return text.ToString();
    });

    private async Task<string> AudioAsync()
    {
        var audit = await _audio.RunAudioAuditAsync();
        var text = new StringBuilder();
        foreach (var endpoint in audit.Endpoints)
        {
            var kind = endpoint.IsCapture ? "Input" : "Output";
            var format = endpoint.SampleRate is { } rate ? $"{rate} Hz / {endpoint.Bits} bit" : "format unknown";
            text.AppendLine($"{kind}: {endpoint.Name}, {format}{(endpoint.IsDefault ? ", default" : "")}" +
                (endpoint.ReadError is null ? "" : $" ({endpoint.ReadError})"));
        }
        text.AppendLine();
        if (audit.Findings.Count == 0) text.AppendLine(_text["ui.dev.no_findings"]);
        foreach (var finding in audit.Findings)
            text.AppendLine((finding.Severity == AudioAndInputService.AudioSeverity.Warning ? "\u25B2 " : "\u2022 ")
                + finding.Message);
        return text.ToString();
    }

    private static uint? FirstController(GamepadTester tester)
    {
        for (uint index = 0; index < 4; index++)
            if (tester.Read(index) is not null) return index;
        return null;
    }

    private async Task<string> DriftAsync()
    {
        var tester = new GamepadTester();
        if (FirstController(tester) is not { } index) return _text["ui.dev.gamepad.none"];
        Report = _text["ui.dev.gamepad.hands_off"];
        await Task.Delay(TimeSpan.FromSeconds(2));
        var (left, right) = await tester.MeasureDriftAsync(index);
        string Line(string side, StickDrift d) => string.Format(CultureInfo.CurrentCulture,
            _text["ui.dev.gamepad.drift_result"], _text[side], d.CenterPercent.ToString("0.0", CultureInfo.CurrentCulture),
            d.PeakPercent.ToString("0.0", CultureInfo.CurrentCulture), d.SuggestedDeadzonePercent);
        return Line("ui.dev.gamepad.left", left) + Environment.NewLine + Line("ui.dev.gamepad.right", right);
    }

    private async Task<string> PadRateAsync()
    {
        var tester = new GamepadTester();
        if (FirstController(tester) is not { } index) return _text["ui.dev.gamepad.none"];
        Report = _text["ui.dev.gamepad.rotate"];
        await Task.Delay(TimeSpan.FromSeconds(1));
        var hz = await tester.MeasureUpdateRateAsync(index);
        return hz <= 0 ? _text["ui.dev.gamepad.no_movement"]
            : string.Format(CultureInfo.CurrentCulture, _text["ui.dev.gamepad.rate_result"], Math.Round(hz));
    }

    private void Display()
    {
        try
        {
            var (width, height, current, max) = PowerSourceService.ReadRefresh();
            Report = $"{width}\u00D7{height} at {current} Hz; highest at this resolution: {max} Hz." + Environment.NewLine
                + _text[current < max ? "ui.dev.display.low" : "ui.dev.display.ok"];
        }
        catch (Exception ex) { Report = _text["ui.dev.failed"] + " " + ex.Message; }
    }

    private void Saturation()
    {
        if (int.TryParse(Dpi, out var dpi) && int.TryParse(Hz, out var hz) && dpi > 0 && hz > 0
            && double.TryParse(Speed, NumberStyles.Float, CultureInfo.CurrentCulture, out var speed) && speed >= 0)
            Report = AudioAndInputService.CheckSaturation(dpi, hz, speed).Message;
        else Report = _text["ui.dev.bad_input"];
    }
}
