using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using TabDock.Views;
using Xunit;

namespace TabDock.UnitTests;

public sealed class MultiPaneAndCompositesTests
{
    private static CapturedWindow Guest(int id) => new()
    {
        TabId = Guid.NewGuid(),
        Hwnd = new IntPtr(0x9000 + id),
        ProcessId = (uint)(9000 + id),
        WindowThreadId = (uint)(10000 + id),
        WindowIdentityToken = 11000 + id,
        ExePath = $"pane{id}.exe",
        OriginalClassName = "PaneClass",
        OriginalTitle = $"Pane {id}",
    };

    private sealed class RecordingOps : IPresentationOperations
    {
        public List<CapturedWindow> Hidden { get; } = new();
        public Func<CapturedWindow, WindowHideOutcome>? HideBehavior { get; set; }

        public WindowHideOutcome Hide(CapturedWindow window)
        {
            WindowHideOutcome outcome = HideBehavior?.Invoke(window) ?? WindowHideOutcome.Hidden;
            if (outcome == WindowHideOutcome.Hidden)
                Hidden.Add(window);
            return outcome;
        }

        public void PositionAndShow(CapturedWindow window, IntPtr containerHwnd, NativeMethods.RECT rect) { }
        public void PositionGuestsDeferred(CapturedWindow top, NativeMethods.RECT topRect, CapturedWindow bottom, NativeMethods.RECT bottomRect, IntPtr containerHwnd) { }
        public void PositionGuestsDeferred(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd) { }
        public void SetForeground(CapturedWindow window) { }
        public void PairZOrderBehind(IntPtr containerHwnd, CapturedWindow guest) { }
        public bool IsCurrentCapturedWindow(CapturedWindow window) => true;
    }

    [Fact]
    public void ResolveWithDegradation_QuadGridDegradesPredictablyAndRestoresWhenViewportWidens()
    {
        ReadOnlySpan<(int Width, int Height)> minima = stackalloc (int, int)[]
        {
            (400, 300),
            (400, 300),
            (400, 300),
            (400, 300),
        };

        // Full 1920x1080 fits QuadGrid cleanly (0 overlaps, 4 panes).
        var wide = new NativeMethods.RECT { left = 0, top = 0, right = 1920, bottom = 1080 };
        LayoutDegradationResult full = LayoutGeometryEngine.ResolveWithDegradation(
            wide, LayoutPresetKind.QuadGrid, minima, 0.5, 0.5, dividerPx: 4);
        Assert.False(full.IsDegraded);
        Assert.Equal(LayoutPresetKind.QuadGrid, full.EffectivePreset);
        Assert.Equal(4, full.EffectivePaneCount);
        Assert.Equal(4, full.Partition.Panes.Length);
        AssertNonOverlappingWithinBounds(wide, full.Partition.Panes);

        // Narrow monitor 850x500 cannot fit 2 stacked rows of 300px height -> degrades to DualColumns (2 panes).
        var narrowShort = new NativeMethods.RECT { left = 0, top = 0, right = 850, bottom = 500 };
        LayoutDegradationResult dual = LayoutGeometryEngine.ResolveWithDegradation(
            narrowShort, LayoutPresetKind.QuadGrid, minima, 0.5, 0.5, dividerPx: 4);
        Assert.True(dual.IsDegraded);
        Assert.Equal(LayoutPresetKind.DualColumns, dual.EffectivePreset);
        Assert.Equal(2, dual.EffectivePaneCount);
        Assert.Equal(2, dual.Partition.Panes.Length);
        AssertNonOverlappingWithinBounds(narrowShort, dual.Partition.Panes);

        // Very narrow 500x400 cannot fit 2 panes side-by-side or stacked -> degrades to Single (1 pane).
        var tiny = new NativeMethods.RECT { left = 0, top = 0, right = 500, bottom = 400 };
        LayoutDegradationResult single = LayoutGeometryEngine.ResolveWithDegradation(
            tiny, LayoutPresetKind.QuadGrid, minima, 0.5, 0.5, dividerPx: 4);
        Assert.True(single.IsDegraded);
        Assert.Equal(LayoutPresetKind.Single, single.EffectivePreset);
        Assert.Equal(1, single.EffectivePaneCount);
        Assert.Single(single.Partition.Panes);

        // Returning to 1920x1080 restores full QuadGrid automatically.
        LayoutDegradationResult restored = LayoutGeometryEngine.ResolveWithDegradation(
            wide, LayoutPresetKind.QuadGrid, minima, 0.5, 0.5, dividerPx: 4);
        Assert.False(restored.IsDegraded);
        Assert.Equal(LayoutPresetKind.QuadGrid, restored.EffectivePreset);
        Assert.Equal(4, restored.EffectivePaneCount);
    }

