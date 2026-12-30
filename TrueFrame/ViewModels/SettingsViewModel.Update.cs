using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Settings page: manual update check and verified download. Nothing runs until a button is pressed.</summary>
public sealed partial class SettingsViewModel
{
    private UpdateCheckService _updateCheck = new();
    private UpdateDownloadService _updateDownload = new();
    // Set at build time from GITHUB_REPOSITORY; empty in local builds.
    private string? _updateRepository = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateRepository")?.Value;
    private AsyncRelayCommand? _checkUpdate, _downloadUpdate;
    private RelayCommand? _cancelUpdate;
    private CancellationTokenSource? _updateCancel;
    private ReleaseInfo? _updateRelease;
    private ReleaseAsset? _updateAsset;
    private string _updateStatus = "", _updateNotes = "";
    private double _updateProgress;

    public string UpdateHeading => _text["ui.update.heading"];
    public string UpdateNote => _text["ui.update.note"];
    public string UpdateCheckText => _text["ui.update.check"];
    public string UpdateDownloadText => _text["ui.update.download"];
    public string UpdateCancelText => _text["ui.audit.cancel"];
    public string UpdateNotesName => _text["ui.update.notes"];
    public string UpdateStatus { get => _updateStatus; private set => SetProperty(ref _updateStatus, value); }
    public string UpdateNotes { get => _updateNotes; private set => SetProperty(ref _updateNotes, value); }
    public double UpdateProgress { get => _updateProgress; private set => SetProperty(ref _updateProgress, value); }

    public IAsyncRelayCommand CheckUpdateCommand =>
        _checkUpdate ??= new AsyncRelayCommand(CheckUpdateAsync, () => _updateCancel is null);
    public IAsyncRelayCommand DownloadUpdateCommand => _downloadUpdate ??= new AsyncRelayCommand(
        DownloadUpdateAsync, () => _updateCancel is null && _updateAsset is not null);
    public IRelayCommand CancelUpdateCommand => _cancelUpdate ??= new RelayCommand(
        () => _updateCancel?.Cancel(), () => _updateCancel is not null);

    private Task CheckUpdateAsync() => RunUpdateAsync(async cancel =>
    {
        _updateRelease = null;
        _updateAsset = null;
        UpdateNotes = "";
        UpdateProgress = 0;
        UpdateStatus = _text["ui.update.checking"];
        var current = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
        var result = await _updateCheck.CheckAsync(_updateRepository, current, cancel);
        if (result.Latest is not { } latest)
        {
            UpdateStatus = _text["ui.update.status." + result.Status];
            return;
        }
        _updateRelease = latest;
        _updateAsset = UpdateDownloadService.Choose(
            latest, PortableMode.Current?.Choice == StorageChoice.Portable);
        UpdateNotes = string.Join(Environment.NewLine + Environment.NewLine,
            result.Newer.Select(r => r.Tag + Environment.NewLine + r.Notes));
        UpdateStatus = string.Format(_text["ui.update.status.Available"], latest.Tag) +
            (_updateAsset is null ? " " + _text["ui.update.nofile"]
                : $" {_updateAsset.Name} ({_updateAsset.Size / 1048576d:0.0} MB)");
    });

    private Task DownloadUpdateAsync()
    {
        if (_updateRelease is not { } release || _updateAsset is not { } asset) return Task.CompletedTask;
        var folder = PickDownloadFolder();
        return folder is null ? Task.CompletedTask : DownloadToAsync(release, asset, folder);
    }

    private Task DownloadToAsync(ReleaseInfo release, ReleaseAsset asset, string folder) =>
        RunUpdateAsync(async cancel =>
        {
            UpdateProgress = 0;
            UpdateStatus = _text["ui.update.downloading"];
            var active = true;
            var progress = new Progress<double>(v => { if (active) UpdateProgress = v * 100; });
            var result = await _updateDownload.DownloadAsync(release, asset, folder, progress, cancel);
            active = false;
            UpdateProgress = result.Status == DownloadStatus.Verified ? 100 : 0;
            UpdateStatus = string.Format(_text["ui.update.download." + result.Status], result.Path);
        });

    private string? PickDownloadFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = _text["ui.update.folder"],
            InitialDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private async Task RunUpdateAsync(Func<CancellationToken, Task> action)
    {
        if (_updateCancel is not null) return;
        using var cancel = new CancellationTokenSource();
        _updateCancel = cancel;
        NotifyUpdate();
        try { await action(cancel.Token); }
        catch (OperationCanceledException)
        {
            UpdateProgress = 0;
            UpdateStatus = _text["ui.audit.cancelled"];
        }
        catch (Exception ex) // a button handler: show the failure instead of ending the app
        {
            UpdateProgress = 0;
            UpdateStatus = _text["ui.gpu.failed"] + " " + ex.Message;
        }
        finally
        {
            _updateCancel = null;
            NotifyUpdate();
        }
    }

    private void NotifyUpdate()
    {
        _checkUpdate?.NotifyCanExecuteChanged();
        _downloadUpdate?.NotifyCanExecuteChanged();
        _cancelUpdate?.NotifyCanExecuteChanged();
    }
}
