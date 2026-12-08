using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>Explicit outcome of a guarded split transition.</summary>
public readonly record struct SplitTransitionResult(
    bool Committed,
    SplitNativeTransitionOutcome Native)
{
    public static SplitTransitionResult Succeeded() => new(true, SplitNativeTransitionOutcome.Succeeded);
    public static SplitTransitionResult Pending() => new(false, SplitNativeTransitionOutcome.RecoveryPending);
    public static SplitTransitionResult Rejected() => new(false, SplitNativeTransitionOutcome.IdentityMismatch);
}

/// <summary>
/// Live runtime representation of one persistent composite layout group
/// (2..4 captured windows in deterministic slot order).
/// </summary>
public sealed class LiveComposite
{
    private readonly List<CapturedWindow> _members;

    internal LiveComposite(
        Guid compositeId,
        LayoutPresetKind preset,
        List<CapturedWindow> members,
        double primaryRatio,
        double secondaryRatio,
        int dividerThicknessDip,
        CapturedWindow? temporarilyMaximizedMember = null)
    {
        CompositeId = compositeId;
        Preset = preset;
        _members = members;
        PrimaryRatio = primaryRatio;
        SecondaryRatio = secondaryRatio;
        DividerThicknessDip = dividerThicknessDip;
        TemporarilyMaximizedMember = temporarilyMaximizedMember;
    }

    public Guid CompositeId { get; }
    public LayoutPresetKind Preset { get; internal set; }
    public IReadOnlyList<CapturedWindow> Members => _members;
    internal List<CapturedWindow> MutableMembers => _members;
    public double PrimaryRatio { get; internal set; }
    public double SecondaryRatio { get; internal set; }
    public int DividerThicknessDip { get; internal set; }
    public CapturedWindow? TemporarilyMaximizedMember { get; internal set; }

    public CapturedWindow Left => _members[0];
    public CapturedWindow Right => _members[1];

    public bool Contains(CapturedWindow? window)
    {
        if (window == null)
            return false;
        for (int i = 0; i < _members.Count; i++)
        {
            if (ReferenceEquals(_members[i], window))
                return true;
        }
        return false;
    }

    public LayoutComposite ToLayoutComposite()
    {
        var ids = new string[_members.Count];
        for (int i = 0; i < _members.Count; i++)
            ids[i] = SplitPresentationController.IdOf(_members[i]);
        return new LayoutComposite(
            CompositeId,
            Preset,
            ids,
            PrimaryRatio,
            SecondaryRatio,
            DividerThicknessDip,
            TemporarilyMaximizedMember == null ? null : SplitPresentationController.IdOf(TemporarilyMaximizedMember));
    }
}

/// <summary>
/// Owns workspace layout composite identity (0..N disjoint persistent 2..4-pane
/// composites), presented vs dormant state, temporary single-pane maximize,
/// foreground member, generation, and settle generation.
///
/// Every transition follows ONE canonical commit pattern (Wave 3): the pure
/// policy (<see cref="SplitPresentationPolicy"/> / <see cref="WorkspaceLayoutPolicy"/>)
/// computes the desired logical state from the authoritative state, guarded
/// native operations execute the required diff, and the desired state is
/// committed ONLY when all native work succeeded — through the single
/// <see cref="CommitDesired"/> helper.
/// </summary>
public sealed class SplitPresentationController
{
    private readonly List<LiveComposite> _composites = new();
    private LiveComposite? _presentedComposite;
    private CapturedWindow? _foreground;
    private long _generation;
    private LayoutPresetKind _defaultPreset = LayoutPresetKind.DualColumns;
    private double _defaultPrimaryRatio = LayoutGeometryEngine.DefaultRatio;
    private double _defaultSecondaryRatio = LayoutGeometryEngine.DefaultRatio;
    private int _defaultDividerThicknessDip = 4;
    private bool _settlePending;
    private long _settleGeneration;
    private readonly IPresentationOperations? _ops;
    private readonly Func<CapturedWindow, bool>? _isCurrent;

    public SplitPresentationController(
        IPresentationOperations? ops = null,
        Func<CapturedWindow, bool>? isCurrent = null)
    {
        _ops = ops;
        _isCurrent = isCurrent;
    }

    private LiveComposite? PrimaryComposite
        => _presentedComposite ?? (_composites.Count > 0 ? _composites[_composites.Count - 1] : null);

