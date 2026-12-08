using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TabDock.Models;

namespace TabDock.Services;

public enum RestoreItemOutcome
{
    Pending,
    Attached,
    Ambiguous,
    Missing,
    Refused,
    Failed,
    Skipped,
}

public sealed record RestoreItemRequest(
    WorkspaceTemplateSlot Slot,
    WindowCaptureTarget? SelectedTarget,
    bool IsSelected,
    bool LaunchIfMissing,
    WorkspaceMatchTier InitialTier);

public sealed record RestoreItemResult(
    WorkspaceTemplateSlot Slot,
    RestoreItemOutcome Outcome,
    string Detail,
    IntPtr AttachedHwnd = default);

public sealed record RestoreBatchResult(
    IReadOnlyList<RestoreItemResult> Items,
    bool WasCanceled)
{
    public int AttachedCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Attached);
    public int RefusedCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Refused);
    public int MissingCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Missing);
    public int AmbiguousCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Ambiguous);
    public int FailedCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Failed);
    public int SkippedCount => Items.Count(i => i.Outcome == RestoreItemOutcome.Skipped);
}

public sealed record LaunchValidationResult(
    bool IsValid,
    string? CanonicalExePath,
    string? ValidatedWorkingDirectory,
    string? RefusalReason);

/// <summary>
/// Injectable runtime seam for bounded process launching and process-scoped
/// EVENT_OBJECT_SHOW observation. Production uses real Process.Start
/// (UseShellExecute = false) + SetWinEventHook(idProcess: pid); tests inject
/// deterministic fakes so zero real processes or desktop hooks are created.
/// </summary>
internal interface IProcessLaunchRuntime
{
    bool FileExists(string path);
    bool DirectoryExists(string path);
    FileAttributes GetAttributes(string path);
    uint StartProcess(string canonicalExePath, IReadOnlyList<string> arguments, string? workingDirectory);
    Task<WindowCaptureTarget?> WaitForEligibleWindowAsync(
        uint processId,
        string expectedExePath,
        string expectedWindowClass,
        Func<uint, WindowCaptureTarget?> probeExistingWindow,
        CancellationToken cancellationToken);
}

internal sealed class NativeProcessLaunchRuntime : IProcessLaunchRuntime
{
    private readonly LoggingService _log;

    public NativeProcessLaunchRuntime(LoggingService log)
    {
        _log = log;
    }

    public bool FileExists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);

    public uint StartProcess(string canonicalExePath, IReadOnlyList<string> arguments, string? workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = canonicalExePath,
            UseShellExecute = false,
            CreateNoWindow = false,
        };

        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using Process? process = Process.Start(psi);
        if (process == null)
            throw new InvalidOperationException("Process.Start returned null.");

        // Never retain the Process object to kill it; read PID only.
        return unchecked((uint)process.Id);
    }

    public async Task<WindowCaptureTarget?> WaitForEligibleWindowAsync(
        uint processId,
        string expectedExePath,
        string expectedWindowClass,
        Func<uint, WindowCaptureTarget?> probeExistingWindow,
        CancellationToken cancellationToken)
    {
        // Fast path: the window may already have appeared before hook install.
        WindowCaptureTarget? existing = probeExistingWindow(processId);
        if (existing != null)
            return existing;

        var tcs = new TaskCompletionSource<WindowCaptureTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        IntPtr hook = IntPtr.Zero;
        NativeMethods.WinEventProc? callback = null;

        try
        {
            callback = (_, eventType, hwnd, idObject, idChild, _, _) =>
            {
                if (eventType != NativeMethods.EVENT_OBJECT_SHOW
                    || idObject != NativeMethods.OBJID_WINDOW
                    || idChild != NativeMethods.CHILDID_SELF
                    || hwnd == IntPtr.Zero)
                {
                    return;
                }

                WindowCaptureTarget? found = probeExistingWindow(processId);
                if (found != null)
                    tcs.TrySetResult(found);
            };

            hook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                callback,
                processId,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            if (hook == IntPtr.Zero)
                _log.Log($"RESTORE[launch-watch] SetWinEventHook returned 0 for PID {processId}; falling back to bounded probe.");

            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

            // Bounded fallback check in case the show event raced hook installation.
            while (!tcs.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                WindowCaptureTarget? probed = probeExistingWindow(processId);
                if (probed != null)
                {
                    tcs.TrySetResult(probed);
                    break;
                }

                Task delay = Task.Delay(150, cancellationToken);
                Task completed = await Task.WhenAny(tcs.Task, delay);
                if (completed == tcs.Task)
                    break;
            }

            if (tcs.Task.IsCompletedSuccessfully)
                return await tcs.Task;

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (hook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(hook);
                _log.Log($"RESTORE[launch-watch] Unhooked process-scoped EVENT_OBJECT_SHOW for PID {processId}.");
            }
            GC.KeepAlive(callback);
        }
    }
}

