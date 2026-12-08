using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class PerformanceAndStartupFastPathTests
{
    [Fact]
    public void PreWpfCliFastPath_VersionAndDoctor_ExecuteWithoutConstructingWpfApp()
    {
        bool previousWpfFlag = Program.WpfAppConstructed;
        Program.WpfAppConstructed = false;
        try
        {
            bool handledVersion = Program.TryRunDiagnosticCommand(new[] { "--version" }, out int versionExit);
            Assert.True(handledVersion);
            Assert.Equal(0, versionExit);
            Assert.False(Program.WpfAppConstructed);
            Assert.Null(Application.Current);

            string tempOut = Path.Combine(Path.GetTempPath(), $"TabDock-doctor-fastpath-{Guid.NewGuid():N}.txt");
            try
            {
                bool handledDoctor = Program.TryRunDiagnosticCommand(new[] { "--doctor", "--output", tempOut }, out int doctorExit);
                Assert.True(handledDoctor);
                Assert.Equal(0, doctorExit);
                Assert.False(Program.WpfAppConstructed);
                Assert.Null(Application.Current);
                Assert.True(File.Exists(tempOut));
                string doctorText = File.ReadAllText(tempOut);
                Assert.Contains("[telemetry]", doctorText, StringComparison.Ordinal);
                Assert.Contains("tabSwitch=", doctorText, StringComparison.Ordinal);
                Assert.Contains("workspaceSwitch=", doctorText, StringComparison.Ordinal);
                Assert.Contains("layoutAdjust=", doctorText, StringComparison.Ordinal);
            }
            finally
            {
                if (File.Exists(tempOut))
                    File.Delete(tempOut);
            }
        }
        finally
        {
            Program.WpfAppConstructed = previousWpfFlag;
        }
    }

    [Fact]
    public void PreWpfCliFastPath_NonDiagnosticArgsReturnFalse_InvalidDiagnosticOptionReturnsExit2()
    {
        Assert.False(Program.TryRunDiagnosticCommand(Array.Empty<string>(), out _));
        Assert.True(Program.TryRunDiagnosticCommand(new[] { "--doctor", "--unknown-flag" }, out int badExit));
        Assert.Equal(2, badExit);
    }

    [Fact]
    public void RuntimeTelemetry_PreservesSubMillisecondDurations_BoundsRings_AndExportsSanitizedDoctorSection()
    {
        bool previousEnabled = RuntimeTelemetry.Enabled;
        try
        {
            RuntimeTelemetry.Instance.Reset();
            RuntimeTelemetry.Enabled = false;

            // Disabled mode must be a no-op on hot-path recorders.
            RuntimeTelemetry.Instance.RecordTabSwitch(0.42);
            RuntimeTelemetry.Instance.RecordWorkspaceSwitch(1.25);
            RuntimeTelemetry.Instance.RecordLayoutAdjust(0.31);
            Assert.Equal(0, RuntimeTelemetry.Instance.TabSwitchSummary().Count);
            Assert.Equal(0, RuntimeTelemetry.Instance.WorkspaceSwitchSummary().Count);
            Assert.Equal(0, RuntimeTelemetry.Instance.LayoutAdjustSummary().Count);

            RuntimeTelemetry.Enabled = true;

            // Sub-millisecond samples must not truncate to 0.
            for (int i = 0; i < 300; i++)
            {
                double subMs = 0.15 + (i % 10) * 0.05;
                RuntimeTelemetry.Instance.RecordTabSwitch(subMs);
            }
            for (int i = 0; i < 40; i++)
            {
                RuntimeTelemetry.Instance.RecordWorkspaceSwitch(0.50 + i * 0.10);
                RuntimeTelemetry.Instance.RecordLayoutAdjust(0.20 + i * 0.05);
            }

            // Transition API also records fractional ms cleanly.
            int tid = RuntimeTelemetry.Instance.BeginTransition();
            RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.Classified);
            RuntimeTelemetry.Instance.Mark(tid, RuntimeTelemetry.TransitionStage.Stable);
            RuntimeTelemetry.Instance.CompleteTransition(tid);

            RuntimeTelemetry.Instance.RecordStartup(312.45, 345.67);

            LatencySummary tab = RuntimeTelemetry.Instance.TabSwitchSummary();
            LatencySummary ws = RuntimeTelemetry.Instance.WorkspaceSwitchSummary();
            LatencySummary layout = RuntimeTelemetry.Instance.LayoutAdjustSummary();

            Assert.Equal(RuntimeTelemetry.RingCapacity, tab.Count);
            Assert.True(tab.MedianMs > 0 && tab.MedianMs < 1.0, $"Expected fractional ms median, got {tab.MedianMs}");
            Assert.True(tab.P95Ms >= tab.MedianMs);
            Assert.True(tab.P99Ms >= tab.P95Ms);
            Assert.True(tab.MaxMs >= tab.P99Ms);

            Assert.Equal(40, ws.Count);
            Assert.Equal(40, layout.Count);

            RuntimeTelemetrySnapshot snapshot = RuntimeTelemetry.Instance.GetSnapshot();
            Assert.Equal(312.45, snapshot.FirstPaintMs);
            Assert.Equal(345.67, snapshot.StartupCompleteMs);

            DiagnosticReport report = DiagnosticReportService.CreateReport(includeHash: false);
            string formatted = DiagnosticReportService.FormatDoctor(report);
            Assert.Contains("[telemetry]", formatted, StringComparison.Ordinal);
            Assert.Contains("startup=firstPaintMs=312.45 startupCompleteMs=345.67", formatted, StringComparison.Ordinal);
            Assert.Contains("tabSwitch=count=256", formatted, StringComparison.Ordinal);
            Assert.Contains("workspaceSwitch=count=40", formatted, StringComparison.Ordinal);
            Assert.Contains("layoutAdjust=count=40", formatted, StringComparison.Ordinal);
        }
        finally
        {
            RuntimeTelemetry.Instance.Reset();
            RuntimeTelemetry.Enabled = previousEnabled;
        }
    }

    [Fact]
    public void StartupMetrics_RecordsMonotonicNonNegativeMilestones()
    {
        StartupMetrics.MarkProcessEntry();
        long entry = StartupMetrics.ProcessEntryTimestamp;
        Assert.True(entry > 0);
        double firstPaint = StartupMetrics.MarkFirstPaint();
        double complete = StartupMetrics.MarkStartupComplete();
        Assert.True(firstPaint >= 0);
        Assert.True(complete >= firstPaint);
        Assert.NotNull(StartupMetrics.FirstPaintMs);
        Assert.NotNull(StartupMetrics.StartupCompleteMs);
    }
}