    public IReadOnlyList<LiveComposite> Composites => _composites;
    public LiveComposite? PresentedComposite => _presentedComposite;
    public CapturedWindow? Left => PrimaryComposite?.Left;
    public CapturedWindow? Right => PrimaryComposite?.Right;
    public bool IsRelationshipDefined => _composites.Count > 0;
    public bool IsPresented => _presentedComposite != null;
    public CapturedWindow? Foreground => _foreground;
    public long Generation => _generation;
    public LayoutPresetKind Preset => PrimaryComposite?.Preset ?? _defaultPreset;
    public double PrimaryRatio => PrimaryComposite?.PrimaryRatio ?? _defaultPrimaryRatio;
    public double SecondaryRatio => PrimaryComposite?.SecondaryRatio ?? _defaultSecondaryRatio;
    public int DividerThicknessDip => PrimaryComposite?.DividerThicknessDip ?? _defaultDividerThicknessDip;
    public CapturedWindow? TemporarilyMaximizedMember => _presentedComposite?.TemporarilyMaximizedMember;
    public bool IsTemporarilyMaximized => _presentedComposite?.TemporarilyMaximizedMember != null;
    public bool SettlePending => _settlePending;
    public long SettleGeneration => _settleGeneration;

    public IReadOnlyList<CapturedWindow> PresentedMembers
    {
        get
        {
            if (_presentedComposite == null)
                return Array.Empty<CapturedWindow>();
            if (_presentedComposite.TemporarilyMaximizedMember != null)
                return new[] { _presentedComposite.TemporarilyMaximizedMember };
            return _presentedComposite.Members;
        }
    }

    public IReadOnlyList<CapturedWindow> ActiveCompositeMembers
        => PrimaryComposite?.Members ?? (IReadOnlyList<CapturedWindow>)Array.Empty<CapturedWindow>();

    public LayoutComposite? ActiveComposite => PrimaryComposite?.ToLayoutComposite();

    public LiveComposite? FindCompositeForMember(CapturedWindow? window)
    {
        if (window == null)
            return null;
        for (int i = 0; i < _composites.Count; i++)
        {
            if (_composites[i].Contains(window))
                return _composites[i];
        }
        return null;
    }

    public LiveComposite? FindCompositeById(Guid compositeId)
    {
        if (compositeId == Guid.Empty)
            return null;
        for (int i = 0; i < _composites.Count; i++)
        {
            if (_composites[i].CompositeId == compositeId)
                return _composites[i];
        }
        return null;
    }

    public bool IsMember(CapturedWindow? window)
        => FindCompositeForMember(window) != null;

    public bool IsPresentedMember(CapturedWindow? window)
    {
        if (_presentedComposite == null || window == null)
            return false;
        if (_presentedComposite.TemporarilyMaximizedMember != null)
            return ReferenceEquals(_presentedComposite.TemporarilyMaximizedMember, window);
        return _presentedComposite.Contains(window);
    }

    public bool IsInSplit(CapturedWindow window) => IsPresentedMember(window);

    public bool IsMemberPresented(CapturedWindow window) => IsPresentedMember(window);

    public SplitPresentationState ToState()
    {
        LiveComposite? primary = PrimaryComposite;
        return new(
            primary == null ? null : Id(primary.Left),
            primary == null ? null : Id(primary.Right),
            IsPresented,
            _foreground != null ? Id(_foreground) : (primary == null ? null : Id(primary.Left)),
            _generation,
            primary?.Preset ?? _defaultPreset,
            primary?.PrimaryRatio ?? _defaultPrimaryRatio,
            primary?.DividerThicknessDip ?? _defaultDividerThicknessDip);
    }

    public WorkspaceLayoutState ToWorkspaceState()
    {
        var list = new LayoutComposite[_composites.Count];
        for (int i = 0; i < _composites.Count; i++)
            list[i] = _composites[i].ToLayoutComposite();
        return new WorkspaceLayoutState(
            list,
            _presentedComposite?.CompositeId,
            _foreground == null ? null : Id(_foreground),
            _generation);
    }

    /// <summary>
    /// THE one canonical commit path. Applies a policy-computed desired
    /// presentation state to the runtime fields (_presentedComposite,
    /// _foreground, _generation). No other method writes _foreground or
    /// _generation directly.
    /// </summary>
    private void CommitDesired(
        long desiredGeneration,
        LiveComposite? resolvedPresented,
        CapturedWindow? resolvedForeground)
    {
        _presentedComposite = resolvedPresented;
        _foreground = resolvedForeground;
        _generation = desiredGeneration;
    }

