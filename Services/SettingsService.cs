using System;
using System.IO;
using System.Text.Json;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Loads, validates, persists, and broadcasts user preferences stored in
/// settings.json inside ProductStorage.Current.EffectiveDirectory via
/// AtomicJsonFileStore. Future schema versions fail closed without overwriting;
/// corrupt files are quarantined and fall back to a valid .bak or safe defaults.
/// </summary>
public sealed class SettingsService
{
    private enum SettingsReadKind
    {
        Valid,
        Unsupported,
        Corrupt,
        Unreadable,
    }

    private readonly LoggingService _log;
    private readonly AtomicJsonFileStore _store;
    private readonly object _gate = new();
    private UserSettings _current;
    private volatile bool _saveBlockedByUnsupportedVersion;
    private volatile int _unsupportedSchemaVersion;
    private volatile string _loadStatus = "default";

    public SettingsService(LoggingService log, string? settingsPath = null)
        : this(log, settingsPath, getAttributes: null, readAllText: null)
    {
    }

    internal SettingsService(
        LoggingService log,
        string? settingsPath,
        Func<string, FileAttributes>? getAttributes = null,
        Func<string, string>? readAllText = null,
        Func<string, byte[]>? readAllBytes = null,
        Action<string, byte[]>? writeDurableBytes = null,
        Action<string, string>? writeDurableText = null,
        Action<string, string>? atomicMove = null)
    {
        _log = log;
        _store = new AtomicJsonFileStore(
            log,
            ownerName: nameof(SettingsService),
            fileName: "settings.json",
            explicitPath: settingsPath,
            getAttributes: getAttributes,
            readAllText: readAllText,
            readAllBytes: readAllBytes,
            writeDurableBytes: writeDurableBytes,
            writeDurableText: writeDurableText,
            atomicMove: atomicMove);
        _current = new UserSettings();
        _current.NormalizeInPlace();
    }

    public string SettingsPath => _store.FilePath;
    public string BackupPath => _store.BackupPath;
    public bool IsStorageAvailable => _store.IsStorageAvailable;
    public bool SaveBlockedByUnsupportedVersion => _saveBlockedByUnsupportedVersion;
    public int? UnsupportedSchemaVersion => _unsupportedSchemaVersion > 0 ? _unsupportedSchemaVersion : null;
    public string LoadStatus => _loadStatus;

    public UserSettings Current
    {
        get
        {
            lock (_gate)
                return _current.Clone();
        }
    }

    public event EventHandler<UserSettings>? SettingsChanged;

    public string FormatSanitizedSummary()
    {
        UserSettings snap = Current;
        string schemaInfo = UnsupportedSchemaVersion is int future
            ? $"unsupported-future-v{future} (read-only defaults)"
            : $"v{snap.Version} ({_loadStatus})";
        return $"schema={schemaInfo}, theme={snap.Appearance.ThemeMode}, density={snap.Appearance.DensityMode}, "
            + $"middleClick={snap.TabBehavior.MiddleClickAction}, split={snap.Layout.DefaultSplitOrientation}/{snap.Layout.DefaultSplitRatio:0.##}/{snap.Layout.DividerThicknessDip}dip, "
            + $"restore={snap.Intelligence.StartupRestoreMode}, allowLaunch={snap.Intelligence.AllowTemplateAppLaunch}, autoGroup={snap.Intelligence.EnableAutoGroupRules}";
    }

    public UserSettings Load()
    {
        var defaults = new UserSettings();
        defaults.NormalizeInPlace();

        if (!_store.IsStorageAvailable)
        {
            _loadStatus = "storage-unavailable";
            SetCurrent(defaults);
            return Current;
        }

        AtomicFilePathKind primaryKind = _store.ClassifyPath(SettingsPath, out string primaryReason);
        if (primaryKind == AtomicFilePathKind.Missing)
        {
            if (_store.ClassifyPath(BackupPath, out _) == AtomicFilePathKind.File)
            {
                SettingsReadKind backupReadKind = TryReadSettingsFile(BackupPath, out UserSettings? backupSettings, out int backupVersion, out _);
                if (backupReadKind == SettingsReadKind.Unsupported)
                {
                    _saveBlockedByUnsupportedVersion = true;
                    _unsupportedSchemaVersion = backupVersion;
                    _loadStatus = $"unsupported-v{backupVersion}";
                    _log.Log($"SettingsService.Load backup uses unsupported future schema v{backupVersion}; keeping defaults read-only.");
                    SetCurrent(defaults);
                    return Current;
                }
                if (backupReadKind == SettingsReadKind.Valid && backupSettings != null)
                {
                    _loadStatus = "recovered-from-backup";
                    SetCurrent(backupSettings);
                    return Current;
                }
            }

            _loadStatus = "default";
            SetCurrent(defaults);
            return Current;
        }

        if (primaryKind == AtomicFilePathKind.Directory || primaryKind == AtomicFilePathKind.Unreadable)
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "unreadable";
            _log.Log($"SettingsService.Load primary path is unreadable ({primaryReason}); running with in-memory defaults without overwriting.");
            SetCurrent(defaults);
            return Current;
        }

