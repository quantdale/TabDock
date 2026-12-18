using System;
using TabDock;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Contract for <see cref="GuestDpiPositionScope"/> after the 2026-12-14
/// correction. Physical measurement on the 120/96-DPI host
/// (.agent/investigations/dpi-unaware-guest-overscale-2026-12-14.md) proved
/// that a PerMonitorV2 caller positions and reads DPI-unaware guests in
/// physical pixels, including both cross-monitor directions, while switching
/// to the unaware thread context made USER32 treat TabDock's physical rect as
/// 96-DPI logical and place the guest at 1.25× on a 125% monitor. The scope
/// therefore must never switch the calling thread's DPI context, and must
/// still fail closed when the target's awareness cannot be proven.
/// </summary>
[Collection("GuestDpiPositionScope")]
public class GuestDpiPositionScopeTests : IDisposable
{
    private readonly Func<IntPtr, IntPtr> _origGetWindow;
    private readonly Func<IntPtr, int> _origGetAwareness;
    private readonly Func<IntPtr, IntPtr> _origSetThread;
    private int _setCalls;

    public GuestDpiPositionScopeTests()
    {
        _origGetWindow = GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl;
        _origGetAwareness = GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl;
        _origSetThread = GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = _ => { _setCalls++; return new IntPtr(1); };
    }

    public void Dispose()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _origGetWindow;
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _origGetAwareness;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = _origSetThread;
    }

    private static void Awareness(int awareness)
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _ => new IntPtr(0x100);
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = _ => awareness;
    }

    [Theory]
    [InlineData(DpiCapturePolicy.DpiAwarenessUnaware)]
    [InlineData(DpiCapturePolicy.DpiAwarenessSystem)]
    [InlineData(DpiCapturePolicy.DpiAwarenessPerMonitor)]
    public void KnownAwareness_IsAvailable_AndNeverSwitchesThreadContext(int awareness)
    {
        Awareness(awareness);
        var scope = GuestDpiPositionScope.EnterForWindow(new IntPtr(0x1234));
        Assert.True(scope.IsAvailable);
        scope.Dispose();
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void UnawareGuest_RegressionGuard_NoUnawareContextSwitch()
    {
        // The defect: entering DPI_AWARENESS_CONTEXT_UNAWARE before a physical
        // SetWindowPos placed the guest at monitor-scale x the content rect.
        IntPtr requested = IntPtr.Zero;
        GuestDpiPositionScope.SetThreadDpiAwarenessContextImpl = ctx => { requested = ctx; return new IntPtr(1); };
        Awareness(DpiCapturePolicy.DpiAwarenessUnaware);
        using (GuestDpiPositionScope scope = GuestDpiPositionScope.EnterForWindow(new IntPtr(0x3333)))
            Assert.True(scope.IsAvailable);
        Assert.NotEqual(NativeMethods.DpiAwarenessContextUnaware, requested);
        Assert.Equal(IntPtr.Zero, requested);
    }

    [Fact]
    public void UnknownAwareness_IsUnavailable()
    {
        Awareness(99);
        Assert.False(GuestDpiPositionScope.EnterForWindow(new IntPtr(0x4444)).IsAvailable);
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void ZeroHwnd_IsUnavailable()
    {
        Assert.False(GuestDpiPositionScope.EnterForWindow(IntPtr.Zero).IsAvailable);
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void DestroyedHwnd_ContextProbeZero_IsUnavailable()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = _ => IntPtr.Zero;
        Assert.False(GuestDpiPositionScope.EnterForWindow(new IntPtr(0x5555)).IsAvailable);
        Assert.False(GuestDpiPositionScope.EnterForWindows(new IntPtr(0x123), new IntPtr(0x456)).IsAvailable);
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void Pair_WithZeroSecondHwnd_IsUnavailable()
    {
        Awareness(DpiCapturePolicy.DpiAwarenessPerMonitor);
        Assert.False(GuestDpiPositionScope.EnterForWindows(new IntPtr(0x123), IntPtr.Zero).IsAvailable);
    }

    [Fact]
    public void MixedAwarenessPair_IsAvailableAtomically_WithoutSwitching()
    {
        GuestDpiPositionScope.GetWindowDpiAwarenessContextImpl = hwnd =>
            hwnd == new IntPtr(0x1111) ? new IntPtr(0xA1) : new IntPtr(0xA2);
        GuestDpiPositionScope.GetAwarenessFromDpiAwarenessContextImpl = ctx =>
            ctx == new IntPtr(0xA1) ? DpiCapturePolicy.DpiAwarenessUnaware : DpiCapturePolicy.DpiAwarenessPerMonitor;

        using var scope = GuestDpiPositionScope.EnterForWindows(new IntPtr(0x1111), new IntPtr(0x2222));
        Assert.True(scope.IsAvailable);
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void EnterForAwarenessForTest_MirrorsKnownAwareness()
    {
        Assert.True(GuestDpiPositionScope.EnterForAwarenessForTest(DpiCapturePolicy.DpiAwarenessUnaware).IsAvailable);
        Assert.False(GuestDpiPositionScope.EnterForAwarenessForTest(99).IsAvailable);
        Assert.False(GuestDpiPositionScope.EnterForAwarenessForTest(-1).IsAvailable);
        Assert.Equal(0, _setCalls);
    }

    [Fact]
    public void MinTrackScaling_RemainsTheSeparateLogicalToPhysicalBoundary()
    {
        // Min-track sizes reported by an unaware guest ARE logical and still need
        // monitor scaling; that boundary is independent of positioning.
        Assert.Equal(750, SplitGeometry.ScaleUnawareLogicalToPhysical(500, 144));
        Assert.Equal(500, SplitGeometry.ScaleUnawareLogicalToPhysical(500, 96));
        Assert.False(DpiCapturePolicy.ShouldScaleUnawareMinimum(DpiCapturePolicy.DpiAwarenessPerMonitor, 144));
        Assert.False(DpiCapturePolicy.ShouldScaleUnawareMinimum(DpiCapturePolicy.DpiAwarenessSystem, 144));
        Assert.True(DpiCapturePolicy.ShouldScaleUnawareMinimum(DpiCapturePolicy.DpiAwarenessUnaware, 144));
    }
}
