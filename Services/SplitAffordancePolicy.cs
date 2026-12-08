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
}

/// <summary>
/// A presentation-only split command. It carries captured-window references,
/// never tab-strip indexes, so a menu cannot confuse Tabs with DisplayTabs.
/// </summary>
public readonly record struct SplitAffordanceAction(
    SplitAffordanceActionKind Kind,
    CapturedWindow? Source,
    CapturedWindow? Target,
    double? Ratio = null);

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
