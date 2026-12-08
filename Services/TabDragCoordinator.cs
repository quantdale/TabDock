using System;
using System.Windows;
using System.Windows.Controls;
using TabDock.ViewModels;

namespace TabDock.Services;

/// <summary>
/// Owns tab-strip drag gesture state (origin, threshold crossing, active
/// dragged tab/item) for ContainerWindow. Pure UI-thread state coordinator.
/// </summary>
internal sealed class TabDragCoordinator
{
    public const double DefaultDragThreshold = 8.0;

    private Point _dragStartPoint;
    private TabViewModel? _draggedTab;
    private ListBoxItem? _draggedItem;
    private bool _isDragging;

    internal TabViewModel? DraggedTab => _draggedTab;
    internal ListBoxItem? DraggedItem => _draggedItem;
    internal bool IsDragging => _isDragging;

    internal void BeginPotentialDrag(TabViewModel tab, ListBoxItem? item, Point startPoint)
    {
        _draggedTab = tab;
        _draggedItem = item;
        _dragStartPoint = startPoint;
        _isDragging = false;
    }

    internal bool UpdateDragPosition(Point currentPoint, double threshold = DefaultDragThreshold)
    {
        if (_draggedTab == null)
            return false;

        if (!_isDragging)
        {
            Vector delta = currentPoint - _dragStartPoint;
            if (Math.Abs(delta.X) > threshold || Math.Abs(delta.Y) > threshold)
                _isDragging = true;
        }

        return _isDragging;
    }

    internal bool CancelIfTabMissing(Func<TabViewModel, bool> containsTab)
    {
        if (_isDragging && (_draggedTab == null || !containsTab(_draggedTab)))
        {
            Cancel();
            return true;
        }
        return false;
    }

    internal bool CompleteDrag()
    {
        bool committed = _isDragging;
        Cancel();
        return committed;
    }

    internal void Cancel()
    {
        _draggedTab = null;
        _draggedItem = null;
        _isDragging = false;
    }
}
