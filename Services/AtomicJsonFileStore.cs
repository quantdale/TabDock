using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TabDock.Services;

internal enum AtomicFilePathKind
{
    Missing,
    File,
    Directory,
    Unreadable,
}

/// <summary>
/// Reusable single-writer-gated atomic JSON file store. Encapsulates durable
/// WriteThrough + Flush(true) writes, atomic backup replacement (.bak.tmp ->
/// .bak) and primary replacement (.tmp -> primary), best-effort staging temp
/// cleanup, latest-wins async coalescing, path classification, and corrupt /
/// partial-salvage quarantine. Shared by PersistenceService, SettingsService,
/// and (in T4) TemplatesService.
/// </summary>
internal sealed class AtomicJsonFileStore
{
    private readonly LoggingService _log;
    private readonly string _ownerName;
    private readonly string _filePath;
    private readonly bool _storageAvailable;
    private readonly string? _storageFailureReason;
    private readonly Func<string, FileAttributes> _getAttributes;
    private readonly Func<string, string> _readAllText;
    private readonly Func<string, byte[]> _readAllBytes;
    private readonly Action<string, byte[]> _writeDurableBytes;
    private readonly Action<string, string> _writeDurableText;
    private readonly Action<string, string> _atomicMove;

    private volatile string? _lastSavedJson;
    private readonly object _writeGate = new();
    private long _lastAttemptedGeneration = -1;
    private Task? _lastWriteTask;
    private long _lastWriteGeneration = -1;
    private readonly object _writeTaskGate = new();

    internal AtomicJsonFileStore(
        LoggingService log,
        string ownerName,
        string fileName,
        string? explicitPath = null,
        Func<string, FileAttributes>? getAttributes = null,
        Func<string, string>? readAllText = null,
        Func<string, byte[]>? readAllBytes = null,
        Action<string, byte[]>? writeDurableBytes = null,
        Action<string, string>? writeDurableText = null,
        Action<string, string>? atomicMove = null)
    {
        _log = log;
        _ownerName = ownerName;
        _getAttributes = getAttributes ?? File.GetAttributes;
        _readAllText = readAllText ?? File.ReadAllText;
        _readAllBytes = readAllBytes ?? File.ReadAllBytes;
        _writeDurableBytes = writeDurableBytes ?? WriteDurableBytes;
        _writeDurableText = writeDurableText ?? WriteDurableText;
        _atomicMove = atomicMove ?? ((sourcePath, destinationPath) => File.Move(sourcePath, destinationPath, overwrite: true));

        if (string.IsNullOrWhiteSpace(explicitPath))
        {
            string root = ProductStorage.Current.EffectiveDirectory;
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                _filePath = Path.Combine("TabDock", fileName);
                _storageAvailable = false;
                _storageFailureReason = "The product storage folder path is unavailable; refusing to persist to a process-relative location.";
                return;
            }
            _filePath = Path.Combine(root, fileName);
        }
        else
        {
            _filePath = Path.GetFullPath(explicitPath);
        }

