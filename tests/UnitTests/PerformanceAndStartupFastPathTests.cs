using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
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

    [Fact]
    public void PersistedGuiTelemetrySnapshot_IsReadByCliDoctorAndSupportBundle_WithZeroPiiOrPaths()
    {
        bool previousEnabled = RuntimeTelemetry.Enabled;
        string tempRoot = Path.Combine(Path.GetTempPath(), $"TabDock-telemetry-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string bundlePath = Path.Combine(tempRoot, "support-bundle.zip");
        ProductStorage redirectedStorage = ProductStorage.Resolve(null, null, string.Empty, tempRoot);

        try
        {
            Assert.Equal(TimeSpan.FromSeconds(5), RuntimeTelemetry.Instance.PersistThrottleInterval);
            using IDisposable storageScope = ProductStorage.OverrideForTests(redirectedStorage);

            // Simulate running GUI process recording real telemetry and persisting snapshot.
            // Use a dedicated RuntimeTelemetry instance so parallel unit tests calling
            // GroupManager.SaveState() cannot skew our exact counter assertions.
            var guiTelemetry = new RuntimeTelemetry();
            RuntimeTelemetry.Enabled = true;
            try
            {
                guiTelemetry.RecordStartup(142.25, 168.50);
                guiTelemetry.RecordTabSwitch(0.45);
                guiTelemetry.RecordTabSwitch(0.85);
                guiTelemetry.RecordWorkspaceSwitch(1.75);
                guiTelemetry.RecordLayoutAdjust(0.60);
                guiTelemetry.RecordShowWindow();
                guiTelemetry.RecordSetWindowPos();
                guiTelemetry.RecordDeferBatch();
                guiTelemetry.RecordSetForeground();
                guiTelemetry.RecordJournalCommit();
                guiTelemetry.RecordStateJsonCommit();
                guiTelemetry.RecordRequestRelayout();
                guiTelemetry.RecordRelayoutGuests();

                Assert.True(guiTelemetry.PersistSnapshot());
            }
            finally
            {
                RuntimeTelemetry.Enabled = false;
                RuntimeTelemetry.Instance.Reset();
            }

            string expectedSnapshotPath = Path.Combine(redirectedStorage.LogsDirectory, RuntimeTelemetry.SnapshotFileName);
            Assert.True(File.Exists(expectedSnapshotPath));

            // Persisted JSON must contain only numeric aggregates & booleans — zero PII, paths, or usernames.
            string persistedJson = File.ReadAllText(expectedSnapshotPath);
            Assert.DoesNotContain(tempRoot, persistedJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", persistedJson, StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.UserName, persistedJson, StringComparison.OrdinalIgnoreCase);

            // Simulate a fresh short-lived CLI process (--doctor / --support-bundle) with empty in-process telemetry.
            Assert.False(RuntimeTelemetry.Instance.GetSnapshot().HasData);

            // Verify --doctor report surfaces the persisted GUI telemetry.
            DiagnosticReport report = DiagnosticReportService.CreateReport(includeHash: false);
            Assert.NotNull(report.Telemetry);
            Assert.True(report.Telemetry.Enabled);
            Assert.Equal(142.25, report.Telemetry.FirstPaintMs);
            Assert.Equal(168.50, report.Telemetry.StartupCompleteMs);
            Assert.Equal(2, report.Telemetry.TabSwitch.Count);
            Assert.Equal(1, report.Telemetry.WorkspaceSwitch.Count);
            Assert.Equal(1, report.Telemetry.LayoutAdjust.Count);
            Assert.Equal(1, report.Telemetry.ShowWindowCount);
            Assert.Equal(1, report.Telemetry.SetWindowPosCount);
            Assert.Equal(1, report.Telemetry.DeferBatchCount);
            Assert.Equal(1, report.Telemetry.SetForegroundCount);
            Assert.Equal(1, report.Telemetry.JournalCommitCount);
            Assert.Equal(1, report.Telemetry.StateJsonCommitCount);
            Assert.Equal(1, report.Telemetry.RequestRelayoutCount);
            Assert.Equal(1, report.Telemetry.RelayoutGuestsCount);

            string doctorText = DiagnosticReportService.FormatDoctor(report);
            Assert.Contains("enabled=True", doctorText, StringComparison.Ordinal);
            Assert.Contains("startup=firstPaintMs=142.25 startupCompleteMs=168.50", doctorText, StringComparison.Ordinal);
            Assert.Contains("tabSwitch=count=2", doctorText, StringComparison.Ordinal);
            Assert.Contains("workspaceSwitch=count=1", doctorText, StringComparison.Ordinal);
            Assert.Contains("layoutAdjust=count=1", doctorText, StringComparison.Ordinal);
            Assert.Contains("nativeCalls=showWindow=1 setWindowPos=1 deferBatch=1 setForeground=1 journalCommit=1 stateJsonCommit=1 requestRelayout=1 relayoutGuests=1", doctorText, StringComparison.Ordinal);

            // Verify --support-bundle ZIP also exports the persisted GUI telemetry.
            string exportedZip = DiagnosticReportService.ExportBundle(bundlePath);
            Assert.True(File.Exists(exportedZip));
            using (ZipArchive archive = ZipFile.OpenRead(exportedZip))
            {
                ZipArchiveEntry? doctorEntry = archive.GetEntry("doctor.txt");
                Assert.NotNull(doctorEntry);
                using var reader = new StreamReader(doctorEntry!.Open());
                string zipDoctor = reader.ReadToEnd();
                Assert.Contains("startup=firstPaintMs=142.25 startupCompleteMs=168.50", zipDoctor, StringComparison.Ordinal);
                Assert.Contains("tabSwitch=count=2", zipDoctor, StringComparison.Ordinal);
            }
        }
        finally
        {
            RuntimeTelemetry.Instance.Reset();
            RuntimeTelemetry.Enabled = previousEnabled;
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public void StartupFirstPaintTracker_NeverFabricatesFirstPaint_AndRecordsFromRestoredContainerWithoutLateOverwrite()
    {
        var telemetry = new RuntimeTelemetry();
        StartupMetrics.MarkProcessEntry();

        var logs = new List<string>();
        var tracker = new StartupFirstPaintTracker(telemetry, logs.Add);

        var mainWindowKey = new object();
        var restoredContainer1Key = new object();
        var restoredContainer2Key = new object();
        bool mainWindowUnsubscribed = false;
        bool container1Unsubscribed = false;
        bool container2Unsubscribed = false;

        Action mainWindowRendered = tracker.ObserveCustom(mainWindowKey, () => mainWindowUnsubscribed = true);
        Action container1Rendered = tracker.ObserveCustom(restoredContainer1Key, () => container1Unsubscribed = true);
        Action container2Rendered = tracker.ObserveCustom(restoredContainer2Key, () => container2Unsubscribed = true);

        // Restored container opens and hides MainWindow before MainWindow renders.
        tracker.UnobserveKey(mainWindowKey);
        Assert.True(mainWindowUnsubscribed);
        Assert.Equal(2, tracker.ActiveObserverCount);

        // Startup completes before any window has actually painted.
        double completeMs = tracker.MarkStartupComplete();
        Assert.True(completeMs >= 0);

        // FirstPaintMs must remain null ("unavailable") — NEVER fabricated from StartupCompleteMs.
        Assert.Null(StartupMetrics.FirstPaintMs);
        RuntimeTelemetrySnapshot beforePaint = telemetry.GetSnapshot();
        Assert.Null(beforePaint.FirstPaintMs);
        Assert.Equal(completeMs, beforePaint.StartupCompleteMs);
        Assert.Empty(logs);

        string doctorBeforePaint = DiagnosticReportService.FormatDoctor(new DiagnosticReport
        {
            Telemetry = beforePaint,
        });
        Assert.Contains("startup=firstPaintMs=unavailable startupCompleteMs=", doctorBeforePaint, StringComparison.Ordinal);

        // If MainWindow were shown later before any container painted, its detached handler is a no-op.
        mainWindowRendered();
        Assert.Null(StartupMetrics.FirstPaintMs);

        // Now the first restored ContainerWindow actually renders.
        Thread.Sleep(5);
        container1Rendered();

        Assert.True(tracker.HasRecordedFirstPaint);
        Assert.True(container1Unsubscribed);
        Assert.True(container2Unsubscribed);
        Assert.Equal(0, tracker.ActiveObserverCount);

        double? recordedFirstPaint = StartupMetrics.FirstPaintMs;
        Assert.NotNull(recordedFirstPaint);
        Assert.True(recordedFirstPaint!.Value >= completeMs);
        Assert.Single(logs);
        Assert.Contains("PERF[startup] firstPaintMs=", logs[0], StringComparison.Ordinal);

        // Later renders on the second container or MainWindow must NOT overwrite firstPaintMs or re-log.
        Thread.Sleep(5);
        container2Rendered();
        mainWindowRendered();

        Assert.Equal(recordedFirstPaint, StartupMetrics.FirstPaintMs);
        Assert.Equal(recordedFirstPaint, telemetry.GetSnapshot().FirstPaintMs);
        Assert.Single(logs);
    }

    [Fact]
    public void RuntimeTelemetry_ThrottledBurst_SchedulesTrailingFlushExportingFinalSamples()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "TabDock-trailing-telemetry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        ProductStorage redirectedStorage = ProductStorage.Resolve(null, null, string.Empty, tempRoot);
        bool previousEnabled = RuntimeTelemetry.Enabled;
        try
        {
            Assert.Equal(TimeSpan.FromSeconds(5), RuntimeTelemetry.Instance.PersistThrottleInterval);
            using IDisposable storageScope = ProductStorage.OverrideForTests(redirectedStorage);
            RuntimeTelemetry.Enabled = true;
            var telemetry = new RuntimeTelemetry
            {
                AutoPersistEnabled = true,
                PersistThrottleInterval = TimeSpan.FromMilliseconds(40),
            };

            telemetry.RecordTabSwitch(1.5);
            telemetry.RecordTabSwitch(2.5);
            telemetry.RecordTabSwitch(3.5);

            RuntimeTelemetrySnapshot? persisted = null;
            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < 2000)
            {
                persisted = RuntimeTelemetry.TryReadPersistedSnapshot();
                if (persisted?.TabSwitch.Count == 3)
                    break;
                Thread.Sleep(25);
            }

            Assert.NotNull(persisted);
            Assert.Equal(3, persisted!.TabSwitch.Count);
            Assert.Equal(2.5, persisted.TabSwitch.MedianMs, 2);
        }
        finally
        {
            RuntimeTelemetry.Enabled = previousEnabled;
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public void AppExit_GuardsFinalTelemetryPersistWithSingleInstanceLeaseOwnership()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "TabDock.sln")))
            dir = Directory.GetParent(dir)!.FullName;

        string appSource = File.ReadAllText(Path.Combine(dir, "App.xaml.cs"));
        Assert.Contains("bool ownsLease = _singleInstanceLease != null;", appSource, StringComparison.Ordinal);
        Assert.Contains("if (ownsLease)\n                RuntimeTelemetry.Instance.PersistSnapshot();", appSource.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }
}
