using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>Commands exposed by the persistent split affordance.</summary>
public enum SplitAffordanceActionKind
{
    CreatePair,
    FocusLeft,
    FocusRight,
    ResumeLeft,
    ResumeRight,
    EndRelationship,
    SwapPanes,
    ToggleOrientation,
    SetRatioPreset,
    ToggleDividerMode,
    FocusSlot,
    ResumeComposite,
    EndComposite,
    ApplyPreset,
    ToggleMaximizePane,
    CreateDisjointPair,
}

/// <summary>
/// A presentation-only split command. It carries captured-window references,
/// never tab-strip indexes, so a menu cannot confuse Tabs with DisplayTabs.
/// </summary>
public readonly record struct SplitAffordanceAction(
    SplitAffordanceActionKind Kind,
    CapturedWindow? Source,
    CapturedWindow? Target,
    double? Ratio = null,
    LayoutPresetKind? Preset = null,
    Guid? CompositeId = null,
    int SlotIndex = -1);

/// <summary>Read-only menu projection for the always-visible split control.</summary>
public readonly record struct SplitAffordanceMenuState(
    bool IsEnabled,
    string ToolTip,
    IReadOnlyList<SplitAffordanceAction> Actions);

/// <summary>
/// Pure projection and stale-action gate for the split affordance. It owns no
/// relationship state and performs no mutation; SplitPresentationController,
/// SplitPresentationPolicy, and ContainerWindow's existing canonical mutation
/// paths remain the only split authorities.
/// </summary>
public static class SplitAffordancePolicy
{
    public static SplitAffordanceMenuState Build(
        IReadOnlyList<CapturedWindow> tabs,
        CapturedWindow? active,
        CapturedWindow? left,
        CapturedWindow? right,
        bool presented,
        Func<CapturedWindow, bool>? isEligible = null)
    {
        isEligible ??= static _ => true;

        if (tabs.Count < 2)
        {
            return new SplitAffordanceMenuState(
                IsEnabled: false,
                ToolTip: "Split requires another captured tab",
                Actions: Array.Empty<SplitAffordanceAction>());
        }

        bool relationshipDefined = left != null && right != null;
        if (relationshipDefined)
        {
            if (!ContainsEligible(tabs, left!, isEligible)
                || !ContainsEligible(tabs, right!, isEligible)
                || ReferenceEquals(left, right))
            {
                return new SplitAffordanceMenuState(
                    IsEnabled: false,
                    ToolTip: "Split state is no longer current",
                    Actions: Array.Empty<SplitAffordanceAction>());
            }

            var actions = new List<SplitAffordanceAction>
            {
                new(
                    presented ? SplitAffordanceActionKind.FocusLeft : SplitAffordanceActionKind.ResumeLeft,
                    Source: null,
                    Target: left),
                new(
                    presented ? SplitAffordanceActionKind.FocusRight : SplitAffordanceActionKind.ResumeRight,
                    Source: null,
                    Target: right),
                new(SplitAffordanceActionKind.EndRelationship, Source: null, Target: null),
            };
            return new SplitAffordanceMenuState(true, "Open split actions", actions);
        }

        CapturedWindow? source = ContainsEligible(tabs, active, isEligible)
            ? active
            : FirstEligible(tabs, isEligible);
        if (source == null)
        {
            return new SplitAffordanceMenuState(
                IsEnabled: false,
                ToolTip: "No current tab is available for splitting",
                Actions: Array.Empty<SplitAffordanceAction>());
        }

        var partnerActions = new List<SplitAffordanceAction>();
        foreach (CapturedWindow candidate in tabs)
        {
            if (!ReferenceEquals(candidate, source) && isEligible(candidate))
                partnerActions.Add(new(SplitAffordanceActionKind.CreatePair, source, candidate));
        }

        return partnerActions.Count == 0
            ? new SplitAffordanceMenuState(
                IsEnabled: false,
                ToolTip: "No eligible partner tab is available",
                Actions: partnerActions)
            : new SplitAffordanceMenuState(true, "Choose a tab to split with", partnerActions);
    }

