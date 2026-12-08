using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class StateSchemaMigratorTests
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
    public void V2State_MigratesInMemoryWithDeterministicTabIds_AndWritesOneShotPreUpgradeBackupOnFirstV3Save()
    {
        string root = CreateTempDir("TabDock-v2-migrate-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            const string v2Json = """
                {
                  "Version": 2,
                  "Groups": [
                    {
                      "Id": "22222222-2222-2222-2222-222222222222",
                      "Name": "Engineering",
                      "AccentColor": "#4CAF50",
                      "ActiveIndex": 1,
                      "Tabs": [
                        { "ExePath": "C:\\code.exe", "OriginalTitle": "Editor" },
                        { "ExePath": "C:\\wt.exe", "OriginalTitle": "Terminal" }
                      ]
                    }
                  ]
                }
                """;
            File.WriteAllText(statePath, v2Json);

            using var log = new LoggingService(root);
            var service = new PersistenceService(log, statePath);
            List<Group> loadedFirst = service.Load();

            // Load() must not mutate disk or create the pre-upgrade backup yet.
            Assert.Equal(v2Json, File.ReadAllText(statePath));
            Assert.False(File.Exists(service.PreUpgradeV2BackupPath));
            Assert.Single(loadedFirst);
            Assert.Equal(2, loadedFirst[0].PersistedTabs.Count);
            Assert.Equal(1, loadedFirst[0].PersistedActiveIndex);
            Assert.NotEqual(Guid.Empty, loadedFirst[0].PersistedTabs[0].TabId);
            Assert.NotEqual(Guid.Empty, loadedFirst[0].PersistedTabs[1].TabId);

            // Second load produces identical deterministic TabIds.
            var reader2 = new PersistenceService(log, statePath);
            List<Group> loadedSecond = reader2.Load();
            Assert.Equal(loadedFirst[0].PersistedTabs[0].TabId, loadedSecond[0].PersistedTabs[0].TabId);
            Assert.Equal(loadedFirst[0].PersistedTabs[1].TabId, loadedSecond[0].PersistedTabs[1].TabId);

            // First durable v3 save writes one-shot state.v2.pre-upgrade.bak before replacing state.json.
            service.Save(loadedFirst);
            Assert.True(File.Exists(service.PreUpgradeV2BackupPath));
            Assert.Equal(v2Json, File.ReadAllText(service.PreUpgradeV2BackupPath));

            using JsonDocument savedDoc = JsonDocument.Parse(File.ReadAllText(statePath));
            Assert.Equal(PersistedState.CurrentVersion, savedDoc.RootElement.GetProperty("Version").GetInt32());

            // Subsequent v3 save does not overwrite the one-shot v2 pre-upgrade backup.
            loadedFirst[0].Name = "Engineering Renamed";
            service.Save(loadedFirst);
            Assert.Equal(v2Json, File.ReadAllText(service.PreUpgradeV2BackupPath));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void FutureVersionAboveV3_FailsClosedWithoutOverwriting()
    {
        string root = CreateTempDir("TabDock-v99-future-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            const string futureJson = "{\"Version\":99,\"Groups\":[]}";
            File.WriteAllText(statePath, futureJson);

            using var log = new LoggingService(root);
            var service = new PersistenceService(log, statePath);
            List<Group> loaded = service.Load();

            Assert.Empty(loaded);
            Assert.True(service.StateLoadFailed);
            service.Save(new[] { new Group { Name = "OverwriteAttempt" } });
            Assert.Equal(futureJson, File.ReadAllText(statePath));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void FailedPreUpgradeV2Backup_AbortsFirstV3OverwriteAndPreservesV2State()
    {
        string root = CreateTempDir("TabDock-v2-backup-fail-");
        try
        {
            string statePath = Path.Combine(root, "state.json");
            const string v2Json = """
                {
                  "Version": 2,
                  "Groups": [
                    {
                      "Id": "33333333-3333-3333-3333-333333333333",
                      "Name": "Operations",
                      "AccentColor": "#FF9800",
                      "ActiveIndex": 0,
                      "Tabs": [
                        { "ExePath": "C:\\code.exe", "OriginalTitle": "Editor" }
                      ]
                    }
                  ]
                }
                """;
            File.WriteAllText(statePath, v2Json);

            bool failPreUpgradeBackup = true;
            using var log = new LoggingService(root);
            var service = new PersistenceService(
                log,
                statePath,
                getAttributes: File.GetAttributes,
                readAllText: File.ReadAllText,
                writeDurableBytes: (path, bytes) =>
                {
                    if (failPreUpgradeBackup && path.Contains(".v2.pre-upgrade.bak", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Simulated pre-upgrade backup write failure");
                    AtomicJsonFileStore.WriteDurableBytes(path, bytes);
                });

            List<Group> loaded = service.Load();
            Assert.Single(loaded);

            // First v3 save must abort before touching .bak or state.json when pre-upgrade backup fails.
            service.Save(loaded);
            Assert.False(File.Exists(service.PreUpgradeV2BackupPath));
            Assert.False(File.Exists(service.PreUpgradeV2BackupPath + ".tmp"));
            Assert.False(File.Exists(service.BackupPath));
            Assert.Equal(v2Json, File.ReadAllText(statePath));

            // Once backup write succeeds, a subsequent save creates the one-shot backup and upgrades state.json to v3.
            failPreUpgradeBackup = false;
            service.Save(loaded);
            Assert.True(File.Exists(service.PreUpgradeV2BackupPath));
            Assert.Equal(v2Json, File.ReadAllText(service.PreUpgradeV2BackupPath));
            using JsonDocument savedDoc = JsonDocument.Parse(File.ReadAllText(statePath));
            Assert.Equal(PersistedState.CurrentVersion, savedDoc.RootElement.GetProperty("Version").GetInt32());
        }
        finally
        {
            TryDeleteDir(root);
        }
    }
}
