using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

/// <summary>
/// A container window that hosts shepherded application windows in a tabbed UI.
/// A shepherded guest is never reparented or restyled — it stays an unmodified
/// top-level window; this container just positions, shows, hides, and z-orders
/// it (see Services/WindowShepherdService.cs and
/// docs/internal/deep-audit-2026-07-17.md section 6). Split presentation policy
/// lives in <see cref="SplitPresentationController"/> / <see cref="Models.SplitPresentationPolicy"/> /
/// <see cref="Services.SplitInteractionPolicy"/>; coalesced relayout and deferred
/// batch bookkeeping lives in <see cref="PresentationLayoutCoordinator"/> — this
/// window owns the split fields and timers but delegates the policy.
/// </summary>
public partial class ContainerWindow : Window
{
    public sealed class GroupSelectionEventArgs : EventArgs
    {
        public GroupSelectionEventArgs(Group group) => Group = group;
        public Group Group { get; }
    }

    public sealed class TabTransferRequestedEventArgs : EventArgs
    {
        public TabTransferRequestedEventArgs(Group sourceGroup, Group? targetGroup, CapturedWindow member)
        {
            SourceGroup = sourceGroup;
            TargetGroup = targetGroup;
            Member = member;
        }

        public Group SourceGroup { get; }
        public Group? TargetGroup { get; }
        public CapturedWindow Member { get; }
    }

    public sealed class TabActivationRequestedEventArgs : EventArgs
    {
        public TabActivationRequestedEventArgs(Group targetGroup, CapturedWindow targetMember)
        {
            TargetGroup = targetGroup;
            TargetMember = targetMember;
        }

        public Group TargetGroup { get; }
        public CapturedWindow TargetMember { get; }
    }

    private readonly GroupViewModel _viewModel;
    private readonly GroupManager _manager;
    private readonly WindowShepherdService _shepherd;
    private readonly LoggingService _log;
    private readonly IconService _icons;
    private readonly SettingsService? _settings;
    private CapturePickerViewModel? _capturePicker;
    private WorkspaceRestoreViewModel? _restoreViewModel;
    private readonly Dictionary<CapturedWindow, long> _tabMruTicks = new();
    private QuickSwitcherViewModel? _quickSwitcherVm;
    private IInputElement? _preQuickSwitcherFocus;
    private TabViewModel? _renamingTab;
    private bool _cancelingRename;
    private EventHandler<UserSettings>? _settingsChangedHandler;
    internal SplitPresentationController SplitController => _splitController;

    // The shepherded active guest is OWNED by SplitPresentationController
    // (Wave 3): Foreground is the single runtime authority for "the guest the
    // native presentation currently presents as active" across ALL modes —
    // the focused member while a pair is presented, the single full-width
    // guest otherwise (standalone or dormant). There is no second stored copy
    // in this view to hand-sync or drift; this alias keeps the many reader
    // sites readable and never assigns.
    private CapturedWindow? ShepherdActiveWindow => _splitController.Foreground;

    // Vertical split-screen state is owned by SplitPresentationController
    // (_splitController): left/right/presented/foreground/active-guest/
    // generation are its get-only properties, committed exclusively from
    // SplitPresentationPolicy output (Wave 3 canonical commit path). A dormant
    // relationship may coexist with a non-member full-width active guest.
    // Identity is by CapturedWindow reference (never positional index), so
    // LEFT/RIGHT survive tab reordering and ordinary non-member selection. The
    // container only owns WPF-wiring concerns (constraint cache, refusal
    // invalidation triggers) and routes every transition through controller
    // methods so there is exactly one runtime authority.
    private readonly SplitPresentationController _splitController;

    // Size-constraint state (post-audit containment finding). The container
    // refuses to shrink below what the currently visible guest(s) can physically
    // fit, so a guest is never asked to occupy a pane narrower than its own
    // native minimum track width. The per-guest minimum is measured once via
    // WindowShepherdService.GetEffectiveMinTrackSize and cached; _constraintDirty
    // is set whenever the visible set or window state changes so the next
    // relayout recomputes the container's minimum. See RefreshSizeConstraint.
    private readonly int[] _constraintMinWidths = new int[4];
    private readonly int[] _constraintMinHeights = new int[4];
    private bool _constraintDirty = true;
    // Bounded non-compliance guard: a guest that refuses its assigned pane (its
    // native minimum grew larger than the pane — e.g. a browser sidebar opened)
    // must never be re-fought every frame (resize war). Wave 3C: the refusal
    // STORAGE lives behind PaneContainmentCoordinator (keyed by CapturedWindow
    // reference, so a recycled HWND value cannot inherit an occupant's
    // refusal); decisions stay in PaneContainmentPolicy. This window only
    // triggers invalidation at the semantic boundaries listed on InvalidateAll.
    private readonly PaneContainmentCoordinator _paneContainment;

    // Debounced refresh of the guest minima while a guest is visible, so a
    // dynamic native minimum (browser UI state, sidebar, toolbar) is respected
    // without probing on every frame. Periodic while armed; replaced on re-Load.
    private readonly ReplaceableDispatcherTimer _constraintRefreshTimer = new();

    // Coalesced replaceable one-shot timers: WM_ACTIVATE's guest re-assert,
    // StateChanged's settled-snapshot diagnostic, and the self-minimize restore
    // check. Each slot holds at most one pending instance — stopped and
    // replaced, never left to accumulate (AUDIT25-05) — and all are cancelled in
    // ContainerWindow_Closed so nothing fires against a released guest.
    // ReplaceableDispatcherTimer makes the stale-callback guard unavoidable.
    private readonly ReplaceableDispatcherTimer _activateReassertTimer = new();
    private readonly ReplaceableDispatcherTimer _stateSettledTimer = new();
    private readonly ReplaceableDispatcherTimer _restoreMinimizedTimer = new();

    // A captured guest's native title-bar move/size loop is authoritative until
    // EVENT_SYSTEM_MOVESIZEEND. Do not let an intermediate relayout classify
    // the still-moving HWND as a native-minimum refusal; that transient record
    // would suppress the final re-glue after the gesture ends.
    private bool _guestMoveSizeActive;
    private long _guestMoveSizeGeneration;

    // The tab context menu most recently opened by TabsListBox_PreviewMouseRightButtonDown.
    // Tracked so the WM_ACTIVATE reassert can tell "the user is interacting with the
    // container's own chrome" (a right-clicked menu that must stay open) apart from a
    // genuine guest-foregrounding intent. Cleared on the menu's Closed event and on
    // container teardown; a destroyed menu reports IsOpen == false so a stale reference
    // is harmless.
    private readonly ChromePopupCoordinator _chromePopups = new();
    private ContextMenu? _splitAffordanceContextMenu;
    private bool IsPopupChromeActive => _chromePopups.IsPopupActive;

    // Coalesces the several per-frame reposition triggers (native
    // WM_WINDOWPOSCHANGED, LocationChanged, SizeChanged, LayoutUpdated) into a
    // single guest re-glue per WPF frame. Without this, a container drag fires
    // multiple RelayoutGuests in one frame, each issuing native SetWindowPos calls
    // and producing the redundant reposition/redraw artifacts that made movement
    // look glitchy.
    // Production relayout now routes through the shared PresentationLayoutCoordinator
    // — the same coalescing scheduler the deterministic layout/budget tests exercise —
    // so there is a single relayout authority (no scheduler logic duplicated only in tests).
    private readonly PresentationLayoutCoordinator _layoutCoordinator = new();
    private readonly InitialPresentationReconciliationPolicy _initialPresentationReconciliation = new();
    private bool _hasObservedContentRect;
    private NativeMethods.RECT _lastObservedContentRect;

    // True while Windows is running a native modal move/resize loop on this
    // container (WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE). The 120ms WM_ACTIVATE
    // reassert must not fire SetForegroundWindow mid-gesture.
    private bool _inNativeMoveLoop;

    // Drag state (tab-strip reorder / explicit tab-strip pop-out)
    private readonly TabDragCoordinator _tabDrag = new();
    /// <summary>Minimum pointer movement in pixels before drag gesture is recognized (avoids flaky tab activation on clicks).</summary>
    private const double DragThreshold = 4;

    // Tab-strip slot snapshots taken at drag start: one entry per VISIBLE
    // DisplayTabs slot (midpoint + item reference). Drop targeting must not
    // read live container geometry mid-drag: a reorder mutates the layout under
    // a stationary pointer, and the next MouseMove would compute the opposite
    // index and reorder straight back (finding H2's oscillation). Items are
    // stored by REFERENCE so drop boundaries resolve through live authoritative
    // Tabs indexes even after intermediate in-drag reorders, without ever
    // resnapshotting geometry.
    private System.Collections.Generic.List<TabStripDragProjection.DragSlot>? _dragSlots;
    private int _dragSlotCount;
    private bool _dragSlotsValid;

    // Container and content-marker HWNDs cached at Loaded time (both are known
    // non-zero there). By Closed time WindowInteropHelper.Handle and
    // ContentHost.HostWindowHandle already read IntPtr.Zero, so unregistering
    // from live reads leaked stale values into GroupManager's no-nesting set —
    // and Windows aggressively recycles HWND values for unrelated windows.
    private IntPtr _containerHwnd;
    private IntPtr _contentHostHwnd;

    // Re-entrancy guard for the close-confirm modal. The MessageBox pumps a
    // nested dispatcher loop, so a guest destroying itself mid-prompt can fire
    // EmptiedByPopOut and re-enter Close() on a window already inside Closing.
    private readonly ModalElevationCoordinator _modalElevation = new();
    private readonly ReplaceableDispatcherTimer _closePromptRaiseTimer = new();

    /// <summary>
    /// Set by App before any exit/crash path calls Application.Shutdown so every
    /// open container's Closing handler skips the Yes/No/Cancel prompt instead of
    /// showing one modal per container with nobody left to answer it (finding M6).
    /// GroupManager.EmergencyReleaseAll (called by the same exit/crash paths) is
    /// what actually returns captured windows to standalone; this flag only stops
    /// Closing from blocking on user input during teardown.
    /// </summary>
    public static bool IsAppShuttingDown { get; set; }

    public event EventHandler<GroupSelectionEventArgs>? GroupSelectedRequested;
    public event EventHandler? NewGroupRequested;
    public event EventHandler? DashboardRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler<Group>? SaveAsTemplateRequested;
    public event EventHandler<Group>? RestoreWorkspaceRequested;
    public event EventHandler<TabTransferRequestedEventArgs>? TabTransferRequested;
    public event EventHandler<TabActivationRequestedEventArgs>? TabActivationRequested;

    /// <summary>
    /// The underlying group model.
    /// </summary>
    public Group Group => _viewModel.Model;

    /// <summary>True while the inline capture surface is open.</summary>
    public bool IsCapturePanelOpen => _capturePicker != null;

    /// <summary>True while the inline workspace restore sheet is open.</summary>
    public bool IsRestorePanelOpen => _restoreViewModel != null;

    /// <summary>
    /// The native marker HWND that defines exactly where the content area sits
    /// on screen. See Infrastructure/NativeHwndHost.cs.
    /// </summary>
    public IntPtr ContentHostHwnd => ContentHost.HostWindowHandle;

    /// <summary>
    /// True while the close-confirm MessageBox is open. Used by App to defer
    /// capture-picker requests until the prompt returns.
    /// </summary>
    public bool IsClosePromptOpen => _modalElevation.IsModalOpen;

    /// <summary>
    /// Global tab navigation may use this container only while it is still a
    /// live presentation owner and no modal/chrome interaction has priority.
    /// The foreground proof itself is performed by App; this property is the
    /// final close/reentrancy gate at the container boundary.
    /// </summary>
    internal bool CanReceiveGlobalTabNavigation
        => !IsAppShuttingDown
            && _containerHwnd != IntPtr.Zero
            && IsLoaded
            && !_modalElevation.IsModalOpen
            && !IsContainerChromeInteractionActive();

    /// <summary>
    /// Proves that an HWND belongs to this container or its owned WPF chrome.
    /// Guests are resolved separately through GroupManager so a recycled guest
    /// HWND cannot be mistaken for a container context.
    /// </summary>
    internal bool IsCurrentForegroundContext(IntPtr foregroundHwnd)
    {
        if (foregroundHwnd == IntPtr.Zero || _containerHwnd == IntPtr.Zero)
            return false;
        if (foregroundHwnd == _containerHwnd || foregroundHwnd == _contentHostHwnd)
            return true;

        if (!NativeMethods.IsWindow(foregroundHwnd))
            return false;

        IntPtr root = NativeMethods.GetAncestor(foregroundHwnd, NativeMethods.GA_ROOT);
        IntPtr rootOwner = NativeMethods.GetAncestor(foregroundHwnd, NativeMethods.GA_ROOTOWNER);
        return root == _containerHwnd || rootOwner == _containerHwnd;
    }

    /// <summary>
    /// Returns the current desired/logical presentation without invoking layout,
    /// activation, Shepherd positioning, or any other native mutation. Native
    /// observations are collected separately so a broken presentation remains
    /// visible in the diagnostic comparison.
    /// </summary>
    public LogicalPresentationSnapshot CreateDiagnosticSnapshot()
    {
        var snapshot = new LogicalPresentationSnapshot
        {
            GroupId = Group.Id,
            ContainerHwnd = _containerHwnd.ToInt64(),
            ContainerVisible = _containerHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(_containerHwnd),
            WindowState = WindowState.ToString(),
            Minimized = WindowState == WindowState.Minimized,
            Maximized = WindowState == WindowState.Maximized,
            ActiveMemberKey = ShepherdActiveWindow == null ? null : DiagnosticMemberKey(ShepherdActiveWindow),
            ActiveGuestHwnd = ShepherdActiveWindow?.Hwnd.ToInt64() ?? 0,
            SplitActive = _splitController.IsRelationshipDefined,
            SplitPresented = _splitController.IsPresented,
            SplitLeftMemberKey = _splitController.Left == null ? null : DiagnosticMemberKey(_splitController.Left),
            SplitLeftHwnd = _splitController.Left?.Hwnd.ToInt64() ?? 0,
            SplitRightMemberKey = _splitController.Right == null ? null : DiagnosticMemberKey(_splitController.Right),
            SplitRightHwnd = _splitController.Right?.Hwnd.ToInt64() ?? 0,
            SplitForegroundMemberKey = _splitController.Foreground == null ? null : DiagnosticMemberKey(_splitController.Foreground),
            SplitForegroundHwnd = _splitController.Foreground?.Hwnd.ToInt64() ?? 0,
            LayoutPreset = _splitController.IsRelationshipDefined ? _splitController.Preset.ToString() : nameof(LayoutPresetKind.Single),
            TemporarilyMaximizedMemberKey = _splitController.TemporarilyMaximizedMember == null ? null : DiagnosticMemberKey(_splitController.TemporarilyMaximizedMember),
            CompositeCount = _splitController.Composites.Count,
            ChromeInteractionActive = IsContainerChromeInteractionActive(),
            Monitor = _containerHwnd == IntPtr.Zero ? "unavailable" : EnvironmentFingerprint.DescribeWindowMonitor(_containerHwnd),
        };

        NativeMethods.RECT content = GetContentAreaScreenRect();
        var memberExpectedRects = new Dictionary<CapturedWindow, NativeMethods.RECT>();
        if (content.Width > 0 && content.Height > 0 && IsSplitPresented && _splitController.PresentedComposite is { } presented)
        {
            if (presented.TemporarilyMaximizedMember is { } maximized)
            {
                snapshot.EffectiveLayoutPreset = nameof(LayoutPresetKind.Single);
                snapshot.LayoutDegraded = false;
                snapshot.ExpectedPaneRects.Add(DiagnosticRect.From(content));
                snapshot.PresentedMemberKeys.Add(DiagnosticMemberKey(maximized));
                snapshot.PresentedMemberHwnds.Add(maximized.Hwnd.ToInt64());
                memberExpectedRects[maximized] = content;
            }
            else
            {
                LayoutDegradationResult degradation = ResolveSplitDegradation(content);
                snapshot.EffectiveLayoutPreset = degradation.EffectivePreset.ToString();
                snapshot.LayoutDegraded = degradation.IsDegraded;
                int focusedIdx = IndexOfReference(presented.Members, _splitController.Foreground);
                int[] visibleSlots = LayoutGeometryEngine.SelectVisibleSlots(
                    presented.Members.Count,
                    degradation.EffectivePaneCount,
                    focusedIdx);
                for (int i = 0; i < visibleSlots.Length && i < degradation.Partition.Panes.Length; i++)
                {
                    CapturedWindow m = presented.Members[visibleSlots[i]];
                    NativeMethods.RECT paneRect = degradation.Partition.Panes[i];
                    snapshot.ExpectedPaneRects.Add(DiagnosticRect.From(paneRect));
                    snapshot.PresentedMemberKeys.Add(DiagnosticMemberKey(m));
                    snapshot.PresentedMemberHwnds.Add(m.Hwnd.ToInt64());
                    memberExpectedRects[m] = paneRect;
                }
            }
        }

        foreach (CapturedWindow member in Group.Members)
        {
            var memberSnapshot = new DiagnosticMemberSnapshot
            {
                MemberKey = DiagnosticMemberKey(member),
                Hwnd = member.Hwnd.ToInt64(),
                ProcessId = member.ProcessId,
                ExecutableName = string.IsNullOrWhiteSpace(member.ExePath) ? "unavailable" : System.IO.Path.GetFileName(member.ExePath),
                WindowClass = string.IsNullOrWhiteSpace(member.OriginalClassName) ? "unavailable" : member.OriginalClassName,
                Visible = NativeMethods.IsWindow(member.Hwnd) && NativeMethods.IsWindowVisible(member.Hwnd),
                Iconic = NativeMethods.IsWindow(member.Hwnd) && NativeMethods.IsIconic(member.Hwnd),
                Zoomed = NativeMethods.IsWindow(member.Hwnd) && NativeMethods.IsZoomed(member.Hwnd),
            };
            if (memberExpectedRects.TryGetValue(member, out NativeMethods.RECT expectedRect))
                memberSnapshot.ExpectedPaneRect = DiagnosticRect.From(expectedRect);
            else if (!IsSplitPresented && ReferenceEquals(member, ShepherdActiveWindow) && content.Width > 0 && content.Height > 0)
                memberSnapshot.ExpectedPaneRect = DiagnosticRect.From(content);
            snapshot.Members.Add(memberSnapshot);
        }
        return snapshot;
    }

    private static string DiagnosticMemberKey(CapturedWindow member)
        => $"pid:{member.ProcessId}/hwnd:0x{member.Hwnd.ToInt64():X}";

    public ContainerWindow(GroupViewModel viewModel, GroupManager manager, WindowShepherdService shepherd, LoggingService log, IconService icons, SettingsService? settings = null)
        : this(viewModel, manager, shepherd, log, icons, null, settings)
    {
    }

