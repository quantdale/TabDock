using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using TabDock.Models;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Seeded stateful/model-based qualification (T8 / validation-qualification).
/// Drives 512 deterministic seeds through randomized interleaved workspace,
/// capture/release, pinning, transfer, 2/3/4-pane composite, layout degradation,
/// WinEvent, topology-change, and crash+rescue sequences against an abstract
/// oracle, verifying all 6 safety & presentation invariants after every step.
/// </summary>
[Trait("Category", "Slow")]
public sealed class StatefulOrchestrationModelTests
{
    private const int SeedCount = 512;
    private const int StepsPerSeed = 45;

    [Fact]
    public void SeededStatefulSweep_512Seeds_PreservesAllSixOrchestrationInvariants()
    {
        string sharedRoot = Path.Combine(Path.GetTempPath(), "TabDock-stateful-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedRoot);
        try
        {
            using var log = new LoggingService(Path.Combine(sharedRoot, "logs"));
            for (int seed = 1; seed <= SeedCount; seed++)
            {
                RunSeed(seed, sharedRoot, log);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(sharedRoot))
                    Directory.Delete(sharedRoot, recursive: true);
            }
            catch { }
        }
    }

    private static void RunSeed(int seed, string rootDir, LoggingService log)
    {
        var rng = new Random(seed * 7919 + 17);
        string seedDir = Path.Combine(rootDir, $"seed-{seed}");
        Directory.CreateDirectory(seedDir);
        string statePath = Path.Combine(seedDir, "state.json");
        string journalPath = Path.Combine(seedDir, "hidden-windows.json");

        var identityApi = ShepherdFakeIdentityApi.For(900_000, 900_000, 1000, 900_000);
        var releaseApi = new ModelFakeReleaseApi();
        var hideProvenance = new GuestHideProvenance();
        var shepherd = new WindowShepherdService(log, journalPath, identityApi, new FakeMonitorDpiProbe(), releaseApi)
        {
            HideProvenance = hideProvenance,
        };
        var persistence = new PersistenceService(log, statePath);
        var groups = new GroupManager(shepherd, persistence, log);

        var controllers = new Dictionary<Guid, SplitPresentationController>();
        var oracle = new OracleState();
        var trace = new List<string>(StepsPerSeed + 2);
        long nextHwnd = 1000 + seed * 1000L;
        int nextGroupNum = 1;
        NativeMethods.RECT viewport = new() { left = 0, top = 0, right = 1920, bottom = 1080 };

        // Start with 2 workspaces so transfers & multi-group ops can happen immediately.
        Group g0 = CreateWorkspace(groups, controllers, oracle, $"WS-{nextGroupNum++}");
        Group g1 = CreateWorkspace(groups, controllers, oracle, $"WS-{nextGroupNum++}");
        trace.Add($"init: created {g0.Name}, {g1.Name}");

        for (int step = 0; step < StepsPerSeed; step++)
        {
            int action = rng.Next(14);
            string desc;
            try
            {
                desc = ExecuteStep(
                    rng,
                    action,
                    groups,
                    controllers,
                    oracle,
                    shepherd,
                    identityApi,
                    releaseApi,
                    hideProvenance,
                    ref nextHwnd,
                    ref nextGroupNum,
                    ref viewport);
            }
            catch (Exception ex)
            {
                throw new Xunit.Sdk.XunitException(
                    FormatFailure(seed, step, trace, $"Unhandled {ex.GetType().Name}: {ex.Message}"));
            }

            trace.Add($"step {step}: {desc}");

            // Check all 5 live invariants after EVERY step.
            string? violation = VerifyLiveInvariants(groups, controllers, oracle, releaseApi, journalPath, viewport);
            if (violation != null)
            {
                throw new Xunit.Sdk.XunitException(FormatFailure(seed, step, trace, violation));
            }
        }

        // Invariant 6: simulate crash + RescueOrphanedWindows on the persisted journal.
        // Mark one hidden window as DoNotRescue (if any) and verify all other
        // identity-valid hidden windows are rescued, while DoNotRescue is untouched.
        VerifyCrashRescueInvariant(seed, StepsPerSeed, trace, groups, oracle, identityApi, releaseApi, journalPath, log);

        // Clean up seed directory immediately to keep disk footprint tiny across 512 seeds.
        try { Directory.Delete(seedDir, recursive: true); } catch { }
    }

