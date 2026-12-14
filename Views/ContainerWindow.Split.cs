using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

/// <summary>
/// The split-presentation concern of <see cref="ContainerWindow"/>: everything
/// above the ordinary tab selection/drag handlers that keeps the split
/// composite a persistent relationship while the user interacts with either
/// member or merely hovers/right-clicks another tab. An explicit LEFT click on
/// an ordinary non-member suspends the pair and presents that tab normally.
///
/// Concerns owned here, in order:
/// 1. Lifecycle hooks — split-interaction wiring plus settle disarm (below).
/// 2. Non-member activation — the third-tab click that suspends a presented
///    pair through SplitInteractionPolicy + SuspendForGuest.
/// 3. Post-popup presentation settle — the CompositionTarget one-shot that
///    re-glues and re-foregrounds the pair after chrome teardown.
///
/// All state decisions live in SplitPresentationController /
/// SplitInteractionPolicy / SplitPresentationPolicy; this partial only owns
/// WPF wiring for them. It does not touch the Shepherd/no-reparent native
/// mutation core.
/// </summary>
public partial class ContainerWindow
{
    private bool _splitInteractionHooksAttached;

    // ------------------------------------------------------------------
    // 1. Lifecycle hooks.
    //
    // Settle teardown is deliberately reachable from TWO sites: OnClosed here
    // (this file's own hooks) and ContainerWindow_Closed in the main partial
    // (which must not depend on partial OnClosed ordering). Both funnel into
    // the ONE idempotent DisarmSplitPresentationSettle helper — there is no
    // second unsubscribe path for CompositionTarget.Rendering anywhere.
    // ------------------------------------------------------------------

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (_splitInteractionHooksAttached)
            return;

