using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

public sealed record PageItem(string Id, string Group, string Title, string Subtitle, string Glyph)
{
    public override string ToString() => Title;
}

public delegate RelaunchResult Relauncher(out string? error);

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly Relauncher _relaunch;
    private readonly UiText _text;
    private readonly List<PageItem> _items;
    private PageItem _selectedPage;
    private string _statusText = "";

    public ShellViewModel(PrivilegeService privileges, UiText text, Relauncher relaunch,
        TweakListViewModel tweakList)
    {
        TweakList = tweakList;
        _text = text;
        _relaunch = relaunch;
        PageItem Page(string group, string id, string glyph) =>
            new(id, text["ui.group." + group], text[$"ui.page.{id}"], text[$"ui.page.{id}.subtitle"], glyph);
        _items =
        [
            Page("home", "overview", "\uE80F"),
            Page("optimize", "windows", "\uE770"),
            Page("optimize", "game_boost", "\uE7FC"),
            Page("optimize", "gpu_laptop", "\uE950"),
            Page("optimize", "network", "\uE968"),
            Page("optimize", "display_audio", "\uE7F4"),
            Page("optimize", "input_usb", "\uE962"),
            Page("analyze", "benchmarks", "\uE9D9"),
            Page("analyze", "storage", "\uEDA2"),
            Page("system", "backups", "\uE81C"),
            Page("system", "tools", "\uE90F"),
            Page("system", "settings", "\uE713"),
        ];
        _selectedPage = _items[0];
        Pages = new ListCollectionView(_items);
        Pages.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PageItem.Group)));

        IsElevated = privileges.IsElevated;
        UserWarning = privileges.Check(writesMachine: false, writesPerUser: true).Reason ?? "";
        RelaunchCommand = new RelayCommand(Relaunch, () => !IsElevated);
        OpenPageCommand = new RelayCommand<string>(OpenPage);
    }

    public ICollectionView Pages { get; }
    public TweakListViewModel TweakList { get; }
    public required NetworkDiagnosticsViewModel NetworkChecks { get; init; }
    public required NetworkActionsViewModel NetworkActions { get; init; }
    public required GameQosViewModel GameQos { get; init; }
    public required OverviewViewModel Overview { get; init; }
    public bool IsOverviewPage => SelectedPage.Id == "overview";
    private SettingsViewModel _settings = null!;
    public required SettingsViewModel Settings
    {
        get => _settings;
        init
        {
            _settings = value;
            value.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(SettingsViewModel.SimpleMode)) return;
                OnPropertyChanged(nameof(IsSimpleMode));
                OnPropertyChanged(nameof(IsProMode));
            };
        }
    }
    public bool IsSimpleMode => Settings.SimpleMode;
    public bool IsProMode => !Settings.SimpleMode;
    public string SimpleModeText => _text["simple.switch"];
    public IRelayCommand SimpleModeCommand => new RelayCommand(() => Settings.SimpleMode = true);
    private SimpleViewModel? _simple;
    public SimpleViewModel? Simple { get => _simple; set => SetProperty(ref _simple, value); }
    public bool IsSettingsPage => SelectedPage.Id == "settings";
    public required ToolsViewModel Tools { get; init; }
    public bool IsToolsPage => SelectedPage.Id == "tools";
    public required BackupsViewModel Backups { get; init; }
    public bool IsBackupsPage => SelectedPage.Id == "backups";
    public required StorageViewModel Storage { get; init; }
    public bool IsStoragePage => SelectedPage.Id == "storage";
    public required BenchmarksViewModel Benchmarks { get; init; }
    public bool IsBenchmarksPage => SelectedPage.Id == "benchmarks";
    public required GpuLaptopViewModel GpuLaptop { get; init; }
    public bool IsGpuPage => SelectedPage.Id == "gpu_laptop";
    public required GameBoostViewModel GameBoost { get; init; }
    public bool IsGameBoostPage => SelectedPage.Id == "game_boost";
    public bool IsBusy => DisplayProfiles.IsBusy || TweakList.IsBusy || NetworkActions.IsBusy || GameQos.IsBusy || DeviceFixes.IsBusy || GpuLaptop.IsBusy || Benchmarks.IsBusy || Storage.IsBusy || Backups.IsBusy || KnownGood.IsBusy;
    public required KnownGoodViewModel KnownGood { get; init; }
    public required ChartsViewModel Charts { get; init; }
    public required AlertsViewModel Alerts { get; init; }
    public required DeviceChecksViewModel DeviceChecks { get; init; }
    public required DeviceFixesViewModel DeviceFixes { get; init; }
    public required DisplayProfilesViewModel DisplayProfiles { get; init; }
    public bool IsDisplayAudioPage => SelectedPage.Id == "display_audio";
    public bool IsDevicePage => SelectedPage.Id is "input_usb" or "display_audio";
    public bool IsFixPage => IsDevicePage || SelectedPage.Id == "windows";
    public bool IsNetworkPage => SelectedPage.Id == "network";
    public bool IsTweakPage => TweakListViewModel.Handles(SelectedPage.Id);
    public bool IsEmptyPage => !IsOverviewPage && !IsTweakPage && !IsDevicePage && !IsGameBoostPage && !IsGpuPage && !IsBenchmarksPage && !IsStoragePage && !IsBackupsPage && !IsToolsPage && !IsSettingsPage;
    public bool IsElevated { get; }
    public bool CanRelaunch => !IsElevated;
    public string AppTitle => "TrueFrame";
    public string BadgeGlyph => IsElevated ? "\uEA18" : "\uE77B";
    public string BadgeText => _text[IsElevated ? "ui.badge.admin" : "ui.badge.standard"];
    public string RelaunchText => _text["ui.relaunch"];
    public string RelaunchTip => _text["ui.relaunch.tip"];
    public string EmptyPageText => _text["ui.page.empty"];
    public string UserWarning { get; }
    public IRelayCommand RelaunchCommand { get; }
    public IRelayCommand<string> OpenPageCommand { get; }

    public PageItem SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (value is null || !SetProperty(ref _selectedPage, value)) return; // ListBox can push null
            Settings.SimpleMode = false; // opening a page means leaving Simple mode
            OnPropertyChanged(nameof(IsOverviewPage));
            OnPropertyChanged(nameof(IsTweakPage));
            OnPropertyChanged(nameof(IsEmptyPage));
            OnPropertyChanged(nameof(IsNetworkPage));
            OnPropertyChanged(nameof(IsDevicePage));
            OnPropertyChanged(nameof(IsFixPage));
            OnPropertyChanged(nameof(IsGameBoostPage));
            OnPropertyChanged(nameof(IsDisplayAudioPage));
            GameBoost.Show(value.Id);
            OnPropertyChanged(nameof(IsGpuPage));
            GpuLaptop.Show(value.Id);
            OnPropertyChanged(nameof(IsBenchmarksPage));
            Benchmarks.Show(value.Id);
            OnPropertyChanged(nameof(IsStoragePage));
            Storage.Show(value.Id);
            OnPropertyChanged(nameof(IsBackupsPage));
            Backups.Show(value.Id);
            OnPropertyChanged(nameof(IsToolsPage));
            OnPropertyChanged(nameof(IsSettingsPage));
            Settings.Show(value.Id);
            if (IsBackupsPage) KnownGood.Refresh();
            if (IsOverviewPage) Alerts.CheckCommand.Execute(null);
            if (IsSettingsPage) Alerts.Load();
            if (IsBenchmarksPage) Charts.RefreshCommand.Execute(null);
            DeviceChecks.Show(value.Id);
            DeviceFixes.Show(value.Id);
            if (value.Id == "display_audio") DisplayProfiles?.Refresh();
            _ = TweakList.ShowAsync(value.Id); // handles its own errors
            if (IsNetworkPage) NetworkActions.RefreshCommand.Execute(null);
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private void OpenPage(string? index)
    {
        if (int.TryParse(index, out var i) && i >= 0 && i < _items.Count) SelectedPage = _items[i];
    }

    private void Relaunch()
    {
        StatusText = "";
        if (IsBusy) return; // never restart in the middle of a write
        try
        {
            var result = _relaunch(out var error);
            if (result == RelaunchResult.Cancelled) StatusText = _text["ui.relaunch.cancelled"];
            else if (result == RelaunchResult.Failed)
            {
                StatusText = error ?? _text["ui.relaunch.failed"];
                MessageBox.Show(StatusText, AppTitle);
            }
        }
        catch (Exception ex) // stopping or restarting the game watcher can fail
        {
            StatusText = _text["ui.relaunch.failed"] + " " + ex.Message;
        }
    }
}
