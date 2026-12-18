using System;
using System.Collections.Generic;
using System.Linq;
using TabDock.ValidationDriver;
using Xunit;

namespace TabDock.UnitTests;

public sealed class ResourceStabilityAnalyzerTests
{
    private static readonly ResourceMetric[] AllMetrics = Enum.GetValues<ResourceMetric>();

    [Fact]
    public void FlatSeriesPasses()
    {
        ResourceSeriesAnalysis result = Analyze(Enumerable.Repeat(100L, 10).ToArray());

        Assert.True(result.Passed);
        Assert.Equal(ResourceStabilityOutcome.Pass, result.Outcome);
        Assert.All(result.Metrics, metric => Assert.Equal(ResourceTrend.Flat, metric.Trend));
    }

    [Fact]
    public void WarmupGrowthFollowedByPlateauPassesAndUsesSettledBaseline()
    {
        long[] values = { 100, 140, 180, 180, 180, 180, 180, 180 };
        ResourceSeriesAnalysis result = Analyze(values);
        ResourceMetricAnalysis handles = Metric(result, ResourceMetric.HandleCount);

        Assert.True(result.Passed);
        Assert.Equal(180, handles.Baseline);
        Assert.Equal(180, handles.Final);
        Assert.Equal(0, handles.FinalDelta);
    }

    [Fact]
    public void BoundedNativeNoisePasses()
    {
        ResourceSeriesAnalysis result = Analyze(new long[] { 100, 101, 100, 102, 101, 100, 101, 100 });
        ResourceMetricAnalysis handles = Metric(result, ResourceMetric.HandleCount);

        Assert.True(result.Passed);
        Assert.Equal(ResourceTrend.BoundedNoise, handles.Trend);
    }

    [Theory]
    [InlineData(ResourceMetric.HandleCount)]
    [InlineData(ResourceMetric.UserObjectCount)]
    [InlineData(ResourceMetric.GdiObjectCount)]
    public void PersistentNativeObjectGrowthFails(ResourceMetric metric)
    {
        long[] values = Enumerable.Range(0, 10).Select(index => 100L + index).ToArray();
        ResourceSeriesAnalysis result = Analyze(values, metric);
        ResourceMetricAnalysis analysis = Metric(result, metric);

        Assert.Equal(ResourceStabilityOutcome.Fail, result.Outcome);
        Assert.False(analysis.Passed);
        Assert.Equal(ResourceTrend.MonotonicGrowth, analysis.Trend);
    }

    [Fact]
    public void LateGrowthIsNotHiddenByAnInitiallyStableTail()
    {
        long[] values = { 100, 100, 100, 100, 100, 101, 102, 103, 104, 105 };
        ResourceSeriesAnalysis result = Analyze(values);
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.HandleCount);

