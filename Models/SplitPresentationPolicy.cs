using System;
using System.Collections.Generic;

namespace TabDock.Models;

/// <summary>
/// The presentation mode of a split relationship. A relationship can remain
/// defined while its two members are not the visible set.
/// </summary>
public enum SplitPresentationMode
{
    None,
    Pair,
    SingleGuest,
}

/// <summary>Outcome of the guarded native work for a presentation transition.</summary>
public enum SplitNativeTransitionOutcome
{
    Succeeded,
    RecoveryPending,
    IdentityMismatch,
    ShowFailed,
}

/// <summary>
/// Small, native-free state contract for the split relationship. The strings
/// stand for stable captured-member identities; production callers use HWND/
/// CapturedWindow references around this policy, while deterministic tests can
/// exercise the state machine without creating windows or sending input.
/// </summary>
public readonly record struct SplitPresentationState(
    string? Left,
    string? Right,
    bool PairPresented,
    string? ActiveGuest,
    long Generation,
    LayoutPresetKind Preset = LayoutPresetKind.DualColumns,
    double PrimaryRatio = 0.5,
    int DividerThicknessDip = 4)
{
    public bool RelationshipDefined => Left is not null && Right is not null;

    public SplitPresentationMode Mode => !RelationshipDefined
        ? SplitPresentationMode.None
        : PairPresented
            ? SplitPresentationMode.Pair
            : SplitPresentationMode.SingleGuest;

    public bool IsMember(string? identity)
        => identity is not null && (string.Equals(identity, Left, StringComparison.Ordinal)
            || string.Equals(identity, Right, StringComparison.Ordinal));
}

/// <summary>
/// Pure transition policy shared by the application and its deterministic
/// qualification contract. It only decides logical authority; callers remain
/// responsible for journal-safe native execution and must apply the desired
/// state only after that execution succeeds.
/// </summary>
public static class SplitPresentationPolicy
{
    public static SplitPresentationState NoPair(string? activeGuest = null, long generation = 0)
        => new(null, null, false, activeGuest, generation);

    public static SplitPresentationState DefinePair(
        string left,
        string right,
        string? focusedMember = null,
        long generation = 0)
    {
        if (string.IsNullOrWhiteSpace(left))
            throw new ArgumentException("A split pair needs a left member.", nameof(left));
        if (string.IsNullOrWhiteSpace(right))
            throw new ArgumentException("A split pair needs a right member.", nameof(right));
        if (string.Equals(left, right, StringComparison.Ordinal))
            throw new ArgumentException("A split pair needs two distinct members.");

        string focus = string.Equals(focusedMember, right, StringComparison.Ordinal) ? right : left;
        return new SplitPresentationState(left, right, true, focus, generation + 1);
    }

    public static SplitPresentationState SelectNonMember(
        SplitPresentationState current,
        string guest)
    {
        if (string.IsNullOrWhiteSpace(guest) || !current.RelationshipDefined || current.IsMember(guest))
            return current;
        return current with { PairPresented = false, ActiveGuest = guest, Generation = current.Generation + 1 };
    }

    /// <summary>
    /// Presents <paramref name="guest"/> as the single active guest in the
    /// standalone (no relationship) or dormant modes. This is the ordinary
    /// tab-switch authority: the same NoPair/dormant shape either way, with
    /// the presentation epoch advanced so a queued settle can never alias an
    /// older single-guest world. A PRESENTED pair is never changed here —
    /// suspension goes through <see cref="SelectNonMember"/> after its guarded
    /// member hides succeed — and a null/blank guest clears the active guest
    /// (teardown / empty group).
    /// </summary>
    public static SplitPresentationState SelectGuest(SplitPresentationState current, string? guest)
    {
        if (current.RelationshipDefined && current.PairPresented)
            return current; // fail-closed: presented pairs suspend via SelectNonMember
        return current with { PairPresented = false, ActiveGuest = guest, Generation = current.Generation + 1 };
    }

    public static SplitPresentationState SelectMember(
        SplitPresentationState current,
        string member)
    {
        if (!current.RelationshipDefined || !current.IsMember(member))
            return current;
        return current with { PairPresented = true, ActiveGuest = member, Generation = current.Generation + 1 };
    }