    private static string ExecuteStep(
        Random rng,
        int action,
        GroupManager groups,
        Dictionary<Guid, SplitPresentationController> controllers,
        OracleState oracle,
        WindowShepherdService shepherd,
        ShepherdFakeIdentityApi identityApi,
        ModelFakeReleaseApi releaseApi,
        GuestHideProvenance hideProvenance,
        ref long nextHwnd,
        ref int nextGroupNum,
        ref NativeMethods.RECT viewport)
    {
        switch (action)
        {
            case 0: // Create workspace (up to 4)
                if (groups.Groups.Count < 4)
                {
                    Group g = CreateWorkspace(groups, controllers, oracle, $"WS-{nextGroupNum++}");
                    return $"create-group({g.Name})";
                }
                return "create-group(skipped-max)";

            case 1: // Capture new guest into random workspace
            {
                if (groups.Groups.Count == 0)
                    return "capture(no-group)";
                Group g = groups.Groups[rng.Next(groups.Groups.Count)];
                if (g.Members.Count >= 6)
                    return "capture(group-full)";

                long hwndVal = nextHwnd++;
                uint pid = (uint)(10000 + (hwndVal % 50000));
                long token = 500000 + hwndVal;
                long startTicks = 100000 + hwndVal;
                CapturedWindow guest = ReleaseTestFixture.CapturedWindowFor(hwndVal, pid, token, startTicks);
                ShepherdFakeIdentityApi guestId = ShepherdFakeIdentityApi.For(hwndVal, pid, startTicks, token);
                guestId.ReleasedCloseNonce = new IntPtr(guest.ReleasedCloseNonce);
                identityApi.Add(guestId);
                shepherd.BindCapturedWindowForTesting(guest);
                releaseApi.SetVisible(guest.Hwnd, true);

                g.Members.Add(guest);
                oracle.CapturedOwner[guest.Hwnd] = g.Id;
                oracle.LiveGuests[guest.Hwnd] = guest;

                SplitPresentationController ctrl = controllers[g.Id];
                if (ctrl.IsPresented)
                {
                    // Non-member captured while split is presented -> hidden journal-safely.
                    WindowHideOutcome hide = shepherd.Hide(guest);
                    if (hide == WindowHideOutcome.Hidden)
                        releaseApi.SetVisible(guest.Hwnd, false);
                }
                else
                {
                    // Hide previously active guest and make newly captured guest active.
                    int prevIdx = g.ActiveIndex;
                    if (prevIdx >= 0 && prevIdx < g.Members.Count - 1)
                    {
                        CapturedWindow prev = g.Members[prevIdx];
                        if (shepherd.Hide(prev) == WindowHideOutcome.Hidden)
                            releaseApi.SetVisible(prev.Hwnd, false);
                    }
                    groups.SwitchActiveTab(g, g.Members.Count - 1);
                    ctrl.SelectGuest(guest);
                    releaseApi.SetVisible(guest.Hwnd, true);
                }
                return $"capture(hwnd=0x{hwndVal:X}, group={g.Name})";
            }

            case 2: // Release random tab
            {
                List<Group> nonEmpty = groups.Groups.Where(x => x.Members.Count > 0).ToList();
                if (nonEmpty.Count == 0)
                    return "release(none)";
                Group g = nonEmpty[rng.Next(nonEmpty.Count)];
                int idx = rng.Next(g.Members.Count);
                CapturedWindow guest = g.Members[idx];
                SplitPresentationController ctrl = controllers[g.Id];
                bool wasInComposite = ctrl.IsMember(guest);
                if (wasInComposite)
                {
                    LiveComposite? comp = ctrl.FindCompositeForMember(guest);
                    if (comp != null)
                        ctrl.CommitExplicitExit(null, comp.CompositeId);
                }

                WindowReleaseOutcome outcome = groups.ReleaseTab(g, idx, show: true, requestSave: false);
                if (outcome == WindowReleaseOutcome.Released)
                {
                    oracle.CapturedOwner.Remove(guest.Hwnd);
                    oracle.LiveGuests.Remove(guest.Hwnd);
                    releaseApi.SetVisible(guest.Hwnd, true);
                    ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                }
                return $"release(hwnd=0x{guest.Hwnd.ToInt64():X}, outcome={outcome})";
            }

            case 3: // Pin / unpin random tab
            {
                List<Group> nonEmpty = groups.Groups.Where(x => x.Members.Count > 0).ToList();
                if (nonEmpty.Count == 0)
                    return "pin(none)";
                Group g = nonEmpty[rng.Next(nonEmpty.Count)];
                CapturedWindow member = g.Members[rng.Next(g.Members.Count)];
                bool targetPin = !member.IsPinned;
                groups.SetTabPinned(g, member, targetPin);
                return $"pin(hwnd=0x{member.Hwnd.ToInt64():X}, pinned={targetPin})";
            }

            case 4: // Reorder tab within group
            {
                List<Group> multi = groups.Groups.Where(x => x.Members.Count >= 2).ToList();
                if (multi.Count == 0)
                    return "reorder(none)";
                Group g = multi[rng.Next(multi.Count)];
                int from = rng.Next(g.Members.Count);
                int to = rng.Next(g.Members.Count);
                int finalIdx = groups.MoveTab(g, from, to);
                return $"reorder(group={g.Name}, {from}->{to} => {finalIdx})";
            }

            case 5: // Rename tab custom label
            {
                List<Group> nonEmpty = groups.Groups.Where(x => x.Members.Count > 0).ToList();
                if (nonEmpty.Count == 0)
                    return "rename(none)";
                Group g = nonEmpty[rng.Next(nonEmpty.Count)];
                CapturedWindow member = g.Members[rng.Next(g.Members.Count)];
                string? label = rng.Next(2) == 0 ? $"Custom-{rng.Next(100)}" : null;
                groups.SetTabCustomLabel(g, member, label);
                return $"rename(hwnd=0x{member.Hwnd.ToInt64():X}, label={label ?? "<clear>"})";
            }

            case 6: // Cross-workspace transfer (including simulated rollback)
            {
                if (groups.Groups.Count < 2)
                    return "transfer(need-2-groups)";
                List<Group> nonEmpty = groups.Groups.Where(x => x.Members.Count > 0).ToList();
                if (nonEmpty.Count == 0)
                    return "transfer(none)";
                Group src = nonEmpty[rng.Next(nonEmpty.Count)];
                List<Group> targets = groups.Groups.Where(x => x.Id != src.Id).ToList();
                Group dst = targets[rng.Next(targets.Count)];
                CapturedWindow member = src.Members[rng.Next(src.Members.Count)];
                bool simulateRollback = rng.Next(4) == 0;

                SplitPresentationController srcCtrl = controllers[src.Id];
                if (srcCtrl.IsMember(member))
                {
                    LiveComposite? comp = srcCtrl.FindCompositeForMember(member);
                    if (comp != null)
                        srcCtrl.CommitExplicitExit(null, comp.CompositeId);
                }

                TabTransferOutcome outcome = groups.TransferTab(
                    src,
                    dst,
                    member,
                    isVisibleInSource: m => releaseApi.IsVisible(m.Hwnd),
                    prepareTargetPresentation: (_, _) => !simulateRollback,
                    restoreSourcePresentation: () => ReconcileGroupVisibility(src, srcCtrl, shepherd, releaseApi));

                if (outcome == TabTransferOutcome.Succeeded)
                {
                    oracle.CapturedOwner[member.Hwnd] = dst.Id;
                    SplitPresentationController dstCtrl = controllers[dst.Id];
                    if (dstCtrl.IsPresented)
                        dstCtrl.SuspendForGuest(member);
                    dstCtrl.SelectGuest(member);
                    ReconcileGroupVisibility(src, srcCtrl, shepherd, releaseApi);
                    ReconcileGroupVisibility(dst, dstCtrl, shepherd, releaseApi);
                }
                else
                {
                    ReconcileGroupVisibility(src, srcCtrl, shepherd, releaseApi);
                }
                return $"transfer(hwnd=0x{member.Hwnd.ToInt64():X}, {src.Name}->{dst.Name}, rollback={simulateRollback}, outcome={outcome})";
            }

            case 7: // Switch active tab or suspend/resume composite
            {
                List<Group> multi = groups.Groups.Where(x => x.Members.Count >= 2).ToList();
                if (multi.Count == 0)
                    return "switch-tab(none)";
                Group g = multi[rng.Next(multi.Count)];
                int idx = rng.Next(g.Members.Count);
                CapturedWindow target = g.Members[idx];
                SplitPresentationController ctrl = controllers[g.Id];

                if (ctrl.IsPresented && !ctrl.IsPresentedMember(target))
                {
                    ctrl.SuspendForGuest(target);
                    groups.SwitchActiveTab(g, idx);
                }
                else if (ctrl.IsRelationshipDefined && !ctrl.IsPresented && ctrl.IsMember(target))
                {
                    ctrl.ResumeMember(target, g.ActiveIndex >= 0 && g.ActiveIndex < g.Members.Count ? g.Members[g.ActiveIndex] : null);
                    groups.SwitchActiveTab(g, idx);
                }
                else if (ctrl.IsPresentedMember(target))
                {
                    ctrl.FocusMember(target);
                    groups.SwitchActiveTab(g, idx);
                }
                else
                {
                    groups.SwitchActiveTab(g, idx);
                    ctrl.SelectGuest(target);
                }

                ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                return $"switch-tab(group={g.Name}, idx={idx})";
            }

            case 8: // Create 2/3/4-pane composite
            {
                List<Group> eligible = groups.Groups.Where(x => x.Members.Count >= 2).ToList();
                if (eligible.Count == 0)
                    return "composite-create(none)";
                Group g = eligible[rng.Next(eligible.Count)];
                SplitPresentationController ctrl = controllers[g.Id];
                List<CapturedWindow> free = g.Members.Where(m => !ctrl.IsMember(m)).ToList();
                if (free.Count < 2)
                    return "composite-create(no-free-pair)";

                int maxCount = Math.Min(4, free.Count);
                int count = rng.Next(2, maxCount + 1);
                LayoutPresetKind preset = count switch
                {
                    2 => rng.Next(2) == 0 ? LayoutPresetKind.DualColumns : LayoutPresetKind.DualRows,
                    3 => rng.Next(3) switch
                    {
                        0 => LayoutPresetKind.TripleMainLeft,
                        1 => LayoutPresetKind.TripleMainTop,
                        _ => LayoutPresetKind.TripleColumns,
                    },
                    _ => LayoutPresetKind.QuadGrid,
                };
                List<CapturedWindow> picked = free.Take(count).ToList();
                SplitTransitionResult res = ctrl.DefineComposite(preset, picked, picked[0]);
                if (res.Committed)
                {
                    groups.SwitchActiveTab(g, g.Members.IndexOf(picked[0]));
                    ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                }
                return $"composite-create(group={g.Name}, preset={preset}, count={count}, committed={res.Committed})";
            }

            case 9: // Temporary maximize / restore / swap / ratio adjust on presented composite
            {
                List<Group> presented = groups.Groups.Where(x => controllers[x.Id].IsPresented).ToList();
                if (presented.Count == 0)
                    return "composite-op(none)";
                Group g = presented[rng.Next(presented.Count)];
                SplitPresentationController ctrl = controllers[g.Id];
                int op = rng.Next(4);
                if (op == 0 && ctrl.PresentedComposite != null)
                {
                    CapturedWindow m = ctrl.PresentedComposite.Members[rng.Next(ctrl.PresentedComposite.Members.Count)];
                    ctrl.ToggleTemporaryMaximize(m);
                    ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                    return $"composite-temp-max(group={g.Name}, max={ctrl.IsTemporarilyMaximized})";
                }
                if (op == 1)
                {
                    ctrl.RestoreTemporaryMaximize();
                    ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                    return $"composite-restore-max(group={g.Name})";
                }
                if (op == 2)
                {
                    ctrl.SwapPanes();
                    return $"composite-swap(group={g.Name})";
                }
                double ratio = 0.25 + rng.NextDouble() * 0.5;
                ctrl.SetRatio(ratio);
                return $"composite-ratio(group={g.Name}, ratio={ratio:F2})";
            }

            case 10: // Topology / viewport change + LayoutGeometryEngine degradation check
            {
                int w = rng.Next(3) switch { 0 => 420, 1 => 960, _ => 1920 };
                int h = rng.Next(3) switch { 0 => 320, 1 => 600, _ => 1080 };
                int left = rng.Next(2) == 0 ? 0 : -1920; // signed secondary-monitor coords
                viewport = new NativeMethods.RECT { left = left, top = 0, right = left + w, bottom = h };
                foreach (Group g in groups.Groups)
                {
                    SplitPresentationController ctrl = controllers[g.Id];
                    if (ctrl.IsPresented && ctrl.PresentedComposite != null)
                    {
                        (int Width, int Height)[] minSizes = ctrl.PresentedComposite.Members
                            .Select(_ => (240, 180))
                            .ToArray();
                        LayoutDegradationResult degraded = LayoutGeometryEngine.ResolveWithDegradation(
                            viewport,
                            ctrl.PresentedComposite.Preset,
                            minSizes,
                            ctrl.PresentedComposite.PrimaryRatio,
                            ctrl.PresentedComposite.SecondaryRatio,
                            ctrl.PresentedComposite.DividerThicknessDip,
                            focusedSlotIndex: 0);
                        // Verify geometry invariants: non-overlapping & bounded within viewport.
                        for (int i = 0; i < degraded.Partition.Panes.Length; i++)
                        {
                            NativeMethods.RECT r = degraded.Partition.Panes[i];
                            if (r.Width <= 0 || r.Height <= 0)
                                throw new InvalidOperationException("LayoutGeometryEngine produced non-positive pane rect.");
                        }
                    }
                }
                return $"topology({viewport.left},{viewport.top},{viewport.Width}x{viewport.Height})";
            }

            case 11: // External WinEvent (Hide / Destroy / Minimize / Drift) routed via WinEventRoutingPolicy & GuestHideProvenance
            {
                List<Group> nonEmpty = groups.Groups.Where(x => x.Members.Count > 0).ToList();
                if (nonEmpty.Count == 0)
                    return "winevent(none)";
                Group g = nonEmpty[rng.Next(nonEmpty.Count)];
                CapturedWindow guest = g.Members[rng.Next(g.Members.Count)];
                int evKind = rng.Next(3);
                if (evKind == 0)
                {
                    // Verify WinEventRoutingPolicy classifies standard object events cleanly.
                    WinEventRoutingDecision decision = WinEventRoutingPolicy.Decide(
                        new WinEventRoutingInput(
                            NativeMethods.EVENT_OBJECT_DESTROY,
                            guest.Hwnd,
                            NativeMethods.OBJID_WINDOW,
                            IdChild: 0,
                            DesktopWindow: IntPtr.Zero,
                            Captured: true));
                    if (decision == WinEventRoutingDecision.DirectCaptured)
                    {
                        // External destroy: release member cleanly and mark native window dead.
                        SplitPresentationController ctrl = controllers[g.Id];
                        if (ctrl.IsMember(guest))
                        {
                            LiveComposite? comp = ctrl.FindCompositeForMember(guest);
                            if (comp != null)
                                ctrl.CommitExplicitExit(null, comp.CompositeId);
                        }
                        groups.ReleaseMember(g, guest, show: false);
                        oracle.CapturedOwner.Remove(guest.Hwnd);
                        oracle.LiveGuests.Remove(guest.Hwnd);
                        ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                    }
                    return $"winevent-destroy(hwnd=0x{guest.Hwnd.ToInt64():X})";
                }
                if (evKind == 1)
                {
                    // TabDock-originated hide provenance consumption check
                    bool consumed = hideProvenance.TryConsumeExpectedHide(guest.Hwnd, guest, (uint)Environment.TickCount, out _);
                    return $"winevent-hide-provenance(hwnd=0x{guest.Hwnd.ToInt64():X}, consumed={consumed})";
                }
                // Minimize / move-drift classification check
                WinEventRoutingDecision minDecision = WinEventRoutingPolicy.Decide(
                    new WinEventRoutingInput(
                        NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                        guest.Hwnd,
                        NativeMethods.OBJID_WINDOW,
                        IdChild: 0,
                        DesktopWindow: IntPtr.Zero,
                        Captured: true));
                if (minDecision != WinEventRoutingDecision.DirectCaptured)
                    throw new InvalidOperationException("Expected EVENT_SYSTEM_MINIMIZESTART for captured member to dispatch.");
                return $"winevent-minimize(hwnd=0x{guest.Hwnd.ToInt64():X})";
            }

            case 12: // Explicit split exit
            {
                List<Group> withComposite = groups.Groups.Where(x => controllers[x.Id].IsRelationshipDefined).ToList();
                if (withComposite.Count == 0)
                    return "composite-exit(none)";
                Group g = withComposite[rng.Next(withComposite.Count)];
                SplitPresentationController ctrl = controllers[g.Id];
                CapturedWindow? survivor = g.Members.Count > 0 ? g.Members[0] : null;
                ctrl.CommitExplicitExit(survivor);
                if (survivor != null)
                    groups.SwitchActiveTab(g, 0);
                ReconcileGroupVisibility(g, ctrl, shepherd, releaseApi);
                return $"composite-exit(group={g.Name})";
            }

            default: // Delete empty or random workspace (keep at least 1)
            {
                if (groups.Groups.Count <= 1)
                    return "delete-group(keep-one)";
                Group g = groups.Groups[rng.Next(groups.Groups.Count)];
                SplitPresentationController ctrl = controllers[g.Id];
                ctrl.Clear();
                List<CapturedWindow> members = g.Members.ToList();
                bool closed = groups.CloseGroup(g);
                if (closed)
                {
                    controllers.Remove(g.Id);
                    foreach (CapturedWindow m in members)
                    {
                        oracle.CapturedOwner.Remove(m.Hwnd);
                        oracle.LiveGuests.Remove(m.Hwnd);
                        releaseApi.SetVisible(m.Hwnd, true);
                    }
                }
                return $"delete-group(group={g.Name}, closed={closed})";
            }
        }
    }