        Assert.Equal(ResourceStabilityOutcome.Fail, result.Outcome);
        Assert.False(analysis.Passed);
        Assert.True(analysis.Trend is ResourceTrend.LateGrowth or ResourceTrend.MonotonicGrowth);
    }

    [Fact]
    public void DipAndSingleStepReturnToBaselineDoesNotMisclassifyAsLateGrowth()
    {
        // Exact reproduced 15s live soak handle series (3 warmup + 30 settled):
        // CLR ThreadPool retired a thread (-3 handles) and briefly returned to baseline (+3)
        // in one discrete step; FinalDelta == 0, PeakDelta == 0, Slope < 0.
        var values = new List<long> { 726, 723, 723 };
        values.AddRange(Enumerable.Repeat(723L, 18));
        values.AddRange(Enumerable.Repeat(720L, 7));
        values.AddRange(Enumerable.Repeat(723L, 5));

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze(
            "dip-return",
            CreateSeries(values.ToArray(), ResourceMetric.HandleCount),
            new ResourceStabilityOptions { WarmupSamples = 3, MinimumSettledSamples = 5, TailSampleCount = 8 });
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.HandleCount);

        Assert.Equal(ResourceStabilityOutcome.Pass, result.Outcome);
        Assert.True(analysis.Passed);
        Assert.Equal(ResourceTrend.BoundedNoise, analysis.Trend);
        Assert.Equal(0, analysis.FinalDelta);
    }

    [Fact]
    public void RepeatedLateGrowthStartingFromDipStillFails()
    {
        long[] values = { 120, 120, 120, 120, 120, 100, 100, 101, 102, 103, 104, 105 };
        ResourceSeriesAnalysis result = Analyze(values);
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.HandleCount);

        Assert.Equal(ResourceStabilityOutcome.Fail, result.Outcome);
        Assert.False(analysis.Passed);
        Assert.Equal(ResourceTrend.LateGrowth, analysis.Trend);
    }

    [Fact]
    public void SingleStepLateJumpAboveBaselineStillFails()
    {
        long[] values = { 100, 100, 100, 100, 100, 100, 100, 100, 105, 105, 105 };
        ResourceSeriesAnalysis result = Analyze(values);
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.HandleCount);

        Assert.Equal(ResourceStabilityOutcome.Fail, result.Outcome);
        Assert.False(analysis.Passed);
    }

    [Fact]
    public void TransientSettledSpikeDoesNotBecomeLeak()
    {
        long[] values = { 100, 100, 100, 100, 150, 100, 101, 100, 100, 100 };
        ResourceSeriesAnalysis result = Analyze(values);
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.HandleCount);

        Assert.True(result.Passed);
        Assert.Equal(ResourceTrend.TransientSpike, analysis.Trend);
        Assert.Equal(50, analysis.PeakDelta);
    }

    [Fact]
    public void MonotonicPrivateMemoryGrowthFails()
    {
        long[] values = Enumerable.Range(0, 10)
            .Select(index => 100L * 1024 * 1024 + index * 2L * 1024 * 1024)
            .ToArray();
        ResourceSeriesAnalysis result = Analyze(values, ResourceMetric.PrivateBytes);
        ResourceMetricAnalysis analysis = Metric(result, ResourceMetric.PrivateBytes);

        Assert.Equal(ResourceStabilityOutcome.Fail, result.Outcome);
        Assert.Equal(ResourceTrend.MonotonicGrowth, analysis.Trend);
    }

    [Fact]
    public void WorkingSetSpikeWithRecoveryPasses()
    {
        long[] values = { 100, 100, 100, 100, 20_000_000, 100, 100, 100, 100 };
        ResourceSeriesAnalysis result = Analyze(values, ResourceMetric.WorkingSet);

        Assert.True(result.Passed);
        Assert.Equal(ResourceTrend.TransientSpike, Metric(result, ResourceMetric.WorkingSet).Trend);
    }

    [Fact]
    public void ProcessGenerationChangeBlocksInsteadOfJoiningRestarts()
    {
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[6] = snapshots[6] with
        {
            ProcessIdentity = new ResourceProcessIdentity(999, 2),
        };

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze("restart", snapshots);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Contains("generation", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingMetricBlocksAndNeverPassesAsZero()
    {
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray())
            .Select(snapshot => snapshot with { GdiObjectCount = null })
            .ToList();

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze("missing", snapshots);
        ResourceMetricAnalysis gdi = Metric(result, ResourceMetric.GdiObjectCount);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.False(gdi.Available);
        Assert.Equal(ResourceTrend.Unavailable, gdi.Trend);
    }

    [Fact]
    public void ProcessExitBetweenSamplesBlocksOnUnavailableIdentity()
    {
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[5] = snapshots[5] with
        {
            ProcessIdentity = new ResourceProcessIdentity(42, 0),
            MeasurementError = "process-exited",
        };

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze("exit", snapshots);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Contains("identity", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CounterResetBlocksSameGenerationEvidence()
    {
        ResourceSeriesAnalysis result = Analyze(new long[] { 100, 100, 100, 100, 0, 1, 1, 1 });
        ResourceMetricAnalysis handles = Metric(result, ResourceMetric.HandleCount);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Equal(ResourceTrend.CounterReset, handles.Trend);
        Assert.False(handles.Available);
    }

    [Fact]
    public void InvalidSequenceAndTimestampAreBlocked()
    {
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[4] = snapshots[4] with { Sequence = snapshots[3].Sequence };
        ResourceSeriesAnalysis sequenceResult = ResourceSeriesAnalyzer.Analyze("sequence", snapshots);
        Assert.Equal(ResourceStabilityOutcome.Blocked, sequenceResult.Outcome);

        snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[4] = snapshots[4] with { TimestampUtc = snapshots[3].TimestampUtc.AddSeconds(-1) };
        ResourceSeriesAnalysis timestampResult = ResourceSeriesAnalyzer.Analyze("timestamp", snapshots);
        Assert.Equal(ResourceStabilityOutcome.Blocked, timestampResult.Outcome);
    }

    [Fact]
    public void InsufficientSettledSamplesAreBlocked()
    {
        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze(
            "short",
            CreateSeries(new long[] { 100, 100, 100, 100 }).ToArray(),
            new ResourceStabilityOptions { WarmupSamples = 3, MinimumSettledSamples = 2 });

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Contains("insufficient", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplicitUnavailableSnapshotIsBlocked()
    {
        ResourceSnapshot snapshot = CreateSeries(Enumerable.Repeat(100L, 8).ToArray())[3] with
        {
            HandleCount = null,
            UserObjectCount = null,
            GdiObjectCount = null,
            PrivateBytes = null,
            WorkingSet = null,
            ThreadCount = null,
            TopLevelWindowCount = null,
            MeasurementError = "access-denied",
        };
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[3] = snapshot;

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze("blocked", snapshots);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Empty(result.Metrics);
        Assert.Contains("measurement", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MeasurementErrorBlocksEvenWhenValuesWereRetained()
    {
        List<ResourceSnapshot> snapshots = CreateSeries(Enumerable.Repeat(100L, 8).ToArray()).ToList();
        snapshots[6] = snapshots[6] with { MeasurementError = "probe-failed" };

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze("measurement-error", snapshots);

        Assert.Equal(ResourceStabilityOutcome.Blocked, result.Outcome);
        Assert.Contains("measurement", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SnapshotValueMapsEveryMetricWithoutSensitiveFields()
    {
        ResourceSnapshot snapshot = CreateSeries(new long[] { 1, 1, 1, 1, 1, 1, 1, 1 })[0] with
        {
            UserObjectCount = 1,
            GdiObjectCount = 1,
            PrivateBytes = 1,
            WorkingSet = 1,
            ThreadCount = 1,
            TopLevelWindowCount = 1,
        };

        Assert.All(AllMetrics, metric => Assert.Equal(1, snapshot.Value(metric)));
        Assert.DoesNotContain("title", snapshot.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("path", snapshot.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CpuPercentMathNormalizesMachineTotalAndSingleCore()
    {
        // 0.05 s of CPU over 10 s wall clock on 8 logical cores => 0.5% single-core, 0.0625% machine-total.
        bool ok = ResourceCpuMath.TryComputeCpuPercent(
            deltaCpuTicks: 500_000,
            elapsedWallSeconds: 10.0,
            logicalProcessorCount: 8,
            out double machinePct,
            out double singleCorePct);

        Assert.True(ok);
        Assert.InRange(singleCorePct, 0.499, 0.501);
        Assert.InRange(machinePct, 0.0624, 0.0626);

        Assert.False(ResourceCpuMath.TryComputeCpuPercent(-1, 10.0, 8, out _, out _));
        Assert.False(ResourceCpuMath.TryComputeCpuPercent(100, 0.0, 8, out _, out _));
        Assert.False(ResourceCpuMath.TryComputeCpuPercent(100, 10.0, 0, out _, out _));
    }

    [Fact]
    public void AbsoluteCeilingsPassWhenIdleCpuAndPrivateWorkingSetWithinBudget()
    {
        List<ResourceSnapshot> snapshots = CreateSeriesWithCpuAndPws(
            pwsBytes: 72L * 1024 * 1024,
            cpuTicksPerSecond: 10_000); // 0.1% single-core

        ResourceSeriesAnalysis result = ResourceSeriesAnalyzer.Analyze(
            "ceilings-pass",
            snapshots,
            new ResourceStabilityOptions
            {
                EnforceAbsoluteCeilings = true,
                LogicalProcessorCount = 8,
            });

        Assert.Equal(ResourceStabilityOutcome.Pass, result.Outcome);
        Assert.NotNull(result.CpuPercentMachine);
        Assert.NotNull(result.CpuPercentSingleCore);
        Assert.Equal(72L * 1024 * 1024, result.PrivateWorkingSetBytes);
    }

    [Fact]
    public void AbsoluteCeilingsFailWhenIdleCpuOrPrivateWorkingSetExceedsHardLimit()
    {
        // 1.5% single-core CPU (> 1.0% ceiling)
        List<ResourceSnapshot> hotCpu = CreateSeriesWithCpuAndPws(
            pwsBytes: 60L * 1024 * 1024,
            cpuTicksPerSecond: 150_000);
        ResourceSeriesAnalysis cpuFail = ResourceSeriesAnalyzer.Analyze(
            "cpu-ceiling-fail",
            hotCpu,
            new ResourceStabilityOptions { EnforceAbsoluteCeilings = true, LogicalProcessorCount = 8 });
        Assert.Equal(ResourceStabilityOutcome.Fail, cpuFail.Outcome);
        Assert.Contains("IdleCpuPercent", cpuFail.FailureReason!, StringComparison.Ordinal);

        // 160 MB Private Working Set (> 150 MB ceiling)
        List<ResourceSnapshot> highPws = CreateSeriesWithCpuAndPws(
            pwsBytes: 160L * 1024 * 1024,
            cpuTicksPerSecond: 10_000);
        ResourceSeriesAnalysis pwsFail = ResourceSeriesAnalyzer.Analyze(
            "pws-ceiling-fail",
            highPws,
            new ResourceStabilityOptions { EnforceAbsoluteCeilings = true, LogicalProcessorCount = 8 });
        Assert.Equal(ResourceStabilityOutcome.Fail, pwsFail.Outcome);
        Assert.Contains("IdlePrivateWorkingSet", pwsFail.FailureReason!, StringComparison.Ordinal);
    }

    [Fact]
    public void AbsoluteCeilingsBlockWhenPrivateWorkingSetOrCpuIsUnavailable()
    {
        List<ResourceSnapshot> missingPws = CreateSeriesWithCpuAndPws(
            pwsBytes: null,
            cpuTicksPerSecond: 10_000);
        ResourceSeriesAnalysis pwsBlocked = ResourceSeriesAnalyzer.Analyze(
            "pws-missing",
            missingPws,
            new ResourceStabilityOptions { EnforceAbsoluteCeilings = true, LogicalProcessorCount = 8 });
        Assert.Equal(ResourceStabilityOutcome.Blocked, pwsBlocked.Outcome);

        List<ResourceSnapshot> missingCpu = CreateSeriesWithCpuAndPws(
            pwsBytes: 70L * 1024 * 1024,
            cpuTicksPerSecond: null);
        ResourceSeriesAnalysis cpuBlocked = ResourceSeriesAnalyzer.Analyze(
            "cpu-missing",
            missingCpu,
            new ResourceStabilityOptions { EnforceAbsoluteCeilings = true, LogicalProcessorCount = 8 });
        Assert.Equal(ResourceStabilityOutcome.Blocked, cpuBlocked.Outcome);
    }

    private static List<ResourceSnapshot> CreateSeriesWithCpuAndPws(long? pwsBytes, long? cpuTicksPerSecond)
    {
        IReadOnlyList<ResourceSnapshot> baseSeries = CreateSeries(Enumerable.Repeat(100L, 10).ToArray());
        var result = new List<ResourceSnapshot>(baseSeries.Count);
        for (int i = 0; i < baseSeries.Count; i++)
        {
            long? cpuTicks = cpuTicksPerSecond.HasValue ? 1_000_000L + i * cpuTicksPerSecond.Value : null;
            result.Add(baseSeries[i] with
            {
                PrivateWorkingSetBytes = pwsBytes,
                ProcessCpuTimeTicks = cpuTicks,
            });
        }
        return result;
    }

    private static ResourceSeriesAnalysis Analyze(long[] values, ResourceMetric focus = ResourceMetric.HandleCount)
    {
        IReadOnlyList<ResourceSnapshot> snapshots = CreateSeries(values, focus);
        return ResourceSeriesAnalyzer.Analyze("unit", snapshots);
    }

    private static IReadOnlyList<ResourceSnapshot> CreateSeries(
        long[] values,
        ResourceMetric focus = ResourceMetric.HandleCount)
    {
        var snapshots = new List<ResourceSnapshot>(values.Length);
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        for (int i = 0; i < values.Length; i++)
        {
            long? handle = values[i];
            long? user = 100;
            long? gdi = 100;
            long? privateBytes = 100L * 1024 * 1024;
            long? workingSet = 50L * 1024 * 1024;
            long? threads = 10;
            long? windows = 1;
            switch (focus)
            {
                case ResourceMetric.UserObjectCount: user = values[i]; break;
                case ResourceMetric.GdiObjectCount: gdi = values[i]; break;
                case ResourceMetric.PrivateBytes: privateBytes = values[i]; break;
                case ResourceMetric.WorkingSet: workingSet = values[i]; break;
                case ResourceMetric.ThreadCount: threads = values[i]; break;
                case ResourceMetric.TopLevelWindowCount: windows = values[i]; break;
            }
            snapshots.Add(new ResourceSnapshot(
                i + 1,
                i < 3 ? "warmup" : "settled",
                start.AddSeconds(i),
                new ResourceProcessIdentity(42, 1),
                handle,
                user,
                gdi,
                privateBytes,
                workingSet,
                threads,
                windows));
        }
        return snapshots;
    }

    private static ResourceMetricAnalysis Metric(ResourceSeriesAnalysis result, ResourceMetric metric)
        => Assert.Single(result.Metrics, item => item.Metric == metric);
}