    /// <summary>
    /// Seeds the controller's default layout orientation, ratio, and divider
    /// thickness from <see cref="PersistedLayoutState"/> or <see cref="LayoutPreferences"/>
    /// without mutating membership or presentation mode.
    /// </summary>
    public void ConfigureLayoutDefaults(
        LayoutPresetKind preset,
        double primaryRatio,
        int dividerThicknessDip,
        double secondaryRatio = LayoutGeometryEngine.DefaultRatio)
    {
        _defaultPreset = preset == LayoutPresetKind.Single
            ? LayoutPresetKind.DualColumns
            : preset;
        _defaultPrimaryRatio = LayoutGeometryEngine.ClampRatio(primaryRatio);
        _defaultSecondaryRatio = LayoutGeometryEngine.ClampRatio(secondaryRatio);
        _defaultDividerThicknessDip = dividerThicknessDip == 0 ? 0 : 4;
    }

    public bool SetOrientation(LayoutPresetKind preset)
    {
        LiveComposite? primary = PrimaryComposite;
        if (primary == null)
            return false;
        if (primary.Members.Count != 2)
            return SetPreset(preset);

        SplitPresentationState current = ToState();
        SplitPresentationState desired = SplitPresentationPolicy.SetOrientation(current, preset);
        if (desired.Preset == current.Preset)
            return false;

        primary.Preset = desired.Preset;
        _defaultPreset = desired.Preset;
        CommitDesired(desired.Generation, _presentedComposite, _foreground);
        return true;
    }

    public bool SetPreset(LayoutPresetKind preset, IReadOnlyList<CapturedWindow>? updatedMembers = null)
    {
        LiveComposite? primary = PrimaryComposite;
        int required = LayoutGeometryEngine.SlotCount(preset);
        if (required < 2)
            return false;

        if (updatedMembers != null)
        {
            SplitTransitionResult res = DefineComposite(
                preset,
                updatedMembers,
                focusedMember: _foreground,
                preserveDisjointComposites: _composites.Count > 1,
                primaryRatio: primary?.PrimaryRatio ?? _defaultPrimaryRatio,
                secondaryRatio: primary?.SecondaryRatio ?? _defaultSecondaryRatio,
                dividerThicknessDip: primary?.DividerThicknessDip ?? _defaultDividerThicknessDip);
            return res.Committed;
        }

        if (primary == null || primary.Members.Count != required)
            return false;
        if (primary.Preset == preset)
            return false;

        primary.Preset = preset;
        primary.TemporarilyMaximizedMember = null;
        return true;
    }

    public bool SetRatio(double ratio)
    {
        LiveComposite? primary = PrimaryComposite;
        if (primary == null)
            return false;
        SplitPresentationState current = ToState();
        SplitPresentationState desired = SplitPresentationPolicy.SetRatio(current, ratio);
        if (Math.Abs(desired.PrimaryRatio - current.PrimaryRatio) < 1e-6)
            return false;
        primary.PrimaryRatio = desired.PrimaryRatio;
        _defaultPrimaryRatio = desired.PrimaryRatio;
        CommitDesired(desired.Generation, _presentedComposite, _foreground);
        return true;
    }

    public bool SetSecondaryRatio(double ratio)
    {
        LiveComposite? primary = PrimaryComposite;
        if (primary == null)
            return false;
        double clamped = LayoutGeometryEngine.ClampRatio(ratio);
        if (Math.Abs(clamped - primary.SecondaryRatio) < 1e-6)
            return false;
        primary.SecondaryRatio = clamped;
        _defaultSecondaryRatio = clamped;
        return true;
    }

    public bool SwapPanes()
    {
        LiveComposite? primary = PrimaryComposite;
        if (primary == null || primary.Members.Count < 2)
            return false;
        SplitPresentationState desired = SplitPresentationPolicy.SwapPanes(ToState());
        List<CapturedWindow> members = primary.MutableMembers;
        (members[0], members[1]) = (members[1], members[0]);
        CommitDesired(desired.Generation, _presentedComposite, _foreground);
        return true;
    }

