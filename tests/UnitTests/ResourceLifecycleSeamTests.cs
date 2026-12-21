using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Fast, deterministic production-seam lifecycle and cleanup tests covering
/// <see cref="PersistenceService"/>, <see cref="DiagnosticTrace"/>, and
/// <see cref="WinEventMonitor"/> under repeated churn.
/// </summary>
public sealed class ResourceLifecycleSeamTests
{
    [Fact]
    public void PersistenceService_RepeatedAtomicSaves_LeaveZeroTempResidueAndRoundTripLatestState()
    {
        string root = CreateTempRoot("TabDock-seam-persist-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            using var log = new LoggingService(Path.Combine(root, "logs"));
            var persistence = new PersistenceService(log, statePath);

            const int cycles = 10;
            Guid groupId = Guid.NewGuid();
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                var group = new Group
                {
                    Id = groupId,
                    Name = $"Workspace-{cycle}",
                    AccentColor = "#2196F3",
                    ActiveIndex = 0,
                };
                group.PersistedTabs.Add(new PersistedTabMetadata
                {
                    TabId = Guid.NewGuid(),
                    ExePath = @"C:\Tools\app.exe",
                    WindowClass = "AppWindow",
                    OriginalTitle = $"Tab-{cycle}",
                    MatchTitleHint = $"Tab-{cycle}",
                });

                persistence.Save(new[] { group });

                string[] tempFiles = Directory.GetFiles(root, "*.tmp");
                Assert.Empty(tempFiles);
                Assert.True(File.Exists(persistence.StatePath));
            }

            string[] topLevelFiles = Directory.GetFiles(root);
            Assert.All(topLevelFiles, path =>
            {
                string fileName = Path.GetFileName(path);
                Assert.True(
                    string.Equals(fileName, "state.json", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "state.json.bak", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected persistence residue file: {fileName}");
            });

            List<Group> restored = persistence.Load();
            Group reloaded = Assert.Single(restored);
            Assert.Equal(groupId, reloaded.Id);
            Assert.Equal($"Workspace-{cycles - 1}", reloaded.Name);
            PersistedTabMetadata tab = Assert.Single(reloaded.PersistedTabs);
            Assert.Equal($"Tab-{cycles - 1}", tab.OriginalTitle);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task PersistenceService_RepeatedAsyncSaves_SettleWithZeroTempResidue()
    {
        string root = CreateTempRoot("TabDock-seam-persist-async-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            using var log = new LoggingService(Path.Combine(root, "logs"));
            var persistence = new PersistenceService(log, statePath);

            Guid groupId = Guid.NewGuid();
            for (int cycle = 0; cycle < 8; cycle++)
            {
                var group = new Group
                {
                    Id = groupId,
                    Name = $"AsyncWorkspace-{cycle}",
                    AccentColor = "#A78BFA",
                    ActiveIndex = 0,
                };
                group.PersistedTabs.Add(new PersistedTabMetadata
                {
                    TabId = Guid.NewGuid(),
                    ExePath = @"C:\Tools\editor.exe",
                    WindowClass = "EditorWindow",
                    OriginalTitle = $"Doc-{cycle}",
                    MatchTitleHint = $"Doc-{cycle}",
                });

                persistence.SaveAsync(new[] { group });
            }

            await persistence.WhenWritesSettledAsync();

            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            List<Group> restored = persistence.Load();
            Group reloaded = Assert.Single(restored);
            Assert.Equal("AsyncWorkspace-7", reloaded.Name);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void DiagnosticTrace_BoundedRingRetentionUnderChurnAndClearCycles()
    {
        const int capacity = 32;
        var trace = new DiagnosticTrace(capacity);

        long expectedLastSequence = 0;
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < capacity * 5; i++)
            {
                expectedLastSequence = trace.Record(
                    kind: $"churn.{round}",
                    action: "tick",
                    result: i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            IReadOnlyList<DiagnosticEventRecord> snapshot = trace.Snapshot();
            Assert.Equal(capacity, snapshot.Count);
            Assert.Equal(expectedLastSequence - capacity + 1, snapshot[0].Sequence);
            Assert.Equal(expectedLastSequence, snapshot[^1].Sequence);
            Assert.True(
                snapshot.Zip(snapshot.Skip(1), (a, b) => a.Sequence + 1 == b.Sequence).All(ok => ok),
                "Ring snapshot sequences must remain strictly contiguous.");

            trace.Clear();
            Assert.Empty(trace.Snapshot());
        }
    }

    [Fact]
    public void WinEventMonitor_RepeatedStartStopCycles_LeaveZeroActiveHooksAndRejectPostDisposeStart()
    {
        string root = CreateTempRoot("TabDock-seam-winevent-");
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            var api = new TrackingHookApi();
            using var log = new LoggingService(Path.Combine(root, "logs"));
            var monitor = new WinEventMonitor(_ => null, log, api);

            for (int cycle = 0; cycle < 16; cycle++)
            {
                Assert.True(monitor.Start());
                Assert.True(monitor.IsRunning);
                Assert.Equal(8, api.ActiveHooks.Count);

                // Idempotent Start while already running must not install duplicate hooks.
                Assert.True(monitor.Start());
                Assert.Equal(8, api.ActiveHooks.Count);

                monitor.Stop();
                Assert.False(monitor.IsRunning);
                Assert.Empty(api.ActiveHooks);

                // Idempotent Stop must not attempt double-unhook.
                monitor.Stop();
                Assert.Empty(api.ActiveHooks);
            }

            Assert.Equal(16 * 8, api.TotalSets);
            Assert.Equal(16 * 8, api.TotalUnhooks);
            Assert.Equal(0, api.InvalidUnhooks);

            monitor.Dispose();
            Assert.Empty(api.ActiveHooks);
            Assert.False(monitor.Start());
            Assert.Empty(api.ActiveHooks);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            DeleteTempRoot(root);
        }
    }

    private sealed class TrackingHookApi : IWinEventHookApi
    {
        private long _nextHandle = 0x1000;

        public HashSet<IntPtr> ActiveHooks { get; } = new();
        public int TotalSets { get; private set; }
        public int TotalUnhooks { get; private set; }
        public int InvalidUnhooks { get; private set; }

        public IntPtr Set(uint eventMin, uint eventMax, NativeMethods.WinEventProc callback, uint flags)
        {
            TotalSets++;
            IntPtr handle = new(++_nextHandle);
            ActiveHooks.Add(handle);
            return handle;
        }

        public bool Unhook(IntPtr hook)
        {
            TotalUnhooks++;
            if (!ActiveHooks.Remove(hook))
            {
                InvalidUnhooks++;
                return false;
            }
            return true;
        }
    }

    private static string CreateTempRoot(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }
}
