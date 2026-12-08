using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace TabDock.Services;

/// <summary>
/// Owns chrome-popup depth tracking and tracked tab context menu lifecycle for
/// a ContainerWindow. Pure UI-thread state coordinator; native z-order work
/// remains solely inside WindowShepherdService.
/// </summary>
internal sealed class ChromePopupCoordinator
{
    private readonly HashSet<ContextMenu> _trackedMenus = new();
    private ContextMenu? _openTabContextMenu;
    private int _depth;

    internal int Depth => _depth;
    internal bool IsPopupActive => _depth > 0;
    internal ContextMenu? OpenTabContextMenu => _openTabContextMenu;
    internal bool IsOpenTabContextMenuVisible => _openTabContextMenu is { IsOpen: true };

    internal bool BeginPopup()
    {
        bool wasIdle = _depth == 0;
        _depth++;
        return wasIdle;
    }

    internal bool EndPopup()
    {
        if (_depth <= 0)
            return false;
        _depth--;
        return _depth == 0;
    }

    internal bool TrackMenu(ContextMenu menu) => _trackedMenus.Add(menu);

    internal void SetOpenTabContextMenu(ContextMenu? menu) => _openTabContextMenu = menu;

    internal bool UntrackClosedMenu(object? sender, out ContextMenu? closedMenu)
    {
        if (ReferenceEquals(_openTabContextMenu, sender))
            _openTabContextMenu = null;

        if (sender is ContextMenu menu)
        {
            closedMenu = menu;
            return _trackedMenus.Remove(menu);
        }

        closedMenu = null;
        return false;
    }

    internal IReadOnlyList<ContextMenu> ClearAll()
    {
        _openTabContextMenu = null;
        var snapshot = new List<ContextMenu>(_trackedMenus);
        _trackedMenus.Clear();
        _depth = 0;
        return snapshot;
    }
}
