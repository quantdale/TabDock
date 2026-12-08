using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Loads, validates, persists, and manages reusable workspace templates and
/// optional workspace rules stored in templates.json (schema v1) via
/// AtomicJsonFileStore under ProductStorage's "templates" role, cleanly
/// separated from transient live session state (state.json).
///
/// Security invariants:
/// - Forward schema versions fail closed without overwriting the file on disk.
/// - Corrupt files are quarantined; partial salvage or external import
///   forcibly resets AllowLaunch = false on all slots and Enabled = false on
///   all rules so damaged/untrusted files can never silently authorize
///   executable launching or background capture.
/// </summary>
public sealed class TemplatesService
{
    private enum TemplatesReadKind
    {
        Valid,
        PartialSalvage,
        Unsupported,
        Corrupt,
        Unreadable,
    }

    private readonly LoggingService _log;
    private readonly AtomicJsonFileStore _store;
    private readonly object _gate = new();
    private WorkspaceTemplatesDocument _current = new();
    private volatile bool _saveBlockedByUnsupportedVersion;
    private volatile int _unsupportedSchemaVersion;
    private volatile string _loadStatus = "empty";

    public TemplatesService(LoggingService log, string? templatesPath = null)
        : this(log, templatesPath, getAttributes: null, readAllText: null)
    {
    }

