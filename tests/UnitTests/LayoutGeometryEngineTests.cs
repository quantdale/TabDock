using System;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class LayoutGeometryEngineTests
{
    private static NativeMethods.RECT Rect(int l, int t, int r, int b) => new() { left = l, top = t, right = r, bottom = b };

    private static bool Overlaps(NativeMethods.RECT a, NativeMethods.RECT b)
        => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;

    private static void AssertExactTiling(NativeMethods.RECT content, LayoutPartitionResult result, int expectedPaneCount, int dividerPx)
    {
        Assert.Equal(expectedPaneCount, result.Panes.Length);
        if (dividerPx == 0)
            Assert.Empty(result.Dividers);

        long totalArea = 0;
        var all = new NativeMethods.RECT[result.Panes.Length + result.Dividers.Length];
        Array.Copy(result.Panes, 0, all, 0, result.Panes.Length);
        Array.Copy(result.Dividers, 0, all, result.Panes.Length, result.Dividers.Length);

        for (int i = 0; i < all.Length; i++)
        {
            NativeMethods.RECT r = all[i];
            Assert.True(r.left <= r.right, $"Inverted X rect {i}");
            Assert.True(r.top <= r.bottom, $"Inverted Y rect {i}");
            Assert.True(r.left >= content.left && r.right <= content.right, $"Rect {i} outside X bounds");
            Assert.True(r.top >= content.top && r.bottom <= content.bottom, $"Rect {i} outside Y bounds");
            totalArea += (long)r.Width * r.Height;

            for (int j = i + 1; j < all.Length; j++)
            {
                Assert.False(Overlaps(r, all[j]), $"Rects {i} and {j} overlap");
            }
        }

        long expectedArea = (long)Math.Max(0, content.Width) * Math.Max(0, content.Height);
        Assert.Equal(expectedArea, totalArea);
    }

    [Theory]
    [InlineData(LayoutPresetKind.Single, 1)]
    [InlineData(LayoutPresetKind.DualColumns, 2)]
    [InlineData(LayoutPresetKind.DualRows, 2)]
    [InlineData(LayoutPresetKind.TripleMainLeft, 3)]
    [InlineData(LayoutPresetKind.TripleMainTop, 3)]
    [InlineData(LayoutPresetKind.TripleColumns, 3)]
    [InlineData(LayoutPresetKind.QuadGrid, 4)]
    public void Partition_AllSevenPresets_ExactPixelAbutment_FlushAndGutter(LayoutPresetKind preset, int expectedPanes)
    {
        NativeMethods.RECT[] rects =
        {
            Rect(0, 0, 1920, 1080),
            Rect(0, 0, 1921, 1081),
            Rect(-1920, -1080, -1, -1),
            Rect(-500, 200, 641, 901),
        };

        foreach (NativeMethods.RECT content in rects)
        {
            foreach (int dividerPx in new[] { 0, 4, 5, 6, 7, 8 })
            {
                double primary = preset == LayoutPresetKind.TripleColumns ? 1.0 / 3.0 : 0.6;
                var result = LayoutGeometryEngine.Partition(content, preset, primary, 0.4, dividerPx);
                AssertExactTiling(content, result, expectedPanes, dividerPx);
            }
        }
    }

    [Theory]
    [InlineData(0, 96u, 0)]
    [InlineData(0, 192u, 0)]
    [InlineData(4, 96u, 4)]
    [InlineData(4, 120u, 5)]
    [InlineData(4, 144u, 6)]
    [InlineData(4, 168u, 7)]
    [InlineData(4, 192u, 8)]
    public void ScaleDividerDipToPhysicalPx_MatchesPerMonitorV2DpiMatrix(int dip, uint dpi, int expectedPx)
    {
        Assert.Equal(expectedPx, LayoutGeometryEngine.ScaleDividerDipToPhysicalPx(dip, dpi));
    }

    [Fact]
    public void ClampRatioForMinima_PreventsShrinkingBelowNativeGuestMinimum()
    {
        // Guest 1 has MinTrackSize.Width = 500 inside a 1000px container.
        double clampedLow = LayoutGeometryEngine.ClampRatioForMinima(
            desiredRatio: 0.2,
            totalAxisLength: 1000,
            firstMinPx: 500,
            secondMinPx: 200,
            dividerPx: 0);

        var partition = LayoutGeometryEngine.Partition(Rect(0, 0, 1000, 600), LayoutPresetKind.DualColumns, clampedLow, 0.5, 0);
        Assert.True(partition.Panes[0].Width >= 500);
        Assert.True(partition.Panes[1].Width >= 200);

        // With 6px (150% DPI) gutter, guest 2 has MinTrackSize.Width = 450 inside 1000px container.
        double clampedHigh = LayoutGeometryEngine.ClampRatioForMinima(
            desiredRatio: 0.85,
            totalAxisLength: 1000,
            firstMinPx: 200,
            secondMinPx: 450,
            dividerPx: 6);

        var partitionGutter = LayoutGeometryEngine.Partition(Rect(0, 0, 1000, 600), LayoutPresetKind.DualColumns, clampedHigh, 0.5, 6);
        Assert.True(partitionGutter.Panes[0].Width >= 200);
        Assert.True(partitionGutter.Panes[1].Width >= 450);
        Assert.Single(partitionGutter.Dividers);
        Assert.Equal(6, partitionGutter.Dividers[0].Width);
    }

    [Fact]
    public void ComputeMinContentSize_SaturatesInsteadOfWrappingOnLargeNativeMinima()
    {
        ReadOnlySpan<(int Width, int Height)> huge = new[]
        {
            (int.MaxValue, int.MaxValue),
            (int.MaxValue, int.MaxValue),
            (int.MaxValue, int.MaxValue),
            (int.MaxValue, int.MaxValue),
        };

        foreach (LayoutPresetKind preset in Enum.GetValues<LayoutPresetKind>())
        {
            var (minW, minH) = LayoutGeometryEngine.ComputeMinContentSize(preset, huge, 0.6, 0.4, dividerPx: 8);
            Assert.Equal(int.MaxValue, minW);
            Assert.Equal(int.MaxValue, minH);
        }
    }

    [Fact]
    public void ComputeMinContentSize_SatisfiesPartitionForAllSevenPresets()
    {
        ReadOnlySpan<(int Width, int Height)> minima = new[]
        {
            (320, 240),
            (280, 200),
            (260, 180),
            (300, 220),
        };

        foreach (LayoutPresetKind preset in Enum.GetValues<LayoutPresetKind>())
        {
            int slots = LayoutGeometryEngine.SlotCount(preset);
            double r1 = preset == LayoutPresetKind.TripleColumns ? 1.0 / 3.0 : 0.6;
            double r2 = 0.45;
            const int dividerPx = 6;
            var (minW, minH) = LayoutGeometryEngine.ComputeMinContentSize(preset, minima[..slots], r1, r2, dividerPx);
            var partition = LayoutGeometryEngine.Partition(Rect(0, 0, minW, minH), preset, r1, r2, dividerPx);

            for (int i = 0; i < slots; i++)
            {
                Assert.True(partition.Panes[i].Width >= minima[i].Width,
                    $"Preset {preset} pane {i} width {partition.Panes[i].Width} < min {minima[i].Width}");
                Assert.True(partition.Panes[i].Height >= minima[i].Height,
                    $"Preset {preset} pane {i} height {partition.Panes[i].Height} < min {minima[i].Height}");
            }
        }
    }

    [Fact]
    public void Partition_SeededFuzz_ZeroOverlapsZeroGapsAcrossAllPresetsAndNegativeOrigins()
    {
        var random = new Random(20261208);
        LayoutPresetKind[] presets = Enum.GetValues<LayoutPresetKind>();
        int[] dividers = { 0, 4, 5, 6, 7, 8 };

        for (int i = 0; i < 2000; i++)
        {
            LayoutPresetKind preset = presets[random.Next(presets.Length)];
            int left = random.Next(-3840, 3840);
            int top = random.Next(-2160, 2160);
            int width = random.Next(20, 4000);
            int height = random.Next(20, 2500);
            double r1 = 0.15 + random.NextDouble() * 0.70;
            double r2 = 0.15 + random.NextDouble() * 0.70;
            int dividerPx = dividers[random.Next(dividers.Length)];

            var content = Rect(left, top, left + width, top + height);
            var result = LayoutGeometryEngine.Partition(content, preset, r1, r2, dividerPx);
            AssertExactTiling(content, result, LayoutGeometryEngine.SlotCount(preset), dividerPx);
        }
    }
}