    /// <summary>
    /// Explicit exit removes only the relationship. A dormant non-member stays
    /// active; an active presented pair member remains the ordinary survivor.
    /// <paramref name="preferredSurvivor"/> lets the caller honor an explicit
    /// "exit keeping THIS member active" request: when it names one of the two
    /// members it wins over the current active guest; otherwise the active
    /// guest (dormant non-member included) is kept.
    /// </summary>
    public static SplitPresentationState ExplicitExit(
        SplitPresentationState current,
        string? preferredSurvivor = null)
    {
        if (!current.RelationshipDefined)
            return current;
        string? survivor = preferredSurvivor != null && current.IsMember(preferredSurvivor)
            ? preferredSurvivor
            : current.ActiveGuest;
        return NoPair(survivor, current.Generation + 1);
    }

    /// <summary>
    /// Switches the focused member of a defined pair WITHOUT ending or changing
    /// the presentation mode and without bumping the generation: a z-top focus
    /// switch inside a live pair is not a presentation-world transition (the
    /// settle callback re-reads the foreground at fire time).
    /// </summary>
    public static SplitPresentationState FocusMember(SplitPresentationState current, string member)
    {
        if (!current.RelationshipDefined
            || !current.PairPresented
            || !current.IsMember(member)
            || string.Equals(current.ActiveGuest, member, StringComparison.Ordinal))
            return current;
        return current with { ActiveGuest = member };
    }

    /// <summary>
    /// Structural invalidation always removes the relationship. The current
    /// non-member remains active when dormant; if the removed member was active,
    /// the surviving member is the deterministic ordinary survivor.
    /// </summary>
    public static SplitPresentationState RemoveMember(
        SplitPresentationState current,
        string removed)
    {
        if (!current.RelationshipDefined || !current.IsMember(removed))
            return current;

        string? survivor = string.Equals(current.ActiveGuest, removed, StringComparison.Ordinal)
            ? (string.Equals(current.Left, removed, StringComparison.Ordinal) ? current.Right : current.Left)
            : current.ActiveGuest;
        return NoPair(survivor, current.Generation + 1);
    }

    /// <summary>
    /// User-requested reconfiguration replaces the old relationship only after
    /// its native transition has succeeded.
    /// </summary>
    public static SplitPresentationState Reconfigure(
        SplitPresentationState current,
        string left,
        string right,
        string? focusedMember = null)
        => DefinePair(left, right, focusedMember ?? left, current.Generation);

    /// <summary>Recovery uncertainty leaves the old authoritative presentation intact.</summary>
    public static SplitPresentationState ResolveNativeTransition(
        SplitPresentationState authoritative,
        SplitPresentationState desired,
        SplitNativeTransitionOutcome outcome)
        => outcome == SplitNativeTransitionOutcome.Succeeded ? desired : authoritative;

    /// <summary>
    /// A queued settle is valid only for the currently presented generation.
    /// Dormant relationships must never be resurrected by a stale callback.
    /// </summary>
    public static bool IsCurrentSettle(
        SplitPresentationState current,
        long queuedGeneration)
        => current.RelationshipDefined
            && current.PairPresented
            && current.Generation == queuedGeneration;

    /// <summary>
    /// Updates the dual-pane orientation (<see cref="LayoutPresetKind.DualColumns"/>
    /// or <see cref="LayoutPresetKind.DualRows"/>) on a defined relationship.
    /// </summary>
    public static SplitPresentationState SetOrientation(
        SplitPresentationState current,
        LayoutPresetKind preset)
    {
        if (!current.RelationshipDefined)
            return current;
        LayoutPresetKind normalized = preset == LayoutPresetKind.DualRows
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns;
        if (current.Preset == normalized)
            return current;
        return current with { Preset = normalized };
    }

    /// <summary>
    /// Updates the dual-pane divider ratio (clamped to 0.15..0.85) on a
    /// defined relationship.
    /// </summary>
    public static SplitPresentationState SetRatio(
        SplitPresentationState current,
        double ratio)
    {
        if (!current.RelationshipDefined)
            return current;
        double clamped = Services.LayoutGeometryEngine.ClampRatio(ratio);
        if (Math.Abs(clamped - current.PrimaryRatio) < 1e-6)
            return current;
        return current with { PrimaryRatio = clamped };
    }

