using System;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Physical-pixel output of <see cref="LayoutGeometryEngine.Partition"/>:
/// exact pane rectangles (zero overlap, zero rounding gap) plus optional
/// divider gutter rectangles (empty in 0px flush mode).
/// </summary>
public readonly record struct LayoutPartitionResult(
    NativeMethods.RECT[] Panes,
    NativeMethods.RECT[] Dividers);

/// <summary>
/// Result of <see cref="LayoutGeometryEngine.ResolveWithDegradation"/>: the
/// effective preset and pane partition that fits the available content rect
/// without violating native guest minima or overlapping guests, while the
/// caller retains the full requested <see cref="LayoutComposite"/> intent for
/// automatic restoration when sufficient area returns.
/// </summary>
public readonly record struct LayoutDegradationResult(
    LayoutPresetKind EffectivePreset,
    int EffectivePaneCount,
    bool IsDegraded,
    LayoutPartitionResult Partition,
    int[]? SelectedSlotIndices = null);

/// <summary>
/// Pure, native-free physical-pixel geometry engine for TabDock's progressive
/// adaptive layout presets (1..4 panes). Guarantees:
/// - Exact physical-pixel abutment (zero overlap, zero rounding gap).
/// - Signed-origin safety (negative coordinates on secondary monitors).
/// - Explicit optional divider gutter (0px flush or PerMonitorV2 DPI-scaled DIPs).
/// - Long-saturated minimum content size propagation.
/// - Native WM_GETMINMAXINFO min-track clamping for interactive/keyboard resize.
/// </summary>
public static class LayoutGeometryEngine
{
    public const double MinRatio = 0.15;
    public const double MaxRatio = 0.85;
    public const double DefaultRatio = 0.5;
    public const double DefaultTripleColumnsPrimaryRatio = 1.0 / 3.0;
    public const double KeyboardNudgeStep = 0.05;

    public static double ClampRatio(double ratio)
    {
        if (double.IsNaN(ratio) || double.IsInfinity(ratio))
            return DefaultRatio;
        return Math.Clamp(ratio, MinRatio, MaxRatio);
    }

    public static int SlotCount(LayoutPresetKind preset) => preset switch
    {
        LayoutPresetKind.Single => 1,
        LayoutPresetKind.DualColumns => 2,
        LayoutPresetKind.DualRows => 2,
        LayoutPresetKind.TripleMainLeft => 3,
        LayoutPresetKind.TripleMainTop => 3,
        LayoutPresetKind.TripleColumns => 3,
        LayoutPresetKind.QuadGrid => 4,
        _ => 1,
    };

    /// <summary>
    /// Converts a DIP divider thickness (0 for flush, 4 for default gutter)
    /// into physical pixels using the container monitor's PerMonitorV2 DPI.
    /// </summary>
    public static int ScaleDividerDipToPhysicalPx(int dividerThicknessDip, uint monitorDpi)
    {
        if (dividerThicknessDip <= 0)
            return 0;

        uint dpi = monitorDpi == 0 ? NativeMethods.USER_DEFAULT_SCREEN_DPI : monitorDpi;
        long scaled = (long)dividerThicknessDip * dpi;
        long physical = (scaled + (NativeMethods.USER_DEFAULT_SCREEN_DPI / 2)) / NativeMethods.USER_DEFAULT_SCREEN_DPI;
        return (int)Math.Clamp(physical, 1L, int.MaxValue);
    }