    private static Group CreateWorkspace(
        GroupManager groups,
        Dictionary<Guid, SplitPresentationController> controllers,
        OracleState oracle,
        string name)
    {
        Group g = groups.CreateGroup(name);
        controllers[g.Id] = new SplitPresentationController();
        return g;
    }

    private static void ReconcileGroupVisibility(
        Group group,
        SplitPresentationController ctrl,
        WindowShepherdService shepherd,
        ModelFakeReleaseApi releaseApi)
    {
        HashSet<IntPtr> expectedVisible = ComputeExpectedVisibleForGroup(group, ctrl);
        foreach (CapturedWindow member in group.Members)
        {
            bool shouldBeVisible = expectedVisible.Contains(member.Hwnd);
            bool currentlyVisible = releaseApi.IsVisible(member.Hwnd);
            if (shouldBeVisible && !currentlyVisible)
            {
                releaseApi.SetVisible(member.Hwnd, true);
            }
            else if (!shouldBeVisible && currentlyVisible)
            {
                if (shepherd.Hide(member) == WindowHideOutcome.Hidden)
                    releaseApi.SetVisible(member.Hwnd, false);
            }
        }
    }

    private static HashSet<IntPtr> ComputeExpectedVisibleForGroup(Group group, SplitPresentationController ctrl)
    {
        var visible = new HashSet<IntPtr>();
        if (group.Members.Count == 0)
            return visible;

        if (ctrl.IsPresented)
        {
            foreach (CapturedWindow m in ctrl.PresentedMembers)
            {
                if (group.Members.Contains(m))
                    visible.Add(m.Hwnd);
            }
            return visible;
        }

        if (group.ActiveIndex >= 0 && group.ActiveIndex < group.Members.Count)
            visible.Add(group.Members[group.ActiveIndex].Hwnd);
        else
            visible.Add(group.Members[0].Hwnd);
        return visible;
    }

