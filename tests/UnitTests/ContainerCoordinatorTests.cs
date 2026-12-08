using System;
using System.Windows;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using Xunit;

namespace TabDock.UnitTests;

public sealed class ContainerCoordinatorTests
{
    [Fact]
    public void ChromePopupCoordinator_TracksNestedDepthAndClearAll()
    {
        var coord = new ChromePopupCoordinator();
        Assert.False(coord.IsPopupActive);
        Assert.True(coord.BeginPopup());
        Assert.True(coord.IsPopupActive);
        Assert.False(coord.BeginPopup());
        Assert.Equal(2, coord.Depth);

        Assert.False(coord.EndPopup());
        Assert.True(coord.IsPopupActive);
        Assert.True(coord.EndPopup());
        Assert.False(coord.IsPopupActive);
        Assert.False(coord.EndPopup()); // idempotent underflow guard
    }

    [Fact]
    public void ModalElevationCoordinator_TracksElevationAndDeferredClose()
    {
        var coord = new ModalElevationCoordinator();
        int raised = 0, armed = 0, cancelled = 0, restored = 0;

        Assert.False(coord.TryDeferEmptyClose());

        coord.BeginElevatedModal(
            new IntPtr(0x100),
            (_, _) => raised++,
            () => armed++);

        Assert.True(coord.IsModalOpen);
        Assert.Equal(1, raised);
        Assert.Equal(1, armed);
        Assert.True(coord.TryDeferEmptyClose());

        coord.EndElevatedModal(
            new IntPtr(0x100),
            () => cancelled++,
            _ => restored++);

        Assert.False(coord.IsModalOpen);
        Assert.Equal(1, cancelled);
        Assert.Equal(1, restored);
        Assert.True(coord.ConsumePendingClose());
        Assert.False(coord.ConsumePendingClose());
    }

    [Fact]
    public void TabDragCoordinator_EnforcesThresholdAndCompleteDrag()
    {
        var coord = new TabDragCoordinator();
        var tab = new TabViewModel(new CapturedWindow { Hwnd = new IntPtr(0x55), OriginalTitle = "A" });

        coord.BeginPotentialDrag(tab, item: null, startPoint: new Point(10, 10));
        Assert.False(coord.IsDragging);
        Assert.False(coord.UpdateDragPosition(new Point(12, 11), threshold: 4));
        Assert.True(coord.UpdateDragPosition(new Point(20, 10), threshold: 4));
        Assert.True(coord.IsDragging);

        Assert.True(coord.CompleteDrag());
        Assert.False(coord.IsDragging);
        Assert.Null(coord.DraggedTab);
    }
}
