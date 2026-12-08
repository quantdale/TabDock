using System;
using System.Collections.Generic;
using System.Linq;
using TabDock.Models;

namespace TabDock.Services;

public sealed record RuleEvaluationResult(
    WorkspaceRule? MatchedRule,
    WorkspaceRuleDecision Decision,
    string Reason);

public enum WorkspaceRuleDecision
{
    IgnoredDisabled,
    IgnoredExcluded,
    IgnoredElevatedOrSystem,
    IgnoredAlreadyCaptured,
    IgnoredNoMatch,
    Suggest,
    AutoGroup,
}

/// <summary>
/// Injectable seam for the optional desktop EVENT_OBJECT_SHOW hook used ONLY
/// when EnableAutoGroupRules is true, not paused, and at least one rule is
/// enabled. Tests inject a fake host to prove zero hooks are installed when
/// disabled/paused.
/// </summary>
internal interface IRuleWinEventHookHost : IDisposable
{
    bool IsInstalled { get; }
    bool Install(Action<IntPtr> onWindowShown);
    void Uninstall();
}

internal sealed class NativeRuleWinEventHookHost : IRuleWinEventHookHost
{
    private IntPtr _hook;
    private NativeMethods.WinEventProc? _callback;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public bool Install(Action<IntPtr> onWindowShown)
    {
        if (_hook != IntPtr.Zero)
            return true;

        _callback = (_, eventType, hwnd, idObject, idChild, _, _) =>
        {
            if (eventType == NativeMethods.EVENT_OBJECT_SHOW
                && idObject == NativeMethods.OBJID_WINDOW
                && idChild == NativeMethods.CHILDID_SELF
                && hwnd != IntPtr.Zero)
            {
                onWindowShown(hwnd);
            }
        };

        _hook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_SHOW,
            IntPtr.Zero,
            _callback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        if (_hook == IntPtr.Zero)
        {
            _callback = null;
            return false;
        }
        return true;
    }

    public void Uninstall()
    {
        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
            _callback = null;
        }
    }

    public void Dispose() => Uninstall();
}