        // This handler is wired in XAML, so it is registered during
        // InitializeComponent BEFORE the ordinary drag/selection guard that
        // ContainerWindow.xaml.cs subscribes in code afterwards. WPF invokes
        // instance handlers on the same element in subscription order, so this
        // handler sees the preview event first and owns pair -> C/D activation
        // via its own hit-test; it is not a handledEventsToo recovery path.
        _viewModel.DisplayTabs.CollectionChanged += SplitDisplayTabs_CollectionChanged;
        _splitInteractionHooksAttached = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_splitInteractionHooksAttached)
        {
            _viewModel.DisplayTabs.CollectionChanged -= SplitDisplayTabs_CollectionChanged;
            _splitInteractionHooksAttached = false;
        }
        DisarmSplitPresentationSettle();
        HideSplitDividerPopup();
        base.OnClosed(e);
    }

    // ------------------------------------------------------------------
    // 2. Non-member activation (third-tab click suspends the pair).
    // ------------------------------------------------------------------

    /// <summary>
    /// Registered by XAML before the code-behind drag/selection guard, so on a
    /// LEFT click over an ordinary (non-member) tab while a pair is presented,
    /// this handler runs first and suspends the pair directly — the click path
    /// never depends on the later guard or on its handled state.
    /// </summary>
    private void TabsListBox_PreviewMouseLeftButtonDown_SplitInteraction(object sender, MouseButtonEventArgs e)
    {
        if (!IsSplitPresented)
            return;

        // Resolve from the actual pointer hit rather than trusting
        // OriginalSource alone: the source can be a content element nested
        // inside the tab template, so InputHitTest (with OriginalSource as
        // fallback) locates the tab item.
        DependencyObject? hit = TabsListBox.InputHitTest(e.GetPosition(TabsListBox)) as DependencyObject;
        ListBoxItem? item = hit != null ? FindListBoxItem(hit) : FindListBoxItem(e.OriginalSource);

        if (item?.DataContext is not TabViewModel target || _splitController.IsPresentedMember(target.Model))
            return;

        // Buttons inside a tab retain their structural action (pop out/close).
        // Resolve the hit through the SAME SplitInteractionPolicy the
        // deterministic tests exercise, so production and tests share one
        // classifier for the split interaction (no parallel decision model).
        DependencyObject? source = hit ?? e.OriginalSource as DependencyObject;
        bool isButtonHit = false;
        for (DependencyObject? current = source; current != null && current != item;)
        {
            if (current is Button) { isButtonHit = true; break; }
            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        if (isButtonHit)
            return;

        SplitPresentationState state = _splitController.ToState();
        bool isStaleIdentity = !_shepherd.IsCurrentCapturedWindow(target.Model);
        SplitInteractionAction action = SplitInteractionPolicy.Classify(
            state,
            isSplitPresented: true,
            isTargetSplitMember: false,
            isButtonHit: false,
            isStaleIdentity: isStaleIdentity,
            nativeOutcome: SplitNativeTransitionOutcome.Succeeded,
            isRightClickOrHover: false);

        if (action != SplitInteractionAction.SuspendPairForGuest)
            return;

        // One authoritative WPF routed-event transaction: classify, mark handled,
        // suspend the pair (via the controller), activate C/D, layout/show once,
        // foreground once.
        e.Handled = true;
        EndDrag();
        int tid = RuntimeTelemetry.Instance.BeginTransition();
        RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.Classified);
        _log.Log($"SPLIT[third-tab] activate guest=0x{target.Model.Hwnd.ToInt64():X}");

        if (SuspendPresentedPairForUserSelection(target))
        {
            RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.TargetVisible);
            RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.ForegroundRequested);
            RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.Stable);
            RuntimeTelemetry.Instance.CompleteTransition(tid);
            DiagnosticRuntime.Record("split.third-tab", _containerHwnd, target.Model.Hwnd,
                group: Group.Id.ToString("N"), action: "activate-non-member", result: "pair-suspended-single-pass");
            return;
        }

        RuntimeTelemetry.Instance.CompleteTransition(tid);
        // SuspendPresentedPairForUserSelection repairs a partially-hidden pair
        // before returning false. Do not issue a second LayoutSplitPanes here:
        // duplicate native positioning in the same input turn was unnecessary
        // presentation churn and could be visible as a render/jitter pulse.
        DiagnosticRuntime.Record("split.third-tab", _containerHwnd, target.Model.Hwnd,
            group: Group.Id.ToString("N"), action: "activate-non-member", result: "pair-retained");
    }

    /// <summary>
    /// User-selection variant of pair suspension. It preserves the same
    /// journal-safe/fail-closed ordering as SuspendSplitPairForGuest, but makes
    /// the pair -> single-guest presentation exactly one native transition:
    /// each pair member is hidden once, C/D is positioned/shown once, and then
    /// foreground is requested once.
    ///
    /// SuspendForGuest commits Foreground=guest BEFORE returning, so by the
    /// time SetActiveTab raises the ActiveTab notification the presentation
    /// authority already names the target: SyncShepherdActiveWindow's
    /// ReferenceEquals guard makes that notification a no-op and this method
    /// performs the single explicit layout below. (Pre-Wave-3 this required
    /// hand-pre-seeding a separate view field; the ordering trick is now just
    /// "commit, then project".)
    /// </summary>
    private bool SuspendPresentedPairForUserSelection(TabViewModel targetTab)
    {
        CapturedWindow guest = targetTab.Model;
        if (!IsSplitPresented || IsSplitMember(guest))
            return false;

        // A user click is a cold/destructive presentation boundary, so use the
        // full Shepherd identity gate rather than IsWindow alone. A recycled
        // HWND must never cause us to hide the valid pair and then attempt to
        // present an unrelated replacement window.
        if (!_shepherd.IsCurrentCapturedWindow(guest))
        {
            DiagnosticRuntime.Record("split.suspend", _containerHwnd, guest.Hwnd,
                group: Group.Id.ToString("N"), action: "pair-to-single", result: "target-identity-rejected");
            return false;
        }

        // SuspendForGuest hides both members via the production shim and
        // re-validates current identity; on failure it commits NOTHING — the
        // authoritative pair (and its foreground) is retained untouched, so
        // there is no rollback write to make — re-present it exactly once.
        // Each native hide registers its provenance with GuestHideProvenance,
        // so the queued EVENT_OBJECT_HIDE for either member can never be
        // misread as a guest tray-close.
        if (!_splitController.SuspendForGuest(guest))
        {
            LayoutSplitPanes();
            DiagnosticRuntime.Record("split.suspend", _containerHwnd, guest.Hwnd,
                group: Group.Id.ToString("N"), action: "pair-to-single", result: "recovery-pending-pair-retained");
            return false;
        }

        // Controller owns presented/foreground/generation (it bumped the
        // generation and disarmed its own settle while suspending); the
        // container keeps constraint/refusal concerns.
        DisarmSplitPresentationSettle();
        HideSplitDividerPopup();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        // Project the committed authority into the UI selection. The sync this
        // triggers observes Foreground == ActiveTab.Model and no-ops.
        if (!ReferenceEquals(_viewModel.ActiveTab, targetTab))
            _viewModel.SetActiveTab(targetTab);

        LayoutShepherdActiveWindow();
        _shepherd.SetForeground(guest);

        _log.Log($"SPLIT[suspend] guest=0x{guest.Hwnd.ToInt64():X}");
        _log.Log($"SPLIT[single] guest=0x{guest.Hwnd.ToInt64():X} pair=dormant");
        DiagnosticRuntime.Record("split.suspend", _containerHwnd, guest.Hwnd,
            group: Group.Id.ToString("N"), action: "pair-to-single", result: "pair-retained-single-pass");
        return true;
    }

    // ------------------------------------------------------------------
    // 3. Post-popup presentation settle (CompositionTarget one-shot).
    // ------------------------------------------------------------------

    /// <summary>
    /// Split creation is normally invoked from a WPF ContextMenu. EnterSplit
    /// updates logical membership immediately, but its first LayoutSplitPanes
    /// call intentionally no-ops while TabDock chrome is raised. Watch the
    /// display projection for the new composite and perform one post-popup
    /// settle on the first render frame after chrome is no longer active.
    ///
    /// Why CompositionTarget.Rendering (not LayoutUpdated): LayoutUpdated fires
    /// once per layout pass, but a popup close may finish its z-restore at
    /// DispatcherPriority.Input AFTER layout — a LayoutUpdated settle would
    /// still race that pending Input restore and steal foreground from chrome.
    /// Rendering runs after Input, so waiting for it guarantees the popup
    /// teardown's restore is done. IsContainerChromeInteractionActive()
    /// keeps the one-shot armed if chrome is still active.
    ///
    /// The settle is deliberately ordinary positioning plus SetForeground: no
    /// WM_SIZE synthesis, style mutation, reparenting, or frame-change flags.
    /// This gives Chromium-family guests the same real activation/repaint they
    /// otherwise receive only after the user's first click in the pane.
    /// </summary>
    private void SplitDisplayTabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!IsSplitPresented)
        {
            DisarmSplitPresentationSettle();
            return;
        }

        // Tracked field prevents duplicate CompositionTarget.Rendering subscriptions
        // and guarantees unsubscribe even if _splitController already cleared SettlePending.
        if (_settleRenderingSubscribed)
            return;

        _splitController.ArmSettle();
        CompositionTarget.Rendering += SplitPresentationSettle_Rendering;
        _settleRenderingSubscribed = true;
    }

    private bool _settleRenderingSubscribed;

    private void SplitPresentationSettle_Rendering(object? sender, EventArgs e)
    {
        if (!_splitController.SettlePending)
        {
            if (_settleRenderingSubscribed)
            {
                CompositionTarget.Rendering -= SplitPresentationSettle_Rendering;
                _settleRenderingSubscribed = false;
            }
            return;
        }
        // Validate the stale-callback guards BEFORE any native work (Q5/Q6/Q7):
        // - Generation must still match the current ContainerWindow generation
        //   (a Suspension or exit bumped it, making this callback stale).
        // - Presentation must still be active (exit/suspend made it dormant).
        // IsCurrentSettle + IsSplitPresented together prevent a dormant pair
        // from being accidentally resurrected (Q7) or a stale generation
        // from running after mode changed (Q6).
        var settleState = new TabDock.Models.SplitPresentationState(
            _splitController.Left?.Hwnd.ToString("X"),
            _splitController.Right?.Hwnd.ToString("X"),
            IsSplitPresented,
            _splitController.Foreground?.Hwnd.ToString("X") ?? _splitController.Left?.Hwnd.ToString("X"),
            _splitController.Generation);
        if (!TabDock.Models.SplitPresentationPolicy.IsCurrentSettle(
                settleState,
                _splitController.SettleGeneration)
            || !IsSplitPresented)
        {
            DisarmSplitPresentationSettle();
            return;
        }
        // Extra explicit guard: verify the ContainerWindow fields match the
        // controller-level state used by IsCurrentSettle — the two generations
        // must agree and presentation still true before LayoutSplitPanes (Q5).
        if (_splitController.SettleGeneration != _splitController.Generation)
        {
            DisarmSplitPresentationSettle();
            return;
        }

        // ContextMenu.Closed -> EndChromePopup queues the normal z-order restore
        // at Input priority. Rendering runs after that transition; if another
        // TabDock-owned chrome surface is still active, keep the one-shot armed
        // instead of stealing foreground from it. Input-priority z-restore races
        // are avoided because Rendering fires after Input, but an interactively
        // held popup (right-click menu still open) must still defer.
        if (IsContainerChromeInteractionActive())
            return;

        CapturedWindow? focused = _splitController.Foreground ?? _splitController.Left;
        if (focused == null || !IsSplitMember(focused))
        {
            DisarmSplitPresentationSettle();
            return;
        }

        // Split entry is normally initiated by a TabDock popup, but the
        // dispatcher callback can run after another application has taken the
        // real foreground.  A generation match alone does not grant
        // foreground ownership: do not raise either guest or call
        // SetForeground when the workspace is already in the background.
        // The owned-popup case is covered by IsContainerChromeInteractionActive
        // above; the root-owner check keeps this guard correct for any other
        // TabDock-owned transient HWND.
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        bool foregroundBelongsToWorkspace = IsSplitWorkspaceForeground()
            || (foreground != IntPtr.Zero
                && NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOTOWNER) == _containerHwnd);
        if (!foregroundBelongsToWorkspace)
        {
            DisarmSplitPresentationSettle();
            DiagnosticRuntime.Record("split.settled", _containerHwnd, focused.Hwnd,
                group: Group.Id.ToString("N"), action: "foreground-guard", result: "skipped-background");
            return;
        }

        DisarmSplitPresentationSettle();
        // Split entry changes the visible top-level window set from one guest
        // to two.  The ordinary geometry-preserving pass intentionally avoids
        // z-order churn, but that weaker predicate cannot detect an unrelated
        // HWND (or the container itself) interleaved between the new panes.
        // This is the one-shot foreground-owned settle, so reassert the whole
        // local stack before handing real foreground to the initiating member.
        LayoutSplitPanes(forceZOrder: true);
        if (NativeMethods.GetForegroundWindow() != _containerHwnd
            && NativeMethods.GetForegroundWindow() != focused.Hwnd)
        {
            DiagnosticRuntime.Record("split.settled", _containerHwnd, focused.Hwnd,
                group: Group.Id.ToString("N"), action: "foreground-guard", result: "changed-during-layout");
            return;
        }
        if (IsSplitPresented
            && _splitController.SettleGeneration == _splitController.Generation
            && IsSplitMember(focused))
        {
            _shepherd.SetForeground(focused);
            _log.Log($"SPLIT[settled] foreground=0x{focused.Hwnd.ToInt64():X}");
            DiagnosticRuntime.Record("split.settled", _containerHwnd, focused.Hwnd,
                group: Group.Id.ToString("N"), action: "post-popup-layout-and-foreground", result: "requested");
        }
    }

    private void DisarmSplitPresentationSettle()
    {
        // Always unsubscribe when the view registered CompositionTarget.Rendering,
        // even if _splitController already cleared SettlePending internally (e.g.
        // during SuspendForGuest, HandleMemberRemoved, CommitExplicitExit, Clear).
        if (_splitController.SettlePending)
            _splitController.DisarmSettle();
        if (_settleRenderingSubscribed)
        {
            CompositionTarget.Rendering -= SplitPresentationSettle_Rendering;
            _settleRenderingSubscribed = false;
        }
    }

    // ------------------------------------------------------------------
    // 4. Adaptive dual-pane layout controls & Shepherd-safe splitter.
    // ------------------------------------------------------------------

    private int GetCurrentDividerPhysicalPx()
    {
        if (_splitController.DividerThicknessDip <= 0)
            return 0;

        uint dpi = NativeMethods.USER_DEFAULT_SCREEN_DPI;
        if (_containerHwnd != IntPtr.Zero)
        {
            uint queried = NativeMethods.GetDpiForWindow(_containerHwnd);
            if (queried != 0)
                dpi = queried;
        }
        return LayoutGeometryEngine.ScaleDividerDipToPhysicalPx(_splitController.DividerThicknessDip, dpi);
    }

    private LayoutDegradationResult ResolveSplitDegradation(NativeMethods.RECT content)
    {
        LiveComposite? presented = _splitController.PresentedComposite;
        if (presented == null)
        {
            return new LayoutDegradationResult(
                LayoutPresetKind.Single,
                EffectivePaneCount: 1,
                IsDegraded: false,
                LayoutGeometryEngine.Partition(content, LayoutPresetKind.Single));
        }

        if (presented.TemporarilyMaximizedMember != null)
        {
            return new LayoutDegradationResult(
                LayoutPresetKind.Single,
                EffectivePaneCount: 1,
                IsDegraded: false,
                LayoutGeometryEngine.Partition(content, LayoutPresetKind.Single));
        }

        int count = Math.Min(4, presented.Members.Count);
        Span<(int Width, int Height)> minima = stackalloc (int, int)[count];
        for (int i = 0; i < count; i++)
            minima[i] = (_constraintMinWidths[i], _constraintMinHeights[i]);

        int focusedSlotIndex = Math.Max(0, IndexOfReference(presented.Members, _splitController.Foreground));

        return LayoutGeometryEngine.ResolveWithDegradation(
            content,
            presented.Preset,
            minima,
            presented.PrimaryRatio,
            presented.SecondaryRatio,
            GetCurrentDividerPhysicalPx(),
            focusedSlotIndex);
    }

    private LayoutPartitionResult PartitionSplitContent(NativeMethods.RECT content)
        => ResolveSplitDegradation(content).Partition;

    private IReadOnlyList<CapturedWindow> GetOrderedPresentedSplitMembers()
    {
        IReadOnlyList<CapturedWindow> presented = _splitController.PresentedMembers;
        if (presented.Count <= 1)
            return presented;

        CapturedWindow? fg = _splitController.Foreground;
        var ordered = new List<CapturedWindow>(presented.Count);
        if (fg != null)
        {
            for (int i = 0; i < presented.Count; i++)
            {
                if (ReferenceEquals(presented[i], fg))
                {
                    ordered.Add(fg);
                    break;
                }
            }
        }

        for (int i = 0; i < presented.Count; i++)
        {
            if (!ordered.Contains(presented[i]))
                ordered.Add(presented[i]);
        }
        return ordered;
    }

    private static TabViewModel? ResolveCompositeSlot(SplitCompositeViewModel composite, string tag) => tag switch
    {
        "LEFT" => composite.Left,
        "RIGHT" => composite.Right,
        "SLOT2" => composite.Third,
        "SLOT3" => composite.Fourth,
        _ => null,
    };

    private void SyncViewModelComposites()
    {
        IReadOnlyList<LiveComposite> composites = _splitController.Composites;
        if (composites.Count == 0)
        {
            _viewModel.ClearSplitComposite();
            return;
        }

        var projected = new List<(Guid CompositeId, LayoutPresetKind Preset, IReadOnlyList<TabViewModel> Members)>(composites.Count);
        for (int i = 0; i < composites.Count; i++)
        {
            LiveComposite live = composites[i];
            var tabs = new List<TabViewModel>(live.Members.Count);
            bool allFound = true;
            for (int j = 0; j < live.Members.Count; j++)
            {
                TabViewModel? tab = FindTab(live.Members[j]);
                if (tab == null)
                {
                    allFound = false;
                    break;
                }
                tabs.Add(tab);
            }
            if (allFound && tabs.Count >= 2)
                projected.Add((live.CompositeId, live.Preset, tabs));
        }

        if (projected.Count == 0)
            _viewModel.ClearSplitComposite();
        else
            _viewModel.SetSplitComposites(projected);
    }

    internal static bool ShouldShowSplitDividerPopup(
        bool isSplitPresented,
        int dividerThicknessDip,
        int dividerWidthPx,
        int dividerHeightPx,
        bool isContainerVisible,
        bool isContainerMinimized,
        bool isChromeInteractionActive,
        bool isModalOpen,
        bool isForegroundWithinWorkspace)
    {
        return isSplitPresented
            && dividerThicknessDip > 0
            && dividerWidthPx > 0
            && dividerHeightPx > 0
            && isContainerVisible
            && !isContainerMinimized
            && !isChromeInteractionActive
            && !isModalOpen
            && isForegroundWithinWorkspace;
    }

    private IntPtr GetSplitDividerPopupHwnd()
    {
        if (SplitDividerPopup?.Child is not Visual child)
            return IntPtr.Zero;
        return PresentationSource.FromVisual(child) is HwndSource source ? source.Handle : IntPtr.Zero;
    }

    private bool IsSplitWorkspaceForeground()
    {
        if (_containerHwnd == IntPtr.Zero)
            return false;

        IntPtr foreground = NativeMethods.GetForegroundWindow();
        IReadOnlyList<CapturedWindow> presented = _splitController.PresentedMembers;
        int count = Math.Min(4, presented.Count);
        Span<IntPtr> guests = stackalloc IntPtr[count];
        for (int i = 0; i < count; i++)
            guests[i] = presented[i].Hwnd;

        return WindowShepherdService.IsForegroundWithinWorkspace(
            foreground,
            _containerHwnd,
            guests,
            ownedPopupHwnd: GetSplitDividerPopupHwnd());
    }

    private void SplitDividerPopup_Opened(object? sender, EventArgs e)
    {
        EnforceSplitDividerPopupNonTopmost();
    }

    /// <summary>
    /// WPF Popups default to WS_EX_TOPMOST and reassert HWND_TOPMOST whenever
    /// opened or repositioned. Strip WS_EX_TOPMOST and keep WS_EX_NOACTIVATE
    /// so the divider stays in the normal z-order band and can never float
    /// above unrelated desktop applications or steal activation.
    /// </summary>
    private void EnforceSplitDividerPopupNonTopmost()
    {
        IntPtr popupHwnd = GetSplitDividerPopupHwnd();
        if (popupHwnd == IntPtr.Zero || !NativeMethods.IsWindow(popupHwnd))
            return;

        nint exStyle = NativeMethods.GetWindowLongPtr(popupHwnd, NativeMethods.GWL_EXSTYLE);
        nint desiredStyle = (exStyle | (nint)NativeMethods.WS_EX_NOACTIVATE) & ~(nint)NativeMethods.WS_EX_TOPMOST;
        if (desiredStyle != exStyle)
            NativeMethods.SetWindowLongPtr(popupHwnd, NativeMethods.GWL_EXSTYLE, desiredStyle);

        NativeMethods.SetWindowPos(
            popupHwnd,
            NativeMethods.HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE
                | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOACTIVATE
                | NativeMethods.SWP_NOOWNERZORDER);
    }

    private void SyncSplitDividerPopup(LayoutPartitionResult partition)
    {
        int dividerWidthPx = partition.Dividers.Length > 0 ? partition.Dividers[0].Width : 0;
        int dividerHeightPx = partition.Dividers.Length > 0 ? partition.Dividers[0].Height : 0;

        if (!ShouldShowSplitDividerPopup(
                isSplitPresented: IsSplitPresented,
                dividerThicknessDip: _splitController.DividerThicknessDip,
                dividerWidthPx: dividerWidthPx,
                dividerHeightPx: dividerHeightPx,
                isContainerVisible: IsVisible,
                isContainerMinimized: WindowState == WindowState.Minimized,
                isChromeInteractionActive: IsContainerChromeInteractionActive(),
                isModalOpen: _modalElevation.IsModalOpen,
                isForegroundWithinWorkspace: IsSplitWorkspaceForeground()))
        {
            HideSplitDividerPopup();
            return;
        }

        NativeMethods.RECT divider = partition.Dividers[0];
        PresentationSource? source = PresentationSource.FromVisual(this);
        Matrix fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        Point topLeftDip = fromDevice.Transform(new Point(divider.left, divider.top));
        Point bottomRightDip = fromDevice.Transform(new Point(divider.right, divider.bottom));
        double widthDip = Math.Max(1.0, bottomRightDip.X - topLeftDip.X);
        double heightDip = Math.Max(1.0, bottomRightDip.Y - topLeftDip.Y);

        bool isHorizontalDivider = divider.Width != divider.Height
            ? divider.Width > divider.Height
            : LayoutGeometryEngine.IsFirstDividerHorizontal(_splitController.Preset);
        SplitDividerThumb.Cursor = isHorizontalDivider
            ? Cursors.SizeNS
            : Cursors.SizeWE;
        SplitDividerThumb.Width = widthDip;
        SplitDividerThumb.Height = heightDip;
        SplitDividerPopup.HorizontalOffset = topLeftDip.X;
        SplitDividerPopup.VerticalOffset = topLeftDip.Y;
        if (!SplitDividerPopup.IsOpen)
            SplitDividerPopup.IsOpen = true;
        EnforceSplitDividerPopupNonTopmost();
    }

    private void HideSplitDividerPopup()
    {
        if (SplitDividerPopup != null && SplitDividerPopup.IsOpen)
            SplitDividerPopup.IsOpen = false;
    }

    /// <summary>
    /// Reconciles SplitDividerPopup visibility against current system foreground
    /// (including transitions directly from a captured split guest to an
    /// unrelated desktop app where ContainerWindow does not receive WM_ACTIVATE).
    /// </summary>
    internal void SyncSplitDividerPopupForForeground()
    {
        if (!IsSplitPresented)
        {
            HideSplitDividerPopup();
            return;
        }

        if (!IsSplitWorkspaceForeground())
        {
            HideSplitDividerPopup();
            return;
        }

        if (_splitController.DividerThicknessDip > 0
            && SplitDividerPopup != null
            && !SplitDividerPopup.IsOpen)
        {
            RequestRelayout();
        }
    }

    private void SplitDividerThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!IsSplitPresented)
            return;
        if (!TryGetContentAreaScreenRect(out NativeMethods.RECT content) || content.Width <= 0 || content.Height <= 0)
            return;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursorPt))
            return;

        LayoutPresetKind preset = _splitController.Preset;
        (int firstMin, int secondMin) = GetFirstDividerAxisMinima(preset);
        double clampedRatio = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content,
            preset,
            cursorPt.x,
            cursorPt.y,
            firstMin,
            secondMin,
            GetCurrentDividerPhysicalPx());

        ApplySplitRatio(clampedRatio, persist: false);
    }

    private (int FirstMin, int SecondMin) GetFirstDividerAxisMinima(LayoutPresetKind preset) => preset switch
    {
        LayoutPresetKind.QuadGrid => (
            Math.Max(_constraintMinHeights[0], _constraintMinHeights[1]),
            Math.Max(_constraintMinHeights[2], _constraintMinHeights[3])),
        LayoutPresetKind.TripleMainTop => (
            _constraintMinHeights[0],
            Math.Max(_constraintMinHeights[1], _constraintMinHeights[2])),
        LayoutPresetKind.DualRows => (_constraintMinHeights[0], _constraintMinHeights[1]),
        LayoutPresetKind.TripleMainLeft => (
            _constraintMinWidths[0],
            Math.Max(_constraintMinWidths[1], _constraintMinWidths[2])),
        _ => (_constraintMinWidths[0], _constraintMinWidths[1]),
    };

    private void SplitDividerThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (IsSplitPresented)
            SyncPersistedLayoutState();
    }

    private void SplitDividerThumb_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsSplitPresented)
            return;
        ApplySplitRatio(LayoutGeometryEngine.DefaultRatio, persist: true);
        e.Handled = true;
    }

    internal bool NudgeSplitRatioFromHotkey(double delta)
    {
        if (!IsSplitPresented || _modalElevation.IsModalOpen || IsContainerChromeInteractionActive())
            return false;
        return NudgeSplitRatio(delta);
    }

    private bool NudgeSplitRatio(double delta)
    {
        if (!IsSplitPresented)
            return false;
        double currentRatio = _splitController.Preset == LayoutPresetKind.QuadGrid
            ? _splitController.SecondaryRatio
            : _splitController.PrimaryRatio;
        return ApplySplitRatio(currentRatio + delta, persist: true);
    }

    private bool ApplySplitRatio(double desiredRatio, bool persist)
    {
        if (!IsSplitPresented)
            return false;

        LayoutPresetKind preset = _splitController.Preset;
        double clamped = LayoutGeometryEngine.ClampRatio(desiredRatio);
        if (TryGetContentAreaScreenRect(out NativeMethods.RECT content) && content.Width > 0 && content.Height > 0)
        {
            bool isRows = LayoutGeometryEngine.IsFirstDividerHorizontal(preset);
            int axisLength = isRows ? content.Height : content.Width;
            (int firstMin, int secondMin) = GetFirstDividerAxisMinima(preset);
            clamped = LayoutGeometryEngine.ClampRatioForMinima(
                desiredRatio,
                axisLength,
                firstMin,
                secondMin,
                GetCurrentDividerPhysicalPx());
        }

        bool updated = preset == LayoutPresetKind.QuadGrid
            ? _splitController.SetSecondaryRatio(clamped)
            : _splitController.SetRatio(clamped);
        if (!updated)
            return false;

        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        if (persist)
            SyncPersistedLayoutState();
        RequestRelayout();
        return true;
    }

    private void SwapSplitPanes()
    {
        if (!IsSplitPresented || !_splitController.SwapPanes())
            return;

        (_constraintMinWidths[0], _constraintMinWidths[1]) = (_constraintMinWidths[1], _constraintMinWidths[0]);
        (_constraintMinHeights[0], _constraintMinHeights[1]) = (_constraintMinHeights[1], _constraintMinHeights[0]);
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        SyncViewModelComposites();

        SyncPersistedLayoutState();
        RequestRelayout(ensureFinalPass: true);
    }

    private void ToggleSplitOrientation()
    {
        if (!IsSplitPresented)
            return;

        LayoutPresetKind next = _splitController.Preset switch
        {
            LayoutPresetKind.DualColumns => LayoutPresetKind.DualRows,
            LayoutPresetKind.DualRows => LayoutPresetKind.DualColumns,
            LayoutPresetKind.TripleMainLeft => LayoutPresetKind.TripleMainTop,
            LayoutPresetKind.TripleMainTop => LayoutPresetKind.TripleColumns,
            LayoutPresetKind.TripleColumns => LayoutPresetKind.TripleMainLeft,
            _ => _splitController.Preset,
        };
        if (!_splitController.SetOrientation(next))
            return;

        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        SyncPersistedLayoutState();
        RequestRelayout(ensureFinalPass: true);
    }

    private void ApplySplitPreset(LayoutPresetKind preset)
    {
        int required = LayoutGeometryEngine.SlotCount(preset);
        if (required < 2)
            return;

        var chosen = new List<CapturedWindow>(required);
        LiveComposite? presented = _splitController.PresentedComposite;
        if (presented != null)
        {
            for (int i = 0; i < presented.Members.Count && chosen.Count < required; i++)
            {
                CapturedWindow m = presented.Members[i];
                if (_shepherd.IsCurrentCapturedWindow(m) && !chosen.Contains(m))
                    chosen.Add(m);
            }
        }
        else if (_viewModel.ActiveTab != null && _shepherd.IsCurrentCapturedWindow(_viewModel.ActiveTab.Model))
        {
            chosen.Add(_viewModel.ActiveTab.Model);
        }

        // Fill remaining slots from eligible tabs in deterministic tab-strip order.
        foreach (TabViewModel tab in _viewModel.Tabs)
        {
            if (chosen.Count >= required)
                break;
            if (!chosen.Contains(tab.Model) && _shepherd.IsCurrentCapturedWindow(tab.Model))
                chosen.Add(tab.Model);
        }

        if (chosen.Count < required)
            return;

        // Hide currently visible single guest if it is not part of the new composite.
        CapturedWindow? priorVisible = ShepherdActiveWindow;
        if (!IsSplitPresented && priorVisible != null && !chosen.Contains(priorVisible)
            && _viewModel.Tabs.Any(t => ReferenceEquals(t.Model, priorVisible)))
        {
            WindowHideOutcome hideOutcome = _shepherd.Hide(priorVisible);
            LogHidePending(priorVisible, hideOutcome);
            if (hideOutcome == WindowHideOutcome.RecoveryPending)
                return;
        }

        SplitTransitionResult result = _splitController.DefineComposite(
            preset,
            chosen,
            focusedMember: _splitController.Foreground ?? chosen[0],
            preserveDisjointComposites: _splitController.Composites.Count > 1);
        if (!result.Committed)
        {
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
            return;
        }

        InvalidateSplitPresentationSettle();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        TabViewModel? focusedTab = FindTab(_splitController.Foreground ?? chosen[0]);
        if (focusedTab != null)
            _viewModel.SetActiveTab(focusedTab);

        SyncViewModelComposites();
        SyncPersistedLayoutState();
        LayoutSplitPanes(forceZOrder: true);
    }

    internal void TrySplitPair(CapturedWindow source, CapturedWindow target)
        => CreateDisjointSplitPair(source, target);

    private void CreateDisjointSplitPair(CapturedWindow source, CapturedWindow target)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
            return;
        if (!_shepherd.IsCurrentCapturedWindow(source) || !_shepherd.IsCurrentCapturedWindow(target))
            return;

        CapturedWindow? priorVisible = ShepherdActiveWindow;
        if (!IsSplitPresented && priorVisible != null
            && !ReferenceEquals(priorVisible, source) && !ReferenceEquals(priorVisible, target)
            && _viewModel.Tabs.Any(t => ReferenceEquals(t.Model, priorVisible)))
        {
            WindowHideOutcome hideOutcome = _shepherd.Hide(priorVisible);
            LogHidePending(priorVisible, hideOutcome);
            if (hideOutcome == WindowHideOutcome.RecoveryPending)
                return;
        }

        LayoutPresetKind dualPreset = _splitController.Preset == LayoutPresetKind.DualRows
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns;
        SplitTransitionResult result = _splitController.DefineComposite(
            dualPreset,
            new[] { source, target },
            focusedMember: source,
            preserveDisjointComposites: true);
        if (!result.Committed)
        {
            if (IsSplitPresented)
                LayoutSplitPanes();
            else
                LayoutShepherdActiveWindow();
            return;
        }

        InvalidateSplitPresentationSettle();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();

        TabViewModel? focusTab = FindTab(source);
        if (focusTab != null)
            _viewModel.SetActiveTab(focusTab);

        SyncViewModelComposites();
        SyncPersistedLayoutState();
        LayoutSplitPanes(forceZOrder: true);
    }

    private void ToggleTemporaryPaneMaximize(CapturedWindow? target)
    {
        if (!IsSplitPresented)
            return;

        CapturedWindow? resolved = target ?? _splitController.Foreground ?? _splitController.Left;
        if (resolved == null)
            return;

        if (!_splitController.ToggleTemporaryMaximize(resolved))
            return;

        if (_splitController.IsTemporarilyMaximized)
            HideSplitDividerPopup();

        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        TabViewModel? tab = FindTab(resolved);
        if (tab != null)
            _viewModel.SetActiveTab(tab);
        LayoutSplitPanes(forceZOrder: true);
        _shepherd.SetForeground(resolved);
    }

    private void ToggleSplitDividerMode()
    {
        if (!IsSplitPresented)
            return;

        int nextDip = _splitController.DividerThicknessDip > 0 ? 0 : 4;
        if (!_splitController.SetDividerThicknessDip(nextDip))
            return;

        if (nextDip == 0)
            HideSplitDividerPopup();

        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        SyncPersistedLayoutState();
        RequestRelayout(ensureFinalPass: true);
    }

    internal static PersistedLayoutState BuildPersistedLayoutState(SplitPresentationController controller)
    {
        IReadOnlyList<LiveComposite> composites = controller.Composites;
        var entries = new List<(Guid CompositeId, LayoutPresetKind Preset, double PrimaryRatio, double SecondaryRatio, int DividerThicknessDip, IReadOnlyList<Guid> MemberTabIds)>(composites.Count);
        for (int i = 0; i < composites.Count; i++)
        {
            LiveComposite c = composites[i];
            var memberIds = new List<Guid>(c.Members.Count);
            for (int j = 0; j < c.Members.Count; j++)
                memberIds.Add(c.Members[j].TabId);
            entries.Add((c.CompositeId, c.Preset, c.PrimaryRatio, c.SecondaryRatio, c.DividerThicknessDip, memberIds));
        }

        return LayoutPersistenceMapper.ToPersistedLayout(
            entries,
            controller.Preset,
            controller.PrimaryRatio,
            controller.SecondaryRatio,
            controller.DividerThicknessDip);
    }

    private void SyncPersistedLayoutState()
    {
        if (_settings != null && !_settings.Current.Layout.PersistSplitLayouts)
            return;

        Group.PersistedLayout = BuildPersistedLayoutState(_splitController);
        _manager.SaveState();
    }
}
