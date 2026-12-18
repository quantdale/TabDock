using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using TabDock.Models;
using TabDock.Services;
using TabDock.Views;

namespace TabDock;

public partial class App : Application
{
    private void Application_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        if (System.Threading.Interlocked.Exchange(ref _dispatcherUnhandledGuard, 1) != 0)
        {
            e.Handled = true;
            return;
        }
        ContainerWindow.IsAppShuttingDown = true;
        _log?.LogException("DispatcherUnhandledException", e.Exception);
        SaveStateGuarded("dispatcher exception");
        FlushJournalGuarded("dispatcher exception");
        try
        {
            _groups?.EmergencyReleaseAll();
        }
        catch (Exception ex)
        {
            _log?.LogException("EmergencyReleaseAll during dispatcher exception", ex);
        }
        _shutdownStatePersisted = true;
        e.Handled = true;
        Shutdown(1);
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        ContainerWindow.IsAppShuttingDown = true;
        _log?.Log($"AppDomain unhandled exception. IsTerminating={e.IsTerminating}: {e.ExceptionObject}");

        if (e.IsTerminating)
        {
            // Terminating exceptions can arrive on any thread and the runtime is
            // about to tear the process down. Restrict the handler to thread-safe
            // logging so it never races the UI thread's collection/journal mutation.
            return;
        }

