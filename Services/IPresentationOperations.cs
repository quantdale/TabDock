using System;
using System.Collections.Generic;

namespace TabDock.Services;

/// <summary>
/// One guest and its assigned physical screen-pixel rectangle inside an
/// atomic deferred multi-pane placement batch.
/// </summary>
public readonly record struct GuestPanePlacement(Models.CapturedWindow Guest, NativeMethods.RECT Rect);

/// <summary>
/// Minimal presentation seam so split-transition logic can drive
/// hide/show/position/foreground without real windows. Production delegates to
/// <see cref="WindowShepherdService"/> (via the view's ShepherdPresentationOps
/// shim); unit tests substitute deterministic fakes.
/// </summary>
public interface IPresentationOperations
{
    WindowHideOutcome Hide(Models.CapturedWindow window);
    void PositionAndShow(Models.CapturedWindow window, IntPtr containerHwnd, NativeMethods.RECT screenRect);
    void PositionGuestsDeferred(Models.CapturedWindow top, NativeMethods.RECT topRect, Models.CapturedWindow bottom, NativeMethods.RECT bottomRect, IntPtr containerHwnd);
    void PositionGuestsDeferred(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd)
    {
        if (orderedPanes == null || orderedPanes.Count == 0)
            return;
        if (orderedPanes.Count == 1)
        {
            PositionAndShow(orderedPanes[0].Guest, containerHwnd, orderedPanes[0].Rect);
            return;
        }

        PositionGuestsDeferred(
            orderedPanes[0].Guest,
            orderedPanes[0].Rect,
            orderedPanes[1].Guest,
            orderedPanes[1].Rect,
            containerHwnd);
    }
    void SetForeground(Models.CapturedWindow window);
    void PairZOrderBehind(IntPtr containerHwnd, Models.CapturedWindow guest);
    bool IsCurrentCapturedWindow(Models.CapturedWindow window);
}
