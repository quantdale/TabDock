using System;
using System.IO;
using System.Linq;
using System.Windows.Input;
using TabDock.Models;
using TabDock.Services;
using TabDock.Views;
using Xunit;

namespace TabDock.UnitTests;

public sealed class EnhancedDualPaneLayoutTests
{
    private static CapturedWindow Guest(int id) => new()
    {
        TabId = Guid.NewGuid(),
        Hwnd = new IntPtr(0x7000 + id),
        ProcessId = (uint)(7000 + id),
        WindowThreadId = (uint)(8000 + id),
        WindowIdentityToken = 9000 + id,
        ExePath = $"app{id}.exe",
        OriginalClassName = "WinClass",
        OriginalTitle = $"Title {id}",
    };

    [Fact]
    public void SplitPresentationPolicy_SupportsOrientationRatioSwapAndDividerThickness()
    {
        SplitPresentationState s = SplitPresentationPolicy.DefinePair("A", "B", "A");
        Assert.Equal(LayoutPresetKind.DualColumns, s.Preset);
        Assert.Equal(0.5, s.PrimaryRatio);
        Assert.Equal(4, s.DividerThicknessDip);

        s = SplitPresentationPolicy.SetOrientation(s, LayoutPresetKind.DualRows);
        Assert.Equal(LayoutPresetKind.DualRows, s.Preset);

        s = SplitPresentationPolicy.SetRatio(s, 0.99);
        Assert.Equal(LayoutGeometryEngine.MaxRatio, s.PrimaryRatio);
        s = SplitPresentationPolicy.SetRatio(s, 0.01);
        Assert.Equal(LayoutGeometryEngine.MinRatio, s.PrimaryRatio);
        s = SplitPresentationPolicy.SetRatio(s, 0.65);
        Assert.Equal(0.65, s.PrimaryRatio, 6);

        s = SplitPresentationPolicy.SwapPanes(s);
        Assert.Equal("B", s.Left);
        Assert.Equal("A", s.Right);
        Assert.Equal("A", s.ActiveGuest); // focus preserved across swap

        s = SplitPresentationPolicy.SetDividerThicknessDip(s, 0);
        Assert.Equal(0, s.DividerThicknessDip);
    }

    [Fact]
    public void SplitPresentationController_UpdatesLayoutAndProjectsLayoutComposite()
    {
        var controller = new SplitPresentationController();
        var a = Guest(1);
        var b = Guest(2);

        controller.ConfigureLayoutDefaults(LayoutPresetKind.DualRows, 0.6, 0);
        Assert.True(controller.DefinePair(a, b, a).Committed);
        Assert.Equal(LayoutPresetKind.DualRows, controller.Preset);
        Assert.Equal(0.6, controller.PrimaryRatio, 6);
        Assert.Equal(0, controller.DividerThicknessDip);
        Assert.True(controller.IsMemberPresented(a));
        Assert.True(controller.IsMemberPresented(b));

        Assert.True(controller.SwapPanes());
        Assert.Same(b, controller.Left);
        Assert.Same(a, controller.Right);
        Assert.Same(a, controller.Foreground);

        Assert.True(controller.SetOrientation(LayoutPresetKind.DualColumns));
        Assert.True(controller.SetRatio(0.7));
        Assert.True(controller.SetDividerThicknessDip(4));

        LayoutComposite? composite = controller.ActiveComposite;
        Assert.NotNull(composite);
        Assert.Equal(LayoutPresetKind.DualColumns, composite!.Preset);
        Assert.Equal(2, composite.SlotMemberIds.Count);
        Assert.Equal(0.7, composite.PrimaryRatio, 6);
        Assert.Equal(4, composite.DividerThicknessPx);
    }