    /// <summary>
    /// Partitions <paramref name="content"/> (physical screen pixels) into the
    /// exact pane rectangles and optional divider gutter rectangles for
    /// <paramref name="preset"/>.
    /// </summary>
    public static LayoutPartitionResult Partition(
        NativeMethods.RECT content,
        LayoutPresetKind preset,
        double primaryRatio = DefaultRatio,
        double secondaryRatio = DefaultRatio,
        int dividerPx = 0)
    {
        int clampedDivider = Math.Max(0, dividerPx);
        switch (preset)
        {
            case LayoutPresetKind.Single:
                return new LayoutPartitionResult(new[] { content }, Array.Empty<NativeMethods.RECT>());

            case LayoutPresetKind.DualColumns:
            {
                var (left, div, right) = SplitVertical(content, primaryRatio, clampedDivider);
                return new LayoutPartitionResult(
                    new[] { left, right },
                    clampedDivider > 0 && div.Width > 0 ? new[] { div } : Array.Empty<NativeMethods.RECT>());
            }

            case LayoutPresetKind.DualRows:
            {
                var (top, div, bottom) = SplitHorizontal(content, primaryRatio, clampedDivider);
                return new LayoutPartitionResult(
                    new[] { top, bottom },
                    clampedDivider > 0 && div.Height > 0 ? new[] { div } : Array.Empty<NativeMethods.RECT>());
            }

            case LayoutPresetKind.TripleMainLeft:
            {
                var (left, vDiv, rightRegion) = SplitVertical(content, primaryRatio, clampedDivider);
                var (topRight, hDiv, bottomRight) = SplitHorizontal(rightRegion, secondaryRatio, clampedDivider);
                var dividers = CollectNonEmptyDividers(clampedDivider, vDiv, hDiv);
                return new LayoutPartitionResult(new[] { left, topRight, bottomRight }, dividers);
            }

            case LayoutPresetKind.TripleMainTop:
            {
                var (top, hDiv, bottomRegion) = SplitHorizontal(content, primaryRatio, clampedDivider);
                var (bottomLeft, vDiv, bottomRight) = SplitVertical(bottomRegion, secondaryRatio, clampedDivider);
                var dividers = CollectNonEmptyDividers(clampedDivider, hDiv, vDiv);
                return new LayoutPartitionResult(new[] { top, bottomLeft, bottomRight }, dividers);
            }

            case LayoutPresetKind.TripleColumns:
            {
                var (c0, d0, c1, d1, c2) = SplitThreeColumns(content, primaryRatio, secondaryRatio, clampedDivider);
                var dividers = CollectNonEmptyDividers(clampedDivider, d0, d1);
                return new LayoutPartitionResult(new[] { c0, c1, c2 }, dividers);
            }

            case LayoutPresetKind.QuadGrid:
            {
                var (topRow, hDiv, bottomRow) = SplitHorizontal(content, secondaryRatio, clampedDivider);
                var (p0, vDivTop, p1) = SplitVertical(topRow, primaryRatio, clampedDivider);
                var (p2, vDivBottom, p3) = SplitVertical(bottomRow, primaryRatio, clampedDivider);
                var dividers = CollectNonEmptyDividers(clampedDivider, hDiv, vDivTop, vDivBottom);
                return new LayoutPartitionResult(new[] { p0, p1, p2, p3 }, dividers);
            }

            default:
                return new LayoutPartitionResult(new[] { content }, Array.Empty<NativeMethods.RECT>());
        }
    }

    /// <summary>
    /// Computes the minimum content size (Width, Height) in physical pixels
    /// required so every slot can satisfy its native WM_GETMINMAXINFO minimum
    /// track size under <paramref name="preset"/>, with <see cref="long"/>
    /// saturation to <see cref="int.MaxValue"/>.
    /// </summary>
    public static (int MinWidth, int MinHeight) ComputeMinContentSize(
        LayoutPresetKind preset,
        ReadOnlySpan<(int Width, int Height)> paneMinima,
        double primaryRatio = DefaultRatio,
        double secondaryRatio = DefaultRatio,
        int dividerPx = 0)
    {
        int div = Math.Max(0, dividerPx);
        static (long W, long H) MinAt(ReadOnlySpan<(int Width, int Height)> minima, int idx) => idx < minima.Length
            ? (Math.Max(0, minima[idx].Width), Math.Max(0, minima[idx].Height))
            : (0L, 0L);

        switch (preset)
        {
            case LayoutPresetKind.Single:
            {
                var m0 = MinAt(paneMinima, 0);
                return ((int)Math.Min(int.MaxValue, m0.W), (int)Math.Min(int.MaxValue, m0.H));
            }

            case LayoutPresetKind.DualColumns:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                long minW = MinAxisTwoWay(m0.W, m1.W, primaryRatio, div);
                long minH = Math.Max(m0.H, m1.H);
                return (SaturateInt(minW), SaturateInt(minH));
            }

            case LayoutPresetKind.DualRows:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                long minW = Math.Max(m0.W, m1.W);
                long minH = MinAxisTwoWay(m0.H, m1.H, primaryRatio, div);
                return (SaturateInt(minW), SaturateInt(minH));
            }

