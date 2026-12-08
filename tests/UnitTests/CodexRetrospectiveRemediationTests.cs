using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TabDock.Models;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using TabDock.ViewModels;
using TabDock.Views;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Behavioral regression suite for all 10 verified Codex review findings
/// across PRs #19-#22 (remediated in PR #23).
/// </summary>
public sealed class CodexRetrospectiveRemediationTests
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

    private sealed class RemediationFixture : IDisposable
    {
        public string Root { get; }
        public LoggingService Log { get; }
        public PersistenceService Persistence { get; }
        public ShepherdFakeReleaseApi ReleaseApi { get; }
        public ShepherdFakeIdentityApi RootIdentity { get; }
        public WindowShepherdService Shepherd { get; }
        public GroupManager Manager { get; }
        public IconService Icons { get; }
        public List<CapturedWindow> Members { get; }

        public RemediationFixture(int memberCount = 4)
        {
            Root = Path.Combine(Path.GetTempPath(), "TabDock-CodexRemediation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Log = new LoggingService(Path.Combine(Root, "TabDock.log"));
            Persistence = new PersistenceService(Log, Path.Combine(Root, "state.json"));
            ReleaseApi = new ShepherdFakeReleaseApi();
            Icons = new IconService(Log, _ => null);

            string journalPath = Path.Combine(Root, "hidden-windows.json");
            var entries = new List<HiddenWindowEntry>();
            Members = new List<CapturedWindow>();
            ShepherdFakeIdentityApi? rootIdentity = null;

            for (int i = 0; i < memberCount; i++)
            {
                long hwnd = 0x6100 + i + 1;
                uint pid = (uint)(600 + i);
                long start = 2000L * (i + 1);
                long token = 9600L + i + 1;
                CapturedWindow cw = ReleaseTestFixture.CapturedWindowFor(hwnd, pid, token, start);
                cw.OriginalTitle = $"Guest {i}";
                Members.Add(cw);
                entries.Add(ReleaseTestFixture.JournalEntryFor(cw));
                ShepherdFakeIdentityApi id = ShepherdFakeIdentityApi.For(hwnd, pid, start, token);
                if (rootIdentity == null) rootIdentity = id; else rootIdentity.Add(id);
            }

            RootIdentity = rootIdentity!;
            Shepherd = new WindowShepherdService(Log, journalPath, RootIdentity, new FakeMonitorDpiProbe(), ReleaseApi);
            var journalFile = new HiddenWindowJournalFile { Version = 3, Entries = entries };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journalFile, TabDockJsonContext.Default.HiddenWindowJournalFile));
            foreach (CapturedWindow cw in Members)
                Shepherd.BindCapturedWindowForTesting(cw);

            Manager = new GroupManager(Shepherd, Persistence, Log);
        }

        public void Dispose()
        {
            Log.Dispose();
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class FakeSplitOps : IPresentationOperations
    {
        public WindowHideOutcome HideResult { get; set; } = WindowHideOutcome.Hidden;
        public List<CapturedWindow> HiddenMembers { get; } = new();

        public WindowHideOutcome Hide(CapturedWindow window)
        {
            HiddenMembers.Add(window);
            return HideResult;
        }

        public void PositionAndShow(CapturedWindow window, IntPtr containerHwnd, NativeMethods.RECT screenRect) { }
        public void PositionGuestsDeferred(CapturedWindow top, NativeMethods.RECT topRect, CapturedWindow bottom, NativeMethods.RECT bottomRect, IntPtr containerHwnd) { }
        public void SetForeground(CapturedWindow window) { }
        public void PairZOrderBehind(IntPtr containerHwnd, CapturedWindow guest) { }
        public bool IsCurrentCapturedWindow(CapturedWindow window) => true;
    }

    // -------------------------------------------------------------------------
    // Finding 1 (PR #19 r4839992729): Target split suspension on tab transfer
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding01_TransferTab_SuspendsTargetSplitPresentationAndActivatesTransferredGuest()
    {
        using var fx = new RemediationFixture(memberCount: 3);
        Group source = fx.Manager.CreateGroup("Source");
        Group target = fx.Manager.CreateGroup("Target");
        CapturedWindow moving = fx.Members[0];
        CapturedWindow targetLeft = fx.Members[1];
        CapturedWindow targetRight = fx.Members[2];
        source.Members.Add(moving);
        source.ActiveIndex = 0;
        target.Members.Add(targetLeft);
        target.Members.Add(targetRight);
        target.ActiveIndex = 0;

        using var sourceVmDisposer = new DetachGuard(new GroupViewModel(source, fx.Manager, fx.Icons, fx.Log));
        using var targetVmDisposer = new DetachGuard(new GroupViewModel(target, fx.Manager, fx.Icons, fx.Log));
        GroupViewModel targetVm = targetVmDisposer.ViewModel;

        var fakeOps = new FakeSplitOps { HideResult = WindowHideOutcome.Hidden };
        var targetSplit = new SplitPresentationController(fakeOps, _ => true);
        Assert.True(targetSplit.DefineComposite(LayoutPresetKind.DualColumns, new[] { targetLeft, targetRight }, focusedMember: targetLeft).Committed);
        Assert.True(targetSplit.IsPresented);

        bool activatedTarget = false;
        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => false,
            prepareTargetPresentation: (_, guest) => targetSplit.SuspendForGuest(guest),
            activateInTarget: (_, guest) =>
            {
                activatedTarget = ReferenceEquals(targetSplit.Foreground, guest);
            });

        Assert.Equal(TabTransferOutcome.Succeeded, outcome);
        Assert.False(targetSplit.IsPresented);
        Assert.Same(moving, targetSplit.Foreground);
        Assert.True(activatedTarget);
        Assert.Same(moving, targetVm.ActiveTab?.Model);
        Assert.Contains(targetLeft, fakeOps.HiddenMembers);
        Assert.Contains(targetRight, fakeOps.HiddenMembers);
    }

    [Fact]
    public void Finding01_TransferTab_FailsClosedWhenTargetSplitSuspensionReturnsRecoveryPending()
    {
        using var fx = new RemediationFixture(memberCount: 3);
        Group source = fx.Manager.CreateGroup("Source");
        Group target = fx.Manager.CreateGroup("Target");
        CapturedWindow moving = fx.Members[0];
        CapturedWindow targetLeft = fx.Members[1];
        CapturedWindow targetRight = fx.Members[2];
        source.Members.Add(moving);
        source.ActiveIndex = 0;
        target.Members.Add(targetLeft);
        target.Members.Add(targetRight);
        target.ActiveIndex = 0;

        var fakeOps = new FakeSplitOps { HideResult = WindowHideOutcome.RecoveryPending };
        var targetSplit = new SplitPresentationController(fakeOps, _ => true);
        Assert.True(targetSplit.DefineComposite(LayoutPresetKind.DualColumns, new[] { targetLeft, targetRight }, focusedMember: targetLeft).Committed);

        TabTransferOutcome outcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => false,
            prepareTargetPresentation: (_, guest) => targetSplit.SuspendForGuest(guest));

        Assert.Equal(TabTransferOutcome.RejectedRecoveryPending, outcome);
        Assert.Contains(moving, source.Members);
        Assert.DoesNotContain(moving, target.Members);
        Assert.True(targetSplit.IsPresented);
        Assert.Same(targetLeft, targetSplit.Foreground);
    }

    // -------------------------------------------------------------------------
    // Finding 2 (PR #19 r4839992735): Composite inline rename for slots 3 & 4
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding02_CompositeInlineRename_CoversThirdAndFourthPaneSlots()
    {
        var tabs = Enumerable.Range(0, 4)
            .Select(i => new TabViewModel(new CapturedWindow { Hwnd = new IntPtr(0x7000 + i), OriginalTitle = $"Pane {i + 1}" }))
            .ToArray();
        var composite = new SplitCompositeViewModel(Guid.NewGuid(), LayoutPresetKind.QuadGrid, tabs);

        var changed = new List<string?>();
        composite.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        tabs[2].IsRenaming = true;
        tabs[3].IsRenaming = true;

        Assert.True(composite.ThirdIsRenaming);
        Assert.True(composite.FourthIsRenaming);
        Assert.Contains(nameof(SplitCompositeViewModel.ThirdIsRenaming), changed);
        Assert.Contains(nameof(SplitCompositeViewModel.FourthIsRenaming), changed);

        Assert.Equal("LEFT", ContainerWindow.ResolveCompositeSlotTag(composite, tabs[0]));
        Assert.Equal("RIGHT", ContainerWindow.ResolveCompositeSlotTag(composite, tabs[1]));
        Assert.Equal("SLOT2", ContainerWindow.ResolveCompositeSlotTag(composite, tabs[2]));
        Assert.Equal("SLOT3", ContainerWindow.ResolveCompositeSlotTag(composite, tabs[3]));

        string xaml = File.ReadAllText(Path.Combine(FindRepoRoot(), "Views", "ContainerWindow.xaml"));
        Assert.Contains("x:Name=\"SplitThirdTabRenameBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataContext=\"{Binding Third}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SplitFourthTabRenameBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataContext=\"{Binding Fourth}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitSlot3\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitSlot4\"", xaml, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Finding 3 (PR #19 r4839992745): Roll back TabTransferred observers on throw
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding03_TransferTab_RollsBackViewModelObserversAndSuppressesEmptiedByPopOutWhenSubscriberThrows()
    {
        using var fx = new RemediationFixture(memberCount: 2);
        Group source = fx.Manager.CreateGroup("Source");
        Group target = fx.Manager.CreateGroup("Target");
        CapturedWindow moving = fx.Members[0];
        CapturedWindow existingTarget = fx.Members[1];
        source.Members.Add(moving);
        source.ActiveIndex = 0;
        target.Members.Add(existingTarget);
        target.ActiveIndex = 0;

        using var sourceGuard = new DetachGuard(new GroupViewModel(source, fx.Manager, fx.Icons, fx.Log));
        using var targetGuard = new DetachGuard(new GroupViewModel(target, fx.Manager, fx.Icons, fx.Log));
        GroupViewModel sourceVm = sourceGuard.ViewModel;
        GroupViewModel targetVm = targetGuard.ViewModel;

        int emptiedCount = 0;
        sourceVm.EmptiedByPopOut += (_, _) => emptiedCount++;

        EventHandler<TabTransferredEventArgs> throwingObserver = (_, _) => throw new InvalidOperationException("Observer boom");
        fx.Manager.TabTransferred += throwingObserver;
        try
        {
            TabTransferOutcome outcome = fx.Manager.TransferTab(
                source,
                target,
                moving,
                isVisibleInSource: _ => false);

            Assert.Equal(TabTransferOutcome.RolledBackOnError, outcome);
            Assert.Equal(0, emptiedCount);
            Assert.Single(source.Members);
            Assert.Same(moving, source.Members[0]);
            Assert.Single(sourceVm.Tabs);
            Assert.Same(moving, sourceVm.Tabs[0].Model);
            Assert.Same(moving, sourceVm.ActiveTab?.Model);

            Assert.Single(target.Members);
            Assert.Same(existingTarget, target.Members[0]);
            Assert.Single(targetVm.Tabs);
            Assert.Same(existingTarget, targetVm.Tabs[0].Model);
            Assert.Same(existingTarget, targetVm.ActiveTab?.Model);
        }
        finally
        {
            fx.Manager.TabTransferred -= throwingObserver;
        }

        // Now verify the happy path DOES raise EmptiedByPopOut after commit.
        TabTransferOutcome okOutcome = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => false);
        Assert.Equal(TabTransferOutcome.Succeeded, okOutcome);
        Assert.Equal(1, emptiedCount);
        Assert.Empty(sourceVm.Tabs);
        Assert.Equal(2, targetVm.Tabs.Count);
    }

    // -------------------------------------------------------------------------
    // Finding 4 (PR #20 r4840484602): Hide SplitDividerPopup on guest -> unrelated app
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding04_WinEventMonitor_NotifiesUncapturedForegroundChangeWithoutBreakingMetrics()
    {
        string root = Path.Combine(Path.GetTempPath(), "TabDock-CodexF4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            var context = new QueueSyncContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var api = new FakeWinEventApi();
            IntPtr capturedHwnd = new(0x8100);
            IntPtr unrelatedAppHwnd = new(0x8200);
            var captured = new CapturedWindow { Hwnd = capturedHwnd };

            using var log = new LoggingService(Path.Combine(root, "TabDock.log"));
            using var monitor = new WinEventMonitor(
                h => h == capturedHwnd ? captured : null,
                log,
                api,
                () => new IntPtr(0xD),
                () => unrelatedAppHwnd);

            var uncapturedForegroundEvents = new List<IntPtr>();
            monitor.UncapturedForegroundChanged += (_, h) => uncapturedForegroundEvents.Add(h);
            Assert.True(monitor.Start());

            // Alt+Tab directly from captured split guest to unrelated desktop app.
            api.Raise(unrelatedAppHwnd, NativeMethods.EVENT_SYSTEM_FOREGROUND, 0, 0);
            Assert.Equal(1, context.PendingCount);
            context.DispatchAll();

            Assert.Single(uncapturedForegroundEvents);
            Assert.Equal(unrelatedAppHwnd, uncapturedForegroundEvents[0]);
            Assert.Equal(1, monitor.Metrics.IrrelevantRejected);
            Assert.Equal(0, monitor.Metrics.Posts);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Finding 5 (PR #20 r4840484627): Global Ctrl+Alt+[ / Ctrl+Alt+] split ratio hotkeys
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding05_SplitRatioHotkeys_RegisterIndependentlyAndDispatchDeltas()
    {
        string root = Path.Combine(Path.GetTempPath(), "TabDock-CodexF5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Dictionary<string, string?> prefDefaults = ShortcutPreferences.CreateDefaultBindings();
            Assert.Equal("Ctrl+Alt+[", prefDefaults["SplitShrink"]);
            Assert.Equal("Ctrl+Alt+]", prefDefaults["SplitGrow"]);

            Assert.True(HotkeyGesture.TryParse("Ctrl+Alt+[", out HotkeyGesture shrinkGesture));
            Assert.Equal(NativeMethods.VK_OEM_4, shrinkGesture.VirtualKey);
            Assert.Equal("Ctrl+Alt+[", shrinkGesture.ToCanonicalString());

            Assert.True(HotkeyGesture.TryParse("Ctrl+Alt+]", out HotkeyGesture growGesture));
            Assert.Equal(NativeMethods.VK_OEM_6, growGesture.VirtualKey);
            Assert.Equal("Ctrl+Alt+]", growGesture.ToCanonicalString());

            var api = new FakeHotkeyApi();
            using var log = new LoggingService(Path.Combine(root, "TabDock.log"));
            using var service = new HotkeyService(log, api, new IntPtr(0x9999));

            // Simulate external conflict on SplitShrink only: tab navigation pair must remain unaffected!
            api.ConflictingVks.Add(NativeMethods.VK_OEM_4);
            service.Register();

            Assert.Equal(HotkeyRegistrationStatus.ExternalConflict, service.BindingResults[HotkeyAction.SplitShrink].Status);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.BindingResults[HotkeyAction.SplitGrow].Status);
            Assert.True(service.TabNavigationHotkeysRegistered);

            // Clear conflict and verify both register with MOD_NOREPEAT and dispatch deltas.
            api.ConflictingVks.Clear();
            service.ApplyBindings(HotkeyRegistrationPolicy.CreateDefaultBindings());
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.BindingResults[HotkeyAction.SplitShrink].Status);
            Assert.True((api.Registered[(int)HotkeyAction.SplitShrink].Mods & NativeMethods.MOD_NOREPEAT) != 0);
            Assert.True((api.Registered[(int)HotkeyAction.SplitGrow].Mods & NativeMethods.MOD_NOREPEAT) != 0);

            var deltas = new List<double>();
            service.SplitRatioHotkeyPressed += (_, args) => deltas.Add(args.Delta);
            Assert.True(service.DispatchHotkeyForTest(HotkeyAction.SplitShrink));
            Assert.True(service.DispatchHotkeyForTest(HotkeyAction.SplitGrow));
            Assert.Equal(new[] { -LayoutGeometryEngine.KeyboardNudgeStep, LayoutGeometryEngine.KeyboardNudgeStep }, deltas);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Finding 6 (PR #21 r4841162375): Dashboard delete respects Close() cancellation
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding06_DashboardDeleteGroup_RespectsContainerCloseCancellationAndFailClosedRefusal()
    {
        var group = new Group { Name = "Active Workspace" };

        // 1. User clicks Cancel (container remains open): group MUST NOT be deleted.
        int closeGroupCalls = 0;
        bool canceledResult = App.TryDeleteDashboardGroup(
            group,
            tryCloseOpenContainer: _ => true,
            isContainerStillOpen: _ => true,
            isGroupPresent: _ => true,
            closeGroup: _ => closeGroupCalls++);
        Assert.False(canceledResult);
        Assert.Equal(0, closeGroupCalls);

        // 2. Container closes cleanly (e.g. empty restored group with PersistedTabs): group IS removed.
        bool closedResult = App.TryDeleteDashboardGroup(
            group,
            tryCloseOpenContainer: _ => true,
            isContainerStillOpen: _ => false,
            isGroupPresent: _ => true,
            closeGroup: _ => closeGroupCalls++);
        Assert.True(closedResult);
        Assert.Equal(1, closeGroupCalls);

        // 3. No container open: group IS removed directly.
        bool noContainerResult = App.TryDeleteDashboardGroup(
            group,
            tryCloseOpenContainer: _ => false,
            isContainerStillOpen: _ => false,
            isGroupPresent: _ => true,
            closeGroup: _ => closeGroupCalls++);
        Assert.True(noContainerResult);
        Assert.Equal(2, closeGroupCalls);
    }

    // -------------------------------------------------------------------------
    // Finding 7 (PR #21 r4841162390): Rule engine Suggestion/AutoGroup wiring & manual exclusion
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding07_WorkspaceRuleEngine_SuggestionBannerAndManualDetachExclusion_DefaultOffZeroHooks()
    {
        using var fx = new RemediationFixture(memberCount: 1);
        var fakeHook = new FakeRuleHookHost();
        using var engine = new WorkspaceRuleEngine(
            fx.Log,
            fakeHook,
            _ => false,
            _ => false,
            isEligibleTopLevelWindow: _ => true);

        var rule = new WorkspaceRule
        {
            Name = "Docs",
            ExePath = @"C:\Apps\Notes.exe",
            WindowClass = "NotesWnd",
            Mode = WorkspaceRuleMode.Suggest,
            Enabled = true,
        };

        // Default OFF -> ZERO hooks installed.
        engine.Configure(globalEnabled: false, new[] { rule });
        Assert.False(fakeHook.IsInstalled);
        Assert.Equal(0, fakeHook.InstallCount);

        // Enable -> hook installed, suggestion raises and populates MainViewModel banner.
        var mainVm = new MainViewModel(fx.Manager);
        engine.SuggestionRaised += (_, args) => mainVm.ShowRuleSuggestion(args.Rule, args.Target, args.Rule.Name);
        engine.Configure(globalEnabled: true, new[] { rule });
        Assert.True(fakeHook.IsInstalled);

        var target = new WindowCaptureTarget(new IntPtr(0x9001), 400, "NotesWnd", "Design Doc", @"C:\Apps\Notes.exe");
        RuleEvaluationResult eval = engine.EvaluateCandidate(target);
        Assert.Equal(WorkspaceRuleDecision.Suggest, eval.Decision);
        Assert.True(mainVm.HasRuleSuggestion);
        Assert.Contains("Design Doc", mainVm.RuleSuggestionText, StringComparison.Ordinal);

        // Dismiss records manual exclusion so a new window of the same app/class is ignored.
        engine.RecordManualDetachOrClose(target.ExePath, target.ClassName);
        mainVm.DismissRuleSuggestion();
        Assert.False(mainVm.HasRuleSuggestion);

        var secondWindow = new WindowCaptureTarget(new IntPtr(0x9002), 401, "NotesWnd", "Another Doc", @"C:\Apps\Notes.exe");
        RuleEvaluationResult afterDismiss = engine.EvaluateCandidate(secondWindow);
        Assert.Equal(WorkspaceRuleDecision.IgnoredExcluded, afterDismiss.Decision);

        // Manual detach / close on GroupViewModel emits MemberManuallyDetachedOrClosed.
        Group g = fx.Manager.CreateGroup("Manual");
        g.Members.Add(fx.Members[0]);
        using var gvmGuard = new DetachGuard(new GroupViewModel(g, fx.Manager, fx.Icons, fx.Log));
        var manuallyDetached = new List<CapturedWindow>();
        gvmGuard.ViewModel.MemberManuallyDetachedOrClosed += (_, m) => manuallyDetached.Add(m);
        gvmGuard.ViewModel.DetachTabManually(gvmGuard.ViewModel.Tabs[0]);
        Assert.Single(manuallyDetached);
        Assert.Same(fx.Members[0], manuallyDetached[0]);
    }

    // -------------------------------------------------------------------------
    // Finding 8 (PR #21 r4841162400): Apply CustomLabel, IsPinned, TemplateSlotId on restore
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Finding08_WorkspaceRestoration_AppliesSlotMetadataBeforeReportingAttached()
    {
        using var fx = new RemediationFixture(memberCount: 2);
        Group group = fx.Manager.CreateGroup("Restored");
        CapturedWindow existingUnpinned = fx.Members[0];
        CapturedWindow restoredMember = fx.Members[1];
        group.Members.Add(existingUnpinned);

        var slot = new WorkspaceTemplateSlot
        {
            SlotId = "slot-pinned-editor",
            ExePath = restoredMember.ExePath,
            WindowClass = restoredMember.OriginalClassName,
            TitleHint = restoredMember.OriginalTitle,
            CustomLabel = "Main Editor",
            IsPinned = true,
        };
        var target = new WindowCaptureTarget(restoredMember.Hwnd, restoredMember.ProcessId, restoredMember.OriginalClassName, restoredMember.OriginalTitle, restoredMember.ExePath);
        var request = new RestoreItemRequest(slot, target, IsSelected: true, LaunchIfMissing: false, WorkspaceMatchTier.Tier1Exact);

        var service = new WorkspaceRestorationService(fx.Manager, fx.Icons, fx.Log, new FakeLaunchRuntime());
        RestoreBatchResult batch = await service.ExecuteRestoreAsync(
            new[] { request },
            globalAllowTemplateAppLaunch: false,
            captureTarget: (s, t) =>
            {
                group.Members.Add(restoredMember);
                return App.ApplyRestoredSlotMetadata(fx.Manager, group, s, t.Hwnd);
            });

        Assert.Equal(1, batch.AttachedCount);
        Assert.Equal("slot-pinned-editor", restoredMember.TemplateSlotId);
        Assert.Equal("Main Editor", restoredMember.CustomLabel);
        Assert.True(restoredMember.IsPinned);
        Assert.Equal(0, group.Members.IndexOf(restoredMember)); // Moved into pinned prefix.

        // Fail closed if captured member is missing after attach.
        (bool missingOk, string? missingErr) = App.ApplyRestoredSlotMetadata(fx.Manager, group, slot, new IntPtr(0xDEAD));
        Assert.False(missingOk);
        Assert.NotNull(missingErr);
    }

    // -------------------------------------------------------------------------
    // Finding 9 (PR #21 r4841162410): Enforce shared launch budget BEFORE spawning subsequent apps
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Finding09_WorkspaceRestoration_EnforcesSharedLaunchBudgetBeforeSpawningSubsequentApps()
    {
        using var fx = new RemediationFixture(memberCount: 1);
        var launchRuntime = new FakeLaunchRuntime { WaitUntilCanceled = true };
        var service = new WorkspaceRestorationService(
            fx.Manager,
            fx.Icons,
            fx.Log,
            launchRuntime,
            launchTimeout: TimeSpan.FromMilliseconds(50));

        WorkspaceTemplateSlot MakeLaunchSlot(int n) => new()
        {
            SlotId = $"launch-{n}",
            ExePath = $@"C:\Apps\Missing{n}.exe",
            WindowClass = $"MissingClass{n}",
            AllowLaunch = true,
        };

        var runningTarget = new WindowCaptureTarget(new IntPtr(0x9901), 900, "RunningClass", "Already Running", @"C:\Apps\Running.exe");
        var runningSlot = new WorkspaceTemplateSlot
        {
            SlotId = "running-slot",
            ExePath = runningTarget.ExePath,
            WindowClass = runningTarget.ClassName,
        };

        var requests = new[]
        {
            new RestoreItemRequest(MakeLaunchSlot(1), SelectedTarget: null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing),
            new RestoreItemRequest(MakeLaunchSlot(2), SelectedTarget: null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing),
            new RestoreItemRequest(MakeLaunchSlot(3), SelectedTarget: null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing),
            new RestoreItemRequest(runningSlot, SelectedTarget: runningTarget, IsSelected: true, LaunchIfMissing: false, WorkspaceMatchTier.Tier1Exact),
        };

        RestoreBatchResult result = await service.ExecuteRestoreAsync(
            requests,
            globalAllowTemplateAppLaunch: true,
            captureTarget: (_, _) => (true, null));

        // Only the 1st missing app should have been spawned before the shared budget expired.
        Assert.Equal(1, launchRuntime.StartProcessCalls);
        Assert.Equal(RestoreItemOutcome.Failed, result.Items[0].Outcome);
        Assert.Equal(RestoreItemOutcome.Failed, result.Items[1].Outcome);
        Assert.Contains("budget", result.Items[1].Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RestoreItemOutcome.Failed, result.Items[2].Outcome);
        // Already-running matched item in the same batch still attaches cleanly!
        Assert.Equal(RestoreItemOutcome.Attached, result.Items[3].Outcome);
    }

    // -------------------------------------------------------------------------
    // Finding 10 (PR #22 r4841655279): ResolveWithDegradation evaluates actual selected members
    // -------------------------------------------------------------------------

    [Fact]
    public void Finding10_ResolveWithDegradation_EvaluatesMinimaAgainstActualSelectedMembersIncludingFocusedFourth()
    {
        var content = new NativeMethods.RECT { left = 0, top = 0, right = 1000, bottom = 600 };
        ReadOnlySpan<(int Width, int Height)> minima = stackalloc (int, int)[]
        {
            (100, 100),
            (100, 100),
            (100, 100),
            (800, 100), // Focused 4th guest requires 800px width!
        };

        LayoutDegradationResult result = LayoutGeometryEngine.ResolveWithDegradation(
            content,
            LayoutPresetKind.QuadGrid,
            minima,
            primaryRatio: 0.5,
            secondaryRatio: 0.5,
            dividerPx: 0,
            focusedSlotIndex: 3);

        Assert.True(result.IsDegraded);
        // Must NOT stop at TripleMainLeft / TripleMainTop / DualColumns (all give <=500px width to slot 3).
        Assert.Equal(LayoutPresetKind.DualRows, result.EffectivePreset);
        Assert.Equal(2, result.EffectivePaneCount);
        Assert.NotNull(result.SelectedSlotIndices);
        Assert.Equal(new[] { 0, 3 }, result.SelectedSlotIndices);

        // Verify every selected pane meets its actual member's minimum with zero overlap.
        Assert.Equal(2, result.Partition.Panes.Length);
        Assert.True(result.Partition.Panes[0].Width >= 100 && result.Partition.Panes[0].Height >= 100);
        Assert.True(result.Partition.Panes[1].Width >= 800 && result.Partition.Panes[1].Height >= 100);
        Assert.Equal(result.Partition.Panes[0].bottom, result.Partition.Panes[1].top);
    }

    // -------------------------------------------------------------------------
    // PR #23 Review Finding 1 (Codex P1 r4844337167): Filter rule targets to
    // eligible top-level windows before capture (even for exe-only AutoGroup).
    // -------------------------------------------------------------------------

    [Fact]
    public void ReviewFinding01_WorkspaceRuleEngine_RejectsChildToolAndCloakedWindowsEvenForExeOnlyAutoGroup()
    {
        // Verify pure Win32 eligibility matrix matches CapturePickerViewModel.
        Assert.True(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: 0, isVisible: true, exStyle: 0,
            dwmHr: 0, isCloaked: false, title: "Editor", className: "AppWnd", processId: 100, threadId: 200));
        // Non-root ancestor -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: false, style: 0, isVisible: true, exStyle: 0,
            dwmHr: 0, isCloaked: false, title: "Child", className: "AppWnd", processId: 100, threadId: 200));
        // WS_CHILD -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: NativeMethods.WS_CHILD, isVisible: true, exStyle: 0,
            dwmHr: 0, isCloaked: false, title: "Child", className: "AppWnd", processId: 100, threadId: 200));
        // Hidden -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: 0, isVisible: false, exStyle: 0,
            dwmHr: 0, isCloaked: false, title: "Hidden", className: "AppWnd", processId: 100, threadId: 200));
        // WS_EX_TOOLWINDOW -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: 0, isVisible: true, exStyle: NativeMethods.WS_EX_TOOLWINDOW,
            dwmHr: 0, isCloaked: false, title: "Tooltip", className: "AppWnd", processId: 100, threadId: 200));
        // DWMWA_CLOAKED -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: 0, isVisible: true, exStyle: 0,
            dwmHr: 0, isCloaked: true, title: "Cloaked", className: "AppWnd", processId: 100, threadId: 200));
        // Empty title -> rejected.
        Assert.False(WorkspaceRuleEngine.EvaluateTopLevelEligibility(
            isWindow: true, isRoot: true, style: 0, isVisible: true, exStyle: 0,
            dwmHr: 0, isCloaked: false, title: "   ", className: "AppWnd", processId: 100, threadId: 200));

        // Verify WorkspaceRuleEngine rejects ineligible HWNDs even for an exe-only AutoGroup rule.
        using var fx = new RemediationFixture(memberCount: 1);
        var fakeHook = new FakeRuleHookHost();
        IntPtr childHwnd = new(0xA101);
        IntPtr toolHwnd = new(0xA102);
        IntPtr cloakedHwnd = new(0xA103);
        IntPtr topLevelHwnd = new(0xA104);

        using var engine = new WorkspaceRuleEngine(
            fx.Log,
            fakeHook,
            isOwnOrCaptured: _ => false,
            isElevatedOrIndeterminate: _ => false,
            isEligibleTopLevelWindow: h => h == topLevelHwnd);

        var exeOnlyAutoRule = new WorkspaceRule
        {
            Name = "Auto Editor",
            ExePath = @"C:\Apps\Editor.exe",
            Mode = WorkspaceRuleMode.AutoGroup,
            Enabled = true,
        };
        engine.Configure(globalEnabled: true, new[] { exeOnlyAutoRule });

        var autoGrouped = new List<IntPtr>();
        engine.AutoGroupRequested += (_, args) => autoGrouped.Add(args.Target.Hwnd);

        Assert.Equal(WorkspaceRuleDecision.IgnoredNoMatch,
            engine.EvaluateCandidate(new WindowCaptureTarget(childHwnd, 500, "Edit", "Child", @"C:\Apps\Editor.exe")).Decision);
        Assert.Equal(WorkspaceRuleDecision.IgnoredNoMatch,
            engine.EvaluateCandidate(new WindowCaptureTarget(toolHwnd, 500, "ToolWnd", "Floating Tool", @"C:\Apps\Editor.exe")).Decision);
        Assert.Equal(WorkspaceRuleDecision.IgnoredNoMatch,
            engine.EvaluateCandidate(new WindowCaptureTarget(cloakedHwnd, 500, "EditorWnd", "Cloaked", @"C:\Apps\Editor.exe")).Decision);
        Assert.Empty(autoGrouped);

        // Eligible top-level HWND still matches AutoGroup cleanly.
        Assert.Equal(WorkspaceRuleDecision.AutoGroup,
            engine.EvaluateCandidate(new WindowCaptureTarget(topLevelHwnd, 500, "EditorWnd", "Main Window", @"C:\Apps\Editor.exe")).Decision);
        Assert.Equal(new[] { topLevelHwnd }, autoGrouped);

        // App.CaptureTargetForRule also enforces IsEligibleTopLevelWindow before capture.
        string appSource = File.ReadAllText(Path.Combine(FindRepoRoot(), "App.xaml.cs"));
        Assert.Contains("WorkspaceRuleEngine.IsEligibleTopLevelWindow(target.Hwnd)", appSource, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // PR #23 Review Finding 2 (Codex P2 r4844337182 + Adversarial P1):
    // TransferTab restores BOTH source and target presentations on failure/rollback
    // and orders TabTransferred before activateInTarget.
    // -------------------------------------------------------------------------

    [Fact]
    public void ReviewFinding02_TransferTab_RestoresSourceAndTargetPresentationsAndOrdersEvents()
    {
        using var fx = new RemediationFixture(memberCount: 3);
        Group source = fx.Manager.CreateGroup("Source");
        Group target = fx.Manager.CreateGroup("Target");
        CapturedWindow moving = fx.Members[0];
        CapturedWindow targetLeft = fx.Members[1];
        CapturedWindow targetRight = fx.Members[2];
        source.Members.Add(moving);
        source.ActiveIndex = 0;
        target.Members.Add(targetLeft);
        target.Members.Add(targetRight);
        target.ActiveIndex = 0;

        // 1. When prepareTargetPresentation returns false AFTER source hid member,
        //    restoreSourcePresentation MUST run so source re-presents member.
        int sourceRestored = 0;
        int targetRolledBack = 0;
        TabTransferOutcome refused = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => true,
            prepareTargetPresentation: (_, _) => false,
            restoreSourcePresentation: () => sourceRestored++,
            rollbackTargetPresentation: () => targetRolledBack++);

        Assert.Equal(TabTransferOutcome.RejectedRecoveryPending, refused);
        Assert.Equal(1, sourceRestored);
        Assert.Equal(0, targetRolledBack);
        Assert.Contains(moving, source.Members);
        Assert.DoesNotContain(moving, target.Members);

        // 2. When prepareTargetPresentation throws AFTER source hid member,
        //    restoreSourcePresentation MUST run.
        sourceRestored = 0;
        TabTransferOutcome prepThrow = fx.Manager.TransferTab(
            source,
            target,
            moving,
            isVisibleInSource: _ => true,
            prepareTargetPresentation: (_, _) => throw new InvalidOperationException("prep boom"),
            restoreSourcePresentation: () => sourceRestored++,
            rollbackTargetPresentation: () => targetRolledBack++);

        Assert.Equal(TabTransferOutcome.RolledBackOnError, prepThrow);
        Assert.Equal(1, sourceRestored);
        Assert.Contains(moving, source.Members);
        Assert.DoesNotContain(moving, target.Members);

        // 3. When a TabTransferred observer throws AFTER prepareTargetPresentation succeeded,
        //    activateInTarget MUST NOT run, AND both rollbackTargetPresentation and
        //    restoreSourcePresentation MUST run so target resumes its split & clears foreign member.
        var fakeOps = new FakeSplitOps { HideResult = WindowHideOutcome.Hidden };
        var targetSplit = new SplitPresentationController(fakeOps, _ => true);
        Assert.True(targetSplit.DefineComposite(LayoutPresetKind.DualColumns, new[] { targetLeft, targetRight }, focusedMember: targetLeft).Committed);

        sourceRestored = 0;
        targetRolledBack = 0;
        bool activateCalled = false;
        EventHandler<TabTransferredEventArgs> throwingObserver = (_, _) => throw new InvalidOperationException("observer boom");
        fx.Manager.TabTransferred += throwingObserver;
        try
        {
            TabTransferOutcome observerFail = fx.Manager.TransferTab(
                source,
                target,
                moving,
                isVisibleInSource: _ => true,
                prepareTargetPresentation: (_, guest) => targetSplit.SuspendForGuest(guest),
                activateInTarget: (_, _) => activateCalled = true,
                restoreSourcePresentation: () => sourceRestored++,
                rollbackTargetPresentation: () =>
                {
                    targetRolledBack++;
                    targetSplit.ResumeMember(targetLeft);
                });

            Assert.Equal(TabTransferOutcome.RolledBackOnError, observerFail);
            Assert.False(activateCalled);
            Assert.Equal(1, targetRolledBack);
            Assert.Equal(1, sourceRestored);
            Assert.True(targetSplit.IsPresented);
            Assert.Same(targetLeft, targetSplit.Foreground);
            Assert.NotSame(moving, targetSplit.Foreground);
        }
        finally
        {
            fx.Manager.TabTransferred -= throwingObserver;
        }

        // 4. When activateInTarget throws AFTER TabTransferred ran, both cleanup callbacks run.
        sourceRestored = 0;
        targetRolledBack = 0;
        var callOrder = new List<string>();
        EventHandler<TabTransferredEventArgs> orderObserver = (_, _) => callOrder.Add("TabTransferred");
        fx.Manager.TabTransferred += orderObserver;
        try
        {
            TabTransferOutcome activateFail = fx.Manager.TransferTab(
                source,
                target,
                moving,
                isVisibleInSource: _ => true,
                prepareTargetPresentation: (_, guest) => targetSplit.SuspendForGuest(guest),
                activateInTarget: (_, _) =>
                {
                    callOrder.Add("activateInTarget");
                    throw new InvalidOperationException("activate boom");
                },
                restoreSourcePresentation: () => sourceRestored++,
                rollbackTargetPresentation: () =>
                {
                    targetRolledBack++;
                    targetSplit.ResumeMember(targetLeft);
                });

            Assert.Equal(TabTransferOutcome.RolledBackOnError, activateFail);
            Assert.Equal(new[] { "TabTransferred", "activateInTarget" }, callOrder);
            Assert.Equal(1, targetRolledBack);
            Assert.Equal(1, sourceRestored);
            Assert.True(targetSplit.IsPresented);
            Assert.Same(targetLeft, targetSplit.Foreground);
            Assert.Contains(moving, source.Members);
            Assert.DoesNotContain(moving, target.Members);
        }
        finally
        {
            fx.Manager.TabTransferred -= orderObserver;
        }
    }

    // -------------------------------------------------------------------------
    // PR #23 Review Finding 3 (Codex P2 r4844337198): Workspace-wide manual close
    // records rule exclusions for all live members (automatic teardown does not).
    // -------------------------------------------------------------------------

    [Fact]
    public void ReviewFinding03_WorkspaceManualClose_RecordsRuleExclusionsForAllLiveMembers_AutomaticTeardownDoesNot()
    {
        using var fx = new RemediationFixture(memberCount: 2);
        var fakeHook = new FakeRuleHookHost();
        using var engine = new WorkspaceRuleEngine(
            fx.Log,
            fakeHook,
            isOwnOrCaptured: _ => false,
            isElevatedOrIndeterminate: _ => false,
            isEligibleTopLevelWindow: _ => true);

        CapturedWindow m0 = fx.Members[0];
        CapturedWindow m1 = fx.Members[1];
        m0.ExePath = @"C:\Apps\Alpha.exe";
        m0.OriginalClassName = "AlphaWnd";
        m1.ExePath = @"C:\Apps\Beta.exe";
        m1.OriginalClassName = "BetaWnd";

        Group manualGroup = fx.Manager.CreateGroup("ManualClose");
        manualGroup.Members.Add(m0);
        manualGroup.Members.Add(m1);

        using var manualVmGuard = new DetachGuard(new GroupViewModel(manualGroup, fx.Manager, fx.Icons, fx.Log));
        manualVmGuard.ViewModel.MemberManuallyDetachedOrClosed += (_, member) =>
        {
            engine.RecordManualDetachOrClose(member.Hwnd, member.ProcessId, member.ExePath);
            engine.RecordManualDetachOrClose(member.ExePath, member.OriginalClassName);
        };

        // Simulate ContainerWindow_Closing Yes/No manual workspace close.
        manualVmGuard.ViewModel.RecordManualCloseForAllMembers();
        Assert.True(manualVmGuard.ViewModel.CloseGroup());

        Assert.True(engine.IsExcluded(m0.Hwnd, m0.ProcessId, m0.ExePath, m0.OriginalClassName));
        Assert.True(engine.IsExcluded(m1.Hwnd, m1.ProcessId, m1.ExePath, m1.OriginalClassName));
        // Reopened window of same app/class is also excluded for the session.
        Assert.True(engine.IsExcluded(new IntPtr(0xBEEF), 9999, m0.ExePath, m0.OriginalClassName));

        // Automatic teardown (SessionEnding / WinEventMonitor failure) must NOT emit manual exclusions.
        using var autoEngine = new WorkspaceRuleEngine(
            fx.Log,
            new FakeRuleHookHost(),
            isOwnOrCaptured: _ => false,
            isElevatedOrIndeterminate: _ => false,
            isEligibleTopLevelWindow: _ => true);
        Group autoGroup = fx.Manager.CreateGroup("AutoTeardown");
        autoGroup.Members.Add(m0);
        using var autoVmGuard = new DetachGuard(new GroupViewModel(autoGroup, fx.Manager, fx.Icons, fx.Log));
        int autoManualEvents = 0;
        autoVmGuard.ViewModel.MemberManuallyDetachedOrClosed += (_, _) => autoManualEvents++;
        autoVmGuard.ViewModel.ClearReleasedTabsAfterSessionEnding();

        Assert.Equal(0, autoManualEvents);
        Assert.False(autoEngine.IsExcluded(m0.Hwnd, m0.ProcessId, m0.ExePath, m0.OriginalClassName));
    }

    // -------------------------------------------------------------------------
    // PR #23 Review Finding 4 (Adversarial P2): All 3 primary manual pop-out
    // paths route through DetachTabManually, and ContainerWindow_Closing records
    // manual close exclusions before CloseGroup.
    // -------------------------------------------------------------------------

    [Fact]
    public void ReviewFinding04_ManualPopOutPathsAndWorkspaceClose_RouteThroughManualExclusionHooks()
    {
        string containerSource = File.ReadAllText(Path.Combine(FindRepoRoot(), "Views", "ContainerWindow.xaml.cs"));

        // Extract method bodies for PopOutTab, PopOutSplitHalf, and TabsListBox_MouseMove.
        string popOutTabBody = ExtractMethodSnippet(containerSource, "private void PopOutTab(TabViewModel tab)");
        Assert.Contains("_viewModel.DetachTabManually(tab);", popOutTabBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_viewModel.ReleaseTab(", popOutTabBody, StringComparison.Ordinal);

        string popOutSplitHalfBody = ExtractMethodSnippet(containerSource, "private bool PopOutSplitHalf(Button button)");
        Assert.Contains("_viewModel.DetachTabManually(target);", popOutSplitHalfBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_viewModel.ReleaseTab(", popOutSplitHalfBody, StringComparison.Ordinal);

        string mouseMoveBody = ExtractMethodSnippet(containerSource, "private void TabsListBox_MouseMove(object sender, MouseEventArgs e)");
        Assert.Contains("_viewModel.DetachTabManually(tab);", mouseMoveBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_viewModel.ReleaseTab(", mouseMoveBody, StringComparison.Ordinal);

        string closingBody = ExtractMethodSnippet(containerSource, "private void ContainerWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)");
        int firstRecord = closingBody.IndexOf("_viewModel.RecordManualCloseForAllMembers();", StringComparison.Ordinal);
        int secondRecord = closingBody.IndexOf("_viewModel.RecordManualCloseForAllMembers();", firstRecord + 1, StringComparison.Ordinal);
        Assert.True(firstRecord > 0, "Expected RecordManualCloseForAllMembers in MessageBoxResult.Yes branch.");
        Assert.True(secondRecord > firstRecord, "Expected RecordManualCloseForAllMembers in MessageBoxResult.No branch.");
    }

    private static string ExtractMethodSnippet(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature not found: {signature}");
        int braceStart = source.IndexOf('{', start);
        Assert.True(braceStart >= 0);
        int depth = 0;
        for (int i = braceStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException($"Unclosed method body for {signature}");
    }

    // -------------------------------------------------------------------------
    // Small deterministic test helpers
    // -------------------------------------------------------------------------

    private sealed class DetachGuard : IDisposable
    {
        public GroupViewModel ViewModel { get; }
        public DetachGuard(GroupViewModel vm) => ViewModel = vm;
        public void Dispose() => ViewModel.Detach();
    }

    private sealed class QueueSyncContext : SynchronizationContext
    {
        private readonly Queue<Action> _queue = new();
        public int PendingCount => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue(() => d(state));

        public void DispatchAll()
        {
            while (_queue.Count > 0)
                _queue.Dequeue()();
        }
    }

    private sealed class FakeWinEventApi : IWinEventHookApi
    {
        private NativeMethods.WinEventProc? _callback;
        private int _next = 1;

        public IntPtr Set(uint eventMin, uint eventMax, NativeMethods.WinEventProc callback, uint flags)
        {
            _callback = callback;
            return new IntPtr(_next++);
        }

        public bool Unhook(IntPtr hook) => true;

        public void Raise(IntPtr hwnd, uint eventType, int idObject, int idChild)
            => _callback?.Invoke(IntPtr.Zero, eventType, hwnd, idObject, idChild, 0, 1);
    }

    private sealed class FakeHotkeyApi : IHotkeyNativeApi
    {
        public Dictionary<int, (uint Mods, uint Vk)> Registered { get; } = new();
        public HashSet<uint> ConflictingVks { get; } = new();

        public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int lastWin32Error, out string formattedError)
        {
            if (ConflictingVks.Contains(vk))
            {
                lastWin32Error = NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED;
                formattedError = "Already registered";
                return false;
            }
            Registered[id] = (fsModifiers, vk);
            lastWin32Error = 0;
            formattedError = string.Empty;
            return true;
        }

        public bool UnregisterHotKey(IntPtr hWnd, int id) => Registered.Remove(id);
    }

    private sealed class FakeRuleHookHost : IRuleWinEventHookHost
    {
        public bool IsInstalled { get; private set; }
        public int InstallCount { get; private set; }

        public bool Install(Action<IntPtr> onWindowShown)
        {
            IsInstalled = true;
            InstallCount++;
            return true;
        }

        public void Uninstall() => IsInstalled = false;
        public void Dispose() => Uninstall();
    }

    private sealed class FakeLaunchRuntime : IProcessLaunchRuntime
    {
        public int StartProcessCalls { get; private set; }
        public bool WaitUntilCanceled { get; set; }

        public bool FileExists(string path) => true;
        public bool DirectoryExists(string path) => true;
        public FileAttributes GetAttributes(string path) => FileAttributes.Normal;

        public uint StartProcess(string canonicalExePath, IReadOnlyList<string> arguments, string? workingDirectory)
        {
            StartProcessCalls++;
            return (uint)(5000 + StartProcessCalls);
        }

        public async Task<WindowCaptureTarget?> WaitForEligibleWindowAsync(
            uint processId,
            string expectedExePath,
            string expectedWindowClass,
            Func<uint, WindowCaptureTarget?> probeExistingWindow,
            CancellationToken cancellationToken)
        {
            if (WaitUntilCanceled)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return null;
        }
    }
}
