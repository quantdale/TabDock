using System;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Deterministic tests for hung-guest freeze isolation in
/// <see cref="WindowShepherdService"/>. Uses fake native APIs, per-instance
/// seams, and sentinel HWNDs so no real desktop window is ever touched and
/// parallel test classes cannot interfere.
/// </summary>
public sealed class HungGuestIsolationTests
{
    [Fact]
    public void Hide_HungVisibleGuest_SkipsSynchronousShowWindow_RegistersAsyncProvenance_AndReturnsHidden()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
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
    public void Hide_HungAlreadyHiddenGuest_SkipsSynchronousShowWindow_AndDoesNotBankPhantomProvenance()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Native.SetVisible(fixture.Captured.Hwnd, false);
        fixture.Service.IsHungAppWindowImpl = hwnd => hwnd == fixture.Captured.Hwnd;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(0, fixture.Native.ShowWindowCount);
        Assert.False(provenance.HasExpectedHide(fixture.Captured.Hwnd));
    }

    [Fact]
    public void Hide_ResponsiveVisibleGuest_UsesSynchronousShowWindow_AndRegistersSyncProvenance()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Service.IsHungAppWindowImpl = _ => false;

        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);

        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(1, fixture.Native.ShowWindowCount);
        Assert.Equal(NativeMethods.SW_HIDE, fixture.Native.LastShowCommand);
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
    public void SetInteractiveContainerDrag_RepeatedTransitionsAreIdempotentAndRestoreCleanly()
    {
        using ReleaseTestFixture fixture = ReleaseTestFixture.Create();
        var provenance = new GuestHideProvenance();
        fixture.Service.HideProvenance = provenance;
        fixture.Service.IsHungAppWindowImpl = _ => true;

        for (int cycle = 0; cycle < 8; cycle++)
        {
            fixture.Service.SetInteractiveContainerDrag(true);
            fixture.Service.SetInteractiveContainerDrag(true);
            fixture.Service.SetInteractiveContainerDrag(false);
            fixture.Service.SetInteractiveContainerDrag(false);
        }

        // Hung hide isolation still behaves identically after repeated drag transitions.
        WindowHideOutcome outcome = fixture.Service.Hide(fixture.Captured);
        Assert.Equal(WindowHideOutcome.Hidden, outcome);
        Assert.Equal(0, fixture.Native.ShowWindowCount);
        Assert.True(provenance.HasExpectedHide(fixture.Captured.Hwnd));
    }
}