    [Theory]
    [InlineData(LayoutPresetKind.TripleMainLeft, 96u)]
    [InlineData(LayoutPresetKind.TripleMainTop, 120u)]
    [InlineData(LayoutPresetKind.TripleColumns, 144u)]
    [InlineData(LayoutPresetKind.QuadGrid, 192u)]
    public void MultiPanePresets_WithNegativeOriginAndPerMonitorDpi_HaveZeroOverlapAndExactBounds(
        LayoutPresetKind preset, uint dpi)
    {
        int dividerPx = LayoutGeometryEngine.ScaleDividerDipToPhysicalPx(4, dpi);
        var content = new NativeMethods.RECT
        {
            left = -2560,
            top = -400,
            right = -2560 + 1800,
            bottom = -400 + 1000,
        };

        LayoutPartitionResult result = LayoutGeometryEngine.Partition(content, preset, 0.5, 0.5, dividerPx);
        Assert.Equal(LayoutGeometryEngine.SlotCount(preset), result.Panes.Length);
        Assert.NotEmpty(result.Dividers);
        AssertNonOverlappingWithinBounds(content, result.Panes);
    }

    [Fact]
    public void SelectVisibleSlots_AlwaysRetainsFocusedSlotUnderDegradation()
    {
        Assert.Equal(new[] { 0, 1 }, LayoutGeometryEngine.SelectVisibleSlots(4, 2, focusedSlotIndex: 0));
        Assert.Equal(new[] { 0, 1 }, LayoutGeometryEngine.SelectVisibleSlots(4, 2, focusedSlotIndex: 1));
        Assert.Equal(new[] { 0, 2 }, LayoutGeometryEngine.SelectVisibleSlots(4, 2, focusedSlotIndex: 2));
        Assert.Equal(new[] { 0, 3 }, LayoutGeometryEngine.SelectVisibleSlots(4, 2, focusedSlotIndex: 3));
        Assert.Equal(new[] { 3 }, LayoutGeometryEngine.SelectVisibleSlots(4, 1, focusedSlotIndex: 3));
    }

    [Fact]
    public void TabNavigationPolicy_CyclesForwardAndBackwardAcrossThreeAndFourPresentedPanes()
    {
        var a = Guest(1);
        var b = Guest(2);
        var c = Guest(3);
        var d = Guest(4);
        var e = Guest(5);
        var allTabs = new[] { a, b, c, d, e };

        // 3-pane [A, B, C]: Ctrl+Shift+Tab from A wraps to C (spec scenario).
        var triple = new[] { a, b, c };
        var backFromA = TabNavigationPolicy.ResolveCtrlTab(allTabs, a, backward: true, compositePresented: true, triple, compositeForeground: a);
        Assert.Equal(TabNavigationPolicy.NavigationKind.FocusSplitMember, backFromA.Kind);
        Assert.Same(c, backFromA.Target);

        var fwdFromA = TabNavigationPolicy.ResolveCtrlTab(allTabs, a, backward: false, compositePresented: true, triple, compositeForeground: a);
        Assert.Equal(TabNavigationPolicy.NavigationKind.FocusSplitMember, fwdFromA.Kind);
        Assert.Same(b, fwdFromA.Target);

        var fwdFromC = TabNavigationPolicy.ResolveCtrlTab(allTabs, c, backward: false, compositePresented: true, triple, compositeForeground: c);
        Assert.Same(a, fwdFromC.Target);

        // 4-pane [A, B, C, D]
        var quad = new[] { a, b, c, d };
        var backFromQuadA = TabNavigationPolicy.ResolveCtrlTab(allTabs, a, backward: true, compositePresented: true, quad, compositeForeground: a);
        Assert.Same(d, backFromQuadA.Target);
        var fwdFromQuadB = TabNavigationPolicy.ResolveCtrlTab(allTabs, b, backward: false, compositePresented: true, quad, compositeForeground: b);
        Assert.Same(c, fwdFromQuadB.Target);

        // Temporarily maximized (compositePresented: false) falls back to ordinary tab cycling.
        var ordinary = TabNavigationPolicy.ResolveCtrlTab(allTabs, d, backward: false, compositePresented: false, new[] { d }, compositeForeground: d);
        Assert.Equal(TabNavigationPolicy.NavigationKind.ActivateTab, ordinary.Kind);
        Assert.Same(e, ordinary.Target);
    }

