using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Tools launcher. Opens folders and vendor pages only; it changes nothing.</summary>
public sealed class ToolsViewModel : ObservableObject
{
    private readonly string _logDirectory;
    private readonly UiText _text;
    private string _status = "";

    public ToolsViewModel(string logDirectory, UiText text, PrivilegeService privileges, Func<string?> relaunch)
    {
        Iso = new IsoBuilderViewModel(privileges, text, relaunch);
        ToggleIsoCommand = new RelayCommand(() => IsoOpen = !IsoOpen);
        _logDirectory = logDirectory;
        _text = text;
        LogsCommand = new RelayCommand(OpenLogs);
        LinkCommand = new RelayCommand<string>(Open);
    }

    private bool _isoOpen;
    public IsoBuilderViewModel Iso { get; }
    public bool IsoOpen { get => _isoOpen; set => SetProperty(ref _isoOpen, value); }
    public IRelayCommand ToggleIsoCommand { get; }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public IRelayCommand LogsCommand { get; }
    public IRelayCommand<string> LinkCommand { get; }

    public string BiosTitle => _text["ui.audit.bios"];
    public string BiosNote => _text["ui.audit.bios.note"];
    public string DriverTitle => _text["ui.driver.heading"];
    public string DriverNote => _text["ui.tools.driver"];
    public string IsoTitle => _text["ui.tools.iso"];
    public string IsoNote => _text["ui.tools.iso.note"];
    public string WheaTitle => _text["ui.audit.errors"];
    public string WheaNote => _text["ui.tools.whea"];
    public string LogsTitle => _text["ui.tools.logs"];
    public string LogsNote => _text["ui.tools.logs.note"];
    public string LinksTitle => _text["ui.tools.links"];
    public string LinksNote => _text["ui.tools.links.note"];
    public string OpenText => _text["ui.tools.open"];

    private void OpenLogs()
    {
        if (_logDirectory.Length == 0 || !Directory.Exists(_logDirectory)) Status = _text["ui.tools.logs.none"];
        else Open(_logDirectory);
    }

    // Going through Explorer keeps the browser at normal rights when TrueFrame is elevated (verify).
    private void Open(string? target)
    {
        if (string.IsNullOrEmpty(target)) return;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var info = new ProcessStartInfo(explorer) { UseShellExecute = false };
            info.ArgumentList.Add(target);
            using var process = Process.Start(info);
            Status = "";
        }
        catch (Exception ex) { Status = ex.Message; }
    }
}
