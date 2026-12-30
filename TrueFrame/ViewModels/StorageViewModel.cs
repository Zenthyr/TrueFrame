using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed class CacheRow(CachePreview preview)
{
    public string Id => preview.Target.Id;
    public string Text => $"{preview.Target.Name}: {preview.Bytes / 1048576.0:0} MB, {preview.Files} files";
    public string Path => preview.Target.Path;
    public string BlockedReason => preview.BlockedReason ?? "";
    public bool CanSelect => preview.BlockedReason is null && preview.Files > 0;
    public bool Selected { get; set; }
}

/// <summary>Storage page: drive audit, shader cache purge, ReTrim, fixed pagefile and NVMe power options.</summary>
public sealed class StorageViewModel : ObservableObject
{
    private readonly PrivilegeService _privileges;
    private readonly TweakListViewModel _tweakList;
    private readonly StorageAuditService _audit;
    private readonly StorageMaintenanceService _maintenance;
    private readonly StorageTuningService _tuning;
    private readonly GameLibraryService _library;
    private readonly AntiCheatGuardService _guard = new();
    private readonly UiText _text;
    private StorageReport? _report;
    private StorageVolume? _volume;
    private string _status = "", _summary = "", _pagefileMb, _driverNotice = "";
    private bool _busy;

    public StorageViewModel(RegistryBackupService backup, PrivilegeService privileges,
        TweakListViewModel tweakList, UiText text)
    {
        _privileges = privileges;
        _tweakList = tweakList;
        _text = text;
        _audit = new StorageAuditService(privileges);
        _maintenance = new StorageMaintenanceService(privileges, backup);
        _tuning = new StorageTuningService(privileges, backup);
        _library = new GameLibraryService(new ProfileStoreService(backup.UserStoreDirectory, privileges));
        _pagefileMb = StorageTuningService.RecommendedPagefileMb().ToString();

        Mover = new FolderMoverViewModel(new JunctionMoverService(backup.UserStoreDirectory, privileges),
            privileges, text, Confirm);

        AuditCommand = new AsyncRelayCommand(AuditAsync, () => !_busy);
        PreviewCommand = new AsyncRelayCommand(PreviewAsync, () => !_busy);
        PurgeCommand = new AsyncRelayCommand(PurgeAsync, () => !_busy && Caches.Count > 0);
        RetrimCommand = new AsyncRelayCommand(RetrimAsync, () => CanTune && _volume is not null);
        PagefileCommand = new AsyncRelayCommand(PagefileAsync, () => CanTune && _volume is not null);
        NvmeLockCommand = Tune(drives => _tuning.ApplyNvmePowerLock(drives, _guard.SafeMode));
        PermissiveCommand = Tune(drives => _tuning.ApplyNvmePermissiveMode(drives, _guard.SafeMode));
        RevertPagefileCommand = Revert(StorageTuningPlan.PagefileId);
        RevertLockCommand = Revert(StorageTuningPlan.NvmeLockId);
        RevertPermissiveCommand = Revert(StorageTuningPlan.NoppmeId);
    }

    public FolderMoverViewModel Mover { get; }
    public bool IsBusy => _busy;
    public bool CanEdit => !_busy;
    private bool CanWrite => _privileges.CanWriteMachine;
    private bool CanTune => !_busy && CanWrite && _report is not null;
    public string LockReason => CanWrite ? "" : "\U0001F512 " + PrivilegeService.AdminRequired;
    public ObservableCollection<CacheRow> Caches { get; } = new();
    public ObservableCollection<StorageVolume> Volumes { get; } = new();
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string DriverNotice { get => _driverNotice; private set => SetProperty(ref _driverNotice, value); }
    public string PagefileMb { get => _pagefileMb; set => SetProperty(ref _pagefileMb, value); }
    public StorageVolume? Volume
    {
        get => _volume;
        set { if (SetProperty(ref _volume, value)) Notify(); }
    }

    public IAsyncRelayCommand AuditCommand { get; }
    public IAsyncRelayCommand PreviewCommand { get; }
    public IAsyncRelayCommand PurgeCommand { get; }
    public IAsyncRelayCommand RetrimCommand { get; }
    public IAsyncRelayCommand PagefileCommand { get; }
    public IAsyncRelayCommand NvmeLockCommand { get; }
    public IAsyncRelayCommand PermissiveCommand { get; }
    public IAsyncRelayCommand RevertPagefileCommand { get; }
    public IAsyncRelayCommand RevertLockCommand { get; }
    public IAsyncRelayCommand RevertPermissiveCommand { get; }

    public string AuditHeading => _text["ui.storage.audit"];
    public string AuditText => _text["ui.storage.audit.run"];
    public string CacheHeading => _text["ui.storage.cache"];
    public string CacheNote => _text["ui.storage.cache.note"];
    public string PreviewText => _text["ui.storage.preview"];
    public string PurgeText => _text["ui.storage.purge"];
    public string TuneHeading => _text["ui.storage.tune"];
    public string TuneNote => _text["ui.storage.tune.note"];
    public string VolumeText => _text["ui.storage.volume"];
    public string SizeText => _text["ui.storage.size"];
    public string RetrimText => _text["ui.storage.retrim"];
    public string PagefileText => _text["ui.storage.pagefile"];
    public string PagefileTip => _text["ui.storage.pagefile.tip"];
    public string RevertPagefileText => _text["ui.storage.pagefile.revert"];
    public string NvmeLockText => _text["ui.storage.lock"];
    public string NvmeLockTip => _text["ui.storage.lock.tip"];
    public string RevertLockText => _text["ui.storage.lock.revert"];
    public string PermissiveText => _text["ui.storage.permissive"];
    public string PermissiveTip => _text["ui.storage.permissive.tip"];
    public string RevertPermissiveText => _text["ui.storage.permissive.revert"];