    [Fact]
    public void WorkspaceLayoutPolicy_EnforcesExclusiveSingleLiveOwnerAndPreservesDisjointComposites()
    {
        WorkspaceLayoutState state = WorkspaceLayoutPolicy.Empty();
        state = WorkspaceLayoutPolicy.DefineComposite(
            state, LayoutPresetKind.DualColumns, new[] { "A", "B" }, "A", primaryRatio: 0.65, preserveDisjointComposites: true);
        state = WorkspaceLayoutPolicy.DefineComposite(
            state, LayoutPresetKind.DualRows, new[] { "C", "D" }, "C", primaryRatio: 0.35, preserveDisjointComposites: true);

        Assert.Equal(2, state.Composites.Count);
        Assert.True(WorkspaceLayoutPolicy.ValidateSingleOwnerInvariant(state.Composites));

        // Selecting non-member E suspends [C/D] while preserving both composites dormant.
        state = WorkspaceLayoutPolicy.SelectNonMember(state, "E");
        Assert.False(state.IsAnyCompositePresented);
        Assert.Equal("E", state.ActiveGuest);
        Assert.Equal(2, state.Composites.Count);

        // Selecting A resumes [A|B] with exact ratio 0.65 while [C/D] remains dormant.
        state = WorkspaceLayoutPolicy.SelectMember(state, "A");
        Assert.True(state.IsAnyCompositePresented);
        Assert.Equal(LayoutPresetKind.DualColumns, state.PresentedComposite!.Preset);
        Assert.Equal(0.65, state.PresentedComposite.PrimaryRatio, 6);
        Assert.Equal("A", state.ActiveGuest);

        // Creating a new composite claiming A dissolves [A|B] so A never has two owners.
        state = WorkspaceLayoutPolicy.DefineComposite(
            state, LayoutPresetKind.DualColumns, new[] { "A", "E" }, "A", preserveDisjointComposites: true);
        Assert.Equal(2, state.Composites.Count);
        Assert.True(WorkspaceLayoutPolicy.ValidateSingleOwnerInvariant(state.Composites));
        Assert.Null(state.FindCompositeForMember("B"));
        Assert.NotNull(state.FindCompositeForMember("C"));
    }

    [Fact]
    public void SplitPresentationController_MultipleDisjointCompositesSwitchAndPersistExactArrangements()
    {
        var ops = new RecordingOps();
        var controller = new SplitPresentationController(ops, _ => true);
        var a = Guest(1);
        var b = Guest(2);
        var c = Guest(3);
        var d = Guest(4);
        var e = Guest(5);

        Assert.True(controller.DefineComposite(
            LayoutPresetKind.DualColumns, new[] { a, b }, focusedMember: a,
            preserveDisjointComposites: true, primaryRatio: 0.65, dividerThicknessDip: 4).Committed);
        Assert.True(controller.DefineComposite(
            LayoutPresetKind.DualRows, new[] { c, d }, focusedMember: c,
            preserveDisjointComposites: true, primaryRatio: 0.35, dividerThicknessDip: 0).Committed);

        Assert.Equal(2, controller.Composites.Count);
        Assert.True(controller.IsPresented);
        Assert.Equal(LayoutPresetKind.DualRows, controller.Preset);
        Assert.Equal(0.35, controller.PrimaryRatio, 6);
        Assert.Equal(0, controller.DividerThicknessDip);
        // Switching to [C/D] hid [A|B] journal-safely.
        Assert.Contains(a, ops.Hidden);
        Assert.Contains(b, ops.Hidden);

        // Select ordinary tab E -> suspends [C/D], both composites remain dormant.
        ops.Hidden.Clear();
        Assert.True(controller.SuspendForGuest(e));
        Assert.False(controller.IsPresented);
        Assert.Same(e, controller.Foreground);
        Assert.Equal(2, controller.Composites.Count);
        Assert.Contains(c, ops.Hidden);
        Assert.Contains(d, ops.Hidden);

        // Click A -> resumes [A|B] with exact saved preset/ratio/divider.
        ops.Hidden.Clear();
        Assert.True(controller.ResumeMember(a, currentSingleGuest: e));
        Assert.True(controller.IsPresented);
        Assert.Same(a, controller.Foreground);
        Assert.Equal(LayoutPresetKind.DualColumns, controller.Preset);
        Assert.Equal(0.65, controller.PrimaryRatio, 6);
        Assert.Equal(4, controller.DividerThicknessDip);
        Assert.True(controller.IsMemberPresented(a));
        Assert.True(controller.IsMemberPresented(b));
        Assert.False(controller.IsMemberPresented(c));
        Assert.Contains(e, ops.Hidden);

        // Direct switch from presented [A|B] to dormant [C/D] hides A & B and restores [C/D].
        ops.Hidden.Clear();
        Assert.True(controller.ResumeMember(d));
        Assert.True(controller.IsPresented);
        Assert.Same(d, controller.Foreground);
        Assert.Equal(LayoutPresetKind.DualRows, controller.Preset);
        Assert.Equal(0.35, controller.PrimaryRatio, 6);
        Assert.Contains(a, ops.Hidden);
        Assert.Contains(b, ops.Hidden);
    }

    [Fact]
    public void SplitPresentationController_TemporaryPaneMaximizeAndRestore_PreservesComposite()
    {
        var ops = new RecordingOps();
        var controller = new SplitPresentationController(ops, _ => true);
        var a = Guest(1);
        var b = Guest(2);
        var c = Guest(3);

        Assert.True(controller.DefineComposite(
            LayoutPresetKind.TripleMainLeft, new[] { a, b, c }, focusedMember: b, primaryRatio: 0.6).Committed);
        Assert.Equal(3, controller.PresentedMembers.Count);

        // Temporary maximize B hides A and C without destroying the 3-pane composite.
        Assert.True(controller.ToggleTemporaryMaximize(b));
        Assert.True(controller.IsTemporarilyMaximized);
        Assert.Same(b, controller.TemporarilyMaximizedMember);
        Assert.Single(controller.PresentedMembers);
        Assert.Same(b, controller.PresentedMembers[0]);
        Assert.True(controller.IsMemberPresented(b));
        Assert.False(controller.IsMemberPresented(a));
        Assert.False(controller.IsMemberPresented(c));
        Assert.Contains(a, ops.Hidden);
        Assert.Contains(c, ops.Hidden);

        // Fail-closed test: if sibling hide returns RecoveryPending, maximize does not commit.
        Assert.True(controller.RestoreTemporaryMaximize());
        Assert.False(controller.IsTemporarilyMaximized);
        Assert.Equal(3, controller.PresentedMembers.Count);
        Assert.Equal(LayoutPresetKind.TripleMainLeft, controller.Preset);
        Assert.Equal(0.6, controller.PrimaryRatio, 6);

        ops.HideBehavior = w => ReferenceEquals(w, c) ? WindowHideOutcome.RecoveryPending : WindowHideOutcome.Hidden;
        Assert.False(controller.ToggleTemporaryMaximize(a));
        Assert.False(controller.IsTemporarilyMaximized);
    }

