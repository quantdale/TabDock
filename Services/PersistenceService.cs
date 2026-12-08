using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Saves and restores group metadata to state.json. The service distinguishes
/// missing, corrupt, unsupported, and unreadable files so a fail-safe read
/// error can never be mistaken for an empty user state.
/// </summary>
public sealed class PersistenceService
{
    private enum StateReadKind
    {
        Valid,
        Corrupt,
        Unsupported,
        Unreadable,
    }

    private readonly LoggingService _log;
    private readonly AtomicJsonFileStore _store;

    // A read/access failure or unsupported future file is not evidence that the
    // user's state is empty. Block later saves in that process.
    private volatile bool _stateLoadFailed;
    private volatile bool _needsPreUpgradeV2Backup;

    public PersistenceService(LoggingService log, string? statePath = null)
        : this(log, statePath, path => File.GetAttributes(path), path => File.ReadAllText(path))
    {
    }

    internal PersistenceService(
        LoggingService log,
        string? statePath,
        Func<string, FileAttributes> getAttributes,
        Func<string, string> readAllText,
        Func<string, byte[]>? readAllBytes = null,
        Action<string, byte[]>? writeDurableBytes = null,
        Action<string, string>? writeDurableText = null,
        Action<string, string>? atomicMove = null)
    {
        _log = log;
        _store = new AtomicJsonFileStore(
            log,
            ownerName: nameof(PersistenceService),
            fileName: "state.json",
            explicitPath: statePath,
            getAttributes: getAttributes,
            readAllText: readAllText,
            readAllBytes: readAllBytes,
            writeDurableBytes: writeDurableBytes,
            writeDurableText: writeDurableText,
            atomicMove: atomicMove);
    }

    public string StatePath => _store.FilePath;

    public string BackupPath => _store.BackupPath;

    public string PreUpgradeV2BackupPath => Path.Combine(
        Path.GetDirectoryName(StatePath) ?? string.Empty,
        Path.GetFileNameWithoutExtension(StatePath) + ".v2.pre-upgrade.bak");

    public bool IsStorageAvailable => _store.IsStorageAvailable;

    public string? StorageFailureReason => _store.StorageFailureReason;

    internal bool StateLoadFailed => _stateLoadFailed;

    /// <summary>
    /// Awaits the most recently enqueued off-thread write (if any). Used for a
    /// graceful shutdown flush and for deterministic tests; it never chains or
    /// serializes the writes, so coalescing is preserved.
    /// </summary>
    public System.Threading.Tasks.Task WhenWritesSettledAsync()
        => _store.WhenWritesSettledAsync();

    /// <summary>
    /// Safety-boundary save (capture, release, group mutation, rescue). Runs the
    /// full durable write synchronously on the calling thread but still goes
    /// through the single serialized disk gate so it can never interleave with a
    /// concurrent debounced write.
    /// </summary>
    public void Save(IEnumerable<Group> groups)
    {
        string? json = BuildStateJson(groups);
        if (json == null)
            return;
        _store.SaveSync(
            json,
            beforeCommitHook: EnsurePreUpgradeV2BackupIfNeeded,
            successLogMessage: $"Saved state to {DiagnosticEnvironmentService.RedactPath(StatePath)} (schema={PersistedState.CurrentVersion})");
    }

    public void SaveAsync(IEnumerable<Group> groups)
    {
        string? json = BuildStateJson(groups);
        if (json == null)
            return;
        _store.SaveAsync(
            json,
            beforeCommitHook: EnsurePreUpgradeV2BackupIfNeeded,
            successLogMessage: $"Saved state to {DiagnosticEnvironmentService.RedactPath(StatePath)} (schema={PersistedState.CurrentVersion})");
    }

