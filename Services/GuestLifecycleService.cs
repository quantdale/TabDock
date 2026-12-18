using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using TabDock.Models;
using TabDock.Views;

namespace TabDock.Services;

/// <summary>
/// Owns every reaction to <see cref="WinEventMonitor"/>'s captured-guest events
/// (destroy, hide, minimize, move/size, foreground, name change) and the
/// teardown they trigger. This is the single place where a WinEvent is
/// resolved to a captured member and turned into a decision; App wires the
/// module in with one <see cref="Attach"/> call and otherwise stays out of
/// the event path.
///
/// The container registry is injected as the live dictionary App maintains
/// (there is exactly one container implementation — a WPF window — so no
/// interface seam earns its keep; the coupling is the same one App had, just
/// concentrated here with the policy that uses it).
/// </summary>
public sealed class GuestLifecycleService
{
    private readonly GroupManager _groups;
    private readonly Dictionary<Guid, ContainerWindow> _containers;
    private readonly LoggingService _log;
    private readonly GuestHideProvenance _hideProvenance;

    // Debounces EVENT_OBJECT_NAMECHANGE storms (see DebounceNameChanged).
    private readonly Dictionary<IntPtr, (DispatcherTimer Timer, CapturedWindow Member)> _nameChangeDebounce = new();
    private readonly Dictionary<IntPtr, (DispatcherTimer Timer, CapturedWindow Member)> _minimizeHideDebounce = new();

    // Coalesces foreground/reorder/move-size-END "presentation repair" events
    // per HWND per dispatcher turn. A rapid burst (alt-tab storm, dragging
    // another window, container drag) collapses to at most ONE
    // PairZOrderBehindGuest / NoteGuestMoveSize per HWND instead of one per
    // native event. DESTROY/HIDE/minimize lifecycle events are handled
    // immediately and are never coalesced (correctness must not be dropped).
    [Flags]
    private enum RepairKind
    {
        Pair = 1,
        MoveSizeEnd = 2,
        LocationDrift = 4,
    }

    private readonly Dictionary<IntPtr, (CapturedWindow Member, RepairKind Kind)> _pendingRepair = new();
    private bool _repairScheduled;

    public GuestLifecycleService(GroupManager groups, Dictionary<Guid, ContainerWindow> containers, LoggingService log,
        GuestHideProvenance? hideProvenance = null)
    {
        _groups = groups;
        _containers = containers;
        _log = log;
        _hideProvenance = hideProvenance ?? new GuestHideProvenance();
    }

    /// <summary>
    /// Subscribes every WinEventMonitor event to its handler. Call once, on
    /// the UI thread, before the monitor is started.
    ///
    /// Every handler resolves the event's HWND through
    /// GroupManager.TryGetCapturedMember: one dictionary probe instead of the
    /// Groups.ToList() snapshot plus per-group FirstOrDefault scan these used
    /// to run per event (PERF25-02). The snapshot existed to survive a
    /// handler mutating Groups mid-iteration; a single lookup never iterates
    /// Groups at all, so that hazard is gone rather than merely guarded — and
    /// the result is identical, because an HWND can only be in one group.
    /// </summary>
    public void Attach(WinEventMonitor monitor)
    {
        monitor.WindowDestroyed += (_, args) => OnWindowDestroyed(args.Hwnd);
        monitor.WindowHidden += (_, args) => OnWindowHidden(args.Hwnd, args.VisibleAtCallback, args.EventTime);
        monitor.WindowMinimized += (_, args) => OnWindowMinimized(args.Hwnd, args.EventTime);
        monitor.WindowMoveSizeStarted += (_, args) => OnGuestMoveSize(args.Hwnd, started: true);
        monitor.WindowMoveSizeEnded += (_, args) => OnGuestMoveSize(args.Hwnd, started: false);
        monitor.WindowForegroundChanged += OnForegroundChanged;
        monitor.UncapturedForegroundChanged += OnUncapturedForegroundChanged;
        monitor.WindowZOrderChanged += OnZOrderChanged;
        monitor.WindowNameChanged += (_, args) => DebounceNameChanged(args.Hwnd);
        monitor.WindowLocationChanged += (_, args) => OnLocationChanged(args.Hwnd);
    }

