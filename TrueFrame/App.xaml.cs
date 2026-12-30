using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TrueFrame.Services;

namespace TrueFrame;

public partial class App : Application
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
    private readonly SessionRuntime _runtime = new();
    public CrashWatchdogService? Watchdog => _runtime.Watchdog;
    public PrivilegeService? Privileges => _runtime.Privileges;

    /// <summary>Backs the "Relaunch as Administrator" button. Call on the UI thread.</summary>
    public RelaunchResult RelaunchAsAdministrator(out string? error)
    {
        var result = RelaunchResult.Failed;
        string? message = null;
        bool lost = false;
        _runtime.HandOver(() => (result = PrivilegeService.RelaunchAsAdministrator(
            SessionRuntime.SuccessorArguments(keepTray: true), out message)) == RelaunchResult.Started,
            () => lost = true);
        error = lost ? "Another TrueFrame instance started. This window will close." : message;
        if (result == RelaunchResult.Started) Shutdown();
        else if (lost) Shutdown(1);
        return result;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopTray();
        _runtime.End();
        base.OnExit(e);
    }

    /// <summary>Sign-out and shutdown can end the process before OnExit runs.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _runtime.End();
        base.OnSessionEnding(e);
    }

    private void HookUnhandledErrors()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            _runtime.Log("Unhandled UI error: " + args.Exception);
            MessageBox.Show(args.Exception.Message, "TrueFrame");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _runtime.Log("Unobserved task error: " + args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            _runtime.Log("Fatal error: " + args.ExceptionObject);
            _runtime.End(); // best effort; the next start also recovers
        };
    }

    /// <summary>Shared by --restore-all and the Restore All Stock button. Returns what failed.</summary>
    private static List<string> RestoreEverything(PrivilegeService privileges, RegistryBackupService backup,
        NvApiService nvidia, ProcessRuleService rules)
    {
        var errors = new List<string>();
        // A damaged snapshot store must not stop the other restore steps.
        try { errors.AddRange(backup.RestoreAll()); }
        catch (Exception ex) { errors.Add("Snapshot restore: " + ex.Message); }
        void Try(string label, Action action)
        {
            try { action(); }
            catch (Exception ex) { errors.Add($"{label}: {ex.Message}"); }
        }
        bool hasNvidia = File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));
        if (privileges.IsElevated)
        {
            Try("Power plan", () => PowerSourceService.RestoreSavedPlan(backup.SystemStoreDirectory));
            if (hasNvidia)
            {
                Try("GPU clocks", nvidia.ResetClocks);
                { Try("NVIDIA driver profile", nvidia.RevertDriverProfile); Try("NVIDIA Force P0", nvidia.RevertForceP0); Try("NVIDIA game driver profiles", nvidia.RevertGameProfiles); Try("NVIDIA driver", nvidia.RevertStrippedDriver); }
            }
        }
        else errors.Add("Skipped (Admin Required): power plan, GPU clocks, NVIDIA driver profile.");
        if (hasNvidia)
        {
            if (privileges.CanWritePerUser) Try("Digital vibrance", nvidia.RestoreVibrance);
            else errors.Add("Skipped digital vibrance: " + PrivilegeService.DifferentUser);
        }
        Try("Moved folders", () => errors.AddRange(new JunctionMoverService(backup.UserStoreDirectory, privileges).RestoreAll()));
        Try("Engine configs", () => errors.AddRange(new EngineConfigService(backup.UserStoreDirectory, privileges).RestoreAll()));
        Try("Shader cache restore", () => errors.AddRange(new PsoCacheService(backup.UserStoreDirectory, privileges).RestoreAll()));
        Try("Background processes", () => errors.AddRange(rules.Restore().Messages));
        return errors;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        HookUnhandledErrors();
        bool restore = e.Args.Contains("--restore-all", StringComparer.OrdinalIgnoreCase);
        bool cli = CliRunner.IsRequested(e.Args);
        if (restore || cli) AttachConsole(-1);
        try
        {
            if (!_runtime.AcquireInstance())
            {
                // Ask the running copy to show itself.
                if (!restore && !cli && SessionRuntime.SignalRunningInstance())
                {
                    Shutdown(0);
                    return;
                }
                throw new InvalidOperationException("TrueFrame is already running.");
            }

            _runtime.Initialize();
            var privileges = _runtime.Privileges;
            var backup = _runtime.Backup;
            var nvidia = _runtime.Nvidia;
            var rules = _runtime.Rules;
            var logDirectory = _runtime.LogDirectory!;
            if (restore)
            {
                var errors = RestoreEverything(privileges, backup, nvidia, rules);
                var report = errors.Count == 0 ? "All tracked changes restored. Reboot to finish."
                    : "Some items could not be restored:\n" + string.Join("\n", errors);
                Console.WriteLine(report);
                // An elevated process does not write into the user-writable store for this.
                _runtime.TryRun("Restore log", () =>
                {
                    Directory.CreateDirectory(logDirectory);
                    var file = Path.Combine(logDirectory, "restore.log");
                    SnapshotPolicy.RejectLinks(logDirectory, file);
                    File.WriteAllText(file, report);
                });
                Shutdown(errors.Count == 0 ? 0 : 1);
                return;
            }

            _runtime.RecoverBisect();
            AntiCheatGuardService.UserDefault =
                new AppSettingsStore(backup.UserStoreDirectory, privileges).Load(out _).AntiCheatSafeMode;
            if (cli)
            {
                Shutdown(await CliRunner.RunAsync(e.Args, backup, privileges));
                return;
            }

            _runtime.RecoverSession();
            _runtime.RecoverDisplayLayout();
            // Checked before anything saves: people who upgrade already have settings and are not asked.
            bool firstRun = !new AppSettingsStore(backup.UserStoreDirectory, privileges).HasSaved;
            var text = UiText.Load(new AppSettingsStore(backup.UserStoreDirectory, privileges).Load(out _).Language);
            _runtime.ListenForSecondLaunch(() => Dispatcher.BeginInvoke(ShowFromTray));
            var tweakList = new ViewModels.TweakListViewModel(() => new TweakEngineService(backup,
                new RestorePointService(), new AntiCheatGuardService(), privileges), privileges, text);
            var gameBoost = new ViewModels.GameBoostViewModel(
                new ProfileStoreService(backup.UserStoreDirectory, privileges), privileges, text);
            gameBoost.ProfilesChanged = _runtime.ReloadProfiles;
            gameBoost.Nvidia = _runtime.Nvidia;
            gameBoost.Exclusions = new ViewModels.DefenderExclusionViewModel(backup, privileges, text,
                key => MessageBox.Show(text[key], "TrueFrame", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) == MessageBoxResult.Yes);
            tweakList.ConfirmBatch = preview =>
                new Views.BatchPreviewWindow(preview) { Owner = MainWindow }.ShowDialog() == true;
            tweakList.RestoreEverything = () =>
            {
                _runtime.LockBoost();
                return Task.Run(() => RestoreEverything(privileges, backup, nvidia, rules));
            };
            var settings = new ViewModels.SettingsViewModel(
                new AppSettingsStore(backup.UserStoreDirectory, privileges), text,
                new StartupService(backup, privileges));
            settings.SetupContextSource = () => new SetupContext(RecommendedPreset.HasBattery(),
                privileges.IsElevated, new AntiCheatGuardService().Detect().Count > 0);
            var knownGoodEngine = new Lazy<TweakEngineService>(() => new TweakEngineService(backup,
                new RestorePointService(), new AntiCheatGuardService(), privileges));
            var knownGoodService = new KnownGoodService(backup.UserStoreDirectory, privileges, backup,
                () => knownGoodEngine.Value.KnownGoodTargets());
            var knownGood = new ViewModels.KnownGoodViewModel(knownGoodService,
                new KnownGoodResetService(knownGoodService, backup,
                    id => knownGoodEngine.Value.Tweaks.FirstOrDefault(t => t.Id == id), new AntiCheatGuardService(), privileges),
                text,
                id => knownGoodEngine.Value.Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak ? text[tweak.NameKey] : id,
                message => MessageBox.Show(message, "TrueFrame", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            var alerts = new ViewModels.AlertsViewModel(settings, new AlertReadingSource(
                () =>
                {
                    using var monitor = new HardwareMonitorService(new AntiCheatGuardService());
                    return GpuHealthService.Evaluate(monitor.Read());
                },
                new RouteHistoryService(backup.UserStoreDirectory).Records,
                () => TimeSpan.FromMilliseconds(Environment.TickCount64),
                AlertReadingSource.FixedDisks, () => DateTime.Now).Read, text);
            var window = new Views.MainWindow(
                new ViewModels.ShellViewModel(privileges, text, RelaunchAsAdministrator,
                    tweakList)
                {
                    Overview = new ViewModels.OverviewViewModel(privileges, new AntiCheatGuardService(), backup, text)
                        { RunningGame = () => _runtime.RunningGame },
                    GameBoost = gameBoost,
                    Settings = settings,
                    Tools = new ViewModels.ToolsViewModel(logDirectory, text, privileges, () =>
                    {
                        RelaunchAsAdministrator(out var error);
                        return error;
                    }),
                    Backups = new ViewModels.BackupsViewModel(backup, privileges, tweakList, text),
                    KnownGood = knownGood,
                    Alerts = alerts,
                    Charts = new ViewModels.ChartsViewModel(() => new ChartDataService(
                        new PresentMonBenchmarkService(backup, privileges).LoadReports,
                        new GpuHealthService(backup.UserStoreDirectory).History,
                        new RouteHistoryService(backup.UserStoreDirectory).Records,
                        backup.UserStoreDirectory).Build(), text),
                    Storage = new ViewModels.StorageViewModel(backup, privileges, tweakList, text),
                    Benchmarks = new ViewModels.BenchmarksViewModel(backup, privileges, tweakList, text),
                    GpuLaptop = new ViewModels.GpuLaptopViewModel(backup, privileges, tweakList, nvidia, text, Watchdog!),
                    NetworkActions = new ViewModels.NetworkActionsViewModel(backup, privileges, tweakList, text),
                    GameQos = new ViewModels.GameQosViewModel(backup, privileges, tweakList, text),
                    DeviceChecks = new ViewModels.DeviceChecksViewModel(backup, text),
                    DeviceFixes = new ViewModels.DeviceFixesViewModel(backup, privileges, tweakList, text),
                    DisplayProfiles = new ViewModels.DisplayProfilesViewModel(_runtime.DisplayLayouts,
                        new DisplayProfileService(backup.UserStoreDirectory, privileges), privileges, text,
                        message => MessageBox.Show(message, "TrueFrame", MessageBoxButton.YesNo,
                            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes),
                    NetworkChecks = new ViewModels.NetworkDiagnosticsViewModel(
                        new WifiService(new NetworkOptimizerService(backup, new AntiCheatGuardService())), text,
                        new RouteHistoryService(backup.UserStoreDirectory), privileges)
                        { RunningGame = () => _runtime.RunningGame },
                });
            var shell = (ViewModels.ShellViewModel)window.DataContext;
            shell.Simple = new ViewModels.SimpleViewModel(shell, _runtime, text);
            // Queued, so Explorer is not left waiting inside the drop while the window is open.
            shell.ProgramDropped = path => Dispatcher.BeginInvoke(() =>
            {
                var chooser = new Views.ProgramDropWindow(new ViewModels.ProgramDropViewModel(path,
                    new ProfileStoreService(backup.UserStoreDirectory, privileges),
                    new FsoService(backup, new AntiCheatGuardService(), new UndoJournalService(
                        backup.SystemStoreDirectory, backup.UserStoreDirectory, privileges)),
                    backup, privileges, shell.TweakList.WriteLock, key => text[key], _runtime.ReloadProfiles))
                { Owner = window };
                chooser.ShowDialog();
                if (chooser.QosChosen) shell.FillQos(path);
            });
            MainWindow = window;
            settings.TourRequested = window.StartTour;
            HookMinimizeToTray(window, settings, text);
            window.Show();
            _ = alerts.CheckCommand.ExecuteAsync(null); // Overview is the first page
            _runtime.StartWatcher();
            HookPaletteAndPanic(window, text);
            if (await _runtime.RecoverOverclockAsync() is { } notice)
                MessageBox.Show(notice, "TrueFrame crash watchdog");
            if (firstRun && privileges.CanWritePerUser)
            {
                settings.ShowSetup();
                if (!settings.Current.TourSeen) window.StartTour();
            }
        }
        catch (Exception ex)
        {
            if (restore || cli) Console.Error.WriteLine(ex.Message);
            else MessageBox.Show(ex.Message, "TrueFrame");
            Shutdown(1);
        }
    }
}