    /// <summary>
    /// Enhanced dual-pane projection exposing member-titled focus/resume
    /// actions, Swap panes, orientation toggle, ratio presets (50/50, 60/40,
    /// 70/30), divider gutter/flush toggle, and End split.
    /// </summary>
    public static SplitAffordanceMenuState Build(
        IReadOnlyList<CapturedWindow> tabs,
        CapturedWindow? active,
        CapturedWindow? left,
        CapturedWindow? right,
        bool presented,
        LayoutPresetKind preset,
        double ratio,
        int dividerThicknessDip,
        Func<CapturedWindow, bool>? isEligible = null)
    {
        _ = preset;
        _ = ratio;
        _ = dividerThicknessDip;

        SplitAffordanceMenuState baseline = Build(tabs, active, left, right, presented, isEligible);
        if (!baseline.IsEnabled || left == null || right == null || !presented)
            return baseline;

        var actions = new List<SplitAffordanceAction>
        {
            new(SplitAffordanceActionKind.FocusLeft, Source: null, Target: left),
            new(SplitAffordanceActionKind.FocusRight, Source: null, Target: right),
            new(SplitAffordanceActionKind.SwapPanes, Source: left, Target: right),
            new(SplitAffordanceActionKind.ToggleOrientation, Source: left, Target: right),
            new(SplitAffordanceActionKind.SetRatioPreset, Source: left, Target: right, Ratio: 0.5),
            new(SplitAffordanceActionKind.SetRatioPreset, Source: left, Target: right, Ratio: 0.6),
            new(SplitAffordanceActionKind.SetRatioPreset, Source: left, Target: right, Ratio: 0.7),
            new(SplitAffordanceActionKind.ToggleDividerMode, Source: left, Target: right),
            new(SplitAffordanceActionKind.EndRelationship, Source: null, Target: null),
        };
        return new SplitAffordanceMenuState(true, "Open split actions", actions);
    }

    /// <summary>
    /// Full progressive layout projection for 2..4-pane presets, temporary pane
    /// maximize/restore, and multiple disjoint persistent composites.
    /// </summary>
    public static SplitAffordanceMenuState Build(
        IReadOnlyList<CapturedWindow> tabs,
        CapturedWindow? active,
        SplitPresentationController controller,
        Func<CapturedWindow, bool>? isEligible = null)
    {
        isEligible ??= static _ => true;
        if (controller == null)
            return new SplitAffordanceMenuState(false, "Split unavailable", Array.Empty<SplitAffordanceAction>());

        if (tabs.Count < 2)
        {
            return new SplitAffordanceMenuState(
                IsEnabled: false,
                ToolTip: "Split requires another captured tab",
                Actions: Array.Empty<SplitAffordanceAction>());
        }

        var eligibleTabs = new List<CapturedWindow>(tabs.Count);
        foreach (CapturedWindow t in tabs)
        {
            if (isEligible(t))
                eligibleTabs.Add(t);
        }

        if (eligibleTabs.Count < 2)
        {
            return new SplitAffordanceMenuState(
                IsEnabled: false,
                ToolTip: "No eligible partner tab is available",
                Actions: Array.Empty<SplitAffordanceAction>());
        }

        var actions = new List<SplitAffordanceAction>();
        LiveComposite? presented = controller.PresentedComposite;

        if (presented != null)
        {
            if (!AreAllMembersEligible(presented, tabs, isEligible))
            {
                return new SplitAffordanceMenuState(
                    IsEnabled: false,
                    ToolTip: "Split state is no longer current",
                    Actions: Array.Empty<SplitAffordanceAction>());
            }

            // Focus actions for every slot in the presented composite (2..4).
            actions.Add(new(SplitAffordanceActionKind.FocusLeft, null, presented.Members[0], CompositeId: presented.CompositeId, SlotIndex: 0));
            actions.Add(new(SplitAffordanceActionKind.FocusRight, null, presented.Members[1], CompositeId: presented.CompositeId, SlotIndex: 1));
            for (int i = 2; i < presented.Members.Count; i++)
                actions.Add(new(SplitAffordanceActionKind.FocusSlot, null, presented.Members[i], CompositeId: presented.CompositeId, SlotIndex: i));

            // Temporary pane maximize / restore.
            CapturedWindow maxTarget = presented.TemporarilyMaximizedMember
                ?? (controller.Foreground != null && presented.Contains(controller.Foreground) ? controller.Foreground : presented.Left);
            actions.Add(new(SplitAffordanceActionKind.ToggleMaximizePane, null, maxTarget, CompositeId: presented.CompositeId));

            // Layout geometry controls.
            actions.Add(new(SplitAffordanceActionKind.SwapPanes, presented.Left, presented.Right, CompositeId: presented.CompositeId));
            actions.Add(new(SplitAffordanceActionKind.ToggleOrientation, presented.Left, presented.Right, CompositeId: presented.CompositeId));
            actions.Add(new(SplitAffordanceActionKind.SetRatioPreset, presented.Left, presented.Right, Ratio: 0.5, CompositeId: presented.CompositeId));
            actions.Add(new(SplitAffordanceActionKind.SetRatioPreset, presented.Left, presented.Right, Ratio: 0.6, CompositeId: presented.CompositeId));
            actions.Add(new(SplitAffordanceActionKind.SetRatioPreset, presented.Left, presented.Right, Ratio: 0.7, CompositeId: presented.CompositeId));

            // Bounded 3/4-pane presets when sufficient eligible tabs exist.
            AddMultiPanePresetActions(actions, eligibleTabs.Count, presented.Preset);

            actions.Add(new(SplitAffordanceActionKind.ToggleDividerMode, presented.Left, presented.Right, CompositeId: presented.CompositeId));

            // Dormant sibling composites in the same workspace.
            AddDormantCompositeActions(actions, controller, tabs, isEligible, excludeCompositeId: presented.CompositeId);

            // Option to create an additional disjoint composite from ungrouped tabs.
            AddDisjointCreationActions(actions, eligibleTabs, active, controller);

            actions.Add(new(SplitAffordanceActionKind.EndRelationship, null, null, CompositeId: presented.CompositeId));
            return new SplitAffordanceMenuState(true, "Open split actions", actions);
        }

        if (controller.Composites.Count > 0)
        {
            // Dormant composites exist while an ordinary tab is active.
            LiveComposite primary = controller.Composites[controller.Composites.Count - 1];
            if (AreAllMembersEligible(primary, tabs, isEligible))
            {
                actions.Add(new(SplitAffordanceActionKind.ResumeLeft, null, primary.Left, CompositeId: primary.CompositeId, SlotIndex: 0));
                actions.Add(new(SplitAffordanceActionKind.ResumeRight, null, primary.Right, CompositeId: primary.CompositeId, SlotIndex: 1));
            }

            AddDormantCompositeActions(actions, controller, tabs, isEligible, excludeCompositeId: primary.CompositeId);
            AddDisjointCreationActions(actions, eligibleTabs, active, controller);

            if (AreAllMembersEligible(primary, tabs, isEligible))
                actions.Add(new(SplitAffordanceActionKind.EndRelationship, null, null, CompositeId: primary.CompositeId));

            return actions.Count == 0
                ? new SplitAffordanceMenuState(false, "Split state is no longer current", actions)
                : new SplitAffordanceMenuState(true, "Open split actions", actions);
        }

        // No composite defined yet: partner pair creation + bounded 3/4-pane presets.
        CapturedWindow source = ContainsEligible(tabs, active, isEligible)
            ? active!
            : eligibleTabs[0];
        foreach (CapturedWindow candidate in eligibleTabs)
        {
            if (!ReferenceEquals(candidate, source))
                actions.Add(new(SplitAffordanceActionKind.CreatePair, source, candidate));
        }

        AddMultiPanePresetActions(actions, eligibleTabs.Count, currentPreset: null);
        return new SplitAffordanceMenuState(true, "Choose a tab to split with", actions);
    }