        // Non-terminating exceptions still have a live dispatcher. Marshal the
        // UI-thread-affined work onto it with a short deadline so a deadlocked UI
        // thread does not leave this arbitrary thread hung.
        try
        {
            if (Dispatcher == null)
            {
                _log?.Log("AppDomain exception: no UI dispatcher available; skipping crash-time save/release.");
                return;
            }

            Dispatcher.Invoke(() =>
            {
                SaveStateGuarded("AppDomain exception");
                FlushJournalGuarded("AppDomain exception");
                try
                {
                    _groups?.EmergencyReleaseAll();
                }
                catch (Exception ex)
                {
                    _log?.LogException("EmergencyReleaseAll during AppDomain exception", ex);
                }
            }, TimeSpan.FromSeconds(1));
        }
        catch (Exception dispatchEx)
        {
            _log?.LogException("AppDomain exception: dispatcher invocation timed out or failed; falling back to log-only", dispatchEx);
        }
    }

    private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        // WPF raises SessionEnding before Windows has committed the logoff or
        // shutdown. TabDock deliberately chooses a one-way policy: once this
        // handler starts irreversible guest release and hook teardown, the app
        // exits completely. It never attempts to resume a half-normalized live
        // session if another application later causes Windows to cancel the
        // original session request.
        if (!SessionEndingPolicy.TryBeginTeardown(ref _sessionEndingTeardownStarted))
            return;

        // Logoff/shutdown can kill the process before Application_Exit runs.
        ContainerWindow.IsAppShuttingDown = true;
        _log?.Log($"Session ending ({e.ReasonSessionEnding}); committing one-way teardown and exiting after guest release.");
        SaveStateGuarded("session ending");
        FlushJournalGuarded("session ending");
        try
        {
            _groups?.EmergencyReleaseAll();
        }
        catch (Exception ex)
        {
            _log?.LogException("EmergencyReleaseAll during session ending", ex);
        }

        // Stop dispatch before clearing the captured index. If the logoff is
        // cancelled by another application, no callback may act on a member
        // while its native window is already standalone.
        try
        {
            StopWinEventMonitorRetry();
            _events?.Stop();
        }
        catch (Exception ex)
        {
            _log?.LogException("Stopping WinEvent monitor during session ending", ex);
        }

        // Leave both the model and every open container in a coherent
        // post-release state. Preserve the just-released members as layout
        // intent before removing them from the captured index; otherwise a
        // later save after a cancelled logoff would erase that metadata.
        try
        {
            foreach (ContainerWindow container in _containers.Values.ToList())
            {
                try { container.ClearReleasedTabsAfterSessionEnding(); }
                catch (Exception containerEx) { _log?.LogException("Normalizing container during session ending", containerEx); }
            }

            _groups?.ClearCapturedMembersAfterSessionEnding();
            SaveStateGuarded("session-ending post-release normalization");
            _shutdownStatePersisted = true;
        }
        catch (Exception ex)
        {
            _log?.LogException("Clearing group members during session ending", ex);
        }

        // Explicitly finish the chosen policy. If Windows cancels the original
        // logoff/shutdown request, this local exit remains intentional and
        // prevents a half-running TabDock instance with monitoring disabled and
        // captured members already normalized away.
        _log?.Log("Session-ending teardown complete; shutting down TabDock by policy.");
        Shutdown(0);
    }

    /// <summary>
    /// SaveState that can never throw: used in crash paths, where a save failure
    /// must not mask the original exception or abort the emergency release.
    /// </summary>
    private void SaveStateGuarded(string context)
    {
        try
        {
            _groups?.SaveState();
        }
        catch (Exception ex)
        {
            _log?.LogException($"SaveState during {context}", ex);
        }
    }

    /// <summary>
    /// FlushJournal that can never throw (AUDIT25-01): finalizes the
    /// synchronous hidden-window crash-recovery journal on every exit/crash
    /// path. The call is retained as an idempotent safety boundary even though
    /// dangerous guest mutations already commit journal state synchronously.
    /// </summary>
    private void FlushJournalGuarded(string context)
    {
        try
        {
            _shepherd?.FlushJournal();
        }
        catch (Exception ex)
        {
            _log?.LogException($"FlushJournal during {context}", ex);
        }
    }

    /// <summary>
    /// Installs the desktop-wide WinEvent hooks only while at least one window
    /// is captured, and removes them again when the last one is released
    /// (PERF25-03). Every hooked event — destroy, hide, name change, minimize,
    /// foreground, move/size — is unconditionally discarded by the monitor's
    /// captured-member filter when nothing is captured, so with no groups
    /// populated (the state TabDock sits in whenever the user is just running
    /// the launcher, and the state every restored-but-empty group starts in)
    /// the hooks did nothing but marshal every menu, tooltip and title change on
    /// the desktop into this process's message loop to be thrown away.
    ///
    /// Runs on the UI thread from startup and from
    /// GroupManager.MonitoringNeededChanged, which is raised off the
    /// UI-thread-only group collections — UnhookWinEvent requires the thread
    /// that installed the hooks, and this is it.
    /// </summary>
    private void SyncWinEventMonitor()
    {
        if (_events == null)
            return;

        if (_groups.IsMonitoringNeeded)
        {
            // Lazily spawn a single zero-CPU out-of-process crash watchdog as
            // soon as the first guest window is docked so even taskkill /F
            // restores hidden guests within ~250 ms without waiting for relaunch.
            _watchdogLauncher?.EnsureRunning(
                Path.Combine(ProductStorage.Current.EffectiveDirectory, "hidden-windows.json"));

            // Install immediately: the notification that brings us here is
            // raised as the member is added to its group, before the guest is
            // positioned and shown, so the hooks are live before there is
            // anything for them to miss.
            _events.Start();
            if (_events.IsRunning)
            {
                _winEventFailureHandled = false;
                _winEventRetryPausedCapture = false;
                if (_shepherd.RecoveryJournalStorageAvailable)
                    _groups.SetCaptureAllowed(true, "WinEvent monitor is healthy.");
                StopWinEventMonitorRetry();
            }
            else
            {
                _winEventRetryPausedCapture = true;
                _groups.SetCaptureAllowed(false, "WinEvent monitor installation is pending retry.");
                ScheduleWinEventMonitorRetry();
            }
            return;
        }

        StopWinEventMonitorRetry();

        // If a transient hook-installation failure had temporarily paused new
        // captures while monitoring was needed, returning to idle (zero
        // captured windows) restores capture eligibility only when durable
        // recovery-journal storage is also available.
        if (_winEventRetryPausedCapture
            && !_winEventFailureHandled
            && _shepherd.RecoveryJournalStorageAvailable)
        {
            _winEventRetryPausedCapture = false;
            _groups.SetCaptureAllowed(true, "Returned to idle; WinEvent hooks will install on next capture.");
        }

        // Removing hooks is deferred by one dispatcher turn. The zero-captured
        // transition is usually reached from inside a WinEvent handler (a guest
        // was destroyed or hid itself), and unhooking is best done once that
        // dispatch has fully unwound rather than underneath it. Re-check on
        // arrival: a capture in the same turn (releasing one window and grabbing
        // another) must not have its hooks torn back down.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_winEventMonitorDisposed || _events == null)
                return;
            if (!_groups.IsMonitoringNeeded)
                _events.Stop();
        }));
    }

    /// <summary>
    /// A capture-count edge can occur only once while a partial native hook
    /// install is failing. Retry a bounded number of times on the UI dispatcher
    /// so a transient SetWinEventHook failure cannot leave an otherwise healthy
    /// captured guest permanently unmonitored.
    /// </summary>
    private void ScheduleWinEventMonitorRetry()
    {
        if (_winEventRetryTimer != null || _winEventMonitorDisposed)
            return;

        _winEventRetryAttempts = 0;
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_winEventRetryTimer, timer))
            {
                timer.Stop();
                return;
            }

            if (_winEventMonitorDisposed || _events == null || !_groups.IsMonitoringNeeded)
            {
                StopWinEventMonitorRetry();
                return;
            }

            _events.Start();
            if (_events.IsRunning)
            {
                _log.Log("WinEventMonitor retry succeeded while captured windows remained active.");
                _winEventFailureHandled = false;
                _winEventRetryPausedCapture = false;
                if (_shepherd.RecoveryJournalStorageAvailable)
                    _groups.SetCaptureAllowed(true, "WinEvent monitor retry succeeded.");
                StopWinEventMonitorRetry();
                return;
            }

            _winEventRetryAttempts++;
            if (_winEventRetryAttempts >= 3)
            {
                HandleWinEventMonitoringFailure();
                StopWinEventMonitorRetry();
            }
        };
        _winEventRetryTimer = timer;
        timer.Start();
    }

    private void StopWinEventMonitorRetry()
    {
        _winEventRetryTimer?.Stop();
        _winEventRetryTimer = null;
        _winEventRetryAttempts = 0;
    }

    /// <summary>
    /// A captured guest without destroy/hide/minimize/move monitoring is not a
    /// supported steady state. After the bounded retry budget, release every
    /// guest, normalize the view/model, persist the resulting layout intent,
    /// and keep capture admission closed until a fresh process startup. This
    /// fails closed instead of silently running an unsupported lifecycle mode.
    /// </summary>
    private void HandleWinEventMonitoringFailure()
    {
        if (_winEventFailureHandled || _groups == null)
            return;
        _winEventFailureHandled = true;
        _log.Log($"WinEventMonitor permanently unavailable ({_events?.LastStartFailure ?? "unknown"}); releasing captured guests and disabling capture admission.");
        _groups.SetCaptureAllowed(false, "WinEvent monitor failed its bounded retry budget.");
        try
        {
            _groups.EmergencyReleaseAll();
            foreach (ContainerWindow container in _containers.Values.ToList())
            {
                try { container.ClearReleasedTabsAfterSessionEnding(); }
                catch (Exception ex) { _log.LogException("Normalizing container after monitor failure", ex); }
            }
            _groups.ClearCapturedMembersAfterSessionEnding();
            SaveStateGuarded("WinEvent monitor failure normalization");
        }
        catch (Exception ex)
        {
            _log.LogException("WinEvent monitor failure normalization", ex);
        }

        try
        {
            ShowOwnedMessageBox(
                _mainWindow,
                "TabDock could not maintain its native guest-lifecycle monitor. Captured windows were released safely and capture is disabled for this session. Restart TabDock to try again.",
                "TabDock monitoring unavailable",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            _log.LogException("WinEvent monitor failure warning", ex);
        }
    }

    /// <summary>
    /// Diagnostic-only storage refusal report: console/stderr when attached,
    /// debug output otherwise. Deliberately creates no log file and touches no
    /// product storage.
    /// </summary>
    private static void WriteStorageRefusal()
    {
        string message = "TabDock storage refused: "
            + (ProductStorage.Current.RefusalReason ?? "unknown")
            + "; no product storage was touched.";
        try { System.Console.Error.WriteLine(message); } catch { }
        System.Diagnostics.Debug.WriteLine(message);
    }

    /// <summary>
    /// Acquires the current-user, cross-session product-mutation lease. Returns
    /// false if another TabDock process owns it or the user identity cannot be
    /// proven; either way this instance must exit without touching shared
    /// state files.
    /// </summary>
    private bool AcquireSingleInstanceMutex()
    {
        if (ProductMutationLease.TryAcquire(out ProductMutationLease? lease))
        {
            _singleInstanceLease = lease;
            return true;
        }
        _log?.Log("AcquireSingleInstanceMutex: product-mutation lease unavailable (another owner or current-user identity could not be proven).");
        return false;
    }

    /// <summary>
    /// Removes orphaned atomic-write temp files that a prior run may have left
    /// behind if it died after <see cref="File.WriteAllText"/> but before
    /// <see cref="File.Move"/>. Only files matching TabDock's own known temp
    /// names in its own app-data directory are touched.
    /// </summary>
    private void CleanupStaleTempFiles()
    {
        try
        {
            string dir = ProductStorage.Current.EffectiveDirectory;
            if (!Directory.Exists(dir))
                return;

            string[] knownTempFiles = { "state.json.tmp", "hidden-windows.json.tmp" };
            foreach (string name in knownTempFiles)
            {
                string path = Path.Combine(dir, name);
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        _log.Log($"STARTUP[cleanup] removed stale temp file: {path}");
                    }
                }
                catch (Exception ex)
                {
                    _log.LogException($"STARTUP[cleanup] failed to remove {path}", ex);
                }
            }

            // A10: pending-prefix recovery temp fragments are swept only on
            // this explicit mutating startup path, which already resolved the
            // product storage directory and holds the product-mutation lease
            // (the app exits before this point otherwise). Discovery and all
            // inspection callers are strictly read-only.
            PendingRecoveryService.RunTemporaryFileHygiene(dir);

            // A staged backup candidate (state.json.bak.tmp) is different: it is
            // a fully-written copy of the prior primary left by a crash between
            // staging and its atomic move, so it can be genuine recovery
            // material while the primary/.bak pair is damaged. Sweep only after
            // 24h, mirroring PendingRecoveryService's orphan-fragment policy.
            string backupCandidate = Path.Combine(dir, "state.json.bak.tmp");
            try
            {
                if (File.Exists(backupCandidate)
                    && File.GetLastWriteTimeUtc(backupCandidate) < DateTime.UtcNow.AddHours(-24))
                {
                    File.Delete(backupCandidate);
                    _log.Log($"STARTUP[cleanup] removed stale staged backup: {backupCandidate}");
                }
            }
            catch (Exception ex)
            {
                _log.LogException($"STARTUP[cleanup] failed to remove {backupCandidate}", ex);
            }
        }
        catch (Exception ex)
        {
            _log.LogException("STARTUP[cleanup] failed to enumerate temp files", ex);
        }
    }

}
