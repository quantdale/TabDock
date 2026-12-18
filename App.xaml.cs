using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using TabDock.Views;

namespace TabDock;

/// <summary>
/// WPF application entry point and orchestrator.
/// Owns service lifetime, persisted-state load/save, global hotkey,
/// container-window management, and the guaranteed emergency-release path.
/// WinEvent-driven guest lifecycle is delegated to
/// <see cref="GuestLifecycleService"/>; App only wires it in and gates the
/// hooks.
/// </summary>
public partial class App : Application
{
    private LoggingService _log = null!;
    private IconService _icons = null!;
    private WindowShepherdService _shepherd = null!;
    private PersistenceService _persistence = null!;
    private SettingsService _settings = null!;
    private ThemeService _theme = null!;
    private TemplatesService _templates = null!;
    private WorkspaceRestorationService _restoration = null!;
    private WorkspaceRuleEngine _ruleEngine = null!;
    private StartupRegistrationService _startupRegistration = null!;
    internal StartupRegistrationService StartupRegistration => _startupRegistration;
    private GroupManager _groups = null!;
    private WinEventMonitor _events = null!;
    private GuestLifecycleService _guestLifecycle = null!;
    private HotkeyService _hotkey = null!;
    private TrayIconService? _trayIcon;
    private WatchdogHostLauncher? _watchdogLauncher;
    private ProductMutationLease? _singleInstanceLease;
    private StartupFirstPaintTracker? _startupFirstPaintTracker;
    private bool _isStartupRestoringContainers;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private SettingsWindow? _settingsWindow;
    private readonly Dictionary<Guid, ContainerWindow> _containers = new();

    // True after Application_Exit disposes the WinEvent monitor. Guards the
    // deferred Stop() posted by SyncWinEventMonitor from running after disposal.
    private bool _winEventMonitorDisposed;
    private System.Windows.Threading.DispatcherTimer? _winEventRetryTimer;
    private int _winEventRetryAttempts;
    private bool _sessionEndingTeardownStarted;
    private bool _shutdownStatePersisted;
    private int _dispatcherUnhandledGuard;
    private bool _winEventFailureHandled;
    private bool _winEventRetryPausedCapture;

    // Re-entrancy guard for ShowCapturePicker. ShowDialog runs a nested
    // dispatcher loop, which keeps pumping WM_HOTKEY to the HotkeyService sink
    // and clicks to every container's "+" button — so a second picker can open
    // on top of the first while it is still up, each with its own modal loop and
    // its own capture pass over the same window list.
    private bool _pickerOpen;

