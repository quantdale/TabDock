using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Pure decision authority for the container's Ctrl+Tab / Ctrl+Shift+Tab tab
/// navigation. Extracted from <c>ContainerWindow_PreviewKeyDown</c> so the
/// actual navigation decision is deterministically testable without a WPF
/// fixture.
/// </summary>
/// <remarks>
/// The decision NEVER produces a presentation-space index: it returns the
/// authoritative target <see cref="CapturedWindow"/> itself, which the view
/// resolves back to its tab and applies through the canonical activation
/// paths (<c>SetActiveTab</c> / <see cref="SplitPresentationController"/>
/// member focus). This structurally forecloses reintroducing a raw Tabs-space
/// index write against the DisplayTabs-bound ListBox — the split composite
/// makes those two index spaces diverge for as long as it exists (see
/// GroupViewModelDisplayTabsTests), so any decision expressed as an index is
/// wrong by construction.
///
/// The rules reproduce the pre-extraction handler exactly:
/// - fewer than two tabs → NotNavigable;
/// - presented pair → cycle between the two members only (the partner of the
///   focused member; when no member is focused this anchors on LEFT);
/// - otherwise (no pair or dormant) → ordinary cycling over the full Tabs
///   order with wraparound at both ends, anchoring at the first tab when no
///   active tab exists.
/// Dormant-member selection intentionally flows through ActivateTab: resuming
/// the pair is owned by the active-tab change path (SyncShepherdActiveWindow),
/// not by keyboard navigation.
/// </remarks>
public static class TabNavigationPolicy
{
    public enum NavigationKind
    {
        /// <summary>Fewer than two tabs — the view must not handle the key.</summary>
        NotNavigable,

        /// <summary>Focus the partner member of the presented split pair.</summary>
        FocusSplitMember,

        /// <summary>Make the target tab the ordinary active tab.</summary>
        ActivateTab,
    }

    public readonly record struct Decision(NavigationKind Kind, CapturedWindow? Target);

    public static Decision ResolveCtrlTab(
        IReadOnlyList<CapturedWindow> tabsInOrder,
        CapturedWindow? activeTab,
        bool backward,
        bool splitPresented,
        CapturedWindow? splitLeft,
        CapturedWindow? splitRight,
        CapturedWindow? splitForeground)
    {
        if (splitPresented && splitLeft != null && splitRight != null)
        {
            return ResolveCtrlTab(
                tabsInOrder,
                activeTab,
                backward,
                compositePresented: true,
                presentedCompositeMembers: new[] { splitLeft, splitRight },
                compositeForeground: splitForeground);
        }

        int count = tabsInOrder.Count;
        if (count <= 1)
            return new Decision(NavigationKind.NotNavigable, null);

        if (splitPresented)
        {
            // Fallback when a caller passes splitPresented=true with a null slot.
            CapturedWindow? other = ReferenceEquals(splitForeground, splitLeft)
                ? splitRight
                : splitLeft;
            return new Decision(NavigationKind.FocusSplitMember, other);
        }

        return ResolveOrdinaryTabNavigation(tabsInOrder, activeTab, backward);
    }

    /// <summary>
    /// Generalized N-pane (2..4) composite Ctrl+Tab / Ctrl+Shift+Tab decision.
    /// When a composite is presented with 2..4 visible panes, cycles forward
    /// (<paramref name="backward"/> = false) or backward
    /// (<paramref name="backward"/> = true) in deterministic slot order without
    /// hiding any sibling pane. When no composite is presented (or when a
    /// composite is temporarily maximized to a single pane), falls back to
    /// ordinary tab-strip cycling over <paramref name="tabsInOrder"/>.
    /// </summary>
    public static Decision ResolveCtrlTab(
        IReadOnlyList<CapturedWindow> tabsInOrder,
        CapturedWindow? activeTab,
        bool backward,
        bool compositePresented,
        IReadOnlyList<CapturedWindow>? presentedCompositeMembers,
        CapturedWindow? compositeForeground)
    {
        int count = tabsInOrder.Count;
        if (count <= 1)
            return new Decision(NavigationKind.NotNavigable, null);

        if (compositePresented && presentedCompositeMembers != null && presentedCompositeMembers.Count >= 2)
        {
            int memberCount = presentedCompositeMembers.Count;
            int current = compositeForeground != null
                ? IndexOf(presentedCompositeMembers, compositeForeground)
                : -1;
            if (current < 0)
            {
                // Anchor on slot 0 (LEFT/TOP) when no member holds focus.
                return new Decision(NavigationKind.FocusSplitMember, presentedCompositeMembers[0]);
            }

            int next = backward
                ? (current - 1 + memberCount) % memberCount
                : (current + 1) % memberCount;
            return new Decision(NavigationKind.FocusSplitMember, presentedCompositeMembers[next]);
        }

        return ResolveOrdinaryTabNavigation(tabsInOrder, activeTab, backward);
    }

    private static Decision ResolveOrdinaryTabNavigation(
        IReadOnlyList<CapturedWindow> tabsInOrder,
        CapturedWindow? activeTab,
        bool backward)
    {
        int count = tabsInOrder.Count;
        int current = activeTab != null ? IndexOf(tabsInOrder, activeTab) : 0;
        if (current < 0)
            current = 0;

        int next = backward
            ? (current - 1 + count) % count
            : (current + 1) % count;

        return new Decision(NavigationKind.ActivateTab, tabsInOrder[next]);
    }

    private static int IndexOf(IReadOnlyList<CapturedWindow> list, CapturedWindow item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
                return i;
        }
        return -1;
    }
}