    [Fact]
    public void SplitPresentationController_FourAndThreePaneMemberRemovalStepsDownGracefully()
    {
        var controller = new SplitPresentationController(new RecordingOps(), _ => true);
        var a = Guest(1);
        var b = Guest(2);
        var c = Guest(3);
        var d = Guest(4);

        Assert.True(controller.DefineComposite(LayoutPresetKind.QuadGrid, new[] { a, b, c, d }, focusedMember: a).Committed);
        Assert.Equal(4, controller.PresentedMembers.Count);

        // Removing D steps 4 -> 3 (TripleMainLeft).
        controller.HandleMemberRemoved(d);
        Assert.True(controller.IsPresented);
        Assert.Equal(LayoutPresetKind.TripleMainLeft, controller.Preset);
        Assert.Equal(3, controller.PresentedMembers.Count);

        // Removing C steps 3 -> 2 (DualColumns).
        controller.HandleMemberRemoved(c);
        Assert.True(controller.IsPresented);
        Assert.Equal(LayoutPresetKind.DualColumns, controller.Preset);
        Assert.Equal(2, controller.PresentedMembers.Count);

        // Removing A from 2-pane dissolves composite and promotes B.
        CapturedWindow? survivor = controller.HandleMemberRemoved(a);
        Assert.Same(b, survivor);
        Assert.False(controller.IsRelationshipDefined);
        Assert.False(controller.IsPresented);
    }

    [Fact]
    public void StateV3Persistence_RoundTripsMultipleDisjointCompositesAndSanitizesOverlap()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock_T5_5BC_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string statePath = Path.Combine(tempDir, "state.json");
            var log = new LoggingService(Path.Combine(tempDir, "test.log"));
            var persistence = new PersistenceService(log, statePath);

            var a = Guest(1);
            var b = Guest(2);
            var c = Guest(3);
            var d = Guest(4);
            var e = Guest(5);

            var controller = new SplitPresentationController();
            Assert.True(controller.DefineComposite(
                LayoutPresetKind.TripleMainLeft, new[] { a, b, c }, a,
                preserveDisjointComposites: true, primaryRatio: 0.6, secondaryRatio: 0.4, dividerThicknessDip: 4).Committed);
            Assert.True(controller.DefineComposite(
                LayoutPresetKind.DualRows, new[] { d, e }, d,
                preserveDisjointComposites: true, primaryRatio: 0.7, dividerThicknessDip: 0).Committed);

            var group = new Group { Name = "MultiComposite" };
            foreach (var w in new[] { a, b, c, d, e })
                group.Members.Add(w);
            group.PersistedLayout = ContainerWindow.BuildPersistedLayoutState(controller);

            persistence.Save(new[] { group });

            var loader = new PersistenceService(log, statePath);
            var restored = loader.Load();
            Assert.Single(restored);
            var composites = LayoutPersistenceMapper.ResolveComposites(restored[0].PersistedLayout);
            Assert.Equal(2, composites.Count);
            Assert.Equal(nameof(LayoutPresetKind.TripleMainLeft), composites[0].Preset);
            Assert.Equal(new[] { a.TabId, b.TabId, c.TabId }, composites[0].MemberTabIds);
            Assert.Equal(0.6, composites[0].PrimaryRatio, 6);
            Assert.Equal(0.4, composites[0].SecondaryRatio, 6);
            Assert.Equal(nameof(LayoutPresetKind.DualRows), composites[1].Preset);
            Assert.Equal(new[] { d.TabId, e.TabId }, composites[1].MemberTabIds);
            Assert.Equal(0.7, composites[1].PrimaryRatio, 6);
            Assert.Equal(0, composites[1].DividerThicknessDip);