    public static bool IsActionCurrent(
        SplitAffordanceAction action,
        IReadOnlyList<CapturedWindow> tabs,
        SplitPresentationController controller,
        Func<CapturedWindow, bool>? isEligible = null)
    {
        isEligible ??= static _ => true;
        if (controller == null)
            return false;

        LiveComposite? presented = controller.PresentedComposite;
        LiveComposite? targetComposite = action.CompositeId.HasValue
            ? controller.FindCompositeById(action.CompositeId.Value)
            : (presented ?? (controller.Composites.Count > 0 ? controller.Composites[controller.Composites.Count - 1] : null));

        return action.Kind switch
        {
            SplitAffordanceActionKind.CreatePair
                => controller.Composites.Count == 0
                    && action.Source != null
                    && action.Target != null
                    && !ReferenceEquals(action.Source, action.Target)
                    && ContainsEligible(tabs, action.Source, isEligible)
                    && ContainsEligible(tabs, action.Target, isEligible),
            SplitAffordanceActionKind.CreateDisjointPair
                => action.Source != null
                    && action.Target != null
                    && !ReferenceEquals(action.Source, action.Target)
                    && ContainsEligible(tabs, action.Source, isEligible)
                    && ContainsEligible(tabs, action.Target, isEligible)
                    && controller.FindCompositeForMember(action.Source) == null
                    && controller.FindCompositeForMember(action.Target) == null,
            SplitAffordanceActionKind.FocusLeft
                => presented != null
                    && action.Target != null
                    && ReferenceEquals(action.Target, presented.Left)
                    && AreAllMembersEligible(presented, tabs, isEligible),
            SplitAffordanceActionKind.FocusRight
                => presented != null
                    && action.Target != null
                    && ReferenceEquals(action.Target, presented.Right)
                    && AreAllMembersEligible(presented, tabs, isEligible),
            SplitAffordanceActionKind.FocusSlot
                => presented != null
                    && action.Target != null
                    && presented.Contains(action.Target)
                    && AreAllMembersEligible(presented, tabs, isEligible),
            SplitAffordanceActionKind.ResumeLeft
                => presented == null
                    && targetComposite != null
                    && action.Target != null
                    && ReferenceEquals(action.Target, targetComposite.Left)
                    && AreAllMembersEligible(targetComposite, tabs, isEligible),
            SplitAffordanceActionKind.ResumeRight
                => presented == null
                    && targetComposite != null
                    && action.Target != null
                    && ReferenceEquals(action.Target, targetComposite.Right)
                    && AreAllMembersEligible(targetComposite, tabs, isEligible),
            SplitAffordanceActionKind.ResumeComposite
                => targetComposite != null
                    && !ReferenceEquals(presented, targetComposite)
                    && action.Target != null
                    && targetComposite.Contains(action.Target)
                    && AreAllMembersEligible(targetComposite, tabs, isEligible),
            SplitAffordanceActionKind.SwapPanes
            or SplitAffordanceActionKind.ToggleOrientation
            or SplitAffordanceActionKind.SetRatioPreset
            or SplitAffordanceActionKind.ToggleDividerMode
                => presented != null
                    && AreAllMembersEligible(presented, tabs, isEligible),
            SplitAffordanceActionKind.ToggleMaximizePane
                => presented != null
                    && action.Target != null
                    && presented.Contains(action.Target)
                    && AreAllMembersEligible(presented, tabs, isEligible),
            SplitAffordanceActionKind.ApplyPreset
                => action.Preset.HasValue
                    && LayoutGeometryEngine.SlotCount(action.Preset.Value) >= 2
                    && CountEligible(tabs, isEligible) >= LayoutGeometryEngine.SlotCount(action.Preset.Value),
            SplitAffordanceActionKind.EndRelationship
            or SplitAffordanceActionKind.EndComposite
                => targetComposite != null
                    && AreAllMembersEligible(targetComposite, tabs, isEligible),
            _ => false,
        };
    }