/// <summary>
/// Optional workspace rule engine (default OFF).
/// - Installs ZERO WinEvent hooks when EnableAutoGroupRules is false, paused,
///   or no rules are enabled.
/// - Per-rule Suggest (default) or AutoGroup (explicit opt-in).
/// - Maintains a per-session "deliberately detached / closed" exclusion set
///   and loop-prevention cache so manually detached/closed apps are never
///   silently re-captured.
/// - Refuses elevated, system/shell, own-process, and already-captured windows.
/// </summary>
public sealed class WorkspaceRuleEngine : IDisposable
{
    private static readonly HashSet<string> SystemShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "DV2ControlHost",
        "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow",
        "ForegroundStaging",
    };

    private readonly LoggingService _log;
    private readonly IRuleWinEventHookHost _hookHost;
    private readonly Func<IntPtr, bool> _isOwnOrCaptured;
    private readonly Func<uint, bool> _isElevatedOrIndeterminate;
    private readonly Func<IntPtr, bool> _isEligibleTopLevelWindow;
    private readonly object _gate = new();

    private readonly HashSet<IntPtr> _excludedHwnds = new();
    private readonly HashSet<(uint Pid, string ExePath)> _excludedProcessInstances = new();
    private readonly HashSet<(string ExePath, string WindowClass)> _excludedAppClasses = new();
    private readonly HashSet<IntPtr> _handledHwnds = new();

    private List<WorkspaceRule> _rules = new();
    private bool _globalEnabled;
    private bool _isPaused;
    private bool _disposed;

    public bool IsGlobalEnabled
    {
        get { lock (_gate) return _globalEnabled; }
    }

    public bool IsPaused
    {
        get { lock (_gate) return _isPaused; }
    }

    public bool IsHookInstalled => _hookHost.IsInstalled;

    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? SuggestionRaised;
    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? AutoGroupRequested;

    public WorkspaceRuleEngine(
        GroupManager manager,
        LoggingService log)
        : this(
            log,
            new NativeRuleWinEventHookHost(),
            hwnd => manager.IsOwnWindow(hwnd) || manager.IsCapturedWindow(hwnd),
            pid =>
            {
                bool ok = NativeMethods.IsProcessElevated(pid, out bool elevated, out _);
                if (!ok)
                    return true; // Fail closed on indeterminate elevation.
                if (!elevated)
                    return false;
                NativeMethods.IsCurrentProcessElevated(out bool selfElevated);
                return !selfElevated;
            },
            IsEligibleTopLevelWindow)
    {
    }

    internal WorkspaceRuleEngine(
        LoggingService log,
        IRuleWinEventHookHost hookHost,
        Func<IntPtr, bool> isOwnOrCaptured,
        Func<uint, bool> isElevatedOrIndeterminate,
        Func<IntPtr, bool>? isEligibleTopLevelWindow = null)
    {
        _log = log;
        _hookHost = hookHost;
        _isOwnOrCaptured = isOwnOrCaptured;
        _isElevatedOrIndeterminate = isElevatedOrIndeterminate;
        _isEligibleTopLevelWindow = isEligibleTopLevelWindow ?? IsEligibleTopLevelWindow;
    }

    /// <summary>
    /// Enforces strict top-level window eligibility matching
    /// <c>CapturePickerViewModel</c>: root top-level HWND (no <c>WS_CHILD</c>),
    /// visible, non-toolwindow, non-cloaked, non-shell, with non-empty title
    /// and valid owning process/thread.
    /// </summary>
    public static bool IsEligibleTopLevelWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return false;

        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd)
            return false;

        long style = (long)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE);
        if ((style & NativeMethods.WS_CHILD) != 0)
            return false;

        if (!NativeMethods.IsWindowVisible(hwnd))
            return false;

        long exStyle = (long)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            return false;

        string? title = NativeMethods.GetWindowTextString(hwnd);
        if (string.IsNullOrWhiteSpace(title))
            return false;

        string? className = NativeMethods.GetClassNameString(hwnd);
        if (string.IsNullOrEmpty(className) || SystemShellClasses.Contains(className))
            return false;

        int dwmHr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out bool cloaked, sizeof(uint));
        if (dwmHr == 0 && cloaked)
            return false;

        uint tid = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 && tid != 0;
    }

    internal static bool EvaluateTopLevelEligibility(
        bool isWindow,
        bool isRoot,
        long style,
        bool isVisible,
        long exStyle,
        int dwmHr,
        bool isCloaked,
        string? title,
        string? className,
        uint processId,
        uint threadId)
    {
        if (!isWindow || !isRoot)
            return false;
        if ((style & NativeMethods.WS_CHILD) != 0)
            return false;
        if (!isVisible)
            return false;
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            return false;
        if (dwmHr == 0 && isCloaked)
            return false;
        if (string.IsNullOrWhiteSpace(title))
            return false;
        if (string.IsNullOrEmpty(className) || SystemShellClasses.Contains(className))
            return false;
        return processId != 0 && threadId != 0;
    }

    public void Configure(bool globalEnabled, IReadOnlyList<WorkspaceRule> rules)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _globalEnabled = globalEnabled;
            _rules = rules?.Select(r => r.Clone()).ToList() ?? new List<WorkspaceRule>();
            SyncHookStateLocked();
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_disposed || _isPaused == paused)
                return;
            _isPaused = paused;
            SyncHookStateLocked();
        }
    }

    /// <summary>
    /// Records a window that the user deliberately detached or closed so this
    /// session will never silently re-capture or re-suggest it.
    /// </summary>
    public void RecordManualDetachOrClose(IntPtr hwnd, uint pid, string? exePath)
    {
        lock (_gate)
        {
            if (hwnd != IntPtr.Zero)
                _excludedHwnds.Add(hwnd);
            if (pid != 0 && !string.IsNullOrWhiteSpace(exePath))
                _excludedProcessInstances.Add((pid, WorkspaceWindowMatcher.NormalizeExePath(exePath)));
        }
    }

    /// <summary>
    /// Records an application executable + window class that the user
    /// deliberately detached, closed, or dismissed from a rule suggestion so
    /// this session will not re-capture or re-suggest it.
    /// </summary>
    public void RecordManualDetachOrClose(string? exePath, string? windowClass)
    {
        string normalizedExe = WorkspaceWindowMatcher.NormalizeExePath(exePath);
        string normalizedClass = string.IsNullOrWhiteSpace(windowClass) ? string.Empty : windowClass.Trim();
        if (normalizedExe.Length == 0 && normalizedClass.Length == 0)
            return;

        lock (_gate)
        {
            _excludedAppClasses.Add((normalizedExe, normalizedClass));
        }
    }

    public bool IsExcluded(IntPtr hwnd, uint pid, string? exePath, string? windowClass = null)
    {
        lock (_gate)
        {
            if (hwnd != IntPtr.Zero && _excludedHwnds.Contains(hwnd))
                return true;
            string normalizedExe = WorkspaceWindowMatcher.NormalizeExePath(exePath);
            if (pid != 0 && normalizedExe.Length > 0 && _excludedProcessInstances.Contains((pid, normalizedExe)))
                return true;
            return IsExcludedByAppClassLocked(normalizedExe, windowClass);
        }
    }

    private bool IsExcludedByAppClassLocked(string normalizedExe, string? windowClass)
    {
        if (_excludedAppClasses.Count == 0)
            return false;

        string normalizedClass = string.IsNullOrWhiteSpace(windowClass) ? string.Empty : windowClass.Trim();
        if (normalizedExe.Length > 0 && normalizedClass.Length > 0
            && _excludedAppClasses.Contains((normalizedExe, normalizedClass)))
        {
            return true;
        }
        if (normalizedExe.Length > 0 && _excludedAppClasses.Contains((normalizedExe, string.Empty)))
            return true;
        if (normalizedClass.Length > 0 && _excludedAppClasses.Contains((string.Empty, normalizedClass)))
            return true;
        return false;
    }

    public RuleEvaluationResult EvaluateCandidate(WindowCaptureTarget candidate)
    {
        if (candidate == null || candidate.Hwnd == IntPtr.Zero)
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredNoMatch, "Invalid candidate.");

        WorkspaceRule[] activeRules;
        lock (_gate)
        {
            if (_disposed || !_globalEnabled || _isPaused)
                return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredDisabled, "Workspace rules are disabled or paused.");

            if (_excludedHwnds.Contains(candidate.Hwnd))
                return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredExcluded, "Window was deliberately detached or closed in this session.");

            string normalizedCandidateExe = WorkspaceWindowMatcher.NormalizeExePath(candidate.ExePath);
            if (candidate.ProcessId != 0
                && normalizedCandidateExe.Length > 0
                && _excludedProcessInstances.Contains((candidate.ProcessId, normalizedCandidateExe)))
            {
                return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredExcluded, "Application instance was deliberately detached or closed in this session.");
            }

            if (IsExcludedByAppClassLocked(normalizedCandidateExe, candidate.ClassName))
                return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredExcluded, "Application was deliberately detached, closed, or dismissed in this session.");

            if (_handledHwnds.Contains(candidate.Hwnd))
                return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredExcluded, "Window already processed by rule engine (loop prevention).");

            activeRules = _rules.Where(r => r.Enabled).ToArray();
        }

        if (activeRules.Length == 0)
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredDisabled, "No enabled rules.");

        if (_isOwnOrCaptured(candidate.Hwnd))
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredAlreadyCaptured, "Window is owned by TabDock or already captured.");

        if (!_isEligibleTopLevelWindow(candidate.Hwnd))
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredNoMatch, "Window is not an eligible top-level window.");

        if (SystemShellClasses.Contains(candidate.ClassName))
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredElevatedOrSystem, "System shell window is ineligible.");

        if (candidate.ProcessId == 0 || _isElevatedOrIndeterminate(candidate.ProcessId))
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredElevatedOrSystem, "Elevated or indeterminate-privilege window is ineligible.");

        string candidateExe = WorkspaceWindowMatcher.NormalizeExePath(candidate.ExePath);
        WorkspaceRule? matched = null;
        foreach (WorkspaceRule rule in activeRules)
        {
            if (MatchesRule(rule, candidate, candidateExe))
            {
                matched = rule;
                break;
            }
        }

        if (matched == null)
            return new RuleEvaluationResult(null, WorkspaceRuleDecision.IgnoredNoMatch, "No rule matched.");

        lock (_gate)
            _handledHwnds.Add(candidate.Hwnd);

        if (matched.Mode == WorkspaceRuleMode.AutoGroup)
        {
            AutoGroupRequested?.Invoke(this, (matched.Clone(), candidate));
            return new RuleEvaluationResult(matched.Clone(), WorkspaceRuleDecision.AutoGroup, $"Matched AutoGroup rule '{matched.Name}'.");
        }

        SuggestionRaised?.Invoke(this, (matched.Clone(), candidate));
        return new RuleEvaluationResult(matched.Clone(), WorkspaceRuleDecision.Suggest, $"Matched Suggest rule '{matched.Name}'.");
    }

    private static bool MatchesRule(WorkspaceRule rule, WindowCaptureTarget candidate, string candidateNormalizedExe)
    {
        bool hasAnyPredicate = false;

        if (!string.IsNullOrWhiteSpace(rule.ExePath))
        {
            hasAnyPredicate = true;
            string ruleExe = WorkspaceWindowMatcher.NormalizeExePath(rule.ExePath);
            bool exactPath = string.Equals(ruleExe, candidateNormalizedExe, StringComparison.OrdinalIgnoreCase);
            bool fileNameOnly = !rule.ExePath.Contains('\\') && !rule.ExePath.Contains('/')
                && string.Equals(rule.ExePath.Trim(), System.IO.Path.GetFileName(candidateNormalizedExe), StringComparison.OrdinalIgnoreCase);
            if (!exactPath && !fileNameOnly)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.WindowClass))
        {
            hasAnyPredicate = true;
            if (!string.Equals(rule.WindowClass.Trim(), candidate.ClassName, StringComparison.Ordinal))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.TitleContains))
        {
            hasAnyPredicate = true;
            if (string.IsNullOrWhiteSpace(candidate.Title)
                || !candidate.Title.Contains(rule.TitleContains.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return hasAnyPredicate;
    }

    private void SyncHookStateLocked()
    {
        bool shouldInstall = !_disposed && _globalEnabled && !_isPaused && _rules.Any(r => r.Enabled);
        if (shouldInstall)
        {
            if (!_hookHost.IsInstalled)
            {
                bool ok = _hookHost.Install(OnNativeWindowShown);
                _log.Log(ok
                    ? "RULES[hook] Installed optional EVENT_OBJECT_SHOW rule hook."
                    : "RULES[hook] Failed to install optional EVENT_OBJECT_SHOW rule hook.");
            }
        }
        else if (_hookHost.IsInstalled)
        {
            _hookHost.Uninstall();
            _log.Log("RULES[hook] Uninstalled optional EVENT_OBJECT_SHOW rule hook (disabled/paused/no active rules).");
        }
    }

    private void OnNativeWindowShown(IntPtr hwnd)
    {
        // Native callback stays lightweight: reject own/captured and
        // non-top-level/child/tool/cloaked windows before resolving process
        // metadata or evaluating rules.
        if (_isOwnOrCaptured(hwnd))
            return;
        if (!_isEligibleTopLevelWindow(hwnd))
            return;
        uint tid = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || tid == 0)
            return;
        string? className = NativeMethods.GetClassNameString(hwnd);
        if (string.IsNullOrEmpty(className) || SystemShellClasses.Contains(className))
            return;
        string? title = NativeMethods.GetWindowTextString(hwnd);
        if (string.IsNullOrWhiteSpace(title))
            return;
        string? exe = NativeMethods.GetProcessImagePath(pid);
        if (string.IsNullOrWhiteSpace(exe))
            return;
        long start = NativeMethods.GetProcessStartTimeUtcTicks(pid);
        if (start == 0)
            return;

        EvaluateCandidate(new WindowCaptureTarget(hwnd, pid, className, title, exe)
        {
            WindowThreadId = tid,
            ProcessStartTimeUtcTicks = start,
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _hookHost.Dispose();
        }
    }
}
