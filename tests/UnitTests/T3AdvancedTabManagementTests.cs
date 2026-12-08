using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using TabDock.ViewModels;
using TabDock.Views;
using Xunit;

namespace TabDock.UnitTests;

public sealed class T3AdvancedTabManagementTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TabDock.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate TabDock.sln");
    }

    private sealed class WorkspaceFixture : IDisposable
    {
        public string Root { get; }
        public LoggingService Log { get; }
        public PersistenceService Persistence { get; }
        public ShepherdFakeReleaseApi ReleaseApi { get; }
        public ShepherdFakeIdentityApi RootIdentity { get; }
        public Dictionary<IntPtr, ShepherdFakeIdentityApi> IdentityByHwnd { get; } = new();
        public WindowShepherdService Shepherd { get; }
        public GroupManager Manager { get; }
        public IconService Icons { get; }

        public WorkspaceFixture(int memberCount = 4)
        {
            Root = Path.Combine(Path.GetTempPath(), "TabDock-T3Tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Log = new LoggingService(Path.Combine(Root, "TabDock.log"));
            Persistence = new PersistenceService(Log, Path.Combine(Root, "state.json"));
            ReleaseApi = new ShepherdFakeReleaseApi();
            Icons = new IconService(Log, _ => null);

            string journalPath = Path.Combine(Root, "hidden-windows.json");
            var entries = new List<HiddenWindowEntry>();
            var members = new List<CapturedWindow>();
            ShepherdFakeIdentityApi? rootIdentity = null;

            for (int i = 0; i < memberCount; i++)
            {
                long hwnd = 0x5000 + i + 1;
                uint pid = (uint)(200 + i);
                long start = 1000L * (i + 1);
                long token = 9000L + i + 1;
                CapturedWindow cw = ReleaseTestFixture.CapturedWindowFor(hwnd, pid, token, start);
                cw.OriginalTitle = $"Window {i}";
                members.Add(cw);
                entries.Add(ReleaseTestFixture.JournalEntryFor(cw));
                ShepherdFakeIdentityApi id = ShepherdFakeIdentityApi.For(hwnd, pid, start, token);
                IdentityByHwnd[cw.Hwnd] = id;
                if (rootIdentity == null) rootIdentity = id; else rootIdentity.Add(id);
            }

            RootIdentity = rootIdentity!;
            Shepherd = new WindowShepherdService(Log, journalPath, RootIdentity, new FakeMonitorDpiProbe(), ReleaseApi);
            var journalFile = new HiddenWindowJournalFile { Version = 3, Entries = entries };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journalFile, TabDockJsonContext.Default.HiddenWindowJournalFile));
            foreach (CapturedWindow cw in members)
                Shepherd.BindCapturedWindowForTesting(cw);

            Manager = new GroupManager(Shepherd, Persistence, Log);
            InitialMembers = members;
        }

        public List<CapturedWindow> InitialMembers { get; }

        public void Dispose()
        {
            Log.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Task 1.1: Custom Tab Labels, Pinning & Active-Preserving MoveTab
    // =========================================================================

    [Fact]
    public void SetTabCustomLabel_TrimsPersistsOverridesLiveTitleAndUpdatesSplitAutomationName()
    {
        using var fx = new WorkspaceFixture(2);
        var group = new Group { Name = "Work" };
        group.Members.Add(fx.InitialMembers[0]);
        group.Members.Add(fx.InitialMembers[1]);
        fx.Manager.Groups.Add(group);

        var vm = new GroupViewModel(group, fx.Manager, fx.Icons, fx.Log);
        var split = new SplitCompositeViewModel(vm.Tabs[0], vm.Tabs[1]);

        bool changed = fx.Manager.SetTabCustomLabel(group, fx.InitialMembers[0], "  API Server  ");
        Assert.True(changed);
        Assert.Equal("API Server", fx.InitialMembers[0].CustomLabel);
        Assert.Equal("API Server", vm.Tabs[0].Title);
        Assert.True(vm.Tabs[0].HasCustomLabel);
        Assert.Equal("Pop out API Server", vm.Tabs[0].CloseButtonAutomationName);
        Assert.Contains("API Server", split.AutomationName, StringComparison.Ordinal);

        // Persisted immediately to state.json
        var reloaded = fx.Persistence.Load();
        Assert.Single(reloaded);
        Assert.Equal("API Server", reloaded[0].PersistedTabs[0].CustomLabel);

        // Simulated EVENT_OBJECT_NAMECHANGE updates OriginalTitle but CustomLabel overrides it
        fx.InitialMembers[0].OriginalTitle = "Live Native Title";
        vm.Tabs[0].RefreshTitle();
        Assert.Equal("API Server", vm.Tabs[0].Title);

        // Clearing label restores OriginalTitle and updates CloseButtonAutomationName
        bool reset = fx.Manager.SetTabCustomLabel(group, fx.InitialMembers[0], "   ");
        Assert.True(reset);
        Assert.Equal(string.Empty, fx.InitialMembers[0].CustomLabel);
        Assert.False(vm.Tabs[0].HasCustomLabel);
        Assert.Equal("Live Native Title", vm.Tabs[0].Title);
        Assert.Equal("Pop out Live Native Title", vm.Tabs[0].CloseButtonAutomationName);
        Assert.Contains("Live Native Title", split.AutomationName, StringComparison.Ordinal);

        split.Detach();
        vm.Detach();
    }

    [Fact]
    public void SetTabPinned_MaintainsContiguousPrefixAndPreservesActiveMember()
    {
        using var fx = new WorkspaceFixture(4);
        var group = new Group { Name = "Work" };
        foreach (CapturedWindow cw in fx.InitialMembers)
            group.Members.Add(cw);
        group.ActiveIndex = 1;
        fx.Manager.Groups.Add(group);

        var vm = new GroupViewModel(group, fx.Manager, fx.Icons, fx.Log);
        TabViewModel activeBefore = vm.Tabs[1];
        Assert.Same(activeBefore, vm.ActiveTab);

        // Pin inactive tab 2 -> moves to index 0; active tab 1 stays active (now at index 2)
        Assert.True(fx.Manager.SetTabPinned(group, fx.InitialMembers[2], pinned: true));
        Assert.True(fx.InitialMembers[2].IsPinned);
        Assert.Same(fx.InitialMembers[2], group.Members[0]);
        Assert.Same(fx.InitialMembers[2], vm.Tabs[0].Model);
        Assert.Same(fx.InitialMembers[2], ((TabViewModel)vm.DisplayTabs[0]).Model);
        Assert.Same(activeBefore, vm.ActiveTab);
        Assert.Equal(2, group.ActiveIndex);
        Assert.Equal(1, vm.PinnedCount);

        // Pin tab 3 -> moves to index 1 (end of pinned prefix); active tab 1 stays active (now at index 3)
        Assert.True(fx.Manager.SetTabPinned(group, fx.InitialMembers[3], pinned: true));
        Assert.Equal(new[] { fx.InitialMembers[2], fx.InitialMembers[3], fx.InitialMembers[0], fx.InitialMembers[1] }, group.Members.ToArray());
        Assert.Same(activeBefore, vm.ActiveTab);
        Assert.Equal(3, group.ActiveIndex);
        Assert.Equal(2, vm.PinnedCount);

        // Verify persistence
        var reloaded = fx.Persistence.Load();
        Assert.True(reloaded[0].PersistedTabs[0].IsPinned);
        Assert.True(reloaded[0].PersistedTabs[1].IsPinned);
        Assert.False(reloaded[0].PersistedTabs[2].IsPinned);

        // Unpin tab 2 (index 0) -> moves to index 1 (first unpinned slot); active stays tab 1
        Assert.True(fx.Manager.SetTabPinned(group, fx.InitialMembers[2], pinned: false));
        Assert.False(fx.InitialMembers[2].IsPinned);
        Assert.Equal(new[] { fx.InitialMembers[3], fx.InitialMembers[2], fx.InitialMembers[0], fx.InitialMembers[1] }, group.Members.ToArray());
        Assert.Same(activeBefore, vm.ActiveTab);
        Assert.Equal(3, group.ActiveIndex);
        Assert.Equal(1, vm.PinnedCount);

        vm.Detach();
    }

    [Fact]
    public void MoveTab_UsesMembersMovePreservesActiveAndEnforcesPinnedZones()
    {
        using var fx = new WorkspaceFixture(4);
        var group = new Group { Name = "Work" };
        foreach (CapturedWindow cw in fx.InitialMembers)
            group.Members.Add(cw);
        fx.Manager.Groups.Add(group);

        // Pin first two tabs: [0(P), 1(P), 2(U), 3(U)]
        fx.Manager.SetTabPinned(group, fx.InitialMembers[0], true);
        fx.Manager.SetTabPinned(group, fx.InitialMembers[1], true);
        group.ActiveIndex = 2; // member 2 is active

        var actions = new List<NotifyCollectionChangedAction>();
        group.Members.CollectionChanged += (_, e) => actions.Add(e.Action);

        // Attempt to move pinned tab 0 into unpinned zone (index 3) -> clamped to pinned zone (index 1)
        int finalPinned = fx.Manager.MoveTab(group, 0, 3);
        Assert.Equal(1, finalPinned);
        Assert.Single(actions);
        Assert.Equal(NotifyCollectionChangedAction.Move, actions[0]);
        Assert.Same(fx.InitialMembers[2], group.Members[group.ActiveIndex]);

        // Attempt to move unpinned tab 3 into pinned zone (index 0) -> clamped to unpinned zone (index 2)
        actions.Clear();
        int finalUnpinned = fx.Manager.MoveTab(group, 3, 0);
        Assert.Equal(2, finalUnpinned);
        Assert.Single(actions);
        Assert.Equal(NotifyCollectionChangedAction.Move, actions[0]);
        // Active member 2 shifted to index 3 and stayed active
        Assert.Same(fx.InitialMembers[2], group.Members[group.ActiveIndex]);
        Assert.Equal(3, group.ActiveIndex);
    }

    // =========================================================================
    // Task 1.2: Pinned Drag-Zone Clamping
    // =========================================================================

    [Fact]
    public void TabStripDragProjection_ClampsPinnedAndUnpinnedZones()
    {
        // 5 tabs: [0(P), 1(P), 2(U), 3(U), 4(U)], pinnedCount = 2
        // Dragging pinned tab 0 past the end (boundary 5) clamps to index 1 (pinned zone max)
        Assert.Equal(1, TabStripDragProjection.AdjustForDraggedItem(boundaryIndex: 5, draggedIndex: 0, tabsCount: 5, pinnedCount: 2, isDraggedPinned: true));
        // Dragging pinned tab 1 to start (boundary 0) lands at index 0
        Assert.Equal(0, TabStripDragProjection.AdjustForDraggedItem(boundaryIndex: 0, draggedIndex: 1, tabsCount: 5, pinnedCount: 2, isDraggedPinned: true));

        // Dragging unpinned tab 3 to start (boundary 0) clamps to index 2 (unpinned zone min)
        Assert.Equal(2, TabStripDragProjection.AdjustForDraggedItem(boundaryIndex: 0, draggedIndex: 3, tabsCount: 5, pinnedCount: 2, isDraggedPinned: false));
        // Dragging unpinned tab 2 to end (boundary 5) lands at index 4
        Assert.Equal(4, TabStripDragProjection.AdjustForDraggedItem(boundaryIndex: 5, draggedIndex: 2, tabsCount: 5, pinnedCount: 2, isDraggedPinned: false));

        // Legacy 3-arg overload remains intact when pinnedCount == 0
        Assert.Equal(4, TabStripDragProjection.AdjustForDraggedItem(boundaryIndex: 5, draggedIndex: 0, tabsCount: 5));
    }

    // =========================================================================
    // Task 2.1: Transactional Cross-Workspace GroupManager.TransferTab
    // =========================================================================

    [Fact]
    public void TransferTab_PreservesTokenLabelPinAndExclusiveOwnershipWithoutRelease()
    {
        using var fx = new WorkspaceFixture(3);
        var source = new Group { Name = "Workspace A" };
        var target = new Group { Name = "Workspace B" };
        source.Members.Add(fx.InitialMembers[0]);
        source.Members.Add(fx.InitialMembers[1]);
        target.Members.Add(fx.InitialMembers[2]);
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        var sourceVm = new GroupViewModel(source, fx.Manager, fx.Icons, fx.Log);
        var targetVm = new GroupViewModel(target, fx.Manager, fx.Icons, fx.Log);

        CapturedWindow moving = fx.InitialMembers[1];
        long originalToken = moving.WindowIdentityToken;
        fx.Manager.SetTabCustomLabel(source, moving, "Pinned Docs");
        fx.Manager.SetTabPinned(source, moving, true);

        bool targetActivated = false;
        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            targetIndex: null,
            prepareSourceSplitExit: null,
            isVisibleInSource: _ => true,
            activateInTarget: (g, m) =>
            {
                targetActivated = ReferenceEquals(g, target) && ReferenceEquals(m, moving);
            });

        Assert.Equal(TabTransferOutcome.Succeeded, outcome);
        Assert.True(targetActivated);
        // Never released to desktop!
        Assert.Equal(originalToken, moving.WindowIdentityToken);
        Assert.Equal("Pinned Docs", moving.CustomLabel);
        Assert.True(moving.IsPinned);
        // Single-live-owner: removed from source, inserted in pinned prefix of target (index 0)
        Assert.DoesNotContain(moving, source.Members);
        Assert.Same(moving, target.Members[0]);
        Assert.Equal(0, target.ActiveIndex);
        Assert.True(fx.Manager.TryGetCapturedMember(moving.Hwnd, out Group? owner, out CapturedWindow? indexed));
        Assert.Same(target, owner);
        Assert.Same(moving, indexed);
        // ViewModels stayed in sync
        Assert.DoesNotContain(sourceVm.Tabs, t => ReferenceEquals(t.Model, moving));
        Assert.Same(moving, targetVm.ActiveTab?.Model);

        sourceVm.Detach();
        targetVm.Detach();
    }

    [Fact]
    public void TransferTab_SplitMember_ExitsSourceSplitBeforeMembershipMutation()
    {
        using var fx = new WorkspaceFixture(3);
        var source = new Group { Name = "Source" };
        var target = new Group { Name = "Target" };
        source.Members.Add(fx.InitialMembers[0]);
        source.Members.Add(fx.InitialMembers[1]);
        target.Members.Add(fx.InitialMembers[2]);
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        bool splitExitedBeforeMove = false;
        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            fx.InitialMembers[0],
            prepareSourceSplitExit: m =>
            {
                splitExitedBeforeMove = source.Members.Contains(m) && !target.Members.Contains(m);
                return true;
            },
            isVisibleInSource: _ => false);

        Assert.Equal(TabTransferOutcome.Succeeded, outcome);
        Assert.True(splitExitedBeforeMove);
        Assert.DoesNotContain(fx.InitialMembers[0], source.Members);
        Assert.Contains(fx.InitialMembers[0], target.Members);
    }

    [Fact]
    public void TransferTab_RecoveryPendingDuringHide_FailsClosedAndRetainsSourceOwnership()
    {
        using var fx = new WorkspaceFixture(2);
        var source = new Group { Name = "Source" };
        var target = new Group { Name = "Target" };
        CapturedWindow moving = fx.InitialMembers[0];
        source.Members.Add(moving);
        target.Members.Add(fx.InitialMembers[1]);
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        // Make Hide fail closed with RecoveryPending after pre-flight identity check passes
        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            prepareSourceSplitExit: _ =>
            {
                fx.IdentityByHwnd[moving.Hwnd].ThrowOnExecutableProbe = true;
                return true;
            },
            isVisibleInSource: _ => true);

        Assert.Equal(TabTransferOutcome.RejectedRecoveryPending, outcome);
        Assert.Contains(moving, source.Members);
        Assert.DoesNotContain(moving, target.Members);
        Assert.True(fx.Manager.TryGetCapturedMember(moving.Hwnd, out Group? owner, out _));
        Assert.Same(source, owner);
    }

    [Fact]
    public void TransferTab_StaleIdentity_RejectsWithoutMutation()
    {
        using var fx = new WorkspaceFixture(2);
        var source = new Group { Name = "Source" };
        var target = new Group { Name = "Target" };
        CapturedWindow moving = fx.InitialMembers[0];
        source.Members.Add(moving);
        target.Members.Add(fx.InitialMembers[1]);
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        // Recycle/invalidate the identity token
        fx.IdentityByHwnd[moving.Hwnd].CaptureToken = IntPtr.Zero;

        TabTransferOutcome outcome = fx.Manager.TransferTab(source, target, moving);

        Assert.Equal(TabTransferOutcome.RejectedStaleIdentity, outcome);
        Assert.Contains(moving, source.Members);
        Assert.DoesNotContain(moving, target.Members);
    }

    [Fact]
    public void TransferTab_PresentationFailure_RollsBackTransactionallyWithExclusiveSourceOwner()
    {
        using var fx = new WorkspaceFixture(3);
        var source = new Group { Name = "Source" };
        var target = new Group { Name = "Target" };
        source.Members.Add(fx.InitialMembers[0]);
        source.Members.Add(fx.InitialMembers[1]);
        target.Members.Add(fx.InitialMembers[2]);
        source.ActiveIndex = 1;
        target.ActiveIndex = 0;
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            fx.InitialMembers[1],
            isVisibleInSource: _ => false,
            activateInTarget: (_, _) => throw new InvalidOperationException("Simulated presentation failure"));

        Assert.Equal(TabTransferOutcome.RolledBackOnError, outcome);
        Assert.Equal(new[] { fx.InitialMembers[0], fx.InitialMembers[1] }, source.Members.ToArray());
        Assert.Equal(new[] { fx.InitialMembers[2] }, target.Members.ToArray());
        Assert.Equal(1, source.ActiveIndex);
        Assert.Equal(0, target.ActiveIndex);
        Assert.True(fx.Manager.TryGetCapturedMember(fx.InitialMembers[1].Hwnd, out Group? owner, out _));
        Assert.Same(source, owner);
    }

    [Fact]
    public void TransferTab_PresentationFailure_KeepsViewModelsInSyncAndDoesNotRaiseEmptiedByPopOut()
    {
        using var fx = new WorkspaceFixture(2);
        var source = new Group { Name = "SingleTabSource" };
        var target = new Group { Name = "Target" };
        CapturedWindow moving = fx.InitialMembers[0];
        source.Members.Add(moving);
        target.Members.Add(fx.InitialMembers[1]);
        source.ActiveIndex = 0;
        target.ActiveIndex = 0;
        fx.Manager.Groups.Add(source);
        fx.Manager.Groups.Add(target);

        var sourceVm = new GroupViewModel(source, fx.Manager, fx.Icons, fx.Log);
        var targetVm = new GroupViewModel(target, fx.Manager, fx.Icons, fx.Log);
        bool emptiedRaised = false;
        sourceVm.EmptiedByPopOut += (_, _) => emptiedRaised = true;

        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => false,
            activateInTarget: (_, _) => throw new InvalidOperationException("Simulated target activation failure"));

        Assert.Equal(TabTransferOutcome.RolledBackOnError, outcome);
        Assert.False(emptiedRaised);
        Assert.Contains(sourceVm.Tabs, t => ReferenceEquals(t.Model, moving));
        Assert.DoesNotContain(targetVm.Tabs, t => ReferenceEquals(t.Model, moving));
        Assert.Single(source.Members);
        Assert.Same(moving, source.Members[0]);
        Assert.Single(target.Members);
        Assert.Same(fx.InitialMembers[1], target.Members[0]);

        sourceVm.Detach();
        targetVm.Detach();
    }

    [Fact]
    public void PrepareMemberForTransfer_AbortedSplitExitOnRecoveryPending_FailsClosedAndAbortsTransfer()
    {
        StaDispatcherFixture.Run(_ =>
        {
            using var fx = new WorkspaceFixture(3);
            var source = new Group { Name = "SplitSource" };
            var target = new Group { Name = "Target" };
            CapturedWindow left = fx.InitialMembers[0];
            CapturedWindow right = fx.InitialMembers[1];
            source.Members.Add(left);
            source.Members.Add(right);
            target.Members.Add(fx.InitialMembers[2]);
            fx.Manager.Groups.Add(source);
            fx.Manager.Groups.Add(target);

            var sourceVm = new GroupViewModel(source, fx.Manager, fx.Icons, fx.Log);
            ResourceDictionary appResources = LoadAppResources();
            var windowResources = new ResourceDictionary();
            windowResources.MergedDictionaries.Add(appResources);
            var host = new ContainerWindow(sourceVm, fx.Manager, fx.Shepherd, fx.Log, fx.Icons, windowResources);

            SplitTransitionResult entered = host.SplitController.DefinePair(left, right, focusedMember: left);
            Assert.True(entered.Committed);
            Assert.True(host.SplitController.IsPresented);

            // Force ExitSplit's Hide(left) to fail closed with RecoveryPending.
            fx.IdentityByHwnd[left.Hwnd].ThrowOnExecutableProbe = true;

            Assert.False(host.PrepareMemberForTransfer(left));
            Assert.True(host.SplitController.IsPresented);
            Assert.True(host.SplitController.IsMember(left));

            // End-to-end through TransferTab: transfer is aborted with source ownership intact.
            // Reset ThrowOnExecutableProbe until PrepareMemberForTransfer runs so pre-flight identity passes.
            fx.IdentityByHwnd[left.Hwnd].ThrowOnExecutableProbe = false;
            TabTransferOutcome outcome = fx.Manager.TransferTab(
                source,
                target,
                left,
                prepareSourceSplitExit: member =>
                {
                    fx.IdentityByHwnd[member.Hwnd].ThrowOnExecutableProbe = true;
                    return host.PrepareMemberForTransfer(member);
                },
                isVisibleInSource: _ => false);

            Assert.Equal(TabTransferOutcome.RolledBackOnError, outcome);
            Assert.Contains(left, source.Members);
            Assert.DoesNotContain(left, target.Members);
            Assert.True(host.SplitController.IsPresented);

            sourceVm.Detach();
        });
    }

    [Fact]
    public void InlineTabRename_SplitCompositeMembers_ResolvesBoxAndCommitsCustomLabel()
    {
        StaDispatcherFixture.Run(_ =>
        {
            using var fx = new WorkspaceFixture(3);
            var group = new Group { Name = "SplitRename" };
            foreach (CapturedWindow cw in fx.InitialMembers)
                group.Members.Add(cw);
            fx.Manager.Groups.Add(group);

            var vm = new GroupViewModel(group, fx.Manager, fx.Icons, fx.Log);
            vm.SetSplitComposite(vm.Tabs[0], vm.Tabs[1]);

            ResourceDictionary appResources = LoadAppResources();
            var windowResources = new ResourceDictionary();
            windowResources.MergedDictionaries.Add(appResources);
            var host = new ContainerWindow(vm, fx.Manager, fx.Shepherd, fx.Log, fx.Icons, windowResources);
            var root = (FrameworkElement)host.Content;
            root.DataContext = vm;
            root.Resources.MergedDictionaries.Add(appResources);
            root.Measure(new Size(980, 640));
            root.Arrange(new Rect(0, 0, 980, 640));
            root.UpdateLayout();

            // Rename right split member
            TabViewModel rightTab = vm.Tabs[1];
            host.BeginTabRename(rightTab);
            host.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            Assert.True(rightTab.IsRenaming);
            TextBox? rightBox = host.FindTabRenameBox(rightTab);
            Assert.NotNull(rightBox);
            Assert.Same(rightTab, rightBox!.DataContext);
            Assert.Equal(Visibility.Visible, rightBox.Visibility);

            rightBox.Text = "Right Split Renamed";
            rightBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, rightBox));

            Assert.False(rightTab.IsRenaming);
            Assert.Equal("Right Split Renamed", rightTab.Title);
            Assert.Equal("Right Split Renamed", fx.InitialMembers[1].CustomLabel);

            // Rename left split member
            TabViewModel leftTab = vm.Tabs[0];
            host.BeginTabRename(leftTab);
            host.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            Assert.True(leftTab.IsRenaming);
            TextBox? leftBox = host.FindTabRenameBox(leftTab);
            Assert.NotNull(leftBox);
            Assert.Same(leftTab, leftBox!.DataContext);
            Assert.Equal(Visibility.Visible, leftBox.Visibility);

            leftBox.Text = "Left Split Renamed";
            leftBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, leftBox));

            Assert.False(leftTab.IsRenaming);
            Assert.Equal("Left Split Renamed", leftTab.Title);
            Assert.Equal("Left Split Renamed", fx.InitialMembers[0].CustomLabel);

            vm.Detach();
        });
    }

    // =========================================================================
    // Task 2.2: Bulk Detach Others skips pinned tabs
    // =========================================================================

    [Fact]
    public void DetachOtherUnpinnedTabs_SkipsPinnedTabsAndKeptTab()
    {
        using var fx = new WorkspaceFixture(4);
        var group = new Group { Name = "Work" };
        foreach (CapturedWindow cw in fx.InitialMembers)
            group.Members.Add(cw);
        fx.Manager.Groups.Add(group);

        var vm = new GroupViewModel(group, fx.Manager, fx.Icons, fx.Log);
        // Pin tab 0; keep tab 2; tabs 1 and 3 are other unpinned tabs
        fx.Manager.SetTabPinned(group, fx.InitialMembers[0], true);
        TabViewModel keepTab = vm.Tabs.First(t => ReferenceEquals(t.Model, fx.InitialMembers[2]));

        int detached = vm.DetachOtherUnpinnedTabs(keepTab);

        Assert.Equal(2, detached);
        Assert.Equal(2, group.Members.Count);
        Assert.Contains(fx.InitialMembers[0], group.Members);
        Assert.Contains(fx.InitialMembers[2], group.Members);
        vm.Detach();
    }

    // =========================================================================
    // Task 3.2: TabSearchPolicy & QuickSwitcherViewModel
    // =========================================================================

    [Fact]
    public void TabSearchPolicy_RanksExactPrefixOverWordBoundaryOverSubstringOverMru_WithoutMutatingMembers()
    {
        var g1 = new Group { Name = "Backend" };
        var g2 = new Group { Name = "Frontend" };

        var subMatch = new CapturedWindow { Hwnd = new IntPtr(1), OriginalTitle = "MyTerminalApp", ExePath = @"C:\bin\other.exe" };
        var wordMatch = new CapturedWindow { Hwnd = new IntPtr(2), OriginalTitle = "Dev Term Session", ExePath = @"C:\bin\shell.exe" };
        var prefixOlder = new CapturedWindow { Hwnd = new IntPtr(3), OriginalTitle = "Term Alpha", ExePath = @"C:\bin\a.exe" };
        var prefixNewer = new CapturedWindow { Hwnd = new IntPtr(4), OriginalTitle = "Term Beta", ExePath = @"C:\bin\b.exe" };
        var exeMatch = new CapturedWindow { Hwnd = new IntPtr(5), OriginalTitle = "Docs", ExePath = @"C:\Tools\termite.exe" };

        g1.Members.Add(subMatch);
        g1.Members.Add(wordMatch);
        g1.Members.Add(prefixOlder);
        g2.Members.Add(prefixNewer);
        g2.Members.Add(exeMatch);

        CapturedWindow[] g1Before = g1.Members.ToArray();
        CapturedWindow[] g2Before = g2.Members.ToArray();

        var mru = new Dictionary<CapturedWindow, long>
        {
            [prefixOlder] = 100,
            [prefixNewer] = 500,
        };

        IReadOnlyList<QuickSwitcherMatch> ranked = TabSearchPolicy.Rank(
            "term",
            new[] { g1, g2 },
            commands: null,
            currentGroup: g1,
            mruTicks: mru);

        var tabMatches = ranked.Where(r => r.Kind == QuickSwitcherItemKind.Tab).ToList();
        Assert.Equal(5, tabMatches.Count);
        // Exact prefix on DisplayLabel: prefixNewer (MRU 500) before prefixOlder (MRU 100)
        Assert.Same(prefixNewer, tabMatches[0].Tab);
        Assert.Same(prefixOlder, tabMatches[1].Tab);
        // Exact prefix on ExePath ("termite") has tier 3, lower fieldPriority than DisplayLabel
        Assert.Same(exeMatch, tabMatches[2].Tab);
        // Word-boundary ("Dev Term Session") before substring ("MyTerminalApp")
        Assert.Same(wordMatch, tabMatches[3].Tab);
        Assert.Same(subMatch, tabMatches[4].Tab);

        // Read-only guarantee: Group.Members order never mutated
        Assert.Equal(g1Before, g1.Members.ToArray());
        Assert.Equal(g2Before, g2.Members.ToArray());
    }

    [Fact]
    public void QuickSwitcherViewModel_SupportsKeyboardNavigationCrossWorkspaceActivationAndEmptyState()
    {
        var g1 = new Group { Name = "Alpha" };
        var g2 = new Group { Name = "Beta" };
        var tabA = new CapturedWindow { Hwnd = new IntPtr(10), OriginalTitle = "Editor", ExePath = @"C:\code.exe" };
        var tabB = new CapturedWindow { Hwnd = new IntPtr(20), OriginalTitle = "API Console", ExePath = @"C:\pwsh.exe" };
        g1.Members.Add(tabA);
        g2.Members.Add(tabB);

        var vm = new QuickSwitcherViewModel(
            getGroups: () => new[] { g1, g2 },
            getCommands: () => new[] { new QuickSwitcherCommand("new-ws", "New workspace", () => { }) },
            getCurrentGroup: () => g1);

        Assert.True(vm.HasResults);
        Assert.Equal(0, vm.SelectedIndex);

        vm.MoveSelection(1);
        Assert.Equal(1, vm.SelectedIndex);
        vm.MoveSelection(-1);
        Assert.Equal(0, vm.SelectedIndex);

        // Filter for cross-workspace tab
        vm.Query = "pwsh";
        Assert.Single(vm.Results);
        Assert.Same(tabB, vm.SelectedItem?.Tab);
        Assert.Same(g2, vm.SelectedItem?.Group);

        QuickSwitcherMatch? activated = null;
        vm.ItemActivated += (_, m) => activated = m;
        Assert.True(vm.ActivateSelected());
        Assert.NotNull(activated);
        Assert.Same(tabB, activated!.Tab);
        Assert.Same(g2, activated.Group);

        // Non-matching query produces clean empty state
        vm.Query = "zzzz-no-match";
        Assert.False(vm.HasResults);
        Assert.Equal("No matches", vm.EmptyStateText);
        Assert.False(vm.ActivateSelected());

        bool dismissed = false;
        vm.Dismissed += (_, _) => dismissed = true;
        vm.Cancel();
        Assert.True(dismissed);
    }

    // =========================================================================
    // Task 3.3: Keyboard A11y, AutomationIds & Off-Screen Renders + Zero Binding Errors
    // =========================================================================

    [Fact]
    public void ContainerWindow_PreservesT3KeyboardA11yAndInteractionContracts()
    {
        string root = FindRepoRoot();
        string xaml = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.xaml"));
        string cs = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.xaml.cs"));
        string tabMgmt = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.TabManagement.cs"));

        // Roving keyboard focus
        Assert.Contains("KeyboardNavigation.TabNavigation=\"Once\"", xaml, StringComparison.Ordinal);
        // Overflow button AutomationId
        Assert.Contains("AutomationProperties.AutomationId=\"TabOverflowButton\"", xaml, StringComparison.Ordinal);
        // Target-named pop-out close buttons
        Assert.Contains("AutomationProperties.Name=\"{Binding CloseButtonAutomationName}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"{Binding Left.CloseButtonAutomationName}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"{Binding Right.CloseButtonAutomationName}\"", xaml, StringComparison.Ordinal);
        // Mouse-up TabClose (no mouse-down immediate pop-out)
        Assert.DoesNotContain("TabClose_PreviewMouseLeftButtonDown", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SplitHalfClose_PreviewMouseLeftButtonDown", xaml, StringComparison.Ordinal);
        // Ctrl+K, Ctrl+1..9, F2, horizontal wheel, MiddleClickAction
        Assert.Contains("OpenQuickSwitcher", cs, StringComparison.Ordinal);
        Assert.Contains("ActivateVisibleTabAt", cs, StringComparison.Ordinal);
        Assert.Contains("HandleF2Rename", cs, StringComparison.Ordinal);
        Assert.Contains("TabsListBox_PreviewMouseWheel", cs, StringComparison.Ordinal);
        Assert.Contains("MiddleClickAction", tabMgmt, StringComparison.Ordinal);
    }

    [Fact]
    public void OffScreenRender_PinnedOverflowAndQuickSwitcher_ZeroBindingErrors()
    {
        StaDispatcherFixture.Run(_ =>
        {
            var bindingErrors = new List<string>();
            var listener = new CaptureTraceListener(bindingErrors);
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);

            try
            {
                using var fx = new WorkspaceFixture(8);
                var group = new Group { Name = "T3 Review Workspace" };
                for (int i = 0; i < fx.InitialMembers.Count; i++)
                {
                    fx.InitialMembers[i].OriginalTitle = i switch
                    {
                        0 => "API Server",
                        1 => "Terminal",
                        2 => "Browser — Pull Request #19",
                        3 => "Database Studio",
                        4 => "Docker Logs",
                        5 => "Design Spec",
                        6 => "Release Notes",
                        _ => $"Service {i}",
                    };
                    group.Members.Add(fx.InitialMembers[i]);
                }
                fx.Manager.Groups.Add(group);
                fx.Manager.SetTabPinned(group, fx.InitialMembers[0], true);
                fx.Manager.SetTabPinned(group, fx.InitialMembers[1], true);

                var vm = new GroupViewModel(group, fx.Manager, fx.Icons, fx.Log);
                ResourceDictionary appResources = LoadAppResources();

                // 1. Container with pinned + overflowing tabs at 420x300 and 980x640
                foreach ((int w, int h) in new[] { (420, 300), (980, 640) })
                {
                    var windowResources = new ResourceDictionary();
                    windowResources.MergedDictionaries.Add(appResources);
                    var host = new ContainerWindow(vm, fx.Manager, fx.Shepherd, fx.Log, fx.Icons, windowResources);
                    var root = (FrameworkElement)host.Content;
                    root.DataContext = vm;
                    root.Resources.MergedDictionaries.Add(appResources);
                    root.Measure(new Size(w, h));
                    root.Arrange(new Rect(0, 0, w, h));
                    root.UpdateLayout();
                    FrontendInteractionRegressionTests.RenderIfRequested(root, $"t3-container-pinned-overflow-{w}x{h}");
                }

                // 2. Quick Switcher populated & empty states
                var qsVm = new QuickSwitcherViewModel(
                    getGroups: () => new[] { group },
                    getCommands: () => new[]
                    {
                        new QuickSwitcherCommand("new-ws", "New workspace", () => { }),
                        new QuickSwitcherCommand("rename-ws", "Rename workspace", () => { }, "F2"),
                    },
                    getCurrentGroup: () => group);

                var qsPopulated = new QuickSwitcherPopup { DataContext = qsVm };
                qsPopulated.Resources.MergedDictionaries.Add(appResources);
                qsPopulated.Measure(new Size(420, 360));
                qsPopulated.Arrange(new Rect(0, 0, 420, 360));
                qsPopulated.UpdateLayout();
                FrontendInteractionRegressionTests.RenderIfRequested(qsPopulated, "t3-quick-switcher-populated");

                qsVm.Query = "no-such-tab-xyz";
                qsPopulated.Measure(new Size(420, 200));
                qsPopulated.Arrange(new Rect(0, 0, 420, 200));
                qsPopulated.UpdateLayout();
                FrontendInteractionRegressionTests.RenderIfRequested(qsPopulated, "t3-quick-switcher-empty");

                vm.Detach();
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
            }

            Assert.Empty(bindingErrors);
        });
    }

    private static ResourceDictionary LoadAppResources()
    {
        string repo = FindRepoRoot();
        string appXaml = File.ReadAllText(Path.Combine(repo, "App.xaml"));
        var doc = System.Xml.Linq.XDocument.Parse(appXaml);
        System.Xml.Linq.XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        System.Xml.Linq.XElement app = doc.Root!;
        var dict = new System.Xml.Linq.XElement(p + "ResourceDictionary");
        foreach (System.Xml.Linq.XAttribute attr in app.Attributes().Where(a => a.IsNamespaceDeclaration))
            dict.Add(new System.Xml.Linq.XAttribute(attr.Name, attr.Value
                + (attr.Value.StartsWith("clr-namespace:TabDock.", StringComparison.Ordinal) ? ";assembly=TabDock" : "")));
        dict.Add(app.Element(p + "Application.Resources")!.Elements());
        string parsed = System.Text.RegularExpressions.Regex.Replace(
            dict.ToString(),
            @"clr-namespace:TabDock\.([^"";]+)""",
            "clr-namespace:TabDock.$1;assembly=TabDock\"");
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(parsed);
    }

    private sealed class CaptureTraceListener : TraceListener
    {
        private readonly List<string> _messages;
        public CaptureTraceListener(List<string> messages) => _messages = messages;
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                _messages.Add(message);
        }
    }
}