/// <summary>
/// Coordinates safe, fail-closed workspace restoration:
/// 1. Snapshots eligible running windows and runs pure WorkspaceWindowMatcher.
/// 2. Revalidates every selected candidate through live Shepherd admission
///    immediately before attach.
/// 3. Supports strictly opt-in, structured, bounded app launching (default OFF,
///    max 8 spawns/restoration, 20 s overall timeout, process-scoped
///    EVENT_OBJECT_SHOW hook with guaranteed unhook, NEVER kills user-launched
///    applications on timeout/cancel/capture failure).
/// </summary>
public sealed class WorkspaceRestorationService
{
    public const int MaxSpawnsPerRestoration = 8;
    public static readonly TimeSpan DefaultLaunchTimeout = TimeSpan.FromSeconds(20);

    private readonly GroupManager _manager;
    private readonly IconService _icons;
    private readonly LoggingService _log;
    private readonly IProcessLaunchRuntime _launchRuntime;
    private readonly Func<IReadOnlyList<WindowCaptureTarget>>? _candidateSnapshotOverride;
    private readonly TimeSpan _launchTimeout;

    public WorkspaceRestorationService(
        GroupManager manager,
        IconService icons,
        LoggingService log)
        : this(manager, icons, log, new NativeProcessLaunchRuntime(log), candidateSnapshotOverride: null, launchTimeout: null)
    {
    }

    internal WorkspaceRestorationService(
        GroupManager manager,
        IconService icons,
        LoggingService log,
        IProcessLaunchRuntime launchRuntime,
        Func<IReadOnlyList<WindowCaptureTarget>>? candidateSnapshotOverride = null,
        TimeSpan? launchTimeout = null)
    {
        _manager = manager;
        _icons = icons;
        _log = log;
        _launchRuntime = launchRuntime;
        _candidateSnapshotOverride = candidateSnapshotOverride;
        _launchTimeout = launchTimeout ?? DefaultLaunchTimeout;
    }

    public IReadOnlyList<WindowCaptureTarget> SnapshotEligibleWindows()
    {
        if (_candidateSnapshotOverride != null)
            return _candidateSnapshotOverride();

        var results = new List<WindowCaptureTarget>();
        var exeCache = new Dictionary<uint, string?>();
        var startCache = new Dictionary<uint, long>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(hwnd))
                    return true;

                nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
                if (((long)exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
                    return true;

                string? title = NativeMethods.GetWindowTextString(hwnd);
                if (string.IsNullOrWhiteSpace(title))
                    return true;

                string? className = NativeMethods.GetClassNameString(hwnd);
                if (string.IsNullOrEmpty(className))
                    return true;

                if (_manager.IsOwnWindow(hwnd))
                    return true;

                if (_manager.IsCapturedWindow(hwnd))
                    return true;

                int hr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out bool cloaked, sizeof(uint));
                if (hr == 0 && cloaked)
                    return true;

                uint threadId = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || threadId == 0)
                    return true;

                if (!exeCache.TryGetValue(pid, out string? exe))
                {
                    exe = _icons.GetProcessImagePath(pid);
                    exeCache[pid] = exe;
                }
                if (string.IsNullOrWhiteSpace(exe))
                    return true;

                if (!startCache.TryGetValue(pid, out long processStart))
                {
                    processStart = NativeMethods.GetProcessStartTimeUtcTicks(pid);
                    startCache[pid] = processStart;
                }
                if (processStart == 0)
                    return true;