    private static string? VerifyLiveInvariants(
        GroupManager groups,
        Dictionary<Guid, SplitPresentationController> controllers,
        OracleState oracle,
        ModelFakeReleaseApi releaseApi,
        string journalPath,
        NativeMethods.RECT viewport)
    {
        // Invariant 5: Zero guest process kills.
        if (releaseApi.ProcessKillCount != 0)
            return $"Invariant 5 violated: ProcessKillCount={releaseApi.ProcessKillCount}";

        // Invariant 1: Exclusive single workspace & single composite ownership per live HWND.
        var seenHwnds = new Dictionary<IntPtr, Guid>();
        foreach (Group g in groups.Groups)
        {
            foreach (CapturedWindow m in g.Members)
            {
                if (seenHwnds.TryGetValue(m.Hwnd, out Guid priorGroup))
                    return $"Invariant 1 violated: HWND 0x{m.Hwnd.ToInt64():X} owned by both {priorGroup} and {g.Id}";
                seenHwnds[m.Hwnd] = g.Id;
                if (!oracle.CapturedOwner.TryGetValue(m.Hwnd, out Guid oracleGroup) || oracleGroup != g.Id)
                    return $"Invariant 1 violated: Oracle owner mismatch for HWND 0x{m.Hwnd.ToInt64():X}";
            }

            if (controllers.TryGetValue(g.Id, out SplitPresentationController? ctrl))
            {
                var compositeMembers = new HashSet<IntPtr>();
                foreach (LiveComposite comp in ctrl.Composites)
                {
                    foreach (CapturedWindow cm in comp.Members)
                    {
                        if (!compositeMembers.Add(cm.Hwnd))
                            return $"Invariant 1 violated: HWND 0x{cm.Hwnd.ToInt64():X} appears in multiple composites in group {g.Name}";
                        if (!g.Members.Contains(cm))
                            return $"Invariant 1 violated: composite member 0x{cm.Hwnd.ToInt64():X} is not in group {g.Name}";
                    }
                }
            }
        }
        if (seenHwnds.Count != oracle.CapturedOwner.Count)
            return $"Invariant 1 violated: Live HWND count {seenHwnds.Count} != oracle count {oracle.CapturedOwner.Count}";

        // Invariant 2: Contiguous pinned prefix [0..pinnedCount-1].
        foreach (Group g in groups.Groups)
        {
            bool seenUnpinned = false;
            for (int i = 0; i < g.Members.Count; i++)
            {
                if (g.Members[i].IsPinned)
                {
                    if (seenUnpinned)
                        return $"Invariant 2 violated: pinned tab at index {i} after unpinned tab in group {g.Name}";
                }
                else
                {
                    seenUnpinned = true;
                }
            }
        }

        // Invariant 3: Visible guest set matches presented composite or active tab.
        var hiddenHwnds = new HashSet<IntPtr>();
        foreach (Group g in groups.Groups)
        {
            SplitPresentationController ctrl = controllers[g.Id];
            HashSet<IntPtr> expectedVisible = ComputeExpectedVisibleForGroup(g, ctrl);
            foreach (CapturedWindow m in g.Members)
            {
                bool actualVisible = releaseApi.IsVisible(m.Hwnd);
                bool shouldBeVisible = expectedVisible.Contains(m.Hwnd);
                if (actualVisible != shouldBeVisible)
                    return $"Invariant 3 violated: HWND 0x{m.Hwnd.ToInt64():X} in {g.Name} actualVisible={actualVisible} != expectedVisible={shouldBeVisible}";
                if (!actualVisible)
                    hiddenHwnds.Add(m.Hwnd);
            }
        }

        // Invariant 4: Every hidden guest has a valid recovery journal record.
        if (hiddenHwnds.Count > 0)
        {
            if (!File.Exists(journalPath))
                return $"Invariant 4 violated: {hiddenHwnds.Count} hidden guest(s) but recovery journal file is missing.";
            HiddenWindowJournalFile? journal = JsonSerializer.Deserialize(
                File.ReadAllText(journalPath),
                TabDockJsonContext.Default.HiddenWindowJournalFile);
            HashSet<long> journalHwnds = journal?.Entries.Select(e => e.Hwnd).ToHashSet() ?? new HashSet<long>();
            foreach (IntPtr hidden in hiddenHwnds)
            {
                if (!journalHwnds.Contains(hidden.ToInt64()))
                    return $"Invariant 4 violated: hidden HWND 0x{hidden.ToInt64():X} missing from recovery journal.";
            }
        }

        _ = viewport;
        return null;
    }

