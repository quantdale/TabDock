using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Owns all groups and coordinates capture/release, tab switching/reordering,
/// group close, and emergency release. Enforces the flat no-nesting rule.
/// </summary>
public sealed class GroupManager
{
    private readonly WindowShepherdService _shepherd;
    private readonly PersistenceService _persistence;
    private readonly LoggingService _log;
    private readonly HashSet<IntPtr> _ownContainerHwnds = new();
    private readonly object _lock = new();

    /// <summary>O(1) index enabling WinEventMonitor's firehose of desktop-wide events to rapidly filter captured windows (PERF25-02).</summary>
    // O(1) HWND -> owning group + member index over every group's Members
    // collection (PERF25-02). WinEventMonitor's filter consults this for EVERY
    // system-wide destroy, hide, name-change, minimize, foreground and
    // move/size event — a firehose that includes every menu and tooltip in
    // every running process — and each of App's WinEvent handlers then repeated
    // the same search with Groups.ToList() + FirstOrDefault. Both were an
    // O(groups x members) scan plus per-event allocations on the single hottest
    // path in the app; they are now one dictionary probe.
    //
    // The index is maintained from CollectionChanged rather than from the
    // mutating call sites: members are added through GroupViewModel and removed
    // through several distinct release paths, so hooking the collections is the
    // only way to make it structurally impossible for the index to drift from
    // Group.Members. UI thread only, exactly like the collections it mirrors.
    private readonly Dictionary<IntPtr, CapturedMember> _capturedIndex = new();
    private readonly Dictionary<Group, NotifyCollectionChangedEventHandler> _memberHandlers = new();
    private bool _monitoringNeeded;
    private CaptureAdmissionState _captureAdmission = new(true, "Capture admission is healthy.");

    /// <summary>An indexed captured window together with the group that owns it.</summary>
    public readonly struct CapturedMember
    {
        public CapturedMember(Group group, CapturedWindow window)
        {
            Group = group;
            Window = window;
        }

        public Group Group { get; }
        public CapturedWindow Window { get; }
    }

    /// <summary>
    /// Raised when the number of captured windows crosses between zero and
    /// non-zero. App uses it to run the out-of-process WinEvent hooks only while
    /// there is actually something to observe (PERF25-03).
    /// </summary>
    public event EventHandler? MonitoringNeededChanged;

    /// <summary>
    /// True while at least one window is captured. With no captured windows
    /// every WinEvent hook callback is guaranteed to be filtered out, so leaving
    /// the hooks installed only pays the cost of marshalling desktop-wide UI
    /// events into this process for nothing.
    /// </summary>
    public bool IsMonitoringNeeded => _capturedIndex.Count > 0;

    /// <summary>
    /// Capture admission is disabled when the lifecycle monitor has failed
    /// permanently. Existing guests are released before this becomes the
    /// steady state, so the UI cannot silently create unsupported captures.
    /// </summary>
    public bool CaptureAllowed => _captureAdmission.Allowed;

    /// <summary>The current canonical admission state, including its reason.</summary>
    public CaptureAdmissionState CaptureAdmission => _captureAdmission;

    /// <summary>Current human-readable admission reason for UI and diagnostics.</summary>
    public string CaptureAdmissionReason => _captureAdmission.Reason;

    /// <summary>Raised whenever admission or its reason changes.</summary>
    public event EventHandler<CaptureAdmissionChangedEventArgs>? CaptureAdmissionChanged;

    /// <summary>Raised when a captured member's custom label is updated or reset.</summary>
    public event EventHandler<TabCustomLabelChangedEventArgs>? TabCustomLabelChanged;

    /// <summary>Raised when a captured member's pinned state changes and its index moves.</summary>
    public event EventHandler<TabPinnedChangedEventArgs>? TabPinnedChanged;

    /// <summary>Raised when a captured member is transactionally transferred between workspaces.</summary>
    public event EventHandler<TabTransferredEventArgs>? TabTransferred;

    /// <summary>Raised when a partially published tab transfer rolls back so observers can resynchronize from the model.</summary>
    public event EventHandler<TabTransferredEventArgs>? TabTransferRolledBack;

    /// <summary>Raised after a tab transfer has fully committed and persisted, safe for post-commit reactions such as closing an emptied source shell.</summary>
    public event EventHandler<TabTransferredEventArgs>? TabTransferCompleted;

    public ObservableCollection<Group> Groups { get; } = new();

    public GroupManager(WindowShepherdService shepherd, PersistenceService persistence, LoggingService log)
    {
        _shepherd = shepherd;
        _persistence = persistence;
        _log = log;
        Groups.CollectionChanged += OnGroupsChanged;
    }