                results.Add(new WindowCaptureTarget(hwnd, pid, className, title, exe)
                {
                    WindowThreadId = threadId,
                    ProcessStartTimeUtcTicks = processStart,
                });
            }
            catch (Exception ex)
            {
                _log.LogException($"RESTORE[snapshot] probe failed for 0x{hwnd.ToInt64():X}", ex);
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public IReadOnlyList<WorkspaceSlotMatch> BuildMatchPlan(IReadOnlyList<WorkspaceTemplateSlot> slots)
    {
        IReadOnlyList<WindowCaptureTarget> candidates = SnapshotEligibleWindows();
        return WorkspaceWindowMatcher.Match(slots, candidates);
    }

    public IReadOnlyList<WorkspaceSlotMatch> BuildMatchPlan(IReadOnlyList<PersistedTabMetadata> persistedTabs)
    {
        IReadOnlyList<WindowCaptureTarget> candidates = SnapshotEligibleWindows();
        return WorkspaceWindowMatcher.Match(persistedTabs, candidates);
    }

    /// <summary>
    /// Validates a structured executable launch request before calling
    /// Process.Start(UseShellExecute = false). Refuses relative paths, UNC/network
    /// paths, device namespaces, missing files, directories, non-.exe files, and
    /// reparse points.
    /// </summary>
    public LaunchValidationResult ValidateLaunchTarget(WorkspaceTemplateSlot slot, bool globalAllowLaunch)
    {
        if (!globalAllowLaunch)
            return new LaunchValidationResult(false, null, null, "App launching is disabled in settings.");

        if (!slot.AllowLaunch)
            return new LaunchValidationResult(false, null, null, "Launch is disabled for this template slot.");

        if (string.IsNullOrWhiteSpace(slot.ExePath))
            return new LaunchValidationResult(false, null, null, "Slot has no executable path.");

        string rawExe = slot.ExePath.Trim();
        if (IsUncOrNetworkPrefix(rawExe))
            return new LaunchValidationResult(false, null, null, "UNC/network executable paths are not permitted.");

        if (ProductStorage.HasUnsupportedNamespace(rawExe))
            return new LaunchValidationResult(false, null, null, "Executable path uses an unsupported namespace.");

        if (!Path.IsPathFullyQualified(rawExe))
            return new LaunchValidationResult(false, null, null, "Executable path must be fully qualified.");

        string canonicalExe;
        try
        {
            canonicalExe = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawExe));
        }
        catch (Exception)
        {
            return new LaunchValidationResult(false, null, null, "Executable path is malformed.");
        }

        if (!HasLocalDriveRoot(canonicalExe))
            return new LaunchValidationResult(false, null, null, "Executable path must be a local drive-letter path.");

        if (!string.Equals(Path.GetExtension(canonicalExe), ".exe", StringComparison.OrdinalIgnoreCase))
            return new LaunchValidationResult(false, null, null, "Only .exe binaries are permitted for structured launching.");

        if (!_launchRuntime.FileExists(canonicalExe))
            return new LaunchValidationResult(false, null, null, "Executable file does not exist.");

        try
        {
            FileAttributes exeAttrs = _launchRuntime.GetAttributes(canonicalExe);
            if ((exeAttrs & FileAttributes.Directory) != 0)
                return new LaunchValidationResult(false, null, null, "Executable path points to a directory.");
            if ((exeAttrs & FileAttributes.ReparsePoint) != 0)
                return new LaunchValidationResult(false, null, null, "Executable path is a reparse point (refused).");
            if (ProductStorage.HasReparsePointComponent(canonicalExe, _launchRuntime.GetAttributes))
                return new LaunchValidationResult(false, null, null, "Executable path traverses a reparse point (refused).");
        }
        catch (Exception ex)
        {
            return new LaunchValidationResult(false, null, null, $"Could not verify executable attributes: {ex.Message}");
        }

        string? validatedWorkingDir = null;
        if (!string.IsNullOrWhiteSpace(slot.WorkingDirectory))
        {
            string rawDir = slot.WorkingDirectory.Trim();
            if (IsUncOrNetworkPrefix(rawDir))
                return new LaunchValidationResult(false, null, null, "UNC/network working directories are not permitted.");

            if (ProductStorage.HasUnsupportedNamespace(rawDir) || !Path.IsPathFullyQualified(rawDir))
                return new LaunchValidationResult(false, null, null, "Working directory must be a fully qualified local path.");

            string canonicalDir;
            try
            {
                canonicalDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
            }
            catch (Exception)
            {
                return new LaunchValidationResult(false, null, null, "Working directory path is malformed.");
            }

            if (!HasLocalDriveRoot(canonicalDir))
                return new LaunchValidationResult(false, null, null, "Working directory must be a local drive-letter path.");

            if (!_launchRuntime.DirectoryExists(canonicalDir))
                return new LaunchValidationResult(false, null, null, "Working directory does not exist.");

            try
            {
                if (ProductStorage.HasReparsePointComponent(canonicalDir, _launchRuntime.GetAttributes))
                    return new LaunchValidationResult(false, null, null, "Working directory traverses a reparse point (refused).");
            }
            catch (Exception ex)
            {
                return new LaunchValidationResult(false, null, null, $"Could not verify working directory: {ex.Message}");
            }

            validatedWorkingDir = canonicalDir;
        }

        return new LaunchValidationResult(true, canonicalExe, validatedWorkingDir, null);
    }

    /// <summary>
    /// Executes a restoration plan. Every candidate is revalidated through the
    /// live Shepherd capture callback immediately before attachment.
    /// </summary>
    public Task<RestoreBatchResult> ExecuteRestoreAsync(
        IReadOnlyList<RestoreItemRequest> requests,
        bool globalAllowTemplateAppLaunch,
        Func<WindowCaptureTarget, (bool Success, string? Error)> captureTarget,
        CancellationToken cancellationToken = default)
    {
        if (captureTarget == null)
            throw new ArgumentNullException(nameof(captureTarget));

        return ExecuteRestoreAsync(
            requests,
            globalAllowTemplateAppLaunch,
            (_, target) => captureTarget(target),
            cancellationToken);
    }

    /// <summary>
    /// Executes a restoration plan, passing both the <see cref="WorkspaceTemplateSlot"/>
    /// and matched <see cref="WindowCaptureTarget"/> to <paramref name="captureTarget"/>
    /// so saved slot metadata (<see cref="WorkspaceTemplateSlot.CustomLabel"/>,
    /// <see cref="WorkspaceTemplateSlot.IsPinned"/>, and <see cref="WorkspaceTemplateSlot.SlotId"/>)
    /// can be applied before reporting <see cref="RestoreItemOutcome.Attached"/>.
    /// </summary>
    public async Task<RestoreBatchResult> ExecuteRestoreAsync(
        IReadOnlyList<RestoreItemRequest> requests,
        bool globalAllowTemplateAppLaunch,
        Func<WorkspaceTemplateSlot, WindowCaptureTarget, (bool Success, string? Error)> captureTarget,
        CancellationToken cancellationToken = default)
    {
        if (requests == null)
            throw new ArgumentNullException(nameof(requests));
        if (captureTarget == null)
            throw new ArgumentNullException(nameof(captureTarget));

        var results = new List<RestoreItemResult>(requests.Count);
        var attachedHwnds = new HashSet<IntPtr>();
        var spawnGate = new object();
        int spawnCount = 0;
        bool wasCanceled = false;

        using var launchBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        launchBudgetCts.CancelAfter(_launchTimeout);

        foreach (RestoreItemRequest item in requests)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                wasCanceled = true;
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Skipped, "Canceled."));
                continue;
            }

            if (!item.IsSelected)
            {
                RestoreItemOutcome unselectedOutcome = item.InitialTier switch
                {
                    WorkspaceMatchTier.Ambiguous => RestoreItemOutcome.Ambiguous,
                    WorkspaceMatchTier.Missing => RestoreItemOutcome.Missing,
                    _ => RestoreItemOutcome.Skipped,
                };
                results.Add(new RestoreItemResult(item.Slot, unselectedOutcome, unselectedOutcome == RestoreItemOutcome.Skipped ? "Skipped by user." : unselectedOutcome.ToString()));
                continue;
            }

            if (item.SelectedTarget != null)
            {
                if (!attachedHwnds.Add(item.SelectedTarget.Hwnd))
                {
                    results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Skipped, "Window already selected for another slot."));
                    continue;
                }

                RestoreItemResult attachResult = TryAttachTarget(item.Slot, item.SelectedTarget, captureTarget);
                results.Add(attachResult);
                continue;
            }

            if (item.InitialTier == WorkspaceMatchTier.Ambiguous)
            {
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Ambiguous, "Multiple matching windows; select one to attach."));
                continue;
            }

            if (!item.LaunchIfMissing)
            {
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Missing, "Application is not running."));
                continue;
            }

            if (launchBudgetCts.IsCancellationRequested)
            {
                results.Add(new RestoreItemResult(
                    item.Slot,
                    RestoreItemOutcome.Failed,
                    "Shared launch time budget expired; skipped launching remaining missing apps."));
                continue;
            }

            // Opt-in structured bounded launch path.
            LaunchValidationResult validation = ValidateLaunchTarget(item.Slot, globalAllowTemplateAppLaunch);
            if (!validation.IsValid || validation.CanonicalExePath == null)
            {
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Refused, validation.RefusalReason ?? "Launch refused."));
                continue;
            }

            bool capExceeded = false;
            uint launchedPid = 0;
            try
            {
                lock (spawnGate)
                {
                    if (spawnCount >= MaxSpawnsPerRestoration)
                    {
                        capExceeded = true;
                    }
                    else
                    {
                        launchedPid = _launchRuntime.StartProcess(
                            validation.CanonicalExePath,
                            item.Slot.LaunchArguments ?? (IReadOnlyList<string>)Array.Empty<string>(),
                            validation.ValidatedWorkingDirectory);
                        spawnCount++;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogException($"RESTORE[launch] failed for {DiagnosticEnvironmentService.RedactPath(validation.CanonicalExePath)}", ex);
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Failed, $"Launch failed: {ex.Message}"));
                continue;
            }

            if (capExceeded)
            {
                results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Refused, $"Spawn cap of {MaxSpawnsPerRestoration} reached for this restoration."));
                continue;
            }

            _log.Log($"RESTORE[launch] started PID {launchedPid} ({spawnCount}/{MaxSpawnsPerRestoration})");

            WindowCaptureTarget? appeared;
            try
            {
                appeared = await _launchRuntime.WaitForEligibleWindowAsync(
                    launchedPid,
                    validation.CanonicalExePath,
                    item.Slot.WindowClass,
                    pid => FindEligibleWindowForPid(pid, item.Slot.WindowClass, attachedHwnds),
                    launchBudgetCts.Token);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCanceled = true;
                    results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Skipped, "Canceled while waiting for launched app (app left running)."));
                }
                else
                {
                    results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Failed, "Timed out waiting for launched app window (app left running)."));
                }
                continue;
            }

            if (appeared == null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCanceled = true;
                    results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Skipped, "Canceled while waiting for launched app (app left running)."));
                }
                else
                {
                    results.Add(new RestoreItemResult(item.Slot, RestoreItemOutcome.Failed, "Launched app did not show an eligible window within the timeout (app left running)."));
                }
                continue;
            }

            attachedHwnds.Add(appeared.Hwnd);
            RestoreItemResult launchedAttach = TryAttachTarget(item.Slot, appeared, captureTarget);
            results.Add(launchedAttach);
        }

        return new RestoreBatchResult(results, wasCanceled);
    }

    private static bool IsUncOrNetworkPrefix(string path)
        => path.Length >= 2
            && (path[0] == '\\' || path[0] == '/')
            && (path[1] == '\\' || path[1] == '/');

    private static bool HasLocalDriveRoot(string canonicalPath)
        => canonicalPath.Length >= 3
            && char.IsAsciiLetter(canonicalPath[0])
            && canonicalPath[1] == ':'
            && canonicalPath[2] == '\\';

    private WindowCaptureTarget? FindEligibleWindowForPid(uint pid, string expectedWindowClass, HashSet<IntPtr> alreadyAttached)
    {
        IReadOnlyList<WindowCaptureTarget> snapshot = SnapshotEligibleWindows();
        WindowCaptureTarget? fallback = null;
        foreach (WindowCaptureTarget candidate in snapshot)
        {
            if (candidate.ProcessId != pid || alreadyAttached.Contains(candidate.Hwnd))
                continue;
            if (!string.IsNullOrWhiteSpace(expectedWindowClass)
                && string.Equals(candidate.ClassName, expectedWindowClass, StringComparison.Ordinal))
            {
                return candidate;
            }
            fallback ??= candidate;
        }
        return fallback;
    }

    private static RestoreItemResult TryAttachTarget(
        WorkspaceTemplateSlot slot,
        WindowCaptureTarget target,
        Func<WorkspaceTemplateSlot, WindowCaptureTarget, (bool Success, string? Error)> captureTarget)
    {
        try
        {
            (bool ok, string? error) = captureTarget(slot, target);
            if (ok)
                return new RestoreItemResult(slot, RestoreItemOutcome.Attached, "Attached", target.Hwnd);

            RestoreItemOutcome outcome = ClassifyCaptureError(error);
            return new RestoreItemResult(slot, outcome, string.IsNullOrWhiteSpace(error) ? "Capture failed." : error);
        }
        catch (Exception ex)
        {
            return new RestoreItemResult(slot, RestoreItemOutcome.Failed, ex.Message);
        }
    }

    internal static RestoreItemOutcome ClassifyCaptureError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return RestoreItemOutcome.Failed;

        if (error.Contains("elevated", StringComparison.OrdinalIgnoreCase)
            || error.Contains("administrator", StringComparison.OrdinalIgnoreCase)
            || error.Contains("UIPI", StringComparison.OrdinalIgnoreCase)
            || error.Contains("TabDock window", StringComparison.OrdinalIgnoreCase)
            || error.Contains("pending-recovery", StringComparison.OrdinalIgnoreCase)
            || error.Contains("refused", StringComparison.OrdinalIgnoreCase)
            || error.Contains("disabled", StringComparison.OrdinalIgnoreCase))
        {
            return RestoreItemOutcome.Refused;
        }

        return RestoreItemOutcome.Failed;
    }
}