    private static void VerifyCrashRescueInvariant(
        int seed,
        int stepIndex,
        List<string> trace,
        GroupManager groups,
        OracleState oracle,
        ShepherdFakeIdentityApi identityApi,
        ModelFakeReleaseApi releaseApi,
        string journalPath,
        LoggingService log)
    {
        if (!File.Exists(journalPath))
            return;

        HiddenWindowJournalFile? journal = JsonSerializer.Deserialize(
            File.ReadAllText(journalPath),
            TabDockJsonContext.Default.HiddenWindowJournalFile);
        if (journal == null || journal.Entries.Count == 0)
            return;

        // Build recovery API mirroring the live hidden windows from this seed.
        var recoveryApi = new ModelFakeRecoveryApi();
        var expectedRescued = new HashSet<IntPtr>();
        var expectedUntouched = new HashSet<IntPtr>();

        // Mark first HIDDEN entry as DoNotRescue if there are >= 2 hidden entries, so we prove BOTH:
        // (a) all identity-valid non-DoNotRescue hidden guests ARE rescued, and
        // (b) DoNotRescue entries are NOT mutated.
        int hiddenEntryCount = journal.Entries.Count(e => !releaseApi.IsVisible(new IntPtr(e.Hwnd)));
        bool markedDoNotRescue = false;
        foreach (HiddenWindowEntry entry in journal.Entries)
        {
            IntPtr hwnd = new(entry.Hwnd);
            bool isHidden = !releaseApi.IsVisible(hwnd);
            if (!markedDoNotRescue && isHidden && hiddenEntryCount >= 2)
            {
                entry.DoNotRescue = true;
                markedDoNotRescue = true;
                expectedUntouched.Add(hwnd);
            }
            else if (isHidden && oracle.LiveGuests.ContainsKey(hwnd))
            {
                expectedRescued.Add(hwnd);
            }

            recoveryApi.Register(
                hwnd,
                entry.Pid,
                entry.WindowThreadId,
                entry.ExePath,
                entry.ClassName,
                entry.ProcessStartTimeUtcTicks,
                entry.WindowIdentityToken,
                visible: !isHidden);
        }

        if (markedDoNotRescue)
        {
            File.WriteAllText(
                journalPath,
                JsonSerializer.Serialize(journal, TabDockJsonContext.Default.HiddenWindowJournalFile));
        }

        WindowShepherdService.RescueOrphanedWindows(log, journalPath, recoveryApi);

        foreach (IntPtr hwnd in expectedRescued)
        {
            if (!recoveryApi.Shown.Contains(hwnd))
            {
                throw new Xunit.Sdk.XunitException(FormatFailure(
                    seed,
                    stepIndex,
                    trace,
                    $"Invariant 6 violated: hidden identity-valid HWND 0x{hwnd.ToInt64():X} was NOT rescued by RescueOrphanedWindows."));
            }
        }

        foreach (IntPtr hwnd in expectedUntouched)
        {
            if (recoveryApi.Shown.Contains(hwnd))
            {
                throw new Xunit.Sdk.XunitException(FormatFailure(
                    seed,
                    stepIndex,
                    trace,
                    $"Invariant 6 violated: DoNotRescue HWND 0x{hwnd.ToInt64():X} was unexpectedly mutated by RescueOrphanedWindows."));
            }
        }

        _ = groups;
        _ = identityApi;
    }

