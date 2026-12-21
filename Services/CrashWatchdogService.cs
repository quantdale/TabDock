using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Out-of-process crash watchdog (<c>TabDock.exe --watchdog &lt;hostPid&gt; &lt;journalPath&gt; [hostStartTicks]</c>).
/// Blocks at 0% CPU on <c>WaitForSingleObject(hostProcess, INFINITE)</c> before any WPF
/// initialization. If the host dies abnormally (e.g. <c>taskkill /F</c>) leaving captured
/// entries in <c>hidden-windows.json</c>, the watchdog immediately verifies identity and
/// restores hidden guest windows within ~250 ms without waiting for a manual relaunch.
/// </summary>
public static class CrashWatchdogService
{
    internal static int RunWatchdog(
        uint hostPid,
        string journalPath,
        long expectedHostStartTicks = 0,
        bool acquireMutationLease = true,
        Action? onArmed = null)
    {
        if (hostPid == 0 || string.IsNullOrWhiteSpace(journalPath))
            return 2;

        WaitForHostExit(hostPid, expectedHostStartTicks, onArmed);

        // Fast clean-exit path: if the host shut down normally and cleared
        // hidden-windows.json (missing or Version 3 with 0 entries), exit 0
        // immediately without creating log files or contending on locks.
        if (!HasPendingJournalWork(journalPath))
            return 0;

        ProductMutationLease? lease = null;
        if (acquireMutationLease)
        {
            if (!ProductMutationLease.TryAcquire(out lease))
            {
                // A fresh TabDock instance already launched and acquired the
                // lease (and runs RescueOrphanedWindows at startup); yield to it.
                return 0;
            }
        }

        using (lease)
        {
            // Re-check after acquiring lease in case a just-started host or
            // concurrent clean exit already drained the journal.
            if (!HasPendingJournalWork(journalPath))
                return 0;

            string? journalDir = Path.GetDirectoryName(Path.GetFullPath(journalPath));
            string logDir = string.IsNullOrWhiteSpace(journalDir)
                ? Path.Combine(Path.GetTempPath(), "TabDock-watchdog-logs")
                : Path.Combine(journalDir, "logs");

            using var log = new LoggingService(logDir);
            // Defer DiagnosticEnvironmentService.RedactPath until after RescueOrphanedWindows
            // so cold RegexOptions.Compiled static initialization never delays guest visibility.
            log.Log($"WATCHDOG[host-exited] hostPid={hostPid}; rescuing orphaned windows.");
            WindowShepherdService.RescueOrphanedWindows(log, journalPath, WatchdogRecoveryNativeApi.Instance);
            log.Log($"WATCHDOG[rescue-complete] hostPid={hostPid} journal='{DiagnosticEnvironmentService.RedactPath(journalPath)}'.");
            return 0;
        }
    }

