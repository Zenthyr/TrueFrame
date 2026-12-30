using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Form over IsoBuilderService. Writes only into the chosen work folder.</summary>
public sealed class IsoBuilderViewModel : ObservableObject
{
    private readonly IsoBuilderService _service;
    private readonly UiText _text;
    private CancellationTokenSource? _cancel;
    private IReadOnlyList<IsoEdition> _editions = Array.Empty<IsoEdition>();
    private IsoEdition? _edition;
    private string _source = "", _work = "", _locale = "", _timeZone = "", _computer = "", _status = "";
    private string? _result;
    private bool _drivers = true, _busy;

    public IsoBuilderViewModel(PrivilegeService privileges, UiText text, Func<string?> relaunch)
    {
        _service = new IsoBuilderService(privileges);
        _text = text;
        IsElevated = privileges.IsElevated;
        TimeZones = new[] { "" }.Concat(TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id)).ToList();
        ReadCommand = new AsyncRelayCommand(ReadAsync, () => IsElevated && !IsBusy && Source.Length > 0);
        BuildCommand = new AsyncRelayCommand(BuildAsync,
            () => IsElevated && !IsBusy && Edition is not null && WorkDirectory.Length > 0);
        CancelCommand = new RelayCommand(() => _cancel?.Cancel(), () => IsBusy);
        OpenResultCommand = new RelayCommand(OpenResult, () => _result is not null);
        RelaunchCommand = new RelayCommand(() => Status = relaunch() ?? "");
    }

    public bool IsElevated { get; }
    public bool NeedsAdmin => !IsElevated;
    public IReadOnlyList<string> TimeZones { get; }
    public IAsyncRelayCommand ReadCommand { get; }
    public IAsyncRelayCommand BuildCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand OpenResultCommand { get; }
    public IRelayCommand RelaunchCommand { get; }

    public string Source
    {
        get => _source;
        set
        {
            if (!SetProperty(ref _source, value.Trim())) return;
            // Edition numbers belong to one source only.
            Editions = Array.Empty<IsoEdition>();
            Edition = null;
            Refresh();
        }
    }

    public string WorkDirectory
    {
        get => _work;
        set { if (SetProperty(ref _work, value.Trim())) Refresh(); }
    }

    public IReadOnlyList<IsoEdition> Editions { get => _editions; private set => SetProperty(ref _editions, value); }
    public IsoEdition? Edition { get => _edition; set { if (SetProperty(ref _edition, value)) Refresh(); } }
    public bool IncludeDrivers { get => _drivers; set => SetProperty(ref _drivers, value); }
    public string Locale { get => _locale; set => SetProperty(ref _locale, value.Trim()); }
    public string TimeZone { get => _timeZone; set => SetProperty(ref _timeZone, value ?? ""); }
    public string ComputerName { get => _computer; set => SetProperty(ref _computer, value.Trim()); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsIdle => !IsBusy;

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            Refresh();
        }
    }

    public string SourceLabel => _text["ui.iso.source"];
    public string BrowseIsoText => _text["ui.iso.browse.iso"];
    public string BrowseFolderText => _text["ui.iso.browse.folder"];
    public string ReadText => _text["ui.iso.read"];
    public string EditionLabel => _text["ui.iso.edition"];
    public string WorkLabel => _text["ui.iso.work"];
    public string DriversText => _text["ui.iso.drivers"];
    public string LocaleLabel => _text["ui.iso.locale"];
    public string TimeZoneLabel => _text["ui.iso.timezone"];
    public string ComputerLabel => _text["ui.iso.computer"];
    public string BuildText => _text["ui.iso.build"];
    public string CancelText => _text["ui.iso.cancel"];
    public string OpenResultText => _text["ui.iso.open"];
    public string AdminText => _text["ui.iso.admin"];
    public string RelaunchText => _text["ui.iso.relaunch"];
    public string WarningText => _text["ui.iso.warning"];

    private void Refresh()
    {
        ReadCommand.NotifyCanExecuteChanged();
        BuildCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        OpenResultCommand.NotifyCanExecuteChanged();
    }

    private Task ReadAsync() => RunAsync(async token =>
    {
        var source = Source;
        var editions = await Task.Run(() => _service.ListEditionsAsync(source, token), token);
        Editions = editions;
        Edition = editions.Count > 0 ? editions[0] : null;
        Status = editions.Count > 0 ? "" : _text["ui.iso.none"];
    });

    private Task BuildAsync() => RunAsync(async token =>
    {
        _result = null;
        var options = new IsoBuildOptions
        {
            Source = Source, WorkDirectory = WorkDirectory, ImageIndex = Edition!.Index,
            IncludeThisPcDrivers = IncludeDrivers, Locale = Locale, TimeZone = TimeZone, ComputerName = ComputerName,
        };
        var progress = new Progress<string>(message => { if (IsBusy) Status = message; });
        var result = await Task.Run(() => _service.BuildAsync(options, progress, token));
        _result = result.Success ? result.IsoFile ?? result.MediaFolder : null;
        IsBusy = false; // a late progress report must not replace the outcome
        Status = result.Message;
    });

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        IsBusy = true;
        Status = _text["ui.iso.working"];
        try { await work(cancel.Token); }
        catch (OperationCanceledException) { Status = _text["ui.iso.cancelled"]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or Win32Exception)
        {
            Status = ex.Message;
        }
        finally
        {
            _cancel = null;
            IsBusy = false;
            Refresh();
        }
    }

    // Shows the folder that holds the result; nothing is launched.
    private void OpenResult()
    {
        if (_result is null) return;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var info = new ProcessStartInfo(explorer) { UseShellExecute = false };
            info.ArgumentList.Add(Directory.Exists(_result) ? _result : Path.GetDirectoryName(_result)!);
            using var process = Process.Start(info);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException) { Status = ex.Message; }
    }
}