    public bool SetDividerThicknessDip(int dividerThicknessDip)
    {
        LiveComposite? primary = PrimaryComposite;
        if (primary == null)
            return false;
        SplitPresentationState current = ToState();
        SplitPresentationState desired = SplitPresentationPolicy.SetDividerThicknessDip(current, dividerThicknessDip);
        if (desired.DividerThicknessDip == current.DividerThicknessDip)
            return false;
        primary.DividerThicknessDip = desired.DividerThicknessDip;
        _defaultDividerThicknessDip = desired.DividerThicknessDip;
        CommitDesired(desired.Generation, _presentedComposite, _foreground);
        return true;
    }

    /// <summary>
    /// Temporarily maximizes <paramref name="member"/> full-bleed inside the
    /// presented composite (journal-safely hiding sibling panes without ending
    /// the composite), or restores the full composite arrangement if
    /// <paramref name="member"/> is already temporarily maximized.
    /// </summary>
    public bool ToggleTemporaryMaximize(CapturedWindow member)
    {
        LiveComposite? presented = _presentedComposite;
        if (presented == null || member == null || !presented.Contains(member))
            return false;
        if (_isCurrent != null && !_isCurrent(member))
            return false;

        if (ReferenceEquals(presented.TemporarilyMaximizedMember, member))
            return RestoreTemporaryMaximize();

        WorkspaceLayoutState desired = WorkspaceLayoutPolicy.ToggleTemporaryMaximize(ToWorkspaceState(), Id(member));

        if (_ops != null)
        {
            for (int i = 0; i < presented.Members.Count; i++)
            {
                CapturedWindow sibling = presented.Members[i];
                if (ReferenceEquals(sibling, member))
                    continue;
                WindowHideOutcome outcome = _ops.Hide(sibling);
                if (outcome == WindowHideOutcome.RecoveryPending)
                    return false;
            }
        }

        presented.TemporarilyMaximizedMember = member;
        CommitDesired(desired.Generation, presented, member);
        DisarmSettle();
        return true;
    }

    public bool RestoreTemporaryMaximize()
    {
        LiveComposite? presented = _presentedComposite;
        if (presented == null || presented.TemporarilyMaximizedMember == null)
            return false;

        if (_isCurrent != null)
        {
            for (int i = 0; i < presented.Members.Count; i++)
            {
                if (!_isCurrent(presented.Members[i]))
                    return false;
            }
        }

        WorkspaceLayoutState desired = WorkspaceLayoutPolicy.RestoreTemporaryMaximize(ToWorkspaceState());
        presented.TemporarilyMaximizedMember = null;
        CommitDesired(desired.Generation, presented, _foreground);
        DisarmSettle();
        return true;
    }

    /// <summary>
    /// Defines (or reconfigures) a 2-pane split pair via
    /// <see cref="SplitPresentationPolicy.DefinePair"/> /
    /// <see cref="SplitPresentationPolicy.Reconfigure"/>.
    /// </summary>
    public SplitTransitionResult DefinePair(CapturedWindow left, CapturedWindow right, CapturedWindow? focusedMember = null)
    {
        if (left == null || right == null || ReferenceEquals(left, right))
            return SplitTransitionResult.Rejected();

        string leftId = Id(left);
        string rightId = Id(right);
        string focusedId = Id(focusedMember ?? left);
        SplitPresentationState desired = IsRelationshipDefined
            ? SplitPresentationPolicy.Reconfigure(ToState(), leftId, rightId, focusedId)
            : SplitPresentationPolicy.DefinePair(leftId, rightId, focusedId, _generation);

        if (_presentedComposite != null)
        {
            for (int i = 0; i < _presentedComposite.Members.Count; i++)
            {
                CapturedWindow departing = _presentedComposite.Members[i];
                if (ReferenceEquals(departing, left) || ReferenceEquals(departing, right))
                    continue;
                WindowHideOutcome outcome = _ops != null ? _ops.Hide(departing) : WindowHideOutcome.Hidden;
                if (outcome == WindowHideOutcome.RecoveryPending)
                    return SplitTransitionResult.Pending();
            }
        }

        LayoutPresetKind dualPreset = _defaultPreset == LayoutPresetKind.DualRows
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns;
        var created = new LiveComposite(
            Guid.NewGuid(),
            dualPreset,
            new List<CapturedWindow> { left, right },
            _defaultPrimaryRatio,
            _defaultSecondaryRatio,
            _defaultDividerThicknessDip);

        _composites.Clear();
        _composites.Add(created);
        CommitDesired(desired.Generation, created, Resolve(desired.ActiveGuest, focusedMember, left, right));
        ArmSettle();
        return SplitTransitionResult.Succeeded();
    }