        SettingsReadKind primaryReadKind = TryReadSettingsFile(SettingsPath, out UserSettings? loaded, out int detectedVersion, out string readReason);
        if (primaryReadKind == SettingsReadKind.Unsupported)
        {
            _saveBlockedByUnsupportedVersion = true;
            _unsupportedSchemaVersion = detectedVersion;
            _loadStatus = $"unsupported-v{detectedVersion}";
            _log.Log($"SettingsService.Load primary uses unsupported future schema v{detectedVersion}; preserving file and refusing overwrites.");
            SetCurrent(defaults);
            return Current;
        }
        if (primaryReadKind == SettingsReadKind.Unreadable)
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "unreadable";
            _log.Log($"SettingsService.Load primary settings unreadable ({readReason}); preserving file and running with in-memory defaults without overwriting.");
            SetCurrent(defaults);
            return Current;
        }
        if (primaryReadKind == SettingsReadKind.Valid && loaded != null)
        {
            _loadStatus = "loaded";
            SetCurrent(loaded);
            return Current;
        }

        // Corrupt primary: quarantine and attempt backup fallback, then safe defaults.
        _log.Log($"SettingsService.Load primary settings corrupt ({readReason}); quarantining.");
        if (!_store.QuarantineCorruptFile())
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "quarantine-failed";
            SetCurrent(defaults);
            return Current;
        }

        if (_store.ClassifyPath(BackupPath, out _) == AtomicFilePathKind.File)
        {
            SettingsReadKind fallbackKind = TryReadSettingsFile(BackupPath, out UserSettings? fallback, out int fallbackVersion, out _);
            if (fallbackKind == SettingsReadKind.Unsupported)
            {
                _saveBlockedByUnsupportedVersion = true;
                _unsupportedSchemaVersion = fallbackVersion;
                _loadStatus = $"unsupported-v{fallbackVersion}";
                SetCurrent(defaults);
                return Current;
            }
            if (fallbackKind == SettingsReadKind.Valid && fallback != null)
            {
                _loadStatus = "quarantined-recovered-backup";
                SetCurrent(fallback);
                return Current;
            }
        }

        _loadStatus = "quarantined-defaults";
        SetCurrent(defaults);
        return Current;
    }

    public bool Update(Action<UserSettings> mutator)
    {
        if (mutator == null)
            throw new ArgumentNullException(nameof(mutator));

        UserSettings candidate = Current;
        mutator(candidate);
        return Save(candidate);
    }

    public bool Save(UserSettings updated)
    {
        if (updated == null)
            throw new ArgumentNullException(nameof(updated));

        UserSettings snapshot = updated.Clone();
        snapshot.NormalizeInPlace();

        if (!_store.IsStorageAvailable)
        {
            _log.Log("SettingsService.Save skipped because durable storage is unavailable.");
            return false;
        }
        if (_saveBlockedByUnsupportedVersion)
        {
            _log.Log("SettingsService.Save refused because an unsupported or unreadable settings file is preserved on disk.");
            return false;
        }

        AtomicFilePathKind currentKind = _store.ClassifyPath(SettingsPath, out string reason);
        if (currentKind == AtomicFilePathKind.Directory || currentKind == AtomicFilePathKind.Unreadable)
        {
            _log.Log($"SettingsService.Save skipped because settings path is not safely writable ({reason}).");
            return false;
        }

        string json = JsonSerializer.Serialize(snapshot, TabDockJsonContext.Default.UserSettings);
        bool saved = _store.SaveSync(
            json,
            successLogMessage: $"Saved settings to {DiagnosticEnvironmentService.RedactPath(SettingsPath)} (schema={UserSettings.CurrentVersion})");
        if (!saved)
            return false;

        SetCurrent(snapshot);
        SettingsChanged?.Invoke(this, snapshot.Clone());
        return true;
    }

    private void SetCurrent(UserSettings settings)
    {
        lock (_gate)
            _current = settings.Clone();
    }

    private SettingsReadKind TryReadSettingsFile(
        string path,
        out UserSettings? settings,
        out int detectedVersion,
        out string reason)
    {
        settings = null;
        detectedVersion = UserSettings.CurrentVersion;
        reason = string.Empty;

        string json;
        try
        {
            json = _store.ReadAllText(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            reason = ex.GetType().Name + ": " + ex.Message;
            return SettingsReadKind.Unreadable;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                reason = "root is not an object";
                return SettingsReadKind.Corrupt;
            }

            if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(doc.RootElement, "Version", out JsonElement versionEl))
            {
                if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out int v) || v < 1)
                {
                    reason = "invalid Version field";
                    return SettingsReadKind.Corrupt;
                }
                detectedVersion = v;
                if (v > UserSettings.CurrentVersion)
                {
                    return SettingsReadKind.Unsupported;
                }
            }

            UserSettings? parsed = JsonSerializer.Deserialize(json, TabDockJsonContext.Default.UserSettings);
            if (parsed == null)
            {
                reason = "deserialized null";
                return SettingsReadKind.Corrupt;
            }
            parsed.NormalizeInPlace();
            settings = parsed;
            return SettingsReadKind.Valid;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            reason = ex.Message;
            return SettingsReadKind.Corrupt;
        }
    }
}