    private static void AddMultiPanePresetActions(
        List<SplitAffordanceAction> actions,
        int eligibleCount,
        LayoutPresetKind? currentPreset)
    {
        if (eligibleCount >= 3)
        {
            if (currentPreset != LayoutPresetKind.TripleMainLeft)
                actions.Add(new(SplitAffordanceActionKind.ApplyPreset, null, null, Preset: LayoutPresetKind.TripleMainLeft));
            if (currentPreset != LayoutPresetKind.TripleMainTop)
                actions.Add(new(SplitAffordanceActionKind.ApplyPreset, null, null, Preset: LayoutPresetKind.TripleMainTop));
            if (currentPreset != LayoutPresetKind.TripleColumns)
                actions.Add(new(SplitAffordanceActionKind.ApplyPreset, null, null, Preset: LayoutPresetKind.TripleColumns));
        }

        if (eligibleCount >= 4 && currentPreset != LayoutPresetKind.QuadGrid)
            actions.Add(new(SplitAffordanceActionKind.ApplyPreset, null, null, Preset: LayoutPresetKind.QuadGrid));
    }

    private static void AddDormantCompositeActions(
        List<SplitAffordanceAction> actions,
        SplitPresentationController controller,
        IReadOnlyList<CapturedWindow> tabs,
        Func<CapturedWindow, bool> isEligible,
        Guid excludeCompositeId)
    {
        for (int i = 0; i < controller.Composites.Count; i++)
        {
            LiveComposite composite = controller.Composites[i];
            if (composite.CompositeId == excludeCompositeId || !AreAllMembersEligible(composite, tabs, isEligible))
                continue;
            actions.Add(new(SplitAffordanceActionKind.ResumeComposite, null, composite.Left, CompositeId: composite.CompositeId));
            actions.Add(new(SplitAffordanceActionKind.EndComposite, null, composite.Left, CompositeId: composite.CompositeId));
        }
    }