    internal TemplatesService(
        LoggingService log,
        string? templatesPath,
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
            ownerName: nameof(TemplatesService),
            fileName: "templates.json",
            explicitPath: templatesPath,
            getAttributes: getAttributes,
            readAllText: readAllText,
            readAllBytes: readAllBytes,
            writeDurableBytes: writeDurableBytes,
            writeDurableText: writeDurableText,
            atomicMove: atomicMove);
        _current.NormalizeInPlace();
    }

    public string TemplatesPath => _store.FilePath;
    public string BackupPath => _store.BackupPath;
    public bool IsStorageAvailable => _store.IsStorageAvailable;
    public bool SaveBlockedByUnsupportedVersion => _saveBlockedByUnsupportedVersion;
    public int? UnsupportedSchemaVersion => _unsupportedSchemaVersion > 0 ? _unsupportedSchemaVersion : null;
    public string LoadStatus => _loadStatus;

    public event EventHandler? TemplatesChanged;

    public WorkspaceTemplatesDocument Current
    {
        get
        {
            lock (_gate)
                return _current.Clone();
        }
    }

    public IReadOnlyList<WorkspaceTemplate> GetTemplates()
    {
        lock (_gate)
            return _current.Templates.Select(t => t.Clone()).ToList();
    }

    public WorkspaceTemplate? GetTemplate(Guid id)
    {
        lock (_gate)
            return _current.Templates.FirstOrDefault(t => t.Id == id)?.Clone();
    }

    public IReadOnlyList<WorkspaceRule> GetRules()
    {
        lock (_gate)
            return _current.Rules.Select(r => r.Clone()).ToList();
    }

    public WorkspaceTemplatesDocument Load()
    {
        var empty = new WorkspaceTemplatesDocument();
        empty.NormalizeInPlace();

        if (!_store.IsStorageAvailable)
        {
            _loadStatus = "storage-unavailable";
            SetCurrent(empty);
            return Current;
        }

        AtomicFilePathKind primaryKind = _store.ClassifyPath(TemplatesPath, out string primaryReason);
        if (primaryKind == AtomicFilePathKind.Missing)
        {
            if (_store.ClassifyPath(BackupPath, out _) == AtomicFilePathKind.File)
            {
                TemplatesReadKind backupKind = TryReadTemplatesFile(BackupPath, out WorkspaceTemplatesDocument? backupDoc, out int backupVersion, out string backupRaw, out _);
                if (backupKind == TemplatesReadKind.Unsupported)
                {
                    _saveBlockedByUnsupportedVersion = true;
                    _unsupportedSchemaVersion = backupVersion;
                    _loadStatus = $"unsupported-v{backupVersion}";
                    _log.Log($"TemplatesService.Load backup uses unsupported future schema v{backupVersion}; keeping empty read-only.");
                    SetCurrent(empty);
                    return Current;
                }
                if (backupKind == TemplatesReadKind.Valid && backupDoc != null)
                {
                    _loadStatus = "recovered-from-backup";
                    SetCurrent(backupDoc);
                    return Current;
                }
                if (backupKind == TemplatesReadKind.PartialSalvage && backupDoc != null)
                {
                    backupDoc.ForceResetUnsafeAutomationFlags();
                    _store.QuarantinePartialSalvageSource(BackupPath, backupRaw);
                    _loadStatus = "salvaged-from-backup";
                    SetCurrent(backupDoc);
                    return Current;
                }
            }

            _loadStatus = "empty";
            SetCurrent(empty);
            return Current;
        }

        if (primaryKind == AtomicFilePathKind.Directory || primaryKind == AtomicFilePathKind.Unreadable)
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "unreadable";
            _log.Log($"TemplatesService.Load primary path is unreadable ({primaryReason}); running with empty in-memory catalog without overwriting.");
            SetCurrent(empty);
            return Current;
        }

        TemplatesReadKind primaryReadKind = TryReadTemplatesFile(TemplatesPath, out WorkspaceTemplatesDocument? loaded, out int detectedVersion, out string rawJson, out string readReason);
        if (primaryReadKind == TemplatesReadKind.Unsupported)
        {
            _saveBlockedByUnsupportedVersion = true;
            _unsupportedSchemaVersion = detectedVersion;
            _loadStatus = $"unsupported-v{detectedVersion}";
            _log.Log($"TemplatesService.Load primary uses unsupported future schema v{detectedVersion}; preserving file and refusing overwrites.");
            SetCurrent(empty);
            return Current;
        }
        if (primaryReadKind == TemplatesReadKind.Unreadable)
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "unreadable";
            _log.Log($"TemplatesService.Load primary templates unreadable ({readReason}); preserving file without overwriting.");
            SetCurrent(empty);
            return Current;
        }
        if (primaryReadKind == TemplatesReadKind.Valid && loaded != null)
        {
            _loadStatus = "loaded";
            SetCurrent(loaded);
            return Current;
        }
        if (primaryReadKind == TemplatesReadKind.PartialSalvage && loaded != null)
        {
            loaded.ForceResetUnsafeAutomationFlags();
            _store.QuarantinePartialSalvageSource(TemplatesPath, rawJson);
            _loadStatus = "partial-salvage";
            SetCurrent(loaded);
            SaveDocumentInternal(loaded, notify: false);
            return Current;
        }

        // Corrupt primary: quarantine and attempt backup fallback, then safe empty catalog.
        _log.Log($"TemplatesService.Load primary templates corrupt ({readReason}); quarantining.");
        if (!_store.QuarantineCorruptFile())
        {
            _saveBlockedByUnsupportedVersion = true;
            _loadStatus = "quarantine-failed";
            SetCurrent(empty);
            return Current;
        }

        if (_store.ClassifyPath(BackupPath, out _) == AtomicFilePathKind.File)
        {
            TemplatesReadKind fallbackKind = TryReadTemplatesFile(BackupPath, out WorkspaceTemplatesDocument? fallback, out int fallbackVersion, out string fallbackRaw, out _);
            if (fallbackKind == TemplatesReadKind.Unsupported)
            {
                _saveBlockedByUnsupportedVersion = true;
                _unsupportedSchemaVersion = fallbackVersion;
                _loadStatus = $"unsupported-v{fallbackVersion}";
                SetCurrent(empty);
                return Current;
            }
            if (fallbackKind == TemplatesReadKind.Valid && fallback != null)
            {
                _loadStatus = "quarantined-recovered-backup";
                SetCurrent(fallback);
                return Current;
            }
            if (fallbackKind == TemplatesReadKind.PartialSalvage && fallback != null)
            {
                fallback.ForceResetUnsafeAutomationFlags();
                _store.QuarantinePartialSalvageSource(BackupPath, fallbackRaw);
                _loadStatus = "quarantined-salvaged-backup";
                SetCurrent(fallback);
                return Current;
            }
        }

        _loadStatus = "quarantined-empty";
        SetCurrent(empty);
        return Current;
    }

    public WorkspaceTemplate? CreateTemplate(WorkspaceTemplate template)
    {
        if (template == null)
            throw new ArgumentNullException(nameof(template));

        WorkspaceTemplatesDocument next = Current;
        WorkspaceTemplate copy = template.Clone();
        copy.NormalizeInPlace();
        copy.Id = copy.Id == Guid.Empty ? Guid.NewGuid() : copy.Id;
        while (next.Templates.Any(t => t.Id == copy.Id))
            copy.Id = Guid.NewGuid();

        copy.Name = EnsureUniqueTemplateName(next.Templates, copy.Name);
        copy.CreatedUtc = DateTimeOffset.UtcNow;
        copy.UpdatedUtc = copy.CreatedUtc;
        next.Templates.Add(copy);

        return SaveDocumentInternal(next, notify: true) ? copy.Clone() : null;
    }

    public WorkspaceTemplate? SaveFromGroup(Group group, string? templateName = null)
    {
        if (group == null)
            throw new ArgumentNullException(nameof(group));

        var slots = new List<WorkspaceTemplateSlot>();
        if (group.Members.Count > 0)
        {
            foreach (CapturedWindow member in group.Members)
            {
                WorkspaceTemplateSlot slot = WorkspaceTemplateSlot.FromCapturedWindow(member);
                slot.ExePath = CanonicalizeExePath(slot.ExePath);
                slot.AllowLaunch = false;
                slots.Add(slot);
            }
        }
        else if (group.PersistedTabs.Count > 0)
        {
            foreach (PersistedTabMetadata persisted in group.PersistedTabs)
            {
                WorkspaceTemplateSlot slot = WorkspaceTemplateSlot.FromPersistedTab(persisted);
                slot.ExePath = CanonicalizeExePath(slot.ExePath);
                slot.AllowLaunch = false;
                slots.Add(slot);
            }
        }

        var template = new WorkspaceTemplate
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(templateName) ? group.Name : templateName.Trim(),
            AccentColor = string.IsNullOrWhiteSpace(group.AccentColor) ? "#2196F3" : group.AccentColor,
            PreferredLayoutPreset = group.PersistedLayout?.Mode ?? "Single",
            Slots = slots,
        };
        template.ForceDisableLaunch();
        return CreateTemplate(template);
    }

    public bool UpdateTemplate(WorkspaceTemplate updated)
    {
        if (updated == null)
            throw new ArgumentNullException(nameof(updated));

        WorkspaceTemplatesDocument next = Current;
        int index = next.Templates.FindIndex(t => t.Id == updated.Id);
        if (index < 0)
            return false;

        WorkspaceTemplate copy = updated.Clone();
        copy.NormalizeInPlace();
        copy.CreatedUtc = next.Templates[index].CreatedUtc;
        copy.UpdatedUtc = DateTimeOffset.UtcNow;
        next.Templates[index] = copy;

        return SaveDocumentInternal(next, notify: true);
    }

    public bool RenameTemplate(Guid id, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return false;

        WorkspaceTemplatesDocument next = Current;
        WorkspaceTemplate? existing = next.Templates.FirstOrDefault(t => t.Id == id);
        if (existing == null)
            return false;

        string trimmed = newName.Trim();
        if (string.Equals(existing.Name, trimmed, StringComparison.Ordinal))
            return true;

        existing.Name = trimmed;
        existing.UpdatedUtc = DateTimeOffset.UtcNow;
        return SaveDocumentInternal(next, notify: true);
    }

    public bool DeleteTemplate(Guid id)
    {
        WorkspaceTemplatesDocument next = Current;
        int removed = next.Templates.RemoveAll(t => t.Id == id);
        if (removed == 0)
            return false;

        return SaveDocumentInternal(next, notify: true);
    }

    public bool AddOrUpdateRule(WorkspaceRule rule)
    {
        if (rule == null)
            throw new ArgumentNullException(nameof(rule));

        WorkspaceTemplatesDocument next = Current;
        WorkspaceRule copy = rule.Clone();
        copy.NormalizeInPlace();
        int idx = next.Rules.FindIndex(r => r.Id == copy.Id);
        if (idx >= 0)
            next.Rules[idx] = copy;
        else
            next.Rules.Add(copy);

        return SaveDocumentInternal(next, notify: true);
    }

    public bool DeleteRule(Guid id)
    {
        WorkspaceTemplatesDocument next = Current;
        if (next.Rules.RemoveAll(r => r.Id == id) == 0)
            return false;

        return SaveDocumentInternal(next, notify: true);
    }

    public bool SetRuleEnabled(Guid id, bool enabled)
    {
        WorkspaceTemplatesDocument next = Current;
        WorkspaceRule? rule = next.Rules.FirstOrDefault(r => r.Id == id);
        if (rule == null)
            return false;

        rule.Enabled = enabled;
        return SaveDocumentInternal(next, notify: true);
    }

    /// <summary>
    /// Imports templates and rules from an external JSON payload.
    /// Security boundary: unconditionally resets AllowLaunch = false on every
    /// imported slot and Enabled = false on every imported rule.
    /// </summary>
    public bool ImportFromJson(string json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Import JSON is empty.";
            return false;
        }

        TemplatesReadKind kind = ParseTemplatesJson(json, out WorkspaceTemplatesDocument? imported, out int detectedVersion, out string reason);
        if (kind == TemplatesReadKind.Unsupported)
        {
            error = $"Unsupported template schema version v{detectedVersion}.";
            return false;
        }
        if ((kind != TemplatesReadKind.Valid && kind != TemplatesReadKind.PartialSalvage) || imported == null)
        {
            error = $"Invalid template JSON: {reason}";
            return false;
        }

        // Security invariant: imported/migrated/salvaged content can NEVER silently enable launch or rules.
        imported.ForceResetUnsafeAutomationFlags();

        WorkspaceTemplatesDocument next = Current;
        foreach (WorkspaceTemplate template in imported.Templates)
        {
            WorkspaceTemplate copy = template.Clone();
            copy.NormalizeInPlace();
            copy.ForceDisableLaunch();
            if (next.Templates.Any(t => t.Id == copy.Id))
                copy.Id = Guid.NewGuid();
            copy.Name = EnsureUniqueTemplateName(next.Templates, copy.Name);
            next.Templates.Add(copy);
        }

        foreach (WorkspaceRule rule in imported.Rules)
        {
            WorkspaceRule copy = rule.Clone();
            copy.NormalizeInPlace();
            copy.ResetUnsafeFlags();
            if (next.Rules.Any(r => r.Id == copy.Id))
                copy.Id = Guid.NewGuid();
            next.Rules.Add(copy);
        }

        if (!SaveDocumentInternal(next, notify: true))
        {
            error = "Failed to persist imported templates.";
            return false;
        }

        return true;
    }

    public bool Save(WorkspaceTemplatesDocument updated)
    {
        if (updated == null)
            throw new ArgumentNullException(nameof(updated));

        WorkspaceTemplatesDocument snapshot = updated.Clone();
        snapshot.NormalizeInPlace();
        return SaveDocumentInternal(snapshot, notify: true);
    }

    private bool SaveDocumentInternal(WorkspaceTemplatesDocument snapshot, bool notify)
    {
        snapshot.NormalizeInPlace();

        if (!_store.IsStorageAvailable)
        {
            _log.Log("TemplatesService.Save skipped because durable storage is unavailable.");
            return false;
        }
        if (_saveBlockedByUnsupportedVersion)
        {
            _log.Log("TemplatesService.Save refused because an unsupported or unreadable templates file is preserved on disk.");
            return false;
        }

        AtomicFilePathKind currentKind = _store.ClassifyPath(TemplatesPath, out string reason);
        if (currentKind == AtomicFilePathKind.Directory || currentKind == AtomicFilePathKind.Unreadable)
        {
            _log.Log($"TemplatesService.Save skipped because templates path is not safely writable ({reason}).");
            return false;
        }

        string json = JsonSerializer.Serialize(snapshot, TabDockJsonContext.Default.WorkspaceTemplatesDocument);
        bool saved = _store.SaveSync(
            json,
            successLogMessage: $"Saved templates to {DiagnosticEnvironmentService.RedactPath(TemplatesPath)} (schema={WorkspaceTemplatesDocument.CurrentVersion}, templates={snapshot.Templates.Count}, rules={snapshot.Rules.Count})");
        if (!saved)
            return false;

        SetCurrent(snapshot);
        if (notify)
            TemplatesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void SetCurrent(WorkspaceTemplatesDocument doc)
    {
        lock (_gate)
            _current = doc.Clone();
    }

    private TemplatesReadKind TryReadTemplatesFile(
        string path,
        out WorkspaceTemplatesDocument? document,
        out int detectedVersion,
        out string rawJson,
        out string reason)
    {
        document = null;
        detectedVersion = WorkspaceTemplatesDocument.CurrentVersion;
        rawJson = string.Empty;
        reason = string.Empty;

        try
        {
            rawJson = _store.ReadAllText(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            reason = ex.GetType().Name + ": " + ex.Message;
            return TemplatesReadKind.Unreadable;
        }

        return ParseTemplatesJson(rawJson, out document, out detectedVersion, out reason);
    }

    private static TemplatesReadKind ParseTemplatesJson(
        string json,
        out WorkspaceTemplatesDocument? document,
        out int detectedVersion,
        out string reason)
    {
        document = null;
        detectedVersion = WorkspaceTemplatesDocument.CurrentVersion;
        reason = string.Empty;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                reason = "root is not an object";
                return TemplatesReadKind.Corrupt;
            }

            bool migratedFromOlderSchema = false;
            if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(doc.RootElement, "Version", out JsonElement versionEl))
            {
                if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out int v) || v < 1)
                {
                    reason = "invalid Version field";
                    return TemplatesReadKind.Corrupt;
                }
                detectedVersion = v;
                if (v > WorkspaceTemplatesDocument.CurrentVersion)
                    return TemplatesReadKind.Unsupported;
                if (v < WorkspaceTemplatesDocument.CurrentVersion)
                    migratedFromOlderSchema = true;
            }

            try
            {
                WorkspaceTemplatesDocument? parsed = JsonSerializer.Deserialize(json, TabDockJsonContext.Default.WorkspaceTemplatesDocument);
                if (parsed != null)
                {
                    parsed.NormalizeInPlace();
                    if (migratedFromOlderSchema)
                        parsed.ForceResetUnsafeAutomationFlags();
                    document = parsed;
                    return TemplatesReadKind.Valid;
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                // Fall through to per-entry partial salvage below.
                reason = ex.Message;
            }

            // Attempt partial salvage of well-formed template/rule entries while
            // forcibly resetting AllowLaunch = false and Enabled = false.
            var salvaged = new WorkspaceTemplatesDocument();
            bool hadAnyValidEntry = false;
            bool hadAnyDroppedEntry = false;

            if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(doc.RootElement, "Templates", out JsonElement templatesEl)
                && templatesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in templatesEl.EnumerateArray())
                {
                    try
                    {
                        WorkspaceTemplate? t = item.Deserialize(TabDockJsonContext.Default.WorkspaceTemplate);
                        if (t != null)
                        {
                            t.NormalizeInPlace();
                            t.ForceDisableLaunch();
                            salvaged.Templates.Add(t);
                            hadAnyValidEntry = true;
                        }
                        else
                        {
                            hadAnyDroppedEntry = true;
                        }
                    }
                    catch (Exception)
                    {
                        hadAnyDroppedEntry = true;
                    }
                }
            }

            if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(doc.RootElement, "Rules", out JsonElement rulesEl)
                && rulesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in rulesEl.EnumerateArray())
                {
                    try
                    {
                        WorkspaceRule? r = item.Deserialize(TabDockJsonContext.Default.WorkspaceRule);
                        if (r != null)
                        {
                            r.NormalizeInPlace();
                            r.ResetUnsafeFlags();
                            salvaged.Rules.Add(r);
                            hadAnyValidEntry = true;
                        }
                        else
                        {
                            hadAnyDroppedEntry = true;
                        }
                    }
                    catch (Exception)
                    {
                        hadAnyDroppedEntry = true;
                    }
                }
            }

            if (hadAnyValidEntry && hadAnyDroppedEntry)
            {
                salvaged.NormalizeInPlace();
                salvaged.ForceResetUnsafeAutomationFlags();
                document = salvaged;
                return TemplatesReadKind.PartialSalvage;
            }

            if (string.IsNullOrEmpty(reason))
                reason = "deserialized null";
            return TemplatesReadKind.Corrupt;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            reason = ex.Message;
            return TemplatesReadKind.Corrupt;
        }
    }

    private static string EnsureUniqueTemplateName(IReadOnlyList<WorkspaceTemplate> existing, string desired)
    {
        string baseName = string.IsNullOrWhiteSpace(desired) ? "Template" : desired.Trim();
        if (!existing.Any(t => string.Equals(t.Name, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;

        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{baseName} {suffix}";
            if (!existing.Any(t => string.Equals(t.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
    }

    internal static string CanonicalizeExePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        string trimmed = path.Trim();
        if (ProductStorage.TryVerifiedIdentity(trimmed, out string verified))
            return verified;
        return trimmed;
    }
}
