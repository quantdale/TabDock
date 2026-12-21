using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using TabDock.Models;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Deterministic tests for hung-guest freeze isolation in
/// <see cref="WindowShepherdService"/>. Uses fake native APIs, per-instance
/// seams, and sentinel HWNDs so no real desktop window is ever touched.
/// Placed in the <c>GuestDpiPositionScope</c> collection because positioning
/// tests configure the static <see cref="GuestDpiPositionScope"/> admission
/// delegates and restore them in <see cref="Dispose"/>.
/// </summary>
[Collection("GuestDpiPositionScope")]
public sealed class HungGuestIsolationTests : IDisposable
{
    private readonly Func<IntPtr, IntPtr> _origGetWindowDpiContext;
    private readonly Func<IntPtr, int> _origGetAwarenessFromContext;

    public HungGuestIsolationTests()
    {
        _origGetWindowDpiContext = GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl;
        _origGetAwarenessFromContext = GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl;
    }

    public void Dispose()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _origGetWindowDpiContext;
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _origGetAwarenessFromContext;
    }

    private static void AdmitAllDpiScopes()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _ => new IntPtr(0x100);
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _ => DpiCapturePolicy.DpiAwarenessPerMonitor;
    }

    private static NativeMethods.RECT R(int left, int top, int right, int bottom)
        => new() { left = left, top = top, right = right, bottom = bottom };

    private readonly record struct RecordedSetWindowPos(
        IntPtr Hwnd,
        IntPtr InsertAfter,
        int X,
        int Y,
        int Width,
        int Height,
        uint Flags);

    private sealed class RecordingDeferredWindowPositionApi : IDeferredWindowPositionApi
    {
        private long _nextHdwp = 0x5000;
        public int BeginCount { get; private set; }
        public int EndCount { get; private set; }
        public List<DeferredWindowPositionEntry> DeferredEntries { get; } = new();

        public IntPtr Begin(int windowCount)
        {
            BeginCount++;
            return new IntPtr(++_nextHdwp);
        }

        public IntPtr Defer(
            IntPtr hdwp,
            IntPtr window,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags)
        {
            DeferredEntries.Add(new DeferredWindowPositionEntry(window, insertAfter, x, y, width, height, flags));
            return hdwp;
        }

        public bool End(IntPtr hdwp)
        {
            EndCount++;
            return true;
        }
    }

    [Fact]
    public void Hide_HungVisibleGuest_UsesShowWindowAsync_SkipsSynchronousShowWindow_RegistersAsyncProvenance_AndReturnsHidden()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(1, fixture.Native.ShowWindowAsyncCount);
        Assert.Equal(NativeMethods.SW_HIDE, fixture.Native.LastShowAsyncCommand);
        Assert.Equal(0, fixture.Native.ShowWindowCount);
        Assert.Single(fixture.ReadEntries());
        Assert.True(provenance.HasExpectedHide(fixture.Captured.Hwnd));

        uint now = unchecked((uint)Environment.TickCount);
        if (now == 0)
            now = 1;
        bool consumed = provenance.TryConsumeExpectedHide(
            fixture.Captured.Hwnd,
            fixture.Captured,
            now,
            out string operation);
        Assert.True(consumed);
        Assert.Equal("shepherd-hide-async", operation);
    }

    [Fact]
    public void Hide_HungAlreadyHiddenGuest_UsesShowWindowAsync_SkipsSynchronousShowWindow_AndDoesNotBankPhantomProvenance()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Native.SetVisible(fixture.Captured.Hwnd, false);
        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(1, fixture.Native.ShowWindowAsyncCount);
        Assert.Equal(NativeMethods.SW_HIDE, fixture.Native.LastShowAsyncCommand);
        Assert.Equal(0, fixture.Native.ShowWindowCount);
        Assert.False(provenance.HasExpectedHide(fixture.Captured.Hwnd));
    }

    [Fact]
    public void Hide_ResponsiveVisibleGuest_UsesSynchronousShowWindow_SkipsShowWindowAsync_AndRegistersSyncProvenance()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Service.IsHungAppWindowImpl = _ => false;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(1, fixture.Native.ShowWindowCount);
        Assert.Equal(NativeMethods.SW_HIDE, fixture.Native.LastShowCommand);
        Assert.Equal(0, fixture.Native.ShowWindowAsyncCount);
        Assert.True(provenance.HasExpectedHide(fixture.Captured.Hwnd));

        uint now = unchecked((uint)Environment.TickCount);
        if (now == 0)
            now = 1;
        bool consumed = provenance.TryConsumeExpectedHide(
            fixture.Captured.Hwnd,
            fixture.Captured,
            now,
            out string operation);
        Assert.True(consumed);
        Assert.Equal("shepherd-hide", operation);
    }

    [Fact]
    public void SetGuestWindowPos_HungGuest_PassesAsyncAndNoActivateFlags_AndSkipsCrossDpiPass2()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var calls = new List<RecordedSetWindowPos>();
        int monitorProbeCount = 0;
        IntPtr monitorA = new(0x1001);
        IntPtr monitorB = new(0x1002);

        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;
        fixture.Service.IsWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => ++monitorProbeCount == 1 ? monitorA : monitorB;
        fixture.DpiProbe.GetEffectiveDpiImpl = monitor => monitor == monitorA ? 96u : 144u;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            calls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        bool ok = fixture.Service.SetGuestWindowPos(
            fixture.Captured,
            NativeMethods.HWND_TOP,
            10,
            20,
            400,
            300,
            NativeMethods.SWP_SHOWWINDOW);

        Assert.True(ok);
        Assert.Single(calls);
        uint expectedFlags = NativeMethods.SWP_SHOWWINDOW
            | NativeMethods.SWP_ASYNCWINDOWPOS
            | NativeMethods.SWP_NOACTIVATE;
        Assert.Equal(expectedFlags, calls[0].Flags);
        Assert.Equal(0, monitorProbeCount);
    }

    [Fact]
    public void SetGuestWindowPos_SlowMoveDuringInteractiveDrag_EscalatesNextCallToAsync_AndDragEndRevertsToSync()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var calls = new List<RecordedSetWindowPos>();

        fixture.Service.IsHungAppWindowImpl = _ => false;
        fixture.Service.IsWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => new IntPtr(0x1001);
        fixture.DpiProbe.GetEffectiveDpiImpl = _ => 96u;
        fixture.Service.ElapsedMillisecondsImpl = _ => 10.0; // Exceeds 5.0 ms SlowMoveAsyncBudgetMs
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            calls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.SetInteractiveContainerDrag(true);

        // Call 1: still synchronous, but its >5 ms duration adds the guest to _asyncDuringDrag.
        Assert.True(fixture.Service.SetGuestWindowPos(
            fixture.Captured, NativeMethods.HWND_TOP, 0, 0, 500, 400, NativeMethods.SWP_SHOWWINDOW));
        Assert.Single(calls);
        Assert.Equal(0u, calls[0].Flags & NativeMethods.SWP_ASYNCWINDOWPOS);

        // Call 2: escalated to SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE while drag remains active.
        Assert.True(fixture.Service.SetGuestWindowPos(
            fixture.Captured, NativeMethods.HWND_TOP, 5, 5, 500, 400, NativeMethods.SWP_SHOWWINDOW));
        Assert.Equal(2, calls.Count);
        Assert.NotEqual(0u, calls[1].Flags & NativeMethods.SWP_ASYNCWINDOWPOS);
        Assert.NotEqual(0u, calls[1].Flags & NativeMethods.SWP_NOACTIVATE);

        // Ending drag clears _asyncDuringDrag and restores synchronous positioning.
        fixture.Service.SetInteractiveContainerDrag(false);
        Assert.True(fixture.Service.SetGuestWindowPos(
            fixture.Captured, NativeMethods.HWND_TOP, 10, 10, 500, 400, NativeMethods.SWP_SHOWWINDOW));
        Assert.Equal(3, calls.Count);
        Assert.Equal(0u, calls[2].Flags & NativeMethods.SWP_ASYNCWINDOWPOS);
    }

    [Fact]
    public void SetGuestWindowPos_CrossDpiPass2_RunsWhenHealthy_AndSkipsWhenGuestBecomesHungBetweenPasses()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        IntPtr monitorA = new(0x1001);
        IntPtr monitorB = new(0x1002);
        fixture.Service.IsWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;
        fixture.DpiProbe.GetEffectiveDpiImpl = monitor => monitor == monitorA ? 96u : 144u;

        // Positive control: healthy guest crossing 96 -> 144 DPI executes Pass 1 + Pass 2 settle.
        var healthyCalls = new List<RecordedSetWindowPos>();
        int monitorProbe = 0;
        fixture.Service.IsHungAppWindowImpl = _ => false;
        fixture.Service.MonitorFromWindowImpl = (_, _) => ++monitorProbe == 1 ? monitorA : monitorB;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            healthyCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        Assert.True(fixture.Service.SetGuestWindowPos(
            fixture.Captured, NativeMethods.HWND_TOP, 0, 0, 600, 400, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW));
        Assert.Equal(2, healthyCalls.Count);

        // Hung mid-transition: guest is healthy before Pass 1, becomes hung before Pass 2 -> Pass 2 skipped.
        var hungMidCalls = new List<RecordedSetWindowPos>();
        monitorProbe = 0;
        bool hungNow = false;
        fixture.Service.IsHungAppWindowImpl = _ => hungNow;
        fixture.Service.MonitorFromWindowImpl = (_, _) => ++monitorProbe == 1 ? monitorA : monitorB;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            hungMidCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            hungNow = true; // Guest stops pumping messages during Pass 1
            return true;
        };

        Assert.True(fixture.Service.SetGuestWindowPos(
            fixture.Captured, NativeMethods.HWND_TOP, 0, 0, 600, 400, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW));
        Assert.Single(hungMidCalls);
        Assert.Equal(2, monitorProbe);
    }

    [Fact]
    public void PositionGuestsDeferred_HungAndHealthySplit_RoutesHungViaAsyncSetWindowPos_NeverDeferWindowPos()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create(twoEntries: true);
        CapturedWindow hung = fixture.Captured;
        CapturedWindow healthy = fixture.CapturedSecond!;
        IntPtr containerHwnd = new(0x9001);

        var swpCalls = new List<RecordedSetWindowPos>();
        var deferredApi = new RecordingDeferredWindowPositionApi();

        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == hung.Hwnd;
        fixture.Service.IsWindowImpl = hwnd => hwnd == containerHwnd || hwnd == hung.Hwnd || hwnd == healthy.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => new IntPtr(0x1001);
        fixture.Service.DeferredWindowPositionApiImpl = deferredApi;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            swpCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.PositionGuestsDeferred(
            hung, R(0, 0, 500, 600),
            healthy, R(500, 0, 1000, 600),
            containerHwnd);

        Assert.Equal(0, deferredApi.BeginCount);
        Assert.Empty(deferredApi.DeferredEntries);

        RecordedSetWindowPos hungCall = Assert.Single(swpCalls, c => c.Hwnd == hung.Hwnd);
        Assert.Equal(NativeMethods.HWND_TOP, hungCall.InsertAfter);
        Assert.NotEqual(0u, hungCall.Flags & NativeMethods.SWP_ASYNCWINDOWPOS);
        Assert.NotEqual(0u, hungCall.Flags & NativeMethods.SWP_NOACTIVATE);
        Assert.NotEqual(0u, hungCall.Flags & NativeMethods.SWP_SHOWWINDOW);

        RecordedSetWindowPos healthyCall = Assert.Single(swpCalls, c => c.Hwnd == healthy.Hwnd);
        Assert.Equal(0u, healthyCall.Flags & NativeMethods.SWP_ASYNCWINDOWPOS);
    }

    [Fact]
    public void PositionGuestsDeferred_HungWithTwoHealthyPanes_ExcludesHungFromDeferWindowPosBatch()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create(twoEntries: true);
        CapturedWindow hung = fixture.Captured;
        CapturedWindow healthy1 = fixture.CapturedSecond!;
        CapturedWindow healthy2 = ReleaseTestFixture.CapturedWindowFor(3, 33, 3003, 303);
        ShepherdFakeIdentityApi thirdIdentity = ShepherdFakeIdentityApi.For(3, 33, 303, 3003);
        thirdIdentity.ReleasedCloseNonce = new IntPtr(healthy2.ReleasedCloseNonce);
        fixture.Identity.Add(thirdIdentity);
        fixture.Service.BindCapturedWindowForTesting(healthy2);

        IntPtr containerHwnd = new(0x9002);
        var swpCalls = new List<RecordedSetWindowPos>();
        var deferredApi = new RecordingDeferredWindowPositionApi();

        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == hung.Hwnd;
        fixture.Service.IsWindowImpl = hwnd =>
            hwnd == containerHwnd || hwnd == hung.Hwnd || hwnd == healthy1.Hwnd || hwnd == healthy2.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => new IntPtr(0x1001);
        fixture.Service.DeferredWindowPositionApiImpl = deferredApi;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            swpCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.PositionGuestsDeferred(
            new[]
            {
                new GuestPanePlacement(hung, R(0, 0, 300, 600)),
                new GuestPanePlacement(healthy1, R(300, 0, 600, 600)),
                new GuestPanePlacement(healthy2, R(600, 0, 900, 600)),
            },
            containerHwnd);

        // Hung pane must be positioned via async SetWindowPos and never queued in DeferWindowPos.
        RecordedSetWindowPos hungCall = Assert.Single(swpCalls, c => c.Hwnd == hung.Hwnd);
        Assert.NotEqual(0u, hungCall.Flags & NativeMethods.SWP_ASYNCWINDOWPOS);

        Assert.Equal(1, deferredApi.BeginCount);
        Assert.Equal(1, deferredApi.EndCount);
        Assert.DoesNotContain(deferredApi.DeferredEntries, e => e.Window == hung.Hwnd);
        Assert.Contains(deferredApi.DeferredEntries, e => e.Window == healthy1.Hwnd);
        Assert.Contains(deferredApi.DeferredEntries, e => e.Window == healthy2.Hwnd);
        Assert.Contains(deferredApi.DeferredEntries, e => e.Window == containerHwnd);
    }

    [Fact]
    public void PositionGuestsDeferred_AllHungSplit_RoutesBothViaAsyncSetWindowPos_NeverDeferWindowPos()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create(twoEntries: true);
        CapturedWindow hung1 = fixture.Captured;
        CapturedWindow hung2 = fixture.CapturedSecond!;
        IntPtr containerHwnd = new(0x9003);

        var swpCalls = new List<RecordedSetWindowPos>();
        var deferredApi = new RecordingDeferredWindowPositionApi();

        fixture.Service.IsHungAppWindowImpl = _ => true;
        fixture.Service.IsWindowImpl = hwnd => hwnd == containerHwnd || hwnd == hung1.Hwnd || hwnd == hung2.Hwnd;
        fixture.Service.DeferredWindowPositionApiImpl = deferredApi;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            swpCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.PositionGuestsDeferred(
            hung1, R(0, 0, 500, 600),
            hung2, R(500, 0, 1000, 600),
            containerHwnd);

        Assert.Equal(0, deferredApi.BeginCount);
        Assert.Empty(deferredApi.DeferredEntries);

        RecordedSetWindowPos firstCall = Assert.Single(swpCalls, c => c.Hwnd == hung1.Hwnd);
        Assert.Equal(NativeMethods.HWND_TOP, firstCall.InsertAfter);
        Assert.NotEqual(0u, firstCall.Flags & NativeMethods.SWP_ASYNCWINDOWPOS);

        RecordedSetWindowPos secondCall = Assert.Single(swpCalls, c => c.Hwnd == hung2.Hwnd);
        Assert.Equal(hung1.Hwnd, secondCall.InsertAfter);
        Assert.NotEqual(0u, secondCall.Flags & NativeMethods.SWP_ASYNCWINDOWPOS);
    }

    [Fact]
    public void PositionGuestsDeferred_HungPaneWithUnavailableDpiScope_RefusesAsyncSetWindowPos()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create(twoEntries: true);
        CapturedWindow hung = fixture.Captured;
        CapturedWindow healthy = fixture.CapturedSecond!;
        IntPtr containerHwnd = new(0x9004);

        // Refuse DPI admission for the hung pane while admitting the healthy pane.
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = hwnd =>
            hwnd == hung.Hwnd ? IntPtr.Zero : new IntPtr(0x100);
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _ => DpiCapturePolicy.DpiAwarenessPerMonitor;

        var swpCalls = new List<RecordedSetWindowPos>();
        var deferredApi = new RecordingDeferredWindowPositionApi();

        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == hung.Hwnd;
        fixture.Service.IsWindowImpl = hwnd => hwnd == containerHwnd || hwnd == hung.Hwnd || hwnd == healthy.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => new IntPtr(0x1001);
        fixture.Service.DeferredWindowPositionApiImpl = deferredApi;
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            swpCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.PositionGuestsDeferred(
            hung, R(0, 0, 500, 600),
            healthy, R(500, 0, 1000, 600),
            containerHwnd);

        Assert.DoesNotContain(swpCalls, c => c.Hwnd == hung.Hwnd);
        Assert.Single(swpCalls, c => c.Hwnd == healthy.Hwnd);
        Assert.Equal(0, deferredApi.BeginCount);
    }

    [Fact]
    public void PositionGuestsDeferred_SlowDeferredBatchDuringInteractiveDrag_EscalatesSyncPanesToAsync_AndDragEndRestoresBatch()
    {
        AdmitAllDpiScopes();
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create(twoEntries: true);
        CapturedWindow pane1 = fixture.Captured;
        CapturedWindow pane2 = fixture.CapturedSecond!;
        IntPtr containerHwnd = new(0x9005);

        var swpCalls = new List<RecordedSetWindowPos>();
        var deferredApi = new RecordingDeferredWindowPositionApi();

        fixture.Service.IsHungAppWindowImpl = _ => false;
        fixture.Service.IsWindowImpl = hwnd => hwnd == containerHwnd || hwnd == pane1.Hwnd || hwnd == pane2.Hwnd;
        fixture.Service.MonitorFromWindowImpl = (_, _) => new IntPtr(0x1001);
        fixture.Service.DeferredWindowPositionApiImpl = deferredApi;
        fixture.Service.ElapsedMillisecondsImpl = _ => 10.0; // Exceeds 5.0 ms SlowMoveAsyncBudgetMs
        fixture.Service.SetWindowPosImpl = (hwnd, insertAfter, x, y, w, h, flags) =>
        {
            swpCalls.Add(new RecordedSetWindowPos(hwnd, insertAfter, x, y, w, h, flags));
            return true;
        };

        fixture.Service.SetInteractiveContainerDrag(true);

        // Call 1: both healthy panes execute inside DeferWindowPos; elapsed > 5 ms escalates syncPanes.
        fixture.Service.PositionGuestsDeferred(
            pane1, R(0, 0, 500, 600),
            pane2, R(500, 0, 1000, 600),
            containerHwnd);
        Assert.Equal(1, deferredApi.BeginCount);
        Assert.Equal(1, deferredApi.EndCount);
        Assert.DoesNotContain(swpCalls, c => (c.Flags & NativeMethods.SWP_ASYNCWINDOWPOS) != 0);

        // Call 2: while drag continues, both escalated panes bypass DeferWindowPos via async SetWindowPos.
        swpCalls.Clear();
        fixture.Service.PositionGuestsDeferred(
            pane1, R(10, 0, 510, 600),
            pane2, R(510, 0, 1010, 600),
            containerHwnd);
        Assert.Equal(1, deferredApi.BeginCount);
        Assert.Single(swpCalls, c => c.Hwnd == pane1.Hwnd && (c.Flags & NativeMethods.SWP_ASYNCWINDOWPOS) != 0);
        Assert.Single(swpCalls, c => c.Hwnd == pane2.Hwnd && (c.Flags & NativeMethods.SWP_ASYNCWINDOWPOS) != 0);

        // Ending interactive drag clears _asyncDuringDrag and restores DeferWindowPos batching.
        fixture.Service.SetInteractiveContainerDrag(false);
        fixture.Service.PositionGuestsDeferred(
            pane1, R(20, 0, 520, 600),
            pane2, R(520, 0, 1020, 600),
            containerHwnd);
        Assert.Equal(2, deferredApi.BeginCount);
        Assert.Equal(2, deferredApi.EndCount);
    }

    [Fact]
    public void GetEffectiveMinTrackSize_TimeoutWithPopulatedCache_ReturnsCachedMinimum()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        fixture.Service.IsWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        bool shouldTimeout = false;
        fixture.Service.SendMessageTimeoutImpl = (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result) =>
        {
            result = IntPtr.Zero;
            if (shouldTimeout)
                return IntPtr.Zero;

            var mmi = new NativeMethods.MINMAXINFO
            {
                ptMinTrackSize = new NativeMethods.POINT { x = 320, y = 240 },
            };
            Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
            return new IntPtr(1);
        };

        (int minW, int minH, bool available) initial = fixture.Service.GetEffectiveMinTrackSize(fixture.Captured);
        Assert.Equal((320, 240, true), initial);

        shouldTimeout = true;
        (int minW, int minH, bool available) onTimeout = fixture.Service.GetEffectiveMinTrackSize(fixture.Captured);
        Assert.Equal((320, 240, true), onTimeout);
    }

    [Fact]
    public void GetEffectiveMinTrackSize_TimeoutWithoutCache_ReturnsUnconstrainedFallback()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        fixture.Service.IsWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        uint observedMsg = 0;
        uint observedFlags = 0;
        uint observedTimeout = 0;
        fixture.Service.SendMessageTimeoutImpl = (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result) =>
        {
            observedMsg = msg;
            observedFlags = flags;
            observedTimeout = timeout;
            result = IntPtr.Zero;
            return IntPtr.Zero;
        };

        (int minW, int minH, bool available) outcome = fixture.Service.GetEffectiveMinTrackSize(fixture.Captured);

        Assert.Equal((0, 0, false), outcome);
        Assert.Equal(NativeMethods.WM_GETMINMAXINFO, observedMsg);
        Assert.Equal(NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_NORMAL, observedFlags);
        Assert.Equal(WindowShepherdService.MinTrackProbeTimeoutMilliseconds, observedTimeout);
    }
}