    /// <summary>
    /// Swaps the LEFT/TOP and RIGHT/BOTTOM slots of a defined relationship
    /// while preserving presentation mode, focused member, orientation, and ratio.
    /// </summary>
    public static SplitPresentationState SwapPanes(SplitPresentationState current)
    {
        if (!current.RelationshipDefined)
            return current;
        return current with { Left = current.Right, Right = current.Left };
    }

    /// <summary>
    /// Updates the divider thickness in DIPs (0 for flush abutment, 4 for the
    /// default Shepherd-safe gutter) on a defined relationship.
    /// </summary>
    public static SplitPresentationState SetDividerThicknessDip(
        SplitPresentationState current,
        int dividerThicknessDip)
    {
        if (!current.RelationshipDefined)
            return current;
        int normalized = dividerThicknessDip == 0 ? 0 : 4;
        if (current.DividerThicknessDip == normalized)
            return current;
        return current with { DividerThicknessDip = normalized };
    }
}

/// <summary>
/// Pure, immutable workspace layout state supporting 0..N disjoint persistent
/// <see cref="LayoutComposite"/>s (each 2..4 panes) coexisting with ordinary
/// single-window tabs, strict exclusive single-live-owner uniqueness, and
/// temporary single-pane maximize/restore.
/// </summary>
public sealed record WorkspaceLayoutState(
    IReadOnlyList<LayoutComposite> Composites,
    Guid? PresentedCompositeId,
    string? ActiveGuest,
    long Generation)
{
    public LayoutComposite? PresentedComposite
    {
        get
        {
            if (!PresentedCompositeId.HasValue)
                return null;
            Guid target = PresentedCompositeId.Value;
            for (int i = 0; i < Composites.Count; i++)
            {
                if (Composites[i].CompositeId == target)
                    return Composites[i];
            }
            return null;
        }
    }

    public bool IsAnyCompositePresented => PresentedComposite != null;

    public LayoutComposite? FindCompositeForMember(string? memberId)
    {
        if (string.IsNullOrWhiteSpace(memberId))
            return null;
        for (int i = 0; i < Composites.Count; i++)
        {
            LayoutComposite composite = Composites[i];
            for (int j = 0; j < composite.SlotMemberIds.Count; j++)
            {
                if (string.Equals(composite.SlotMemberIds[j], memberId, StringComparison.Ordinal))
                    return composite;
            }
        }
        return null;
    }
}

/// <summary>
/// Pure transition policy for multi-pane (2..4) and multi-composite workspaces.
/// Enforces exclusive single-live-owner uniqueness: a live captured member ID
/// appears in at most one <see cref="LayoutComposite"/> at any time.
/// </summary>
public static class WorkspaceLayoutPolicy
{
    public static WorkspaceLayoutState Empty(string? activeGuest = null, long generation = 0)
        => new(Array.Empty<LayoutComposite>(), null, activeGuest, generation);