    [Fact]
    public void EnhancedSplitAffordancePolicy_ExposesSwapOrientationRatiosAndDividerToggle()
    {
        var a = Guest(1);
        var b = Guest(2);
        var state = SplitAffordancePolicy.Build(
            new[] { a, b },
            active: a,
            left: a,
            right: b,
            presented: true,
            preset: LayoutPresetKind.DualColumns,
            ratio: 0.5,
            dividerThicknessDip: 4);

        Assert.True(state.IsEnabled);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.FocusLeft && ReferenceEquals(x.Target, a));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.FocusRight && ReferenceEquals(x.Target, b));
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.SwapPanes);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.ToggleOrientation);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.SetRatioPreset && x.Ratio == 0.5);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.SetRatioPreset && x.Ratio == 0.6);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.SetRatioPreset && x.Ratio == 0.7);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.ToggleDividerMode);
        Assert.Contains(state.Actions, x => x.Kind == SplitAffordanceActionKind.EndRelationship);

        // Stale gate rejects layout actions when relationship becomes dormant or member leaves.
        var swap = state.Actions.First(x => x.Kind == SplitAffordanceActionKind.SwapPanes);
        Assert.True(SplitAffordancePolicy.IsActionCurrent(swap, new[] { a, b }, a, b, presented: true));
        Assert.False(SplitAffordancePolicy.IsActionCurrent(swap, new[] { a, b }, a, b, presented: false));
        Assert.False(SplitAffordancePolicy.IsActionCurrent(swap, new[] { a }, a, b, presented: true));
    }

    [Fact]
    public void StateV3Persistence_RoundTripsDualPaneOrientationRatioDividerAndMemberIds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock_T5_5A_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string statePath = Path.Combine(tempDir, "state.json");
            var log = new LoggingService(Path.Combine(tempDir, "test.log"));
            var persistence = new PersistenceService(log, statePath);

            var a = Guest(1);
            var b = Guest(2);
            var group = new Group { Name = "DualPane" };
            group.Members.Add(a);
            group.Members.Add(b);
            group.PersistedLayout = LayoutPersistenceMapper.ToPersistedLayout(
                LayoutPresetKind.DualRows,
                primaryRatio: 0.65,
                dividerThicknessDip: 0,
                memberTabIds: new[] { a.TabId, b.TabId },
                isRelationshipDefined: true);

            persistence.Save(new[] { group });

            var loader = new PersistenceService(log, statePath);
            var restored = loader.Load();
            Assert.Single(restored);
            Assert.NotNull(restored[0].PersistedLayout);
            Assert.Equal("DualRows", restored[0].PersistedLayout!.Mode);
            Assert.Equal("Horizontal", restored[0].PersistedLayout!.Orientation);
            Assert.Equal(0.65, restored[0].PersistedLayout!.SplitRatio, 6);
            Assert.Equal(0, restored[0].PersistedLayout!.DividerThicknessDip);
            Assert.Equal(new[] { a.TabId, b.TabId }, restored[0].PersistedLayout!.MemberTabIds);

            var resolved = LayoutPersistenceMapper.ResolveDefaults(restored[0].PersistedLayout, new LayoutPreferences());
            Assert.Equal(LayoutPresetKind.DualRows, resolved.Preset);
            Assert.Equal(0.65, resolved.PrimaryRatio, 6);
            Assert.Equal(0, resolved.DividerThicknessDip);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ContainerWindow_SourceContract_PreservesAutomationIdsAndWiresKeyboardNudgeAndSplitter()
    {
        string root = FindRepoRoot();
        string xaml = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.xaml"));
        string mainCode = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.xaml.cs"));
        string splitCode = File.ReadAllText(Path.Combine(root, "Views", "ContainerWindow.Split.cs"));

        // Existing AutomationIds preserved
        Assert.Contains("AutomationProperties.AutomationId=\"SplitAffordance\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitHalfLeft\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitHalfRight\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitCloseLeft\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitCloseRight\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitCompositeItem\"", xaml, StringComparison.Ordinal);

        // Shepherd-safe splitter popup & thumb
        Assert.Contains("x:Name=\"SplitDividerPopup\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitDividerThumb\"", xaml, StringComparison.Ordinal);

        // Keyboard nudge Ctrl+Alt+[ / ] and min-track clamping + containment invalidation
        Assert.Contains("ResolveEffectiveKey(e.Key, e.SystemKey)", mainCode, StringComparison.Ordinal);
        Assert.Contains("Key.OemOpenBrackets", mainCode, StringComparison.Ordinal);
        Assert.Contains("Key.OemCloseBrackets", mainCode, StringComparison.Ordinal);
        Assert.Contains("LayoutGeometryEngine.ClampRatioForMinima", splitCode, StringComparison.Ordinal);
        Assert.Contains("LayoutGeometryEngine.ComputeRatioFromPhysicalCursor", splitCode, StringComparison.Ordinal);
        Assert.Contains("NativeMethods.GetCursorPos", splitCode, StringComparison.Ordinal);
        Assert.Contains("NativeMethods.HWND_NOTOPMOST", splitCode, StringComparison.Ordinal);
        Assert.Contains("NativeMethods.WS_EX_NOACTIVATE", splitCode, StringComparison.Ordinal);
        Assert.Contains("NativeMethods.WS_EX_TOPMOST", splitCode, StringComparison.Ordinal);
        Assert.Contains("_paneContainment.InvalidateAll()", splitCode, StringComparison.Ordinal);

        // HandleSplitMemberRemoved hides divider popup and clears persisted split layout
        int removedIdx = mainCode.IndexOf("private void HandleSplitMemberRemoved(", StringComparison.Ordinal);
        Assert.True(removedIdx >= 0, "HandleSplitMemberRemoved must exist in ContainerWindow.xaml.cs");
        string removedBody = mainCode.Substring(removedIdx, Math.Min(1800, mainCode.Length - removedIdx));
        Assert.Contains("HideSplitDividerPopup();", removedBody, StringComparison.Ordinal);
        Assert.Contains("SyncPersistedLayoutState();", removedBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldShowSplitDividerPopup_GatesOnVisibilityMinimizeChromeModalAndWorkspaceForeground()
    {
        Assert.True(ContainerWindow.ShouldShowSplitDividerPopup(
            isSplitPresented: true,
            dividerThicknessDip: 4,
            dividerWidthPx: 6,
            dividerHeightPx: 800,
            isContainerVisible: true,
            isContainerMinimized: false,
            isChromeInteractionActive: false,
            isModalOpen: false,
            isForegroundWithinWorkspace: true));

        // 0px flush divider or zero physical rect
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 0, 6, 800, true, false, false, false, true));
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 0, 800, true, false, false, false, true));
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 0, true, false, false, false, true));
        // Split not presented
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(false, 4, 6, 800, true, false, false, false, true));
        // Container hidden or minimized
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 800, false, false, false, false, true));
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 800, true, true, false, false, true));
        // Chrome interaction or modal elevation active
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 800, true, false, true, false, true));
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 800, true, false, false, true, true));
        // Foreground outside workspace (unrelated desktop app active)
        Assert.False(ContainerWindow.ShouldShowSplitDividerPopup(true, 4, 6, 800, true, false, false, false, false));
    }

    [Fact]
    public void BuildPersistedLayoutState_ClearsStaleSplitModeAndMemberIdsAfterMemberRemoved()
    {
        var controller = new SplitPresentationController();
        var a = Guest(1);
        var b = Guest(2);

        Assert.True(controller.DefinePair(a, b, a).Committed);
        PersistedLayoutState whileSplit = ContainerWindow.BuildPersistedLayoutState(controller);
        Assert.Equal("DualColumns", whileSplit.Mode);
        Assert.Equal(new[] { a.TabId, b.TabId }, whileSplit.MemberTabIds);

        CapturedWindow? survivor = controller.HandleMemberRemoved(a);
        Assert.Same(b, survivor);

        PersistedLayoutState afterRemoval = ContainerWindow.BuildPersistedLayoutState(controller);
        Assert.Equal("Single", afterRemoval.Mode);
        Assert.Empty(afterRemoval.MemberTabIds);
    }

    [Fact]
    public void ComputeRatioFromPhysicalCursor_IsIdempotentAcrossRepeatedSamplesWithNegativeOriginAnd150Dpi()
    {
        int dividerPx = LayoutGeometryEngine.ScaleDividerDipToPhysicalPx(4, 144); // 150% DPI -> 6px
        Assert.Equal(6, dividerPx);

        // Secondary monitor with negative coordinates (1006x806 so available = 1000x800).
        var content = new NativeMethods.RECT
        {
            left = -1920,
            top = -1080,
            right = -1920 + 1006,
            bottom = -1080 + 806,
        };

        // DualColumns: cursor positioned for 0.65 ratio -> offset = 650, center of 6px divider = +3
        int colCursorX = content.left + 650 + (dividerPx / 2);
        int colCursorY = content.top + 400;
        double firstColRatio = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.DualColumns, colCursorX, colCursorY, firstMinPx: 200, secondMinPx: 200, dividerPx: dividerPx);
        Assert.Equal(0.65, firstColRatio, 6);
        for (int i = 0; i < 10; i++)
        {
            double repeated = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
                content, LayoutPresetKind.DualColumns, colCursorX, colCursorY, firstMinPx: 200, secondMinPx: 200, dividerPx: dividerPx);
            Assert.Equal(firstColRatio, repeated, 12);
        }

        // DualRows: cursor positioned for 0.35 ratio -> offset = 280, center of 6px divider = +3
        int rowCursorX = content.left + 500;
        int rowCursorY = content.top + 280 + (dividerPx / 2);
        double firstRowRatio = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.DualRows, rowCursorX, rowCursorY, firstMinPx: 150, secondMinPx: 150, dividerPx: dividerPx);
        Assert.Equal(0.35, firstRowRatio, 6);
        for (int i = 0; i < 10; i++)
        {
            double repeated = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
                content, LayoutPresetKind.DualRows, rowCursorX, rowCursorY, firstMinPx: 150, secondMinPx: 150, dividerPx: dividerPx);
            Assert.Equal(firstRowRatio, repeated, 12);
        }

        // Min-track clamping still applies when cursor is dragged beyond pane minimum
        double clampedLow = LayoutGeometryEngine.ComputeRatioFromPhysicalCursor(
            content, LayoutPresetKind.DualColumns, content.left + 10, colCursorY, firstMinPx: 300, secondMinPx: 200, dividerPx: dividerPx);
        Assert.True(clampedLow >= 0.30, $"Expected clamped ratio >= 0.30, got {clampedLow}");
    }

    [Fact]
    public void ResolveEffectiveKey_UnwrapsSystemKeyForCtrlAltBracketShortcuts()
    {
        Assert.Equal(Key.OemOpenBrackets, ContainerWindow.ResolveEffectiveKey(Key.OemOpenBrackets, Key.None));
        Assert.Equal(Key.OemCloseBrackets, ContainerWindow.ResolveEffectiveKey(Key.OemCloseBrackets, Key.None));
        Assert.Equal(Key.OemOpenBrackets, ContainerWindow.ResolveEffectiveKey(Key.System, Key.OemOpenBrackets));
        Assert.Equal(Key.OemCloseBrackets, ContainerWindow.ResolveEffectiveKey(Key.System, Key.OemCloseBrackets));
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TabDock.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("TabDock.sln not found above test output directory.");
    }
}
