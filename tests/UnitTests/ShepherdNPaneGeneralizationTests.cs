using System;
using System.Collections.Generic;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

[Collection("GuestDpiPositionScope")]
public sealed class ShepherdNPaneGeneralizationTests : IDisposable
{
    private readonly Func<IntPtr, IntPtr> _origGetWindow;
    private readonly Func<IntPtr, int> _origGetAwareness;
    private readonly Func<IntPtr, IntPtr> _origSetThread;

    public ShepherdNPaneGeneralizationTests()
    {
        _origGetWindow = GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl;
        _origGetAwareness = GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl;
        _origSetThread = GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl;
    }

    public void Dispose()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _origGetWindow;
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _origGetAwareness;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = _origSetThread;
    }

    private static NativeMethods.RECT R(int l, int t, int r, int b) => new() { left = l, top = t, right = r, bottom = b };

    private static CapturedWindow Guest(int id) => new()
    {
        Hwnd = new IntPtr(0x5000 + id),
        ProcessId = (uint)(2000 + id),
        WindowThreadId = (uint)(3000 + id),
        WindowIdentityToken = 4000 + id,
        ExePath = $"guest{id}.exe",
        OriginalClassName = "TestClass",
        OriginalTitle = $"Guest {id}",
    };

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ZOrder_IsChainOrdered_SucceedsForNPanePlusContainerWithInterleavedHelpers(int paneCount)
    {
        // Build desktop z-order list with interleaved IME/helper HWNDs between each real window.
        var desktop = new List<IntPtr>();
        var chain = new IntPtr[paneCount + 1];
        for (int i = 0; i < paneCount; i++)
        {
            IntPtr pane = new IntPtr(0x100 + i);
            chain[i] = pane;
            desktop.Add(pane);
            desktop.Add(new IntPtr(0x9000 + i)); // interleaved invisible/IME helper
        }
        IntPtr container = new IntPtr(0x200);
        chain[paneCount] = container;
        desktop.Add(container);

        var nextMap = new Dictionary<IntPtr, IntPtr>();
        for (int i = 0; i < desktop.Count - 1; i++)
            nextMap[desktop[i]] = desktop[i + 1];

        Assert.True(ZOrder.IsChainOrdered(chain, h => nextMap.TryGetValue(h, out IntPtr n) ? n : IntPtr.Zero));
    }

    [Fact]
    public void ZOrder_IsChainOrdered_RejectsInversionBetweenPanesAndContainer()
    {
        IntPtr p0 = new IntPtr(0x100);
        IntPtr p1 = new IntPtr(0x101);
        IntPtr p2 = new IntPtr(0x102);
        IntPtr container = new IntPtr(0x200);

        // Actual desktop order puts p2 above p1 (inverted).
        var nextMap = new Dictionary<IntPtr, IntPtr>
        {
            [p0] = p2,
            [p2] = p1,
            [p1] = container,
        };

        ReadOnlySpan<IntPtr> expected = stackalloc IntPtr[] { p0, p1, p2, container };
        Assert.False(ZOrder.IsChainOrdered(expected, h => nextMap.TryGetValue(h, out IntPtr n) ? n : IntPtr.Zero));
    }

    [Fact]
    public void ZOrder_IsChainOrdered_RejectsEmptySingleZeroDuplicateAndCycles()
    {
        Assert.False(ZOrder.IsChainOrdered(ReadOnlySpan<IntPtr>.Empty, _ => IntPtr.Zero));
        Assert.False(ZOrder.IsChainOrdered(stackalloc IntPtr[] { new IntPtr(1) }, _ => IntPtr.Zero));
        Assert.False(ZOrder.IsChainOrdered(stackalloc IntPtr[] { new IntPtr(1), IntPtr.Zero }, _ => IntPtr.Zero));
        Assert.False(ZOrder.IsChainOrdered(stackalloc IntPtr[] { new IntPtr(1), new IntPtr(1) }, _ => IntPtr.Zero));

        int probes = 0;
        IntPtr CycleNext(IntPtr h)
        {
            probes++;
            return h == new IntPtr(1) ? new IntPtr(2) : new IntPtr(1);
        }
        Assert.False(ZOrder.IsChainOrdered(stackalloc IntPtr[] { new IntPtr(1), new IntPtr(2), new IntPtr(3) }, CycleNext));
        Assert.InRange(probes, 1, ZOrder.MaximumTraversalSteps);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void GuestDpiPositionScope_EnterForWindows_AllAwareSucceedsWithoutSwitching(int paneCount)
    {
        int setCalls = 0;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = _ => { setCalls++; return new IntPtr(1); };
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = h => h;
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = ctx =>
            ctx.ToInt64() % 2 == 0 ? DpiCapturePolicy.DpiAwarenessSystem : DpiCapturePolicy.DpiAwarenessPerMonitor;

        Span<IntPtr> hwnds = stackalloc IntPtr[paneCount];
        for (int i = 0; i < paneCount; i++)
            hwnds[i] = new IntPtr(0x1000 + i);

        using var scope = GuestDpiPositionScope.EnterForWindows(hwnds);
        Assert.True(scope.IsAvailable);
        Assert.False(scope.IsMixedAwarenessFallback);
        Assert.Equal(0, setCalls);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void GuestDpiPositionScope_EnterForWindows_AllUnawareSwitchesOnceAndRestores(int paneCount)
    {
        IntPtr previous = new IntPtr(0xBEEF);
        int switchCount = 0;
        int restoreCount = 0;
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _ => new IntPtr(0x55);
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _ => DpiCapturePolicy.DpiAwarenessUnaware;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = ctx =>
        {
            if (ctx == NativeMethods.DpiAwarenessContextUnaware)
            {
                switchCount++;
                return previous;
            }
            restoreCount++;
            Assert.Equal(previous, ctx);
            return new IntPtr(1);
        };

        Span<IntPtr> hwnds = stackalloc IntPtr[paneCount];
        for (int i = 0; i < paneCount; i++)
            hwnds[i] = new IntPtr(0x2000 + i);

        var scope = GuestDpiPositionScope.EnterForWindows(hwnds);
        Assert.True(scope.IsAvailable);
        Assert.Equal(1, switchCount);
        scope.Dispose();
        Assert.Equal(1, restoreCount);
    }

    [Fact]
    public void GuestDpiPositionScope_EnterForWindows_MixedFourPaneTriggersFallbackWithoutSwitching()
    {
        int setCalls = 0;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = _ => { setCalls++; return new IntPtr(1); };
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = h => h;
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = h =>
            h == new IntPtr(0x3003) ? DpiCapturePolicy.DpiAwarenessUnaware : DpiCapturePolicy.DpiAwarenessPerMonitor;

        ReadOnlySpan<IntPtr> hwnds = stackalloc IntPtr[]
        {
            new IntPtr(0x3000),
            new IntPtr(0x3001),
            new IntPtr(0x3002),
            new IntPtr(0x3003),
        };
        using var scope = GuestDpiPositionScope.EnterForWindows(hwnds);
        Assert.False(scope.IsAvailable);
        Assert.True(scope.IsMixedAwarenessFallback);
        Assert.Equal(0, setCalls);
    }

    [Fact]
    public void GuestDpiPositionScope_EnterForWindows_EmptySpanIsUnavailable()
    {
        using var scope = GuestDpiPositionScope.EnterForWindows(ReadOnlySpan<IntPtr>.Empty);
        Assert.False(scope.IsAvailable);
        Assert.False(scope.IsMixedAwarenessFallback);
    }

    [Fact]
    public void GuestPresentationDriftPolicy_EvaluateLayout_DetectsDriftInThirdOrFourthPane()
    {
        var healthy = new GuestPresentationDriftPolicy.GuestDriftInput(
            R(0, 0, 400, 300), R(0, 0, 400, 300), IsZoomed: false, IsIconic: false, IsVisible: true);
        var drifted = new GuestPresentationDriftPolicy.GuestDriftInput(
            R(400, 300, 800, 600), R(420, 300, 820, 600), IsZoomed: false, IsIconic: false, IsVisible: true);

        ReadOnlySpan<GuestPresentationDriftPolicy.GuestDriftInput> allHealthy = new[] { healthy, healthy, healthy, healthy };
        ReadOnlySpan<GuestPresentationDriftPolicy.GuestDriftInput> fourthDrifted = new[] { healthy, healthy, healthy, drifted };

        Assert.False(GuestPresentationDriftPolicy.EvaluateLayout(allHealthy, shouldBeVisible: true));
        Assert.True(GuestPresentationDriftPolicy.EvaluateLayout(fourthDrifted, shouldBeVisible: true));
        Assert.False(GuestPresentationDriftPolicy.EvaluateLayout(fourthDrifted, shouldBeVisible: false));
        Assert.False(GuestPresentationDriftPolicy.EvaluateLayout(ReadOnlySpan<GuestPresentationDriftPolicy.GuestDriftInput>.Empty, shouldBeVisible: true));
    }

    [Fact]
    public void GuestLifecycleService_IsMemberPresented_SupportsOneToFourPresentedPanes()
    {
        var g0 = Guest(1);
        var g1 = Guest(2);
        var g2 = Guest(3);
        var g3 = Guest(4);
        var g4 = Guest(5);
        var group = new Group();
        group.Members.Add(g0);
        group.Members.Add(g1);
        group.Members.Add(g2);
        group.Members.Add(g3);
        group.Members.Add(g4);
        group.ActiveIndex = 0;

        // Single-pane active check
        Assert.True(GuestLifecycleService.IsMemberPresented(group, g0, isInMultiPaneLayout: null));
        Assert.False(GuestLifecycleService.IsMemberPresented(group, g2, isInMultiPaneLayout: null));

        // 4-pane layout check (g0..g3 presented, g4 inactive)
        var presentedSet = new HashSet<CapturedWindow> { g0, g1, g2, g3 };
        Assert.True(GuestLifecycleService.IsMemberPresented(group, g1, presentedSet.Contains));
        Assert.True(GuestLifecycleService.IsMemberPresented(group, g3, presentedSet.Contains));
        Assert.False(GuestLifecycleService.IsMemberPresented(group, g4, presentedSet.Contains));
    }

    [Fact]
    public void WindowShepherdService_IsForegroundWithinWorkspace_SupportsFourPanesAndPopup()
    {
        IntPtr container = new IntPtr(0x10);
        IntPtr popup = new IntPtr(0x20);
        IntPtr foreign = new IntPtr(0x99);
        IntPtr ownedChild = new IntPtr(0x30);
        ReadOnlySpan<IntPtr> guests = stackalloc IntPtr[]
        {
            new IntPtr(0x101),
            new IntPtr(0x102),
            new IntPtr(0x103),
            new IntPtr(0x104),
        };

        bool IsWin(IntPtr h) => h == ownedChild || h == foreign;
        IntPtr RootOwner(IntPtr h) => h == ownedChild ? container : h;

        Assert.True(WindowShepherdService.IsForegroundWithinWorkspace(container, container, guests, popup, IsWin, RootOwner));
        Assert.True(WindowShepherdService.IsForegroundWithinWorkspace(popup, container, guests, popup, IsWin, RootOwner));
        Assert.True(WindowShepherdService.IsForegroundWithinWorkspace(new IntPtr(0x104), container, guests, popup, IsWin, RootOwner));
        Assert.True(WindowShepherdService.IsForegroundWithinWorkspace(ownedChild, container, guests, popup, IsWin, RootOwner));
        Assert.False(WindowShepherdService.IsForegroundWithinWorkspace(foreign, container, guests, popup, IsWin, RootOwner));
        Assert.False(WindowShepherdService.IsForegroundWithinWorkspace(IntPtr.Zero, container, guests, popup, IsWin, RootOwner));
    }
}
