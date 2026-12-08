using System;
using System.IO;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class SettingsServiceTests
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
    public void MissingFile_InitializesConservativeDefaultsWithoutWritingDisk()
    {
        string root = CreateTempDir("TabDock-settings-missing-");
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            using var log = new LoggingService(root);
            var service = new SettingsService(log, settingsPath);

            UserSettings loaded = service.Load();

            Assert.False(File.Exists(settingsPath));
            Assert.False(service.SaveBlockedByUnsupportedVersion);
            Assert.Equal(UserSettings.CurrentVersion, loaded.Version);
            Assert.Equal(ThemeMode.System, loaded.Appearance.ThemeMode);
            Assert.Equal(DensityMode.Comfortable, loaded.Appearance.DensityMode);
            Assert.Equal(MiddleClickTabAction.Detach, loaded.TabBehavior.MiddleClickAction);
            Assert.Equal(0.5, loaded.Layout.DefaultSplitRatio);
            Assert.Equal(4, loaded.Layout.DividerThicknessDip);
            Assert.Equal(StartupRestoreMode.MetadataOnly, loaded.Intelligence.StartupRestoreMode);
            Assert.False(loaded.Intelligence.AllowTemplateAppLaunch);
            Assert.False(loaded.Intelligence.EnableAutoGroupRules);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void Update_PersistsAtomically_ClampsValues_AndBroadcastsSettingsChanged()
    {
        string root = CreateTempDir("TabDock-settings-update-");
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            using var log = new LoggingService(root);
            var service = new SettingsService(log, settingsPath);
            service.Load();

            UserSettings? broadcast = null;
            service.SettingsChanged += (_, updated) => broadcast = updated;

            bool saved = service.Update(s =>
            {
                s.Appearance.ThemeMode = ThemeMode.Dark;
                s.Appearance.DensityMode = DensityMode.Compact;
                s.Layout.DefaultSplitRatio = 0.99; // clamped to 0.8
                s.Layout.DividerThicknessDip = 0;
            });

            Assert.True(saved);
            Assert.NotNull(broadcast);
            Assert.Equal(ThemeMode.Dark, broadcast!.Appearance.ThemeMode);
            Assert.Equal(0.8, broadcast.Layout.DefaultSplitRatio);
            Assert.Equal(0, broadcast.Layout.DividerThicknessDip);
            Assert.True(File.Exists(settingsPath));

            var reader = new SettingsService(log, settingsPath);
            UserSettings reloaded = reader.Load();
            Assert.Equal(ThemeMode.Dark, reloaded.Appearance.ThemeMode);
            Assert.Equal(DensityMode.Compact, reloaded.Appearance.DensityMode);
            Assert.Equal(0.8, reloaded.Layout.DefaultSplitRatio);
            Assert.Equal(0, reloaded.Layout.DividerThicknessDip);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void FutureSchemaVersion_PreservesFileAndBlocksOverwrites()
    {
        string root = CreateTempDir("TabDock-settings-future-");
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            const string futureJson = "{\"Version\":99,\"Appearance\":{\"ThemeMode\":\"Dark\"}}";
            File.WriteAllText(settingsPath, futureJson);

            using var log = new LoggingService(root);
            var service = new SettingsService(log, settingsPath);
            UserSettings loaded = service.Load();

            Assert.True(service.SaveBlockedByUnsupportedVersion);
            Assert.Equal(99, service.UnsupportedSchemaVersion);
            Assert.Equal(ThemeMode.System, loaded.Appearance.ThemeMode);

            bool saved = service.Update(s => s.Appearance.ThemeMode = ThemeMode.Light);
            Assert.False(saved);
            Assert.Equal(futureJson, File.ReadAllText(settingsPath));
            Assert.Contains("unsupported-future-v99", service.FormatSanitizedSummary(), StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void CorruptFile_IsQuarantined_FallsBackToSafeDefaults_AndAllowsSubsequentSave()
    {
        string root = CreateTempDir("TabDock-settings-corrupt-");
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            File.WriteAllText(settingsPath, "{not valid json");

            using var log = new LoggingService(root);
            var service = new SettingsService(log, settingsPath);
            UserSettings loaded = service.Load();

            Assert.False(service.SaveBlockedByUnsupportedVersion);
            Assert.Equal(ThemeMode.System, loaded.Appearance.ThemeMode);
            Assert.Single(Directory.GetFiles(root, "settings.json.corrupt.*"));

            bool saved = service.Update(s => s.Appearance.ThemeMode = ThemeMode.Light);
            Assert.True(saved);
            Assert.True(File.Exists(settingsPath));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void ReadTimeUnreadableFile_IsPreservedWithoutQuarantineAndBlocksOverwrites()
    {
        string root = CreateTempDir("TabDock-settings-unreadable-");
        try
        {
            string settingsPath = Path.Combine(root, "settings.json");
            const string originalJson = "{\"Version\":1,\"Appearance\":{\"ThemeMode\":\"Dark\"}}";
            File.WriteAllText(settingsPath, originalJson);

            using var log = new LoggingService(root);
            var service = new SettingsService(
                log,
                settingsPath,
                readAllText: _ => throw new IOException("Simulated sharing violation"));

            UserSettings loaded = service.Load();

            Assert.True(service.SaveBlockedByUnsupportedVersion);
            Assert.Equal("unreadable", service.LoadStatus);
            Assert.Equal(ThemeMode.System, loaded.Appearance.ThemeMode);
            Assert.Empty(Directory.GetFiles(root, "settings.json.corrupt.*"));
            Assert.True(File.Exists(settingsPath));
            Assert.Equal(originalJson, File.ReadAllText(settingsPath));

            bool saved = service.Update(s => s.Appearance.ThemeMode = ThemeMode.Light);
            Assert.False(saved);
            Assert.Equal(originalJson, File.ReadAllText(settingsPath));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }
}