    internal ContainerWindow(GroupViewModel viewModel, GroupManager manager, WindowShepherdService shepherd,
        LoggingService log, IconService icons, ResourceDictionary? fixtureResources, SettingsService? settings = null)
    {
        if (fixtureResources != null)
            Resources = fixtureResources;
        _viewModel = viewModel;
        _manager = manager;
        _shepherd = shepherd;
        _log = log;
        _icons = icons;
        _settings = settings;
        // Field initializers cannot reference 'this', so the runtime-authority
        // controller (wired to the production WindowShepherdService via the
        // ShepherdPresentationOps shim) is constructed here, after _shepherd is
        // assigned. The shim and the isCurrent lambda only touch _shepherd at
        // invocation time, never during construction.
        _splitController = new SplitPresentationController(
            ops: new ShepherdPresentationOps(this),
            isCurrent: w => _shepherd.IsCurrentCapturedWindow(w));
        var (initialPreset, initialRatio, initialDividerDip) = LayoutPersistenceMapper.ResolveDefaults(
            Group.PersistedLayout,
            _settings?.Current.Layout);
        _splitController.ConfigureLayoutDefaults(initialPreset, initialRatio, initialDividerDip);
        _paneContainment = new PaneContainmentCoordinator(message => _log.Log(message));
        DataContext = viewModel;
        InitializeComponent();
        ApplyDensity(_settings?.Current.Appearance.DensityMode ?? DensityMode.Comfortable);
        if (_settings != null)
        {
            _settingsChangedHandler = (_, updated) =>
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ApplyDensity(updated.Appearance.DensityMode);
                        var (preset, ratio, dividerDip) = LayoutPersistenceMapper.ResolveDefaults(
                            Group.PersistedLayout,
                            updated.Layout);
                        _splitController.ConfigureLayoutDefaults(preset, ratio, dividerDip);
                        if (IsSplitPresented)
                            LayoutSplitPanes();
                    }));
                }
            };
            _settings.SettingsChanged += _settingsChangedHandler;
        }
        ContentRendered += ContainerWindow_ContentRendered;
        Loaded += ContainerWindow_Loaded;
        MotionProfile.PlayEntrance((FrameworkElement)Content);
        Closing += ContainerWindow_Closing;
        Closed += ContainerWindow_Closed;
        StateChanged += ContainerWindow_StateChanged;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        // Split state must react to a split member leaving the group (pop-out,
        // drag-out, self-close, self-hide, group close): end the split and
        // promote the survivor to the single visible guest.
        _viewModel.Tabs.CollectionChanged += Tabs_CollectionChanged;
        // Popping out the last tab (drag-out or context menu) leaves the group
        // empty; close the now-pointless container instead of leaving it open
        // (finding L11). IsAppShuttingDown is irrelevant here — this always runs
        // on the interactive pop-out path, never during app teardown.
        _viewModel.EmptiedByPopOut += ViewModel_EmptiedByPopOut;
        _viewModel.DeleteGroupRequested += ViewModel_DeleteGroupRequested;
        ColorContextMenu.Closed += ColorContextMenu_Closed;
        ColorContextMenu.Opened += ChromeContextMenu_Opened;
        GroupContextMenu.Opened += ChromeContextMenu_Opened;
        TabOverflowContextMenu.Opened += ChromeContextMenu_Opened;
        QuickSwitcherOverlay.Opened += QuickSwitcherOverlay_Opened;
        QuickSwitcherOverlay.Closed += QuickSwitcherOverlay_Closed;
    }

    private void ContainerWindow_ContentRendered(object? sender, EventArgs e)
    {
        if (!_initialPresentationReconciliation.ShouldReconcileAfterFirstContentRendered(
                hasActiveGuest: _viewModel.ActiveTab?.Model != null))
        {
            return;
        }

        // A new container can admit and synchronously present a guest after
        // Show() returns but before WPF raises ContentRendered. Re-read the
        // authoritative active tab at this boundary, then queue one final
        // Render-priority pass so the independent top-level guest is reconciled
        // after WPF has settled its first native composition/z-order state.
        // SyncShepherdActiveWindow is idempotent when the controller already
        // names the active guest; the coordinator coalesces any pending pass.
        SyncShepherdActiveWindow();
        RequestRelayout(ensureFinalPass: true);
    }

    private void ViewModel_EmptiedByPopOut(object? sender, EventArgs e)
    {
        if (_modalElevation.TryDeferEmptyClose())
        {
            // The close-confirm prompt is already asking the user what to do with
            // the group. Defer the empty-container close until the prompt returns.
            return;
        }
        Close();
    }

    private void ViewModel_DeleteGroupRequested(object? sender, EventArgs e)
    {
        if (_modalElevation.IsModalOpen)
            return;

        // Guard and elevate the modal the same way ContainerWindow_Closing does:
        // independent top-level Shepherd guests sit above the container, so
        // without elevation the MessageBox can spawn behind the active guest.
        MessageBoxResult result = MessageBoxResult.Cancel;
        HideSplitDividerPopup();
        _modalElevation.BeginElevatedModal(_containerHwnd, _shepherd.RaiseContainerForChrome, ArmClosePromptRaise);
        try
        {
            result = MessageBox.Show(
                this,
                "Release all captured windows back to standalone and delete this group?\n\nThe windows will keep running.",
                "Delete group",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);
        }
        finally
        {
            _modalElevation.EndElevatedModal(_containerHwnd, _closePromptRaiseTimer.Cancel, _shepherd.RestoreContainerFromChrome);
        }
        if (result != MessageBoxResult.OK)
        {
            ReconcileAfterTransientChromeClosed();
            return;
        }

        // Use the same transaction-first release contract as the ordinary
        // close path. Removing the group/index before release would detach an
        // uncertain member from lifecycle ownership and could make a pending
        // tab loop forever in ReleaseTab. CloseGroup retains the group and its
        // pending members when any identity/native recovery is uncertain; the
        // user can retry after the guest becomes verifiable.
        if (!_viewModel.CloseGroup())
        {
            _log.Log($"Delete group {Group.Id} retained because one or more guest releases are pending recovery.");
            ShowElevatedContainerMessageBox(
                "One or more windows could not be safely released yet. The group remains open and recovery evidence was preserved; retry after the windows become verifiable.",
                "Release pending",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // CloseGroup removes the fully released group from GroupManager and
        // clears the view model. This explicit Close also covers an empty-group
        // delete, where no tab-removal event can close the container.
        Close();
    }

    internal MessageBoxResult ShowElevatedContainerMessageBox(
        string messageBoxText,
        string caption,
        MessageBoxButton button,
        MessageBoxImage icon)
    {
        HideSplitDividerPopup();
        _modalElevation.BeginElevatedModal(_containerHwnd, _shepherd.RaiseContainerForChrome, ArmClosePromptRaise);
        try
        {
            return MessageBox.Show(this, messageBoxText, caption, button, icon);
        }
        finally
        {
            _modalElevation.EndElevatedModal(_containerHwnd, _closePromptRaiseTimer.Cancel, _shepherd.RestoreContainerFromChrome);
            ReconcileAfterTransientChromeClosed();
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GroupViewModel.ActiveTab))
        {
            // Defensive: every add/release/pop-out ends with a SetActiveTab
            // call, so this fires on every tab-set mutation. If a drag was
            // somehow left in progress across one of those mutations (e.g. a
            // tab removed out from under an in-flight drag), a stale
            // Mouse.Capture(TabsListBox) would swallow every future click
            // anywhere in the strip and its header — clicks stop reaching
            // ListBoxItems/buttons at all, exactly like the tunneling-capture
            // bug documented in TabsListBox_PreviewMouseLeftButtonDown, just
            // via a different trigger. Clearing it here costs nothing when
            // there was nothing to clear.
            //
            // Scope it to the documented case: an in-flight drag whose tab
            // actually LEFT the tab set. An unconditional EndDrag() here also
            // fires on the selection change caused by the drag's own mousedown
            // on an inactive tab (press -> select -> ActiveTab changed ->
            // EndDrag), disarming the drag before the first MouseMove and
            // swallowing every drag that starts on a non-active tab.
            if (_tabDrag.IsDragging && (_tabDrag.DraggedTab == null || !_viewModel.Tabs.Contains(_tabDrag.DraggedTab)))
                EndDrag();
            SyncShepherdActiveWindow();

            // Keep the active tab visible when the strip overflows: a newly
            // captured or keyboard-navigated tab can otherwise sit beyond the
            // right edge, with the active guest hidden behind chrome the user
            // cannot see or click. Skipped mid-drag, where the strip's own drag
            // projection owns the layout.
            TabViewModel? activeTab = _viewModel.ActiveTab;
            if (activeTab != null)
                _tabMruTicks[activeTab.Model] = Environment.TickCount64;
            if (!_tabDrag.IsDragging && activeTab != null && TabsListBox.Items.Contains(activeTab))
                TabsListBox.ScrollIntoView(activeTab);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Clamp maximize to the monitor work area. A WindowStyle="None" +
        // WindowChrome window otherwise maximizes to the full monitor plus the
        // invisible resize border, covering the taskbar and spilling a few pixels
        // past every edge. See WndProc/WM_GETMINMAXINFO.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == NativeMethods.WM_ACTIVATE)
        {
            uint activateKind = (uint)(wParam.ToInt64() & 0xFFFF);
            DiagnosticRuntime.Record("container.wm-activate", hwnd, ShepherdActiveWindow?.Hwnd ?? IntPtr.Zero,
                group: Group.Id.ToString("N"), action: "observe", result: activateKind.ToString(),
                data: new Dictionary<string, string>
                {
                    ["activateKind"] = activateKind.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["foreground"] = DiagnosticEnvironmentService.FormatHwnd(NativeMethods.GetForegroundWindow()),
                });
            // On activation (alt-tab back, click on caption), re-assert the
            // guest's overlay position/z-order (it may have drifted while
            // inactive) and give it real foreground activation. On
            // deactivation there is nothing to do — Windows naturally raises
            // whatever the user just activated above both the container and
            // its docked guest, and the guest's own input handling is
            // completely untouched (no attach/detach state to manage: the
            // guest is a real top-level window the whole time).
            if (activateKind == NativeMethods.WA_INACTIVE)
            {
                if (!IsSplitWorkspaceForeground())
                    HideSplitDividerPopup();
            }
            else if ((activateKind == NativeMethods.WA_ACTIVE || activateKind == NativeMethods.WA_CLICKACTIVE) &&
                ShepherdActiveWindow != null)
            {
                if (IsSplitPresented)
                    RequestRelayout();
                // Because the container is kept z-order-paired immediately
                // behind its active guest, the guest hiding ITSELF (e.g. a
                // tray-style close) naturally hands this container the very
                // next WM_ACTIVATE — delivered synchronously as part of the
                // same OS activation transaction, which can race ahead of the
                // guest's own Hide() call fully settling. Forcing it back to
                // visible here (PositionAndShow uses SWP_SHOWWINDOW) would
                // fight that intentional hide. Defer briefly and re-check
                // visibility right before acting, so an in-flight self-hide
                // has settled either way by the time this decides.
                CapturedWindow activeWindow = ShepherdActiveWindow;
                _activateReassertTimer.Schedule(TimeSpan.FromMilliseconds(120), () =>
                {
                    if (ShepherdActiveWindow == activeWindow
                        && !NativeMethods.IsIconic(activeWindow.Hwnd)
                        && NativeMethods.IsWindowVisible(activeWindow.Hwnd)
                        && !_inNativeMoveLoop && !_tabDrag.IsDragging && !IsContainerChromeInteractionActive()
                        && IsWorkspaceForegroundForReassert(activeWindow))
                    {
                        if (IsSplitPresented && IsSplitMember(activeWindow))
                        {
                            // Re-assert both panes and foreground the active
                            // member without disturbing the pair's z-order.
                            // Guarded by IsSplitMember so a 120ms-stale timer
                            // (the user clicked a different tab within that
                            // window) cannot overwrite a newer split foreground member
                            // or re-glue a guest that has already left the pair.
                            var activeTab = _viewModel.Tabs.FirstOrDefault(t => t.Model == activeWindow);
                            if (activeTab != null)
                                FocusSplitMember(activeTab);
                            _shepherd.SetForeground(activeWindow);
                        }
                        else
                        {
                            if (TryGetContentAreaScreenRect(out NativeMethods.RECT contentRect))
                                _shepherd.BringToFront(activeWindow, hwnd, contentRect);
                            else
                                _log.Log("LAYOUT[skip] active-guest reassert: content marker bounds were unavailable.");
                        }
                    }
                });
            }
        }
        else if ((uint)msg == NativeMethods.WM_ACTIVATEAPP)
        {
            if (wParam == IntPtr.Zero && !IsSplitWorkspaceForeground())
                HideSplitDividerPopup();
        }
        else if ((uint)msg == NativeMethods.WM_ENTERSIZEMOVE)
        {
            // A native modal move/resize loop is running (caption drag, edge
            // resize). The 120ms WM_ACTIVATE reassert must not fire
            // SetForegroundWindow mid-gesture (it would steal foreground from
            // the gesture and add visual churn).
            _inNativeMoveLoop = true;
            _shepherd.SetInteractiveContainerDrag(true);
        }
        else if ((uint)msg == NativeMethods.WM_EXITSIZEMOVE)
        {
            DiagnosticRuntime.Record("container.wm-exitsizemove", hwnd, ShepherdActiveWindow?.Hwnd ?? IntPtr.Zero,
                group: Group.Id.ToString("N"), action: "reconcile-request", result: "queued");
            _inNativeMoveLoop = false;
            _shepherd.SetInteractiveContainerDrag(false);
            // The container's resize just ended: re-probe the visible guest(s)'
            // native minima (a size change can accompany a UI-state shift) and
            // schedule the coalesced post-layout reconciliation.
            _constraintDirty = true;
            _paneContainment.InvalidateAll();
            // The native move/size loop has fully unwound and the container's
            // final position is authoritative. Windows keeps a dragged window
            // at the top of the z-order for the whole modal loop, and its
            // final z-order finalization can land AFTER the last per-frame
            // re-glue — leaving the container above its guest while the
            // guest's rect still exactly matches the content area (the
            // redundant-glue guard in LayoutShepherdActiveWindow would then
            // skip every later repair, blanking the content area until a tab
            // switch re-glues it). RequestRelayout coalesces; ensureFinalPass
            // latches so a Render already pending from the final
            // WM_WINDOWPOSCHANGED is not lost and produces one authoritative
            // post-loop pass (Q9). WM_ACTIVATE reassert remains gated by
            // _inNativeMoveLoop above (Q4).
            RequestRelayout(ensureFinalPass: true);
        }
        else if ((uint)msg == NativeMethods.WM_WINDOWPOSCHANGED)
        {
            // The container's native move/resize is processed in the same message
            // loop as this handler, so re-glue the shepherded guest(s) here — in
            // the same compositor frame as the container — instead of waiting for
            // the later WPF LocationChanged/LayoutUpdated notifications. This is
            // the most immediate native movement signal and removes the
            // one-frame guest lag that made dragging feel glitchy.
            RequestRelayout();
        }
        else if ((uint)msg == NativeMethods.WM_GETMINMAXINFO)
        {
            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var mi = new NativeMethods.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (NativeMethods.GetMonitorInfo(monitor, ref mi))
                {
                    var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    // Position/size the maximized window to the work area, expressed
                    // relative to the monitor origin (ptMaxPosition is monitor-relative).
                    ApplyMonitorMaximizeBounds(mi, ref mmi);
                    // Size-constraint policy: the container refuses to shrink
                    // below what the currently visible guest(s) can physically
                    // fit (see RefreshSizeConstraint). This clamps the native
                    // drag-resize so a guest is never asked to occupy a pane
                    // narrower than its own native minimum — the containment
                    // defect. The min track is expressed as the OUTER window
                    // size: content min + the chrome delta (outer minus content).
                    //
                    // The incoming ptMinTrackSize is the floor already composed
                    // by earlier handling (the XAML MinWidth/MinHeight and the
                    // system default). The effective minimum is the MAX of that
                    // floor and the guest-derived constraint — never a blind
                    // overwrite, which could drop the container below its XAML
                    // floor when no guest minimum exists or the guest minimum
                    // is smaller.
                    if (ComputeContainerMinTrack(out int minTrackW, out int minTrackH)
                        && minTrackW > 0 && minTrackH > 0)
                    {
                        mmi.ptMinTrackSize.x = Math.Max(mmi.ptMinTrackSize.x, minTrackW);
                        mmi.ptMinTrackSize.y = Math.Max(mmi.ptMinTrackSize.y, minTrackH);
                    }
                    System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }
        else if ((uint)msg == NativeMethods.WM_DPICHANGED)
        {
            // The container moved to a monitor with a different DPI (or the
            // monitor's DPI changed). Invalidate the target monitor's cached
            // DPI entry (rather than churning helper probes for unrelated
            // monitors) and recompute guest constraints.
            IntPtr changedMonitor = _containerHwnd != IntPtr.Zero
                ? NativeMethods.MonitorFromWindow(_containerHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
                : IntPtr.Zero;
            if (changedMonitor != IntPtr.Zero)
                MonitorDpiService.InvalidateDpiCache(changedMonitor);
            else
                MonitorDpiService.InvalidateDpiCache();
            _constraintDirty = true;
            _paneContainment.InvalidateAll();
            // WM_DPICHANGED arrives before WPF has finished converting the
            // container's logical size to its new physical monitor geometry.
            // Latch one post-layout pass so an unaware top-level guest is
            // re-glued after that conversion, not only during the intermediate
            // window-position notification.
            RequestRelayout(ensureFinalPass: true);
        }
        else if ((uint)msg == NativeMethods.WM_DISPLAYCHANGE)
        {
            // Display topology changed: monitor handles can be recycled, so
            // every cached DPI answer and geometry refusal is stale. Trigger a
            // relayout so monitor-disconnect / work-area-shrink degradation
            // updates immediately without overlapping guests.
            MonitorDpiService.InvalidateDpiCache();
            _constraintDirty = true;
            _paneContainment.InvalidateAll();
            RequestRelayout(ensureFinalPass: true);
        }
        return IntPtr.Zero;
    }

    internal static void ApplyMonitorMaximizeBounds(
        NativeMethods.MONITORINFO monitorInfo,
        ref NativeMethods.MINMAXINFO minMaxInfo)
    {
        minMaxInfo.ptMaxPosition.x = monitorInfo.rcWork.left - monitorInfo.rcMonitor.left;
        minMaxInfo.ptMaxPosition.y = monitorInfo.rcWork.top - monitorInfo.rcMonitor.top;
        minMaxInfo.ptMaxSize.x = monitorInfo.rcWork.Width;
        minMaxInfo.ptMaxSize.y = monitorInfo.rcWork.Height;
    }

    private void ContainerWindow_Loaded(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        _containerHwnd = hwnd;
        _manager.RegisterContainerHwnd(hwnd);

        if (ContentHost.HostWindowHandle != IntPtr.Zero)
        {
            _contentHostHwnd = ContentHost.HostWindowHandle;
            _manager.RegisterContainerHwnd(_contentHostHwnd);
        }

        // Per-container environment fingerprint (goal §16): active monitor,
        // DPI, container rect, host rect, window state — once at open, so a
        // pasted customer log is self-describing without per-frame noise.
        try
        {
            NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT winRect);
            string hostDesc = "none";
            if (_contentHostHwnd != IntPtr.Zero)
            {
                NativeMethods.GetWindowRect(_contentHostHwnd, out NativeMethods.RECT hostRect);
                hostDesc = $"{hostRect.left},{hostRect.top},{hostRect.Width}x{hostRect.Height}";
            }
            string guestDesc = "none";
            var activeGuest = _viewModel.ActiveTab?.Model;
            if (activeGuest != null)
                guestDesc = $"{activeGuest.ExePath} {NativeMethods.DescribeWindow(activeGuest.Hwnd)}";
            _log.Log($"ENV[container] hwnd=0x{hwnd.ToInt64():X} state={WindowState} container={winRect.left},{winRect.top},{winRect.Width}x{winRect.Height} host={hostDesc} guest=({guestDesc}) " +
                     $"{EnvironmentFingerprint.DescribeWindowMonitor(hwnd)}");
        }
        catch (Exception ex)
        {
            _log.LogException("ENV[container]", ex);
        }

        TabsListBox.PreviewMouseLeftButtonDown += TabsListBox_PreviewMouseLeftButtonDown;
        TabsListBox.PreviewMouseDown += TabsListBox_PreviewMouseDown;
        TabsListBox.MouseMove += TabsListBox_MouseMove;
        TabsListBox.PreviewMouseLeftButtonUp += TabsListBox_PreviewMouseLeftButtonUp;
        TabsListBox.PreviewMouseWheel += TabsListBox_PreviewMouseWheel;

        PreviewKeyDown += ContainerWindow_PreviewKeyDown;
        SplitDividerPopup.Opened += SplitDividerPopup_Opened;
        SplitDividerThumb.DragDelta += SplitDividerThumb_DragDelta;
        SplitDividerThumb.DragCompleted += SplitDividerThumb_DragCompleted;
        SplitDividerThumb.MouseDoubleClick += SplitDividerThumb_MouseDoubleClick;

        // Keep the shepherded active guest glued to the content area as the
        // container itself moves or resizes (a shepherded guest is a sibling
        // top-level window, so this container must reposition it explicitly —
        // there is no WS_CHILD/HwndHost relationship to get this for free).
        // Split-aware: in split mode this re-glues BOTH panes, never the active
        // guest to full width (LayoutShepherdActiveWindow alone would overwrite
        // a split member's half-pane position).
        LocationChanged += ContainerWindow_LocationChanged;
        SizeChanged += ContainerWindow_SizeChanged;
        // The content marker's native HWND is resized inside NativeHwndHost's
        // ArrangeOverride during WPF's layout pass, which runs asynchronously
        // AFTER this window's SizeChanged/StateChanged (the native resize
        // invalidation is queued for the dispatcher, so this Window's layout is
        // still flagged valid — and UpdateLayout() is a no-op — when those fire).
        // That leaves the guest glued to the stale pre-transition size on
        // maximize/restore: neither the marker's own WPF SizeChanged nor
        // UpdateLayout() help (HwndHost does not re-raise SizeChanged for a
        // layout-driven resize, and there is no pending WPF layout yet when the
        // synchronous handlers run). Re-glue instead at DispatcherPriority after
        // layout, by which time the marker's HWND really has its new size.
        LayoutUpdated += ContainerWindow_LayoutUpdated;

        // Debounced periodic re-probe of the visible guest(s)' native minima, so
        // a dynamic minimum (browser sidebar, toolbar, UI-state change) is picked
        // up without probing on every frame or a resize war. Bounded: one probe
        // batch every few seconds, and only re-measures when a guest is visible.
        // Periodic slot: fires on every interval until cancelled/replaced; a
        // re-Loaded container replaces the previous instance safely.
        _constraintRefreshTimer.Schedule(TimeSpan.FromSeconds(5), () =>
        {
            bool hasVisible = IsSplitPresented
                || (ShepherdActiveWindow != null && NativeMethods.IsWindowVisible(ShepherdActiveWindow.Hwnd));
            if (hasVisible)
            {
                _constraintDirty = true;
                // A guest may have gained or lost the ability to fit its pane
                // (e.g. a browser sidebar toggled). Clear refusals so the next
                // relayout re-evaluates every visible guest against its current
                // native minimum — a bounded retry (once per interval), never a
                // per-frame resize war.
                _paneContainment.InvalidateAll();
            }
        }, repeatEveryInterval: true);
    }

    /// <summary>
    /// Re-glues the visible guest(s) to the content area. In split mode both
    /// panes are laid out; otherwise the single active guest is laid out.
    /// </summary>
    private void RelayoutGuests()
    {
        long layoutStart = RuntimeTelemetry.Enabled
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        RuntimeTelemetry.Instance.RecordRelayoutGuests();
        try
        {
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
        }
        finally
        {
            RuntimeTelemetry.Instance.RecordLayoutAdjustFrom(layoutStart);
        }
    }

    /// <summary>
    /// Re-requests relayout only when the container's physical content rect
    /// actually changed. Unchanged <see cref="LayoutUpdated"/> notifications
    /// (e.g. tab-strip reorders during a drag) no longer queue a native
    /// re-glue, eliminating a per-layout relayout amplification source.
    /// </summary>
    private void ContainerWindow_LayoutUpdated(object? sender, EventArgs e)
    {
        if (_containerHwnd == IntPtr.Zero || ContentHost.HostWindowHandle == IntPtr.Zero)
            return;

        NativeMethods.RECT rect = GetContentAreaScreenRect();
        if (!PaneContainmentPolicy.ShouldRequestRelayoutForContentRect(_hasObservedContentRect, _lastObservedContentRect, rect))
            return;

        _lastObservedContentRect = rect;
        _hasObservedContentRect = true;
        RequestRelayout();
    }

    /// <summary>
    /// Schedules a single <see cref="RelayoutGuests"/> per WPF frame through the
    /// shared <see cref="PresentationLayoutCoordinator"/> — the same coalescing
    /// scheduler the deterministic layout/budget tests exercise. All native
    /// movement signals (WM_WINDOWPOSCHANGED, LocationChanged, SizeChanged) and the
    /// post-layout dirty-check event call this; the coordinator ensures only the
    /// first in a frame schedules the work, and the Render-priority callback runs
    /// after WPF has arranged the content marker to its new geometry — so the
    /// guest is re-glued to the final rect exactly once instead of several times
    /// per frame.
    /// </summary>
    private void RequestRelayout(bool ensureFinalPass = false)
    {
        if (_containerHwnd == IntPtr.Zero)
            return;
        RuntimeTelemetry.Instance.RecordRequestRelayout();
        _layoutCoordinator.RequestRelayout(
            scheduleRender: cb => Dispatcher.BeginInvoke(DispatcherPriority.Render, cb),
            execute: () =>
            {
                // Recompute the container's minimum size from the currently visible
                // guest(s) before laying them out, so the min-track clamp (WM_GETMINMAXINFO)
                // and the pane rects agree on the same constraint.
                RefreshSizeConstraint();
                RelayoutGuests();
            },
            ensureFinalPass);
    }

    private void ContainerWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (QuickSwitcherOverlay.IsOpen)
            {
                CloseQuickSwitcher();
                e.Handled = true;
                return;
            }
            if (IsRestorePanelOpen && !_viewModel.IsRenaming)
            {
                CloseRestorePanel();
                e.Handled = true;
                return;
            }
            if (IsCapturePanelOpen && !_viewModel.IsRenaming)
            {
                CloseCapturePanel();
        CloseRestorePanel();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (HandleF2Rename())
            {
                e.Handled = true;
                return;
            }
        }

        Key effectiveKey = ResolveEffectiveKey(e.Key, e.SystemKey);

        if (EmptyStateOverlay.IsOpen && _viewModel.CaptureAllowed && !_viewModel.IsRenaming)
        {
            if (effectiveKey == Key.A && Keyboard.Modifiers == ModifierKeys.Alt)
            {
                OpenCapturePanel();
                e.Handled = true;
                return;
            }
            if (effectiveKey == Key.Enter
                && Keyboard.Modifiers == ModifierKeys.None
                && (ReferenceEquals(e.OriginalSource, this) || ReferenceEquals(e.OriginalSource, TabsListBox)))
            {
                OpenCapturePanel();
                e.Handled = true;
                return;
            }
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return;

        Key key = effectiveKey;

        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.None
            && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.None
            && key == Key.OemComma)
        {
            SettingsRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt
            && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.None)
        {
            if (key == Key.OemOpenBrackets && NudgeSplitRatio(-LayoutGeometryEngine.KeyboardNudgeStep))
            {
                e.Handled = true;
                return;
            }
            if (key == Key.OemCloseBrackets && NudgeSplitRatio(LayoutGeometryEngine.KeyboardNudgeStep))
            {
                e.Handled = true;
                return;
            }
        }

        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.None
            && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.None)
        {
            if (key == Key.K)
            {
                OpenQuickSwitcher();
                e.Handled = true;
                return;
            }

            if (TryGetDigitShortcutIndex(key, out int visibleIndex))
            {
                e.Handled = ActivateVisibleTabAt(visibleIndex);
                return;
            }
        }

        if (key != Key.Tab)
            return;
        e.Handled = NavigateTabs(
            backward: (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
    }

    internal static Key ResolveEffectiveKey(Key key, Key systemKey)
        => key == Key.System ? systemKey : key;

    /// <summary>
    /// The one application-level tab navigation operation. Local Ctrl+Tab and
    /// the foreground-scoped PageUp/PageDown hotkeys both enter here, so split
    /// composite identity, dormant relationships, wraparound, and ordinary
    /// tab cycling remain owned by TabNavigationPolicy and the existing focus
    /// / active-tab mutation paths.
    /// </summary>
    internal bool NavigateTabs(bool backward)
    {
        var decision = TabNavigationPolicy.ResolveCtrlTab(
            _viewModel.Tabs.Select(t => t.Model).ToArray(),
            _viewModel.ActiveTab?.Model,
            backward,
            compositePresented: IsSplitPresented,
            presentedCompositeMembers: IsSplitPresented
                ? _splitController.PresentedComposite?.Members
                : null,
            compositeForeground: _splitController.Foreground);
        if (decision.Kind == TabNavigationPolicy.NavigationKind.NotNavigable || decision.Target == null)
            return false;

        TabViewModel? target = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, decision.Target));
        if (target == null)
            return false;
        if (!_shepherd.IsCurrentCapturedWindow(target.Model))
            return false;

        if (decision.Kind == TabNavigationPolicy.NavigationKind.FocusSplitMember)
            FocusSplitMember(target);
        else
            _viewModel.SetActiveTab(target);

        return true;
    }

    private void ContainerWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (IsAppShuttingDown)
            return;
        if (_viewModel.Tabs.Count == 0)
            return;

        MessageBoxResult result = MessageBoxResult.Cancel;
        IntPtr containerHwnd = _containerHwnd;
        HideSplitDividerPopup();
        _modalElevation.BeginElevatedModal(containerHwnd, _shepherd.RaiseContainerForChrome, ArmClosePromptRaise);
        try
        {
            result = WorkspaceCloseDialog.ShowPrompt(this, _viewModel.Name, _viewModel.Tabs.Count);
        }
        finally
        {
            _modalElevation.EndElevatedModal(containerHwnd, _closePromptRaiseTimer.Cancel);
            // MessageBox is an owned popup, but the guests are independent
            // top-level windows and can already sit above the owner. Reconcile
            // after the modal closes so Cancel leaves the guest stack healthy;
            // Yes/No clear the tabs before this queued pass runs.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_containerHwnd == IntPtr.Zero)
                    return;
                _shepherd.RestoreContainerFromChrome(_containerHwnd);
                if (_viewModel.Tabs.Count == 0)
                    return;
                if (IsSplitPresented)
                    LayoutSplitPanes();
                else
                    LayoutShepherdActiveWindow(forceZOrder: true);
            }));
            if (_modalElevation.ConsumePendingClose())
            {
                if (result == MessageBoxResult.Cancel)
                    Dispatcher.BeginInvoke(new Action(() => Close()));
            }
        }

        switch (result)
        {
            case MessageBoxResult.Yes:
                // A guest may have destroyed itself while the prompt was open,
                // emptying the tab list. Re-validate before acting.
                if (_viewModel.Tabs.Count == 0)
                    return;

                // Snapshot independent native identities while the guests are
                // still captured. CloseGroup deliberately unregisters and
                // removes each capture token, so a later check against the
                // live Shepherd registry would be false by design.
                var windowsToClose = new List<ReleasedWindowCloseTarget>();
                foreach (CapturedWindow window in _viewModel.Tabs.Select(t => t.Model))
                {
                    if (_shepherd.TryCreateReleasedWindowCloseTarget(
                            window,
                            out ReleasedWindowCloseTarget target,
                            out WindowIdentityResult snapshotResult,
                            out string snapshotReason))
                    {
                        windowsToClose.Add(target);
                        continue;
                    }

                    if (snapshotResult == WindowIdentityResult.Mismatch)
                    {
                        _log.Log($"Close-group: skipped already-gone/recycled HWND 0x{window.Hwnd.ToInt64():X} before release ({snapshotReason}).");
                        continue;
                    }

                    _log.Log($"Close-group: released-target snapshot was unverifiable for 0x{window.Hwnd.ToInt64():X} ({snapshotReason}); Yes action cancelled fail-closed.");
                    e.Cancel = true;
                    break;
                }
                if (e.Cancel)
                    break;

                _viewModel.RecordManualCloseForAllMembers();
                if (!_viewModel.CloseGroup())
                {
                    e.Cancel = true;
                    break;
                }
                foreach (ReleasedWindowCloseTarget target in windowsToClose)
                {
                    ReleasedWindowCloseTargetResult verification =
                        _shepherd.VerifyReleasedWindowCloseTarget(target, out string verificationReason);
                    if (verification != ReleasedWindowCloseTargetResult.Match)
                    {
                        _log.Log($"Close-group: skipped HWND 0x{target.Hwnd.ToInt64():X} after release ({verification}, {verificationReason}).");
                        continue;
                    }
                    if (!NativeMethods.PostMessage(target.Hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                        _log.Log($"Close-group: PostMessage(WM_CLOSE) to 0x{target.Hwnd.ToInt64():X} failed: {NativeMethods.FormatLastError()}");
                }
                break;

            case MessageBoxResult.No:
                _viewModel.RecordManualCloseForAllMembers();
                if (!_viewModel.CloseGroup())
                    e.Cancel = true;
                break;

            default:
                e.Cancel = true;
                break;
        }
    }

    /// <summary>
    /// The native MessageBox is created inside <see cref="MessageBox.Show"/>'s
    /// nested modal loop, after the Closing handler has raised the owner. A
    /// single dispatcher tick (not a polling loop) finds that HWND once it
    /// exists and places the dialog itself in the topmost band, above any
    /// independent top-level guest window. The HWND is destroyed with the
    /// dialog; no guest style or parent is changed.
    /// </summary>
    private void ArmClosePromptRaise()
    {
        _closePromptRaiseTimer.Schedule(TimeSpan.FromMilliseconds(50), () =>
        {
            if (!_modalElevation.IsModalOpen)
                return;

            IntPtr dialogHwnd = FindOwnedClosePrompt();
            if (dialogHwnd != IntPtr.Zero)
                _shepherd.RaiseContainerForChrome(dialogHwnd, useTopmostBand: true);
        });
    }

    /// <summary>
    /// Finds this container's close confirmation dialog without trusting its
    /// caption alone. A same-titled foreign window must never receive a z-order
    /// mutation from the prompt reconciliation path.
    /// </summary>
    private IntPtr FindOwnedClosePrompt()
    {
        if (_containerHwnd == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumWindows((candidate, _) =>
        {
            if (!NativeMethods.IsWindowVisible(candidate)
                || !string.Equals(NativeMethods.GetClassNameString(candidate), "#32770", StringComparison.Ordinal))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(candidate, out uint pid);
            if (pid != NativeMethods.CurrentProcessId)
                return true;

            IntPtr directOwner = NativeMethods.GetWindow(candidate, NativeMethods.GW_OWNER);
            IntPtr rootOwner = NativeMethods.GetAncestor(candidate, NativeMethods.GA_ROOTOWNER);
            if (directOwner != _containerHwnd && rootOwner != _containerHwnd)
                return true;

            found = candidate;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private void ContainerWindow_Closed(object? sender, EventArgs e)
    {
        // Tear down coalesced callbacks before dropping state. Disarm the split
        // settle so a queued Rendering handler does not fire against nulled
        // split members after close, and stop the activate reassert timer
        // before clearing the active guest it would reassert (Q5/Q8).
        // OnClosed in ContainerWindow.Split.cs calls the same helper — both
        // sites are deliberately idempotent because Closed cannot assume
        // partial OnClosed ordering; this is the ONLY disarm path.
        ContentRendered -= ContainerWindow_ContentRendered;
        DisarmSplitPresentationSettle();
        _activateReassertTimer.Cancel();
        CloseCapturePanel();
        CloseRestorePanel();
        _constraintRefreshTimer.Cancel();
        _paneContainment.InvalidateAll();
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.EmptiedByPopOut -= ViewModel_EmptiedByPopOut;
        // This is the container's listener, distinct from the view model's
        // strip-projection listener removed by Detach. A retained VM must not
        // keep its closed container and visual tree alive through this event.
        _viewModel.Tabs.CollectionChanged -= Tabs_CollectionChanged;
        _viewModel.Detach();

        // Drop the active-guest authority so any pending WM_ACTIVATE or restore
        // timer that fires after the window has closed cannot act on a released
        // guest (finding #3). Clear() removes the relationship AND the active
        // guest in one controller-owned commit (no ghost dormant non-member),
        // bumps the generation, and disarms the settle.
        _splitController.Clear();
        _guestMoveSizeActive = false;
        _guestMoveSizeGeneration++;
        _stateSettledTimer.Cancel();
        _restoreMinimizedTimer.Cancel();
        // _closePromptRaiseTimer is armed via ArmClosePromptRaise (50ms tick)
        // and may still be pending when the container closes. Cancel it so a
        // pending tick cannot fire post-close against nulled state, and so the
        // timer does not keep the closed window rooted.
        _closePromptRaiseTimer.Cancel();
        // WndProc was added in OnSourceInitialized; remove explicitly so a
        // hidden/reused HwndSource does not keep dispatching to a dead host.
        try
        {
            HwndSource? src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            src?.RemoveHook(WndProc);
        }
        catch { }
        // Remove code-behind event handlers added in Loaded so teardown cannot
        // re-enter drag/split/layout logic or retain subscriptions.
        try { TabsListBox.PreviewMouseLeftButtonDown -= TabsListBox_PreviewMouseLeftButtonDown; } catch { }
        try { TabsListBox.PreviewMouseDown -= TabsListBox_PreviewMouseDown; } catch { }
        try { TabsListBox.MouseMove -= TabsListBox_MouseMove; } catch { }
        try { TabsListBox.PreviewMouseLeftButtonUp -= TabsListBox_PreviewMouseLeftButtonUp; } catch { }
        try { TabsListBox.PreviewMouseWheel -= TabsListBox_PreviewMouseWheel; } catch { }
        try { PreviewKeyDown -= ContainerWindow_PreviewKeyDown; } catch { }
        try { SplitDividerPopup.Opened -= SplitDividerPopup_Opened; } catch { }
        try { SplitDividerThumb.DragDelta -= SplitDividerThumb_DragDelta; } catch { }
        try { SplitDividerThumb.DragCompleted -= SplitDividerThumb_DragCompleted; } catch { }
        try { SplitDividerThumb.MouseDoubleClick -= SplitDividerThumb_MouseDoubleClick; } catch { }
        try { LocationChanged -= ContainerWindow_LocationChanged; } catch { }
        try { SizeChanged -= ContainerWindow_SizeChanged; } catch { }
        try { LayoutUpdated -= ContainerWindow_LayoutUpdated; } catch { }
        if (_splitAffordanceContextMenu != null)
        {
            _splitAffordanceContextMenu.Closed -= SplitAffordanceContextMenu_Closed;
            _splitAffordanceContextMenu.IsOpen = false;
            _splitAffordanceContextMenu = null;
        }
        _viewModel.DeleteGroupRequested -= ViewModel_DeleteGroupRequested;
        ColorContextMenu.Closed -= ColorContextMenu_Closed;
        ColorContextMenu.Opened -= ChromeContextMenu_Opened;
        GroupContextMenu.Opened -= ChromeContextMenu_Opened;
        if (_settings != null && _settingsChangedHandler != null)
        {
            _settings.SettingsChanged -= _settingsChangedHandler;
            _settingsChangedHandler = null;
        }
        TabOverflowContextMenu.Opened -= ChromeContextMenu_Opened;
        TabOverflowContextMenu.IsOpen = false;
        QuickSwitcherOverlay.Opened -= QuickSwitcherOverlay_Opened;
        QuickSwitcherOverlay.Closed -= QuickSwitcherOverlay_Closed;
        CloseQuickSwitcher(restoreFocus: false);
        HideSplitDividerPopup();
        foreach (ContextMenu menu in _chromePopups.ClearAll())
        {
            menu.Opened -= ChromeContextMenu_Opened;
            menu.Closed -= TabContextMenu_Closed;
        }

        // Unregister the HWNDs cached at Loaded time — live reads return
        // IntPtr.Zero by now, which would no-op and leak the stale values.
        _manager.UnregisterContainerHwnd(_containerHwnd);
        if (_contentHostHwnd != IntPtr.Zero)
            _manager.UnregisterContainerHwnd(_contentHostHwnd);
        _containerHwnd = IntPtr.Zero;
        _contentHostHwnd = IntPtr.Zero;
    }

    private void ContainerWindow_StateChanged(object? sender, EventArgs e)
    {
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "" : "";

        if (ShepherdActiveWindow != null || IsSplitPresented)
        {
            // A minimized container has no visible content area to overlay;
            // hide the docked guest(s) along with it. Restoring re-positions and
            // re-shows them (LayoutSplitPanes / LayoutShepherdActiveWindow use
            // SWP_SHOWWINDOW). In split mode BOTH guests must disappear and both
            // must return on restore.
            if (WindowState == WindowState.Minimized)
            {
                HideSplitDividerPopup();
                if (IsSplitPresented)
                {
                    foreach (CapturedWindow member in _splitController.PresentedMembers)
                    {
                        WindowHideOutcome outcome = _shepherd.Hide(member);
                        LogHidePending(member, outcome);
                    }
                }
                else if (ShepherdActiveWindow != null)
                {
                    WindowHideOutcome outcome = _shepherd.Hide(ShepherdActiveWindow);
                    LogHidePending(ShepherdActiveWindow, outcome);
                }
            }
            else
            {
                // Re-glue through the coalescer, NOT synchronously: StateChanged
                // fires before WPF has re-arranged the content marker to the new
                // native size, so the marker's rect is still the pre-transition
                // one here. A synchronous LayoutSplitPanes/LayoutShepherdActiveWindow
                // would read that stale rect and glue both guests to the old
                // pane rectangles for the whole DWM transition (on slower
                // machines the two panes visibly overlap the new content area —
                // the "split panes overlap after maximize/restore" defect).
                // RequestRelayout coalesces the transition into a single
                // post-layout pass (the Render-priority callback runs after the
                // layout pass that resized the marker), re-glueing both panes
                // atomically against the final authoritative rect. On
                // restore-without-resize (e.g. Normal->Minimized->Normal) no
                // layout pass runs; the Render callback itself is the final
                // glue there — either way the pass reads the CURRENT marker
                // rect, never a cached one.
                RequestRelayout();
                // One bounded diagnostic per transition: record the rect read at
                // this (provably stale) moment so a friend-machine episode is
                // diagnosable from the log. Not per-frame; skip in the minimize
                // branch (no geometry to read).
                if (_containerHwnd != IntPtr.Zero)
                {
                    NativeMethods.RECT hostRect = GetContentAreaScreenRect();
                    _log.Log($"STATE[transition] winState={WindowState} hostRect={hostRect.left},{hostRect.top},{hostRect.Width}x{hostRect.Height} (pre-layout read; the coalesced pass applies the final rect)");
                }
            }
        }

        // Lightweight state snapshot after the transition settles. Retained (low
        // volume: once per maximize/restore) as a field-diagnosis aid.
        _stateSettledTimer.Schedule(TimeSpan.FromMilliseconds(750), () =>
            LogStateSnapshot("settled"));
    }


    private void LogStateSnapshot(string phase)
    {
        try
        {
            // This diagnostic is scheduled from Loaded/StateChanged paths;
            // reuse the lifecycle-cached HWND rather than asking WPF to resolve
            // it again during a hot transition.
            IntPtr hwnd = _containerHwnd;
            if (hwnd == IntPtr.Zero)
                return;

            NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT winRect);
            uint dpi = NativeMethods.GetDpiForWindow(hwnd);

            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            NativeMethods.GetMonitorInfo(monitor, ref mi);

            string hostDesc = "none";
            if (ContentHostHwnd != IntPtr.Zero)
            {
                NativeMethods.GetWindowRect(ContentHostHwnd, out NativeMethods.RECT hostRect);
                hostDesc = $"rect={hostRect.left},{hostRect.top},{hostRect.Width}x{hostRect.Height}";
            }

            string guestDesc = "none";
            var active = _viewModel.ActiveTab?.Model;
            if (active != null)
            {
                guestDesc = NativeMethods.DescribeWindow(active.Hwnd);
                guestDesc += $" exe={active.ExePath}";
                if (NativeMethods.IsWindow(active.Hwnd))
                {
                    NativeMethods.GetWindowRect(active.Hwnd, out NativeMethods.RECT guestRect);
                    NativeMethods.RECT docked = GetContentAreaScreenRect();
                    bool isDocked = guestRect.left == docked.left && guestRect.top == docked.top
                        && guestRect.right == docked.right && guestRect.bottom == docked.bottom;
                    guestDesc += $" docked={isDocked}";
                }
            }

            _log.Log($"STATE[{phase}] {EnvironmentFingerprint.Platform} winState={WindowState} container={winRect.left},{winRect.top},{winRect.Width}x{winRect.Height} dpi={dpi} " +
                     $"monitor={mi.rcMonitor.left},{mi.rcMonitor.top},{mi.rcMonitor.Width}x{mi.rcMonitor.Height} work={mi.rcWork.left},{mi.rcWork.top},{mi.rcWork.Width}x{mi.rcWork.Height} " +
                     $"host=({hostDesc}) guest={guestDesc}");
        }
        catch (Exception ex)
        {
            _log.LogException("LogStateSnapshot", ex);
        }
    }

    // Re-entrancy guard for TabsListBox_SelectionChanged. The selection funnel
    // (SetActiveTab -> ActiveTab -> tab IsActive -> the ListBoxItem's TwoWay
    // IsSelected binding -> a NEW SelectionChanged) can echo a selection change
    // back into this handler while the outer call is still on the stack. The
    // IsActive<->IsSelected TwoWay binding then ping-pongs the non-member's
    // selection forever (re-entrant SetActiveTab -> IsActive flip -> IsSelected
    // flip -> SelectionChanged -> ...) and overflows the stack. Every such echo
    // is redundant — the outer call already updated ActiveTab/ActiveIndex — so
    // dropping it changes nothing except terminating the cycle.
    private bool _inSelectionSync;

    private void TabsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_inSelectionSync)
            return;
        if (TabsListBox.SelectedItem is TabViewModel tab)
        {
            // SelectedItem is bound OneWay to ActiveTab (ContainerWindow.xaml),
            // so a programmatic switch first runs SetActiveTab -> SwitchActiveTab
            // (which updates Group.ActiveIndex) and only then echoes back here as
            // a selection change. In that echo case the switch already happened —
            // calling SetActiveTab again would log a second "Switched group" and
            // reset the save debounce for nothing. A genuine user click arrives
            // before any ActiveIndex update, so the indices never match and the
            // switch proceeds exactly as before.
            if (Group.ActiveIndex == _viewModel.Tabs.IndexOf(tab))
                return;
            _inSelectionSync = true;
            try
            {
                _viewModel.SetActiveTab(tab);
            }
            finally
            {
                _inSelectionSync = false;
            }
        }
    }

    internal IntPtr NativeHandle => _containerHwnd;

    /// <summary>
    /// Drops the presentation-side captured tabs after App has released the
    /// native guests during session ending or emergency undock.
    /// </summary>
    internal void ClearReleasedTabsAfterSessionEnding()
    {
        // One controller commit clears relationship + active guest + settle
        // (generation bumped) without issuing native hides — the app has
        // already released the guests.
        HideSplitDividerPopup();
        _splitController.Clear();
        _guestMoveSizeActive = false;
        _guestMoveSizeGeneration++;
        _activateReassertTimer.Cancel();
        _stateSettledTimer.Cancel();
        _restoreMinimizedTimer.Cancel();
        CloseCapturePanel();
        CloseRestorePanel();
        _viewModel.ClearReleasedTabsAfterSessionEnding();
    }

    /// <summary>
    /// Right-clicking a tab opens its context menu (Pop out / Close window)
    /// WITHOUT switching the active tab. WPF's ListBoxItem selects the item on
    /// right-button-down by default, which would silently activate the tab under
    /// the cursor before the menu even opens — making "Pop out" on a background
    /// tab switch the user away from the tab they are looking at. That defeats
    /// the keep-active guarantee in GroupViewModel.ReleaseTab, which is only
    /// reachable when the released tab is genuinely inactive, so it is unreachable
    /// via the context menu while right-click selects first. Swallowing the
    /// routed event at the ListBox leaves selection untouched, and the tab's
    /// context menu is opened manually at the cursor instead.
    /// </summary>
    private void TabsListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src)
            return;
        if (ItemsControl.ContainerFromElement(TabsListBox, src) is not ListBoxItem item)
            return;

        ContextMenu menu;
        FrameworkElement? placementTarget;
        TabViewModel? initiatingTab;

        if (item.DataContext is SplitCompositeViewModel composite)
        {
            // Right-click on the split composite: resolve WHICH half was clicked
            // and target that specific member (its Pop out / Close window), so
            // the menu is never ambiguous about which window an action affects.
            TabViewModel? member = null;
            FrameworkElement? half = null;
            for (DependencyObject? cur = src; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is Border { Tag: string tag } b
                    && (tag is "LEFT" or "RIGHT" or "SLOT2" or "SLOT3"))
                {
                    member = tag switch
                    {
                        "LEFT" => composite.Left,
                        "RIGHT" => composite.Right,
                        "SLOT2" => composite.Third,
                        "SLOT3" => composite.Fourth,
                        _ => null,
                    };
                    half = b;
                    break;
                }
            }
            if (member == null || half == null)
                return;
            initiatingTab = member;
            placementTarget = half;
            menu = CreateSplitCompositeContextMenu(member);
        }
        else
        {
            if (FindTabContextMenuOwner(item) is not FrameworkElement owner || owner.ContextMenu is not ContextMenu existing)
                return;
            menu = existing;
            placementTarget = owner;
            // The right-clicked tab is the split initiator (becomes the LEFT
            // pane). The menu's DataContext is this tab's TabViewModel.
            initiatingTab = (owner as FrameworkElement)?.DataContext as TabViewModel;
        }

        e.Handled = true;
        ConfigureSplitMenuItems(menu, initiatingTab);
        ConfigureTabMenuItems(menu, initiatingTab);
        // Open on a dispatcher callback rather than inline: a context menu
        // opened synchronously inside a mouse-down handler (while the right
        // button is still held) can fail to display or close immediately —
        // deferring past the current input event is the reliable pattern.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() =>
            {
                if (!IsLoaded || _containerHwnd == IntPtr.Zero || menu.IsOpen)
                    return;
                menu.PlacementTarget = placementTarget;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                // Track the open menu so the WM_ACTIVATE reassert guard can
                // see it before the 120ms timer fires (a context menu opened
                // by right-clicking a tab must not be closed by a reassert
                // that steals foreground to the guest).
                _chromePopups.SetOpenTabContextMenu(menu);
                if (_chromePopups.TrackMenu(menu))
                    menu.Closed += TabContextMenu_Closed;
                menu.Opened -= ChromeContextMenu_Opened;
                menu.Opened += ChromeContextMenu_Opened;
                _log.Log("CHROME[tab-menu-open-request]");
                BeginChromePopup();
                menu.IsOpen = true;
                if (!menu.IsOpen)
                    EndChromePopup();
                _log.Log($"CHROME[tab-menu-opened] isOpen={menu.IsOpen}");
            }));
    }

    private void TabContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        _log.Log("CHROME[tab-menu-closed]");
        if (_chromePopups.UntrackClosedMenu(sender, out ContextMenu? closedMenu) && closedMenu != null)
        {
            closedMenu.Opened -= ChromeContextMenu_Opened;
            closedMenu.Closed -= TabContextMenu_Closed;
        }
        EndChromePopup();
    }

    /// <summary>
    /// Builds the split-screen entries on a tab's context menu before it opens.
    /// Idempotent: any previously-added split items (Tag prefix "SPLIT-") are
    /// removed first, then re-added for the current group state.
    /// </summary>
    private void ConfigureSplitMenuItems(ContextMenu menu, TabViewModel? initiatingTab)
    {
        var stale = menu.Items.OfType<MenuItem>()
            .Where(mi => mi.Tag is string s && s.StartsWith("SPLIT-", StringComparison.Ordinal))
            .ToList();
        foreach (var mi in stale)
            menu.Items.Remove(mi);

        int tabCount = _viewModel.Tabs.Count;
        int insertIndex = 0;

        if (tabCount < 2 || initiatingTab == null)
        {
            // Fewer than two eligible captured tabs: show Split screen disabled
            // so the user can see the feature exists but understands a second
            // tab is required (spec §5 — no silent failure after clicking).
            var disabled = new MenuItem { Header = "Split screen", Tag = "SPLIT-ACTION", IsEnabled = false };
            System.Windows.Automation.AutomationProperties.SetAutomationId(disabled, "SplitScreen");
            menu.Items.Insert(insertIndex++, disabled);
            return;
        }

        bool isCurrentSplitMember = initiatingTab != null && IsSplitMember(initiatingTab.Model);
        if (!isCurrentSplitMember && tabCount == 2)
        {
            // Exactly two tabs: direct action (auto-selects the sole other tab).
            var action = new MenuItem { Header = "Split screen", Tag = "SPLIT-ACTION", DataContext = initiatingTab };
            System.Windows.Automation.AutomationProperties.SetAutomationId(action, "SplitScreen");
            action.Click += SplitScreenMenuItem_Click;
            menu.Items.Insert(insertIndex++, action);
        }
        else if (!isCurrentSplitMember)
        {
            // Three or more tabs: submenu of candidate partners (excluding the
            // initiating tab). Selecting one puts initiating -> LEFT, candidate -> RIGHT.
            var submenu = new MenuItem { Header = "Split screen", Tag = "SPLIT-SUBMENU", DataContext = initiatingTab };
            System.Windows.Automation.AutomationProperties.SetAutomationId(submenu, "SplitScreen");
            foreach (var candidate in _viewModel.Tabs.Where(t => !ReferenceEquals(t, initiatingTab)))
            {
                var child = new MenuItem
                {
                    Header = candidate.Title,
                    Icon = candidate.Icon != null
                        ? new System.Windows.Controls.Image
                        {
                            Source = candidate.Icon,
                            Width = 16,
                            Height = 16,
                            Stretch = Stretch.Uniform,
                        }
                        : null,
                    Tag = "SPLIT-CANDIDATE",
                    DataContext = candidate,
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(child, "SplitCandidate");
                child.Click += SplitCandidateMenuItem_Click;
                submenu.Items.Add(child);
            }
            menu.Items.Insert(insertIndex++, submenu);
        }

        // When a split relationship is defined, offer a way out from the split
        // members' menus. The initiating member deliberately omitted the
        // reconfiguration entry above; Exit remains available in both the
        // presented and dormant states.
        if (IsSplitRelationshipDefined)
        {
            var exitItem = new MenuItem { Header = "Exit split screen", Tag = "SPLIT-EXIT" };
            System.Windows.Automation.AutomationProperties.SetAutomationId(exitItem, "ExitSplitScreen");
            exitItem.Click += ExitSplitMenuItem_Click;
            menu.Items.Add(exitItem);
        }
    }

    private void SplitScreenMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is TabViewModel leftTab)
            StartSplitFrom(leftTab);
    }

    private void SplitCandidateMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is TabViewModel rightTab
            && mi.Parent is MenuItem parent && parent.DataContext is TabViewModel leftTab)
            StartSplitFrom(leftTab, rightTab);
    }

    private void ExitSplitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ExitSplit();
    }

    /// <summary>
    /// Opens the persistent Split control's action list. The projection is
    /// rebuilt from current references on every open; it is never a second
    /// split state machine. Each click is revalidated against the live tabs and
    /// controller state because a member can disappear while the menu is open.
    /// </summary>
    private void SplitAffordance_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement placementTarget || _modalElevation.IsModalOpen)
            return;

        var tabs = _viewModel.Tabs.Select(t => t.Model).ToArray();
        SplitAffordanceMenuState state = SplitAffordancePolicy.Build(
            tabs,
            _viewModel.ActiveTab?.Model,
            _splitController,
            _shepherd.IsCurrentCapturedWindow);

        var menu = new ContextMenu();
        System.Windows.Automation.AutomationProperties.SetAutomationId(menu, "SplitAffordanceMenu");
        if (state.Actions.Count == 0)
        {
            var unavailable = new MenuItem
            {
                Header = state.ToolTip,
                IsEnabled = false,
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(unavailable, "SplitAffordanceUnavailable");
            menu.Items.Add(unavailable);
        }
        else
        {
            SplitAffordanceActionKind? previousKind = null;
            foreach (SplitAffordanceAction action in state.Actions)
            {
                if (previousKind.HasValue && ShouldInsertSplitMenuSeparator(previousKind.Value, action.Kind))
                    menu.Items.Add(new Separator());

                var item = new MenuItem
                {
                    Header = DescribeSplitAffordanceAction(action),
                    Tag = action,
                };
                if (action.Kind == SplitAffordanceActionKind.SetRatioPreset && action.Ratio.HasValue)
                {
                    item.IsCheckable = true;
                    item.IsChecked = Math.Abs(_splitController.PrimaryRatio - action.Ratio.Value) < 0.015;
                }
                System.Windows.Automation.AutomationProperties.SetAutomationId(item, SplitAffordanceAutomationId(action));
                System.Windows.Automation.AutomationProperties.SetHelpText(item, state.ToolTip);
                item.Click += SplitAffordanceMenuItem_Click;
                menu.Items.Add(item);
                previousKind = action.Kind;
            }
        }

        menu.Closed += SplitAffordanceContextMenu_Closed;
        menu.Opened -= ChromeContextMenu_Opened;
        menu.Opened += ChromeContextMenu_Opened;
        _splitAffordanceContextMenu = menu;
        e.Handled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsLoaded || !ReferenceEquals(_splitAffordanceContextMenu, menu))
                return;
            menu.PlacementTarget = placementTarget;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            BeginChromePopup();
            menu.IsOpen = true;
        }));
    }

    private void SplitAffordanceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not SplitAffordanceAction action)
            return;

        var tabs = _viewModel.Tabs.Select(t => t.Model).ToArray();
        if (!SplitAffordancePolicy.IsActionCurrent(
                action,
                tabs,
                _splitController,
                _shepherd.IsCurrentCapturedWindow))
        {
            _log.Log("SPLIT[affordance-stale] action rejected because its captured-window identity is no longer current.");
            e.Handled = true;
            return;
        }

        switch (action.Kind)
        {
            case SplitAffordanceActionKind.CreatePair:
            {
                TabViewModel? left = FindTab(action.Source);
                TabViewModel? right = FindTab(action.Target);
                if (left != null && right != null)
                    StartSplitFrom(left, right);
                break;
            }
            case SplitAffordanceActionKind.CreateDisjointPair:
            {
                if (action.Source != null && action.Target != null)
                    CreateDisjointSplitPair(action.Source, action.Target);
                break;
            }
            case SplitAffordanceActionKind.FocusLeft:
            case SplitAffordanceActionKind.FocusRight:
            case SplitAffordanceActionKind.FocusSlot:
            case SplitAffordanceActionKind.ResumeLeft:
            case SplitAffordanceActionKind.ResumeRight:
            case SplitAffordanceActionKind.ResumeComposite:
            {
                TabViewModel? member = FindTab(action.Target);
                if (member != null)
                    FocusSplitMember(member);
                break;
            }
            case SplitAffordanceActionKind.ToggleMaximizePane:
                ToggleTemporaryPaneMaximize(action.Target);
                break;
            case SplitAffordanceActionKind.SwapPanes:
                SwapSplitPanes();
                break;
            case SplitAffordanceActionKind.ToggleOrientation:
                ToggleSplitOrientation();
                break;
            case SplitAffordanceActionKind.SetRatioPreset:
                if (action.Ratio.HasValue)
                    ApplySplitRatio(action.Ratio.Value, persist: true);
                break;
            case SplitAffordanceActionKind.ApplyPreset:
                if (action.Preset.HasValue)
                    ApplySplitPreset(action.Preset.Value);
                break;
            case SplitAffordanceActionKind.ToggleDividerMode:
                ToggleSplitDividerMode();
                break;
            case SplitAffordanceActionKind.EndRelationship:
            case SplitAffordanceActionKind.EndComposite:
                ExitSplit(compositeId: action.CompositeId);
                break;
        }

        e.Handled = true;
    }

    private TabViewModel? FindTab(CapturedWindow? target)
        => target == null
            ? null
            : _viewModel.Tabs.FirstOrDefault(tab => ReferenceEquals(tab.Model, target));

    private static bool ShouldInsertSplitMenuSeparator(SplitAffordanceActionKind previous, SplitAffordanceActionKind current)
    {
        if (current is SplitAffordanceActionKind.EndRelationship or SplitAffordanceActionKind.ResumeComposite or SplitAffordanceActionKind.CreateDisjointPair)
            return previous != current;
        if (previous is SplitAffordanceActionKind.FocusRight or SplitAffordanceActionKind.FocusSlot or SplitAffordanceActionKind.ResumeRight
            && current is SplitAffordanceActionKind.ToggleMaximizePane or SplitAffordanceActionKind.SwapPanes)
            return true;
        if (previous == SplitAffordanceActionKind.ToggleOrientation
            && current == SplitAffordanceActionKind.SetRatioPreset)
            return true;
        if (previous == SplitAffordanceActionKind.SetRatioPreset
            && current is SplitAffordanceActionKind.ApplyPreset or SplitAffordanceActionKind.ToggleDividerMode)
            return true;
        if (previous == SplitAffordanceActionKind.ApplyPreset
            && current == SplitAffordanceActionKind.ToggleDividerMode)
            return true;
        if (previous == SplitAffordanceActionKind.CreatePair
            && current == SplitAffordanceActionKind.ApplyPreset)
            return true;
        return false;
    }

    private string DescribeSplitAffordanceAction(SplitAffordanceAction action)
    {
        bool isRows = _splitController.Preset is LayoutPresetKind.DualRows or LayoutPresetKind.TripleMainTop;
        string firstSlot = isRows ? "Top" : "Left";
        string secondSlot = isRows ? "Bottom" : "Right";

        return action.Kind switch
        {
            SplitAffordanceActionKind.CreatePair
                => $"Split with {FindTab(action.Target)?.Title ?? "another tab"}",
            SplitAffordanceActionKind.CreateDisjointPair
                => $"New split with {FindTab(action.Target)?.Title ?? "another tab"}",
            SplitAffordanceActionKind.FocusLeft
                => $"Focus {firstSlot}: {FindTab(action.Target)?.Title ?? firstSlot}",
            SplitAffordanceActionKind.FocusRight
                => $"Focus {secondSlot}: {FindTab(action.Target)?.Title ?? secondSlot}",
            SplitAffordanceActionKind.FocusSlot
                => $"Focus Pane {action.SlotIndex + 1}: {FindTab(action.Target)?.Title ?? $"Pane {action.SlotIndex + 1}"}",
            SplitAffordanceActionKind.ResumeLeft
                => $"Resume split ({firstSlot}: {FindTab(action.Target)?.Title ?? firstSlot})",
            SplitAffordanceActionKind.ResumeRight
                => $"Resume split ({secondSlot}: {FindTab(action.Target)?.Title ?? secondSlot})",
            SplitAffordanceActionKind.ResumeComposite
                => $"Resume layout: {DescribeCompositeSummary(action.CompositeId, action.Target)}",
            SplitAffordanceActionKind.EndComposite
                => $"End layout: {DescribeCompositeSummary(action.CompositeId, action.Target)}",
            SplitAffordanceActionKind.ToggleMaximizePane
                => _splitController.IsTemporarilyMaximized
                    ? "Restore layout"
                    : $"Maximize pane: {FindTab(action.Target)?.Title ?? "Active"}",
            SplitAffordanceActionKind.SwapPanes => "Swap panes",
            SplitAffordanceActionKind.ToggleOrientation => _splitController.Preset switch
            {
                LayoutPresetKind.DualRows => "Side by Side",
                LayoutPresetKind.DualColumns => "Top and Bottom",
                LayoutPresetKind.TripleMainLeft => "3-Pane Main Top",
                LayoutPresetKind.TripleMainTop => "3-Pane Columns",
                LayoutPresetKind.TripleColumns => "3-Pane Main Left",
                _ => "Switch layout",
            },
            SplitAffordanceActionKind.SetRatioPreset => DescribeRatioPreset(action.Ratio ?? 0.5),
            SplitAffordanceActionKind.ApplyPreset => DescribeLayoutPreset(action.Preset ?? LayoutPresetKind.DualColumns),
            SplitAffordanceActionKind.ToggleDividerMode
                => _splitController.DividerThicknessDip > 0 ? "Divider: 0px flush" : "Divider: 4px gutter",
            SplitAffordanceActionKind.EndRelationship => "End split",
            _ => "Split action",
        };
    }

    private string DescribeCompositeSummary(Guid? compositeId, CapturedWindow? fallbackTarget)
    {
        LiveComposite? composite = compositeId.HasValue ? _splitController.FindCompositeById(compositeId.Value) : null;
        if (composite == null)
            return FindTab(fallbackTarget)?.Title ?? "Layout";
        return string.Join(" | ", composite.Members.Select(m => FindTab(m)?.Title ?? "Tab"));
    }

    private static string DescribeLayoutPreset(LayoutPresetKind preset) => preset switch
    {
        LayoutPresetKind.DualColumns => "2-Pane Side by Side",
        LayoutPresetKind.DualRows => "2-Pane Top and Bottom",
        LayoutPresetKind.TripleMainLeft => "3-Pane Main Left",
        LayoutPresetKind.TripleMainTop => "3-Pane Main Top",
        LayoutPresetKind.TripleColumns => "3-Pane Columns",
        LayoutPresetKind.QuadGrid => "4-Pane Grid",
        _ => preset.ToString(),
    };

    private static string DescribeRatioPreset(double ratio)
    {
        int first = (int)Math.Round(ratio * 100);
        int second = 100 - first;
        return $"Ratio {first}/{second}";
    }

    private static string SplitAffordanceAutomationId(SplitAffordanceAction action)
    {
        if (action.Kind == SplitAffordanceActionKind.CreatePair && action.Target != null)
            return $"SplitPartner_{action.Target.Hwnd.ToInt64():X}";
        if (action.Kind == SplitAffordanceActionKind.CreateDisjointPair && action.Target != null)
            return $"SplitDisjointPartner_{action.Target.Hwnd.ToInt64():X}";
        if (action.Kind == SplitAffordanceActionKind.SetRatioPreset && action.Ratio.HasValue)
            return $"SplitAction_SetRatioPreset_{(int)Math.Round(action.Ratio.Value * 100)}";
        if (action.Kind == SplitAffordanceActionKind.ApplyPreset && action.Preset.HasValue)
            return $"SplitAction_ApplyPreset_{action.Preset.Value}";
        if (action.Kind == SplitAffordanceActionKind.FocusSlot && action.SlotIndex >= 0)
            return $"SplitAction_FocusSlot_{action.SlotIndex + 1}";
        return $"SplitAction_{action.Kind}";
    }

    private void SplitAffordanceContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            menu.Opened -= ChromeContextMenu_Opened;
            menu.Closed -= SplitAffordanceContextMenu_Closed;
        }
        if (ReferenceEquals(_splitAffordanceContextMenu, sender))
            _splitAffordanceContextMenu = null;
        EndChromePopup();
    }

    /// <summary>
    /// True when the user is interacting with the container's own chrome rather
    /// than intending to foreground the guest: an open tab context menu (Pop out /
    /// Close window), the open accent-color menu, or the group rename box being
    /// edited. The WM_ACTIVATE reassert uses this to avoid stealing foreground
    /// from a chrome interaction 120ms after the click that opened it — doing so
    /// would close the menu / drop focus out of the rename box.
    /// </summary>
    private bool IsContainerChromeInteractionActive()
    {
        if (_chromePopups.IsOpenTabContextMenuVisible) return true;
        if (_splitAffordanceContextMenu is { IsOpen: true }) return true;
        if (ColorContextMenu.IsOpen) return true;
        if (GroupContextMenu.IsOpen) return true;
        if (TabOverflowContextMenu.IsOpen) return true;
        if (QuickSwitcherOverlay.IsOpen) return true;
        if (IsCapturePanelOpen) return true;
        if (IsRestorePanelOpen) return true;
        if (_viewModel.IsRenaming) return true;
        if (_renamingTab != null) return true;
        // The close-group/delete-group confirm dialog is an owned modal over the
        // container: the 120ms WM_ACTIVATE reassert would otherwise raise the
        // docked guest ABOVE it and cover its buttons (observed live: clicking
        // the container's × opens the prompt, the reassert fires 120ms later,
        // WindowFromPoint at the Yes button resolves to the guest).
        if (_modalElevation.IsModalOpen) return true;
        return false;
    }

    /// <summary>
    /// Returns true while a delayed presentation reassert still belongs to
    /// this TabDock workspace. The foreground may be the container, either
    /// visible split member, the selected single guest, or an owned WPF
    /// transient; any unrelated HWND means the delayed callback is stale and
    /// must not raise or foreground a guest.
    /// </summary>
    private bool IsWorkspaceForegroundForReassert(CapturedWindow activeWindow)
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == _containerHwnd
            || foreground == activeWindow.Hwnd
            || (IsSplitPresented
                && (foreground == _splitController.Left?.Hwnd
                    || foreground == _splitController.Right?.Hwnd)))
        {
            return true;
        }

        return IsCurrentForegroundContext(foreground);
    }

    /// <summary>
    /// Finds the element that owns the tab's context menu by walking the visual
    /// tree under a tab's ListBoxItem — the menu is declared on the Border in
    /// the tab's DataTemplate (Views/ContainerWindow.xaml), not on the
    /// ListBoxItem itself.
    /// </summary>
    private static FrameworkElement? FindTabContextMenuOwner(DependencyObject item)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(item);
        while (stack.Count > 0)
        {
            DependencyObject cur = stack.Pop();
            if (cur is FrameworkElement fe && fe.ContextMenu != null)
                return fe;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(cur); i++)
                stack.Push(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    private void TitleText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            BeginRename();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Enters rename mode and focuses the editor. The RenameBox is Collapsed until
    /// the IsRenaming DataTrigger applies after a layout pass, and Focus() on a
    /// not-yet-visible element is a no-op (keystrokes would go nowhere), so focus is
    /// applied when the box actually becomes visible.
    /// </summary>
    private void BeginRename()
    {
        _viewModel.IsRenaming = true;

        if (RenameBox.IsVisible)
        {
            FocusRenameBox();
            return;
        }

        DependencyPropertyChangedEventHandler? handler = null;
        handler = (_, args) =>
        {
            if (RenameBox.IsVisible)
            {
                RenameBox.IsVisibleChanged -= handler;
                FocusRenameBox();
            }
        };
        RenameBox.IsVisibleChanged += handler;
    }

    private void FocusRenameBox()
    {
        RenameBox.Focus();
        Keyboard.Focus(RenameBox);
        RenameBox.SelectAll();
    }

    private void RenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_cancelingRename)
        {
            _cancelingRename = false;
            return;
        }
        if (!_viewModel.IsRenaming)
            return;

        _viewModel.IsRenaming = false;
        _manager.SaveState();
    }

    private void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // Commit explicitly and clear IsRenaming before SaveState so the
            // collapse-induced LostFocus does not trigger a duplicate SaveState.
            RenameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _viewModel.IsRenaming = false;
            _manager.SaveState();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            // Guard against LostFocus saving an abandoned edit when the box collapses.
            _cancelingRename = true;
            try
            {
                RenameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                _viewModel.IsRenaming = false;
            }
            finally
            {
                if (!RenameBox.IsKeyboardFocusWithin)
                    _cancelingRename = false;
            }
            e.Handled = true;
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ColorChip_Click(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _containerHwnd == IntPtr.Zero || ColorContextMenu.IsOpen)
            return;
        BeginChromePopup();
        ColorContextMenu.PlacementTarget = (UIElement)sender;
        ColorContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ColorContextMenu.IsOpen = true;
        if (!ColorContextMenu.IsOpen)
            EndChromePopup();
    }

    private void ColorContextMenu_Closed(object? sender, RoutedEventArgs e) => EndChromePopup();

    private void GroupButton_Click(object sender, RoutedEventArgs e)
    {
        GroupContextMenu.Items.Clear();
        foreach (Group group in _manager.Groups)
        {
            var item = new MenuItem
            {
                Header = group.Name,
                IsChecked = ReferenceEquals(group, Group),
                Tag = group
            };
            item.Click += GroupMenuItem_Click;
            GroupContextMenu.Items.Add(item);
        }

        if (GroupContextMenu.Items.Count > 0)
            GroupContextMenu.Items.Add(new Separator());

        var dashboardItem = new MenuItem { Header = "Dashboard", Tag = "DASHBOARD" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(dashboardItem, "OpenDashboard");
        dashboardItem.Click += (_, _) => DashboardRequested?.Invoke(this, EventArgs.Empty);
        GroupContextMenu.Items.Add(dashboardItem);

        var settingsItem = new MenuItem { Header = "Settings", InputGestureText = "Ctrl+,", Tag = "SETTINGS" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(settingsItem, "OpenSettings");
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        GroupContextMenu.Items.Add(settingsItem);

        if (Group.PersistedTabs.Count > 0)
        {
            var restoreItem = new MenuItem { Header = "Restore workspace", Tag = "RESTORE-WORKSPACE" };
            System.Windows.Automation.AutomationProperties.SetAutomationId(restoreItem, "RestoreWorkspace");
            restoreItem.Click += (_, _) => RestoreWorkspaceRequested?.Invoke(this, Group);
            GroupContextMenu.Items.Add(restoreItem);
        }

        var saveTemplateItem = new MenuItem { Header = "Save as template", Tag = "SAVE-TEMPLATE" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(saveTemplateItem, "SaveAsTemplate");
        saveTemplateItem.Click += (_, _) => SaveAsTemplateRequested?.Invoke(this, Group);
        GroupContextMenu.Items.Add(saveTemplateItem);

        GroupContextMenu.Items.Add(new Separator());

        var newGroup = new MenuItem { Header = "+ New workspace", Tag = "NEW-GROUP" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(newGroup, "NewGroup");
        newGroup.Click += NewGroupMenuItem_Click;
        GroupContextMenu.Items.Add(newGroup);

        var renameGroup = new MenuItem { Header = "Rename workspace", Tag = "RENAME-GROUP" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(renameGroup, "RenameGroup");
        renameGroup.Click += RenameGroupMenuItem_Click;
        GroupContextMenu.Items.Add(renameGroup);

        var deleteGroup = new MenuItem { Header = "Delete workspace", Tag = "DELETE-GROUP" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(deleteGroup, "DeleteGroup");
        deleteGroup.Click += DeleteGroupMenuItem_Click;
        GroupContextMenu.Items.Add(deleteGroup);

        if (!IsLoaded || _containerHwnd == IntPtr.Zero || GroupContextMenu.IsOpen)
            return;

        GroupContextMenu.PlacementTarget = (UIElement)sender;
        GroupContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        // Open on a dispatcher callback (matching the tab context-menu pattern)
        // so the popup HWND is created after the current input event settles;
        // together with the GroupContextMenu.IsOpen check in
        // IsContainerChromeInteractionActive this keeps the 120ms WM_ACTIVATE
        // reassert from stealing foreground from the guest while the menu is open.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsLoaded || _containerHwnd == IntPtr.Zero || GroupContextMenu.IsOpen)
                return;
            BeginChromePopup();
            GroupContextMenu.IsOpen = true;
            if (!GroupContextMenu.IsOpen)
                EndChromePopup();
        }));
    }

    private void GroupMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Group group } && !ReferenceEquals(group, Group))
            GroupSelectedRequested?.Invoke(this, new GroupSelectionEventArgs(group));
    }

    private void NewGroupMenuItem_Click(object sender, RoutedEventArgs e) =>
        NewGroupRequested?.Invoke(this, EventArgs.Empty);

    private void RenameGroupMenuItem_Click(object sender, RoutedEventArgs e) => BeginRename();

    private void DeleteGroupMenuItem_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DeleteGroupCommand.Execute(null);

    private void GroupContextMenu_Closed(object? sender, RoutedEventArgs e) => EndChromePopup();

    /// <summary>
    /// Transient chrome popups (ContextMenu / Popup) are independent HWNDs owned
    /// by the container. The popup HWND itself is responsible for being above the
    /// guest; the opaque container must stay BELOW the guest so the guest's
    /// content region remains visible around the popup. This replaces the prior
    /// container-wide raise (which blanked the content area) with a scoped
    /// popup-only elevation model. The depth counter handles nested/overlapping
    /// chrome (e.g. a tab menu opening while the split menu is still closing)
    /// without premature restore. When the popup closes, the guest receives a
    /// foreground handoff only if the container is still the foreground window;
    /// a close caused by another application taking focus must not steal it back.
    /// </summary>
    private void ChromeContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            ReassertChromePopupPresentation(menu);
    }

    private void ReassertChromePopupPresentation(ContextMenu menu)
    {
        if (!_chromePopups.IsPopupActive
            || _modalElevation.IsModalOpen
            || _containerHwnd == IntPtr.Zero
            || !menu.IsOpen)
            return;

        // Opened fires after WPF has created and shown the ContextMenu HWND. Use
        // that HWND as the native insertion anchor: the popup remains above the
        // normal-band guests, while the guests remain above the opaque
        // foreground container without receiving foreground activation.
        HwndSource? popupSource = PresentationSource.FromVisual(menu) as HwndSource;
        IntPtr popupHwnd = popupSource?.Handle ?? IntPtr.Zero;
        if (popupHwnd == IntPtr.Zero)
        {
            _log.Log("CHROME[popup-presentation] popup HWND unavailable at Opened; presentation left unchanged.");
            return;
        }

        if (IsSplitPresented)
        {
            LayoutSplitPanes();
            IReadOnlyList<CapturedWindow> ordered = GetOrderedPresentedSplitMembers();
            if (ordered.Count == 0)
                return;

            _shepherd.PairGuestsBelowPopup(_containerHwnd, popupHwnd, ordered);
            return;
        }

        if (ShepherdActiveWindow is { } active
            && NativeMethods.IsWindowVisible(active.Hwnd))
        {
            LayoutShepherdActiveWindow(forceZOrder: true);
            _shepherd.PairGuestsBelowPopup(_containerHwnd, popupHwnd, active);
        }
    }

    private void BeginChromePopup()
    {
        HideSplitDividerPopup();
        if (_chromePopups.BeginPopup())
            _log.Log("CHROME[popup-open]");
    }

    private void EndChromePopup()
    {
        if (!_chromePopups.EndPopup())
            return;
        _log.Log("CHROME[popup-closed-restore-request]");
        // Let WPF finish destroying/closing the popup HWND before reconciling the
        // guest stack. This is one explicit transition, not a repair timer.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ReconcileAfterTransientChromeClosed));
    }

    private void ReconcileAfterTransientChromeClosed()
    {
        if (_chromePopups.IsPopupActive || _modalElevation.IsModalOpen || _containerHwnd == IntPtr.Zero)
            return;

        // The popup can close because the user clicked another application. In
        // that case the foreground transition is intentional and TabDock must
        // remain behind that application. Only repair foreground when the
        // container still owns it after WPF has destroyed the popup HWND.
        bool containerOwnsForeground = NativeMethods.GetForegroundWindow() == _containerHwnd;

        if (IsSplitPresented)
        {
            if (!containerOwnsForeground || NativeMethods.GetForegroundWindow() != _containerHwnd)
                return;

            LayoutSplitPanes(forceZOrder: true);

            // Native z-order writes are synchronous, but the desktop can still
            // change between the ownership check and the foreground handoff.
            // Revalidate after layout so a late unrelated activation cannot be
            // overwritten by SetForeground.
            if (NativeMethods.GetForegroundWindow() != _containerHwnd)
                return;

            CapturedWindow? active = _splitController.Foreground;
            if (active != null
                && IsSplitMember(active)
                && NativeMethods.IsWindowVisible(active.Hwnd))
            {
                _shepherd.SetForeground(active);
            }

            return;
        }

        if (!containerOwnsForeground
            || NativeMethods.GetForegroundWindow() != _containerHwnd
            || ShepherdActiveWindow is not { } activeWindow
            || !NativeMethods.IsWindowVisible(activeWindow.Hwnd))
        {
            return;
        }

        LayoutShepherdActiveWindow(forceZOrder: true);

        // See the split branch above: never turn a stale popup-close callback
        // into a foreground steal after the native layout has completed.
        if (NativeMethods.GetForegroundWindow() != _containerHwnd)
            return;

        if (TryGetContentAreaScreenRect(out NativeMethods.RECT contentRect))
        {
            _shepherd.BringToFront(activeWindow, _containerHwnd, contentRect);
        }
        else
        {
            _log.Log("LAYOUT[skip] popup-close foreground handoff: content marker bounds were unavailable.");
        }
    }

    private void ColorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string color)
        {
            _viewModel.AccentColor = color;
            _manager.SaveState();
        }
    }

    private void AddWindow_Click(object sender, RoutedEventArgs e)
    {
        // Toggle the inline capture surface: a second click on the same button
        // closes it, matching the behaviour of the other chrome popups. The
        // close-confirm prompt still takes precedence.
        if (_modalElevation.IsModalOpen || !_manager.CaptureAllowed)
            return;
        if (IsCapturePanelOpen)
            CloseCapturePanel();
        else
            _viewModel.RequestAddWindows();
    }

    private static bool TryGetTabFromButton(object sender, out TabViewModel tab)
    {
        if (sender is Button { DataContext: TabViewModel value })
        {
            tab = value;
            return true;
        }

        tab = null!;
        return false;
    }

    private void PopOutTab(TabViewModel tab)
    {
        _log.Log($"TAB[popout-button] guest=0x{tab.Model.Hwnd.ToInt64():X}");
        EndDrag();
        _viewModel.DetachTabManually(tab);
    }

    private void TabClose_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetTabFromButton(sender, out TabViewModel tab))
            PopOutTab(tab);
        e.Handled = true;
    }

    /// <summary>
    /// LEFT/RIGHT half click on the composite split tab: focus/activate that
    /// member while keeping split mode and BOTH panes visible. The partner must
    /// never be hidden by a half click (the pre-composite tab-selection path
    /// could misinterpret one split member as needing to hide the other).
    /// </summary>
    private bool FocusSplitHalf(Border half)
    {
        if (half.Tag is not string side)
            return false;
        if (half.DataContext is not SplitCompositeViewModel composite)
            return false;

        TabViewModel? target = ResolveCompositeSlot(composite, side);
        if (target == null)
            return false;
        // Keyboard and mouse activation both route through the canonical
        // member-focus operation so split semantics cannot drift.
        FocusSplitMember(target);
        return true;
    }

    private void SplitHalf_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space))
            return;
        // The close button and inline rename box are nested inside the focusable
        // half. Their own handlers own Enter/Space; do not let the bubbled key
        // also focus the half and produce a second action.
        for (DependencyObject? cur = e.OriginalSource as DependencyObject; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is Button or TextBox)
                return;
        }
        if (sender is Border half && FocusSplitHalf(half))
            e.Handled = true;
    }

    private void SplitHalf_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border half)
            return;
        // The half's own × button and inline rename box handle their clicks;
        // ignore clicks that land on them (PreviewMouseLeftButtonDown tunnels
        // root-first, so this half handler runs before the child's own handler).
        for (DependencyObject? cur = e.OriginalSource as DependencyObject; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is Button or TextBox)
                return;
        }
        if (FocusSplitHalf(half))
            e.Handled = true;
    }

    /// <summary>
    /// Middle-click on a composite half pops that specific member out (browser
    /// tab semantics per half).
    /// </summary>
    private void SplitHalf_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
            return;
        if (sender is not Border half || half.Tag is not string side)
            return;
        if (half.DataContext is not SplitCompositeViewModel composite)
            return;
        TabViewModel? target = ResolveCompositeSlot(composite, side);
        if (target == null)
            return;
        e.Handled = true;
        EndDrag();
        HandleMiddleClickTab(target);
    }

    /// <summary>
    /// × on a composite slot pops that specific member out via the existing
    /// HandleSplitMemberRemoved path.
    /// </summary>
    private bool PopOutSplitHalf(Button button)
    {
        if (button.Tag is not string side)
            return false;
        if (button.DataContext is not SplitCompositeViewModel composite)
            return false;
        TabViewModel? target = ResolveCompositeSlot(composite, side);
        if (target == null)
            return false;
        _log.Log($"TAB[popout-button] guest=0x{target.Model.Hwnd.ToInt64():X} (split half)");
        EndDrag();
        _viewModel.DetachTabManually(target);
        return true;
    }

    private void SplitHalfClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            PopOutSplitHalf(button);
        e.Handled = true;
    }

    public void OpenCapturePanel()
    {
        if (_capturePicker != null || !_manager.CaptureAllowed)
            return;

        CloseRestorePanel();
        _capturePicker = new CapturePickerViewModel(_manager, _icons, _log);
        _capturePicker.SelectedGroupOption = _capturePicker.Groups
            .FirstOrDefault(g => g.Id == Group.Id) ?? _capturePicker.Groups.FirstOrDefault();
        _capturePicker.GroupingRequested += InlineCapture_GroupingRequested;
        _capturePicker.Canceled += InlineCapture_Canceled;
        CapturePanel.DataContext = _capturePicker;
        CapturePanel.Visibility = Visibility.Visible;
        UpdateLayout();
        RelayoutGuests();
    }

    private void InlineCapture_GroupingRequested(object? sender, EventArgs e)
    {
        if (_capturePicker == null)
            return;

        // Same transaction UX as the picker path (R21-014): attempt every
        // selected target, keep the successes, then ONE owner-modal summary —
        // per-failure modals would disable the container once per failing
        // target while an admitted guest sits visible above it.
        var candidates = _capturePicker.Windows.Where(w => w.IsSelected).ToList();
        var failures = new List<CaptureFailureReport.Failure>();
        foreach (var candidate in candidates)
        {
            string? error = CaptureWindow(candidate.ToCaptureTarget());
            if (error != null)
            {
                var failure = new CaptureFailureReport.Failure(candidate.Title, candidate.Hwnd, error);
                _log.Log($"Inline capture failed for {CaptureFailureReport.LogLine(failure)}");
                failures.Add(failure);
            }
        }
        CloseCapturePanel();
        CloseRestorePanel();
        if (failures.Count > 0)
        {
            ShowElevatedContainerMessageBox(
                CaptureFailureReport.Build(failures, candidates.Count),
                "Capture results",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    internal void ApplyDensity(DensityMode mode)
    {
        bool compact = mode == DensityMode.Compact;
        WorkspaceBand.MinHeight = compact ? 32 : 40;
        TabsListBox.Padding = compact ? new Thickness(4, 1, 4, 1) : new Thickness(4, 3, 4, 3);
        double pillHeight = compact ? 22 : 26;
        Thickness pillPadding = compact ? new Thickness(7, 1, 7, 1) : new Thickness(8, 3, 8, 3);
        GroupSelectorButton.MinHeight = pillHeight;
        GroupSelectorButton.Padding = pillPadding;
        SplitAffordanceButton.MinHeight = pillHeight;
        SplitAffordanceButton.Padding = pillPadding;
        TabOverflowButton.Height = pillHeight;
        TabOverflowButton.MinHeight = pillHeight;
        TabOverflowButton.Width = pillHeight;
    }

    internal void NudgeEmptyStateOverlay()
    {
        if (!EmptyStateOverlay.IsOpen)
            return;
        double current = EmptyStateOverlay.HorizontalOffset;
        EmptyStateOverlay.HorizontalOffset = current + 0.01;
        EmptyStateOverlay.HorizontalOffset = current;
    }

    private void ContainerWindow_LocationChanged(object? sender, EventArgs e)
    {
        NudgeEmptyStateOverlay();
        RequestRelayout();
    }

    private void ContainerWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        NudgeEmptyStateOverlay();
        RequestRelayout();
    }

    private void EmptyStateRestore_Click(object sender, RoutedEventArgs e)
    {
        RestoreWorkspaceRequested?.Invoke(this, Group);
    }

    private ContextMenu CreateSplitCompositeContextMenu(TabViewModel member)
    {
        var menu = new ContextMenu();
        var popOut = new MenuItem { Header = "Undock to desktop", Command = member.PopOutCommand };
        System.Windows.Automation.AutomationProperties.SetAutomationId(popOut, "PopOut");
        var closeWindow = new MenuItem { Header = "Close app window", Command = member.CloseWindowCommand };
        closeWindow.SetResourceReference(Control.ForegroundProperty, "TdDangerBrush");
        System.Windows.Automation.AutomationProperties.SetAutomationId(closeWindow, "CloseWindow");
        menu.Items.Add(popOut);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeWindow);
        _chromePopups.TrackMenu(menu);
        menu.Closed += TabContextMenu_Closed;
        return menu;
    }

    private void TabsListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool isF10 = e.Key == Key.F10 || (e.Key == Key.System && e.SystemKey == Key.F10);
        bool contextMenuKey = e.Key == Key.Apps
            || (isF10 && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
        if (!contextMenuKey || !IsLoaded || _containerHwnd == IntPtr.Zero)
            return;

        object? selectedItem = TabsListBox.SelectedItem;
        if (TabsListBox.ItemContainerGenerator.ContainerFromItem(selectedItem) is not ListBoxItem item)
            return;

        TabViewModel? tab;
        UIElement placementTarget;
        ContextMenu menu;
        if (selectedItem is SplitCompositeViewModel composite)
        {
            tab = composite.Members.FirstOrDefault(m => ReferenceEquals(_splitController.Foreground, m.Model))
                ?? composite.Left;
            placementTarget = item;
            menu = CreateSplitCompositeContextMenu(tab);
        }
        else if (selectedItem is TabViewModel ordinaryTab)
        {
            if (FindTabContextMenuOwner(item) is not FrameworkElement owner
                || owner.ContextMenu is not ContextMenu existing
                || existing.IsOpen)
                return;
            tab = ordinaryTab;
            placementTarget = owner;
            menu = existing;
            if (_chromePopups.TrackMenu(menu))
                menu.Closed += TabContextMenu_Closed;
        }
        else
        {
            return;
        }

        ConfigureSplitMenuItems(menu, tab);
        ConfigureTabMenuItems(menu, tab);
        _chromePopups.SetOpenTabContextMenu(menu);
        menu.Opened -= ChromeContextMenu_Opened;
        menu.Opened += ChromeContextMenu_Opened;
        BeginChromePopup();
        menu.PlacementTarget = placementTarget;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
        if (!menu.IsOpen)
            EndChromePopup();
        e.Handled = true;
    }

    private void InlineCapture_Canceled(object? sender, EventArgs e) => CloseCapturePanel();

    private void CloseCapturePanel()
    {
        if (_capturePicker == null)
            return;

        _capturePicker.GroupingRequested -= InlineCapture_GroupingRequested;
        _capturePicker.Canceled -= InlineCapture_Canceled;
        _capturePicker.Dispose();
        _capturePicker = null;
        CapturePanel.DataContext = null;
        CapturePanel.Visibility = Visibility.Collapsed;
        UpdateLayout();
        RelayoutGuests();
    }

    public void OpenRestorePanel(WorkspaceRestoreViewModel viewModel)
    {
        if (viewModel == null)
            return;

        CloseCapturePanel();
        CloseRestorePanel();

        _restoreViewModel = viewModel;
        _restoreViewModel.CloseRequested += InlineRestore_CloseRequested;
        RestorePanel.DataContext = _restoreViewModel;
        RestorePanel.Visibility = Visibility.Visible;
        UpdateLayout();
        RelayoutGuests();
    }

    private void InlineRestore_CloseRequested(object? sender, EventArgs e) => CloseRestorePanel();

    public void CloseRestorePanel()
    {
        if (_restoreViewModel == null)
            return;

        _restoreViewModel.CloseRequested -= InlineRestore_CloseRequested;
        _restoreViewModel.Dispose();
        _restoreViewModel = null;
        RestorePanel.DataContext = null;
        RestorePanel.Visibility = Visibility.Collapsed;
        UpdateLayout();
        RelayoutGuests();
    }

    /// <summary>
    /// Captures a top-level window and adds it as a new tab in this container.
    /// Returns an error message if capture fails (e.g. UIPI, elevated window, own
    /// window, or a window that is already docked in a group).
    /// </summary>
    public string? CaptureWindow(IntPtr hwnd) => CaptureWindow(hwnd, expected: null);

    public string? CaptureWindow(WindowCaptureTarget expected)
        => CaptureWindow(expected.Hwnd, expected);

    private string? CaptureWindow(IntPtr hwnd, WindowCaptureTarget? expected)
    {
        if (!_manager.CaptureAllowed)
            return "Capture is temporarily disabled because TabDock's native guest-lifecycle monitor is unavailable. Restart TabDock after the monitor recovers.";

        if (expected != null && !MatchesCaptureTarget(expected))
            return "The selected window changed before capture; refresh the picker and try again.";

        if (_manager.IsOwnWindow(hwnd))
            return "Cannot capture a TabDock window (no nesting).";

        // Defence in depth alongside the capture picker's own filter: two
        // CapturedWindow members for one HWND would fight over positioning and
        // hiding it, and only one of them would ever be torn down — the
        // destroy/hide WinEvent handlers resolve the HWND through GroupManager's
        // O(1) TryGetCapturedMember index (PERF25-02), which maps each HWND to a
        // single member. Enforced here so every entry point is covered, not
        // just the picker.
        if (_manager.IsCapturedWindow(hwnd))
            return "That window is already in a TabDock group.";

        CapturedWindow? cw = _shepherd.Capture(hwnd, out string? error);
        if (cw == null)
            return error ?? "Capture failed.";

        if (expected != null && !MatchesCaptureTarget(expected))
        {
            // Shepherd.Capture rechecks identity within its own admission
            // window, but the picker target can still be replaced between that
            // check and this add-to-group boundary. Do not retain a capture
            // that no longer matches what the user selected.
            // Release only if the HWND still identifies the just-captured
            // window; otherwise the raw handle may already belong to an
            // unrelated replacement window.
            if (_shepherd.IsCurrentCapturedWindow(cw))
                _shepherd.Release(cw);
            else
                _log.Log($"Capture cleanup refused for recycled HWND 0x{hwnd.ToInt64():X}; leaving the replacement window untouched.");
            return "The selected window changed during capture; it was left standalone.";
        }

        try
        {
            AddCapturedWindow(cw);
            if (!_manager.CaptureAllowed)
            {
                // The member-collection notification starts the WinEvent
                // monitor synchronously. If installation fails at that exact
                // admission boundary, do not let a newly captured guest remain
                // in an unsupported lifecycle mode while the bounded retry
                // timer runs. Release the just-captured identity immediately;
                // the retry policy may recover for a later user attempt.
                if (_shepherd.IsCurrentCapturedWindow(cw))
                    ReleaseCapturedWindow(cw, show: true);
                else
                    _log.Log($"Capture cleanup refused for recycled HWND 0x{hwnd.ToInt64():X} after monitor admission failure; replacement left untouched.");
                return "Capture was refused because TabDock's native guest-lifecycle monitor could not be installed.";
            }
            DiagnosticRuntime.Record("guest.capture", _containerHwnd, cw.Hwnd,
                group: Group.Id.ToString("N"), action: "capture", result: "success");
            return null;
        }
        catch (Exception addEx)
        {
            _log.LogException($"CaptureWindow add failed for 0x{hwnd.ToInt64():X}", addEx);

            // A managed insertion failure must not leave the native capture
            // orphaned. Prefer the group-aware release when the member reached
            // Group.Members; otherwise release the just-captured object directly.
            if (_manager.TryGetCapturedMember(cw.Hwnd, out Group? owner, out CapturedWindow? member)
                && ReferenceEquals(member, cw))
            {
                _manager.ReleaseMember(owner, cw, show: true);
            }
            else
            {
                _shepherd.Release(cw, show: true);
            }

            return "The window was captured but could not be added to the group; it was restored standalone.";
        }
    }

    private static bool MatchesCaptureTarget(WindowCaptureTarget expected)
    {
        // Reuse the same strong pre-token gate that Shepherd uses immediately
        // before capture-token installation. Title remains mutable display
        // metadata, while PID/thread/class/executable/process-start identity
        // must all match. The final Shepherd transaction still revalidates
        // authoritatively after this picker handoff check.
        var candidate = new CapturedWindow
        {
            Hwnd = expected.Hwnd,
            ProcessId = expected.ProcessId,
            WindowThreadId = expected.WindowThreadId,
            ProcessStartTimeUtcTicks = expected.ProcessStartTimeUtcTicks,
            OriginalClassName = expected.ClassName,
            ExePath = expected.ExePath,
        };
        return WindowIdentityGate.EvaluateBeforeCaptureToken(
                candidate,
                NativeWindowIdentityApi.Instance,
                verifyExecutable: true,
                verifyProcessInstance: true,
                out _)
            == WindowIdentityResult.Match;
    }

    /// <summary>
    /// Adds an already-captured window to this container's view model.
    /// </summary>
    public void AddCapturedWindow(CapturedWindow window)
    {
        _viewModel.AddCapturedWindow(window);
    }

    /// <summary>
    /// Releases a specific captured window from this container back to standalone.
    /// When <paramref name="show"/> is false the window stays hidden after release
    /// (used when the guest hid itself, e.g. a tray-style close).
    /// </summary>
    public void ReleaseCapturedWindow(CapturedWindow window, bool show = true)
    {
        _shepherd.HideProvenance?.ForgetWindow(window.Hwnd);
        var tab = _viewModel.Tabs.FirstOrDefault(t => t.Model == window);
        if (tab != null)
        {
            _viewModel.ReleaseTab(tab, show);
            DiagnosticRuntime.Record("guest.release", _containerHwnd, window.Hwnd,
                group: Group.Id.ToString("N"), action: "release", result: "requested",
                data: new Dictionary<string, string> { ["show"] = show.ToString() });
        }
    }

    #region Shepherd active-tab sync

    private void LogHidePending(CapturedWindow window, WindowHideOutcome outcome)
    {
        if (outcome != WindowHideOutcome.RecoveryPending)
            return;

        _log.Log($"SHEPHERD[hide-pending] presentation retained guest 0x{window.Hwnd.ToInt64():X}; recovery evidence remains durable.");
        DiagnosticRuntime.Record("repair.visibility", guest: window.Hwnd,
            action: "ShowWindow(SW_HIDE)", result: "recovery-pending");
    }

    /// <summary>
    /// Reacts to an ActiveTab change by hiding the outgoing guest through its
    /// journal-safe transaction before showing the incoming one. If identity
    /// or journal durability is uncertain, the logical active tab is rolled
    /// back so an old visible guest cannot coexist with a new logical guest.
    ///
    /// Q3: When SuspendPresentedPairForUserSelection has already committed the
    /// target as the presentation authority BEFORE calling SetActiveTab, this
    /// notification would otherwise repeat the entire hide-old/show-new
    /// transaction transactionally already done. The ReferenceEquals guard
    /// above makes that notification a no-op in that path — no duplicate
    /// native work (the single-pass invariant).
    /// </summary>
    private void SyncShepherdActiveWindow()
    {
        CapturedWindow? newWindow = _viewModel.ActiveTab?.Model;
        CapturedWindow? oldWindow = ShepherdActiveWindow;
        if (ReferenceEquals(oldWindow, newWindow))
            return;

        long tabSwitchStart = RuntimeTelemetry.Enabled
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        try
        {
            SyncShepherdActiveWindowCore(oldWindow, newWindow);
        }
        finally
        {
            RuntimeTelemetry.Instance.RecordTabSwitchFrom(tabSwitchStart);
        }
    }

    private void SyncShepherdActiveWindowCore(CapturedWindow? oldWindow, CapturedWindow? newWindow)
    {

        DiagnosticRuntime.Record("presentation.active-member", _containerHwnd, newWindow?.Hwnd ?? IntPtr.Zero,
            group: Group.Id.ToString("N"), action: "active-tab-change", result: "logical-state-updated",
            data: new Dictionary<string, string>
            {
                ["oldGuest"] = DiagnosticEnvironmentService.FormatHwnd(oldWindow?.Hwnd ?? IntPtr.Zero),
                ["newGuest"] = DiagnosticEnvironmentService.FormatHwnd(newWindow?.Hwnd ?? IntPtr.Zero),
            });

        if (IsSplitRelationshipDefined && !IsSplitPresented
            && newWindow != null && IsSplitMember(newWindow))
        {
            TabViewModel? memberTab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, newWindow));
            if (memberTab != null)
                ResumeSplitPair(memberTab);
            return;
        }

        if (IsSplitPresented)
        {
            if (newWindow != null && IsSplitMember(newWindow))
            {
                // Clicking one of the two split members keeps split active: that
                // member becomes the active/focused one and its partner stays
                // visible. Re-glue both panes with the new member on top.
                var newTab = _viewModel.Tabs.FirstOrDefault(t => t.Model == newWindow);
                if (newTab != null)
                {
                    FocusSplitMember(newTab);
                    return;
                }
            }

            if (newWindow == null)
            {
                // Teardown (e.g. CloseGroup cleared the tab list while the
                // split fields were still set): fall through to the guarded
                // exit — its member hides are Tabs-guarded and its survivor
                // lookup no-ops on an empty list.
                ExitSplit();
                return;
            }

            // A NON-member tab was activated while the split pair is the
            // selected tab-strip unit (click/Ctrl+Tab on a third tab, or a
            // freshly captured window). The pair PERSISTS: no SPLIT[exit], no
            // ordinary tab-visibility transition, no member hidden, no
            // release. Revert the logical active tab to the focused member
            // through the canonical FocusSplitMember — it re-syncs
            // Group.ActiveIndex and the half highlight, re-asserts the pair's
            // glue, and never touches membership.
            //
            // A newly captured window was never hidden by tab switching (it is
            // not an inactive tab), so hide it journal-safely to keep the
            // visible set exactly { LEFT, RIGHT }; an ordinary third tab is
            // already hidden, making this a no-op for it.
            if (NativeMethods.IsWindow(newWindow.Hwnd) && NativeMethods.IsWindowVisible(newWindow.Hwnd))
            {
                WindowHideOutcome hideOutcome = _shepherd.Hide(newWindow);
                LogHidePending(newWindow, hideOutcome);
                if (hideOutcome == WindowHideOutcome.Hidden)
                    _log.Log($"SPLIT[persist] non-member=0x{newWindow.Hwnd.ToInt64():X} was newly visible; hidden (split pair remains the visible set)");
                else if (hideOutcome == WindowHideOutcome.RecoveryPending)
                    _log.Log($"SPLIT[persist] non-member=0x{newWindow.Hwnd.ToInt64():X} remains visible while native hide recovery is pending.");
            }
            var focusedTab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, _splitController.Foreground))
                ?? _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, _splitController.Left));
            if (focusedTab != null)
                FocusSplitMember(focusedTab);
            return;
        }

        // An incoming guest can already be minimized before capture admission
        // (or before the user selects it again). In that case no
        // EVENT_SYSTEM_MINIMIZESTART is generated while TabDock owns it, so the
        // ordinary minimize-recovery timer never arms. Restore the explicit
        // incoming selection before hiding the current guest; passive relayout
        // keeps its iconic guard so a guest that is minimizing toward a
        // tray-style hide is not resurrected by a background frame.
        if (newWindow != null
            && NativeMethods.IsWindow(newWindow.Hwnd)
            && RequiresExplicitIncomingRestore(
                WindowState,
                NativeMethods.IsIconic(newWindow.Hwnd)))
        {
            bool restored = _shepherd.RestoreMinimized(newWindow);
            DiagnosticRuntime.Record(
                "presentation.active-member",
                _containerHwnd,
                newWindow.Hwnd,
                group: Group.Id.ToString("N"),
                action: "restore-incoming",
                result: restored ? "restored" : "recovery-pending");
            _log.Log($"SHEPHERD[active-restore] guest=0x{newWindow.Hwnd.ToInt64():X} result={(restored ? "restored" : "recovery-pending")}");
            if (!restored)
            {
                // The outgoing guest has not been hidden yet, so restoring the
                // logical selection is sufficient to keep the old presentation
                // authoritative. If the native restore partially changed the
                // incoming HWND, make one guarded rollback hide attempt; an
                // unverifiable HWND remains fail-closed under Shepherd's normal
                // identity rules.
                if (NativeMethods.IsWindowVisible(newWindow.Hwnd)
                    && _shepherd.IsCurrentCapturedWindow(newWindow))
                {
                    LogHidePending(newWindow, _shepherd.Hide(newWindow));
                }

                RestorePreviousActiveTab(oldWindow);
                return;
            }
        }

        bool oldWindowHidden = false;
        if (oldWindow != null
            && newWindow != null
            && _viewModel.Tabs.Any(t => t.Model == oldWindow))
        {
            WindowHideOutcome hideOutcome = _shepherd.Hide(oldWindow);
            if (hideOutcome == WindowHideOutcome.RecoveryPending)
            {
                _log.Log($"SHEPHERD[active-switch-pending] retained old active guest 0x{oldWindow.Hwnd.ToInt64():X}; incoming guest was not shown.");
                DiagnosticRuntime.Record("presentation.active-member", _containerHwnd, oldWindow.Hwnd,
                    group: Group.Id.ToString("N"), action: "active-tab-change", result: "recovery-pending");
                TabViewModel? oldTab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, oldWindow));
                if (oldTab != null)
                    _viewModel.SetActiveTab(oldTab);

                // An incoming iconic guest was restored before this hide so the
                // transition could fail without stranding the old guest. If the
                // old hide is recovery-pending, roll that incoming presentation
                // back before returning to the old logical selection.
                if (NativeMethods.IsWindow(newWindow.Hwnd)
                    && NativeMethods.IsWindowVisible(newWindow.Hwnd)
                    && _shepherd.IsCurrentCapturedWindow(newWindow))
                {
                    LogHidePending(newWindow, _shepherd.Hide(newWindow));
                }
                return;
            }
            oldWindowHidden = true;
        }

        // The controller commit IS the presentation authority update (Wave 3):
        // SelectGuest advances the policy epoch and stores the single active
        // guest; there is no second view-side copy. Ordering preserved: the
        // guarded hide-old above already succeeded (or was skipped), the late
        // journal-safe fallback hide below is unchanged.
        _splitController.SelectGuest(newWindow);
        // The single visible guest changed: its native minimum may differ, so
        // recompute the container's minimum size and clear refusals.
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        if (newWindow != null && NativeMethods.IsWindow(newWindow.Hwnd))
        {
            LayoutShepherdActiveWindow();
            if (oldWindow == null && IsLoaded)
                RequestRelayout(ensureFinalPass: true);
            // Mirror the WM_ACTIVATE reassert and the split-member switch path:
            // an ordinary switch performed while this container already holds
            // the OS foreground (tab click / Ctrl+Tab on active chrome) fires
            // no WM_ACTIVATE, so without this grant the foreground silently
            // stays on the chrome and typed input misses the visible guest
            // (physically reproduced by torture-tabswitch-rapid/random during
            // release qualification: zero SHEPHERD[bring-to-front] lines and
            // every foreground assertion failing). Guarded so background or
            // programmatic switches never steal focus from other apps.
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            bool foregroundBelongsToTransition = foreground == _containerHwnd;
            if (!foregroundBelongsToTransition
                && oldWindow != null
                && !ReferenceEquals(oldWindow, newWindow)
                && foreground == oldWindow.Hwnd
                && !NativeMethods.IsWindowVisible(oldWindow.Hwnd)
                && _shepherd.IsCurrentCapturedWindow(oldWindow))
            {
                // Hiding a foreground guest does not synchronously transfer
                // USER32 foreground ownership. A capture batch or a tab switch
                // can therefore reach this point with the just-hidden old guest
                // still foreground. It is still TabDock-owned transition state,
                // so handing foreground to the newly selected guest is safe;
                // arbitrary foreground applications remain protected by the
                // ownership check above.
                foregroundBelongsToTransition = true;
            }

            if (!IsContainerChromeInteractionActive() && foregroundBelongsToTransition)
            {
                _shepherd.SetForeground(newWindow);
            }
        }

        if (oldWindow != null && !oldWindowHidden && _viewModel.Tabs.Any(t => t.Model == oldWindow))
            LogHidePending(oldWindow, _shepherd.Hide(oldWindow));
    }

    /// <summary>
    /// An iconic guest needs an explicit restore only when a normal container
    /// is deliberately selecting it. The minimized-container path owns its
    /// hidden guest set and restores through the existing post-layout flow;
    /// passive relayout and activation callbacks must not revive a guest that
    /// is in the middle of a minimize-then-hide lifecycle.
    /// </summary>
    internal static bool RequiresExplicitIncomingRestore(WindowState containerState, bool guestIsIconic)
        => containerState != WindowState.Minimized && guestIsIconic;

    private void RestorePreviousActiveTab(CapturedWindow? oldWindow)
    {
        if (oldWindow == null)
            return;

        TabViewModel? oldTab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, oldWindow));
        if (oldTab == null)
            return;

        _viewModel.SetActiveTab(oldTab);
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        // SyncShepherdActiveWindow is intentionally a no-op here because the
        // controller still owns oldWindow. Re-glue it explicitly after the
        // logical rollback so a successfully hidden old guest is visible again.
        if (ReferenceEquals(ShepherdActiveWindow, oldWindow)
            && NativeMethods.IsWindow(oldWindow.Hwnd)
            && WindowState != WindowState.Minimized)
        {
            LayoutShepherdActiveWindow(forceZOrder: true);
        }
    }

    /// <summary>
    /// The ONE canonical "focus a split member" operation (goal §6/§49): every
    /// entry point that focuses a member of the active pair — composite half
    /// click, direct guest click (WinEvent foreground/reorder), WM_ACTIVATE
    /// reassert, Ctrl+Tab, tab-strip activation echo — routes through here so
    /// LEFT and RIGHT are peers after split creation and no path can treat the
    /// partner via the ordinary single-tab visibility transition.
    ///
    /// It updates the focused split member (SplitPresentationController.Foreground),
    /// the logical active member (<see cref="ShepherdActiveWindow"/> + the
    /// view-model active tab, which drives the half highlight and
    /// Group.ActiveIndex), emits the bounded SPLIT[focus] diagnostic (only when
    /// the focused member actually changes), and re-glues both panes with the
    /// new member on top. It must NOT change split membership, hide the
    /// partner, or leave the composite selection.
    /// </summary>
    private void FocusSplitMember(TabViewModel member)
    {
        if (member == null || !IsSplitRelationshipDefined || !IsSplitMember(member.Model))
            return;
        if (!_shepherd.IsCurrentCapturedWindow(member.Model))
            return;
        LiveComposite? owner = _splitController.FindCompositeForMember(member.Model);
        if (!IsSplitPresented || !ReferenceEquals(_splitController.PresentedComposite, owner))
        {
            ResumeSplitPair(member);
            return;
        }
        // If another pane in this composite was temporarily maximized, clicking
        // a sibling restores the composite and focuses the clicked member.
        if (_splitController.IsTemporarilyMaximized
            && !ReferenceEquals(_splitController.TemporarilyMaximizedMember, member.Model))
        {
            _splitController.RestoreTemporaryMaximize();
        }

        bool changed = !ReferenceEquals(_splitController.Foreground, member.Model);

        // The controller commit IS the active-guest update (Wave 3): there is
        // no second view-side copy to write. SetActiveTab below projects the
        // committed authority into the UI selection.
        _splitController.FocusMember(member.Model);
        // No-op when the member is already the logical active tab; still
        // re-syncs Group.ActiveIndex through the view model.
        _viewModel.SetActiveTab(member);
        if (changed)
        {
            _log.Log($"SPLIT[focus] guest=0x{member.Model.Hwnd.ToInt64():X}");
            DiagnosticRuntime.Record("split.focus", _containerHwnd, member.Model.Hwnd,
                group: Group.Id.ToString("N"), action: "focus", result: "logical-state-updated");
        }
        LayoutSplitPanes(forceZOrder: true);
        // Give the clicked member REAL foreground after the panes are laid out
        // (strip clicks never raise a guest natively, so without this the
        // focused member stays behind the container's chrome and keystrokes
        // keep going to TabDock). SetForeground early-returns when the member
        // is already the foreground window, so direct pane clicks and repeat
        // clicks are no-ops and the reassert path is unaffected.
        _shepherd.SetForeground(member.Model);
    }

    /// <summary>
    /// Re-measures the currently visible guest(s)' effective native minimum
    /// track sizes (cached; never per-frame) and recomputes the container's
    /// minimum content size. Called before every relayout pass; re-measures only
    /// when the visible set / geometry changed (_constraintDirty) or a debounced
    /// periodic re-probe fired, so a dynamic native minimum (browser sidebar,
    /// toolbar) is respected without a resize war or per-frame probing.
    /// </summary>
    private void RefreshSizeConstraint()
    {
        if (WindowState == WindowState.Minimized)
            return;
        if (!_constraintDirty)
            return;

        // Guest minima are scaled by the monitor the guests are PRESENTED on
        // (this container's monitor), not by whichever monitor a guest last
        // sat on — mixed-DPI moves must not under/over-constrain the panes.
        IntPtr dpiTargetMonitor = _containerHwnd != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(_containerHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : IntPtr.Zero;

        Array.Clear(_constraintMinWidths, 0, _constraintMinWidths.Length);
        Array.Clear(_constraintMinHeights, 0, _constraintMinHeights.Length);

        if (IsSplitPresented && _splitController.PresentedComposite is { } presented)
        {
            int count = Math.Min(4, presented.Members.Count);
            for (int i = 0; i < count; i++)
            {
                var (mw, mh, ok) = _shepherd.GetEffectiveMinTrackSize(presented.Members[i], dpiTargetMonitor);
                if (ok)
                {
                    _constraintMinWidths[i] = mw;
                    _constraintMinHeights[i] = mh;
                }
            }
        }
        else if (ShepherdActiveWindow != null && NativeMethods.IsWindow(ShepherdActiveWindow.Hwnd))
        {
            var (mw, mh, ok) = _shepherd.GetEffectiveMinTrackSize(ShepherdActiveWindow, dpiTargetMonitor);
            if (ok)
            {
                _constraintMinWidths[0] = mw;
                _constraintMinHeights[0] = mh;
            }
        }

        _constraintDirty = false;
    }

    /// <summary>
    /// Computes the container's minimum OUTER track size (physical pixels) from
    /// the cached guest minima. For 2-pane splits, enforces the exact combined
    /// min content size; for 3/4-pane presets or temporarily maximized panes,
    /// bounds the OS min-track to the single-pane floor so narrowing the
    /// container or disconnecting a monitor triggers graceful layout
    /// degradation rather than OS resize refusal.
    /// </summary>
    private bool ComputeContainerMinTrack(out int minTrackW, out int minTrackH)
    {
        minTrackW = 0;
        minTrackH = 0;
        if (!TryGetContentAreaScreenRect(out NativeMethods.RECT content))
            return false;
        if (content.Width <= 0 || content.Height <= 0)
            return false;

        int contentMinW;
        int contentMinH;
        if (IsSplitPresented && _splitController.PresentedComposite is { } presented)
        {
            if (presented.TemporarilyMaximizedMember != null)
            {
                int idx = IndexOfReference(presented.Members, presented.TemporarilyMaximizedMember);
                contentMinW = idx >= 0 && idx < 4 ? _constraintMinWidths[idx] : _constraintMinWidths[0];
                contentMinH = idx >= 0 && idx < 4 ? _constraintMinHeights[idx] : _constraintMinHeights[0];
            }
            else if (presented.Members.Count == 2)
            {
                ReadOnlySpan<(int Width, int Height)> paneMinima = stackalloc (int, int)[]
                {
                    (_constraintMinWidths[0], _constraintMinHeights[0]),
                    (_constraintMinWidths[1], _constraintMinHeights[1]),
                };
                (contentMinW, contentMinH) = LayoutGeometryEngine.ComputeMinContentSize(
                    presented.Preset,
                    paneMinima,
                    presented.PrimaryRatio,
                    presented.SecondaryRatio,
                    GetCurrentDividerPhysicalPx());
            }
            else
            {
                // 3- and 4-pane layouts degrade predictably when narrowed: keep
                // the OS container min-track at the single-pane floor so
                // narrowing onto a smaller monitor can degrade cleanly.
                int maxW = 0;
                int maxH = 0;
                int count = Math.Min(4, presented.Members.Count);
                for (int i = 0; i < count; i++)
                {
                    if (_constraintMinWidths[i] > maxW) maxW = _constraintMinWidths[i];
                    if (_constraintMinHeights[i] > maxH) maxH = _constraintMinHeights[i];
                }
                contentMinW = maxW;
                contentMinH = maxH;
            }
        }
        else
        {
            contentMinW = SplitGeometry.MinContentWidth(false, _constraintMinWidths[0], _constraintMinWidths[1]);
            contentMinH = SplitGeometry.MinContentHeight(false, _constraintMinHeights[0], _constraintMinHeights[1]);
        }
        if (contentMinW <= 0 && contentMinH <= 0)
            return false;

        NativeMethods.RECT outer = new NativeMethods.RECT();
        if (_containerHwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_containerHwnd, out outer))
            return false;
        int chromeW = Math.Max(0, outer.Width - content.Width);
        int chromeH = Math.Max(0, outer.Height - content.Height);
        minTrackW = SplitGeometry.MinOuterTrackSize(contentMinW, chromeW);
        minTrackH = SplitGeometry.MinOuterTrackSize(contentMinH, chromeH);
        return true;
    }

    /// <summary>
    /// Records that <paramref name="guest"/> refused <paramref name="rect"/>
    /// (bounded, one diagnostic per distinct refusal). Storage AND decision
    /// authority live behind <see cref="PaneContainmentCoordinator"/> /
    /// <see cref="PaneContainmentPolicy"/> (Wave 3C); this wrapper only keeps
    /// the layout call sites readable.
    /// </summary>
    private void MarkRefusingPane(CapturedWindow guest, NativeMethods.RECT rect)
        => _paneContainment.MarkRefusingPane(guest, rect);

    /// <summary>Clears the refusal record for <paramref name="guest"/> (re-glue succeeded or rect changed).</summary>
    private void ClearRefusingPane(CapturedWindow guest)
        => _paneContainment.ClearRefusingPane(guest);

    private int GuestRectEpsilon(IntPtr guestHwnd)
    {
        IntPtr? targetMonitor = _containerHwnd != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(_containerHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : null;
        return _shepherd.GetRectMatchEpsilon(guestHwnd, targetMonitor);
    }

    /// <summary>
    /// True when <paramref name="hwnd"/>'s observed rect matches <paramref name="rect"/>
    /// within the guest's DPI-quantization glue epsilon — used to confirm a re-glue
    /// actually took, which is the requested-vs-observed distinction this containment
    /// fix is built on.
    /// </summary>
    private bool ObservedMatches(IntPtr hwnd, NativeMethods.RECT rect)
    {
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            return false;
        NativeMethods.GetVisibleWindowRect(hwnd, out NativeMethods.RECT guest);
        return PaneContainmentPolicy.MatchesWithinEpsilon(guest, rect, GuestRectEpsilon(hwnd));
    }

    /// <summary>
    /// Positions and shows the active guest to exactly cover the content area,
    /// layered directly above this container. Called on tab switch, container
    /// move/resize/restore, and drag-out-threshold snap-back.
    /// </summary>

    private void LayoutShepherdActiveWindow(bool forceZOrder = false)
    {
        if (ShepherdActiveWindow == null)
            return;
        // Q10: If this is called while split is presented (stale callback,
        // re-entrancy), do nothing — split mode owns both panes. RelayoutGuests
        // gates this correctly, but direct callers must also be safe (Q7).
        if (IsSplitPresented)
            return;
        HideSplitDividerPopup();
        if (WindowState == WindowState.Minimized)
            return;
        // A guest's own minimize is handled by RestoreMinimizedWindow. Do not
        // let a concurrent container relayout re-show an iconic guest between
        // the guest's minimize and the bounded restore decision; tray-style
        // guests commonly follow minimize with Hide() in the same close path.
        if (NativeMethods.IsIconic(ShepherdActiveWindow.Hwnd))
            return;

        IntPtr containerHwnd = _containerHwnd;
        if (containerHwnd == IntPtr.Zero)
            return;

        // A plain container drag raises LocationChanged for every mouse tick
        // without dirtying anything (a move changes where the content marker is,
        // not how big it is), so only force a synchronous layout pass when one is
        // actually pending — an unconditional UpdateLayout made each of those
        // ticks re-enter WPF's layout manager for nothing.
        if (!IsMeasureValid || !IsArrangeValid)
            UpdateLayout();
        NativeMethods.RECT rect = GetContentAreaScreenRect();
        if (rect.Width == 0 || rect.Height == 0)
            return;
        // Guard against redundant re-glues: this method is also reached from
        // LayoutUpdated, which fires on every layout pass — including ones that
        // do not move or resize the content marker at all (e.g. tab-strip
        // reorders during a drag). Re-issuing PositionAndShow there would churn
        // the guest/container z-order in the middle of the gesture. Skip the
        // native calls when the guest ALREADY covers the target rect exactly
        // (within a 1px epsilon for rounding) AND is visible. The test is
        // "guest where it should be", not "target unchanged": NoteGuestMoveSize's
        // snap-back re-glues a guest dragged a few pixels away from an
        // otherwise-unchanged docked rect, and a tab switch targets a different
        // (previously hidden) guest at the same rect — both must still re-glue.
        if (NativeMethods.IsWindowVisible(ShepherdActiveWindow.Hwnd))
        {
            NativeMethods.GetVisibleWindowRect(ShepherdActiveWindow.Hwnd, out NativeMethods.RECT guest);
            if (PaneContainmentPolicy.MatchesWithinEpsilon(guest, rect, GuestRectEpsilon(ShepherdActiveWindow.Hwnd)))
            {
                if (forceZOrder)
                {
                    _shepherd.PositionAndShow(ShepherdActiveWindow, containerHwnd, rect);
                    return;
                }
                // Geometry alone cannot prove the guest is correctly
                // presented: a guest can cover its rect exactly while sitting
                // BELOW the container (the container's z-order raise at the
                // end of a native drag can land after the last per-frame glue;
                // the WM_EXITSIZEMOVE reconciliation and every later
                // rest-time relayout land here). While the owned modal dialog
                // (close-group confirmation) is intentionally above the guest,
                // the container being above the guest is by design during that
                // modal and is reconciled on close. Ordinary popups keep the
                // guest above the opaque content host; the popup HWND itself
                // provides the elevation, not the container.
                if (_modalElevation.IsModalOpen)
                    return;
                // Verify the local pairing invariant before declaring the
                // guest glued: the container must sit BELOW the guest (the
                // shepherd's upward walk skipping invisible helper windows —
                // a strict adjacency probe would false-fail forever on
                // topmost guests in a separate z-order band and on hidden IME
                // helpers, and would reorder unrelated TabDock containers).
                // When the container is above the guest, pin it behind the
                // guest — one write, no geometry churn, idempotent once
                // healthy.
                if (!_shepherd.IsContainerBelowGuest(containerHwnd, ShepherdActiveWindow.Hwnd))
                    _shepherd.PairZOrderBehind(containerHwnd, ShepherdActiveWindow);
                return;
            }
        }
        // Bounded non-compliance guard: if this guest already refused this exact
        // pane rect (its native minimum exceeds the pane), do NOT re-fight it
        // every frame (that is a resize war). Keep the guest pinned above the
        // container so the docked look holds, and skip the geometry write. The
        // refusal clears when the rect changes (container grows) or the guest
        // becomes compliant, so a wider pane is re-glued normally. Only applies
        // while the guest is actually visible at that refused rect — a guest
        // hidden by container minimize must always get a fresh PositionAndShow
        // on restore, even if the restored rect matches a stale refusal,
        // otherwise it never becomes visible again (the refusal was recorded
        // for "do not re-fight a currently-docked guest", not "never show a
        // hidden one").
        if (_paneContainment.ShouldSuppressRepositioning(
                ShepherdActiveWindow,
                guestCurrentlyVisible: NativeMethods.IsWindowVisible(ShepherdActiveWindow.Hwnd),
                requestedRect: rect))
        {
            _shepherd.PairZOrderBehind(containerHwnd, ShepherdActiveWindow);
            return;
        }
        _shepherd.PositionAndShow(ShepherdActiveWindow, containerHwnd, rect);
        // Requested-vs-observed confirmation: PositionAndShow issues SetWindowPos
        // with the desired rect, but the guest may refuse it (native minimum). If
        // the observed rect still differs, mark the guest refusing so the next
        // pass does not repeat the write.
        if (!ObservedMatches(ShepherdActiveWindow.Hwnd, rect))
            MarkRefusingPane(ShepherdActiveWindow, rect);
        else
            ClearRefusingPane(ShepherdActiveWindow);
    }

    /// <summary>
    /// The content area in screen coordinates, in physical pixels — read
    /// directly off the native marker window (Infrastructure/NativeHwndHost.cs)
    /// rather than computed from the WPF element, so production code and the
    /// real-input test harness (a separate process) agree on exactly the same
    /// rect via the same native calls.
    /// </summary>
    private NativeMethods.RECT GetContentAreaScreenRect()
    {
        TryGetContentAreaScreenRect(out NativeMethods.RECT rect);
        return rect;
    }

    private bool TryGetContentAreaScreenRect(out NativeMethods.RECT rect)
    {
        rect = new NativeMethods.RECT();
        IntPtr hostHwnd = ContentHost.HostWindowHandle;
        if (!NativeMethods.IsWindow(hostHwnd))
            return false;
        if (!NativeMethods.GetClientRect(hostHwnd, out NativeMethods.RECT rc)
            || rc.Width <= 0 || rc.Height <= 0)
        {
            return false;
        }

        var topLeft = new NativeMethods.POINT { x = 0, y = 0 };
        if (!NativeMethods.ClientToScreen(hostHwnd, ref topLeft))
            return false;

        rect = new NativeMethods.RECT
        {
            left = topLeft.x,
            top = topLeft.y,
            right = topLeft.x + rc.Width,
            bottom = topLeft.y + rc.Height,
        };
        return true;
    }

    /// <summary>
    /// Keeps the container paired with its shepherded active guest when the
    /// guest becomes the system foreground window by some means other than
    /// this container's own BringToFront (e.g. the user alt-tabs via Windows'
    /// own switcher, or clicks the guest directly instead of the tab strip).
    /// Purely a z-order nicety: mouse and keyboard input already route
    /// correctly to the guest natively regardless; this just keeps the
    /// container visually paired immediately behind it so the docked look
    /// holds together through real-world alt-tab patterns.
    /// </summary>
    public void PairZOrderBehindGuest(IntPtr foregroundHwnd)
    {
        // The WinEvent callback is posted to the UI thread and may be stale by
        // the time it runs. Never let an old captured-guest event raise or
        // reorder the workspace after an unrelated application has become the
        // real foreground window.
        if (foregroundHwnd == IntPtr.Zero
            || NativeMethods.GetForegroundWindow() != foregroundHwnd)
        {
            return;
        }

        // Foreground/reorder WinEvents can arrive while the owned close-group
        // confirmation dialog is open. Re-pairing here would raise a docked guest
        // above that dialog and cover its buttons; the popup-close path (which
        // does not raise the opaque container) has no such conflict and ordinary
        // ContextMenu popups are owned HWNDs above the guest without container
        // elevation.
        if (_modalElevation.IsModalOpen)
            return;
        if (IsSplitPresented)
        {
            // A split member became the system foreground (e.g. the user clicked
            // it directly). Keep the container paired below BOTH guests: pin it
            // behind the OTHER member so the clicked one stays on top — and
            // record the clicked member as the focused one through the canonical
            // FocusSplitMember so the tab highlight and the 120ms reassert both
            // follow the direct click instead of reverting to the tab-active
            // member (which made initiator and partner behave asymmetrically).
            // FocusSplitMember re-glues both panes when not already glued and
            // otherwise only re-pins the container below the partner — the same
            // single SetWindowPos this branch used to issue.
            CapturedWindow? fg = null;
            IReadOnlyList<CapturedWindow> presentedMembers = _splitController.PresentedMembers;
            for (int i = 0; i < presentedMembers.Count; i++)
            {
                if (presentedMembers[i].Hwnd == foregroundHwnd)
                {
                    fg = presentedMembers[i];
                    break;
                }
            }
            if (fg == null)
                return;
            var fgTab = _viewModel.Tabs.FirstOrDefault(t => t.Model == fg);
            if (fgTab != null)
                FocusSplitMember(fgTab);
            return;
        }

        if (ShepherdActiveWindow == null || ShepherdActiveWindow.Hwnd != foregroundHwnd)
            return;

        IntPtr containerHwnd = _containerHwnd;
        if (containerHwnd == IntPtr.Zero)
            return;

        _shepherd.PairZOrderBehind(containerHwnd, ShepherdActiveWindow);
    }

    #endregion

    /// <summary>
    /// Returns true when <paramref name="upper"/> occurs anywhere above
    /// <paramref name="lower"/> in the top-level z-order. The split compositor
    /// cares about relative order, not strict adjacency: IME, accessibility,
    /// overlay and shell helper HWNDs can legally sit between two TabDock guests.
    /// </summary>
    private static bool IsWindowAbove(IntPtr upper, IntPtr lower)
        => ZOrder.IsOrderedAbove(upper, lower, h => NativeMethods.GetWindow(h, NativeMethods.GW_HWNDNEXT));

    #region Split screen

    /// <summary>True while the runtime split relationship has two valid members.</summary>
    private bool IsSplitRelationshipDefined => _splitController.IsRelationshipDefined;

    /// <summary>True while the defined pair is the current two-pane presentation.</summary>
    private bool IsSplitPresented => _splitController.IsPresented;

    private void InvalidateSplitPresentationSettle()
    {
        // Generation now lives in SplitPresentationController and is bumped by
        // its transition methods; the container only owns the settle arming.
        DisarmSplitPresentationSettle();
    }

    private bool IsSplitMember(CapturedWindow? window)
        => _splitController.IsMember(window);

    /// <summary>
    /// True if <paramref name="window"/> is one of the two currently-visible
    /// split members. Consulted by GuestLifecycleService to decide whether a
    /// hide of a non-active member is guest-initiated (in split mode both
    /// members are visible, so a hide of either is a self-hide, not a
    /// TabDock tab-switch hide).
    /// </summary>
    public bool IsInSplit(CapturedWindow window)
        => _splitController.IsPresentedMember(window);

    private static int IndexOfReference(IReadOnlyList<CapturedWindow> list, CapturedWindow? target)
    {
        if (target == null)
            return -1;
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target))
                return i;
        }
        return -1;
    }

    private NativeMethods.RECT SplitPaneRect(CapturedWindow member)
    {
        NativeMethods.RECT content = GetContentAreaScreenRect();
        LiveComposite? presented = _splitController.PresentedComposite;
        if (presented == null)
            return content;
        if (presented.TemporarilyMaximizedMember != null)
            return content;

        LayoutDegradationResult degradation = ResolveSplitDegradation(content);
        int focusedIdx = IndexOfReference(presented.Members, _splitController.Foreground);
        int[] visibleSlots = degradation.SelectedSlotIndices
            ?? LayoutGeometryEngine.SelectVisibleSlots(
                presented.Members.Count,
                degradation.EffectivePaneCount,
                focusedIdx);
        for (int i = 0; i < visibleSlots.Length && i < degradation.Partition.Panes.Length; i++)
        {
            if (ReferenceEquals(presented.Members[visibleSlots[i]], member))
                return degradation.Partition.Panes[i];
        }
        return content;
    }

    /// <summary>
    /// True when the guest does not yet cover <paramref name="rect"/> (within
    /// its DPI-quantization epsilon) or is not visible,
    /// i.e. it needs a native re-glue. Per-pane analogue of the single-guest
    /// redundant-glue guard.
    /// </summary>
    private bool NeedsPanePosition(CapturedWindow member, NativeMethods.RECT rect)
    {
        if (!NativeMethods.IsWindow(member.Hwnd))
            return false; // cannot position a dead window
        if (NativeMethods.IsWindowVisible(member.Hwnd))
        {
            NativeMethods.GetVisibleWindowRect(member.Hwnd, out NativeMethods.RECT guest);
            if (PaneContainmentPolicy.MatchesWithinEpsilon(guest, rect, GuestRectEpsilon(member.Hwnd)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Positions and shows both split guests over their panes and pins the
    /// container strictly BELOW both. This is the one split positioning policy
    /// (spec: no two conflicting z-order loops). The foreground member is kept
    /// on top; the partner is chained between it and the container; the
    /// container is pinned behind the lower (partner) guest. Both guests are
    /// positioned each time the pair is not already exactly glued, which keeps
    /// the z-order deterministic regardless of prior state.
    /// </summary>
    private void LayoutSplitPanes(bool forceZOrder = false)
    {
        LiveComposite? presented = _splitController.PresentedComposite;
        if (!IsSplitPresented || presented == null || presented.Members.Count < 2)
        {
            HideSplitDividerPopup();
            return;
        }
        if (_guestMoveSizeActive)
            return;
        if (WindowState == WindowState.Minimized)
        {
            HideSplitDividerPopup();
            return;
        }
        if (_modalElevation.IsModalOpen)
        {
            HideSplitDividerPopup();
            return;
        }

        IntPtr containerHwnd = _containerHwnd;
        if (containerHwnd == IntPtr.Zero)
            return;

        if (!TryGetContentAreaScreenRect(out NativeMethods.RECT content) || content.Width == 0 || content.Height == 0)
        {
            HideSplitDividerPopup();
            return;
        }

        // Temporary single-pane maximize: present only the maximized member
        // full-bleed while keeping sibling panes hidden in the journal without
        // ending the composite.
        if (presented.TemporarilyMaximizedMember is { } maximized)
        {
            HideSplitDividerPopup();
            if (!_paneContainment.ShouldSuppressRepositioning(
                    maximized,
                    guestCurrentlyVisible: NativeMethods.IsWindowVisible(maximized.Hwnd),
                    requestedRect: content))
            {
                _shepherd.PositionAndShow(maximized, containerHwnd, content);
                if (!ObservedMatches(maximized.Hwnd, content))
                    MarkRefusingPane(maximized, content);
                else
                    ClearRefusingPane(maximized);
            }
            else
            {
                _shepherd.PairZOrderBehind(containerHwnd, maximized);
            }
            return;
        }

        LayoutDegradationResult degradation = ResolveSplitDegradation(content);
        int focusedIdx = IndexOfReference(presented.Members, _splitController.Foreground);
        int[] visibleSlots = degradation.SelectedSlotIndices
            ?? LayoutGeometryEngine.SelectVisibleSlots(
                presented.Members.Count,
                degradation.EffectivePaneCount,
                focusedIdx);

        // Monitor-disconnect / work-area-shrink fallback: hide degraded-out
        // members journal-safely without ending the composite or killing any
        // guest process. Returning to sufficient area restores them below.
        if (visibleSlots.Length < presented.Members.Count)
        {
            for (int i = 0; i < presented.Members.Count; i++)
            {
                if (Array.IndexOf(visibleSlots, i) >= 0)
                    continue;
                CapturedWindow hiddenCandidate = presented.Members[i];
                if (NativeMethods.IsWindow(hiddenCandidate.Hwnd) && NativeMethods.IsWindowVisible(hiddenCandidate.Hwnd))
                {
                    WindowHideOutcome hideOutcome = _shepherd.Hide(hiddenCandidate);
                    LogHidePending(hiddenCandidate, hideOutcome);
                    if (hideOutcome == WindowHideOutcome.RecoveryPending)
                    {
                        HideSplitDividerPopup();
                        return;
                    }
                }
            }
        }

        if (visibleSlots.Length == 1)
        {
            HideSplitDividerPopup();
            CapturedWindow sole = presented.Members[visibleSlots[0]];
            if (!_paneContainment.ShouldSuppressRepositioning(
                    sole,
                    guestCurrentlyVisible: NativeMethods.IsWindowVisible(sole.Hwnd),
                    requestedRect: content))
            {
                _shepherd.PositionAndShow(sole, containerHwnd, content);
                if (!ObservedMatches(sole.Hwnd, content))
                    MarkRefusingPane(sole, content);
                else
                    ClearRefusingPane(sole);
            }
            else
            {
                _shepherd.PairZOrderBehind(containerHwnd, sole);
            }
            return;
        }

        SyncSplitDividerPopup(degradation.Partition);

        // Build ordered N-pane placement list: focused visible member on top
        // (pane[0]), remaining visible members in deterministic slot order,
        // container pinned behind the lowest pane.
        var orderedPlacements = new List<GuestPanePlacement>(visibleSlots.Length);
        CapturedWindow? focused = _splitController.Foreground;
        for (int i = 0; i < visibleSlots.Length && i < degradation.Partition.Panes.Length; i++)
        {
            CapturedWindow member = presented.Members[visibleSlots[i]];
            if (ReferenceEquals(member, focused))
            {
                orderedPlacements.Add(new GuestPanePlacement(member, degradation.Partition.Panes[i]));
                break;
            }
        }
        for (int i = 0; i < visibleSlots.Length && i < degradation.Partition.Panes.Length; i++)
        {
            CapturedWindow member = presented.Members[visibleSlots[i]];
            bool alreadyAdded = false;
            for (int j = 0; j < orderedPlacements.Count; j++)
            {
                if (ReferenceEquals(orderedPlacements[j].Guest, member))
                {
                    alreadyAdded = true;
                    break;
                }
            }
            if (!alreadyAdded)
                orderedPlacements.Add(new GuestPanePlacement(member, degradation.Partition.Panes[i]));
        }

        if (orderedPlacements.Count == 2)
        {
            CapturedWindow top = orderedPlacements[0].Guest;
            CapturedWindow bottom = orderedPlacements[1].Guest;
            NativeMethods.RECT topRect = orderedPlacements[0].Rect;
            NativeMethods.RECT bottomRect = orderedPlacements[1].Rect;

            if (!NeedsPanePosition(top, topRect) && !NeedsPanePosition(bottom, bottomRect))
            {
                if (forceZOrder)
                {
                    _shepherd.PairVisibleGuestsInOrder(containerHwnd, top, bottom);
                    return;
                }

                if (!IsWindowAbove(top.Hwnd, bottom.Hwnd))
                {
                    _shepherd.PositionGuestsDeferred(top, topRect, bottom, bottomRect, containerHwnd);
                    return;
                }
                _shepherd.PairZOrderBehind(containerHwnd, bottom);
                return;
            }

            bool topSuppressed = _paneContainment.ShouldSuppressRepositioning(
                top,
                guestCurrentlyVisible: NativeMethods.IsWindowVisible(top.Hwnd),
                requestedRect: topRect);
            bool bottomSuppressed = _paneContainment.ShouldSuppressRepositioning(
                bottom,
                guestCurrentlyVisible: NativeMethods.IsWindowVisible(bottom.Hwnd),
                requestedRect: bottomRect);
            if (topSuppressed || bottomSuppressed)
            {
                // Never leave a hidden or non-suppressed sibling pane blank just
                // because its partner previously refused its rect.
                bool positionedSibling = false;
                if (!topSuppressed && NeedsPanePosition(top, topRect))
                {
                    _shepherd.PositionAndShow(top, containerHwnd, topRect);
                    positionedSibling = true;
                    if (!ObservedMatches(top.Hwnd, topRect))
                        MarkRefusingPane(top, topRect);
                    else
                        ClearRefusingPane(top);
                }
                if (!bottomSuppressed && NeedsPanePosition(bottom, bottomRect))
                {
                    _shepherd.PositionAndShow(bottom, containerHwnd, bottomRect);
                    positionedSibling = true;
                    if (!ObservedMatches(bottom.Hwnd, bottomRect))
                        MarkRefusingPane(bottom, bottomRect);
                    else
                        ClearRefusingPane(bottom);
                }
                if (forceZOrder || positionedSibling)
                    _shepherd.PairVisibleGuestsInOrder(containerHwnd, top, bottom);
                else
                    _shepherd.PairZOrderBehind(containerHwnd, bottom);
                return;
            }
            _shepherd.PositionGuestsDeferred(top, topRect, bottom, bottomRect, containerHwnd);
            if (!ObservedMatches(top.Hwnd, topRect))
                MarkRefusingPane(top, topRect);
            else
                ClearRefusingPane(top);
            if (!ObservedMatches(bottom.Hwnd, bottomRect))
                MarkRefusingPane(bottom, bottomRect);
            else
                ClearRefusingPane(bottom);
            return;
        }

        bool anyNeedsPosition = false;
        for (int i = 0; i < orderedPlacements.Count; i++)
        {
            if (NeedsPanePosition(orderedPlacements[i].Guest, orderedPlacements[i].Rect))
            {
                anyNeedsPosition = true;
                break;
            }
        }

        if (!anyNeedsPosition)
        {
            if (forceZOrder)
            {
                var orderedGuests = new CapturedWindow[orderedPlacements.Count];
                for (int i = 0; i < orderedPlacements.Count; i++)
                    orderedGuests[i] = orderedPlacements[i].Guest;
                _shepherd.PairVisibleGuestsInOrder(containerHwnd, orderedGuests);
                return;
            }

            Span<IntPtr> chain = stackalloc IntPtr[orderedPlacements.Count];
            for (int i = 0; i < orderedPlacements.Count; i++)
                chain[i] = orderedPlacements[i].Guest.Hwnd;

            if (!ZOrder.IsChainOrdered(chain, static h => NativeMethods.GetWindow(h, NativeMethods.GW_HWNDNEXT)))
            {
                _shepherd.PositionGuestsDeferred(orderedPlacements, containerHwnd);
                return;
            }
            _shepherd.PairZOrderBehind(containerHwnd, orderedPlacements[orderedPlacements.Count - 1].Guest);
            return;
        }

        bool anySuppressed = false;
        bool anyHiddenSibling = false;
        Span<bool> suppressedFlags = stackalloc bool[orderedPlacements.Count];
        for (int i = 0; i < orderedPlacements.Count; i++)
        {
            GuestPanePlacement p = orderedPlacements[i];
            bool visible = NativeMethods.IsWindowVisible(p.Guest.Hwnd);
            if (!visible)
                anyHiddenSibling = true;
            suppressedFlags[i] = _paneContainment.ShouldSuppressRepositioning(
                p.Guest,
                guestCurrentlyVisible: visible,
                requestedRect: p.Rect);
            if (suppressedFlags[i])
                anySuppressed = true;
        }
        if (anySuppressed)
        {
            for (int i = 0; i < orderedPlacements.Count; i++)
            {
                if (suppressedFlags[i])
                    continue;
                GuestPanePlacement p = orderedPlacements[i];
                if (NeedsPanePosition(p.Guest, p.Rect))
                {
                    _shepherd.PositionAndShow(p.Guest, containerHwnd, p.Rect);
                    if (!ObservedMatches(p.Guest.Hwnd, p.Rect))
                        MarkRefusingPane(p.Guest, p.Rect);
                    else
                        ClearRefusingPane(p.Guest);
                }
            }
            if (forceZOrder || anyHiddenSibling)
            {
                var orderedGuests = new CapturedWindow[orderedPlacements.Count];
                for (int i = 0; i < orderedPlacements.Count; i++)
                    orderedGuests[i] = orderedPlacements[i].Guest;
                _shepherd.PairVisibleGuestsInOrder(containerHwnd, orderedGuests);
            }
            else
            {
                _shepherd.PairZOrderBehind(containerHwnd, orderedPlacements[orderedPlacements.Count - 1].Guest);
            }
            return;
        }

        _shepherd.PositionGuestsDeferred(orderedPlacements, containerHwnd);
        for (int i = 0; i < orderedPlacements.Count; i++)
        {
            GuestPanePlacement p = orderedPlacements[i];
            if (!ObservedMatches(p.Guest.Hwnd, p.Rect))
                MarkRefusingPane(p.Guest, p.Rect);
            else
                ClearRefusingPane(p.Guest);
        }
    }

    /// <summary>
    /// Enters split mode with <paramref name="left"/> in the left pane and
    /// <paramref name="right"/> in the right pane. If a split is already active
    /// it is replaced first (any departing members are hidden journal-safely).
    /// The initiating tab (left) becomes the active/focused member.
    /// </summary>
    private void EnterSplit(CapturedWindow left, CapturedWindow right)
    {
        if (left == null || right == null || ReferenceEquals(left, right))
            return;
        // Use strong identity (token+PID+class), not bare IsWindow, so a recycled
        // HWND that happens to be live does not enter split as the wrong window.
        if (!_shepherd.IsCurrentCapturedWindow(left) || !_shepherd.IsCurrentCapturedWindow(right))
            return;

        // Remember the previously visible guest so it can be hidden if it is not
        // part of the new pair (a pre-split single active tab, or a member of a
        // replaced split pair).
        CapturedWindow? priorVisible = ShepherdActiveWindow;

        // Hide the guest that was visible before the split if it is not one of
        // the new pair before changing split/model state. A pending hide must
        // leave the old presentation authoritative instead of creating a
        // third visible guest beside the new pair.
        if (priorVisible != null && priorVisible != left && priorVisible != right
            && _viewModel.Tabs.Any(t => t.Model == priorVisible))
        {
            WindowHideOutcome hideOutcome = _shepherd.Hide(priorVisible);
            LogHidePending(priorVisible, hideOutcome);
            if (hideOutcome == WindowHideOutcome.RecoveryPending)
                return;
        }

        // DefinePair is the runtime authority for split membership/presented/
        // foreground/generation; it also hides departing members when replacing
        // an existing pair (the sole native hide for the replace path). A
        // RecoveryPending hide commits nothing, so the old presentation stays
        // authoritative and must be re-presented instead of building the new
        // pair beside a half-hidden old one.
        SplitTransitionResult define = _splitController.DefinePair(left, right, left);
        if (!define.Committed)
        {
            _log.Log($"SPLIT[enter-blocked] outcome={define.Native} left=0x{left.Hwnd.ToInt64():X} right=0x{right.Hwnd.ToInt64():X}; prior presentation retained.");
            DiagnosticRuntime.Record("split.enter", _containerHwnd, left.Hwnd,
                group: Group.Id.ToString("N"), action: "enter",
                result: define.Native == SplitNativeTransitionOutcome.RecoveryPending
                    ? "recovery-pending-prior-retained"
                    : "rejected");
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
            return;
        }
        InvalidateSplitPresentationSettle();
        // The visible set changed: recompute the container's minimum size from
        // the new pair's native minima, and clear refusals (fresh panes).
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        var leftTab = _viewModel.Tabs.FirstOrDefault(t => t.Model == left);
        if (leftTab != null)
        {
            // DefinePair already committed Foreground=left (Wave 3: one
            // authority); SetActiveTab only projects it into the strip.
            _viewModel.SetActiveTab(leftTab);
        }

        SyncViewModelComposites();

        SyncPersistedLayoutState();
        _log.Log($"SPLIT[enter] left=0x{left.Hwnd.ToInt64():X} right=0x{right.Hwnd.ToInt64():X}");
        DiagnosticRuntime.Record("split.enter", _containerHwnd, left.Hwnd,
            group: Group.Id.ToString("N"), action: "enter",
            result: "logical-state-updated",
            data: new Dictionary<string, string> { ["rightGuest"] = DiagnosticEnvironmentService.FormatHwnd(right.Hwnd) });
        LayoutSplitPanes();
    }

    /// <summary>Restores the composite owning <paramref name="focusedTab"/> and focuses it.</summary>
    private void ResumeSplitPair(TabViewModel focusedTab)
    {
        CapturedWindow focused = focusedTab.Model;
        LiveComposite? targetComposite = _splitController.FindCompositeForMember(focused);
        if (targetComposite == null)
            return;

        // Stranded-guest pre-gate (strong identity, mirroring EnterSplit): every
        // member of the composite being resumed must be live.
        for (int i = 0; i < targetComposite.Members.Count; i++)
        {
            if (!_shepherd.IsCurrentCapturedWindow(targetComposite.Members[i]))
                return;
        }

        CapturedWindow? current = ShepherdActiveWindow;
        if (!IsSplitPresented && current != null && !targetComposite.Contains(current)
            && NativeMethods.IsWindowVisible(current.Hwnd))
        {
            WindowHideOutcome outcome = _shepherd.Hide(current);
            LogHidePending(current, outcome);
            if (outcome == WindowHideOutcome.RecoveryPending)
            {
                TabViewModel? currentTab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, current));
                if (currentTab != null && !ReferenceEquals(_viewModel.ActiveTab, currentTab))
                    _viewModel.SetActiveTab(currentTab);
                DiagnosticRuntime.Record("split.resume", _containerHwnd, current.Hwnd,
                    group: Group.Id.ToString("N"), action: "single-to-pair", result: "recovery-pending");
                return;
            }
        }

        if (!_splitController.ResumeMember(focused))
        {
            TabViewModel? currentTab = current == null
                ? null
                : _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, current));
            if (currentTab != null && !ReferenceEquals(_viewModel.ActiveTab, currentTab))
                _viewModel.SetActiveTab(currentTab);
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
            DiagnosticRuntime.Record("split.resume", _containerHwnd, focused.Hwnd,
                group: Group.Id.ToString("N"), action: "single-to-pair", result: "member-stale-retained-single");
            return;
        }
        DisarmSplitPresentationSettle();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        _viewModel.SetActiveTab(focusedTab);
        LayoutSplitPanes(forceZOrder: true);
        _shepherd.SetForeground(focused);
        _log.Log($"SPLIT[resume] composite={targetComposite.CompositeId:N} preset={targetComposite.Preset} focused=0x{focused.Hwnd.ToInt64():X}");
        DiagnosticRuntime.Record("split.resume", _containerHwnd, focused.Hwnd,
            group: Group.Id.ToString("N"), action: "single-to-pair", result: "pair-restored");
    }

    private void ExitSplit(CapturedWindow? keepActive = null, Guid? compositeId = null)
    {
        LiveComposite? target = compositeId.HasValue
            ? _splitController.FindCompositeById(compositeId.Value)
            : (_splitController.PresentedComposite
                ?? (_splitController.Composites.Count > 0 ? _splitController.Composites[_splitController.Composites.Count - 1] : null));
        if (target == null)
            return;

        bool targetIsPresented = ReferenceEquals(_splitController.PresentedComposite, target);
        CapturedWindow[] oldMembers = target.Members.ToArray();

        // A dormant composite has an unrelated active guest or another
        // presented composite. Clearing it must not hide the active presentation.
        if (!targetIsPresented)
        {
            CapturedWindow? current = ShepherdActiveWindow;
            foreach (CapturedWindow member in oldMembers)
            {
                if (!NativeMethods.IsWindow(member.Hwnd) || !NativeMethods.IsWindowVisible(member.Hwnd))
                    continue;
                WindowHideOutcome hideOutcome = _shepherd.Hide(member);
                LogHidePending(member, hideOutcome);
                if (hideOutcome == WindowHideOutcome.RecoveryPending)
                {
                    if (IsSplitPresented)
                        LayoutSplitPanes();
                    else
                        LayoutShepherdActiveWindow();
                    return;
                }
            }
            _splitController.CommitExplicitExit(preferredSurvivor: null, compositeId: target.CompositeId);
            _constraintDirty = true;
            _paneContainment.InvalidateAll();
            SyncViewModelComposites();
            SyncPersistedLayoutState();
            _log.Log("SPLIT[exit] dormant composite cleared");
            DiagnosticRuntime.Record("split.exit", _containerHwnd, current?.Hwnd ?? IntPtr.Zero,
                group: Group.Id.ToString("N"), action: "exit-dormant", result: "single-guest-retained");
            if (IsSplitPresented)
                LayoutSplitPanes();
            else if (current != null && _viewModel.Tabs.Any(t => ReferenceEquals(t.Model, current)))
                LayoutShepherdActiveWindow();
            return;
        }

        // Presented composite: decide survivor BEFORE clearing it.
        CapturedWindow? survivor = (keepActive != null && _viewModel.Tabs.Any(t => t.Model == keepActive))
            ? keepActive
            : (target.Contains(ShepherdActiveWindow) ? ShepherdActiveWindow : oldMembers[0]);

        foreach (CapturedWindow m in oldMembers)
        {
            if (m != survivor && _viewModel.Tabs.Any(t => t.Model == m))
            {
                WindowHideOutcome hideOutcome = _shepherd.Hide(m);
                LogHidePending(m, hideOutcome);
                if (hideOutcome == WindowHideOutcome.RecoveryPending)
                    return;
            }
        }
        _splitController.CommitExplicitExit(survivor, target.CompositeId);
        DisarmSplitPresentationSettle();
        HideSplitDividerPopup();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        SyncViewModelComposites();
        SyncPersistedLayoutState();

        _log.Log("SPLIT[exit]");
        DiagnosticRuntime.Record("split.exit", _containerHwnd, survivor?.Hwnd ?? IntPtr.Zero,
            group: Group.Id.ToString("N"), action: "exit", result: "logical-state-updated");
        if (survivor != null)
        {
            var survivorTab = _viewModel.Tabs.FirstOrDefault(t => t.Model == survivor);
            if (survivorTab != null)
            {
                _viewModel.SetActiveTab(survivorTab);
                LayoutShepherdActiveWindow();
            }
        }
    }

    /// <summary>
    /// Starts a split from the initiating (right-clicked) tab, which becomes the
    /// LEFT pane. For exactly two tabs the sole other tab is auto-selected; for
    /// three or more the caller supplies <paramref name="chosenRight"/>.
    /// </summary>
    private void StartSplitFrom(TabViewModel leftTab, TabViewModel? chosenRight = null)
    {
        if (leftTab == null)
            return;
        // Re-validate against the CURRENT tab set: the context menu snapshots
        // the initiating tab at menu-open time, and the guest may have died or
        // been popped out in the ~200ms before the user clicks the split item.
        // A stale initiator would otherwise enter split with a released window
        // as LEFT: no composite gets installed and the released guest keeps
        // being glued into the left pane (adversarial review R1-F3).
        if (!_viewModel.Tabs.Contains(leftTab))
            return;
        if (chosenRight != null && !_viewModel.Tabs.Contains(chosenRight))
            return;
        CapturedWindow left = leftTab.Model;
        TabViewModel? rightTab = chosenRight
            ?? _viewModel.Tabs.FirstOrDefault(t => !ReferenceEquals(t, leftTab));
        if (rightTab == null)
            return; // fewer than 2 eligible tabs — the menu should be disabled
        EnterSplit(left, rightTab.Model);
    }

    /// <summary>
    /// Called when a split member leaves the group by any route (pop-out,
    /// drag-out, self-close, self-hide, group close). Ends split mode and
    /// promotes the surviving member to normal single visible guest. The
    /// departing member was already released/hidden by the removal path.
    /// </summary>
    private void HandleSplitMemberRemoved(CapturedWindow removed)
    {
        if (!IsSplitRelationshipDefined || !IsSplitMember(removed))
            return;
        bool wasPresented = _splitController.IsPresentedMember(removed);
        CapturedWindow? current = ShepherdActiveWindow;
        _log.Log($"SPLIT[member-gone] member=0x{removed.Hwnd.ToInt64():X} left split");
        CapturedWindow? survivor = _splitController.HandleMemberRemoved(removed);
        DisarmSplitPresentationSettle();
        if (!IsSplitPresented)
            HideSplitDividerPopup();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        SyncViewModelComposites();
        SyncPersistedLayoutState();

        if (!wasPresented)
        {
            if (IsSplitPresented)
                LayoutSplitPanes();
            else if (current != null && _viewModel.Tabs.Any(t => ReferenceEquals(t.Model, current)))
                LayoutShepherdActiveWindow();
            return;
        }

        if (IsSplitPresented)
        {
            if (survivor != null && _viewModel.Tabs.Any(t => t.Model == survivor))
                _viewModel.SetActiveTab(_viewModel.Tabs.First(t => t.Model == survivor));
            LayoutSplitPanes(forceZOrder: true);
            return;
        }

        if (survivor != null && _viewModel.Tabs.Any(t => t.Model == survivor))
        {
            var survivorTab = _viewModel.Tabs.First(t => t.Model == survivor);
            _viewModel.SetActiveTab(survivorTab);
            LayoutShepherdActiveWindow();
        }
    }

    private void Tabs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Only a genuine REMOVE ends a member's membership. A Move (reorder)
        // also carries OldItems but must NOT be mistaken for a removal — doing
        // so tore down the split on every tab reorder. Reset (Clear) is handled
        // by container close / group teardown, not here.
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
            return;
        if (IsSplitRelationshipDefined)
        {
            foreach (var item in e.OldItems!)
            {
                if (item is TabViewModel tvm && IsSplitMember(tvm.Model))
                    HandleSplitMemberRemoved(tvm.Model);
            }
        }
    }

    #endregion

    /// <summary>
    /// Restores a captured window that minimized itself (e.g. via the guest app's
    /// own custom-drawn minimize button or an in-app shortcut). A captured child
    /// has no taskbar presence, so leaving it iconic shows a black content area
    /// with no way to bring it back. Only the active tab is restored eagerly;
    /// inactive tabs are restored when they are next activated. In split mode a
    /// minimizing member is restored inside its own pane.
    /// </summary>
    public void RestoreMinimizedWindow(CapturedWindow window)
    {
        // In split mode either visible member may be restored inside its pane;
        // otherwise only the active tab is restored eagerly.
        if (IsSplitPresented)
        {
            if (!_splitController.IsPresentedMember(window))
                return;
        }
        else if (_viewModel.ActiveTab?.Model != window)
        {
            return;
        }
        // Strong identity: recycled HWND that happens to be iconic must not restore the wrong window.
        if (!_shepherd.IsCurrentCapturedWindow(window) || !NativeMethods.IsIconic(window.Hwnd))
            return;
        // A window that minimizes AND drops WS_VISIBLE is minimizing to the
        // tray (X-button close on tray apps) — restoring it here would fight
        // the guest and defeat the guest-initiated-hide teardown. But a guest
        // that does both (e.g. WindowState = Minimized; Hide();) fires this
        // MINIMIZESTART-triggered check before its own very next line has
        // taken effect — checking IsWindowVisible synchronously here can
        // observe "iconic AND still visible" in that narrow gap and wrongly
        // decide to restore. Defer briefly so an immediately-following Hide()
        // has a chance to land first; re-check both flags at that point.
        // Defer briefly so an immediately-following Hide()
        // has a chance to land first; re-check both flags at that point.
        _restoreMinimizedTimer.Schedule(TimeSpan.FromMilliseconds(200), () =>
        {
            // The tab can also be released inside this same 200ms window — popped
            // out, tray-closed, or torn down along with the whole container. By
            // then Release has already restored the guest to its capture-time
            // placement, which is legitimately a MINIMIZED one for a window that
            // was captured while iconic, so an unguarded SW_RESTORE here silently
            // undoes it. The active-tab check alone is not enough: a closed
            // container keeps its view model intact, so also require the shepherd
            // sync to still own this guest (ContainerWindow_Closed nulls it).
            if (IsSplitPresented)
            {
                if (!_splitController.IsPresentedMember(window))
                    return;
            }
            else if (ShepherdActiveWindow != window || _viewModel.ActiveTab?.Model != window)
            {
                return;
            }
            // Re-validate strong identity at tick time — the 200ms defer outlives HWND recycling.
            if (!_shepherd.IsCurrentCapturedWindow(window)
                || !NativeMethods.IsIconic(window.Hwnd)
                || !NativeMethods.IsWindowVisible(window.Hwnd))
                return;

            if (!_shepherd.RestoreMinimized(window))
                return;
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
        });
    }

    /// <summary>
    /// Tracks a captured guest's interactive move/size modal loop. Shepherded
    /// guests remain independent top-level HWNDs, so Windows can start a native
    /// move/size loop on their real frame. That interaction is not a pop-out
    /// gesture: while captured, TabDock owns the geometry and re-glues the guest
    /// to its pane when the native loop ends. Explicit Pop out remains available
    /// through the tab UI.
    /// </summary>
    public void NoteGuestMoveSize(CapturedWindow window, bool started)
    {
        if (started)
        {
            _guestMoveSizeActive = true;
            _guestMoveSizeGeneration++;
            DiagnosticRuntime.Record("guest.movesize.start", _containerHwnd, window.Hwnd,
                group: Group.Id.ToString("N"), action: "observe", result: "callback-received");
            return;
        }
        _guestMoveSizeActive = false;
        long finalGeneration = ++_guestMoveSizeGeneration;

        // In split mode either visible member may be dragged out by its own real
        // title bar; otherwise only the active tab is tracked.
        if (IsSplitPresented)
        {
            if (!_splitController.IsPresentedMember(window))
                return;
        }
        else if (_viewModel.ActiveTab?.Model != window)
        {
            return;
        }
        // Strong identity before any geometry read — recycled HWND must not be measured as this member.
        if (!_shepherd.IsCurrentCapturedWindow(window) || !NativeMethods.IsWindowVisible(window.Hwnd)
            || NativeMethods.IsIconic(window.Hwnd) || NativeMethods.IsZoomed(window.Hwnd))
            return;

        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        // Measure against the member's OWN pane rect in split mode so the
        // re-glue path is deterministic even when the other pane is foreground.
        NativeMethods.RECT docked = IsSplitPresented ? SplitPaneRect(window) : GetContentAreaScreenRect();
        NativeMethods.GetWindowRect(window.Hwnd, out NativeMethods.RECT guest);
        bool moved = guest.left != docked.left || guest.top != docked.top
            || guest.right != docked.right || guest.bottom != docked.bottom;
        if (moved)
            _log.Log($"SHEPHERD[re-glue] guest=0x{window.Hwnd.ToInt64():X} native move/size ended outside assigned pane; restoring.");

        if (IsSplitPresented)
            LayoutSplitPanes();
        else
            LayoutShepherdActiveWindow(forceZOrder: true);

        // WinEvent dispatch is already posted to the WPF thread, but USER32 can
        // finish the final drag normalization after the movesize-end callback's
        // first synchronous layout. One bounded render-priority pass observes
        // that final native state without a blind sleep or a timer. The
        // generation and member checks prevent a released/recycled HWND from
        // receiving stale repair work.
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            // Strong identity at render time — a recycled HWND that happens to
            // be live/visible must not be re-glued as the old guest.
            if (finalGeneration != _guestMoveSizeGeneration
                || _containerHwnd == IntPtr.Zero
                || _guestMoveSizeActive
                || !_shepherd.IsCurrentCapturedWindow(window)
                || !NativeMethods.IsWindowVisible(window.Hwnd))
                return;

            if (IsSplitPresented && _splitController.IsPresentedMember(window))
            {
                _constraintDirty = true;
                _paneContainment.InvalidateAll();
                LayoutSplitPanes();
            }
            else if (!IsSplitPresented && ReferenceEquals(ShepherdActiveWindow, window))
            {
                LayoutShepherdActiveWindow(forceZOrder: true);
            }
        }));

        NativeMethods.GetWindowRect(window.Hwnd, out NativeMethods.RECT after);
        DiagnosticRuntime.Record("guest.movesize.end", _containerHwnd, window.Hwnd,
            group: Group.Id.ToString("N"), action: moved ? "re-glue" : "observe",
            result: "dispatched",
            data: new Dictionary<string, string>
            {
                ["assignedPane"] = $"{docked.left},{docked.top},{docked.Width}x{docked.Height}",
                ["guestBefore"] = $"{guest.left},{guest.top},{guest.Width}x{guest.Height}",
                ["guestAfter"] = $"{after.left},{after.top},{after.Width}x{after.Height}",
                ["reGlueRequested"] = moved.ToString(),
            });
    }

    /// <summary>
    /// Reconciles a guest whose observed geometry/state has drifted outside its
    /// assigned presentation contract (maximize, fullscreen, monitor move).
    /// This is the bounded, identity-checked repair for LOCATIONCHANGE: it
    /// restores a zoomed guest and re-glues a misplaced one via the existing
    /// Shepherd authority. The pane-containment refusal guard prevents a resize
    /// war, and the move-size coalescing prevents storms.
    /// </summary>
    public void ReconcilePresentationDrift(CapturedWindow window)
    {
        if (!_shepherd.IsCurrentCapturedWindow(window))
            return;
        if (_guestMoveSizeActive || _modalElevation.IsModalOpen)
            return;
        if (WindowState == WindowState.Minimized)
            return;
        if (!NativeMethods.IsWindow(window.Hwnd) || !NativeMethods.IsWindowVisible(window.Hwnd))
            return;
        // Iconic is owned by the minimize timer path; do not fight it here.
        if (NativeMethods.IsIconic(window.Hwnd))
            return;
        bool isPresentedSplitMember = _splitController.IsPresentedMember(window);
        bool shouldBeVisible;
        if (IsSplitPresented)
        {
            if (!isPresentedSplitMember)
                return;
            shouldBeVisible = true;
        }
        else
        {
            shouldBeVisible = ReferenceEquals(ShepherdActiveWindow, window);
            if (!shouldBeVisible)
                return;
        }

        // Build assigned vs observed for the pure drift policy.
        NativeMethods.RECT assigned;
        if (IsSplitPresented)
            assigned = SplitPaneRect(window);
        else if (!TryGetContentAreaScreenRect(out assigned) || assigned.Width == 0 || assigned.Height == 0)
            return;
        NativeMethods.GetVisibleWindowRect(window.Hwnd, out NativeMethods.RECT observed);
        _shepherd.ObserveNativePresentation(window);
        bool isZoomed = NativeMethods.IsZoomed(window.Hwnd);
        bool isVisible = NativeMethods.IsWindowVisible(window.Hwnd);
        var eval = GuestPresentationDriftPolicy.EvaluateSingle(
            assigned,
            observed,
            isZoomed,
            isIconic: false,
            isVisible,
            shouldBeVisible,
            GuestRectEpsilon(window.Hwnd));
        if (!eval.NeedsReconciliation)
            return;

        _log.Log($"SHEPHERD[drift-reconcile] guest=0x{window.Hwnd.ToInt64():X} kind={eval.Kind} assigned={assigned.left},{assigned.top},{assigned.Width}x{assigned.Height} observed={observed.left},{observed.top},{observed.Width}x{observed.Height} zoomed={isZoomed}");
        DiagnosticRuntime.Record("guest.drift", _containerHwnd, window.Hwnd,
            group: Group.Id.ToString("N"), action: "reconcile", result: eval.Kind.ToString(),
            data: new Dictionary<string, string>
            {
                ["assigned"] = $"{assigned.left},{assigned.top},{assigned.Width}x{assigned.Height}",
                ["observed"] = $"{observed.left},{observed.top},{observed.Width}x{observed.Height}",
                ["zoomed"] = isZoomed.ToString(),
            });

        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        if (IsSplitPresented)
            LayoutSplitPanes();
        else
            LayoutShepherdActiveWindow(forceZOrder: true);
    }

    /// <summary>
    /// Refreshes the title of the one tab whose guest was renamed. A name
    /// change concerns exactly one member, so invalidating every tab's Title
    /// binding (as the previous RefreshTabTitles did) made WPF re-read and
    /// re-measure every tab in the strip for each rename — and guests that
    /// mirror document content into their caption rename constantly.
    /// </summary>
    public void RefreshTabTitle(CapturedWindow window)
    {
        foreach (var tab in _viewModel.Tabs)
        {
            if (tab.Model == window)
            {
                tab.RefreshTitle();
                return;
            }
        }
    }

    #region Drag reorder / drag-out release

    private void TabsListBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
            return;

        ListBoxItem? item = FindListBoxItem(e.OriginalSource);
        if (item?.DataContext is not TabViewModel tab)
            return;

        // Honor UserSettings.TabBehavior.MiddleClickAction (Detach default | Close | None).
        e.Handled = true;
        EndDrag();
        HandleMiddleClickTab(tab);
    }

    private void TabsListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? cur = e.OriginalSource as DependencyObject; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is Button or TextBox)
            {
                _tabDrag.Cancel();
                return;
            }
        }

        ListBoxItem? draggedItem = FindListBoxItem(e.OriginalSource);
        if (draggedItem == null)
        {
            _tabDrag.Cancel();
            return;
        }
        // While a pair is PRESENTED the strip holds the composite as the
        // selected tab-strip unit: swallow presses on ordinary tab items so a
        // NON-member click cannot select itself and trigger the revert/
        // SelectionChanged ping-pong (the pair and the visible set stay
        // untouched; each tab's × button keeps working). Reorder/drag-out of
        // ordinary tabs remains available while the pair is merely DORMANT.
        if (IsSplitPresented)
        {
            if (draggedItem.DataContext is TabViewModel)
            {
                for (DependencyObject? cur = e.OriginalSource as DependencyObject; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is Button)
                        return;
                }
                e.Handled = true;
            }
            _tabDrag.Cancel();
            return;
        }

        // The composite itself is deliberately NOT a drag unit in either split
        // state (documented contract: the pair is reference-identified by the
        // controller; its halves own their own click/focus/close semantics).
        // Drop targeting may still place other tabs AROUND the composite slot.
        if (draggedItem.DataContext is not TabViewModel draggedTab)
        {
            _tabDrag.Cancel();
            return;
        }
        _tabDrag.BeginPotentialDrag(draggedTab, draggedItem, e.GetPosition(TabsListBox));
        // Do NOT take mouse capture here. Capturing during the tunneling event
        // makes WPF route the subsequent bubbling MouseLeftButtonDown to the
        // ListBox (the capture holder) instead of the ListBoxItem, so the item's
        // click-to-select logic never runs and tab clicks silently do nothing.
        // Capture starts in MouseMove once the drag threshold is exceeded.
        e.Handled = false;
    }

    private void TabsListBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDrag.DraggedTab == null || _tabDrag.DraggedItem == null)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        Point pos = e.GetPosition(TabsListBox);
        bool wasDragging = _tabDrag.IsDragging;
        if (!_tabDrag.UpdateDragPosition(pos, DragThreshold))
            return;
        if (!wasDragging)
        {
            Mouse.Capture(TabsListBox);
            SnapshotDragSlots();
        }

        // Dragged outside the container window => release (pop out).
        // Compare in device-independent units relative to this window;
        // PointToScreen yields device pixels, which diverge from the DIP-based
        // window rect on any DPI scale other than 100%.
        Point posInWindow = e.GetPosition(this);
        if (posInWindow.X < 0 || posInWindow.Y < 0 ||
            posInWindow.X > ActualWidth || posInWindow.Y > ActualHeight)
        {
            TabViewModel? tab = _tabDrag.DraggedTab;
            EndDrag();
            if (tab != null)
                _viewModel.DetachTabManually(tab);
            return;
        }

        // Resolve the frozen boundary, then translate it to the final move
        // index after the dragged item is removed. This keeps a stationary
        // pointer on one side of a neighbor from toggling A->B->A as live
        // authoritative indexes change after the first move.
        int? boundaryIndex = GetDropIndex(pos);
        if (boundaryIndex.HasValue && _tabDrag.DraggedTab != null)
        {
            int currentIndex = _viewModel.Tabs.IndexOf(_tabDrag.DraggedTab);
            int? targetIndex = TabStripDragProjection.AdjustForDraggedItem(
                boundaryIndex,
                currentIndex,
                _viewModel.Tabs.Count,
                _viewModel.PinnedCount,
                _tabDrag.DraggedTab.IsPinned);
            if (targetIndex.HasValue && targetIndex.Value != currentIndex)
                _viewModel.ReorderTabs(currentIndex, targetIndex.Value);
        }
    }

    private void TabsListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag();
    }

    private void EndDrag()
    {
        bool committedReorder = _tabDrag.CompleteDrag();
        Mouse.Capture(null);
        _dragSlots = null;
        _dragSlotCount = 0;
        _dragSlotsValid = false;
        if (committedReorder)
            _viewModel.CommitReorder();
    }

    private ListBoxItem? FindListBoxItem(object source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current != null && !(current is ListBoxItem))
        {
            current = VisualTreeHelper.GetParent(current);
        }
        return current as ListBoxItem;
    }

    /// <summary>
    /// Caches each VISIBLE strip slot's horizontal midpoint plus its item at
    /// drag start. The ListBox is bound to DisplayTabs — with a split pair
    /// defined (dormant included) that is shorter than Tabs and contains a
    /// composite item, so snapshotting Tabs-space containers here used to
    /// invalidate on every missing container and silently disable all reorder
    /// while a pair existed. Geometry is settled at drag start; mid-drag it is
    /// not — a reorder moves the slots under a stationary pointer, and
    /// recomputing the drop index from live containers made the next MouseMove
    /// reorder straight back (the H2 oscillation: hundreds of A-&gt;B / B-&gt;A
    /// flips per second).
    /// </summary>
    private void SnapshotDragSlots()
    {
        var slots = new System.Collections.Generic.List<TabStripDragProjection.DragSlot>(_viewModel.DisplayTabs.Count);
        for (int i = 0; i < _viewModel.DisplayTabs.Count; i++)
        {
            if (TabsListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item
                && item.DataContext != null)
            {
                Point itemPos = item.TranslatePoint(new Point(0, 0), TabsListBox);
                slots.Add(new TabStripDragProjection.DragSlot(itemPos.X + item.ActualWidth / 2, item.DataContext));
            }
            else
            {
                // A container is missing (virtualized/not yet generated); the
                // cache would be misaligned. Disable reorder for this drag.
                _dragSlots = null;
                _dragSlotCount = 0;
                _dragSlotsValid = false;
                return;
            }
        }
        _dragSlots = slots;
        _dragSlotCount = slots.Count;
        _dragSlotsValid = true;
    }

    /// <summary>View-side anchor resolver for <see cref="TabStripDragProjection"/>.</summary>
    private int? ResolveSlotAnchor(object stripItem)
        => stripItem switch
        {
            TabViewModel tab => IndexOrUnresolved(_viewModel.Tabs.IndexOf(tab)),
            SplitCompositeViewModel composite when composite.Left != null
                => IndexOrUnresolved(_viewModel.Tabs.IndexOf(composite.Left)),
            _ => null,
        };

    private static int? IndexOrUnresolved(int index)
        => index >= 0 ? index : null;

    private int? GetDropIndex(Point mousePos)
    {
        if (!_dragSlotsValid || _dragSlots == null)
            return null;

        // A structural change mid-drag (a tab destroyed or hidden by a WinEvent
        // handler between mouse moves) invalidates the cache. Re-snapshot:
        // reorders are collection Moves and never change either count, so this
        // cannot reintroduce the oscillation feedback loop.
        if (_viewModel.DisplayTabs.Count != _dragSlotCount)
        {
            SnapshotDragSlots();
            if (!_dragSlotsValid || _dragSlots == null)
                return null;
        }

        return TabStripDragProjection.ResolveDropTargetIndex(
            _dragSlots, mousePos.X, ResolveSlotAnchor, _viewModel.Tabs.Count);
    }

    #endregion

    /// <summary>
    /// Production delegate from the tested <see cref="SplitPresentationController"/>
    /// seams to the real <see cref="WindowShepherdService"/>. The controller owns
    /// split membership/presented/foreground/generation and calls these to
    /// perform the native hide/show/position/foreground transitions, so there is
    /// exactly one runtime authority for split state.
    /// </summary>
    private sealed class ShepherdPresentationOps : IPresentationOperations
    {
        private readonly ContainerWindow _owner;
        public ShepherdPresentationOps(ContainerWindow owner) => _owner = owner;

        public WindowHideOutcome Hide(CapturedWindow window)
            => _owner._shepherd.Hide(window);

        public void PositionAndShow(CapturedWindow window, IntPtr containerHwnd, NativeMethods.RECT screenRect)
            => _owner._shepherd.PositionAndShow(window, containerHwnd, screenRect);

        public void PositionGuestsDeferred(CapturedWindow top, NativeMethods.RECT topRect, CapturedWindow bottom, NativeMethods.RECT bottomRect, IntPtr containerHwnd)
            => _owner._shepherd.PositionGuestsDeferred(top, topRect, bottom, bottomRect, containerHwnd);

        public void PositionGuestsDeferred(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd)
            => _owner._shepherd.PositionGuestsDeferred(orderedPanes, containerHwnd);

        public void SetForeground(CapturedWindow window)
            => _owner._shepherd.SetForeground(window);

        public void PairZOrderBehind(IntPtr containerHwnd, CapturedWindow guest)
            => _owner._shepherd.PairZOrderBehind(containerHwnd, guest);

        public bool IsCurrentCapturedWindow(CapturedWindow window)
            => _owner._shepherd.IsCurrentCapturedWindow(window);
    }
}