    /// <summary>
    /// Opens the host process with <c>SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION</c>,
    /// verifies its creation timestamp against <paramref name="expectedHostStartTicks"/>
    /// to guard against OS PID reuse, and blocks at 0% CPU until the host exits.
    /// If the host has already exited before <c>OpenProcess</c>, returns immediately.
    /// </summary>
    internal static void WaitForHostExit(
        uint hostPid,
        long expectedHostStartTicks,
        Action? onArmed = null)
    {
        IntPtr hProcess = NativeMethods.OpenProcess(
            NativeMethods.SYNCHRONIZE | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            hostPid);
        if (hProcess == IntPtr.Zero)
        {
            // Host already exited before OpenProcess (or PID vanished / inaccessible).
            onArmed?.Invoke();
            return;
        }

        try
        {
            if (expectedHostStartTicks > 0)
            {
                long actualStartTicks = NativeMethods.GetProcessStartTimeUtcTicksFromHandle(hProcess);
                if (actualStartTicks != 0 && actualStartTicks != expectedHostStartTicks)
                {
                    // OS already recycled hostPid to a different process; original host is gone.
                    onArmed?.Invoke();
                    return;
                }
            }

            onArmed?.Invoke();

            // 0% CPU kernel wait until the host process handle is signaled on termination.
            _ = NativeMethods.WaitForSingleObject(hProcess, NativeMethods.INFINITE);
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    /// <summary>
    /// Fast, allocation-light check for whether <paramref name="journalPath"/>
    /// exists and has pending recovery entries (or unreadable/legacy content that
    /// <see cref="WindowShepherdService.RescueOrphanedWindows"/> must inspect).
    /// </summary>
    internal static bool HasPendingJournalWork(string journalPath)
    {
        try
        {
            if (!File.Exists(journalPath))
                return false;

            byte[] bytes = File.ReadAllBytes(journalPath);
            if (bytes.Length == 0)
                return false;

            HiddenWindowJournalFile? journal = JsonSerializer.Deserialize(
                bytes,
                TabDockJsonContext.Default.HiddenWindowJournalFile);
            if (journal == null)
                return true;

            if (journal.Version == HiddenWindowJournalFile.CurrentVersion
                && (journal.Entries == null || journal.Entries.Count == 0))
            {
                return false;
            }

            return true;
        }
        catch
        {
            // Malformed or momentarily locked file: let RescueOrphanedWindows decide fail-closed.
            return true;
        }
    }

    /// <summary>
    /// Native recovery adapter used by the out-of-process watchdog.
    /// Uses <c>ShowWindowAsync(hwnd, SW_SHOWNOACTIVATE)</c> so an unresponsive
    /// guest thread can never hang the watchdog, then performs a short bounded
    /// visibility wait (up to 150 ms) so <see cref="IsWindowVisible"/> reflects
    /// the queued asynchronous show before verification runs.
    /// </summary>
    private sealed class WatchdogRecoveryNativeApi : IRecoveryNativeApi
    {
        public static readonly WatchdogRecoveryNativeApi Instance = new();

        public bool IsWindow(IntPtr hwnd) => NativeMethods.IsWindow(hwnd);

        public uint GetProcessId(IntPtr hwnd)
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }

        public uint GetWindowThreadId(IntPtr hwnd)
            => NativeMethods.GetWindowThreadProcessId(hwnd, out _);

        public string? GetProcessImagePath(uint pid) => NativeMethods.GetProcessImagePath(pid);

        public string? GetClassName(IntPtr hwnd) => NativeMethods.GetClassNameString(hwnd);

        public long GetProcessStartTimeUtcTicks(uint pid)
            => NativeMethods.GetProcessStartTimeUtcTicks(pid);

        public IntPtr GetCaptureIdentityToken(IntPtr hwnd)
            => NativeMethods.GetProp(hwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName);

        public bool RemoveCaptureIdentityToken(IntPtr hwnd, IntPtr expectedToken)
        {
            if (expectedToken == IntPtr.Zero
                || GetCaptureIdentityToken(hwnd) != expectedToken)
                return false;
            return NativeMethods.RemoveProp(hwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName) == expectedToken;
        }

        public bool SetWindowPlacement(IntPtr hwnd, ref NativeMethods.WINDOWPLACEMENT placement)
            => NativeMethods.SetWindowPlacement(hwnd, ref placement);

        public bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags)
            => NativeMethods.SetWindowPos(hwnd, insertAfter, x, y, width, height, flags | NativeMethods.SWP_ASYNCWINDOWPOS);

        public bool ShowWindow(IntPtr hwnd, int command)
        {
            int effectiveCmd = command is NativeMethods.SW_SHOW or NativeMethods.SW_SHOWNORMAL
                ? NativeMethods.SW_SHOWNOACTIVATE
                : command;

            bool previouslyVisible = NativeMethods.IsWindowVisible(hwnd);
            NativeMethods.ShowWindowAsync(hwnd, effectiveCmd);

            bool expectVisible = effectiveCmd != NativeMethods.SW_HIDE;
            if (NativeMethods.IsWindowVisible(hwnd) != expectVisible)
            {
                // Short bounded poll (max ~150 ms) so asynchronous ShowWindowAsync
                // settles quickly before WindowShepherdService verifies visibility.
                for (int i = 0; i < 50; i++)
                {
                    Thread.Sleep(3);
                    if (NativeMethods.IsWindowVisible(hwnd) == expectVisible)
                        break;
                }
            }

            return previouslyVisible;
        }

        public bool IsWindowVisible(IntPtr hwnd) => NativeMethods.IsWindowVisible(hwnd);

        public int SetTransitionsDisabled(IntPtr hwnd, int value)
            => NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref value, sizeof(int));
    }
}

/// <summary>
/// Manages launching at most one live <c>--watchdog</c> companion process for
/// the current TabDock GUI session. Never spawns inside xUnit/test hosts or
/// validation roots unless explicitly opted in.
/// </summary>
internal sealed class WatchdogHostLauncher
{
    private readonly LoggingService _log;
    private Process? _watchdogProcess;

    public WatchdogHostLauncher(LoggingService log)
    {
        _log = log;
    }

    public void EnsureRunning(string journalPath)
    {
        if (string.IsNullOrWhiteSpace(journalPath))
            return;

        if (string.Equals(Environment.GetEnvironmentVariable("TABDOCK_DISABLE_WATCHDOG"), "1", StringComparison.Ordinal))
            return;

        if (ProductStorage.Current.IsValidationRoot
            && !string.Equals(Environment.GetEnvironmentVariable("TABDOCK_ENABLE_WATCHDOG"), "1", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (_watchdogProcess != null && !_watchdogProcess.HasExited)
                return;
        }
        catch
        {
            _watchdogProcess = null;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)
            || !File.Exists(exePath)
            || !string.Equals(Path.GetFileName(exePath), "TabDock.exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            uint hostPid = NativeMethods.CurrentProcessId;
            long hostStartTicks = NativeMethods.GetProcessStartTimeUtcTicks(hostPid);

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--watchdog");
            psi.ArgumentList.Add(hostPid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(journalPath);
            if (hostStartTicks > 0)
                psi.ArgumentList.Add(hostStartTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));

            _watchdogProcess = Process.Start(psi);
            if (_watchdogProcess != null)
                _log.Log($"WATCHDOG[spawned] watchdogPid={_watchdogProcess.Id} hostPid={hostPid}");
        }
        catch (Exception ex)
        {
            _log.LogException("WatchdogHostLauncher.EnsureRunning", ex);
        }
    }
}