    public App()
    {
        Program.WpfAppConstructed = true;
        // Create the logger and attach the AppDomain fatal handler before anything
        // else runs (including Application.InitializeComponent / XAML wiring) so an
        // exception during the very earliest startup is still recorded.
        try
        {
            // A02: resolve the effective product storage BEFORE any logging.
            // A refused validation override fails closed here — no fallback
            // log, no production-profile fallback, diagnostic output only.
            ProductStorage storage = ProductStorage.Current;
            // Diagnostic commands must not touch product state, including the
            // normal rotating log. WPF still constructs the Application object,
            // but no windows, hooks, mutex, persistence, or services are started.
            if (storage.IsUsable
                && !DiagnosticCommandLine.IsDiagnosticCommand(Environment.GetCommandLineArgs().Skip(1)))
            {
                _log = new LoggingService();
                _log.Log(BuildIdentity.ToLogLine(BuildIdentity.Current));
                _log.Log("TabDock starting.");
            }
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Fatal: failed to initialize logging or AppDomain handler: {ex}");
        }

        InitializeComponent();
    }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        // Opt-in local diagnostics: capture WPF binding warnings/errors to a
        // file when TABDOCK_TRACE_BINDINGS names one. No-op otherwise.
        BindingTraceDiagnostics.EnableIfRequested();
        try
        {
            if (DiagnosticCommandLine.TryParse(e.Args, out DiagnosticCommandRequest command, out string? commandError))
            {
                // The storage probe must report a refused resolution instead of
                // short-circuiting; every other command exits before any
                // product storage/native recovery work when validation inputs
                // are invalid, without creating a fallback log.
                if (command.Kind != DiagnosticCommandKind.ValidationStorageProbe
                    && !ProductStorage.Current.IsUsable)
                {
                    WriteStorageRefusal();
                    Shutdown(4);
                    return;
                }
                int exitCode = commandError == null
                    ? DiagnosticCommandLine.Run(command)
                    : DiagnosticCommandLine.Run(e.Args);
                Shutdown(exitCode);
                return;
            }

            // A02 fail-closed storage boundary: an invalid validation override
            // never falls back to the production profile and performs no
            // cleanup, restore, rescue or persistence work.
            if (!ProductStorage.Current.IsUsable)
            {
                WriteStorageRefusal();
                Shutdown(4);
                return;
            }

            // The logger and AppDomain handler are initialized in the constructor. If
            // that failed, create a best-effort logger now so the rest of startup can
            // still be diagnosed.
            if (_log == null)
            {
                _log = new LoggingService();
                _log.Log(BuildIdentity.ToLogLine(BuildIdentity.Current));
            }

            // Only one instance may run at a time: sharing state.json and the hidden-
            // window journal between two processes leads to lost updates and double
            // rescue attempts. Exit cleanly if another instance already holds the mutex.
            if (!AcquireSingleInstanceMutex())
            {
                _log.Log("Another TabDock instance is already running. Exiting.");
                Shutdown(0);
                return;
            }
            RuntimeTelemetry.Instance.AutoPersistEnabled = RuntimeTelemetry.Enabled;
            DiagnosticRuntime.IsEnabled = string.Equals(
                Environment.GetEnvironmentVariable("TABDOCK_DIAGNOSTIC_TRACE"),
                "1",
                StringComparison.Ordinal);

            // Run orphan-window rescue immediately after acquiring the
            // single-instance lease — before Settings/Theme/Templates/WPF chrome
            // initialization — so an early startup failure can never strand
            // windows hidden by a prior crashed session.
            WindowShepherdService.RescueOrphanedWindows(_log);

            // Remove orphaned atomic-write temp files on post-paint background
            // priority below rather than blocking first paint; safety-critical
            // single-instance lease, orphan rescue, and state restore remain
            // synchronous before MainWindow.Show().

            _icons = new IconService(_log);
            _shepherd = new WindowShepherdService(_log);
            _watchdogLauncher = new WatchdogHostLauncher(_log);
            _persistence = new PersistenceService(_log);
            _settings = new SettingsService(_log);
            _settings.Load();
            MotionProfile.SetUserReduceMotionMode(_settings.Current.Appearance.ReduceMotionOverride);
            _theme = new ThemeService(_log);
            _theme.ApplyThemeMode(_settings.Current.Appearance.ThemeMode);
            _templates = new TemplatesService(_log);
            _templates.Load();
            _groups = new GroupManager(_shepherd, _persistence, _log);
            _restoration = new WorkspaceRestorationService(_groups, _icons, _log);
            _ruleEngine = new WorkspaceRuleEngine(_groups, _log);
            _ruleEngine.SuggestionRaised += OnRuleSuggestionRaised;
            _ruleEngine.AutoGroupRequested += OnRuleAutoGroupRequested;
            _ruleEngine.Configure(_settings.Current.Intelligence.EnableAutoGroupRules, _templates.GetRules());
            _templates.TemplatesChanged += (_, _) => _ruleEngine.Configure(_settings.Current.Intelligence.EnableAutoGroupRules, _templates.GetRules());
            _startupRegistration = new StartupRegistrationService(_log);
            _events = new WinEventMonitor(_groups.GetCapturedWindow, _log);
            _hotkey = new HotkeyService(_log);
            _hotkey.ApplyBindings(_settings.Current.Shortcuts);
            _settings.SettingsChanged += (_, updated) => ApplyUpdatedSettings(updated);
            DiagnosticRuntime.HotkeySummaryProvider = () => _hotkey.FormatDiagnosticSummary();
            DiagnosticRuntime.LogicalSnapshotProvider = () => Dispatcher.CheckAccess()
                ? System.Threading.Tasks.Task.FromResult(CaptureLogicalSnapshots())
                : Dispatcher.InvokeAsync(CaptureLogicalSnapshots).Task;

            // One authority for TabDock-originated guest hides: every native
// SW_HIDE the shepherd issues registers an expected-hide operation,
// and the lifecycle service consumes it before classifying a queued
// EVENT_OBJECT_HIDE as guest-initiated.
var hideProvenance = new GuestHideProvenance();
_shepherd.HideProvenance = hideProvenance;

// All WinEvent-driven guest lifecycle policy (destroy/hide teardown,
            // minimize restore, move/size re-glue, foreground pairing, title
            // refresh) lives behind GuestLifecycleService.Attach; App only wires
            // the module in and gates the hooks.
            _guestLifecycle = new GuestLifecycleService(_groups, _containers, _log, hideProvenance);
            _guestLifecycle.Attach(_events);
            // The hooks observe the whole desktop, so they only earn their cost
            // while something is actually captured (PERF25-03).
            _groups.MonitoringNeededChanged += (_, _) => SyncWinEventMonitor();
            _groups.RestoreState();

            _mainViewModel = new MainViewModel(_groups, _templates);
            _mainViewModel.NewGroupRequested += OnNewGroupRequested;
            _mainViewModel.CaptureRequested += OnCaptureRequested;
            _mainViewModel.EmergencyReleaseAllRequested += OnEmergencyReleaseAllRequested;
            _mainViewModel.ExitRequested += OnExitRequested;
            _mainViewModel.OpenSettingsRequested += OnOpenSettingsRequested;
            _mainViewModel.OpenGroupRequested += OnLauncherOpenGroupRequested;
            _mainViewModel.RestoreGroupRequested += OnRestoreGroupRequested;
            _mainViewModel.RestoreTemplateRequested += OnRestoreTemplateRequested;
            _mainViewModel.DeleteGroupRequested += OnDashboardDeleteGroupRequested;
            _mainViewModel.RuleSuggestionAccepted += OnRuleSuggestionAccepted;
            _mainViewModel.RuleSuggestionDismissed += OnRuleSuggestionDismissed;

            _mainWindow = new MainWindow(_mainViewModel);
            _mainWindow.Closing += OnMainWindowClosing;
            // Null the reference on close: the app can outlive the launcher
            // (ShutdownMode=OnLastWindowClose with containers open), and using a
            // closed Window as a picker Owner throws InvalidOperationException.
            _mainWindow.Closed += (_, _) =>
            {
                _log.Log("MainWindow closed.");
                _mainWindow = null;
            };
            _mainWindow.Activated += (_, _) => RefreshLauncherRecoveryAttention();
            InitializeSystemTrayIfApplicable();
            StartupOptions startupOptions = StartupOptions.Parse(e.Args);
            PendingRecoveryAttention initialRecoveryAttention = startupOptions.StartMinimizedToTray
                ? PendingRecoveryService.GetLauncherAttention()
                : default;
            bool hasStorageWarning = !_log.IsFileBacked
                || !_persistence.IsStorageAvailable
                || !_shepherd.RecoveryJournalStorageAvailable;
            bool startQuietlyInTray = startupOptions.StartMinimizedToTray
                && _trayIcon is { IsActive: true }
                && !initialRecoveryAttention.HasAttention
                && !hasStorageWarning;

            _startupFirstPaintTracker = new StartupFirstPaintTracker(
                RuntimeTelemetry.Instance,
                message => _log.Log(message),
                () => RuntimeTelemetry.Instance.PersistSnapshotInBackground());
            if (!startQuietlyInTray)
                _startupFirstPaintTracker.ObserveWindow(_mainWindow);
            _hotkey.HotkeyPressed += (_, _) => OnCaptureRequested(this, EventArgs.Empty);
            _hotkey.DockActiveWindowHotkeyPressed += (_, _) => OnDockActiveWindowRequested();
            _hotkey.QuickSwitcherHotkeyPressed += (_, _) => OnGlobalQuickSwitcherRequested();
            _hotkey.EmergencyReleaseHotkeyPressed += (_, _) => OnEmergencyReleaseAllRequested(this, EventArgs.Empty);
            _hotkey.DiagnosticHotkeyPressed += (_, _) => ExportDiagnosticsFromHotkey();
            _hotkey.TabNavigationHotkeyPressed += OnTabNavigationHotkeyPressed;
            _hotkey.SplitRatioHotkeyPressed += OnSplitRatioHotkeyPressed;

            if (startQuietlyInTray)
            {
                _log.Log("STARTUP[tray] Launched quietly into the system tray (--tray/--minimized); workspace groups remain ready on demand.");
            }
            else
            {
                _mainWindow.Show();
                ShowStorageCapabilityWarningIfNeeded();

                // Open containers for groups restored from persistence. Live HWNDs are not
                // restored across reboots, so these groups start empty; the container is kept
                // open so the user can re-populate it.
                _isStartupRestoringContainers = true;
                try
                {
                    foreach (var group in _groups.Groups.ToList())
                    {
                        try
                        {
                            OpenContainer(group);
                        }
                        catch (Exception ex)
                        {
                            // A container that fails to open must not abort startup: the group
                            // is re-saved on exit, so an unguarded throw here locks the app into
                            // crashing at every launch until state.json is deleted by hand.
                            _log.LogException($"OpenContainer for restored group {group.Id}", ex);
                        }
                    }
                }
                finally
                {
                    _isStartupRestoringContainers = false;
                }

                ReconcileRestoredContainerZOrder();
            }

            SyncWinEventMonitor();
            _startupFirstPaintTracker.MarkStartupComplete();
            _log.Log("TabDock startup complete.");

            // Defer non-critical post-paint startup tasks so first paint and
            // launcher responsiveness are never blocked on disk cleanup, monitor
            // enumeration, read-only recovery banner refresh, or hotkey registration.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                if (ContainerWindow.IsAppShuttingDown || Dispatcher.HasShutdownStarted)
                    return;
                try
                {
                    CleanupStaleTempFiles();
                }
                catch (Exception ex)
                {
                    _log.LogException("Deferred CleanupStaleTempFiles", ex);
                }

                try
                {
                    _log.Log($"ENV[startup] {EnvironmentFingerprint.Platform} | {EnvironmentFingerprint.DescribeMonitors()}");
                }
                catch (Exception ex)
                {
                    _log.LogException("ENV[startup]", ex);
                }

                try
                {
                    if (_mainWindow != null)
                    {
                        IntPtr launcherHwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle;
                        if (launcherHwnd != IntPtr.Zero)
                            _log.Log($"ENV[launcher] {EnvironmentFingerprint.DescribeWindowMonitor(launcherHwnd)}");
                    }
                }
                catch (Exception ex)
                {
                    _log.LogException("ENV[launcher]", ex);
                }

                try
                {
                    RefreshLauncherRecoveryAttention();
                }
                catch (Exception ex)
                {
                    _log.LogException("Deferred RefreshLauncherRecoveryAttention", ex);
                }

                try
                {
                    _hotkey.Register();
                    _mainViewModel?.UpdateHotkeyBindings(_hotkey.BindingResults);
                }
                catch (Exception ex)
                {
                    _log.LogException("Deferred HotkeyService.Register", ex);
                }
            }));
        }
        catch (Exception ex)
        {
            ContainerWindow.IsAppShuttingDown = true;
            _log?.LogException("FATAL Application_Startup", ex);
            FlushJournalGuarded("startup failure");
            try
            {
                _groups?.EmergencyReleaseAll();
            }
            catch (Exception releaseEx)
            {
                _log?.LogException("Emergency release during startup failure", releaseEx);
            }
            Shutdown(1);
        }
    }

    private LogicalSnapshotCapture CaptureLogicalSnapshots()
    {
        Dispatcher.VerifyAccess();
        return LogicalSnapshotCapture.Collect(_containers.Values.ToArray()
            .Select<ContainerWindow, Func<LogicalPresentationSnapshot>>(container => container.CreateDiagnosticSnapshot));
    }

    private async void ExportDiagnosticsFromHotkey()
    {
        try
        {
            WinEventMetrics metrics = _events.Metrics;
            _log.Log($"WINEVENT[metrics] callbacks={metrics.CallbacksReceived} rejected={metrics.IrrelevantRejected} membership={metrics.MembershipProbes} dispatch={metrics.DispatchMembershipProbes} posts={metrics.Posts} stale={metrics.StaleDispatches} lifecycle={metrics.LifecycleCallbacks}");
            LogicalSnapshotCapture capture = CaptureLogicalSnapshots();
            string output = await DiagnosticReportService.ExportToDesktopAsync(capture).ConfigureAwait(false);
            DiagnosticRuntime.Record("support.export", action: "zip", result: "success",
                data: new Dictionary<string, string>
                {
                    ["path"] = DiagnosticEnvironmentService.RedactPath(output),
                    ["trigger"] = "Ctrl+Alt+Shift+D",
                });
            _log.Log($"DIAGNOSTICS[export] path={DiagnosticEnvironmentService.RedactPath(output)}");
        }
        catch (Exception ex)
        {
            DiagnosticRuntime.Record("support.export", action: "zip", result: "failed",
                data: new Dictionary<string, string> { ["error"] = ex.GetType().Name });
            _log.LogException("Diagnostic bundle export", ex);
        }
    }

    private void ShowStorageCapabilityWarningIfNeeded()
    {
        var warnings = new List<string>();
        if (!_log.IsFileBacked)
            warnings.Add("diagnostic logs are memory-only");
        if (!_persistence.IsStorageAvailable)
            warnings.Add("layout persistence is disabled");
        if (!_shepherd.RecoveryJournalStorageAvailable)
        {
            _groups.SetCaptureAllowed(false, "durable crash-recovery journal storage is unavailable.");
            warnings.Add("guest capture is disabled because crash-recovery journaling is unavailable");
        }

        if (warnings.Count == 0)
            return;

        string message = "TabDock started with limited storage capabilities:\n\n- "
            + string.Join("\n- ", warnings)
            + "\n\nResolve the AppData/storage problem and restart TabDock before capturing windows.";
        _log.Log("STARTUP[storage-warning] " + string.Join("; ", warnings));
        try
        {
            if (_mainWindow is { IsVisible: true })
                MessageBox.Show(_mainWindow, message, "TabDock storage warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show(message, "TabDock storage warning", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            _log.LogException("STARTUP[storage-warning-dialog]", ex);
        }
    }

    /// <summary>
    /// One-shot startup z-order reconciliation for restored groups.
    ///
    /// On the startup-restore path each restored container is shown with
    /// Window.Show() followed by a launcher Hide() and is never given an explicit
    /// activation or z-order claim (OpenContainer). Whether the container lands
    /// above or below an overlapping pre-existing desktop window then depends
    /// entirely on the OS foreground grant at the moment of Show(): when that
    /// grant is missing, the container is silently buried behind the existing
    /// window. Nothing repairs it — the WinEvent pairing pipeline is not installed
    /// at this point (restored groups are empty, so IsMonitoringNeeded is false),
    /// and every container z-order memory (LayoutShepherdActiveWindow, the
    /// WM_ACTIVATE reassert, PairZOrderBehindGuest) requires a live guest, which an
    /// empty restored container has none of. The burial would persist for the whole
    /// session.
    ///
    /// This raises each restored container to the top of the normal z-order band
    /// exactly once, through the existing z-order authority primitive
    /// (WindowShepherdService.RaiseContainerForChrome, HWND_TOP + SWP_NOACTIVATE).
    /// It is a z-order-only repair: SWP_NOACTIVATE means it issues no foreground
    /// call, so it cannot steal focus and a later user activation of another app
    /// is never fought (nothing persists, no loop). Note that this DOES change
    /// visible z-order (the restored surface is raised in the normal band): TabDock
    /// has no supported background/silent/auto-start launch mode, so no such mode
    /// exists whose non-intrusiveness this needs to preserve. It is bounded — one
    /// write per restored container, once at startup.
    ///
    /// Containers are raised in restore order so the last-restored group (the one
    /// natural Show() ordering leaves on top) stays topmost among TabDock's own
    /// containers, matching pre-existing behavior. No guest HWND, style, owner, or
    /// placement is touched, and the container-behind-guest pairing invariant is
    /// unaffected (it is vacuous at startup and re-established by PositionAndShow
    /// when the first guest is captured).
    /// </summary>
    private void ReconcileRestoredContainerZOrder()
    {
        int raised = 0;
        foreach (var group in _groups.Groups.ToList())
        {
            if (!_containers.TryGetValue(group.Id, out ContainerWindow? container))
                continue;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(container).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _shepherd.RaiseContainerForChrome(hwnd);
                raised++;
            }
        }
        _log.Log($"STARTUP[reconcile] raised {raised} restored container(s) to the top of the normal z-order band (no activation)");
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        ContainerWindow.IsAppShuttingDown = true;
        _log?.Log("Application exiting; releasing all captured windows and saving state.");
        try
        {
            if (!_shutdownStatePersisted)
            {
                _groups?.EmergencyReleaseAll();
                _groups?.SaveState();
                _shutdownStatePersisted = true;
            }
        }
        catch (Exception ex)
        {
            _log?.LogException("Application_Exit", ex);
        }
        finally
        {
            FlushJournalGuarded("application exit");
            StopWinEventMonitorRetry();
            if (_ruleEngine != null)
            {
                _ruleEngine.SuggestionRaised -= OnRuleSuggestionRaised;
                _ruleEngine.AutoGroupRequested -= OnRuleAutoGroupRequested;
                _ruleEngine.Dispose();
            }
            _events?.Dispose();
            _winEventMonitorDisposed = true;
            _hotkey?.Dispose();
            _trayIcon?.Dispose();
            _trayIcon = null;
            _theme?.Dispose();
            _startupFirstPaintTracker?.DetachAll();
            bool ownsLease = _singleInstanceLease != null;
            RuntimeTelemetry.Instance.AutoPersistEnabled = false;
            if (ownsLease)
                RuntimeTelemetry.Instance.PersistSnapshot();
            _singleInstanceLease?.Dispose();
            DiagnosticRuntime.LogicalSnapshotProvider = null;
            _log?.Dispose();
        }
    }


    private void ApplyUpdatedSettings(UserSettings updated)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ApplyUpdatedSettings(updated)));
            return;
        }

        _hotkey.ApplyBindings(updated.Shortcuts);
        _mainViewModel?.UpdateHotkeyBindings(_hotkey.BindingResults);
        _ruleEngine?.Configure(updated.Intelligence.EnableAutoGroupRules, _templates.GetRules());
        MotionProfile.SetUserReduceMotionMode(updated.Appearance.ReduceMotionOverride);
        _theme?.ApplyThemeMode(updated.Appearance.ThemeMode);
        foreach (ContainerWindow container in _containers.Values.ToArray())
            container.ApplyDensity(updated.Appearance.DensityMode);
    }

    private void OnOpenSettingsRequested(object? sender, EventArgs e)
    {
        ShowSettingsWindow(sender as Window);
    }

    private void ShowSettingsWindow(Window? owner)
    {
        if (_settingsWindow != null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Show();
            _settingsWindow.Activate();
            return;
        }

        var vm = new SettingsViewModel(
            _settings,
            _hotkey,
            _startupRegistration,
            exportDiagnosticsAsync: async () =>
            {
                LogicalSnapshotCapture capture = CaptureLogicalSnapshots();
                string output = await DiagnosticReportService.ExportToDesktopAsync(capture).ConfigureAwait(false);
                _log.Log($"DIAGNOSTICS[export] path={DiagnosticEnvironmentService.RedactPath(output)}");
                return output;
            },
            openLogsAction: OpenLogsDirectory);

        var window = new SettingsWindow(vm);
        Window? liveOwner = owner is { IsLoaded: true, IsVisible: true }
            ? owner
            : (_mainWindow is { IsLoaded: true, IsVisible: true } ? _mainWindow : null);
        if (liveOwner != null)
            window.Owner = liveOwner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;
        window.Show();
        window.Activate();
    }

    private void OpenLogsDirectory()
    {
        string logDir = Path.Combine(ProductStorage.Current.EffectiveDirectory, "logs");
        Directory.CreateDirectory(logDir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = logDir,
            UseShellExecute = true,
        });
    }

    private void ShowDashboard()
    {
        if (_mainViewModel == null)
            return;

        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow(_mainViewModel);
            _mainWindow.Closed += (_, _) =>
            {
                _log.Log("MainWindow closed.");
                _mainWindow = null;
            };
            _mainWindow.Activated += (_, _) => RefreshLauncherRecoveryAttention();
        }

        RefreshLauncherRecoveryAttention();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    private void OnContainerDashboardRequested(object? sender, EventArgs e) => ShowDashboard();

    private void OnContainerSaveAsTemplateRequested(object? sender, Group group)
    {
        WorkspaceTemplate? saved = _templates.SaveFromGroup(group);
        if (saved != null)
            _log.Log($"Saved workspace '{group.Name}' as template '{saved.Name}' ({saved.Slots.Count} slots).");
    }

    private void OnContainerRestoreWorkspaceRequested(object? sender, Group group)
        => OpenRestoreSheetForGroup(group);

    private void OnRestoreGroupRequested(object? sender, Group group)
        => OpenRestoreSheetForGroup(group);

    private void OnDashboardDeleteGroupRequested(object? sender, Group group)
    {
        TryDeleteDashboardGroup(
            group,
            tryCloseOpenContainer: g =>
            {
                if (_containers.TryGetValue(g.Id, out ContainerWindow? container))
                {
                    container.Close();
                    return true;
                }
                return false;
            },
            isContainerStillOpen: g => _containers.ContainsKey(g.Id),
            isGroupPresent: g => _groups.Groups.Contains(g),
            closeGroup: g => _groups.CloseGroup(g));
    }

    internal static bool TryDeleteDashboardGroup(
        Group group,
        Func<Group, bool> tryCloseOpenContainer,
        Func<Group, bool> isContainerStillOpen,
        Func<Group, bool> isGroupPresent,
        Action<Group> closeGroup)
    {
        if (group == null)
            return false;

        if (tryCloseOpenContainer(group) && isContainerStillOpen(group))
            return false;

        if (isGroupPresent(group))
            closeGroup(group);
        return true;
    }

    internal static (bool Success, string? Error) ApplyRestoredSlotMetadata(
        GroupManager groups,
        Group group,
        WorkspaceTemplateSlot slot,
        IntPtr hwnd)
    {
        if (groups == null || group == null || slot == null || hwnd == IntPtr.Zero)
            return (false, "Invalid restore metadata target.");

        CapturedWindow? member = group.Members.FirstOrDefault(m => m.Hwnd == hwnd);
        if (member == null)
            return (false, "Captured member not found in workspace after attach.");

        bool metadataMutated = false;
        if (!string.IsNullOrWhiteSpace(slot.SlotId)
            && !string.Equals(member.TemplateSlotId, slot.SlotId, StringComparison.Ordinal))
        {
            member.TemplateSlotId = slot.SlotId;
            metadataMutated = true;
        }

        if (!string.IsNullOrWhiteSpace(slot.CustomLabel))
        {
            string trimmedLabel = slot.CustomLabel.Trim();
            if (!string.Equals(member.CustomLabel, trimmedLabel, StringComparison.Ordinal)
                && !groups.SetTabCustomLabel(group, member, trimmedLabel))
            {
                return (false, "Could not apply saved tab label after attach.");
            }
        }

        if (slot.IsPinned && !member.IsPinned)
        {
            if (!groups.SetTabPinned(group, member, true))
                return (false, "Could not apply saved pin state after attach.");
        }
        else if (metadataMutated)
        {
            groups.RequestSave();
        }

        return (true, null);
    }

    private void OnRestoreTemplateRequested(object? sender, WorkspaceTemplate template)
    {
        if (template == null)
            return;

        Group group = _groups.CreateGroup(template.Name, template.AccentColor);
        group.TemplateId = template.Id;
        ContainerWindow container = OpenContainer(group);
        container.Activate();

        var restoreVm = new WorkspaceRestoreViewModel(
            template.Name,
            template.Slots,
            _restoration,
            () => _settings.Current.Intelligence.AllowTemplateAppLaunch,
            (slot, target) =>
            {
                string? err = container.CaptureWindow(target);
                if (err != null)
                    return (false, err);
                return ApplyRestoredSlotMetadata(_groups, group, slot, target.Hwnd);
            });
        container.OpenRestorePanel(restoreVm);
    }

    private void OpenRestoreSheetForGroup(Group group)
    {
        if (group == null)
            return;

        ContainerWindow container = OpenContainer(group);
        container.Activate();

        IReadOnlyList<WorkspaceTemplateSlot> slots = group.PersistedTabs
            .Select(WorkspaceTemplateSlot.FromPersistedTab)
            .ToList();
        if (slots.Count == 0 && group.TemplateId.HasValue)
        {
            WorkspaceTemplate? template = _templates.GetTemplate(group.TemplateId.Value);
            if (template != null)
                slots = template.Slots;
        }

        var restoreVm = new WorkspaceRestoreViewModel(
            group.Name,
            slots,
            _restoration,
            () => _settings.Current.Intelligence.AllowTemplateAppLaunch,
            (slot, target) =>
            {
                string? err = container.CaptureWindow(target);
                if (err != null)
                    return (false, err);
                return ApplyRestoredSlotMetadata(_groups, group, slot, target.Hwnd);
            });
        container.OpenRestorePanel(restoreVm);
    }

    private void OnNewGroupRequested(object? sender, EventArgs e)
    {
        CreateAndOpenGroup(sender as Window);
    }

    private void OnContainerNewGroupRequested(object? sender, EventArgs e)
    {
        CreateAndOpenGroup(sender as Window);
    }

    private void CreateAndOpenGroup(Window? owner)
    {
        var group = _groups.CreateGroup();
        ContainerWindow? window = null;
        try
        {
            window = OpenContainer(group);
            window.Activate();
        }
        catch (Exception ex)
        {
            // The group must not outlive a container that failed to open: it would
            // be saved on exit and re-opened at startup, turning a one-time failure
            // into a crash on every subsequent launch.
            _groups.RemoveGroup(group);
            if (window != null)
            {
                try
                {
                    window.Close();
                }
                catch (Exception closeEx)
                {
                    _log.LogException($"CreateAndOpenGroup cleanup failed for group {group.Id}", closeEx);
                }
            }
            if (_containers.TryGetValue(group.Id, out ContainerWindow? registered)
                && ReferenceEquals(registered, window))
            {
                registered.GroupSelectedRequested -= OnContainerGroupSelectedRequested;
                registered.NewGroupRequested -= OnContainerNewGroupRequested;
                registered.DashboardRequested -= OnContainerDashboardRequested;
                registered.SettingsRequested -= OnOpenSettingsRequested;
                registered.SaveAsTemplateRequested -= OnContainerSaveAsTemplateRequested;
                registered.RestoreWorkspaceRequested -= OnContainerRestoreWorkspaceRequested;
                registered.TabTransferRequested -= OnContainerTabTransferRequested;
                registered.TabActivationRequested -= OnContainerTabActivationRequested;
                _containers.Remove(group.Id);
            }
            _log.LogException("OpenContainer for new group", ex);
            ShowOwnedMessageBox(owner ?? _mainWindow, "Could not open the container for the new group.", "TabDock", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnContainerGroupSelectedRequested(object? sender, ContainerWindow.GroupSelectionEventArgs e)
    {
        try
        {
            OpenContainer(e.Group).Activate();
        }
        catch (Exception ex)
        {
            _log.LogException($"OpenContainer for selected group {e.Group.Id}", ex);
        }
    }

    private void OnContainerTabTransferRequested(object? sender, ContainerWindow.TabTransferRequestedEventArgs e)
    {
        Group targetGroup = e.TargetGroup ?? _groups.CreateGroup();
        bool createdGroup = e.TargetGroup == null;
        bool hadExistingContainer = _containers.ContainsKey(targetGroup.Id);
        ContainerWindow? targetContainer = null;

        try
        {
            targetContainer = OpenContainer(targetGroup);
            ContainerWindow? sourceContainer = sender as ContainerWindow;

            TabTransferOutcome outcome = _groups.TransferTab(
                e.SourceGroup,
                targetGroup,
                e.Member,
                targetIndex: null,
                prepareSourceSplitExit: sourceContainer != null ? sourceContainer.PrepareMemberForTransfer : null,
                isVisibleInSource: sourceContainer != null ? sourceContainer.IsMemberVisibleInPresentation : null,
                activateInTarget: (_, transferred) => targetContainer.ActivateTransferredTab(transferred),
                prepareTargetPresentation: (_, transferred) => targetContainer.PrepareTargetForTransferredTab(transferred),
                restoreSourcePresentation: sourceContainer != null ? sourceContainer.RestoreSourcePresentationAfterFailedTransfer : null,
                rollbackTargetPresentation: targetContainer.RollbackFailedTransferPresentation);

            if (outcome != TabTransferOutcome.Succeeded)
            {
                _log.Log($"Tab transfer from {e.SourceGroup.Id} to {targetGroup.Id} did not succeed: {outcome}");
                if (createdGroup && targetGroup.Members.Count == 0)
                {
                    if (!hadExistingContainer)
                        targetContainer.Close();
                    _groups.RemoveGroup(targetGroup);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogException($"OnContainerTabTransferRequested failed for {e.Member.Hwnd.ToInt64():X}", ex);
            if (createdGroup && targetGroup.Members.Count == 0)
            {
                try { targetContainer?.Close(); } catch { }
                _groups.RemoveGroup(targetGroup);
            }
        }
    }

    private void OnContainerTabActivationRequested(object? sender, ContainerWindow.TabActivationRequestedEventArgs e)
    {
        try
        {
            ContainerWindow targetContainer = OpenContainer(e.TargetGroup);
            targetContainer.ActivateMemberFromExternal(e.TargetMember);
        }
        catch (Exception ex)
        {
            _log.LogException($"OnContainerTabActivationRequested failed for group {e.TargetGroup.Id}", ex);
        }
    }

    private void OnCaptureRequested(object? sender, EventArgs e)
    {
        if (!_groups.CaptureAllowed)
        {
            _log.Log($"Capture request ignored because admission is blocked: {_groups.CaptureAdmissionReason}");
            return;
        }
        ShowCapturePicker(preselectedGroup: null);
    }

    /// <summary>
    /// Refreshes the launcher-only recovery projection whenever the launcher is
    /// about to become visible. Discovery is deliberately read-only and skips
    /// temporary-fragment cleanup, so this cannot claim or mutate recovery work.
    /// </summary>
    private void RefreshLauncherRecoveryAttention()
    {
        _mainViewModel?.SetPendingRecoveryAttention(PendingRecoveryService.GetLauncherAttention());
    }

    /// <summary>
    /// Handles the focus-independent tab shortcuts after proving that the
    /// foreground window is a current TabDock guest or one of its containers.
    /// The hotkey sink is intentionally not a desktop-wide application switcher:
    /// an unrelated foreground application produces a strict no-op.
    /// </summary>
    private void OnTabNavigationHotkeyPressed(object? sender, HotkeyNavigationEventArgs e)
    {
        if (_pickerOpen)
            return;
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (!GlobalTabNavigationPolicy.TryResolve(
                foreground,
                _groups.GetCapturedWindow,
                ResolveCapturedGuestGroup,
                ResolveContainerGroup,
                _groups.IsCurrentCapturedWindow,
                out GlobalTabNavigationTarget target))
        {
            _log.Log($"Global tab navigation ignored: foreground 0x{foreground.ToInt64():X} is not a current TabDock context.");
            return;
        }

        if (!_containers.TryGetValue(target.GroupId, out ContainerWindow? container)
            || !container.CanReceiveGlobalTabNavigation)
        {
            _log.Log($"Global tab navigation ignored: group {target.GroupId} has no eligible live container.");
            return;
        }

        if (!container.NavigateTabs(e.Backward))
            _log.Log($"Global tab navigation ignored: group {target.GroupId} is not navigable.");
    }

    private void OnSplitRatioHotkeyPressed(object? sender, HotkeySplitRatioEventArgs e)
    {
        if (_pickerOpen)
            return;
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (!GlobalTabNavigationPolicy.TryResolve(
                foreground,
                _groups.GetCapturedWindow,
                ResolveCapturedGuestGroup,
                ResolveContainerGroup,
                _groups.IsCurrentCapturedWindow,
                out GlobalTabNavigationTarget target))
        {
            return;
        }

        if (!_containers.TryGetValue(target.GroupId, out ContainerWindow? container)
            || !container.CanReceiveGlobalTabNavigation)
        {
            return;
        }

        container.NudgeSplitRatioFromHotkey(e.Delta);
    }

    private void OnRuleSuggestionRaised(object? sender, (WorkspaceRule Rule, WindowCaptureTarget Target) args)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnRuleSuggestionRaised(sender, args)));
            return;
        }

        if (!_groups.CaptureAllowed || _mainViewModel == null)
            return;

        string targetName = ResolveRuleTargetDisplayName(args.Rule);
        _mainViewModel.ShowRuleSuggestion(args.Rule, args.Target, targetName);
    }

    private void OnRuleAutoGroupRequested(object? sender, (WorkspaceRule Rule, WindowCaptureTarget Target) args)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnRuleAutoGroupRequested(sender, args)));
            return;
        }

        CaptureTargetForRule(args.Rule, args.Target, "auto-group");
    }

    private void OnRuleSuggestionAccepted(object? sender, (WorkspaceRule Rule, WindowCaptureTarget Target) args)
    {
        CaptureTargetForRule(args.Rule, args.Target, "suggestion-accepted");
    }

    private void OnRuleSuggestionDismissed(object? sender, (WorkspaceRule Rule, WindowCaptureTarget Target) args)
    {
        _ruleEngine?.RecordManualDetachOrClose(args.Target.Hwnd, args.Target.ProcessId, args.Target.ExePath);
        _ruleEngine?.RecordManualDetachOrClose(args.Target.ExePath, args.Target.ClassName);
    }

    private void OnMemberManuallyDetachedOrClosed(object? sender, CapturedWindow member)
    {
        if (member == null || _ruleEngine == null)
            return;
        _ruleEngine.RecordManualDetachOrClose(member.Hwnd, member.ProcessId, member.ExePath);
        _ruleEngine.RecordManualDetachOrClose(member.ExePath, member.OriginalClassName);
    }

    private string ResolveRuleTargetDisplayName(WorkspaceRule rule)
    {
        if (rule.TargetGroupId.HasValue)
        {
            Group? existing = _groups.Groups.FirstOrDefault(g => g.Id == rule.TargetGroupId.Value);
            if (existing != null)
                return existing.Name;
        }
        if (rule.TargetTemplateId.HasValue)
        {
            WorkspaceTemplate? template = _templates.GetTemplate(rule.TargetTemplateId.Value);
            if (template != null)
                return template.Name;
        }
        return string.IsNullOrWhiteSpace(rule.Name) ? "Workspace" : rule.Name.Trim();
    }

    private void CaptureTargetForRule(WorkspaceRule rule, WindowCaptureTarget target, string source)
    {
        if (!_groups.CaptureAllowed || _pickerOpen || _containers.Values.Any(c => c.IsClosePromptOpen))
        {
            _log.Log($"RULES[{source}] skipped capture for 0x{target.Hwnd.ToInt64():X}: capture admission paused or modal open.");
            return;
        }

        if (!WorkspaceRuleEngine.IsEligibleTopLevelWindow(target.Hwnd))
        {
            _log.Log($"RULES[{source}] skipped capture for 0x{target.Hwnd.ToInt64():X}: target is not an eligible top-level window.");
            return;
        }

        try
        {
            Group? targetGroup = null;
            if (rule.TargetGroupId.HasValue)
                targetGroup = _groups.Groups.FirstOrDefault(g => g.Id == rule.TargetGroupId.Value);

            if (targetGroup == null && rule.TargetTemplateId.HasValue)
            {
                targetGroup = _groups.Groups.FirstOrDefault(g => g.TemplateId == rule.TargetTemplateId.Value);
                if (targetGroup == null)
                {
                    WorkspaceTemplate? template = _templates.GetTemplate(rule.TargetTemplateId.Value);
                    if (template != null)
                    {
                        targetGroup = _groups.CreateGroup(template.Name, template.AccentColor);
                        targetGroup.TemplateId = template.Id;
                    }
                }
            }

            if (targetGroup == null && !string.IsNullOrWhiteSpace(rule.Name))
                targetGroup = _groups.Groups.FirstOrDefault(g => string.Equals(g.Name, rule.Name.Trim(), StringComparison.OrdinalIgnoreCase));

            targetGroup ??= _groups.CreateGroup(string.IsNullOrWhiteSpace(rule.Name) ? "Workspace" : rule.Name.Trim());

            ContainerWindow container = OpenContainer(targetGroup);
            string? error = container.CaptureWindow(target);
            if (error != null)
                _log.Log($"RULES[{source}] refused/failed capture for 0x{target.Hwnd.ToInt64():X}: {error}");
            else
                _log.Log($"RULES[{source}] captured 0x{target.Hwnd.ToInt64():X} into workspace '{targetGroup.Name}'.");
        }
        catch (Exception ex)
        {
            _log.LogException($"RULES[{source}] capture failed for 0x{target.Hwnd.ToInt64():X}", ex);
        }
    }

    private Guid? ResolveCapturedGuestGroup(CapturedWindow member)
    {
        if (!_groups.TryGetCapturedMember(member.Hwnd, out Group? group, out CapturedWindow? current)
            || group == null
            || current == null
            || !ReferenceEquals(member, current))
        {
            return null;
        }

        return group.Id;
    }

    private MessageBoxResult ShowOwnedMessageBox(
        Window? preferredOwner,
        string text,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage icon)
    {
        Window? liveOwner = preferredOwner is { IsLoaded: true, IsVisible: true }
            ? preferredOwner
            : (Window?)_containers.Values.FirstOrDefault(c => c.IsLoaded && c.IsVisible && c.IsActive)
              ?? (Window?)_containers.Values.FirstOrDefault(c => c.IsLoaded && c.IsVisible)
              ?? (_mainWindow is { IsLoaded: true, IsVisible: true } ? _mainWindow : null);

        if (liveOwner is ContainerWindow container)
            return container.ShowElevatedContainerMessageBox(text, caption, buttons, icon);

        return liveOwner != null
            ? MessageBox.Show(liveOwner, text, caption, buttons, icon)
            : MessageBox.Show(text, caption, buttons, icon);
    }

    private Guid? ResolveContainerGroup(IntPtr foreground)
    {
        foreach ((Guid groupId, ContainerWindow container) in _containers)
        {
            if (container.IsCurrentForegroundContext(foreground))
                return groupId;
        }

        return null;
    }

    private void ShowCapturePicker(Group? preselectedGroup)
    {
        if (!_groups.CaptureAllowed)
        {
            _log.Log($"Capture picker request ignored because admission is blocked: {_groups.CaptureAdmissionReason}");
            return;
        }

        // Holding Ctrl+Alt+G repeats WM_HOTKEY, and the nested modal loops run by
        // ShowCapturePickerCore (the picker's own ShowDialog, plus the
        // capture-failed MessageBox) keep dispatching those repeats — which
        // re-entered here and stacked one picker per repeat.
        if (_pickerOpen)
        {
            _log.Log("Capture picker is already open; ignoring the duplicate request.");
            return;
        }

        // Defer picker requests while a container close-confirm prompt is open.
        // The prompt runs its own nested dispatcher loop, so a picker opened on
        // top of it would stack modals and could be answered out of order.
        if (_containers.Values.Any(c => c.IsClosePromptOpen))
        {
            _log.Log("Capture picker requested while a container close prompt is open; ignoring.");
            return;
        }

        _pickerOpen = true;
        try
        {
            ShowCapturePickerCore(preselectedGroup);
        }
        finally
        {
            _pickerOpen = false;
        }
    }

    private void ShowCapturePickerCore(Group? preselectedGroup)
    {
        var pickerVm = new CapturePickerViewModel(_groups, _icons, _log);
        if (preselectedGroup != null)
        {
            pickerVm.SelectedGroupOption = pickerVm.Groups.FirstOrDefault(o => o.Id == preselectedGroup.Id)
                ?? pickerVm.SelectedGroupOption;
        }
        var picker = new CapturePickerWindow(pickerVm);
        // Own the picker to whichever window actually requested it — a
        // specific container's own "+" button, when that's the trigger —
        // rather than always the main launcher. An owned window is kept
        // properly paired in z-order with its owner by Windows itself (it
        // can never fall behind it, and reactivating the owner correctly
        // resurfaces it too); defaulting every picker to _mainWindow as
        // owner regardless of trigger meant a container-triggered picker had
        // NO enforced z-order relationship to the container that opened it,
        // letting the two stack unpredictably. The picker must still keep
        // working after the launcher closes (hotkey or a container's "+"
        // button with only containers open), so fall back through main
        // window, then no owner at all.
        Window? requestingWindow = preselectedGroup != null && _containers.TryGetValue(preselectedGroup.Id, out var requestingContainer)
            ? requestingContainer
            : _mainWindow;
        if (requestingWindow is { IsLoaded: true })
        {
            picker.Owner = requestingWindow;
        }
        else
        {
            picker.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        bool? result = picker.ShowDialog();
        if (result != true || picker.Result == null || picker.Result.SelectedTargets.Count == 0)
            return;

        Group? group;
        bool createdGroupForCapture = false;
        if (picker.Result.TargetGroupId == Guid.Empty)
        {
            group = _groups.CreateGroup();
            createdGroupForCapture = true;
            try
            {
                OpenContainer(group);
            }
            catch (Exception ex)
            {
                _groups.RemoveGroup(group);
                _log.LogException("OpenContainer for new group from capture picker", ex);
                ShowOwnedMessageBox(requestingWindow, "Could not open the container for the new group.", "TabDock", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
        else
        {
            group = _groups.Groups.FirstOrDefault(g => g.Id == picker.Result.TargetGroupId);
            if (group == null)
            {
                _log.Log($"Capture picker referenced unknown group {picker.Result.TargetGroupId}; creating new group.");
                group = _groups.CreateGroup();
                createdGroupForCapture = true;
                try
                {
                    OpenContainer(group);
                }
                catch (Exception ex)
                {
                    _groups.RemoveGroup(group);
                    _log.LogException("OpenContainer for replacement group from capture picker", ex);
                    ShowOwnedMessageBox(requestingWindow, "Could not open the container for the new group.", "TabDock", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
        }

        if (group == null)
            return;

        if (!_containers.TryGetValue(group.Id, out ContainerWindow? container))
        {
            _log.Log($"No container open for group {group.Id}; opening one.");
            try
            {
                container = OpenContainer(group);
            }
            catch (Exception ex)
            {
                _log.LogException($"OpenContainer for existing group {group.Id} from capture picker", ex);
                ShowOwnedMessageBox(requestingWindow, "Could not open the container for this group.", "TabDock", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        // Transaction-like UX: attempt every requested capture, keep the
        // successes, and present ONE post-operation summary. A per-failure
        // owner-modal dialog here would disable the container while an
        // already-captured guest sits visible above it (Shepherd guests are
        // independent top-level windows), once per failing target.
        var failures = new List<CaptureFailureReport.Failure>();
        try
        {
            foreach (WindowCaptureTarget target in picker.Result.SelectedTargets)
            {
                string? error = container.CaptureWindow(target);
                if (error != null)
                {
                    var failure = new CaptureFailureReport.Failure(target.Title, target.Hwnd, error);
                    _log.Log($"Capture failed for {CaptureFailureReport.LogLine(failure)}");
                    failures.Add(failure);
                }
            }

            if (failures.Count > 0)
            {
                container.ShowElevatedContainerMessageBox(
                    CaptureFailureReport.Build(failures, picker.Result.SelectedTargets.Count),
                    "Capture results",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (createdGroupForCapture && !group.HasMaterializedTabs)
                DiscardFailedCaptureGroup(group, container);
        }
    }

    /// <summary>
    /// A picker-created group is provisional until at least one selected window
    /// is admitted. If every selected capture fails, close its shell and remove
    /// it from the model so a failed or stale picker action cannot manufacture
    /// another zero-tab group.
    /// </summary>
    private void DiscardFailedCaptureGroup(Group group, ContainerWindow? container)
    {
        if (group.HasMaterializedTabs)
            return;

        _log.Log($"Discarding picker-created empty group {group.Id} after all captures failed.");
        try
        {
            if (container != null
                && _containers.TryGetValue(group.Id, out ContainerWindow? registered)
                && ReferenceEquals(registered, container))
            {
                container.Close();
            }
        }
        catch (Exception ex)
        {
            _log.LogException($"Closing failed-capture group {group.Id}", ex);
        }

        // OnContainerClosed normally removes the group synchronously. If the
        // window was already gone, keep the model equally tidy; if Close()
        // failed while the window remains registered, retain the live shell so
        // it cannot become an orphaned container bound to a detached Group.
        if (!_containers.ContainsKey(group.Id))
            _groups.RemoveGroup(group);
    }

    private void OnExitRequested(object? sender, EventArgs e)
    {
        // Set before Shutdown() so every open container's Closing handler (which
        // runs as part of Shutdown closing each window) skips its confirmation
        // prompt instead of showing one modal per populated group (finding M6).
        ContainerWindow.IsAppShuttingDown = true;
        Shutdown();
    }

    private void InitializeSystemTrayIfApplicable()
    {
        if (ProductStorage.Current.IsValidationRoot
            || string.Equals(Environment.GetEnvironmentVariable("TABDOCK_DISABLE_TRAY"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var tray = new TrayIconService(_log);
        if (!tray.Initialize("TabDock — Window Workspaces"))
        {
            tray.Dispose();
            return;
        }

        tray.OpenDashboardRequested += (_, _) => ShowOrFocusDashboard();
        tray.CaptureWindowsRequested += (_, _) => OnCaptureRequested(this, EventArgs.Empty);
        tray.DockActiveWindowRequested += (_, _) => OnDockActiveWindowRequested();
        tray.QuickSwitcherRequested += (_, _) => OnGlobalQuickSwitcherRequested();
        tray.EmergencyUndockAllRequested += (_, _) => OnEmergencyReleaseAllRequested(this, EventArgs.Empty);
        tray.SettingsRequested += (_, _) => OnOpenSettingsRequested(this, EventArgs.Empty);
        tray.ExitRequested += OnExitRequested;
        _trayIcon = tray;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_trayIcon is { IsActive: true } && !ContainerWindow.IsAppShuttingDown)
        {
            // Closing the Dashboard window hides it to the system tray rather than
            // exiting TabDock or disturbing docked workspaces. Use "Exit & Restore All"
            // from the tray or Dashboard footer to exit and release all windows.
            e.Cancel = true;
            _mainWindow?.Hide();
        }
    }

    private void ShowOrFocusDashboard()
    {
        if (_mainWindow == null)
        {
            if (_mainViewModel == null)
                return;
            _mainWindow = new MainWindow(_mainViewModel);
            _mainWindow.Closing += OnMainWindowClosing;
            _mainWindow.Closed += (_, _) => _mainWindow = null;
            _mainWindow.Activated += (_, _) => RefreshLauncherRecoveryAttention();
        }

        RefreshLauncherRecoveryAttention();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    private void OnEmergencyReleaseAllRequested(object? sender, EventArgs e)
    {
        _log.Log("USER[emergency-undock-all] Releasing all captured windows back to desktop.");
        _groups.EmergencyReleaseAll();
        foreach (ContainerWindow container in _containers.Values.ToList())
        {
            try { container.ClearReleasedTabsAfterSessionEnding(); }
            catch (Exception ex) { _log.LogException("Refresh container after emergency undock", ex); }
        }
        _groups.ClearCapturedMembersAfterSessionEnding();
        RefreshLauncherRecoveryAttention();
    }

    private void OnDockActiveWindowRequested()
    {
        if (!_groups.CaptureAllowed)
        {
            _log.Log("Dock active window ignored because capture admission is blocked.");
            return;
        }

        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero || !NativeMethods.IsWindow(foreground))
            return;

        if (_groups.GetCapturedWindow(foreground) != null)
        {
            _log.Log($"Dock active window ignored: HWND 0x{foreground.ToInt64():X} is already captured.");
            return;
        }

        NativeMethods.GetWindowThreadProcessId(foreground, out uint pid);
        if (pid == 0 || pid == NativeMethods.CurrentProcessId)
            return;

        if (NativeMethods.IsWindowCloaked(foreground)
            || !WorkspaceRuleEngine.IsEligibleTopLevelWindow(foreground))
        {
            _log.Log($"Dock active window ignored: HWND 0x{foreground.ToInt64():X} is cloaked or ineligible.");
            return;
        }

        // Dock into the most recently active open workspace, or create a new one.
        Group? targetGroup = _containers.Values
            .OrderByDescending(c => c.IsActive)
            .Select(c => c.Group)
            .FirstOrDefault()
            ?? _groups.Groups.FirstOrDefault();

        bool created = false;
        if (targetGroup == null)
        {
            targetGroup = _groups.CreateGroup();
            created = true;
        }

        string title = NativeMethods.GetWindowTextString(foreground) ?? string.Empty;
        string className = NativeMethods.GetClassNameString(foreground) ?? string.Empty;
        string exePath = NativeMethods.GetProcessImagePath(pid) ?? string.Empty;
        var target = new WindowCaptureTarget(foreground, pid, className, title, exePath);

        ContainerWindow container = OpenContainer(targetGroup);
        string? error = container.CaptureWindow(target);
        if (error != null)
        {
            _log.Log($"Dock active window failed for 0x{foreground.ToInt64():X}: {error}");
            if (created)
                DiscardFailedCaptureGroup(targetGroup, container);
            return;
        }

        container.Activate();
        _log.Log($"USER[dock-active] Captured foreground 0x{foreground.ToInt64():X} into workspace '{targetGroup.Name}'.");
    }

    private void OnGlobalQuickSwitcherRequested()
    {
        ContainerWindow? target = FindActiveOrTopmostContainer();
        if (target == null)
        {
            ShowOrFocusDashboard();
            return;
        }

        if (target.WindowState == WindowState.Minimized)
            target.WindowState = WindowState.Normal;
        target.Show();
        target.Activate();
        target.OpenQuickSwitcher();
    }

    private ContainerWindow? FindActiveOrTopmostContainer()
    {
        if (_containers.Count == 0)
            return null;

        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground != IntPtr.Zero)
        {
            if (_groups.TryGetCapturedMember(foreground, out Group? fgGroup, out _)
                && _containers.TryGetValue(fgGroup.Id, out ContainerWindow? fgGuestContainer))
            {
                return fgGuestContainer;
            }

            foreach (ContainerWindow container in _containers.Values)
            {
                if (container.NativeHandle == foreground)
                    return container;
            }
        }

        return _containers.Values.FirstOrDefault(c => c.IsActive) ?? _containers.Values.FirstOrDefault();
    }

    /// <summary>
    /// Launcher row activation: opens (or activates — the registry-first
    /// OpenContainer path focuses an existing container) the group's dock.
    /// </summary>
    private void OnLauncherOpenGroupRequested(object? sender, Group group)
    {
        try
        {
            OpenContainer(group);
        }
        catch (Exception ex)
        {
            _log.LogException($"Launcher failed to open group {group.Id}", ex);
            MessageBox.Show(
                _mainWindow,
                $"Could not open '{group.Name}'. See the log for details.",
                "TabDock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private ContainerWindow OpenContainer(Group group)
    {
        long workspaceSwitchStart = RuntimeTelemetry.Enabled
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        if (_containers.TryGetValue(group.Id, out var existing))
        {
            existing.Activate();
            RuntimeTelemetry.Instance.RecordWorkspaceSwitchFrom(workspaceSwitchStart);
            return existing;
        }

        var vm = new GroupViewModel(group, _groups, _icons, _log);
        vm.MemberManuallyDetachedOrClosed += OnMemberManuallyDetachedOrClosed;
        // The container's "+" button funnels through this event; without the
        // subscription it is a dead control.
        ContainerWindow? window = null;
        try
        {
            window = new ContainerWindow(vm, _groups, _shepherd, _log, _icons, _settings);
            vm.AddWindowsRequested += (_, _) => window.OpenCapturePanel();
            window.GroupSelectedRequested += OnContainerGroupSelectedRequested;
            window.NewGroupRequested += OnContainerNewGroupRequested;
            window.DashboardRequested += OnContainerDashboardRequested;
            window.SettingsRequested += OnOpenSettingsRequested;
            window.SaveAsTemplateRequested += OnContainerSaveAsTemplateRequested;
            window.RestoreWorkspaceRequested += OnContainerRestoreWorkspaceRequested;
            window.TabTransferRequested += OnContainerTabTransferRequested;
            window.TabActivationRequested += OnContainerTabActivationRequested;
            window.Closed += (_, _) => OnContainerClosed(group.Id, window, vm);
            // Register before Show: WPF can synchronously raise lifecycle
            // events while a window is being shown. A Closed callback must see
            // the same instance in the registry, or a just-closed window can
            // be inserted into _containers after its callback has already run.
            _containers[group.Id] = window;
            if (_isStartupRestoringContainers)
                _startupFirstPaintTracker?.ObserveWindow(window);
            window.Show();
            if (_mainWindow != null)
            {
                // Detach the launcher's startup first-paint observer if it is
                // hidden before rendering so showing the dashboard much later
                // cannot record a bogus late firstPaintMs.
                _startupFirstPaintTracker?.UnobserveWindow(_mainWindow);
                _mainWindow.Hide();
            }
            RuntimeTelemetry.Instance.RecordWorkspaceSwitchFrom(workspaceSwitchStart);
        }
        catch (Exception ex)
        {
            _log?.LogException($"OpenContainer failed for group {group.Id}", ex);
            if (window != null)
            {
                try
                {
                    window.Close();
                }
                catch (Exception closeEx)
                {
                    _log?.LogException($"OpenContainer cleanup failed for group {group.Id}", closeEx);
                }
            }
            if (_containers.TryGetValue(group.Id, out ContainerWindow? registered)
                && ReferenceEquals(registered, window))
            {
                registered.GroupSelectedRequested -= OnContainerGroupSelectedRequested;
                registered.NewGroupRequested -= OnContainerNewGroupRequested;
                registered.DashboardRequested -= OnContainerDashboardRequested;
                registered.SettingsRequested -= OnOpenSettingsRequested;
                registered.SaveAsTemplateRequested -= OnContainerSaveAsTemplateRequested;
                registered.RestoreWorkspaceRequested -= OnContainerRestoreWorkspaceRequested;
                registered.TabTransferRequested -= OnContainerTabTransferRequested;
                registered.TabActivationRequested -= OnContainerTabActivationRequested;
                _containers.Remove(group.Id);
            }
            vm.MemberManuallyDetachedOrClosed -= OnMemberManuallyDetachedOrClosed;
            vm.Detach();
            throw;
        }

        _log.Log($"Opened container for group {group.Id}.");
        return window!;
    }

    private void OnContainerClosed(Guid groupId, ContainerWindow closedWindow, GroupViewModel vm)
    {
        vm.MemberManuallyDetachedOrClosed -= OnMemberManuallyDetachedOrClosed;
        if (_containers.TryGetValue(groupId, out ContainerWindow? registered)
            && ReferenceEquals(registered, closedWindow))
        {
            registered.GroupSelectedRequested -= OnContainerGroupSelectedRequested;
            registered.NewGroupRequested -= OnContainerNewGroupRequested;
            registered.DashboardRequested -= OnContainerDashboardRequested;
            registered.SettingsRequested -= OnOpenSettingsRequested;
            registered.SaveAsTemplateRequested -= OnContainerSaveAsTemplateRequested;
            registered.RestoreWorkspaceRequested -= OnContainerRestoreWorkspaceRequested;
            registered.TabTransferRequested -= OnContainerTabTransferRequested;
            registered.TabActivationRequested -= OnContainerTabActivationRequested;
            _containers.Remove(groupId);
        }
        _log.Log($"Container closed for group {groupId}.");

        // A closed container that never represented any real layout intent must
        // not persist as a residual group re-opening at every future launch
        // (finding L12: one affected machine had 18 stale empty groups
        // accumulate this way, each reopening an empty container on every
        // startup). A populated group closed via the Yes/No prompt already
        // removes itself through GroupManager.CloseGroup; this only catches the
        // empty-container case that path never reaches (ContainerWindow_Closing
        // returns early when Tabs.Count == 0, skipping the prompt and any group
        // removal).
        //
        // Group.PersistedTabs carries restored or pre-emergency-release layout
        // intent. Fresh interactive shells start empty. Requiring the saved
        // metadata to be empty as well as live membership is load-bearing,
        // not a nicety: without it, this would also delete a just-relaunched
        // restored-but-not-yet-repopulated group the moment its auto-opened empty
        // shell closes during ordinary app exit, wiping exactly the persisted
        // "layout intent" PersistenceService/M5 exist to preserve (regression
        // caught live by the persist-kill scenario's step 5).
        var group = _groups.Groups.FirstOrDefault(g => g.Id == groupId);
        if (group != null && group.Members.Count == 0 && group.PersistedTabs.Count == 0)
        {
            _groups.RemoveGroup(group);
        }

        if (_containers.Count == 0 && _mainWindow != null)
        {
            RefreshLauncherRecoveryAttention();
            _mainWindow.Show();
        }
    }

}