    public void RestoreState()
    {
        foreach (var group in _persistence.Load())
        {
            Groups.Add(group);
        }
    }

    public void SaveState()
    {
        _saveDebounce?.Stop();
        _persistence.Save(Groups);
    }

    public void SetCaptureAllowed(bool allowed, string reason)
    {
        string normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? allowed ? "Capture admission is healthy." : "Capture is unavailable."
            : reason.Trim();
        CaptureAdmissionState next = new(allowed, normalizedReason);
        if (_captureAdmission == next)
            return;
        _captureAdmission = next;
        _log.Log($"Capture admission {(allowed ? "enabled" : "disabled")}: {reason}");
        CaptureAdmissionChanged?.Invoke(this, new CaptureAdmissionChangedEventArgs(next));
    }

    private DispatcherTimer? _saveDebounce;

    /// <summary>
    /// Debounced SaveState: persists high-frequency layout churn ~1s after the
    /// most recent event without a disk write per intermediate drag/reorder
    /// mutation. Discrete semantic mutations use <see cref="RequestDurableSave"/>
    /// instead. UI thread only (DispatcherTimer).
    /// </summary>
    public void RequestSave()
    {
        if (_saveDebounce == null)
        {
            _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _saveDebounce.Tick += (_, _) =>
            {
                _saveDebounce!.Stop();
                _persistence.SaveAsync(Groups);
                RuntimeTelemetry.Instance.RecordStateJsonCommit();
            };
        }
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    /// <summary>
    /// Persists a completed semantic mutation immediately. High-frequency
    /// geometry/reorder activity continues to use <see cref="RequestSave"/>;
    /// capture, release, group metadata, active-tab selection, and completed
    /// reorder operations are durable boundaries that must not sit inside the
    /// one-second force-kill window.
    /// </summary>
    public void RequestDurableSave(string reason)
    {
        _saveDebounce?.Stop();
        _persistence.Save(Groups);
        RuntimeTelemetry.Instance.RecordStateJsonCommit();
        _log.Log($"Persisted semantic state change: {reason}");
    }

    public void RegisterContainerHwnd(IntPtr hwnd)
    {
        lock (_lock) { _ownContainerHwnds.Add(hwnd); }
    }

    public void UnregisterContainerHwnd(IntPtr hwnd)
    {
        lock (_lock) { _ownContainerHwnds.Remove(hwnd); }
    }

    public bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        // Own-process check outside _lock: GetWindowThreadProcessId is a cheap
        // read-only syscall and every container HWND belongs to this process.
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == NativeMethods.CurrentProcessId)
            return true;

        IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        lock (_lock)
        {
            if (_ownContainerHwnds.Contains(hwnd))
                return true;

            return root != IntPtr.Zero && _ownContainerHwnds.Contains(root);
        }
    }

    /// <summary>
    /// True if the HWND is a live captured member of any group. Works by value
    /// comparison only, so it is also valid for HWNDs that were just destroyed.
    /// Must be called on the UI thread (Groups/Members are mutated there).
    /// </summary>
    public bool IsCapturedWindow(IntPtr hwnd)
    {
        return hwnd != IntPtr.Zero && _capturedIndex.ContainsKey(hwnd);
    }

    /// <summary>
    /// Verifies a live member before a caller performs a native operation that
    /// is not owned by WindowShepherdService itself (for example WM_CLOSE).
    /// </summary>
    public bool IsCurrentCapturedWindow(CapturedWindow member)
        => _shepherd.IsCurrentCapturedWindow(member);

    /// <summary>
    /// Resolves the live member object for WinEvent correlation. Unlike an
    /// HWND-only lookup, retaining this reference lets the monitor reject a
    /// queued event if the handle was released and recycled before dispatch.
    /// </summary>
    public CapturedWindow? GetCapturedWindow(IntPtr hwnd)
        => _capturedIndex.TryGetValue(hwnd, out CapturedMember entry) ? entry.Window : null;

    /// <summary>
    /// Resolves an HWND to its captured member and owning group in one probe.
    /// An HWND can only ever be in one group (enforced by the picker's filter
    /// and by ContainerWindow.CaptureWindow), so this returns the same result
    /// the old scan-every-group loops did, without the per-event snapshot list
    /// and predicate closures those needed. UI thread only.
    /// </summary>
    public bool TryGetCapturedMember(IntPtr hwnd, [MaybeNullWhen(false)] out Group group, [MaybeNullWhen(false)] out CapturedWindow member)
    {
        if (hwnd != IntPtr.Zero && _capturedIndex.TryGetValue(hwnd, out CapturedMember entry))
        {
            group = entry.Group;
            member = entry.Window;
            return true;
        }

        group = null;
        member = null;
        return false;
    }

    #region Captured-window index (PERF25-02)

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RebuildIndex();
            return;
        }

        if (e.OldItems != null)
        {
            foreach (Group group in e.OldItems)
                DetachGroup(group);
        }
        if (e.NewItems != null)
        {
            foreach (Group group in e.NewItems)
                AttachGroup(group);
        }

        NotifyMonitoringNeeded();
    }

    private void AttachGroup(Group group)
    {
        if (_memberHandlers.ContainsKey(group))
            return;

        // One handler instance per group so the group identity is captured for
        // the index without needing a collection-to-group reverse map, and so
        // it can be unsubscribed again on removal.
        NotifyCollectionChangedEventHandler handler = (_, args) => OnMembersChanged(group, args);
        _memberHandlers[group] = handler;
        group.Members.CollectionChanged += handler;

        foreach (CapturedWindow member in group.Members)
            _capturedIndex[member.Hwnd] = new CapturedMember(group, member);
    }

    private void DetachGroup(Group group)
    {
        if (_memberHandlers.TryGetValue(group, out NotifyCollectionChangedEventHandler? handler))
        {
            group.Members.CollectionChanged -= handler;
            _memberHandlers.Remove(group);
        }

        foreach (CapturedWindow member in group.Members)
            RemoveFromIndex(member);
    }

    private void OnMembersChanged(Group group, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems?.Count > 0)
        {
            group.HasEmergencyLayoutSnapshot = false;
            if (group.PersistedTabs.Count > 0)
            {
                group.PersistedTabs.Clear();
                group.PersistedActiveIndex = 0;
            }
        }
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RebuildIndex();
            return;
        }

        // Order matters for Move/Replace, where the same instance appears in
        // both lists: remove first, then re-add.
        if (e.OldItems != null)
        {
            foreach (CapturedWindow member in e.OldItems)
                RemoveFromIndex(member);
        }
        if (e.NewItems != null)
        {
            foreach (CapturedWindow member in e.NewItems)
                _capturedIndex[member.Hwnd] = new CapturedMember(group, member);
        }

        NotifyMonitoringNeeded();
    }

    private void RemoveFromIndex(CapturedWindow member)
    {
        // Only drop the entry if it still points at THIS member. A recycled
        // HWND value re-captured into another group before the old member's
        // removal is processed must not have its live entry deleted.
        if (_capturedIndex.TryGetValue(member.Hwnd, out CapturedMember entry) && ReferenceEquals(entry.Window, member))
            _capturedIndex.Remove(member.Hwnd);
    }

    /// <summary>
    /// Full rebuild, used for the Reset notification a Clear() raises (it
    /// carries no item lists, so incremental maintenance is impossible).
    /// </summary>
    private void RebuildIndex()
    {
        foreach (KeyValuePair<Group, NotifyCollectionChangedEventHandler> pair in _memberHandlers)
            pair.Key.Members.CollectionChanged -= pair.Value;
        _memberHandlers.Clear();
        _capturedIndex.Clear();

        foreach (Group group in Groups)
            AttachGroup(group);

        NotifyMonitoringNeeded();
    }

    private void NotifyMonitoringNeeded()
    {
        bool needed = _capturedIndex.Count > 0;
        if (needed == _monitoringNeeded)
            return;
        _monitoringNeeded = needed;
        MonitoringNeededChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion

    public Group CreateGroup(string name = "Group", string accentColor = "#2196F3")
    {
        string uniqueName = EnsureUniqueGroupName(name);
        var group = new Group { Name = uniqueName, AccentColor = accentColor };
        Groups.Add(group);
        _log.Log($"Created group {group.Id} '{uniqueName}'");
        DiagnosticRuntime.Record("group.create", group: group.Id.ToString("N"), action: "create", result: "success");
        RequestDurableSave("group-created");
        return group;
    }

    /// <summary>
    /// Every visible group surface builds by Name (container menus, launcher
    /// rows), so two groups must never be created with the same name. Suffixes
    /// resolve against CURRENT names only; a later manual rename may still
    /// collide by user choice and is left alone.
    /// </summary>
    private string EnsureUniqueGroupName(string desired)
    {
        if (!NameExists(desired))
            return desired;
        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{desired} {suffix}";
            if (!NameExists(candidate))
                return candidate;
        }
    }

    private bool NameExists(string name)
        => Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));

    public void SwitchActiveTab(Group group, int index)
    {
        if (index < 0 || index >= group.Members.Count)
            return;

        // Active selection is a hot-path presentation preference, not a
        // crash-safety boundary. Avoid a synchronous durable state-file commit
        // on every click/focus transition; the capture recovery journal is the
        // safety-critical store. Also make repeated activation of the already
        // active index a true no-op.
        if (group.ActiveIndex == index)
            return;

        group.ActiveIndex = index;
        _log.Log($"Switched group {group.Id} to tab {index}");
        DiagnosticRuntime.Record("group.active-tab", group: group.Id.ToString("N"), action: "switch", result: "success",
            data: new Dictionary<string, string> { ["index"] = index.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        RequestSave();
    }

    public int MoveTab(Group group, int oldIndex, int newIndex)
    {
        if (group == null)
            return -1;
        if (oldIndex < 0 || oldIndex >= group.Members.Count)
            return -1;
        if (newIndex < 0 || newIndex >= group.Members.Count)
            return oldIndex;

        CapturedWindow item = group.Members[oldIndex];
        int pinnedCount = CountPinned(group);
        int clampedNewIndex;
        if (item.IsPinned)
        {
            if (pinnedCount <= 0)
                return oldIndex;
            clampedNewIndex = Math.Clamp(newIndex, 0, pinnedCount - 1);
        }
        else
        {
            if (pinnedCount >= group.Members.Count)
                return oldIndex;
            clampedNewIndex = Math.Clamp(newIndex, pinnedCount, group.Members.Count - 1);
        }

        if (oldIndex == clampedNewIndex)
            return oldIndex;

        CapturedWindow? activeMember = (group.ActiveIndex >= 0 && group.ActiveIndex < group.Members.Count)
            ? group.Members[group.ActiveIndex]
            : null;

        group.Members.Move(oldIndex, clampedNewIndex);

        if (activeMember != null)
        {
            int activeIdx = group.Members.IndexOf(activeMember);
            if (activeIdx >= 0)
                group.ActiveIndex = activeIdx;
        }
        else
        {
            group.ActiveIndex = clampedNewIndex;
        }

        _log.Log($"Reordered tab {oldIndex}->{clampedNewIndex} in group {group.Id}");
        DiagnosticRuntime.Record("group.reorder", group: group.Id.ToString("N"), action: "reorder", result: "success",
            data: new Dictionary<string, string>
            {
                ["oldIndex"] = oldIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["newIndex"] = clampedNewIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        RequestSave();
        return clampedNewIndex;
    }

    /// <summary>
    /// Updates or resets a captured tab's custom label. Input is trimmed;
    /// null/whitespace clears the custom label so live <see cref="CapturedWindow.OriginalTitle"/>
    /// is shown again. Persists immediately via <see cref="RequestDurableSave"/>.
    /// </summary>
    public bool SetTabCustomLabel(Group group, CapturedWindow member, string? label)
    {
        if (group == null || member == null || !group.Members.Contains(member))
            return false;

        string normalized = string.IsNullOrWhiteSpace(label) ? string.Empty : label.Trim();
        if (string.Equals(member.CustomLabel, normalized, StringComparison.Ordinal))
            return false;

        member.CustomLabel = normalized;
        _log.Log($"Updated custom label for 0x{member.Hwnd.ToInt64():X} in group {group.Id} (hasCustom={!string.IsNullOrEmpty(normalized)})");
        DiagnosticRuntime.Record("tab.rename", guest: member.Hwnd, group: group.Id.ToString("N"), action: "rename", result: "success");
        TabCustomLabelChanged?.Invoke(this, new TabCustomLabelChangedEventArgs(group, member));
        RequestDurableSave("tab-renamed");
        return true;
    }

    /// <summary>
    /// Pins or unpins a captured tab while maintaining the contiguous pinned
    /// prefix <c>[0..pinnedCount-1]</c> and preserving the active member reference.
    /// </summary>
    public bool SetTabPinned(Group group, CapturedWindow member, bool pinned)
    {
        if (group == null || member == null)
            return false;

        int currentIndex = group.Members.IndexOf(member);
        if (currentIndex < 0)
            return false;

        int pinnedBefore = CountPinned(group);
        if (member.IsPinned == pinned)
        {
            bool alreadyValid = pinned
                ? currentIndex < pinnedBefore
                : currentIndex >= pinnedBefore;
            if (alreadyValid)
                return false;
        }

        CapturedWindow? activeMember = (group.ActiveIndex >= 0 && group.ActiveIndex < group.Members.Count)
            ? group.Members[group.ActiveIndex]
            : null;

        int targetIndex;
        if (pinned)
        {
            member.IsPinned = true;
            // End of the pinned prefix: pinnedBefore is the count of previously
            // pinned members (which already sit in [0..pinnedBefore-1]).
            targetIndex = Math.Clamp(pinnedBefore, 0, group.Members.Count - 1);
            if (currentIndex < targetIndex)
                targetIndex = Math.Clamp(pinnedBefore - 1, 0, group.Members.Count - 1);
        }
        else
        {
            member.IsPinned = false;
            // First unpinned slot after the remaining pinned tabs.
            int remainingPinned = Math.Max(0, pinnedBefore - 1);
            targetIndex = Math.Clamp(remainingPinned, 0, group.Members.Count - 1);
        }

        if (currentIndex != targetIndex)
            group.Members.Move(currentIndex, targetIndex);

        if (activeMember != null)
        {
            int newActiveIndex = group.Members.IndexOf(activeMember);
            if (newActiveIndex >= 0)
                group.ActiveIndex = newActiveIndex;
        }

        _log.Log($"{(pinned ? "Pinned" : "Unpinned")} tab 0x{member.Hwnd.ToInt64():X} ({currentIndex}->{targetIndex}) in group {group.Id}");
        DiagnosticRuntime.Record("tab.pin", guest: member.Hwnd, group: group.Id.ToString("N"),
            action: pinned ? "pin" : "unpin", result: "success");
        TabPinnedChanged?.Invoke(this, new TabPinnedChangedEventArgs(group, member, currentIndex, targetIndex, pinned));
        RequestDurableSave(pinned ? "tab-pinned" : "tab-unpinned");
        return true;
    }

    /// <summary>
    /// Transactionally transfers a live captured guest between workspaces without
    /// releasing its capture token or flashing it on the desktop. Enforces
    /// single-live-owner semantics, verifies identity, exits any source split,
    /// hides the guest via Shepherd if visible (failing closed on
    /// <see cref="WindowHideOutcome.RecoveryPending"/> or stale identity), and
    /// rolls back completely on any pre-commit or presentation failure.
    /// </summary>
    public TabTransferOutcome TransferTab(
        Group source,
        Group target,
        CapturedWindow member,
        int? targetIndex = null,
        Func<CapturedWindow, bool>? prepareSourceSplitExit = null,
        Func<CapturedWindow, bool>? isVisibleInSource = null,
        Action<Group, CapturedWindow>? activateInTarget = null,
        Func<Group, CapturedWindow, bool>? prepareTargetPresentation = null,
        Action? restoreSourcePresentation = null,
        Action? rollbackTargetPresentation = null)
    {
        if (source == null || target == null || member == null || ReferenceEquals(source, target))
            return TabTransferOutcome.RejectedInvalidTarget;
        if (!Groups.Contains(source) || !Groups.Contains(target))
            return TabTransferOutcome.RejectedInvalidTarget;
        if (target.Members.Contains(member))
            return TabTransferOutcome.RejectedInvalidTarget;

        int sourceIndex = source.Members.IndexOf(member);
        if (sourceIndex < 0)
            return TabTransferOutcome.RejectedNotMember;

        if (!_shepherd.IsCurrentCapturedWindow(member))
        {
            _log.Log($"TransferTab rejected 0x{member.Hwnd.ToInt64():X}: stale or unverifiable identity.");
            DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: source.Id.ToString("N"), action: "transfer", result: "stale-identity");
            return TabTransferOutcome.RejectedStaleIdentity;
        }

        if (prepareSourceSplitExit != null)
        {
            try
            {
                if (!prepareSourceSplitExit(member))
                {
                    _log.Log($"TransferTab aborted 0x{member.Hwnd.ToInt64():X}: source split exit refused.");
                    return TabTransferOutcome.RolledBackOnError;
                }
            }
            catch (Exception ex)
            {
                _log.LogException($"TransferTab source split exit failed for 0x{member.Hwnd.ToInt64():X}", ex);
                return TabTransferOutcome.RolledBackOnError;
            }
        }

        bool shouldHide = isVisibleInSource?.Invoke(member) ?? _shepherd.IsWindowVisible(member);
        bool hidInSource = false;
        if (shouldHide)
        {
            WindowHideOutcome hideOutcome = _shepherd.Hide(member);
            if (hideOutcome == WindowHideOutcome.RecoveryPending)
            {
                _log.Log($"TransferTab refused 0x{member.Hwnd.ToInt64():X}: Hide returned RecoveryPending; source retains exclusive ownership.");
                DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: source.Id.ToString("N"), action: "transfer", result: "recovery-pending");
                return TabTransferOutcome.RejectedRecoveryPending;
            }
            if (hideOutcome == WindowHideOutcome.TargetGoneOrRecycled)
            {
                _log.Log($"TransferTab refused 0x{member.Hwnd.ToInt64():X}: Hide reported stale/recycled identity.");
                DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: source.Id.ToString("N"), action: "transfer", result: "stale-identity");
                return TabTransferOutcome.RejectedStaleIdentity;
            }
            hidInSource = true;
        }

        bool preparedTarget = false;
        if (prepareTargetPresentation != null)
        {
            try
            {
                if (!prepareTargetPresentation(target, member))
                {
                    _log.Log($"TransferTab refused 0x{member.Hwnd.ToInt64():X}: target presentation preparation refused fail-closed.");
                    DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: target.Id.ToString("N"), action: "transfer", result: "target-presentation-refused");
                    if (hidInSource)
                        InvokeTransferCleanupGuarded(restoreSourcePresentation, "restoreSourcePresentation", member.Hwnd);
                    return TabTransferOutcome.RejectedRecoveryPending;
                }
                preparedTarget = true;
            }
            catch (Exception ex)
            {
                _log.LogException($"TransferTab target presentation preparation failed for 0x{member.Hwnd.ToInt64():X}", ex);
                if (hidInSource)
                    InvokeTransferCleanupGuarded(restoreSourcePresentation, "restoreSourcePresentation", member.Hwnd);
                return TabTransferOutcome.RolledBackOnError;
            }
        }

        // Re-check source index in case split-exit adjusted membership.
        sourceIndex = source.Members.IndexOf(member);
        if (sourceIndex < 0)
        {
            if (preparedTarget)
                InvokeTransferCleanupGuarded(rollbackTargetPresentation, "rollbackTargetPresentation", member.Hwnd);
            if (hidInSource)
                InvokeTransferCleanupGuarded(restoreSourcePresentation, "restoreSourcePresentation", member.Hwnd);
            return TabTransferOutcome.RejectedNotMember;
        }

        CapturedWindow? sourceActiveMember = (source.ActiveIndex >= 0 && source.ActiveIndex < source.Members.Count)
            ? source.Members[source.ActiveIndex]
            : null;
        CapturedWindow? targetActiveMember = (target.ActiveIndex >= 0 && target.ActiveIndex < target.Members.Count)
            ? target.Members[target.ActiveIndex]
            : null;

        int targetPinnedCount = CountPinned(target);
        int insertIndex = member.IsPinned
            ? Math.Clamp(targetIndex ?? targetPinnedCount, 0, targetPinnedCount)
            : Math.Clamp(targetIndex ?? target.Members.Count, targetPinnedCount, target.Members.Count);

        bool removedFromSource = false;
        bool insertedIntoTarget = false;
        var transferArgs = new TabTransferredEventArgs(source, target, member, sourceIndex, insertIndex);

        try
        {
            source.Members.RemoveAt(sourceIndex);
            removedFromSource = true;

            if (source.Members.Count == 0)
            {
                source.ActiveIndex = -1;
            }
            else if (sourceActiveMember != null && !ReferenceEquals(sourceActiveMember, member))
            {
                int idx = source.Members.IndexOf(sourceActiveMember);
                source.ActiveIndex = idx >= 0 ? idx : Math.Min(sourceIndex, source.Members.Count - 1);
            }
            else
            {
                source.ActiveIndex = Math.Min(sourceIndex, source.Members.Count - 1);
            }

            target.Members.Insert(insertIndex, member);
            insertedIntoTarget = true;
            target.ActiveIndex = insertIndex;

            TabTransferred?.Invoke(this, transferArgs);
            activateInTarget?.Invoke(target, member);
        }
        catch (Exception ex)
        {
            _log.LogException($"TransferTab rolled back for 0x{member.Hwnd.ToInt64():X}", ex);

            if (insertedIntoTarget && target.Members.Contains(member))
                target.Members.Remove(member);

            if (targetActiveMember != null)
            {
                int tIdx = target.Members.IndexOf(targetActiveMember);
                target.ActiveIndex = tIdx >= 0 ? tIdx : Math.Min(target.ActiveIndex, target.Members.Count - 1);
            }
            else if (target.Members.Count == 0)
            {
                target.ActiveIndex = -1;
            }

            if (removedFromSource && !source.Members.Contains(member))
            {
                int restoreIndex = Math.Clamp(sourceIndex, 0, source.Members.Count);
                source.Members.Insert(restoreIndex, member);
            }

            if (sourceActiveMember != null)
            {
                int sIdx = source.Members.IndexOf(sourceActiveMember);
                if (sIdx >= 0)
                    source.ActiveIndex = sIdx;
            }

            InvokeTransferObserversGuarded(TabTransferRolledBack, transferArgs, "TabTransferRolledBack");
            InvokeTransferCleanupGuarded(rollbackTargetPresentation, "rollbackTargetPresentation", member.Hwnd);
            InvokeTransferCleanupGuarded(restoreSourcePresentation, "restoreSourcePresentation", member.Hwnd);
            DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: source.Id.ToString("N"), action: "transfer", result: "rolled-back");
            return TabTransferOutcome.RolledBackOnError;
        }

        _log.Log($"Transferred tab 0x{member.Hwnd.ToInt64():X} from group {source.Id} to group {target.Id} at index {insertIndex}");
        DiagnosticRuntime.Record("tab.transfer", guest: member.Hwnd, group: target.Id.ToString("N"), action: "transfer", result: "success");
        RequestDurableSave("tab-transferred");
        InvokeTransferObserversGuarded(TabTransferCompleted, transferArgs, "TabTransferCompleted");
        return TabTransferOutcome.Succeeded;
    }

    private void InvokeTransferCleanupGuarded(Action? callback, string callbackName, IntPtr hwnd)
    {
        if (callback == null)
            return;
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            _log.LogException($"{callbackName} threw for 0x{hwnd.ToInt64():X}", ex);
        }
    }

    private void InvokeTransferObserversGuarded(
        EventHandler<TabTransferredEventArgs>? handlers,
        TabTransferredEventArgs args,
        string eventName)
    {
        if (handlers == null)
            return;
        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<TabTransferredEventArgs>)d).Invoke(this, args);
            }
            catch (Exception ex)
            {
                _log.LogException($"{eventName} observer threw for 0x{args.Member.Hwnd.ToInt64():X}", ex);
            }
        }
    }

    public static int CountPinned(Group group)
    {
        int count = 0;
        foreach (CapturedWindow member in group.Members)
        {
            if (member.IsPinned)
                count++;
        }
        return count;
    }

    public void CommitReorder(string reason = "reorder-completed")
    {
        RequestDurableSave(reason);
    }

    public WindowReleaseOutcome ReleaseTab(Group group, int index, bool show = true, bool requestSave = true)
    {
        if (index < 0 || index >= group.Members.Count)
            return WindowReleaseOutcome.TargetGoneOrRecycled;

        var cw = group.Members[index];
        int activeIndex = group.ActiveIndex;
        WindowReleaseOutcome outcome = _shepherd.Release(cw, show);
        if (outcome == WindowReleaseOutcome.RecoveryPending)
        {
            _log.Log($"Release retained tab {index} in group {group.Id}: native recovery is pending and journal evidence was preserved.");
            DiagnosticRuntime.Record("guest.release", guest: cw.Hwnd, group: group.Id.ToString("N"), action: "release", result: "recovery-pending");
            return outcome;
        }

        // WindowShepherdService verifies and completes the native transaction
        // before this collection mutation. An unverifiable identity therefore
        // cannot produce a detached logical member with no recovery evidence.
        group.Members.RemoveAt(index);

        // ActiveIndex is positional, and removing a member does not re-run its
        // setter, so releasing a tab AHEAD of the active one shifts the active
        // member down a slot while the index stays put — silently renaming the
        // active tab to its neighbour. Follow the member instead. Only when the
        // active member itself was the one released does the index have to move,
        // clamped for the released-the-last-tab case.
        if (index < activeIndex)
            group.ActiveIndex = activeIndex - 1;
        else if (group.ActiveIndex >= group.Members.Count)
            group.ActiveIndex = group.Members.Count - 1;

        _log.Log($"Released tab {index} from group {group.Id}");
        DiagnosticRuntime.Record("guest.release", guest: cw.Hwnd, group: group.Id.ToString("N"), action: "release", result: "success");
        if (requestSave)
            RequestDurableSave("tab-released");
        return outcome;
    }

    /// <summary>
    /// Releases a specific captured member back to standalone by reference.
    /// Callers that hold a <see cref="CapturedWindow"/> (e.g. WinEvent-driven
    /// teardown) would otherwise have to re-derive the positional index from
    /// <see cref="Group.Members"/> themselves — a lookup that lived in two
    /// different collections across two call paths before this method existed.
    /// </summary>
    public WindowReleaseOutcome ReleaseMember(Group group, CapturedWindow member, bool show = true)
    {
        int index = group.Members.IndexOf(member);
        if (index >= 0)
            return ReleaseTab(group, index, show);
        return WindowReleaseOutcome.TargetGoneOrRecycled;
    }

    public bool CloseGroup(Group group)
    {
        // Release in reverse so indices stay stable.
        bool allReleased = true;
        for (int index = group.Members.Count - 1; index >= 0; index--)
        {
            WindowReleaseOutcome outcome = ReleaseTab(group, index, show: true, requestSave: false);
            if (outcome == WindowReleaseOutcome.RecoveryPending)
            {
                allReleased = false;
                // Keep the pending member in the collection and move on to
                // older members. One uncertain guest must not prevent safe
                // cleanup of the others or cause an infinite retry loop.
            }
        }

        if (allReleased && Groups.Contains(group))
            Groups.Remove(group);

        _log.Log(allReleased
            ? $"Closed group {group.Id}"
            : $"Close group {group.Id} retained one or more members pending native recovery.");
        DiagnosticRuntime.Record("group.close", group: group.Id.ToString("N"), action: "close",
            result: allReleased ? "success" : "recovery-pending");
        RequestDurableSave(allReleased ? "group-closed" : "group-close-recovery-pending");
        return allReleased;
    }

    public void RemoveGroup(Group group)
    {
        if (Groups.Contains(group))
        {
            Groups.Remove(group);
            RequestDurableSave("group-deleted");
        }
    }

    public void EmergencyReleaseAll()
    {
        _log.Log("EMERGENCY RELEASE: releasing all captured windows.");
        try
        {
            foreach (var group in Groups.ToList())
            {
                CaptureEmergencyLayoutIntent(group);
                for (int i = group.Members.Count - 1; i >= 0; i--)
                {
                    CapturedWindow cw = group.Members[i];
                    try
                    {
                        WindowReleaseOutcome outcome = ReleaseTab(group, i, show: true, requestSave: false);
                        if (outcome == WindowReleaseOutcome.RecoveryPending)
                            _log.Log($"EmergencyReleaseAll retained 0x{cw.Hwnd.ToInt64():X} in group {group.Id}: recovery pending.");
                    }
                    catch (Exception ex)
                    {
                        _log.LogException("EmergencyReleaseAll", ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogException("EmergencyReleaseAll enumeration", ex);
        }

        // One durable save for the whole sweep instead of one synchronous
        // state write per released member during shutdown paths.
        RequestDurableSave("emergency-release-all");
    }

    /// <summary>
    /// Converts the currently live members into persisted layout intent and
    /// removes them from the captured index. Session-ending can be cancelled
    /// after the emergency release; leaving the members in the model would
    /// make the UI claim that released windows were still captured, while
    /// clearing them without copying their metadata would make a later save
    /// erase the state that was written just before the release.
    /// </summary>
    public void ClearCapturedMembersAfterSessionEnding()
    {
        foreach (Group group in Groups.ToList())
        {
            if (group.Members.Count == 0)
                continue;

            CaptureEmergencyLayoutIntent(group);
            group.Members.Clear();
        }
    }

    private static void CaptureEmergencyLayoutIntent(Group group)
    {
        if (group.HasEmergencyLayoutSnapshot || group.Members.Count == 0)
            return;
        group.PersistedTabs.Clear();
        foreach (CapturedWindow member in group.Members)
        {
            group.PersistedTabs.Add(new PersistedTabMetadata
            {
                TabId = member.TabId,
                IsPinned = member.IsPinned,
                ExePath = member.ExePath,
                OriginalTitle = member.OriginalTitle,
                CustomLabel = member.CustomLabel,
                TemplateSlotId = member.TemplateSlotId,
                Left = member.OriginalBounds.left,
                Top = member.OriginalBounds.top,
                Right = member.OriginalBounds.right,
                Bottom = member.OriginalBounds.bottom,
                WasMaximized = member.WasMaximized,
            });
        }
        group.PersistedActiveIndex = group.ActiveIndex;
        group.HasEmergencyLayoutSnapshot = true;
    }
}

public enum TabTransferOutcome
{
    Succeeded,
    RejectedInvalidTarget,
    RejectedNotMember,
    RejectedStaleIdentity,
    RejectedRecoveryPending,
    RolledBackOnError,
}

public sealed class TabCustomLabelChangedEventArgs : EventArgs
{
    public TabCustomLabelChangedEventArgs(Group group, CapturedWindow member)
    {
        Group = group;
        Member = member;
    }

    public Group Group { get; }
    public CapturedWindow Member { get; }
}

public sealed class TabPinnedChangedEventArgs : EventArgs
{
    public TabPinnedChangedEventArgs(Group group, CapturedWindow member, int oldIndex, int newIndex, bool isPinned)
    {
        Group = group;
        Member = member;
        OldIndex = oldIndex;
        NewIndex = newIndex;
        IsPinned = isPinned;
    }

    public Group Group { get; }
    public CapturedWindow Member { get; }
    public int OldIndex { get; }
    public int NewIndex { get; }
    public bool IsPinned { get; }
}

public sealed class TabTransferredEventArgs : EventArgs
{
    public TabTransferredEventArgs(Group source, Group target, CapturedWindow member, int sourceIndex, int targetIndex)
    {
        Source = source;
        Target = target;
        Member = member;
        SourceIndex = sourceIndex;
        TargetIndex = targetIndex;
    }

    public Group Source { get; }
    public Group Target { get; }
    public CapturedWindow Member { get; }
    public int SourceIndex { get; }
    public int TargetIndex { get; }
}