    public static bool ValidateSingleOwnerInvariant(IReadOnlyList<LayoutComposite> composites)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < composites.Count; i++)
        {
            IReadOnlyList<string> members = composites[i].SlotMemberIds;
            if (members.Count < 2 || members.Count > 4)
                return false;
            for (int j = 0; j < members.Count; j++)
            {
                string id = members[j];
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    return false;
            }
        }
        return true;
    }

    public static WorkspaceLayoutState DefineComposite(
        WorkspaceLayoutState current,
        LayoutPresetKind preset,
        IReadOnlyList<string> slotMemberIds,
        string? focusedMember = null,
        double primaryRatio = Services.LayoutGeometryEngine.DefaultRatio,
        double secondaryRatio = Services.LayoutGeometryEngine.DefaultRatio,
        int dividerThicknessPx = 4,
        bool preserveDisjointComposites = true,
        Guid? compositeId = null)
    {
        int expectedSlots = Services.LayoutGeometryEngine.SlotCount(preset);
        if (expectedSlots < 2 || slotMemberIds == null || slotMemberIds.Count != expectedSlots)
            throw new ArgumentException($"Preset {preset} requires {expectedSlots} distinct members.", nameof(slotMemberIds));

        var incomingSet = new HashSet<string>(StringComparer.Ordinal);
        var cleanMembers = new string[expectedSlots];
        for (int i = 0; i < expectedSlots; i++)
        {
            string id = slotMemberIds[i];
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Composite members must be non-empty.", nameof(slotMemberIds));
            if (!incomingSet.Add(id))
                throw new ArgumentException("Composite members must be distinct.", nameof(slotMemberIds));
            cleanMembers[i] = id;
        }

        string focus = focusedMember != null && incomingSet.Contains(focusedMember)
            ? focusedMember
            : cleanMembers[0];

        Guid idToUse = compositeId.HasValue && compositeId.Value != Guid.Empty
            ? compositeId.Value
            : Guid.NewGuid();
        var created = new LayoutComposite(
            idToUse,
            preset,
            cleanMembers,
            Services.LayoutGeometryEngine.ClampRatio(primaryRatio),
            Services.LayoutGeometryEngine.ClampRatio(secondaryRatio),
            dividerThicknessPx == 0 ? 0 : 4,
            TemporarilyMaximizedMemberId: null);

        var nextComposites = new List<LayoutComposite>(current.Composites.Count + 1);
        if (preserveDisjointComposites)
        {
            // Enforce strict exclusive single-live-owner uniqueness: keep only
            // existing composites that have zero overlap with the new composite.
            for (int i = 0; i < current.Composites.Count; i++)
            {
                LayoutComposite existing = current.Composites[i];
                if (existing.CompositeId == idToUse)
                    continue;
                bool overlaps = false;
                for (int j = 0; j < existing.SlotMemberIds.Count; j++)
                {
                    if (incomingSet.Contains(existing.SlotMemberIds[j]))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (!overlaps)
                    nextComposites.Add(existing);
            }
        }
        nextComposites.Add(created);

        return new WorkspaceLayoutState(
            nextComposites,
            PresentedCompositeId: created.CompositeId,
            ActiveGuest: focus,
            Generation: current.Generation + 1);
    }

    public static WorkspaceLayoutState SelectNonMember(WorkspaceLayoutState current, string guest)
    {
        if (string.IsNullOrWhiteSpace(guest) || current.FindCompositeForMember(guest) != null)
            return current;
        if (!current.IsAnyCompositePresented && string.Equals(current.ActiveGuest, guest, StringComparison.Ordinal))
            return current;
        return current with
        {
            PresentedCompositeId = null,
            ActiveGuest = guest,
            Generation = current.Generation + 1,
        };
    }

    public static WorkspaceLayoutState SelectMember(WorkspaceLayoutState current, string member)
    {
        LayoutComposite? owner = current.FindCompositeForMember(member);
        if (owner == null)
            return current;
        return current with
        {
            PresentedCompositeId = owner.CompositeId,
            ActiveGuest = member,
            Generation = current.Generation + 1,
        };
    }

    public static WorkspaceLayoutState FocusMember(WorkspaceLayoutState current, string member)
    {
        LayoutComposite? presented = current.PresentedComposite;
        if (presented == null || !ContainsMember(presented, member))
            return current;
        if (string.Equals(current.ActiveGuest, member, StringComparison.Ordinal))
            return current;
        return current with { ActiveGuest = member };
    }

    public static WorkspaceLayoutState ToggleTemporaryMaximize(WorkspaceLayoutState current, string member)
    {
        LayoutComposite? presented = current.PresentedComposite;
        if (presented == null || !ContainsMember(presented, member))
            return current;

        string? nextMaximized = string.Equals(presented.TemporarilyMaximizedMemberId, member, StringComparison.Ordinal)
            ? null
            : member;
        LayoutComposite updated = presented with { TemporarilyMaximizedMemberId = nextMaximized };
        return ReplaceComposite(current, updated) with
        {
            ActiveGuest = member,
            Generation = current.Generation + 1,
        };
    }

    public static WorkspaceLayoutState RestoreTemporaryMaximize(WorkspaceLayoutState current)
    {
        LayoutComposite? presented = current.PresentedComposite;
        if (presented == null || presented.TemporarilyMaximizedMemberId == null)
            return current;

        LayoutComposite updated = presented with { TemporarilyMaximizedMemberId = null };
        return ReplaceComposite(current, updated) with
        {
            Generation = current.Generation + 1,
        };
    }

    public static WorkspaceLayoutState RemoveMember(WorkspaceLayoutState current, string removed)
    {
        LayoutComposite? owner = current.FindCompositeForMember(removed);
        if (owner == null)
            return current;

        bool wasPresented = current.PresentedCompositeId == owner.CompositeId;
        var remaining = new List<string>(owner.SlotMemberIds.Count - 1);
        for (int i = 0; i < owner.SlotMemberIds.Count; i++)
        {
            if (!string.Equals(owner.SlotMemberIds[i], removed, StringComparison.Ordinal))
                remaining.Add(owner.SlotMemberIds[i]);
        }

        if (remaining.Count < 2)
        {
            var nextComposites = RemoveCompositeById(current.Composites, owner.CompositeId);
            string? survivor = string.Equals(current.ActiveGuest, removed, StringComparison.Ordinal)
                ? (remaining.Count > 0 ? remaining[0] : null)
                : current.ActiveGuest;
            return new WorkspaceLayoutState(
                nextComposites,
                PresentedCompositeId: wasPresented ? null : current.PresentedCompositeId,
                ActiveGuest: survivor,
                Generation: current.Generation + 1);
        }

        LayoutPresetKind steppedPreset = remaining.Count == 3
            ? LayoutPresetKind.TripleMainLeft
            : LayoutPresetKind.DualColumns;
        string? nextMax = string.Equals(owner.TemporarilyMaximizedMemberId, removed, StringComparison.Ordinal)
            ? null
            : owner.TemporarilyMaximizedMemberId;
        LayoutComposite stepped = owner with
        {
            Preset = steppedPreset,
            SlotMemberIds = remaining.ToArray(),
            TemporarilyMaximizedMemberId = nextMax,
        };
        string? nextActive = string.Equals(current.ActiveGuest, removed, StringComparison.Ordinal)
            ? remaining[0]
            : current.ActiveGuest;
        return ReplaceComposite(current, stepped) with
        {
            ActiveGuest = nextActive,
            Generation = current.Generation + 1,
        };
    }

    public static WorkspaceLayoutState ExplicitExit(
        WorkspaceLayoutState current,
        Guid? compositeId = null,
        string? preferredSurvivor = null)
    {
        Guid? targetId = compositeId ?? current.PresentedCompositeId ?? (current.Composites.Count > 0 ? current.Composites[0].CompositeId : null);
        if (!targetId.HasValue)
            return current;

        LayoutComposite? target = null;
        for (int i = 0; i < current.Composites.Count; i++)
        {
            if (current.Composites[i].CompositeId == targetId.Value)
            {
                target = current.Composites[i];
                break;
            }
        }
        if (target == null)
            return current;

        bool wasPresented = current.PresentedCompositeId == target.CompositeId;
        var nextComposites = RemoveCompositeById(current.Composites, target.CompositeId);
        string? survivor = current.ActiveGuest;
        if (wasPresented)
        {
            if (preferredSurvivor != null && ContainsMember(target, preferredSurvivor))
                survivor = preferredSurvivor;
            else if (survivor == null || !ContainsMember(target, survivor))
                survivor = target.SlotMemberIds[0];
        }

        return new WorkspaceLayoutState(
            nextComposites,
            PresentedCompositeId: wasPresented ? null : current.PresentedCompositeId,
            ActiveGuest: survivor,
            Generation: current.Generation + 1);
    }

    private static bool ContainsMember(LayoutComposite composite, string memberId)
    {
        for (int i = 0; i < composite.SlotMemberIds.Count; i++)
        {
            if (string.Equals(composite.SlotMemberIds[i], memberId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static WorkspaceLayoutState ReplaceComposite(WorkspaceLayoutState current, LayoutComposite updated)
    {
        var list = new LayoutComposite[current.Composites.Count];
        for (int i = 0; i < current.Composites.Count; i++)
            list[i] = current.Composites[i].CompositeId == updated.CompositeId ? updated : current.Composites[i];
        return current with { Composites = list };
    }

    private static IReadOnlyList<LayoutComposite> RemoveCompositeById(IReadOnlyList<LayoutComposite> source, Guid compositeId)
    {
        var result = new List<LayoutComposite>(Math.Max(0, source.Count - 1));
        for (int i = 0; i < source.Count; i++)
        {
            if (source[i].CompositeId != compositeId)
                result.Add(source[i]);
        }
        return result;
    }
}