            case LayoutPresetKind.TripleMainLeft:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                var m2 = MinAt(paneMinima, 2);
                long rightMinW = Math.Max(m1.W, m2.W);
                long rightMinH = MinAxisTwoWay(m1.H, m2.H, secondaryRatio, div);
                long minW = MinAxisTwoWay(m0.W, rightMinW, primaryRatio, div);
                long minH = Math.Max(m0.H, rightMinH);
                return (SaturateInt(minW), SaturateInt(minH));
            }

            case LayoutPresetKind.TripleMainTop:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                var m2 = MinAt(paneMinima, 2);
                long bottomMinW = MinAxisTwoWay(m1.W, m2.W, secondaryRatio, div);
                long bottomMinH = Math.Max(m1.H, m2.H);
                long minW = Math.Max(m0.W, bottomMinW);
                long minH = MinAxisTwoWay(m0.H, bottomMinH, primaryRatio, div);
                return (SaturateInt(minW), SaturateInt(minH));
            }

            case LayoutPresetKind.TripleColumns:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                var m2 = MinAt(paneMinima, 2);
                long minW = MinAxisThreeWay(m0.W, m1.W, m2.W, primaryRatio, secondaryRatio, div);
                long minH = Math.Max(m0.H, Math.Max(m1.H, m2.H));
                return (SaturateInt(minW), SaturateInt(minH));
            }

            case LayoutPresetKind.QuadGrid:
            {
                var m0 = MinAt(paneMinima, 0);
                var m1 = MinAt(paneMinima, 1);
                var m2 = MinAt(paneMinima, 2);
                var m3 = MinAt(paneMinima, 3);
                long topRowW = MinAxisTwoWay(m0.W, m1.W, primaryRatio, div);
                long bottomRowW = MinAxisTwoWay(m2.W, m3.W, primaryRatio, div);
                long topRowH = Math.Max(m0.H, m1.H);
                long bottomRowH = Math.Max(m2.H, m3.H);
                long minW = Math.Max(topRowW, bottomRowW);
                long minH = MinAxisTwoWay(topRowH, bottomRowH, secondaryRatio, div);
                return (SaturateInt(minW), SaturateInt(minH));
            }

            default:
                return (0, 0);
        }
    }

    /// <summary>
    /// Clamps a requested split ratio so neither adjacent pane is shrunk below
    /// its native <c>WM_GETMINMAXINFO</c> minimum track size along the split
    /// axis, preventing resize oscillation or native refusal.
    /// </summary>
    public static double ClampRatioForMinima(
        double desiredRatio,
        int totalAxisLength,
        int firstMinPx,
        int secondMinPx,
        int dividerPx = 0)
    {
        double clamped = ClampRatio(desiredRatio);
        if (totalAxisLength <= 0)
            return clamped;

        int effDiv = Math.Clamp(dividerPx, 0, totalAxisLength);
        int avail = totalAxisLength - effDiv;
        if (avail <= 0)
            return clamped;

        int m1 = Math.Max(0, firstMinPx);
        int m2 = Math.Max(0, secondMinPx);
        long sumMin = (long)m1 + m2;
        if (sumMin >= avail)
        {
            if (sumMin == 0)
                return clamped;
            return Math.Clamp((double)m1 / sumMin, MinRatio, MaxRatio);
        }

        double minAllowed = (double)m1 / avail;
        double maxAllowed = (double)(avail - m2) / avail;

        double lo = Math.Max(MinRatio, minAllowed);
        double hi = Math.Min(MaxRatio, maxAllowed);
        double result = lo <= hi
            ? Math.Clamp(clamped, lo, hi)
            : Math.Clamp(clamped, minAllowed, maxAllowed);

        int firstLen = ComputeFirstLength(avail, result);
        if (firstLen < m1)
        {
            result = Math.Min(maxAllowed, (m1 + 0.5) / avail);
            firstLen = ComputeFirstLength(avail, result);
        }
        if (avail - firstLen < m2)
        {
            result = Math.Max(minAllowed, (double)(avail - m2) / avail);
        }

        return Math.Clamp(result, 0.0, 1.0);
    }

    /// <summary>
    /// Resolves <paramref name="requestedPreset"/> against the available
    /// physical <paramref name="content"/> rect and each pane's native
    /// <c>WM_GETMINMAXINFO</c> minimum track size. When all panes fit, returns
    /// the requested preset intact; when available area cannot satisfy all
    /// panes' minima (for example on a narrow monitor or after a monitor
    /// disconnect), steps down predictably to fewer panes (4 -> 3 -> 2 -> 1)
    /// without overlapping guests, while the caller retains the full requested
    /// <see cref="LayoutComposite"/> intent so returning to sufficient area
    /// restores the full layout automatically.
    /// </summary>
    public static LayoutDegradationResult ResolveWithDegradation(
        NativeMethods.RECT content,
        LayoutPresetKind requestedPreset,
        ReadOnlySpan<(int Width, int Height)> paneMinima,
        double primaryRatio = DefaultRatio,
        double secondaryRatio = DefaultRatio,
        int dividerPx = 0,
        int focusedSlotIndex = 0)
    {
        int totalMembers = paneMinima.Length > 0 ? paneMinima.Length : SlotCount(requestedPreset);

        if (requestedPreset == LayoutPresetKind.Single)
        {
            return new LayoutDegradationResult(
                LayoutPresetKind.Single,
                EffectivePaneCount: 1,
                IsDegraded: false,
                Partition(content, LayoutPresetKind.Single, primaryRatio, secondaryRatio, dividerPx),
                SelectVisibleSlots(totalMembers, 1, focusedSlotIndex));
        }

        if (content.Width <= 0 || content.Height <= 0)
        {
            return new LayoutDegradationResult(
                LayoutPresetKind.Single,
                EffectivePaneCount: 1,
                IsDegraded: true,
                Partition(content, LayoutPresetKind.Single, primaryRatio, secondaryRatio, dividerPx),
                SelectVisibleSlots(totalMembers, 1, focusedSlotIndex));
        }

        Span<LayoutPresetKind> chain = stackalloc LayoutPresetKind[6];
        int chainLength = BuildDegradationChain(requestedPreset, chain);
        Span<(int Width, int Height)> selectedMinimaBuffer = stackalloc (int, int)[4];
        for (int i = 0; i < chainLength; i++)
        {
            LayoutPresetKind candidate = chain[i];
            int slots = SlotCount(candidate);
            int[] selectedIndices = SelectVisibleSlots(totalMembers, slots, focusedSlotIndex);
            int evalCount = Math.Min(4, selectedIndices.Length);
            Span<(int Width, int Height)> selectedMinima = selectedMinimaBuffer.Slice(0, evalCount);
            for (int k = 0; k < evalCount; k++)
            {
                int srcIdx = selectedIndices[k];
                selectedMinima[k] = srcIdx >= 0 && srcIdx < paneMinima.Length
                    ? paneMinima[srcIdx]
                    : (0, 0);
            }

            (int minW, int minH) = ComputeMinContentSize(
                candidate,
                selectedMinima,
                primaryRatio,
                secondaryRatio,
                dividerPx);
            if (content.Width >= minW && content.Height >= minH)
            {
                LayoutPartitionResult partition = Partition(content, candidate, primaryRatio, secondaryRatio, dividerPx);
                if (SatisfiesSelectedPaneMinimaWithoutOverlap(partition.Panes, selectedMinima))
                {
                    return new LayoutDegradationResult(
                        candidate,
                        EffectivePaneCount: slots,
                        IsDegraded: candidate != requestedPreset,
                        partition,
                        selectedIndices);
                }
            }
        }

        // Fail-closed floor: even if a single guest's minimum exceeds the
        // viewport, degrade to 1 full-bleed pane (never overlap guests or
        // close/kill any guest process).
        return new LayoutDegradationResult(
            LayoutPresetKind.Single,
            EffectivePaneCount: 1,
            IsDegraded: true,
            Partition(content, LayoutPresetKind.Single, primaryRatio, secondaryRatio, dividerPx),
            SelectVisibleSlots(totalMembers, 1, focusedSlotIndex));
    }

    private static bool SatisfiesSelectedPaneMinimaWithoutOverlap(
        NativeMethods.RECT[] panes,
        ReadOnlySpan<(int Width, int Height)> selectedMinima)
    {
        if (panes == null || panes.Length == 0)
            return false;

        int checkCount = Math.Min(panes.Length, selectedMinima.Length);
        for (int i = 0; i < checkCount; i++)
        {
            if (panes[i].Width < Math.Max(0, selectedMinima[i].Width)
                || panes[i].Height < Math.Max(0, selectedMinima[i].Height))
            {
                return false;
            }
        }

        for (int i = 0; i < panes.Length; i++)
        {
            for (int j = i + 1; j < panes.Length; j++)
            {
                bool overlapsX = panes[i].left < panes[j].right && panes[j].left < panes[i].right;
                bool overlapsY = panes[i].top < panes[j].bottom && panes[j].top < panes[i].bottom;
                if (overlapsX && overlapsY)
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Selects which slot indices (0..<paramref name="memberCount"/> - 1) are
    /// visible when a composite degrades to <paramref name="effectivePaneCount"/>
    /// panes. Preserves deterministic slot order and guarantees the currently
    /// focused slot remains visible whenever <paramref name="focusedSlotIndex"/>
    /// is valid.
    /// </summary>
    public static int[] SelectVisibleSlots(int memberCount, int effectivePaneCount, int focusedSlotIndex)
    {
        if (memberCount <= 0 || effectivePaneCount <= 0)
            return Array.Empty<int>();

        int count = Math.Min(memberCount, effectivePaneCount);
        var slots = new int[count];
        for (int i = 0; i < count; i++)
            slots[i] = i;

        if (focusedSlotIndex >= count && focusedSlotIndex < memberCount)
            slots[count - 1] = focusedSlotIndex;

        return slots;
    }

    private static int BuildDegradationChain(LayoutPresetKind requested, Span<LayoutPresetKind> buffer)
    {
        switch (requested)
        {
            case LayoutPresetKind.QuadGrid:
                buffer[0] = LayoutPresetKind.QuadGrid;
                buffer[1] = LayoutPresetKind.TripleMainLeft;
                buffer[2] = LayoutPresetKind.TripleMainTop;
                buffer[3] = LayoutPresetKind.DualColumns;
                buffer[4] = LayoutPresetKind.DualRows;
                buffer[5] = LayoutPresetKind.Single;
                return 6;

            case LayoutPresetKind.TripleMainLeft:
                buffer[0] = LayoutPresetKind.TripleMainLeft;
                buffer[1] = LayoutPresetKind.DualColumns;
                buffer[2] = LayoutPresetKind.DualRows;
                buffer[3] = LayoutPresetKind.Single;
                return 4;

            case LayoutPresetKind.TripleMainTop:
                buffer[0] = LayoutPresetKind.TripleMainTop;
                buffer[1] = LayoutPresetKind.DualRows;
                buffer[2] = LayoutPresetKind.DualColumns;
                buffer[3] = LayoutPresetKind.Single;
                return 4;

            case LayoutPresetKind.TripleColumns:
                buffer[0] = LayoutPresetKind.TripleColumns;
                buffer[1] = LayoutPresetKind.DualColumns;
                buffer[2] = LayoutPresetKind.DualRows;
                buffer[3] = LayoutPresetKind.Single;
                return 4;

            case LayoutPresetKind.DualColumns:
                buffer[0] = LayoutPresetKind.DualColumns;
                buffer[1] = LayoutPresetKind.DualRows;
                buffer[2] = LayoutPresetKind.Single;
                return 3;

            case LayoutPresetKind.DualRows:
                buffer[0] = LayoutPresetKind.DualRows;
                buffer[1] = LayoutPresetKind.DualColumns;
                buffer[2] = LayoutPresetKind.Single;
                return 3;

            default:
                buffer[0] = LayoutPresetKind.Single;
                return 1;
        }
    }

    /// <summary>
    /// Returns true when the preset's first divider (<c>Dividers[0]</c>) is a
    /// horizontal bar separating top/bottom regions (<see cref="LayoutPresetKind.DualRows"/>,
    /// <see cref="LayoutPresetKind.TripleMainTop"/>, or <see cref="LayoutPresetKind.QuadGrid"/>).
    /// </summary>
    public static bool IsFirstDividerHorizontal(LayoutPresetKind preset)
        => preset is LayoutPresetKind.DualRows or LayoutPresetKind.TripleMainTop or LayoutPresetKind.QuadGrid;

    /// <summary>
    /// Computes the clamped primary (or row, for <see cref="LayoutPresetKind.QuadGrid"/>)
    /// split ratio directly from a physical screen cursor coordinate relative to
    /// the content area's physical rect. Idempotent across repeated drag ticks at
    /// the same screen coordinate (immune to Thumb/Popup offset compounding) and
    /// signed-origin safe for negative secondary-monitor coordinates.
    /// </summary>
    public static double ComputeRatioFromPhysicalCursor(
        NativeMethods.RECT content,
        LayoutPresetKind preset,
        int cursorScreenX,
        int cursorScreenY,
        int firstMinPx,
        int secondMinPx,
        int dividerPx = 0)
    {
        bool isRows = IsFirstDividerHorizontal(preset);
        int effDiv = Math.Max(0, dividerPx);
        int axisLength = isRows ? content.Height : content.Width;
        if (axisLength <= 0)
            return DefaultRatio;

        double available = Math.Max(1.0, axisLength - effDiv);
        double offset = isRows
            ? (cursorScreenY - content.top - (effDiv / 2.0))
            : (cursorScreenX - content.left - (effDiv / 2.0));
        double desiredRatio = offset / available;

        return ClampRatioForMinima(
            desiredRatio,
            axisLength,
            firstMinPx,
            secondMinPx,
            effDiv);
    }

    private static int ComputeFirstLength(int available, double ratio)
    {
        if (available <= 0)
            return 0;
        double r = double.IsNaN(ratio) || double.IsInfinity(ratio) ? DefaultRatio : Math.Clamp(ratio, 0.0, 1.0);
        if (r == 0.5)
            return available / 2;
        return Math.Clamp((int)Math.Floor(available * r), 0, available);
    }

    private static (NativeMethods.RECT First, NativeMethods.RECT Divider, NativeMethods.RECT Second) SplitVertical(
        NativeMethods.RECT rect,
        double ratio,
        int dividerPx)
    {
        int width = Math.Max(0, rect.Width);
        int effDiv = Math.Clamp(dividerPx, 0, width);
        int avail = width - effDiv;
        int firstW = ComputeFirstLength(avail, ratio);

        var first = new NativeMethods.RECT
        {
            left = rect.left,
            top = rect.top,
            right = rect.left + firstW,
            bottom = rect.bottom,
        };
        var divider = new NativeMethods.RECT
        {
            left = first.right,
            top = rect.top,
            right = first.right + effDiv,
            bottom = rect.bottom,
        };
        var second = new NativeMethods.RECT
        {
            left = divider.right,
            top = rect.top,
            right = rect.right,
            bottom = rect.bottom,
        };
        return (first, divider, second);
    }

    private static (NativeMethods.RECT First, NativeMethods.RECT Divider, NativeMethods.RECT Second) SplitHorizontal(
        NativeMethods.RECT rect,
        double ratio,
        int dividerPx)
    {
        int height = Math.Max(0, rect.Height);
        int effDiv = Math.Clamp(dividerPx, 0, height);
        int avail = height - effDiv;
        int firstH = ComputeFirstLength(avail, ratio);

        var first = new NativeMethods.RECT
        {
            left = rect.left,
            top = rect.top,
            right = rect.right,
            bottom = rect.top + firstH,
        };
        var divider = new NativeMethods.RECT
        {
            left = rect.left,
            top = first.bottom,
            right = rect.right,
            bottom = first.bottom + effDiv,
        };
        var second = new NativeMethods.RECT
        {
            left = rect.left,
            top = divider.bottom,
            right = rect.right,
            bottom = rect.bottom,
        };
        return (first, divider, second);
    }

    private static (NativeMethods.RECT C0, NativeMethods.RECT D0, NativeMethods.RECT C1, NativeMethods.RECT D1, NativeMethods.RECT C2)
        SplitThreeColumns(NativeMethods.RECT rect, double primaryRatio, double secondaryRatio, int dividerPx)
    {
        int width = Math.Max(0, rect.Width);
        int totalDiv = (int)Math.Min((long)Math.Max(0, dividerPx) * 2L, width);
        int d0W = totalDiv / 2;
        int d1W = totalDiv - d0W;
        int avail = width - totalDiv;

        double r0 = double.IsNaN(primaryRatio) || double.IsInfinity(primaryRatio)
            ? DefaultTripleColumnsPrimaryRatio
            : Math.Clamp(primaryRatio, 0.0, 1.0);
        int w0 = ComputeFirstLength(avail, r0);
        int rem = avail - w0;
        int w1 = ComputeFirstLength(rem, secondaryRatio);

        var c0 = new NativeMethods.RECT { left = rect.left, top = rect.top, right = rect.left + w0, bottom = rect.bottom };
        var d0 = new NativeMethods.RECT { left = c0.right, top = rect.top, right = c0.right + d0W, bottom = rect.bottom };
        var c1 = new NativeMethods.RECT { left = d0.right, top = rect.top, right = d0.right + w1, bottom = rect.bottom };
        var d1 = new NativeMethods.RECT { left = c1.right, top = rect.top, right = c1.right + d1W, bottom = rect.bottom };
        var c2 = new NativeMethods.RECT { left = d1.right, top = rect.top, right = rect.right, bottom = rect.bottom };
        return (c0, d0, c1, d1, c2);
    }

    private static NativeMethods.RECT[] CollectNonEmptyDividers(int dividerPx, params NativeMethods.RECT[] candidates)
    {
        if (dividerPx <= 0)
            return Array.Empty<NativeMethods.RECT>();

        int count = 0;
        for (int i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].Width > 0 && candidates[i].Height > 0)
                count++;
        }

        if (count == 0)
            return Array.Empty<NativeMethods.RECT>();

        var result = new NativeMethods.RECT[count];
        int idx = 0;
        for (int i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].Width > 0 && candidates[i].Height > 0)
                result[idx++] = candidates[i];
        }
        return result;
    }

    private static long MinAxisTwoWay(long firstMin, long secondMin, double ratio, int dividerPx)
    {
        firstMin = Math.Max(0L, firstMin);
        secondMin = Math.Max(0L, secondMin);
        long div = Math.Max(0L, dividerPx);
        double r = ClampRatio(ratio);

        if (r == 0.5)
        {
            long exactHalf = Math.Max(2L * firstMin, Math.Max(0L, 2L * secondMin - 1L));
            exactHalf = Math.Max(exactHalf, SaturateAdd(firstMin, secondMin));
            return SaturateAdd(exactHalf, div);
        }

        long a1 = firstMin == 0 ? 0L : (long)Math.Ceiling(firstMin / r);
        while (a1 > 0 && (long)Math.Floor((a1 - 1) * r) >= firstMin)
            a1--;
        while ((long)Math.Floor(a1 * r) < firstMin)
            a1++;

        long a2 = secondMin == 0 ? 0L : (long)Math.Ceiling(secondMin / (1.0 - r));
        while (a2 > 0 && (a2 - 1) - (long)Math.Floor((a2 - 1) * r) >= secondMin)
            a2--;
        while (a2 - (long)Math.Floor(a2 * r) < secondMin)
            a2++;

        long avail = Math.Max(Math.Max(a1, a2), SaturateAdd(firstMin, secondMin));
        return SaturateAdd(avail, div);
    }

    private static long MinAxisThreeWay(long m0, long m1, long m2, double primaryRatio, double secondaryRatio, int dividerPx)
    {
        long remMin = MinAxisTwoWay(m1, m2, secondaryRatio, 0);
        long totalAvail = MinAxisTwoWay(m0, remMin, primaryRatio, 0);
        return SaturateAdd(totalAvail, 2L * Math.Max(0L, dividerPx));
    }

    private static long SaturateAdd(long a, long b)
    {
        if (a >= int.MaxValue || b >= int.MaxValue)
            return int.MaxValue;
        long sum = a + b;
        return sum > int.MaxValue ? int.MaxValue : sum;
    }

    private static int SaturateInt(long value)
        => value <= 0 ? 0 : (int)Math.Min(int.MaxValue, value);
}