    /// <summary>
    /// Defines a bounded 2..4-pane persistent composite via
    /// <see cref="WorkspaceLayoutPolicy.DefineComposite"/>. Enforces strict
    /// exclusive single-live-owner uniqueness: any existing composite sharing a
    /// member with <paramref name="members"/> is dissolved, while disjoint
    /// composites are preserved as dormant when
    /// <paramref name="preserveDisjointComposites"/> is true.
    /// </summary>
    public SplitTransitionResult DefineComposite(
        LayoutPresetKind preset,
        IReadOnlyList<CapturedWindow> members,
        CapturedWindow? focusedMember = null,
        bool preserveDisjointComposites = true,
        double? primaryRatio = null,
        double? secondaryRatio = null,
        int? dividerThicknessDip = null)
    {
        int required = LayoutGeometryEngine.SlotCount(preset);
        if (required < 2 || members == null || members.Count != required)
            return SplitTransitionResult.Rejected();

        var cleanMembers = new List<CapturedWindow>(required);
        var memberIds = new string[required];
        for (int i = 0; i < required; i++)
        {
            CapturedWindow candidate = members[i];
            if (candidate == null || ContainsReference(cleanMembers, candidate))
                return SplitTransitionResult.Rejected();
            if (_isCurrent != null && !_isCurrent(candidate))
                return SplitTransitionResult.Rejected();
            cleanMembers.Add(candidate);
            memberIds[i] = Id(candidate);
        }

        CapturedWindow focus = focusedMember != null && ContainsReference(cleanMembers, focusedMember)
            ? focusedMember
            : cleanMembers[0];

        double effPrimary = LayoutGeometryEngine.ClampRatio(primaryRatio ?? _defaultPrimaryRatio);
        double effSecondary = LayoutGeometryEngine.ClampRatio(secondaryRatio ?? _defaultSecondaryRatio);
        int effDivider = (dividerThicknessDip ?? _defaultDividerThicknessDip) == 0 ? 0 : 4;

        WorkspaceLayoutState desired = WorkspaceLayoutPolicy.DefineComposite(
            ToWorkspaceState(),
            preset,
            memberIds,
            Id(focus),
            effPrimary,
            effSecondary,
            effDivider,
            preserveDisjointComposites);

        if (_presentedComposite != null)
        {
            for (int i = 0; i < _presentedComposite.Members.Count; i++)
            {
                CapturedWindow departing = _presentedComposite.Members[i];
                if (ContainsReference(cleanMembers, departing))
                    continue;
                WindowHideOutcome outcome = _ops != null ? _ops.Hide(departing) : WindowHideOutcome.Hidden;
                if (outcome == WindowHideOutcome.RecoveryPending)
                    return SplitTransitionResult.Pending();
            }
        }

        var created = new LiveComposite(
            desired.PresentedCompositeId ?? Guid.NewGuid(),
            preset,
            cleanMembers,
            effPrimary,
            effSecondary,
            effDivider);

        if (!preserveDisjointComposites)
        {
            _composites.Clear();
        }
        else
        {
            for (int i = _composites.Count - 1; i >= 0; i--)
            {
                LiveComposite existing = _composites[i];
                bool overlaps = false;
                for (int j = 0; j < existing.Members.Count; j++)
                {
                    if (ContainsReference(cleanMembers, existing.Members[j]))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps)
                    _composites.RemoveAt(i);
            }
        }

        _composites.Add(created);
        CommitDesired(desired.Generation, created, focus);
        ArmSettle();
        return SplitTransitionResult.Succeeded();
    }

    public bool SuspendForGuest(CapturedWindow guest)
    {
        LiveComposite? presented = _presentedComposite;
        if (presented == null || guest == null || presented.Contains(guest))
            return false;
        if (_isCurrent != null && !_isCurrent(guest))
            return false;

        SplitPresentationState desired = SplitPresentationPolicy.SelectNonMember(ToState(), Id(guest));

        for (int i = 0; i < presented.Members.Count; i++)
        {
            CapturedWindow member = presented.Members[i];
            if (presented.TemporarilyMaximizedMember != null
                && !ReferenceEquals(presented.TemporarilyMaximizedMember, member))
            {
                continue;
            }
            WindowHideOutcome outcome = _ops != null ? _ops.Hide(member) : WindowHideOutcome.Hidden;
            if (outcome == WindowHideOutcome.RecoveryPending || outcome == WindowHideOutcome.TargetGoneOrRecycled)
                return false;
        }

        if (_isCurrent != null && !_isCurrent(guest))
            return false;

        CommitDesired(desired.Generation, null, Resolve(desired.ActiveGuest, guest));
        DisarmSettle();
        return true;
    }