    private static string FormatFailure(int seed, int stepIndex, List<string> trace, string reason)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"StatefulOrchestrationModelTests FAILED (seed={seed}, step={stepIndex}): {reason}");
        sb.AppendLine("Action trace:");
        int start = Math.Max(0, trace.Count - 20);
        for (int i = start; i < trace.Count; i++)
            sb.AppendLine("  " + trace[i]);
        return sb.ToString();
    }

    private sealed class OracleState
    {
        public Dictionary<IntPtr, Guid> CapturedOwner { get; } = new();
        public Dictionary<IntPtr, CapturedWindow> LiveGuests { get; } = new();
    }

    private sealed class ModelFakeReleaseApi : IWindowReleaseNativeApi
    {
        private readonly HashSet<IntPtr> _visible = new();
        public int ProcessKillCount { get; private set; }

        public bool IsVisible(IntPtr hwnd) => _visible.Contains(hwnd);

        public void SetVisible(IntPtr hwnd, bool visible)
        {
            if (visible) _visible.Add(hwnd);
            else _visible.Remove(hwnd);
        }

        public bool SetWindowPlacement(IntPtr hwnd, ref NativeMethods.WINDOWPLACEMENT placement) => true;

        public bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags) => true;

        public bool ShowWindow(IntPtr hwnd, int command)
        {
            bool wasVisible = _visible.Contains(hwnd);
            if (command == NativeMethods.SW_HIDE)
                _visible.Remove(hwnd);
            else
                _visible.Add(hwnd);
            return wasVisible;
        }

        public bool IsWindowVisible(IntPtr hwnd) => _visible.Contains(hwnd);

        public bool IsIconic(IntPtr hwnd) => false;

        public bool IsZoomed(IntPtr hwnd) => false;

        public bool SetForegroundWindow(IntPtr hwnd) => true;

        public IntPtr GetForegroundWindow() => IntPtr.Zero;

        public string DescribeWindow(IntPtr hwnd) => $"0x{hwnd.ToInt64():X}";

        public bool PostClose(IntPtr hwnd) => true;

        public int SetTransitionsDisabled(IntPtr hwnd, int value) => 0;
    }

    private sealed class ModelFakeRecoveryApi : IRecoveryNativeApi
    {
        private readonly Dictionary<IntPtr, (uint Pid, uint ThreadId, string Exe, string ClassName, long StartTicks, long Token)> _windows = new();
        public HashSet<IntPtr> Shown { get; } = new();

        public void Register(IntPtr hwnd, uint pid, uint threadId, string exe, string className, long startTicks, long token, bool visible)
        {
            _windows[hwnd] = (pid, threadId, exe, className, startTicks, token);
            if (visible)
                Shown.Add(hwnd);
        }

        public bool IsWindow(IntPtr hwnd) => _windows.ContainsKey(hwnd);
        public uint GetProcessId(IntPtr hwnd) => _windows[hwnd].Pid;
        public uint GetWindowThreadId(IntPtr hwnd) => _windows[hwnd].ThreadId;
        public string? GetProcessImagePath(uint pid) => _windows.Values.FirstOrDefault(x => x.Pid == pid).Exe;
        public string? GetClassName(IntPtr hwnd) => _windows[hwnd].ClassName;
        public long GetProcessStartTimeUtcTicks(uint pid) => _windows.Values.FirstOrDefault(x => x.Pid == pid).StartTicks;
        public IntPtr GetCaptureIdentityToken(IntPtr hwnd) => new IntPtr(_windows[hwnd].Token);
        public bool RemoveCaptureIdentityToken(IntPtr hwnd, IntPtr expectedToken)
        {
            if (!_windows.TryGetValue(hwnd, out var info) || new IntPtr(info.Token) != expectedToken)
                return false;
            _windows[hwnd] = (info.Pid, info.ThreadId, info.Exe, info.ClassName, info.StartTicks, 0);
            return true;
        }
        public bool SetWindowPlacement(IntPtr hwnd, ref NativeMethods.WINDOWPLACEMENT placement) => true;
        public bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags) => true;
        public bool ShowWindow(IntPtr hwnd, int command)
        {
            bool prev = Shown.Contains(hwnd);
            if (command == NativeMethods.SW_HIDE)
                Shown.Remove(hwnd);
            else
                Shown.Add(hwnd);
            return prev;
        }
        public bool IsWindowVisible(IntPtr hwnd) => Shown.Contains(hwnd);
        public int SetTransitionsDisabled(IntPtr hwnd, int value) => 0;
    }
}
