using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Regression coverage for T1 persistence, recovery, diagnostic CLI, icon cache,
/// and snapshot hardening invariants.
/// </summary>
public sealed class T1HardeningRegressionTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void GroupManager_AddingLiveMemberToRestoredGroup_ClearsPersistedTabsAndActiveIndex()
    {
        string root = CreateTempDir("TabDock-t1-gm-");
        try
        {
            using var log = new LoggingService(root);
            var persistence = new PersistenceService(log, Path.Combine(root, "state.json"));
            var shepherd = new WindowShepherdService(log);
            var manager = new GroupManager(shepherd, persistence, log);

            var restored = new Group
            {
                Name = "Restored",
                PersistedActiveIndex = 1,
            };
            restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = "a.exe", OriginalTitle = "A" });
            restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = "b.exe", OriginalTitle = "B" });
            manager.Groups.Add(restored);

            restored.Members.Add(new CapturedWindow
            {
                Hwnd = new IntPtr(0x1001),
                ProcessId = 1,
                WindowThreadId = 2,
                WindowIdentityToken = 42,
                ExePath = "live.exe",
                OriginalClassName = "Live",
            });

            Assert.Empty(restored.PersistedTabs);
            Assert.Equal(0, restored.PersistedActiveIndex);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void PersistenceService_PartialSalvage_QuarantinesRawSourceFile()
    {
        string root = CreateTempDir("TabDock-t1-salvage-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            const string partialJson = """
                {
                  "Version": 1,
                  "Groups": [
                    {
                      "Id": "11111111-1111-1111-1111-111111111111",
                      "Name": "Healthy",
                      "ActiveIndex": 0,
                      "Tabs": [
                        { "ExePath": "C:\\app.exe", "OriginalTitle": "App" }
                      ]
                    },
                    null
                  ]
                }
                """;
            File.WriteAllText(statePath, partialJson);

            using var log = new LoggingService(root);
            var persistence = new PersistenceService(log, Path.Combine(root, "state.json"));
            List<Group> loaded = persistence.Load();

            Assert.Single(loaded);
            Assert.False(persistence.StateLoadFailed);
            string[] salvagedFiles = Directory.GetFiles(root, "state.json.salvaged.*");
            Assert.Single(salvagedFiles);
            Assert.Equal(partialJson, File.ReadAllText(salvagedFiles[0]));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void PersistenceService_SaveTimeUnreadablePath_DoesNotLatchStateLoadFailed()
    {
        string root = CreateTempDir("TabDock-t1-savelatch-");
        try
        {
            using var log = new LoggingService(root);
            bool failClassify = false;
            string statePath = Path.Combine(root, "state.json");
            var persistence = new PersistenceService(
                log,
                statePath,
                getAttributes: path =>
                {
                    if (failClassify && path.EndsWith("state.json", StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("transient AV lock");
                    return File.GetAttributes(path);
                },
                readAllText: File.ReadAllText);

            Assert.Empty(persistence.Load());
            Assert.False(persistence.StateLoadFailed);

            failClassify = true;
            var group = new Group { Name = "Work" };
            persistence.Save(new[] { group });

            Assert.False(persistence.StateLoadFailed);

            failClassify = false;
            persistence.Save(new[] { group });
            Assert.True(File.Exists(Path.Combine(root, "state.json")));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void PersistenceService_CommitJsonFailure_CleansUpStagingTempFiles()
    {
        string root = CreateTempDir("TabDock-t1-tmpclean-");
        try
        {
            using var log = new LoggingService(root);
            var persistence = new PersistenceService(
                log,
                Path.Combine(root, "state.json"),
                getAttributes: File.GetAttributes,
                readAllText: File.ReadAllText,
                atomicMove: (_, _) => throw new IOException("simulated move failure"));

            persistence.Save(new[] { new Group { Name = "Work" } });

            Assert.False(File.Exists(Path.Combine(root, "state.json.tmp")));
            Assert.False(File.Exists(Path.Combine(root, "state.json.bak.tmp")));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--selftest-native-abi")]
    [InlineData("--recover-pending")]
    [InlineData("--validation-storage-probe")]
    public void DiagnosticCommandLine_UnsupportedOutputFlag_IsRejected(string verb)
    {
        bool parsed = DiagnosticCommandLine.TryParse(
            new[] { verb, "--output", "out.txt" },
            out _,
            out string? error);

        Assert.True(parsed);
        Assert.NotNull(error);
        Assert.Contains("--output", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--doctor")]
    [InlineData("--support-bundle")]
    [InlineData("--pending-recovery")]
    public void DiagnosticCommandLine_SupportedOutputFlag_IsAccepted(string verb)
    {
        bool parsed = DiagnosticCommandLine.TryParse(
            new[] { verb, "--output", "out.txt" },
            out DiagnosticCommandRequest request,
            out string? error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.Equal("out.txt", request.OutputPath);
    }

    [Fact]
    public async Task IconService_NegativeCacheEntry_ExpiresAfterTtl()
    {
        string root = CreateTempDir("TabDock-t1-icon-ttl-");
        try
        {
            long nowMs = 1_000;
            int calls = 0;
            using var log = new LoggingService(root);
            var icons = new IconService(
                log,
                testExtractor: _ =>
                {
                    calls++;
                    return null;
                },
                clockMs: () => nowMs);

            Assert.Null(await icons.GetFileIconAsync(@"C:\missing.exe"));
            Assert.Equal(1, calls);

            // Within TTL: cached negative hit, no re-extraction.
            nowMs += 30_000;
            Assert.Null(await icons.GetFileIconAsync(@"C:\missing.exe"));
            Assert.Equal(1, calls);

            // Beyond 60s TTL: evicted and retried.
            nowMs += 31_000;
            Assert.Null(await icons.GetFileIconAsync(@"C:\missing.exe"));
            Assert.Equal(2, calls);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public async Task IconService_LruCache_BoundsEntriesAt256AndEvictsOldest()
    {
        string root = CreateTempDir("TabDock-t1-icon-lru-");
        try
        {
            BitmapSource icon = BitmapSource.Create(
                1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
            icon.Freeze();

            using var log = new LoggingService(root);
            var icons = new IconService(log, testExtractor: _ => icon);

            for (int i = 0; i < IconService.MaximumCachedIcons + 10; i++)
                Assert.NotNull(await icons.GetFileIconAsync($@"C:\apps\app-{i}.exe"));

            // Oldest 10 entries evicted; newest 256 retained.
            Assert.False(icons.TryGetCachedFileIcon(@"C:\apps\app-0.exe", out _));
            Assert.True(icons.TryGetCachedFileIcon($@"C:\apps\app-{IconService.MaximumCachedIcons + 9}.exe", out _));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void NativeSnapshotService_DuplicateContainerHwnd_DoesNotThrow()
    {
        var svc = new NativeSnapshotService(Array.Empty<MonitorSnapshot>());
        var logical = new List<LogicalPresentationSnapshot>
        {
            new() { ContainerHwnd = 0x1234, GroupId = Guid.NewGuid() },
            new() { ContainerHwnd = 0x1234, GroupId = Guid.NewGuid() },
        };

        Exception? ex = Record.Exception(() => svc.CaptureTabDockWindows(logical));
        Assert.Null(ex);
    }

    [Fact]
    public void GuestHideProvenance_ZeroEventTime_FailsClosedWithoutDrainingValidQueue()
    {
        var provenance = new GuestHideProvenance();
        var window = new CapturedWindow
        {
            Hwnd = new IntPtr(0x2001),
            ProcessId = 10,
            WindowThreadId = 20,
            WindowIdentityToken = 777,
            ExePath = "guest.exe",
            OriginalClassName = "Pig",
        };
        provenance.RegisterExpectedHide(window, "tab-switch", eventTime: 5_000);

        Assert.False(provenance.TryConsumeExpectedHide(window.Hwnd, window, eventTime: 0, out _));
        Assert.True(provenance.HasExpectedHide(window.Hwnd));
        Assert.True(provenance.TryConsumeExpectedHide(window.Hwnd, window, eventTime: 5_100, out string op));
        Assert.Equal("tab-switch", op);
    }
}