    public bool ResumeMember(CapturedWindow member, CapturedWindow? currentSingleGuest = null)
    {
        LiveComposite? target = FindCompositeForMember(member);
        if (target == null)
            return false;

        if (_isCurrent != null)
        {
            for (int i = 0; i < target.Members.Count; i++)
            {
                if (!_isCurrent(target.Members[i]))
                    return false;
            }
        }

        long nextGeneration = _composites.Count == 1 && target.Members.Count == 2
            ? SplitPresentationPolicy.SelectMember(ToState(), Id(member)).Generation
            : WorkspaceLayoutPolicy.SelectMember(ToWorkspaceState(), Id(member)).Generation;

        if (_presentedComposite != null && !ReferenceEquals(_presentedComposite, target))
        {
            for (int i = 0; i < _presentedComposite.Members.Count; i++)
            {
                CapturedWindow departing = _presentedComposite.Members[i];
                if (_presentedComposite.TemporarilyMaximizedMember != null
                    && !ReferenceEquals(_presentedComposite.TemporarilyMaximizedMember, departing))
                {
                    continue;
                }
                WindowHideOutcome outcome = _ops != null ? _ops.Hide(departing) : WindowHideOutcome.Hidden;
                if (outcome == WindowHideOutcome.RecoveryPending || outcome == WindowHideOutcome.TargetGoneOrRecycled)
                    return false;
            }
        }
        else if (_presentedComposite == null
            && currentSingleGuest != null
            && !target.Contains(currentSingleGuest)
            && _ops != null)
        {
            WindowHideOutcome o = _ops.Hide(currentSingleGuest);
            if (o == WindowHideOutcome.RecoveryPending)
                return false;
        }

        target.TemporarilyMaximizedMember = null;
        CommitDesired(nextGeneration, target, member);
        DisarmSettle();
        return true;
    }

    /// <summary>
    /// Structural invalidation when a captured window leaves the workspace.
    /// </summary>
    public CapturedWindow? HandleMemberRemoved(CapturedWindow removed)
    {
        LiveComposite? owner = FindCompositeForMember(removed);
        if (owner == null)
            return null;

        bool wasPresented = ReferenceEquals(_presentedComposite, owner);

        if (_composites.Count == 1 && owner.Members.Count == 2)
        {
            SplitPresentationState desired = SplitPresentationPolicy.RemoveMember(ToState(), Id(removed));
            CapturedWindow? other = ReferenceEquals(removed, owner.Left) ? owner.Right : owner.Left;
            CapturedWindow? survivor = Resolve(desired.ActiveGuest, _foreground, other);
            _composites.Remove(owner);
            CommitDesired(desired.Generation, null, survivor);
            DisarmSettle();
            return survivor;
        }

        WorkspaceLayoutState wsDesired = WorkspaceLayoutPolicy.RemoveMember(ToWorkspaceState(), Id(removed));
        var remaining = new List<CapturedWindow>(owner.Members.Count - 1);
        for (int i = 0; i < owner.Members.Count; i++)
        {
            if (!ReferenceEquals(owner.Members[i], removed))
                remaining.Add(owner.Members[i]);
        }

        if (remaining.Count < 2)
        {
            _composites.Remove(owner);
            LiveComposite? nextPresented = wasPresented ? null : _presentedComposite;
            CapturedWindow? survivor = Resolve(wsDesired.ActiveGuest, _foreground, remaining.Count > 0 ? remaining[0] : null);
            CommitDesired(wsDesired.Generation, nextPresented, survivor);
            DisarmSettle();
            return survivor;
        }

        owner.MutableMembers.Remove(removed);
        owner.Preset = remaining.Count == 3
            ? LayoutPresetKind.TripleMainLeft
            : LayoutPresetKind.DualColumns;
        if (ReferenceEquals(owner.TemporarilyMaximizedMember, removed))
            owner.TemporarilyMaximizedMember = null;

        CapturedWindow? nextActive = Resolve(wsDesired.ActiveGuest, _foreground, remaining[0]);
        CommitDesired(wsDesired.Generation, _presentedComposite, nextActive);
        DisarmSettle();
        return nextActive;
    }