            // Corrupt/overlapping composite sharing a.TabId is rejected by single-owner sanitization.
            restored[0].PersistedLayout!.Composites.Add(new PersistedCompositeLayout
            {
                CompositeId = Guid.NewGuid(),
                Preset = nameof(LayoutPresetKind.DualColumns),
                MemberTabIds = new List<Guid> { a.TabId, Guid.NewGuid() },
            });
            var sanitized = LayoutPersistenceMapper.ResolveComposites(restored[0].PersistedLayout);
            Assert.Equal(2, sanitized.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SplitAffordancePolicy_ControllerProjectionExposesPresetsMaximizeAndMultiCompositeActions()
    {
        var controller = new SplitPresentationController();
        var a = Guest(1);
        var b = Guest(2);
        var c = Guest(3);
        var d = Guest(4);
        var e = Guest(5);
        var f = Guest(6);
        var tabs = new[] { a, b, c, d, e, f };

        Assert.True(controller.DefineComposite(LayoutPresetKind.DualColumns, new[] { a, b }, a, preserveDisjointComposites: true).Committed);
        Assert.True(controller.DefineComposite(LayoutPresetKind.TripleMainLeft, new[] { c, d, e }, c, preserveDisjointComposites: true).Committed);

        // Currently presented: [C | (D / E)], dormant: [A | B], ungrouped: F.
        SplitAffordanceMenuState state = SplitAffordancePolicy.Build(tabs, c, controller);
        Assert.True(state.IsEnabled);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.FocusLeft && ReferenceEquals(x.Target, c));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.FocusRight && ReferenceEquals(x.Target, d));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.FocusSlot && ReferenceEquals(x.Target, e) && x.SlotIndex == 2);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.ToggleMaximizePane && ReferenceEquals(x.Target, c));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.ApplyPreset && x.Preset == LayoutPresetKind.QuadGrid);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.ResumeComposite && ReferenceEquals(x.Target, a));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.EndComposite);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.EndRelationship);

        // Every projected action validates as current, and becomes stale if its target leaves.
        foreach (SplitAffordanceAction action in state.Actions)
            Assert.True(SplitAffordancePolicy.IsActionCurrent(action, tabs, controller));

        var focusSlot3 = state.Actions.First(x => x.Kind == SplitAffordanceActionKind.FocusSlot);
        Assert.False(SplitAffordancePolicy.IsActionCurrent(focusSlot3, new[] { a, b, c, d, f }, controller));
    }

    [Fact]
    public void GroupViewModel_ProjectsMultipleDisjointCompositesAndEnforcesExclusiveOwnership()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock_GVM_5C_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var log = new LoggingService(Path.Combine(tempDir, "test.log"));
            var icons = new IconService(log, _ => null);
            var shepherd = new WindowShepherdService(log, Path.Combine(tempDir, "journal.json"));
            var manager = new GroupManager(shepherd, new PersistenceService(log, Path.Combine(tempDir, "state.json")), log);
            var group = new Group { Name = "Multi" };
            for (int i = 1; i <= 6; i++)
                group.Members.Add(Guest(i));

            var vm = new GroupViewModel(group, manager, icons, log);
            try
            {
                TabViewModel[] t = vm.Tabs.ToArray();
                vm.SetSplitComposites(new (Guid, LayoutPresetKind, IReadOnlyList<TabViewModel>)[]
                {
                    (Guid.NewGuid(), LayoutPresetKind.DualColumns, new[] { t[0], t[1] }),
                    (Guid.NewGuid(), LayoutPresetKind.TripleMainLeft, new[] { t[2], t[3], t[4] }),
                    // Overlapping composite referencing t[0] must be rejected!
                    (Guid.NewGuid(), LayoutPresetKind.DualColumns, new[] { t[0], t[5] }),
                });

                Assert.Equal(2, vm.SplitComposites.Count);
                Assert.Equal(3, vm.DisplayTabs.Count); // [0|1], [2|3|4], 5
                var first = Assert.IsType<SplitCompositeViewModel>(vm.DisplayTabs[0]);
                var second = Assert.IsType<SplitCompositeViewModel>(vm.DisplayTabs[1]);
                Assert.Same(t[5], vm.DisplayTabs[2]);

                Assert.False(first.HasThird);
                Assert.True(second.HasThird);
                Assert.False(second.HasFourth);
                Assert.Equal("SplitCompositeItem", second.AutomationId);
                Assert.Contains("3 panes", second.AutomationName, StringComparison.Ordinal);

                vm.SetActiveTab(t[4]);
                Assert.False(first.IsActive);
                Assert.True(second.IsActive);
                Assert.True(second.ThirdIsActive);
            }
            finally
            {
                vm.Detach();
                log.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GuestPresentationDriftPolicy_EvaluateLayout_DetectsDriftAcrossFourPanes()
    {
        var r0 = new NativeMethods.RECT { left = 0, top = 0, right = 500, bottom = 400 };
        var r1 = new NativeMethods.RECT { left = 500, top = 0, right = 1000, bottom = 400 };
        var r2 = new NativeMethods.RECT { left = 0, top = 400, right = 500, bottom = 800 };
        var r3 = new NativeMethods.RECT { left = 500, top = 400, right = 1000, bottom = 800 };
        var drifted = new NativeMethods.RECT { left = 520, top = 420, right = 1020, bottom = 820 };

        ReadOnlySpan<GuestPresentationDriftPolicy.GuestDriftInput> clean = stackalloc[]
        {
            new GuestPresentationDriftPolicy.GuestDriftInput(r0, r0, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r1, r1, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r2, r2, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r3, r3, false, false, true),
        };
        Assert.False(GuestPresentationDriftPolicy.EvaluateLayout(clean, shouldBeVisible: true));

        ReadOnlySpan<GuestPresentationDriftPolicy.GuestDriftInput> fourthDrifted = stackalloc[]
        {
            new GuestPresentationDriftPolicy.GuestDriftInput(r0, r0, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r1, r1, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r2, r2, false, false, true),
            new GuestPresentationDriftPolicy.GuestDriftInput(r3, drifted, false, false, true),
        };
        Assert.True(GuestPresentationDriftPolicy.EvaluateLayout(fourthDrifted, shouldBeVisible: true));
    }

    [Fact]
    public void MultiPaneAndMultiCompositeTabStrip_RendersOffScreenWithZeroBindingErrors()
    {
        StaDispatcherFixture.Run(_ =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "TabDock_Render_5BC_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var bindingErrors = new List<string>();
            var listener = new BindingErrorListener(bindingErrors);
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

            try
            {
                var log = new LoggingService(Path.Combine(tempDir, "render.log"));
                var icons = new IconService(log, _ => null);
                var shepherd = new WindowShepherdService(log, Path.Combine(tempDir, "journal.json"));
                var manager = new GroupManager(shepherd, new PersistenceService(log, Path.Combine(tempDir, "state.json")), log);
                var group = new Group { Name = "Adaptive Studio" };
                for (int i = 1; i <= 6; i++)
                    group.Members.Add(Guest(i));

                var vm = new GroupViewModel(group, manager, icons, log);
                try
                {
                    TabViewModel[] tabs = vm.Tabs.ToArray();
                    vm.SetSplitComposites(new (Guid, LayoutPresetKind, IReadOnlyList<TabViewModel>)[]
                    {
                        (Guid.NewGuid(), LayoutPresetKind.TripleMainLeft, new[] { tabs[0], tabs[1], tabs[2] }),
                        (Guid.NewGuid(), LayoutPresetKind.DualRows, new[] { tabs[3], tabs[4] }),
                    });
                    vm.SetActiveTab(tabs[1]);

                    FrameworkElement layout = FrontendInteractionRegressionTests.LoadLayout(@"Views\ContainerWindow.xaml");
                    layout.DataContext = vm;

                    foreach (var (w, h, suffix) in new[] { (420.0, 300.0, "420x300"), (980.0, 640.0, "980x640") })
                    {
                        layout.Width = w;
                        layout.Height = h;
                        layout.Measure(new Size(w, h));
                        layout.Arrange(new Rect(0, 0, w, h));
                        layout.UpdateLayout();
                        FrontendInteractionRegressionTests.RenderIfRequested(layout, $"t5-5bc-multi-composite-{suffix}");
                    }

                    Assert.Empty(bindingErrors);
                }
                finally
                {
                    vm.Detach();
                    log.Dispose();
                }
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });
    }

    private sealed class BindingErrorListener : TraceListener
    {
        private readonly List<string> _errors;
        public BindingErrorListener(List<string> errors) => _errors = errors;
        public override void Write(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                _errors.Add(message);
        }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                _errors.Add(message);
        }
    }

    private static void AssertNonOverlappingWithinBounds(NativeMethods.RECT bounds, NativeMethods.RECT[] panes)
    {
        for (int i = 0; i < panes.Length; i++)
        {
            NativeMethods.RECT a = panes[i];
            Assert.True(a.left >= bounds.left && a.top >= bounds.top && a.right <= bounds.right && a.bottom <= bounds.bottom,
                $"Pane {i} ({a.left},{a.top},{a.right},{a.bottom}) out of bounds ({bounds.left},{bounds.top},{bounds.right},{bounds.bottom})");
            Assert.True(a.Width > 0 && a.Height > 0, $"Pane {i} has non-positive size {a.Width}x{a.Height}");

            for (int j = i + 1; j < panes.Length; j++)
            {
                NativeMethods.RECT b = panes[j];
                bool overlapsX = a.left < b.right && b.left < a.right;
                bool overlapsY = a.top < b.bottom && b.top < a.bottom;
                Assert.False(overlapsX && overlapsY, $"Pane {i} overlaps pane {j}");
            }
        }
    }

    [Fact]
    public void ResumeMember_OnDormantCompositeWithPriorTemporaryMaximize_ClearsMaximizeAndPresentsClickedSibling()
    {
        var ops = new RecordingOps();
        var controller = new SplitPresentationController(ops, _ => true);
        CapturedWindow a = Guest(101);
        CapturedWindow b = Guest(102);
        CapturedWindow c = Guest(103);
        CapturedWindow d = Guest(104);

        SplitTransitionResult defined = controller.DefineComposite(
            LayoutPresetKind.TripleMainLeft,
            new[] { a, b, c },
            focusedMember: a);
        Assert.True(defined.Committed);

        // Temporarily maximize slot 0 (a), then suspend the composite for non-member d.
        Assert.True(controller.ToggleTemporaryMaximize(a));
        Assert.True(controller.IsTemporarilyMaximized);
        Assert.Same(a, controller.TemporarilyMaximizedMember);

        Assert.True(controller.SuspendForGuest(d));
        Assert.False(controller.IsPresented);

        // Resuming the dormant composite by clicking sibling b must clear the
        // stale temporary-maximize state so b is presented and foregrounded cleanly.
        bool resumed = controller.ResumeMember(b, currentSingleGuest: d);
        Assert.True(resumed);
        Assert.True(controller.IsPresented);
        Assert.False(controller.IsTemporarilyMaximized);
        Assert.Null(controller.TemporarilyMaximizedMember);
        Assert.Same(b, controller.Foreground);
        Assert.Equal(3, controller.PresentedMembers.Count);
        Assert.True(controller.IsPresentedMember(a));
        Assert.True(controller.IsPresentedMember(b));
        Assert.True(controller.IsPresentedMember(c));
    }

    [Fact]
    public void ResolveCtrlTab_WhenTemporarilyMaximizedWithInterleavedNonMember_AdvancesToSiblingCompositeMember()
    {
        var ops = new RecordingOps();
        var controller = new SplitPresentationController(ops, _ => true);
        CapturedWindow a = Guest(111);
        CapturedWindow x = Guest(112); // Interleaved non-member tab right after a in _viewModel.Tabs
        CapturedWindow b = Guest(113);
        CapturedWindow c = Guest(114);

        Assert.True(controller.DefineComposite(
            LayoutPresetKind.TripleMainLeft,
            new[] { a, b, c },
            focusedMember: a).Committed);
        Assert.True(controller.ToggleTemporaryMaximize(a));
        Assert.True(controller.IsTemporarilyMaximized);

        CapturedWindow[] tabsInOrder = { a, x, b, c };

        // Forward Ctrl+Tab while temporarily maximized must advance to sibling b via FocusSplitMember
        // rather than routing ActivateTab to interleaved non-member x (which would deadlock).
        TabNavigationPolicy.Decision forward = TabNavigationPolicy.ResolveCtrlTab(
            tabsInOrder,
            activeTab: a,
            backward: false,
            compositePresented: controller.IsPresented,
            presentedCompositeMembers: controller.PresentedComposite?.Members,
            compositeForeground: controller.Foreground);
        Assert.Equal(TabNavigationPolicy.NavigationKind.FocusSplitMember, forward.Kind);
        Assert.Same(b, forward.Target);

        // Backward Ctrl+Shift+Tab wraps cleanly to sibling c.
        TabNavigationPolicy.Decision backward = TabNavigationPolicy.ResolveCtrlTab(
            tabsInOrder,
            activeTab: a,
            backward: true,
            compositePresented: controller.IsPresented,
            presentedCompositeMembers: controller.PresentedComposite?.Members,
            compositeForeground: controller.Foreground);
        Assert.Equal(TabNavigationPolicy.NavigationKind.FocusSplitMember, backward.Kind);
        Assert.Same(c, backward.Target);
    }

    [Fact]
    public void QuadGrid_FirstDivider_IsHorizontal_AndComputesRatioAlongYAxisUpdatingSecondaryRatio()
    {
        Assert.True(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.QuadGrid));
        Assert.True(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.DualRows));
        Assert.True(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.TripleMainTop));
        Assert.False(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.DualColumns));
        Assert.False(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.TripleMainLeft));
        Assert.False(LayoutGeometryEngine.IsFirstDividerHorizontal(LayoutPresetKind.TripleColumns));

        var content = new NativeMethods.RECT { left = 0, top = 0, right = 1600, bottom = 1000 };
        LayoutPartitionResult partition = LayoutGeometryEngine.Partition(
            content, LayoutPresetKind.QuadGrid, primaryRatio: 0.5, secondaryRatio: 0.5, dividerPx: 4);
        Assert.NotEmpty(partition.Dividers);
        Assert.True(partition.Dividers[0].Width > partition.Dividers[0].Height,
            "QuadGrid Dividers[0] must be horizontal.");

        // Moving X while holding Y constant must not change the computed QuadGrid divider ratio.
        double ratioAtLeftX = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.QuadGrid, cursorScreenX: 100, cursorScreenY: 700, firstMinPx: 200, secondMinPx: 200, dividerPx: 4);
        double ratioAtRightX = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.QuadGrid, cursorScreenX: 1500, cursorScreenY: 700, firstMinPx: 200, secondMinPx: 200, dividerPx: 4);
        Assert.Equal(ratioAtLeftX, ratioAtRightX, precision: 6);
        Assert.InRange(ratioAtLeftX, 0.68, 0.72);

        // Row minima must clamp extreme Y cursor positions.
        double clampedTop = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.QuadGrid, cursorScreenX: 800, cursorScreenY: 50, firstMinPx: 300, secondMinPx: 200, dividerPx: 4);
        Assert.True(clampedTop >= 0.30, $"Expected top row minimum clamp >= 0.30, got {clampedTop}");

        // Applying SecondaryRatio moves QuadGrid Dividers[0] vertically.
        var ops = new RecordingOps();
        var controller = new SplitPresentationController(ops, _ => true);
        Assert.True(controller.DefineComposite(
            LayoutPresetKind.QuadGrid,
            new[] { Guest(121), Guest(122), Guest(123), Guest(124) }).Committed);
        Assert.True(controller.SetSecondaryRatio(ratioAtLeftX));
        Assert.Equal(ratioAtLeftX, controller.SecondaryRatio, precision: 6);

        LayoutPartitionResult resized = LayoutGeometryEngine.Partition(
            content, LayoutPresetKind.QuadGrid, controller.PrimaryRatio, controller.SecondaryRatio, dividerPx: 4);
        Assert.True(resized.Dividers[0].top > partition.Dividers[0].top,
            "Increasing QuadGrid SecondaryRatio must move horizontal Dividers[0] downward.");
    }

    [Fact]
    public void ContainerWindow_SplitRemediationContracts_EnforceAllPresentedMembersFailClosedAndGuards()
    {
        string root = FindRepoRoot();
        string mainSource = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.xaml.cs"));
        string splitSource = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.Split.cs"));

        // 1. ContainerWindow_StateChanged minimizes all PresentedMembers, not hardcoded Left/Right.
        string stateChanged = ExtractMethodBody(mainSource, "private void ContainerWindow_StateChanged");
        Assert.Contains("foreach (CapturedWindow member in _splitController.PresentedMembers)", stateChanged);
        Assert.DoesNotContain("_shepherd.Hide(_splitController.Left!)", stateChanged);
        Assert.DoesNotContain("_shepherd.Hide(_splitController.Right!)", stateChanged);

        // 2. LayoutSplitPanes degradation hide fails closed on RecoveryPending.
        string layoutSplitPanes = ExtractMethodBody(mainSource, "private void LayoutSplitPanes");
        Assert.Contains("if (hideOutcome == WindowHideOutcome.RecoveryPending)", layoutSplitPanes);
        Assert.Contains("HideSplitDividerPopup();", layoutSplitPanes);

        // 3. ContextMenu popup z-order pairing uses GetOrderedPresentedSplitMembers() + multi-pane overload.
        int popupAnchorIdx = mainSource.IndexOf("popup HWND unavailable at Opened", StringComparison.Ordinal);
        Assert.True(popupAnchorIdx > 0);
        string popupBlock = mainSource.Substring(popupAnchorIdx, Math.Min(900, mainSource.Length - popupAnchorIdx));
        Assert.Contains("GetOrderedPresentedSplitMembers()", popupBlock);
        Assert.Contains("_shepherd.PairGuestsBelowPopup(_containerHwnd, popupHwnd, ordered)", popupBlock);

        // 4. NavigateTabs passes PresentedComposite?.Members even when temporarily maximized.
        string navigateTabs = ExtractMethodBody(mainSource, "internal bool NavigateTabs");
        Assert.Contains("compositePresented: IsSplitPresented,", navigateTabs);
        Assert.Contains("_splitController.PresentedComposite?.Members", navigateTabs);

        // 5. Drift / minimize / move-size handlers guard on IsPresentedMember, not IsSplitMember.
        string restoreMinimized = ExtractMethodBody(mainSource, "public void RestoreMinimizedWindow");
        Assert.Contains("_splitController.IsPresentedMember(window)", restoreMinimized);
        Assert.DoesNotContain("IsSplitMember(window)", restoreMinimized);

        string noteMoveSize = ExtractMethodBody(mainSource, "public void NoteGuestMoveSize");
        Assert.Contains("_splitController.IsPresentedMember(window)", noteMoveSize);
        Assert.DoesNotContain("IsSplitMember(window)", noteMoveSize);

        string reconcileDrift = ExtractMethodBody(mainSource, "public void ReconcilePresentationDrift");
        Assert.Contains("_splitController.IsPresentedMember(window)", reconcileDrift);
        Assert.DoesNotContain("IsSplitMember(window)", reconcileDrift);

        // 6. QuadGrid divider cursor and SecondaryRatio routing in ContainerWindow.Split.cs.
        string syncDivider = ExtractMethodBody(splitSource, "private void SyncSplitDividerPopup");
        Assert.Contains("LayoutGeometryEngine.IsFirstDividerHorizontal", syncDivider);

        string applyRatio = ExtractMethodBody(splitSource, "private bool ApplySplitRatio");
        Assert.Contains("LayoutPresetKind.QuadGrid", applyRatio);
        Assert.Contains("_splitController.SetSecondaryRatio(clamped)", applyRatio);
    }

    private static string ExtractMethodBody(string source, string signaturePrefix)
    {
        int start = source.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method '{signaturePrefix}' not found.");
        int braceStart = source.IndexOf('{', start);
        Assert.True(braceStart >= 0, $"Opening brace for '{signaturePrefix}' not found.");
        int depth = 0;
        for (int i = braceStart; i < source.Length; i++)
        {
            if (source[i] == '{')
                depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException($"Unbalanced braces in '{signaturePrefix}'.");
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TabDock.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate TabDock.sln above test output directory.");
    }
}