    private static void AddDisjointCreationActions(
        List<SplitAffordanceAction> actions,
        List<CapturedWindow> eligibleTabs,
        CapturedWindow? active,
        SplitPresentationController controller)
    {
        var ungrouped = new List<CapturedWindow>();
        for (int i = 0; i < eligibleTabs.Count; i++)
        {
            if (controller.FindCompositeForMember(eligibleTabs[i]) == null)
                ungrouped.Add(eligibleTabs[i]);
        }

        if (ungrouped.Count < 2)
            return;

        CapturedWindow source = active != null && ungrouped.Contains(active)
            ? active
            : ungrouped[0];
        for (int i = 0; i < ungrouped.Count; i++)
        {
            if (!ReferenceEquals(ungrouped[i], source))
                actions.Add(new(SplitAffordanceActionKind.CreateDisjointPair, source, ungrouped[i]));
        }
    }

    private static bool AreAllMembersEligible(
        LiveComposite composite,
        IReadOnlyList<CapturedWindow> tabs,
        Func<CapturedWindow, bool> isEligible)
    {
        if (composite.Members.Count < 2)
            return false;
        for (int i = 0; i < composite.Members.Count; i++)
        {
            if (!ContainsEligible(tabs, composite.Members[i], isEligible))
                return false;
        }
        return true;
    }

    private static int CountEligible(IReadOnlyList<CapturedWindow> tabs, Func<CapturedWindow, bool> isEligible)
    {
        int count = 0;
        for (int i = 0; i < tabs.Count; i++)
        {
            if (isEligible(tabs[i]))
                count++;
        }
        return count;
    }

    public static bool IsActionCurrent(
        SplitAffordanceAction action,
        IReadOnlyList<CapturedWindow> tabs,
        CapturedWindow? left,
        CapturedWindow? right,
        bool presented,
        Func<CapturedWindow, bool>? isEligible = null)
    {
        isEligible ??= static _ => true;

        return action.Kind switch
        {
            SplitAffordanceActionKind.CreatePair
                => left == null && right == null
                    && action.Source != null
                    && action.Target != null
                    && !ReferenceEquals(action.Source, action.Target)
                    && ContainsEligible(tabs, action.Source, isEligible)
                    && ContainsEligible(tabs, action.Target, isEligible),
            SplitAffordanceActionKind.FocusLeft
                => presented && IsCurrentMember(action.Target, left, right, tabs, isEligible),
            SplitAffordanceActionKind.FocusRight
                => presented && IsCurrentMember(action.Target, right, left, tabs, isEligible),
            SplitAffordanceActionKind.ResumeLeft
                => !presented && IsCurrentMember(action.Target, left, right, tabs, isEligible),
            SplitAffordanceActionKind.ResumeRight
                => !presented && IsCurrentMember(action.Target, right, left, tabs, isEligible),
            SplitAffordanceActionKind.SwapPanes
            or SplitAffordanceActionKind.ToggleOrientation
            or SplitAffordanceActionKind.SetRatioPreset
            or SplitAffordanceActionKind.ToggleDividerMode
                => presented
                    && left != null && right != null
                    && !ReferenceEquals(left, right)
                    && ContainsEligible(tabs, left, isEligible)
                    && ContainsEligible(tabs, right, isEligible),
            SplitAffordanceActionKind.EndRelationship
                => left != null && right != null
                    && !ReferenceEquals(left, right)
                    && ContainsEligible(tabs, left, isEligible)
                    && ContainsEligible(tabs, right, isEligible),
            _ => false,
        };
    }

    private static CapturedWindow? FirstEligible(
        IReadOnlyList<CapturedWindow> tabs,
        Func<CapturedWindow, bool> isEligible)
    {
        foreach (CapturedWindow tab in tabs)
        {
            if (isEligible(tab))
                return tab;
        }

        return null;
    }

    private static bool ContainsEligible(
        IReadOnlyList<CapturedWindow> tabs,
        CapturedWindow? target,
        Func<CapturedWindow, bool> isEligible)
    {
        if (target == null || !isEligible(target))
            return false;

        foreach (CapturedWindow tab in tabs)
        {
            if (ReferenceEquals(tab, target))
                return true;
        }

        return false;
    }

    private static bool IsCurrentMember(
        CapturedWindow? target,
        CapturedWindow? expected,
        CapturedWindow? other,
        IReadOnlyList<CapturedWindow> tabs,
        Func<CapturedWindow, bool> isEligible)
        => target != null
            && expected != null
            && !ReferenceEquals(expected, other)
            && ReferenceEquals(target, expected)
            && ContainsEligible(tabs, target, isEligible)
            && ContainsEligible(tabs, other, isEligible);
}