        try
        {
            string directory = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(directory);
            _storageAvailable = true;
            _storageFailureReason = null;
        }
        catch (Exception ex)
        {
            _storageAvailable = false;
            _storageFailureReason = ex.GetType().Name + ": " + ex.Message;
            _log.LogException($"{_ownerName} storage unavailable", ex);
        }
    }

    internal string FilePath => _filePath;
    internal string BackupPath => _filePath + ".bak";
    internal bool IsStorageAvailable => _storageAvailable;
    internal string? StorageFailureReason => _storageFailureReason;

    internal Task WhenWritesSettledAsync()
    {
        lock (_writeTaskGate)
            return _lastWriteTask ?? Task.CompletedTask;
    }

    internal string ReadAllText(string path) => _readAllText(path);

    internal byte[] ReadAllBytes(string path) => _readAllBytes(path);

    internal AtomicFilePathKind ClassifyPath(string path, out string reason)
    {
        reason = string.Empty;
        try
        {
            FileAttributes attributes = _getAttributes(path);
            return (attributes & FileAttributes.Directory) != 0
                ? AtomicFilePathKind.Directory
                : AtomicFilePathKind.File;
        }
        catch (FileNotFoundException)
        {
            return AtomicFilePathKind.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return AtomicFilePathKind.Missing;
        }
        catch (UnauthorizedAccessException ex)
        {
            reason = "access-denied: " + ex.Message;
            return AtomicFilePathKind.Unreadable;
        }
        catch (IOException ex)
        {
            reason = "io-error: " + ex.Message;
            return AtomicFilePathKind.Unreadable;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name + ": " + ex.Message;
            return AtomicFilePathKind.Unreadable;
        }
    }

    internal bool SaveSync(string json, Func<bool>? beforeCommitHook = null, string? successLogMessage = null)
    {
        long generation = Interlocked.Increment(ref _lastAttemptedGeneration);
        return CommitJson(json, generation, beforeCommitHook, successLogMessage);
    }

    internal void SaveAsync(string json, Func<bool>? beforeCommitHook = null, string? successLogMessage = null)
    {
        long generation = Interlocked.Increment(ref _lastAttemptedGeneration);
        Task writeTask = Task.Run(() => CommitJson(json, generation, beforeCommitHook, successLogMessage));
        lock (_writeTaskGate)
        {
            if (generation > _lastWriteGeneration)
            {
                _lastWriteGeneration = generation;
                _lastWriteTask = writeTask;
            }
        }
    }

    private bool CommitJson(string json, long generation, Func<bool>? beforeCommitHook, string? successLogMessage)
    {
        lock (_writeGate)
        {
            if (generation != Interlocked.Read(ref _lastAttemptedGeneration))
                return false;

            if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal) && File.Exists(_filePath))
                return true;

            string backupCandidatePath = BackupPath + ".tmp";
            string tempPath = _filePath + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                if (beforeCommitHook != null && !beforeCommitHook())
                {
                    _log.Log($"{_ownerName}.Save aborted because pre-commit hook failed.");
                    return false;
                }

                if (File.Exists(_filePath))
                {
                    byte[] primaryBytes = _readAllBytes(_filePath);
                    _writeDurableBytes(backupCandidatePath, primaryBytes);
                    _atomicMove(backupCandidatePath, BackupPath);
                }

                _writeDurableText(tempPath, json);
                _atomicMove(tempPath, _filePath);
                _lastSavedJson = json;
                if (!string.IsNullOrEmpty(successLogMessage))
                    _log.Log(successLogMessage);
                return true;
            }
            catch (Exception ex)
            {
                TryDeleteTempFile(backupCandidatePath);
                TryDeleteTempFile(tempPath);
                _log.LogException($"{_ownerName}.Save", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Creates a one-shot durable backup copy (e.g. state.v2.pre-upgrade.bak)
    /// without overwriting if the destination already exists.
    /// </summary>
    internal bool TryCreateOneShotBackupCopy(string destinationPath)
    {
        try
        {
            if (File.Exists(destinationPath) || !File.Exists(_filePath))
                return true;

            byte[] bytes = _readAllBytes(_filePath);
            string tempPath = destinationPath + ".tmp";
            try
            {
                _writeDurableBytes(tempPath, bytes);
                _atomicMove(tempPath, destinationPath);
                _log.Log($"Created one-shot pre-upgrade backup at {DiagnosticEnvironmentService.RedactPath(destinationPath)}");
                return true;
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }
        catch (Exception ex)
        {
            _log.LogException($"{_ownerName}.PreUpgradeBackup", ex);
            return false;
        }
    }

    internal bool QuarantineCorruptFile()
    {
        try
        {
            if (!File.Exists(_filePath))
                return true;

            string corruptPath = GetUniqueTaggedPath(_filePath, "corrupt");
            File.Move(_filePath, corruptPath);
            _log.Log($"Quarantined corrupt {_ownerName} file to {DiagnosticEnvironmentService.RedactPath(corruptPath)}");
            return true;
        }
        catch (Exception ex)
        {
            _log.LogException($"{_ownerName}.Load quarantine", ex);
            return false;
        }
    }

    internal void QuarantinePartialSalvageSource(string sourcePath, string rawJson)
    {
        try
        {
            string salvagePath = GetUniqueTaggedPath(sourcePath, "salvaged");
            if (File.Exists(sourcePath))
                File.Copy(sourcePath, salvagePath, overwrite: false);
            else
                WriteDurableText(salvagePath, rawJson);
            _log.Log($"Quarantined partial-salvage {_ownerName} source to {DiagnosticEnvironmentService.RedactPath(salvagePath)}");
        }
        catch (Exception ex)
        {
            _log.LogException($"{_ownerName}.Load partial-salvage quarantine", ex);
        }
    }

    internal static string GetUniqueTaggedPath(string sourcePath, string tag)
    {
        string basePath = $"{sourcePath}.{tag}.{DateTime.Now:yyyyMMddHHmmssfff}";
        if (!File.Exists(basePath))
            return basePath;
        for (int i = 1; i < 1000; i++)
        {
            string candidate = $"{basePath}.{i:D3}";
            if (!File.Exists(candidate))
                return candidate;
        }
        return $"{basePath}.{Guid.NewGuid():N}";
    }

    internal static void WriteDurableText(string path, string contents)
        => WriteDurableBytes(path, Encoding.UTF8.GetBytes(contents));

    internal static void WriteDurableBytes(string path, byte[] bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            options: FileOptions.WriteThrough);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    internal static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of abandoned staging files.
        }
    }
}