    private void OnWindowDestroyed(IntPtr hwnd)
    {
        StopMinimizeHideProbe(hwnd);
        if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match))
            return;

        _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} destroyed; removing its tab.");
        RemoveDeadMember(group, match, show: true);
    }

    /// <summary>
    /// Returns true when <paramref name="match"/> is currently presented as a
    /// visible guest — either as any member of an active multi-pane layout
    /// (2..4 panes) or as the active single tab of <paramref name="group"/>.
    /// </summary>
    internal static bool IsMemberPresented(
        Group group,
        CapturedWindow match,
        Func<CapturedWindow, bool>? isInMultiPaneLayout)
    {
        if (match == null || group == null)
            return false;
        if (isInMultiPaneLayout != null && isInMultiPaneLayout(match))
            return true;
        return group.ActiveIndex >= 0
            && group.ActiveIndex < group.Members.Count
            && ReferenceEquals(group.Members[group.ActiveIndex], match);
    }

    private static bool IsMemberPresented(Group group, CapturedWindow match, ContainerWindow? container)
        => IsMemberPresented(group, match, container != null ? container.IsInSplit : null);
    private void OnWindowHidden(IntPtr hwnd, bool? visibleAtCallback, uint eventTime)
    {
        StopMinimizeHideProbe(hwnd);
        if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match))
            return;

        // Provenance first: a hide that provably belongs to one of TabDock's
        // own operations (tab switch, split suspension/replacement, container
        // minimize) is consumed here and can never be misread as a
        // guest-initiated close — even when the queued event is delivered
        // after the user has already switched back to the hidden guest and it
        // is the active tab again. Expectations bind to the capture token, so
        // a recycled HWND cannot consume them.
        if (_hideProvenance.TryConsumeExpectedHide(hwnd, match, eventTime, out string operation))
        {
            _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} hide matched TabDock's {operation}; retaining its captured tab.");
            return;
        }

        // Unmatched hides fall through to structural classification. Inactive
        // tabs are only ever hidden by TabDock itself (whose hides are all
        // registered above), so an unmatched hide of an inactive tab carries no
        // lifecycle meaning. Release-path hides never reach this handler at
        // all: the member leaves Group.Members before Release() runs, so the
        // monitor's captured-window filter drops the event.
        //
        // In SPLIT mode both members are visible, so an unmatched hide of
        // EITHER split member is guest-initiated (a self-hide) — TabDock's own
        // split suspension/replacement hides are registered by Hide() above.
        ContainerWindow? container = _containers.TryGetValue(group.Id, out var c) ? c : null;
        if (!IsMemberPresented(group, match, container))
            return;
        if (!NativeMethods.IsWindow(hwnd))
            return; // EVENT_OBJECT_DESTROY owns this case.
        // If the window is currently visible at UI dispatch time, it either
        // transiently hid-and-reshowed itself (e.g. Electron/DPI recreation) or
        // was already re-presented. Never call RemoveDeadMember(show: false)
        // which would issue SW_HIDE on a live visible window; keep the tab
        // attached and reconcile layout instead.
        if (NativeMethods.IsWindowVisible(hwnd))
        {
            if (visibleAtCallback == false)
                _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} transiently hid and re-showed before UI dispatch; retaining tab.");
            return;
        }

        // A hide arriving while the container itself is minimized is treated
        // as part of the minimize transition even without a consumable
        // expectation (for example an event delayed past the delivery
        // tolerance): releasing a guest on that evidence would be wrong.
        if (container?.WindowState == WindowState.Minimized)
            return;

        _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} hid itself (tray-style close); releasing its tab hidden.");
        RemoveDeadMember(group, match, show: false);
    }

    private void OnWindowMinimized(IntPtr hwnd, uint eventTime)
    {
        if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match))
            return;

        bool guestVisible = NativeMethods.IsWindowVisible(hwnd);
        bool matchingExpectedHide = _hideProvenance.MatchesExpectedHide(hwnd, match, eventTime);
        if (GuestMinimizeRecoveryPolicy.ShouldSuppressRestore(matchingExpectedHide, guestVisible))
        {
            // SW_HIDE can produce a queued MINIMIZESTART for the same HWND on
            // Windows. Recovery here races the intentional hide and can leave
            // an iconic guest behind the minimized container. Keep the hide
            // expectation intact so the subsequent EVENT_OBJECT_HIDE still
            // consumes it; a genuine guest minimize has no matching ledger
            // entry and continues through the normal recovery path.
            _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} minimize matched TabDock's invisible shepherd-hide; suppressing guest restore.");
            return;
        }

        _log.Log($"WinEvent: captured window 0x{hwnd.ToInt64():X} minimized; restoring it inside its tab.");
        if (_containers.TryGetValue(group.Id, out var container))
        {
            container.RestoreMinimizedWindow(match);
            ArmMinimizeHideProbe(hwnd, match, container);
        }
    }

    private void ArmMinimizeHideProbe(IntPtr hwnd, CapturedWindow member, ContainerWindow container)
    {
        StopMinimizeHideProbe(hwnd);
        // Capture the group id at arm time — the tick re-looks up the container
        // from _containers so a Closed container does not stay rooted or have
        // WindowState probed after _containers.Remove + Close().
        if (!_groups.TryGetCapturedMember(hwnd, out Group? armGroup, out _))
            return;
        Guid groupId = armGroup.Id;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (!_minimizeHideDebounce.TryGetValue(hwnd, out var pending)
                || !ReferenceEquals(pending.Timer, timer))
            {
                timer.Stop();
                return;
            }

            timer.Stop();
            _minimizeHideDebounce.Remove(hwnd);

            // Some guests implement close as WindowState=Minimized followed
            // immediately by Hide(). The minimize event can reach this UI
            // thread before the hide has settled, while an activation reassert
            // can otherwise make the HWND visible again before EVENT_OBJECT_HIDE
            // is dispatched. Treat a still-captured, non-minimized-container
            // guest that is now hidden as the same guest-initiated hide path.
            // Normal self-minimize leaves WS_VISIBLE set and therefore does not
            // enter this branch.
            // Re-lookup container at tick time — the closed-over instance may be
            // closing/closed and must not keep the window rooted.
            if (!_containers.TryGetValue(groupId, out var liveContainer))
                return;
            if (!ReferenceEquals(_resolveCurrentMember(member), member)
                || liveContainer.WindowState == WindowState.Minimized
                || !NativeMethods.IsWindow(hwnd)
                || NativeMethods.IsWindowVisible(hwnd))
            {
                return;
            }

            OnWindowHidden(hwnd, visibleAtCallback: false, eventTime: unchecked((uint)Environment.TickCount));
        };
        _minimizeHideDebounce[hwnd] = (timer, member);
        timer.Start();
    }

    private CapturedWindow? _resolveCurrentMember(CapturedWindow expected)
    {
        return _groups.TryGetCapturedMember(expected.Hwnd, out _, out CapturedWindow? current)
            ? current
            : null;
    }

    private void StopMinimizeHideProbe(IntPtr hwnd)
    {
        if (_minimizeHideDebounce.Remove(hwnd, out var pending))
            pending.Timer.Stop();
    }

    // The guest became the system foreground window by some means other
    // than the container's own BringToFront — the user alt-tabbed to it
    // via Windows' own switcher, or clicked it directly instead of the
    // tab strip. Keep the container paired immediately behind it in
    // z-order (purely cosmetic: input already routes to the guest
    // correctly regardless, since it is a real, untouched top-level
    // window either way).
    private void OnForegroundChanged(object? sender, WindowEventArgs args)
    {
        QueueRepair(args.Hwnd, RepairKind.Pair);
        SyncAllSplitDividerPopupsForForeground();
    }

    private void OnUncapturedForegroundChanged(object? sender, IntPtr foregroundHwnd)
    {
        SyncAllSplitDividerPopupsForForeground();
    }

    private void SyncAllSplitDividerPopupsForForeground()
    {
        foreach (ContainerWindow container in _containers.Values.ToArray())
            container.SyncSplitDividerPopupForForeground();
    }

    // A top-level guest activation also reorders the desktop's window list.
    // That reorder event is the earliest reliable proof that the guest was
    // raised above the unrelated window; EVENT_SYSTEM_FOREGROUND can be
    // coalesced or delivered later for a direct click. The monitor snapshots
    // the foreground at native callback time; validate that snapshot when the
    // UI dispatch runs before feeding the same authoritative pairing policy.
    // No new z-order subsystem is created.
    private void OnZOrderChanged(object? sender, WindowEventArgs args)
    {
        IntPtr foregroundHwnd = args.RelatedHwnd;
        if (foregroundHwnd == IntPtr.Zero || NativeMethods.GetForegroundWindow() != foregroundHwnd)
            return;
        QueueRepair(foregroundHwnd, RepairKind.Pair);
    }

    private void OnLocationChanged(IntPtr hwnd)
    {
        // LOCATIONCHANGE is the minimal native signal for maximize/fullscreen/
        // monitor-transfer drift. Filter immediately to captured members and
        // coalesce per HWND/turn — the desktop-wide storm for an unrelated
        // window is killed by the membership probe before any dispatcher work.
        QueueRepair(hwnd, RepairKind.LocationDrift);
    }

    // A guest entered/left its interactive move/size modal loop (e.g. the
    // user dragged it by its own real title bar — a shepherded guest keeps
    // one). The container re-glues it on MOVESIZEEND; explicit tab Pop out is
    // the only release gesture.
    private void OnGuestMoveSize(IntPtr hwnd, bool started)
    {
        // A move/size START must be handled immediately (it begins drag tracking);
        // only the END (a re-glue presentation repair) is coalesced with the
        // other per-HWND repair events below.
        if (started)
        {
            if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match))
                return;
            if (_containers.TryGetValue(group.Id, out var container))
                container.NoteGuestMoveSize(match, started: true);
            return;
        }

        QueueRepair(hwnd, RepairKind.MoveSizeEnd);
    }

    /// <summary>
    /// Collapses a burst of foreground/reorder/move-size-end native events for the
    /// same HWND into a single dispatcher-turn reconciliation. Only one
    /// <c>BeginInvoke</c> is ever outstanding per turn; subsequent events within
    /// that turn merely accumulate their HWND into <see cref="_pendingRepair"/>, so
    /// each HWND is repaired at most once per turn.
    /// </summary>
    private void QueueRepair(IntPtr hwnd, RepairKind kind)
    {
        if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? member))
            return;
        if (!_containers.TryGetValue(group.Id, out _))
            return;

        _pendingRepair.TryGetValue(hwnd, out var existing);
        // The monitor already proved generation at its dispatch hop. Preserve
        // that proof through this second hop too; a replacement must neither
        // receive old work nor inherit old flags when it queues its own repair.
        RepairKind combined = ReferenceEquals(existing.Member, member) ? existing.Kind | kind : kind;
        _pendingRepair[hwnd] = (member, combined);
        if (!_repairScheduled)
        {
            _repairScheduled = true;
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Input, (Action)ProcessPendingRepair);
        }
    }

    private void ProcessPendingRepair()
    {
        _repairScheduled = false;
        if (_pendingRepair.Count == 0)
            return;

        // Native work can pump messages and enqueue another repair. Detach
        // this batch before invoking it so reentrant work survives for its own
        // dispatcher turn instead of changing the enumerator or being cleared.
        var batch = _pendingRepair.ToArray();
        _pendingRepair.Clear();
        foreach (var kvp in batch)
        {
            IntPtr hwnd = kvp.Key;
            CapturedWindow expected = kvp.Value.Member;
            RepairKind kind = kvp.Value.Kind;
            if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match)
                || !ReferenceEquals(match, expected))
                continue;
            if (!_containers.TryGetValue(group.Id, out var container))
                continue;
            if ((kind & RepairKind.Pair) != 0)
                container.PairZOrderBehindGuest(hwnd);
            if ((kind & RepairKind.MoveSizeEnd) != 0
                && ReferenceEquals(_groups.GetCapturedWindow(hwnd), expected))
                container.NoteGuestMoveSize(expected, started: false);
            if ((kind & RepairKind.LocationDrift) != 0
                && ReferenceEquals(_groups.GetCapturedWindow(hwnd), expected))
                container.ReconcilePresentationDrift(expected);
        }
    }

    // Some guests (e.g. Windows 11 Notepad) mirror document content into the
    // window title, firing EVENT_OBJECT_NAMECHANGE on every keystroke. Handling
    // each one synchronously (log line + tab-title refresh) turned ordinary
    // typing into a UI-thread event storm. Coalesce rapid repeats per HWND and
    // act once, 250ms after the last one, reading the title fresh at that point
    // rather than trusting whichever event happened to trigger the timer.
    private void DebounceNameChanged(IntPtr hwnd)
    {
        if (!_groups.TryGetCapturedMember(hwnd, out _, out CapturedWindow? member))
            return;

        if (_nameChangeDebounce.TryGetValue(hwnd, out var pending))
        {
            if (ReferenceEquals(pending.Member, member))
            {
                pending.Timer.Stop();
                pending.Timer.Start();
                return;
            }

            // The HWND was released and recycled while the old debounce was
            // pending. Drop the old timer before scheduling one for the new
            // captured object.
            pending.Timer.Stop();
            _nameChangeDebounce.Remove(hwnd);
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_nameChangeDebounce.TryGetValue(hwnd, out var current)
                && ReferenceEquals(current.Timer, timer))
            {
                _nameChangeDebounce.Remove(hwnd);
            }
            HandleNameChanged(hwnd, member);
        };
        _nameChangeDebounce[hwnd] = (timer, member);
        timer.Start();
    }

    private void HandleNameChanged(IntPtr hwnd, CapturedWindow expectedMember)
    {
        if (!_groups.TryGetCapturedMember(hwnd, out Group? group, out CapturedWindow? match)
            || !ReferenceEquals(match, expectedMember))
            return;
        if (!string.IsNullOrWhiteSpace(match.CustomLabel))
            return; // User label wins.

        // GetWindowTextString never returns null — it reports an unreadable or
        // zero-length title as string.Empty — so the old null check could not
        // fire and an empty read (routine mid-teardown, or while a guest
        // rebuilds its title) overwrote the last known title, blanking the
        // tab's label permanently. Keep the previous title instead.
        string? newTitle = NativeMethods.GetWindowTextString(hwnd);
        if (string.IsNullOrEmpty(newTitle))
            return;

        // Nothing to repaint when the title is the one already on the tab: some
        // guests re-announce an unchanged title repeatedly, and every one of
        // those used to cost a log line and a binding invalidation.
        if (string.Equals(match.OriginalTitle, newTitle, StringComparison.Ordinal))
            return;

        match.OriginalTitle = newTitle;
        _log.Log($"WinEvent: title changed for 0x{hwnd.ToInt64():X} -> '{newTitle}'.");

        if (_containers.TryGetValue(group.Id, out var container))
        {
            container.RefreshTabTitle(match);
        }
    }

    /// <summary>
    /// Removes a member whose window is gone (destroyed) or has withdrawn itself
    /// (guest-initiated hide): tab removal through the container's view model so
    /// the tab strip, the active-tab selection, and Group.Members all stay in
    /// sync (going through GroupManager.ReleaseTab alone leaves a stale
    /// TabViewModel behind and desyncs Tabs indices from Members indices),
    /// followed by empty-group container close. When <paramref name="show"/> is
    /// false the release leaves the window hidden (tray-style close).
    /// </summary>
    private void RemoveDeadMember(Group group, CapturedWindow match, bool show)
    {
        // Tear down any pending debounce timers for this member — ReleaseMember
        // leaves Group.Members without going through WindowDestroyed/Hidden, so
        // the arm-time closures would otherwise keep the HWND/timer rooted and
        // fire against a recycled HWND (ReferenceEquals gate prevents corruption,
        // but still wastes a tick and retains the object).
        StopMinimizeHideProbe(match.Hwnd);
        _hideProvenance.ForgetWindow(match.Hwnd);
        if (_nameChangeDebounce.Remove(match.Hwnd, out var namePending))
            namePending.Timer.Stop();
        if (_containers.TryGetValue(group.Id, out var container))
        {
            container.ReleaseCapturedWindow(match, show);
        }
        else
        {
            _groups.ReleaseMember(group, match, show);
        }

        if (group.Members.Count == 0)
        {
            // Close the container for the empty group. Leave _containers removal
            // to App.OnContainerClosed so every ContainerWindow event handler is
            // cleanly unsubscribed.
            if (_containers.TryGetValue(group.Id, out var emptyContainer))
            {
                try { emptyContainer.Close(); }
                catch (Exception ex) { _log.LogException("Close empty container", ex); }
            }

            // Same rule as App.OnContainerClosed, and load-bearing for the same
            // reason (findings L12 / M5): PersistedTabs carries restored or
            // pre-emergency-release metadata, so a non-empty collection means
            // real saved layout intent. Removing the group
            // here regardless — which this path used to do — wiped that intent
            // whenever the last live member of a restored, re-populated group
            // was closed or tray-hidden, overriding the guard the close path
            // applies.
            if (group.PersistedTabs.Count == 0)
                _groups.RemoveGroup(group);
        }
    }
}
