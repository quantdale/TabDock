using System;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Pure decision authority for the pane-containment refusal cache (Wave 0B
/// seam). The REFUSAL STORAGE remains with the presentation layer (currently
/// <c>ContainerWindow._refusedPaneByHwnd</c>); this policy owns the DECISION
/// that storage feeds:
///
/// <code>
/// visible guest + same refused rect     => suppression allowed
/// hidden  guest + same refused rect     => suppression MUST NOT apply
/// </code>
///
/// The hidden-guest half is the minimize/restore invariant fixed in 3591ee3:
/// a guest hidden by container minimize whose native minimum previously
/// refused the rect it is being restored to must always receive a fresh
/// PositionAndShow / PositionGuestsDeferred, otherwise it is re-pinned in
/// z-order but never re-shown (permanently blank container until an unrelated
/// resize).
/// </summary>
public static class PaneContainmentPolicy
{
    /// <summary>The glue epsilon used for every requested-vs-recorded pane comparison.</summary>
    internal const int RectEpsilon = 1;

    /// <summary>
    /// True when the recorded refusal matches the requested pane rect within
    /// the glue epsilon — "the guest already refused THIS rect".
    /// </summary>
    public static bool MatchesWithinEpsilon(NativeMethods.RECT refused, NativeMethods.RECT requested)
        => MatchesWithinEpsilon(refused, requested, RectEpsilon);

    /// <summary>
    /// True when <paramref name="refused"/> matches <paramref name="requested"/>
    /// within <paramref name="epsilon"/> physical pixels on every edge (clamped
    /// to at least <see cref="RectEpsilon"/>).
    /// </summary>
    public static bool MatchesWithinEpsilon(NativeMethods.RECT refused, NativeMethods.RECT requested, int epsilon)
    {
        int effectiveEpsilon = Math.Max(RectEpsilon, epsilon);
        return Math.Abs((long)refused.left - requested.left) <= effectiveEpsilon
            && Math.Abs((long)refused.top - requested.top) <= effectiveEpsilon
            && Math.Abs((long)refused.right - requested.right) <= effectiveEpsilon
            && Math.Abs((long)refused.bottom - requested.bottom) <= effectiveEpsilon;
    }

    /// <summary>
    /// Computes the bounded physical-pixel rounding tolerance for a guest window
    /// positioned on a monitor at <paramref name="monitorDpi"/>. Per-monitor
    /// aware guests (and guests running at 1:1 scale) keep the strict 1px
    /// <see cref="RectEpsilon"/>. DPI-virtualized guests (unaware at 96 DPI or
    /// system-aware moved to a higher-DPI monitor) round origin and size
    /// independently through logical coordinates, so <c>right = left + width</c>
    /// and <c>bottom = top + height</c> can differ by up to
    /// <c>2 * ceil(scale / 2)</c> physical pixels (capped at 6px so real native
    /// minimum-size refusals are never masked).
    /// </summary>
    public static int ComputeDpiQuantizationEpsilon(int awareness, uint monitorDpi, uint systemDpi = 96)
    {
        if (awareness == DpiCapturePolicy.DpiAwarenessPerMonitor
            || !DpiCapturePolicy.IsKnownAwareness(awareness)
            || monitorDpi == 0)
        {
            return RectEpsilon;
        }

        uint guestDpi = awareness == DpiCapturePolicy.DpiAwarenessUnaware
            ? 96u
            : (systemDpi > 0 ? systemDpi : 96u);

        if (monitorDpi <= guestDpi)
            return RectEpsilon;

        double scale = (double)monitorDpi / guestDpi;
        int singleAxisRounding = (int)Math.Ceiling(scale * 0.5);
        return Math.Clamp(singleAxisRounding * 2, RectEpsilon, 6);
    }

    /// <summary>
    /// Exact rect equality, used to dedupe repeated refusal records so one
    /// persistent non-compliance produces one diagnostic, not a stream.
    /// </summary>
    public static bool IsExactSameRect(NativeMethods.RECT prior, NativeMethods.RECT rect)
        => prior.left == rect.left && prior.top == rect.top
            && prior.right == rect.right && prior.bottom == rect.bottom;

    /// <summary>
    /// The bounded non-compliance decision: skip the geometry write only when
    /// the guest is CURRENTLY VISIBLE and its recorded refusal covers the
    /// exact requested rect. A hidden guest always gets the fresh position
    /// attempt even against a stale identical refusal.
    /// </summary>
    public static bool ShouldSuppressRepositioning(
        bool guestCurrentlyVisible,
        NativeMethods.RECT refusedRect,
        NativeMethods.RECT requestedRect)
        => guestCurrentlyVisible && MatchesWithinEpsilon(refusedRect, requestedRect);

    /// <summary>
    /// The ContainerWindow_LayoutUpdated content-rect dirty-check decision:
    /// request a native re-glue only when the observed physical content rect is
    /// actionable — non-degenerate AND either the first observation or moved
    /// beyond the glue epsilon relative to the cached rect. Unchanged
    /// notifications (e.g. tab-strip reorders during a drag) and degenerate
    /// rects therefore never queue a relayout, eliminating the per-layout
    /// amplification source. Callers own the caching: only an actionable
    /// observation may overwrite the cached rect, so a degenerate candidate can
    /// never poison subsequent comparisons.
    /// </summary>
    public static bool ShouldRequestRelayoutForContentRect(
        bool hasObservedContentRect,
        NativeMethods.RECT lastObservedContentRect,
        NativeMethods.RECT candidateRect)
        => candidateRect.Width > 0
            && candidateRect.Height > 0
            && (!hasObservedContentRect || !MatchesWithinEpsilon(lastObservedContentRect, candidateRect));
}