    private bool EnsurePreUpgradeV2BackupIfNeeded()
    {
        if (!_needsPreUpgradeV2Backup)
            return true;
        if (_store.TryCreateOneShotBackupCopy(PreUpgradeV2BackupPath))
        {
            _needsPreUpgradeV2Backup = false;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Builds the immutable serialized state JSON (and validates the target
    /// path) on the caller's thread. Returns null only when the request is
    /// rejected outright (storage unavailable or unsafe load). An admitted
    /// snapshot must claim a request generation even when it equals the last
    /// completed disk content, so unchanged-content suppression happens later,
    /// inside the serialized writer decision.
    /// </summary>
    private string? BuildStateJson(IEnumerable<Group> groups)
    {
        if (!IsStorageAvailable)
        {
            _log.Log("PersistenceService.Save skipped because durable state storage is unavailable.");
            return null;
        }

        if (_stateLoadFailed)
        {
            _log.Log("PersistenceService.Save skipped because the existing state could not be read safely this session.");
            return null;
        }

        var state = new PersistedState { Version = PersistedState.CurrentVersion };
        foreach (Group g in groups)
        {
            if (!g.HasMaterializedTabs)
            {
                // Empty shells are useful during the current session but
                // have no durable layout intent. Persisting them makes a
                // fresh shell reappear at every startup and allowed
                // failed picker attempts to accumulate zero-tab groups.
                _log.Log($"PersistenceService.Save skipped unmaterialized empty group {g.Id}.");
                continue;
            }

            bool useLiveMembers = g.Members.Count > 0 && !g.HasEmergencyLayoutSnapshot;
            var pg = new PersistedGroup
            {
                Id = g.Id,
                Name = g.Name,
                AccentColor = g.AccentColor,
                // Restored/unpopulated and emergency-snapshotted groups keep
                // saved active intent rather than the clamped or partial live
                // index left by release.
                ActiveIndex = useLiveMembers ? g.ActiveIndex : g.PersistedActiveIndex,
                TemplateId = g.TemplateId,
                Layout = g.PersistedLayout?.Clone(),
                LastActiveUtc = g.LastActiveUtc,
            };

            if (useLiveMembers)
            {
                foreach (CapturedWindow m in g.Members)
                    pg.Tabs.Add(ToPersistedTab(m));
            }
            else
            {
                foreach (PersistedTabMetadata pm in g.PersistedTabs)
                    pg.Tabs.Add(ToPersistedTab(pm));
            }
            state.Groups.Add(pg);
        }

        string json = JsonSerializer.Serialize(state, TabDockJsonContext.Default.PersistedState);

        AtomicFilePathKind currentPath = _store.ClassifyPath(StatePath, out string currentReason);
        if (currentPath == AtomicFilePathKind.Directory || currentPath == AtomicFilePathKind.Unreadable)
        {
            _log.Log($"PersistenceService.Save skipped because the primary state path is not safely writable ({currentReason}).");
            return null;
        }

        return json;
    }

    public List<Group> Load()
    {
        var result = new List<Group>();
        try
        {
            return LoadCore(result);
        }
        catch (Exception ex)
        {
            // A load failure of any kind is not evidence that the user's state
            // is empty. Latch save protection before returning so an emergency
            // or exit cleanup save cannot replace unresolved evidence.
            _stateLoadFailed = true;
            result.Clear();
            _log.LogException("PersistenceService.Load unexpected failure; refusing later saves", ex);
            return result;
        }
    }

    private List<Group> LoadCore(List<Group> result)
    {
        if (!IsStorageAvailable)
        {
            _stateLoadFailed = true;
            _log.Log("PersistenceService.Load disabled because durable state storage is unavailable.");
            return result;
        }

        AtomicFilePathKind primaryPath = _store.ClassifyPath(StatePath, out string primaryPathReason);
        if (primaryPath == AtomicFilePathKind.Directory)
        {
            _stateLoadFailed = true;
            _log.Log("PersistenceService.Load primary path is a directory; treating it as unreadable and refusing overwrite.");
            return result;
        }
        if (primaryPath == AtomicFilePathKind.Unreadable)
        {
            _stateLoadFailed = true;
            _log.Log($"PersistenceService.Load primary path is unreadable ({primaryPathReason}); preserving it and refusing backup/empty fallback.");
            return result;
        }

        if (primaryPath == AtomicFilePathKind.Missing)
        {
            AtomicFilePathKind backupPath = _store.ClassifyPath(BackupPath, out string backupPathReason);
            if (backupPath == AtomicFilePathKind.Missing)
            {
                _log.Log("No persisted state found.");
                return result;
            }
            if (backupPath != AtomicFilePathKind.File)
            {
                _stateLoadFailed = true;
                _log.Log($"PersistenceService.Load backup unavailable ({backupPathReason}); refusing to create an empty primary.");
                return result;
            }

            // A missing primary is not an unreadable primary. A valid backup is
            // safe to use because no unknown primary data is being replaced.
            StateReadKind backupKind = TryReadStateFile(BackupPath, out PersistedState? backup, out string backupReason);
            if (backupKind != StateReadKind.Valid || backup == null)
            {
                _stateLoadFailed = true;
                _log.Log($"PersistenceService.Load backup unavailable ({backupReason}); refusing to create an empty primary.");
                return result;
            }
            _log.Log("PersistenceService.Load recovered a valid backup because the primary state file was missing.");
            return RestoreGroups(backup, result);
        }

        StateReadKind primaryKind = TryReadStateFile(StatePath, out PersistedState? primary, out string primaryReason);
        if (primaryKind == StateReadKind.Valid && primary != null)
            return RestoreGroups(primary, result);

        if (primaryKind == StateReadKind.Unreadable)
        {
            _stateLoadFailed = true;
            _log.Log($"PersistenceService.Load primary is unreadable ({primaryReason}); preserving it and refusing backup/empty fallback.");
            return result;
        }

        if (primaryKind == StateReadKind.Unsupported)
        {
            _stateLoadFailed = true;
            _log.Log($"PersistenceService.Load primary uses an unsupported future schema ({primaryReason}); preserving it and refusing downgrade.");
            return result;
        }

        // Only proven corruption reaches this branch. Quarantine must succeed
        // before a backup can become authoritative; otherwise the unknown
        // primary evidence remains in place and saves are blocked.
        if (!_store.QuarantineCorruptFile())
        {
            _stateLoadFailed = true;
            return result;
        }

        if (_store.ClassifyPath(BackupPath, out string corruptBackupReason) != AtomicFilePathKind.File)
        {
            _stateLoadFailed = true;
            _log.Log($"PersistenceService.Load primary was corrupt and quarantined; no usable backup exists ({corruptBackupReason}).");
            return result;
        }

        StateReadKind backupFallbackKind = TryReadStateFile(BackupPath, out PersistedState? backupFallback, out string backupFallbackReason);
        if (backupFallbackKind == StateReadKind.Valid && backupFallback != null)
        {
            _log.Log("PersistenceService.Load recovered a valid backup after quarantining corrupt primary state.");
            return RestoreGroups(backupFallback, result);
        }

        _log.Log($"PersistenceService.Load backup was not usable ({backupFallbackReason}); corrupt primary evidence remains quarantined.");
        _stateLoadFailed = true;
        return result;
    }

    private StateReadKind TryReadStateFile(string path, out PersistedState? state, out string reason)
    {
        state = null;
        reason = string.Empty;
        string json;
        try
        {
            json = _store.ReadAllText(path);
        }
        catch (UnauthorizedAccessException ex)
        {
            reason = "access-denied: " + ex.Message;
            return StateReadKind.Unreadable;
        }
        catch (IOException ex)
        {
            reason = "io-error: " + ex.Message;
            return StateReadKind.Unreadable;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name + ": " + ex.Message;
            return StateReadKind.Unreadable;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                reason = "root is not an object";
                return StateReadKind.Corrupt;
            }

            StateSchemaVersionKind versionKind = StateSchemaVersionPolicy.Classify(
                document.RootElement,
                out int version,
                out string versionReason);
            if (versionKind == StateSchemaVersionKind.Corrupt)
            {
                reason = versionReason;
                return StateReadKind.Corrupt;
            }
            if (versionKind == StateSchemaVersionKind.Unsupported)
            {
                reason = versionReason;
                return StateReadKind.Unsupported;
            }

            if (!StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(document.RootElement, "Groups", out JsonElement groups)
                || groups.ValueKind != JsonValueKind.Array)
            {
                reason = "Groups array is missing";
                return StateReadKind.Corrupt;
            }

            state = new PersistedState
            {
                Version = PersistedState.CurrentVersion,
                Groups = new List<PersistedGroup>(),
            };
            int skippedGroups = 0;
            int skippedTabs = 0;
            bool hasMaterializedGroup = false;
            int groupIndex = 0;
            foreach (JsonElement groupElement in groups.EnumerateArray())
            {
                if (groupElement.ValueKind == JsonValueKind.Null)
                {
                    skippedGroups++;
                    _log.Log($"PersistenceService.Load skipped null group record at index {groupIndex}.");
                    groupIndex++;
                    continue;
                }
                if (!TryReadPersistedGroup(groupElement, groupIndex, out PersistedGroup? group, out int groupSkippedTabs))
                {
                    skippedGroups++;
                    groupIndex++;
                    continue;
                }
                skippedTabs += groupSkippedTabs;
                if (group != null)
                {
                    state.Groups.Add(group);
                    hasMaterializedGroup |= group.Tabs.Count > 0;
                }
                groupIndex++;
            }

            if (skippedGroups > 0 || skippedTabs > 0)
            {
                // An intact empty layout is authoritative. A damaged layout
                // with nothing salvageable is not: preserve it and let the
                // existing quarantine/backup policy decide what can be loaded.
                if (!hasMaterializedGroup)
                {
                    reason = $"no materialized groups survived ({skippedGroups} malformed groups, {skippedTabs} malformed tabs)";
                    state = null;
                    return StateReadKind.Corrupt;
                }
                _store.QuarantinePartialSalvageSource(path, json);
                _log.Log($"PersistenceService.Load salvaged valid records; skipped {skippedGroups} group record(s) and {skippedTabs} nested tab record(s).");
            }

            if (version < PersistedState.CurrentVersion)
            {
                if (version == 2 && string.Equals(path, StatePath, StringComparison.OrdinalIgnoreCase))
                    _needsPreUpgradeV2Backup = true;
                _log.Log($"PersistenceService.Load migrated schema version {version} to {PersistedState.CurrentVersion} in memory.");
            }
            state = StateSchemaMigrator.MigrateToCurrent(state, version);
            return StateReadKind.Valid;
        }
        catch (JsonException ex)
        {
            reason = "malformed-json: " + ex.Message;
            return StateReadKind.Corrupt;
        }
    }

    private bool TryReadPersistedGroup(
        JsonElement element,
        int groupIndex,
        out PersistedGroup? group,
        out int skippedTabs)
    {
        group = null;
        skippedTabs = 0;
        if (element.ValueKind != JsonValueKind.Object)
        {
            _log.Log($"PersistenceService.Load skipped malformed group record at index {groupIndex}.");
            return false;
        }

        var restored = new PersistedGroup();
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "Id", out JsonElement idElement)
            && idElement.ValueKind == JsonValueKind.String)
        {
            if (!idElement.TryGetGuid(out Guid id))
                _log.Log($"PersistenceService.Load ignored malformed group ID at index {groupIndex}.");
            else
                restored.Id = id;
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "Name", out JsonElement nameElement))
        {
            if (nameElement.ValueKind == JsonValueKind.String)
                restored.Name = nameElement.GetString() ?? string.Empty;
            else if (nameElement.ValueKind != JsonValueKind.Null)
                _log.Log($"PersistenceService.Load ignored malformed group name at index {groupIndex}.");
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "AccentColor", out JsonElement accentElement))
        {
            if (accentElement.ValueKind == JsonValueKind.String)
                restored.AccentColor = accentElement.GetString() ?? string.Empty;
            else if (accentElement.ValueKind != JsonValueKind.Null)
                _log.Log($"PersistenceService.Load ignored malformed group accent at index {groupIndex}.");
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "ActiveIndex", out JsonElement activeElement)
            && activeElement.ValueKind == JsonValueKind.Number
            && activeElement.TryGetInt32(out int activeIndex))
        {
            restored.ActiveIndex = activeIndex;
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "TemplateId", out JsonElement templateElement)
            && templateElement.ValueKind == JsonValueKind.String
            && templateElement.TryGetGuid(out Guid templateId))
        {
            restored.TemplateId = templateId;
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "LastActiveUtc", out JsonElement lastActiveElement)
            && lastActiveElement.ValueKind == JsonValueKind.String
            && lastActiveElement.TryGetDateTimeOffset(out DateTimeOffset lastActiveUtc))
        {
            restored.LastActiveUtc = lastActiveUtc;
        }
        if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "Layout", out JsonElement layoutElement)
            && layoutElement.ValueKind == JsonValueKind.Object)
        {
            try
            {
                restored.Layout = JsonSerializer.Deserialize(
                    layoutElement.GetRawText(),
                    TabDockJsonContext.Default.PersistedLayoutState);
            }
            catch (JsonException ex)
            {
                _log.Log($"PersistenceService.Load ignored malformed layout metadata at group {groupIndex} ({ex.GetType().Name}).");
            }
        }

        if (!StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(element, "Tabs", out JsonElement tabsElement)
            || tabsElement.ValueKind == JsonValueKind.Null)
        {
            group = restored;
            return true;
        }
        if (tabsElement.ValueKind != JsonValueKind.Array)
        {
            _log.Log($"PersistenceService.Load skipped group {groupIndex} because its Tabs record is malformed.");
            return false;
        }

        int tabIndex = 0;
        int survivingTabsBeforeActive = 0;
        foreach (JsonElement tabElement in tabsElement.EnumerateArray())
        {
            if (tabElement.ValueKind == JsonValueKind.Null || tabElement.ValueKind != JsonValueKind.Object)
            {
                skippedTabs++;
                _log.Log($"PersistenceService.Load skipped malformed tab record at group {groupIndex}, index {tabIndex}.");
                tabIndex++;
                continue;
            }

            try
            {
                PersistedTab? tab = JsonSerializer.Deserialize(
                    tabElement.GetRawText(),
                    TabDockJsonContext.Default.PersistedTab);
                if (tab == null)
                {
                    skippedTabs++;
                    _log.Log($"PersistenceService.Load skipped null tab record at group {groupIndex}, index {tabIndex}.");
                }
                else
                {
                    restored.Tabs.Add(tab);
                    if (tabIndex < restored.ActiveIndex)
                        survivingTabsBeforeActive++;
                }
            }
            catch (JsonException ex)
            {
                skippedTabs++;
                _log.Log($"PersistenceService.Load skipped malformed tab record at group {groupIndex}, index {tabIndex} ({ex.GetType().Name}).");
            }
            tabIndex++;
        }

        // Keep the original selected tab after compacting the list. If it was
        // malformed, this points at the next survivor; RestoreGroups clamps
        // to the last survivor when nothing remains after the original slot.
        restored.ActiveIndex = survivingTabsBeforeActive;
        group = restored;
        return true;
    }
    private List<Group> RestoreGroups(PersistedState state, List<Group> result)
    {
        // A single null entry in the persisted array must not prevent the
        // well-formed groups from restoring.
        state.Groups.RemoveAll(g => g == null);
        var usedGroupIds = new HashSet<Guid>();

        foreach (PersistedGroup pg in state.Groups)
        {
            try
            {
                if (pg.Tabs == null || pg.Tabs.Count == 0)
                {
                    // Empty records from older versions are valid JSON but do
                    // not contain recoverable layout intent. Do not reopen
                    // them as empty containers; this also cleans up the
                    // accumulated shells that predated the save filter.
                    _log.Log($"PersistenceService.Load skipped unmaterialized empty group {pg.Id}.");
                    continue;
                }

                string accent = string.IsNullOrWhiteSpace(pg.AccentColor) ? "#2196F3" : pg.AccentColor;
                if (!TryParseAccentColor(accent, out _))
                {
                    _log.Log($"PersistenceService.Load found an invalid accent value for group {pg.Id}; falling back to default.");
                    accent = "#2196F3";
                }

                Guid groupId = pg.Id;
                if (groupId == Guid.Empty || !usedGroupIds.Add(groupId))
                {
                    Guid originalId = groupId;
                    do { groupId = Guid.NewGuid(); } while (!usedGroupIds.Add(groupId));
                    _log.Log(originalId == Guid.Empty
                        ? $"Persisted group had an empty ID; assigned {groupId}."
                        : $"Duplicate persisted group ID {originalId}; assigned {groupId} to the later group.");
                }

                var group = new Group
                {
                    Id = groupId,
                    Name = string.IsNullOrWhiteSpace(pg.Name) ? "Group" : pg.Name,
                    AccentColor = accent,
                    TemplateId = pg.TemplateId,
                    PersistedLayout = pg.Layout?.Clone(),
                    LastActiveUtc = pg.LastActiveUtc,
                };
                foreach (PersistedTab? pt in pg.Tabs)
                {
                    if (pt == null)
                    {
                        _log.Log($"PersistenceService.Load skipped a null nested tab in group {pg.Id}.");
                        continue;
                    }
                    try
                    {
                        group.PersistedTabs.Add(new PersistedTabMetadata
                        {
                            TabId = pt.TabId,
                            IsPinned = pt.IsPinned,
                            ExePath = pt.ExePath ?? string.Empty,
                            WindowClass = pt.WindowClass ?? string.Empty,
                            OriginalTitle = pt.OriginalTitle ?? string.Empty,
                            MatchTitleHint = pt.MatchTitleHint ?? string.Empty,
                            CustomLabel = pt.CustomLabel ?? string.Empty,
                            TemplateSlotId = pt.TemplateSlotId,
                            Left = pt.Left,
                            Top = pt.Top,
                            Right = pt.Right,
                            Bottom = pt.Bottom,
                            WasMaximized = pt.WasMaximized,
                        });
                    }
                    catch (Exception tabEx)
                    {
                        _log.LogException($"PersistenceService.Load skipped malformed tab in group {pg.Id}", tabEx);
                    }
                }
                int boundedActiveIndex = group.PersistedTabs.Count == 0
                    ? 0
                    : Math.Clamp(pg.ActiveIndex, 0, group.PersistedTabs.Count - 1);
                if (boundedActiveIndex != pg.ActiveIndex)
                    _log.Log($"PersistenceService.Load bounded active index for group {group.Id} from {pg.ActiveIndex} to {boundedActiveIndex}.");
                group.PersistedActiveIndex = boundedActiveIndex;
                group.ActiveIndex = boundedActiveIndex;
                result.Add(group);
            }
            catch (Exception groupEx)
            {
                _log.LogException($"PersistenceService.Load group {pg?.Id}", groupEx);
            }
        }

        _log.Log($"Restored {result.Count} group(s) from {DiagnosticEnvironmentService.RedactPath(StatePath)} (schema={state.Version})");
        return result;
    }

    private static PersistedTab ToPersistedTab(CapturedWindow m)
        => new()
        {
            TabId = m.TabId,
            IsPinned = m.IsPinned,
            ExePath = m.ExePath,
            WindowClass = m.OriginalClassName,
            OriginalTitle = m.OriginalTitle,
            MatchTitleHint = m.OriginalTitle,
            CustomLabel = m.CustomLabel,
            TemplateSlotId = m.TemplateSlotId,
            Left = m.OriginalBounds.left,
            Top = m.OriginalBounds.top,
            Right = m.OriginalBounds.right,
            Bottom = m.OriginalBounds.bottom,
            WasMaximized = m.WasMaximized,
        };

    private static PersistedTab ToPersistedTab(PersistedTabMetadata pm)
        => new()
        {
            TabId = pm.TabId,
            IsPinned = pm.IsPinned,
            ExePath = pm.ExePath,
            WindowClass = pm.WindowClass,
            OriginalTitle = pm.OriginalTitle,
            MatchTitleHint = pm.MatchTitleHint,
            CustomLabel = pm.CustomLabel,
            TemplateSlotId = pm.TemplateSlotId,
            Left = pm.Left,
            Top = pm.Top,
            Right = pm.Right,
            Bottom = pm.Bottom,
            WasMaximized = pm.WasMaximized,
        };

    private static bool TryParseAccentColor(string value, out object? color)
    {
        color = null;
        try
        {
            color = ColorConverter.ConvertFromString(value);
            return color != null;
        }
        catch
        {
            return false;
        }
    }
}