    public void Show(string pageId)
    {
        if (pageId != "storage") return;
        try
        {
            DriverNotice = _maintenance.ShouldOfferPurgeAfterDriverChange() ? _text["ui.storage.driverchanged"] : "";
        }
        catch (Exception ex) { DriverNotice = ex.Message; }
    }

    private Task AuditAsync() => RunAsync(false, async () =>
    {
        var report = await Task.Run(async () => await _audit.AuditAsync(_library.Scan().Games));
        _report = report;
        Volumes.Clear();
        foreach (var volume in report.Volumes) Volumes.Add(volume);
        Volume = Volumes.FirstOrDefault();
        var lines = new List<string>();
        lines.AddRange(report.Drives.Select(d => $"Disk {d.Number}: {d.Model} ({d.Bus}, {d.Media}), " +
            $"TRIM {(d.TrimSupported is { } t ? (t ? "yes" : "no") : "unknown")}, write cache {d.WriteCache}" +
            (d.Nvme is { } n ? $", {n.TemperatureC?.ToString() ?? "n/a"} °C, {n.PercentUsed}% used, {n.TerabytesWritten:0.0} TB written" : "")));
        lines.AddRange(report.Volumes.Select(v => $"{v.Root} disk {v.DiskNumber?.ToString() ?? "?"}: " +
            $"{v.FreeBytes / 1073741824.0:0} of {v.TotalBytes / 1073741824.0:0} GB free, BypassIO {v.BypassIo}"));
        lines.AddRange(report.Findings.Select(f => $"{f.Severity}: {f.Message}"));
        lines.AddRange(report.Notes);
        Summary = string.Join(Environment.NewLine, lines);
        return "";
    });

    private Task PreviewAsync() => RunAsync(false, async () =>
    {
        await LoadCachesAsync();
        return "";
    });

    private async Task LoadCachesAsync()
    {
        var previews = await Task.Run(() => _maintenance.Preview());
        Caches.Clear();
        foreach (var preview in previews) Caches.Add(new CacheRow(preview));
    }

    private Task PurgeAsync()
    {
        var ids = Caches.Where(c => c.Selected && c.CanSelect).Select(c => c.Id).ToList();
        if (ids.Count == 0 || !Confirm("ui.storage.purge.confirm"))
        {
            Status = ids.Count == 0 ? _text["ui.storage.select"] : "";
            return Task.CompletedTask;
        }
        return RunAsync(true, async () =>
        {
            var results = await Task.Run(() => _maintenance.PurgeAsync(ids));
            if (results.All(x => x.Error is null) && _maintenance.AcknowledgeDriver()) DriverNotice = "";
            await LoadCachesAsync();
            return string.Join(Environment.NewLine, results.Select(x =>
                $"{x.Id}: {x.FilesDeleted} files, {x.BytesDeleted / 1048576.0:0} MB, {x.Skipped} skipped. {x.Error}"));
        });
    }

    private Task RetrimAsync()
    {
        if (_volume is not { } volume || _report is not { } report) return Task.CompletedTask;
        return RunAsync(true, async () =>
        {
            var result = await Task.Run(() => _maintenance.RetrimAsync(volume, report.Drives));
            return (result.Succeeded ? "" : _text["ui.gpu.failed"] + " ") + result.Output;
        });
    }

    private Task PagefileAsync()
    {
        if (_volume is not { } volume || _report is not { } report) return Task.CompletedTask;
        if (!int.TryParse(PagefileMb.Trim(), out var size))
        {
            Status = _text["ui.tune.badnumber"];
            return Task.CompletedTask;
        }
        if (!Confirm("ui.storage.pagefile.confirm")) return Task.CompletedTask;
        return RunAsync(true, async () =>
            Text(await Task.Run(() => _tuning.ApplyPagefile(volume, report.Drives, size, _guard.SafeMode))));
    }

    private IAsyncRelayCommand Tune(Func<IReadOnlyList<PhysicalDrive>, StorageTuningResult> apply) =>
        new AsyncRelayCommand(() => _report is not { } report ? Task.CompletedTask
            : RunAsync(true, async () => Text(await Task.Run(() => apply(report.Drives)))), () => CanTune);

    // Reverting needs no audit first.
    private IAsyncRelayCommand Revert(string id) =>
        new AsyncRelayCommand(() => RunAsync(true, async () => Text(await Task.Run(() => _tuning.Revert(id)))),
            () => !_busy && CanWrite);

    private string Text(StorageTuningResult result) =>
        (result.Succeeded ? "" : _text["ui.gpu.failed"] + " ") + result.Message;

    private bool Confirm(string key) => MessageBox.Show(_text[key], "TrueFrame", MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task RunAsync(bool writes, Func<Task<string>> action)
    {
        if (_busy || (writes && _tweakList.IsBusy)) return;
        _busy = true;
        Status = _text["ui.bench.working"];
        Notify();
        try
        {
            if (writes) await _tweakList.WriteLock.WaitAsync();
            try { Status = await action(); }
            finally { if (writes) _tweakList.WriteLock.Release(); }
        }
        catch (Exception ex) { Status = _text["ui.gpu.failed"] + " " + ex.Message; }
        finally
        {
            _busy = false;
            Notify();
        }
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(CanEdit));
        foreach (var command in new[]
        {
            AuditCommand, PreviewCommand, PurgeCommand, RetrimCommand, PagefileCommand, NvmeLockCommand,
            PermissiveCommand, RevertPagefileCommand, RevertLockCommand, RevertPermissiveCommand
        })
            command.NotifyCanExecuteChanged();
    }
}