    /// <summary>
    /// Commits an explicit split exit for the specified composite after the
    /// caller has executed journal-safe hides for departing members.
    /// </summary>
    public void CommitExplicitExit(CapturedWindow? preferredSurvivor, Guid? compositeId = null)
    {
        LiveComposite? target = compositeId.HasValue
            ? FindCompositeById(compositeId.Value)
            : PrimaryComposite;
        if (target == null)
            return;

        if (_composites.Count == 1 && target.Members.Count == 2)
        {
            SplitPresentationState desired = SplitPresentationPolicy.ExplicitExit(
                ToState(),
                preferredSurvivor == null ? null : Id(preferredSurvivor));
            CapturedWindow? resolved = Resolve(desired.ActiveGuest, preferredSurvivor, _foreground, target.Left, target.Right);
            _composites.Remove(target);
            CommitDesired(desired.Generation, null, resolved);
            DisarmSettle();
            return;
        }

        WorkspaceLayoutState wsDesired = WorkspaceLayoutPolicy.ExplicitExit(
            ToWorkspaceState(),
            target.CompositeId,
            preferredSurvivor == null ? null : Id(preferredSurvivor));
        bool wasPresented = ReferenceEquals(_presentedComposite, target);
        _composites.Remove(target);
        LiveComposite? nextPresented = wasPresented ? null : _presentedComposite;
        CapturedWindow? nextActive = ResolveFromList(wsDesired.ActiveGuest, preferredSurvivor, _foreground, target.Members);
        CommitDesired(wsDesired.Generation, nextPresented, nextActive);
        DisarmSettle();
    }

    public bool IsCurrentSettle(long queuedGeneration)
        => IsPresented && _generation == queuedGeneration;

    public void ArmSettle()
    {
        if (!IsPresented) return;
        _settlePending = true;
        _settleGeneration = _generation;
    }

    public void DisarmSettle()
    {
        _settlePending = false;
    }

    public void FocusMember(CapturedWindow member)
    {
        if (_presentedComposite == null || member == null || !_presentedComposite.Contains(member))
            return;
        SplitPresentationState desired = SplitPresentationPolicy.FocusMember(ToState(), Id(member));
        CommitDesired(desired.Generation, _presentedComposite, member);
    }

    public void SelectGuest(CapturedWindow? guest)
    {
        if (IsPresented)
            return;
        SplitPresentationState desired = SplitPresentationPolicy.SelectGuest(ToState(), guest == null ? null : Id(guest));
        CommitDesired(desired.Generation, null, guest);
        DisarmSettle();
    }

    public void Clear()
    {
        SplitPresentationState desired = SplitPresentationPolicy.NoPair(generation: _generation + 1);
        _composites.Clear();
        CommitDesired(desired.Generation, null, null);
        DisarmSettle();
    }

    private static CapturedWindow? Resolve(string? identity, params CapturedWindow?[] candidates)
    {
        if (identity == null)
            return null;
        for (int i = 0; i < candidates.Length; i++)
        {
            CapturedWindow? candidate = candidates[i];
            if (candidate != null && string.Equals(Id(candidate), identity, StringComparison.Ordinal))
                return candidate;
        }
        return null;
    }

    private static CapturedWindow? ResolveFromList(
        string? identity,
        CapturedWindow? preferred,
        CapturedWindow? current,
        IReadOnlyList<CapturedWindow> members)
    {
        CapturedWindow? direct = Resolve(identity, preferred, current);
        if (direct != null)
            return direct;
        if (identity != null)
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (string.Equals(Id(members[i]), identity, StringComparison.Ordinal))
                    return members[i];
            }
        }
        return null;
    }

    private static bool ContainsReference(IReadOnlyList<CapturedWindow> list, CapturedWindow item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
                return true;
        }
        return false;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CapturedWindow, string> s_instanceIds = new();
    private static long s_nextInstanceId;

    internal static string IdOf(CapturedWindow window) => Id(window);

    private static string Id(CapturedWindow window)
    {
        if (window.WindowIdentityToken != 0)
            return $"tok:{window.WindowIdentityToken:X}";
        return s_instanceIds.GetValue(window, static w =>
        {
            long id = System.Threading.Interlocked.Increment(ref s_nextInstanceId);
            return $"inst:{id:X}:{w.Hwnd.ToString("X")}";
        });
    }
}
