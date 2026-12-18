using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TabDock.Models;

namespace TabDock.Services;

public sealed partial class WindowShepherdService
{
    #region Crash-recovery journal (docs/internal/deep-audit-2026-07-17.md, section 6.5)

    /// <summary>
    /// Writes the complete capture-session entry before the first dangerous
    /// guest mutation. This synchronous commit is the hard-kill safety
    /// boundary: a terminating process cannot run an exit handler later.
    /// </summary>
    private bool JournalCapture(CapturedWindow window)
    {
        bool committed = UpsertJournalEntry(window, doNotRescue: false, "JournalCapture");
        if (committed)
            _durablyJournaledCaptureTokens.Add(window.WindowIdentityToken);
        return committed;
    }

    /// <summary>
    /// Ensures rescue intent is durable before a TabDock-driven hide.
    ///
    /// Capture already commits the complete capture-session recovery entry
    /// synchronously before any presentation mutation. For that overwhelmingly
    /// common case, rewriting the identical JSON with WriteThrough + Flush(true)
    /// on every tab switch is redundant and blocks the WPF input turn. Only
    /// captures that do not currently have a known-durable rescue entry pay the
    /// synchronous journal write here.
    /// </summary>
    private bool JournalHide(CapturedWindow window)
    {
        if (_durablyJournaledCaptureTokens.Contains(window.WindowIdentityToken))
        {
            TestSequence("JournalHide.already-durable");
            return true;
        }

        bool committed = UpsertJournalEntry(window, doNotRescue: false, "JournalHide");
        if (committed)
            _durablyJournaledCaptureTokens.Add(window.WindowIdentityToken);
        return committed;
    }

    private bool JournalMarkIntentionalHide(CapturedWindow window)
    {
        bool committed = UpsertJournalEntry(window, doNotRescue: true, "JournalIntentionalHide");
        if (committed)
            _durablyJournaledCaptureTokens.Remove(window.WindowIdentityToken);
        return committed;
    }

    private bool UpsertJournalEntry(CapturedWindow window, bool doNotRescue, string operation)
    {
        try
        {
            if (_journalLoadFailed || !EnsureJournalStorage())
                return false;

            HiddenWindowJournalFile file = GetJournalCache();
            HiddenWindowEntry entry = ToJournalEntry(window);
            entry.DoNotRescue = doNotRescue;
            file.Entries.RemoveAll(e => IsSameJournalIdentity(e, entry));
            file.Entries.Add(entry);
            file.Version = HiddenWindowJournalFile.CurrentVersion;
            SaveJournal(file);
            RuntimeTelemetry.Instance.RecordJournalCommit();
            TestSequence(operation + ".committed");
            return true;
        }
        catch (Exception ex)
        {
            _log.LogException($"WindowShepherdService.{operation}", ex);
            return false;
        }
    }

    private static HiddenWindowEntry ToJournalEntry(CapturedWindow window)
    {
        NativeMethods.WINDOWPLACEMENT placement = window.OriginalPlacement;
        NativeMethods.RECT normalBounds = window.HasValidPlacement
            ? placement.rcNormalPosition
            : window.OriginalBounds;
        return new HiddenWindowEntry
        {
            Hwnd = window.Hwnd.ToInt64(),
            Pid = window.ProcessId,
            WindowThreadId = window.WindowThreadId,
            WindowIdentityToken = window.WindowIdentityToken,
            ExePath = window.ExePath,
            ClassName = window.OriginalClassName,
            ProcessStartTimeUtcTicks = window.ProcessStartTimeUtcTicks,
            OriginallyVisible = window.OriginallyVisible,
            HasOriginalPlacement = window.HasValidPlacement,
            OriginalPlacementFlags = placement.flags,
            OriginalShowCommand = unchecked((int)placement.showCmd),
            OriginalMinPositionX = placement.ptMinPosition.x,
            OriginalMinPositionY = placement.ptMinPosition.y,
            OriginalMaxPositionX = placement.ptMaxPosition.x,
            OriginalMaxPositionY = placement.ptMaxPosition.y,
            OriginalNormalLeft = normalBounds.left,
            OriginalNormalTop = normalBounds.top,
            OriginalNormalRight = normalBounds.right,
            OriginalNormalBottom = normalBounds.bottom,
            HasOriginalTransitionsState = window.HasOriginalTransitionsState,
            OriginalTransitionsDisabled = window.OriginalTransitionsDisabled,
        };
    }

    private static bool IsSameJournalIdentity(HiddenWindowEntry left, HiddenWindowEntry right)
        => left.Hwnd == right.Hwnd
            && left.Pid == right.Pid
            && left.WindowThreadId == right.WindowThreadId
            && left.ProcessStartTimeUtcTicks == right.ProcessStartTimeUtcTicks
            && left.WindowIdentityToken == right.WindowIdentityToken
            && string.Equals(left.ExePath, right.ExePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.ClassName, right.ClassName, StringComparison.Ordinal);

    /// <summary>Clears a guest's capture-session journal entry synchronously.</summary>
    private bool JournalClear(CapturedWindow window)
    {
        List<HiddenWindowEntry> removed = new List<HiddenWindowEntry>();
        try
        {
            HiddenWindowJournalFile file = GetJournalCache();
            // The journal is empty in the overwhelmingly common case (nothing is
            // hidden while a single-tab group is dragged around), and this runs
            // from a normal release path. Bail before scanning so the common
            // no-entry case does not allocate or inspect any identity fields.
            if (file.Entries.Count == 0)
                return true;

            HiddenWindowEntry expected = ToJournalEntry(window);
            for (int i = file.Entries.Count - 1; i >= 0; i--)
            {
                HiddenWindowEntry entry = file.Entries[i];
                if (IsSameJournalIdentity(entry, expected))
                {
                    removed.Add(entry);
                    file.Entries.RemoveAt(i);
                }
            }
            if (removed.Count == 0)
                return true;

            SaveJournal(file);
            _durablyJournaledCaptureTokens.Remove(window.WindowIdentityToken);
            return true;
        }
        catch (Exception ex)
        {
            // An immediate clear is part of the visibility transition. Keep
            // the in-memory entry when its durable write fails so a later
            // retry can still repair the same journal rather than silently
            // forgetting what disk still contains.
            if (removed.Count > 0 && _journalCache != null)
                _journalCache.Entries.AddRange(removed);
            _log.LogException("WindowShepherdService.JournalClear", ex);
            return false;
        }
    }

    private HiddenWindowJournalFile GetJournalCache()
    {
        // Loaded once per process lifetime, on first mutation (not eagerly at
        // construction): RescueOrphanedWindows runs before any Hide/Clear call
        // and disposes of hidden-windows.json according to outcome — deleted
        // when every entry resolves, quarantined as pending evidence when it
        // cannot — so loading here first would just re-read entries that rescue
        // already consumed. All subsequent mutations act on this in-memory copy
        // only.
        if (_journalCache == null)
        {
            _journalCache = LoadJournal();
            // Generation identity: a journal created from empty (after rescue
            // consumed the previous file, or after corruption quarantine) gets
            // a new SourceInstanceId; an existing file keeps the id it was
            // written with. PendingRecoveryService keys resolution ledgers on
            // this id so byte-identical pending evidence from a LATER journal
            // generation is never treated as already-resolved.
            if (string.IsNullOrWhiteSpace(_journalCache.SourceInstanceId))
                _journalCache.SourceInstanceId = Guid.NewGuid().ToString("D");
        }
        return _journalCache;
    }

    /// <summary>
    /// Saves the in-memory journal to disk immediately. It is retained as an
    /// explicit exit/crash-path hook even though every mutation is already
    /// synchronous, so future changes cannot accidentally reintroduce a
    /// delayed safety write without updating the lifecycle contract.
    /// </summary>
    public void FlushJournal()
    {
        try
        {
            if (_journalCache != null)
                SaveJournal(_journalCache);
        }
        catch (Exception ex)
        {
            _log.LogException("WindowShepherdService.FlushJournal", ex);
        }
    }

    private HiddenWindowJournalFile LoadJournal()
    {
        HiddenWindowJournalFile file = LoadJournal(_journalPath, _log, out _journalLoadFailed, out _);
        if (!_journalLoadFailed
            && (file.Version < HiddenWindowJournalFile.CurrentVersion
                || file.Entries.Any(entry => !HasCurrentJournalIdentity(entry))))
        {
            _journalLoadFailed = true;
            _log.Log($"SHEPHERD[journal] legacy/incomplete recovery evidence remains at '{DiagnosticEnvironmentService.RedactPath(_journalPath)}'; refusing to rewrite it.");
        }
        return file;
    }

    private static HiddenWindowJournalFile LoadJournal(
        string path,
        LoggingService log,
        out bool failed,
        out byte[]? rawBytes)
    {
        failed = false;
        rawBytes = null;
        if (!File.Exists(path))
            return new HiddenWindowJournalFile();

        string json;
        try
        {
            rawBytes = File.ReadAllBytes(path);
            json = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(rawBytes);
            if (json.Length > 0 && json[0] == '\uFEFF')
                json = json[1..];
        }
        catch (Exception ex)
        {
            failed = true;
            log.LogException("WindowShepherdService.LoadJournal read", ex);
            return new HiddenWindowJournalFile();
        }
        try
        {
            int sourceVersion = 1;
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in document.RootElement.EnumerateObject())
                    {
                        if (string.Equals(property.Name, "Version", StringComparison.OrdinalIgnoreCase)
                            && property.Value.TryGetInt32(out int parsedVersion))
                        {
                            sourceVersion = parsedVersion;
                            break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // The source-generation deserialize below produces the
                // canonical corruption/quarantine path.
            }

            HiddenWindowJournalFile file = JsonSerializer.Deserialize(json, TabDockJsonContext.Default.HiddenWindowJournalFile)
                ?? new HiddenWindowJournalFile();
            // A syntactically valid journal with a null Entries array must not
            // wedge rescue into a permanent fail-and-retry loop.
            file.Entries ??= new List<HiddenWindowEntry>();
            file.Version = sourceVersion;
            if (sourceVersion > HiddenWindowJournalFile.CurrentVersion)
            {
                failed = true;
                log.Log($"SHEPHERD[journal] unsupported future journal version {sourceVersion}; preserving '{DiagnosticEnvironmentService.RedactPath(path)}'.");
                return file;
            }
            // Version 1 entries contain only HWND/PID/executable. Version 2
            // adds the full presentation/process-start record but predates the
            // thread/token generation proof. They remain explicitly legacy;
            // startup rescue classifies them as pending manual recovery rather
            // than pretending they are equivalent to v3.
            if (sourceVersion == 1)
            {
                foreach (HiddenWindowEntry entry in file.Entries)
                {
                    // v1 recorded only entries that were hidden by TabDock;
                    // their pre-capture state was necessarily visible.
                    entry.OriginallyVisible = true;
                    entry.OriginalShowCommand = NativeMethods.SW_SHOW;
                }
            }
            return file;
        }
        catch (Exception ex)
        {
            // Malformed JSON and schema/type-shape failures are both corrupt
            // journal evidence. Quarantine them before any later capture can
            // overwrite the only recovery record.
            try
            {
                string corruptPath = GetUniqueJournalCorruptPath(path);
                File.Move(path, corruptPath);
                log.Log($"Quarantined corrupt recovery journal to {DiagnosticEnvironmentService.RedactPath(corruptPath)}");
                return new HiddenWindowJournalFile();
            }
            catch (Exception quarantineEx)
            {
                failed = true;
                log.LogException("WindowShepherdService.LoadJournal quarantine", quarantineEx);
                log.LogException("WindowShepherdService.LoadJournal JSON", ex);
                return new HiddenWindowJournalFile();
            }
        }
    }

    private static string GetUniqueJournalCorruptPath(string path)
    {
        string basePath = $"{path}.corrupt.{DateTime.Now:yyyyMMddHHmmssfff}";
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

    private static bool HasCurrentJournalIdentity(HiddenWindowEntry entry)
        => entry.WindowThreadId != 0
            && entry.WindowIdentityToken != 0
            && entry.ProcessStartTimeUtcTicks != 0
            && !string.IsNullOrWhiteSpace(entry.ExePath)
            && !string.IsNullOrWhiteSpace(entry.ClassName);

    private static string GetUniqueJournalPendingPath(string path)
    {
        string basePath = path + ".pending";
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

    private static bool PreservePendingJournal(
        string path,
        byte[]? rawBytes,
        int version,
        LoggingService log,
        string reason)
    {
        if (rawBytes == null || rawBytes.Length == 0)
            return false;

        string pendingPath = GetUniqueJournalPendingPath(path);
        try
        {
            WriteDurableBytes(pendingPath, rawBytes);
            File.Delete(path);
            log.Log($"SHEPHERD[journal-pending] preserved recovery journal schema v{version} at '{DiagnosticEnvironmentService.RedactPath(pendingPath)}'; automatic rescue skipped ({reason}). Supervised manual recovery is required before retiring this evidence.");
            return true;
        }
        catch (Exception ex)
        {
            log.LogException("WindowShepherdService.PreservePendingJournal", ex);
            try
            {
                if (File.Exists(pendingPath))
                    File.Delete(pendingPath);
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Selects which native evidence a recovery identity evaluation requires.
    /// <see cref="Strong"/> proves executable and process-start identity once
    /// at rescue transaction entry; <see cref="MutationBoundary"/> deliberately
    /// omits those expensive probes because strong identity was already proven
    /// there and the gate immediately before each native write must stay cheap.
    /// The tiers share one evaluation core so their shared evidence (HWND, PID,
    /// GUI thread, class, per-capture generation token) can never drift apart.
    /// </summary>
    [Flags]
    internal enum RecoveryEvidenceTier
    {
        None = 0,
        ExecutablePath = 1 << 0,
        ProcessStart = 1 << 1,

        /// <summary>Full strong identity required at rescue transaction entry.</summary>
        Strong = ExecutablePath | ProcessStart,

        /// <summary>Cheap post-strong-check gate immediately before a native write.</summary>
        MutationBoundary = None,
    }

    private static WindowIdentityResult EvaluateRecoveryIdentity(
        HiddenWindowEntry entry,
        IntPtr hwnd,
        IRecoveryNativeApi api,
        out string reason)
        => EvaluateRecoveryIdentityCore(entry, hwnd, api, RecoveryEvidenceTier.Strong, out reason);

    /// <summary>
    /// Single authority for both recovery identity tiers. Probe ORDER is part
    /// of the observable diagnostic behavior and is preserved exactly: HWND →
    /// PID → GUI thread → [executable] → class → [process start] → capture
    /// generation token, where bracketed probes run only when the tier selects
    /// them. Any probe exception fails closed to Unverifiable.
    /// Internal (not private) solely so deterministic tests can drive both
    /// tiers against a recording fake; production reaches it only through the
    /// two named wrappers above.
    /// </summary>
    internal static WindowIdentityResult EvaluateRecoveryIdentityCore(
        HiddenWindowEntry entry,
        IntPtr hwnd,
        IRecoveryNativeApi api,
        RecoveryEvidenceTier tier,
        out string reason)
    {
        try
        {
            if (!api.IsWindow(hwnd))
            {
                reason = "HWND no longer exists";
                return WindowIdentityResult.Mismatch;
            }

            uint currentPid = api.GetProcessId(hwnd);
            if (currentPid == 0)
            {
                reason = "live PID could not be read";
                return WindowIdentityResult.Unverifiable;
            }
            if (currentPid != entry.Pid)
            {
                reason = "PID differs";
                return WindowIdentityResult.Mismatch;
            }

            uint currentThread = api.GetWindowThreadId(hwnd);
            if (currentThread == 0)
            {
                reason = "GUI thread identity could not be read";
                return WindowIdentityResult.Unverifiable;
            }
            if (currentThread != entry.WindowThreadId)
            {
                reason = "GUI thread identity differs";
                return WindowIdentityResult.Mismatch;
            }

            if ((tier & RecoveryEvidenceTier.ExecutablePath) != 0)
            {
                string? currentExe = api.GetProcessImagePath(currentPid);
                if (string.IsNullOrWhiteSpace(currentExe))
                {
                    reason = "executable identity could not be read";
                    return WindowIdentityResult.Unverifiable;
                }
                if (!string.Equals(currentExe, entry.ExePath, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "executable identity differs";
                    return WindowIdentityResult.Mismatch;
                }
            }

            string? currentClass = api.GetClassName(hwnd);
            if (string.IsNullOrWhiteSpace(currentClass))
            {
                reason = "window class identity could not be read";
                return WindowIdentityResult.Unverifiable;
            }
            if (!string.Equals(currentClass, entry.ClassName, StringComparison.Ordinal))
            {
                reason = "window class differs";
                return WindowIdentityResult.Mismatch;
            }

            if ((tier & RecoveryEvidenceTier.ProcessStart) != 0)
            {
                long currentStart = api.GetProcessStartTimeUtcTicks(currentPid);
                if (currentStart == 0)
                {
                    reason = "process-start identity could not be read";
                    return WindowIdentityResult.Unverifiable;
                }
                if (currentStart != entry.ProcessStartTimeUtcTicks)
                {
                    reason = "process-start identity differs";
                    return WindowIdentityResult.Mismatch;
                }
            }

            if (api.GetCaptureIdentityToken(hwnd) != new IntPtr(entry.WindowIdentityToken))
            {
                reason = "HWND generation token differs";
                return WindowIdentityResult.Mismatch;
            }

            bool strong = (tier & RecoveryEvidenceTier.Strong) == RecoveryEvidenceTier.Strong;
            reason = strong ? "all recovery identity evidence matched" : "cheap recovery generation matched";
            return WindowIdentityResult.Match;
        }
        catch (Exception ex)
        {
            string source = (tier & RecoveryEvidenceTier.Strong) == RecoveryEvidenceTier.Strong
                ? "recovery identity"
                : "recovery generation";
            reason = $"{source} probe threw {ex.GetType().Name}";
            return WindowIdentityResult.Unverifiable;
        }
    }

    /// <summary>
    /// Cheap post-strong-check rescue gate. It intentionally omits executable
    /// and process-start probes because the full recovery identity was already
    /// proven at transaction entry; its purpose is to detect HWND generation
    /// change immediately before the next native write.
    /// </summary>
    private static WindowIdentityResult EvaluateRecoveryGeneration(
        HiddenWindowEntry entry,
        IntPtr hwnd,
        IRecoveryNativeApi api,
        out string reason)
        => EvaluateRecoveryIdentityCore(entry, hwnd, api, RecoveryEvidenceTier.MutationBoundary, out reason);

    private void SaveJournal(HiddenWindowJournalFile file)
    {
        if (_journalLoadFailed)
            throw new IOException("Recovery journal was unreadable or an unsupported future version; refusing to overwrite it.");
        file.Version = HiddenWindowJournalFile.CurrentVersion;
        // Every write of the journal root carries the stable per-file
        // generation id assigned when this journal instance was created.
        file.SourceInstanceId = _journalCache?.SourceInstanceId
            ?? Guid.NewGuid().ToString("D");
        SaveJournal(_journalPath, file);
    }

    private static void SaveJournal(string path, HiddenWindowJournalFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        file.Version = HiddenWindowJournalFile.CurrentVersion;
        string json = JsonSerializer.Serialize(file, TabDockJsonContext.Default.HiddenWindowJournalFile);
        string tempPath = path + ".tmp";
        WriteDurableText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    private static void WriteDurableText(string path, string contents)
    {
        WriteDurableBytes(path, Encoding.UTF8.GetBytes(contents));
    }

    private static void WriteDurableBytes(string path, byte[] bytes)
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

    /// <summary>
    /// Called once at startup, before any groups are opened. A force-killed
    /// TabDock never reaches its normal exit/emergency-release path, so a
    /// guest that was hidden (an inactive tab) at the moment of the kill has
    /// no way to reappear on its own — unlike the old Reparent backend, the
    /// guest process itself survives (it was never reparented), it's just
    /// invisible. Restore anything the journal remembers, cross-checked
    /// against the window's current owning PID and exe path so a recycled
    /// HWND value pointing at an unrelated window is never touched. This is a
    /// same-session recovery aid only (HWNDs don't survive reboots, matching
    /// the existing "layout intent only" persistence philosophy) — the
    /// identity-valid entry is cleared only after the guest is verified visible;
    /// entries that could not be shown or verified remain for a later retry.
    /// Positive stale/recycled identities are discarded because their old
    /// object is conclusively gone. Tokenless legacy entries are preserved in
    /// a `.pending` sidecar for supervised manual recovery and are never
    /// auto-mutated.
    /// </summary>
    public static void RescueOrphanedWindows(LoggingService log, string? journalPath = null)
        => RescueOrphanedWindows(log, journalPath, NativeRecoveryNativeApi.Instance);

    internal static void RescueOrphanedWindows(LoggingService log, string? journalPath, IRecoveryNativeApi api)
    {
        string path = string.IsNullOrWhiteSpace(journalPath)
            ? Path.Combine(ProductStorage.Current.EffectiveDirectory, "hidden-windows.json")
            : Path.GetFullPath(journalPath);
        try
        {
            HiddenWindowJournalFile file = LoadJournal(path, log, out bool loadFailed, out byte[]? rawBytes);
            if (loadFailed)
                return;
            if (file.Version < HiddenWindowJournalFile.CurrentVersion)
            {
                if (!PreservePendingJournal(
                        path,
                        rawBytes,
                        file.Version,
                        log,
                        "legacy tokenless HWND generation cannot be proven"))
                {
                    log.Log("SHEPHERD[journal-pending] could not quarantine legacy evidence; leaving the original journal untouched.");
                }
                return;
            }
            if (file.Entries.Any(entry => !HasCurrentJournalIdentity(entry)))
            {
                if (!PreservePendingJournal(
                        path,
                        rawBytes,
                        file.Version,
                        log,
                        "v3 entry is missing required identity evidence"))
                {
                    log.Log("SHEPHERD[journal-pending] could not quarantine incomplete v3 evidence; leaving the original journal untouched.");
                }
                return;
            }
            if (file.Entries.Count == 0)
            {
                // An empty journal file (including one with a null Entries array
                // that LoadJournal normalized) must not be left behind to be
                // re-read on every launch.
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            int rescued = 0;
            var retry = new List<HiddenWindowEntry>();
            foreach (HiddenWindowEntry entry in file.Entries)
            {
                var hwnd = new IntPtr(entry.Hwnd);
                WindowIdentityResult identity = EvaluateRecoveryIdentity(entry, hwnd, api, out string identityReason);
                if (identity == WindowIdentityResult.Mismatch)
                {
                    log.Log($"SHEPHERD[rescue] discarded conclusively stale/recycled entry 0x{hwnd.ToInt64():X}: {identityReason}.");
                    continue;
                }
                if (identity == WindowIdentityResult.Unverifiable)
                {
                    retry.Add(entry);
                    log.Log($"SHEPHERD[rescue-retry] retained 0x{hwnd.ToInt64():X}: identity unverifiable ({identityReason}).");
                    continue;
                }

                if (entry.DoNotRescue)
                {
                    RecoveryMutationOutcome outcome = RestoreJournaledIntentionalHide(hwnd, entry, log, api);
                    if (outcome == RecoveryMutationOutcome.Restored)
                    {
                        rescued++;
                        log.Log($"SHEPHERD[rescue] consumed intentional-hide marker for 0x{hwnd.ToInt64():X} without showing the guest.");
                    }
                    else if (outcome == RecoveryMutationOutcome.RecoveryPending)
                    {
                        retry.Add(entry);
                        log.Log($"SHEPHERD[rescue-retry] could not restore DWM state for intentional-hide marker 0x{hwnd.ToInt64():X}; retaining journal entry.");
                    }
                }
                else
                {
                    RecoveryMutationOutcome outcome = RestoreJournaledPresentation(hwnd, entry, log, api);
                    if (outcome == RecoveryMutationOutcome.Restored)
                    {
                        rescued++;
                        log.Log($"SHEPHERD[rescue] restored guest 0x{hwnd.ToInt64():X} (pid={entry.Pid}, exe={DiagnosticEnvironmentService.RedactPath(entry.ExePath)}) after an unclean previous shutdown.");
                    }
                    else if (outcome == RecoveryMutationOutcome.RecoveryPending)
                    {
                        retry.Add(entry);
                        log.Log($"SHEPHERD[rescue-retry] could not restore guest 0x{hwnd.ToInt64():X}; retaining journal entry.");
                    }
                }
            }

            if (retry.Count == 0)
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            else
            {
                // Keep the existing file intact if this rewrite fails; the
                // next startup can retry from the complete original journal.
                // The rewritten journal is a fresh generation, so it receives
                // a new source-instance id.
                SaveJournal(path, new HiddenWindowJournalFile
                {
                    Entries = retry,
                    SourceInstanceId = Guid.NewGuid().ToString("D"),
                });
            }
            if (rescued > 0)
                log.Log($"SHEPHERD[rescue] {rescued} previously-hidden window(s) restored.");
        }
        catch (Exception ex)
        {
            log.LogException("WindowShepherdService.RescueOrphanedWindows", ex);
        }
    }

    private static RecoveryMutationOutcome EvaluateRecoveryBoundary(
        IntPtr hwnd,
        HiddenWindowEntry entry,
        IRecoveryNativeApi api,
        LoggingService log,
        string operation)
    {
        WindowIdentityResult result = EvaluateRecoveryGeneration(entry, hwnd, api, out string reason);
        if (result != WindowIdentityResult.Match)
            log.Log($"SHEPHERD[rescue-boundary] {operation} refused for 0x{hwnd.ToInt64():X}: result={result} reason={reason}.");
        return result switch
        {
            WindowIdentityResult.Match => RecoveryMutationOutcome.Restored,
            WindowIdentityResult.Mismatch => RecoveryMutationOutcome.TargetGoneOrRecycled,
            _ => RecoveryMutationOutcome.RecoveryPending,
        };
    }

    private static RecoveryMutationOutcome RestoreJournaledIntentionalHide(
        IntPtr hwnd,
        HiddenWindowEntry entry,
        LoggingService log,
        IRecoveryNativeApi api)
    {
        RecoveryMutationOutcome boundary = EvaluateRecoveryBoundary(hwnd, entry, api, log, "intentional-hide-before-transitions");
        if (boundary != RecoveryMutationOutcome.Restored)
            return boundary;
        if (!RestoreJournaledTransitions(hwnd, entry, log, api))
            return RecoveryMutationOutcome.RecoveryPending;

        boundary = EvaluateRecoveryBoundary(hwnd, entry, api, log, "intentional-hide-before-token-removal");
        if (boundary != RecoveryMutationOutcome.Restored)
            return boundary;
        if (ClearJournaledIdentityToken(hwnd, entry, api))
            return RecoveryMutationOutcome.Restored;

        return EvaluateRecoveryBoundary(hwnd, entry, api, log, "intentional-hide-token-removal-failure")
            == RecoveryMutationOutcome.TargetGoneOrRecycled
            ? RecoveryMutationOutcome.TargetGoneOrRecycled
            : RecoveryMutationOutcome.RecoveryPending;
    }

    private static RecoveryMutationOutcome RestoreJournaledPresentation(
        IntPtr hwnd,
        HiddenWindowEntry entry,
        LoggingService log,
        IRecoveryNativeApi api)
    {
        bool placementOk = true;
        if (entry.HasOriginalPlacement)
        {
            var placement = new NativeMethods.WINDOWPLACEMENT
            {
                length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
                flags = entry.OriginalPlacementFlags,
                showCmd = unchecked((uint)entry.OriginalShowCommand),
                ptMinPosition = new NativeMethods.POINT { x = entry.OriginalMinPositionX, y = entry.OriginalMinPositionY },
                ptMaxPosition = new NativeMethods.POINT { x = entry.OriginalMaxPositionX, y = entry.OriginalMaxPositionY },
                rcNormalPosition = new NativeMethods.RECT
                {
                    left = entry.OriginalNormalLeft,
                    top = entry.OriginalNormalTop,
                    right = entry.OriginalNormalRight,
                    bottom = entry.OriginalNormalBottom,
                },
            };
            RecoveryMutationOutcome boundary = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-before-placement");
            if (boundary != RecoveryMutationOutcome.Restored)
                return boundary;
            placementOk = api.SetWindowPlacement(hwnd, ref placement);
        }
        else if (entry.OriginalNormalRight > entry.OriginalNormalLeft
            && entry.OriginalNormalBottom > entry.OriginalNormalTop)
        {
            RecoveryMutationOutcome boundary = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-before-bounds");
            if (boundary != RecoveryMutationOutcome.Restored)
                return boundary;
            placementOk = api.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                entry.OriginalNormalLeft,
                entry.OriginalNormalTop,
                entry.OriginalNormalRight - entry.OriginalNormalLeft,
                entry.OriginalNormalBottom - entry.OriginalNormalTop,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        if (!placementOk)
        {
            log.Log($"SHEPHERD[rescue] placement restore failed for 0x{hwnd.ToInt64():X}: native restore failed");
            return RecoveryMutationOutcome.RecoveryPending;
        }

        int showCommand = entry.OriginallyVisible
            ? (entry.OriginalShowCommand == 0 ? NativeMethods.SW_SHOW : entry.OriginalShowCommand)
            : NativeMethods.SW_HIDE;
        RecoveryMutationOutcome beforeShow = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-before-visibility");
        if (beforeShow != RecoveryMutationOutcome.Restored)
            return beforeShow;
        api.ShowWindow(hwnd, showCommand);
        RecoveryMutationOutcome afterShow = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-after-visibility");
        if (afterShow != RecoveryMutationOutcome.Restored)
            return afterShow;
        bool visibilityOk = api.IsWindowVisible(hwnd) == entry.OriginallyVisible;
        if (!visibilityOk)
        {
            log.Log($"SHEPHERD[rescue] visibility restore failed for 0x{hwnd.ToInt64():X}: resulting visibility did not match the journal.");
            return RecoveryMutationOutcome.RecoveryPending;
        }

        RecoveryMutationOutcome beforeTransitions = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-before-transitions");
        if (beforeTransitions != RecoveryMutationOutcome.Restored)
            return beforeTransitions;
        if (!RestoreJournaledTransitions(hwnd, entry, log, api))
            return RecoveryMutationOutcome.RecoveryPending;

        RecoveryMutationOutcome beforeToken = EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-before-token-removal");
        if (beforeToken != RecoveryMutationOutcome.Restored)
            return beforeToken;
        if (ClearJournaledIdentityToken(hwnd, entry, api))
            return RecoveryMutationOutcome.Restored;

        return EvaluateRecoveryBoundary(hwnd, entry, api, log, "presentation-token-removal-failure")
            == RecoveryMutationOutcome.TargetGoneOrRecycled
            ? RecoveryMutationOutcome.TargetGoneOrRecycled
            : RecoveryMutationOutcome.RecoveryPending;
    }

    private static bool ClearJournaledIdentityToken(
        IntPtr hwnd,
        HiddenWindowEntry entry,
        IRecoveryNativeApi api)
        => entry.WindowIdentityToken != 0
            && api.RemoveCaptureIdentityToken(hwnd, new IntPtr(entry.WindowIdentityToken));

    private static bool RestoreJournaledTransitions(IntPtr hwnd, HiddenWindowEntry entry, LoggingService log, IRecoveryNativeApi api)
    {
        int transitionValue = entry.HasOriginalTransitionsState && entry.OriginalTransitionsDisabled ? 1 : 0;
        int transitionHr = api.SetTransitionsDisabled(hwnd, transitionValue);
        if (transitionHr != 0)
        {
            log.Log($"SHEPHERD[rescue] DWM transition restore returned HRESULT 0x{transitionHr:X8} for 0x{hwnd.ToInt64():X}.");
            return false;
        }
        return true;
    }

    #endregion
}

/// <summary>
/// Native seam for crash-rescue qualification. Production uses the adapter
/// below; the deterministic self-test injects identity reuse and one-entry
/// restore failures without touching arbitrary desktop windows.
/// </summary>
internal interface IRecoveryNativeApi
{
    bool IsWindow(IntPtr hwnd);
    uint GetProcessId(IntPtr hwnd);
    uint GetWindowThreadId(IntPtr hwnd);
    string? GetProcessImagePath(uint pid);
    string? GetClassName(IntPtr hwnd);
    long GetProcessStartTimeUtcTicks(uint pid);
    IntPtr GetCaptureIdentityToken(IntPtr hwnd);
    bool RemoveCaptureIdentityToken(IntPtr hwnd, IntPtr expectedToken);
    bool SetWindowPlacement(IntPtr hwnd, ref NativeMethods.WINDOWPLACEMENT placement);
    bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    bool ShowWindow(IntPtr hwnd, int command);
    bool IsWindowVisible(IntPtr hwnd);
    int SetTransitionsDisabled(IntPtr hwnd, int value);
}

internal sealed class NativeRecoveryNativeApi : IRecoveryNativeApi
{
    public static NativeRecoveryNativeApi Instance { get; } = new();

    private NativeRecoveryNativeApi() { }

    public bool IsWindow(IntPtr hwnd) => NativeMethods.IsWindow(hwnd);

    public uint GetProcessId(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    public uint GetWindowThreadId(IntPtr hwnd)
        => NativeMethods.GetWindowThreadProcessId(hwnd, out _);

    public string? GetProcessImagePath(uint pid) => NativeMethods.GetProcessImagePath(pid);

    public string? GetClassName(IntPtr hwnd) => NativeMethods.GetClassNameString(hwnd);

    public long GetProcessStartTimeUtcTicks(uint pid)
        => NativeMethods.GetProcessStartTimeUtcTicks(pid);

    public IntPtr GetCaptureIdentityToken(IntPtr hwnd)
        => NativeMethods.GetProp(hwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName);

    public bool RemoveCaptureIdentityToken(IntPtr hwnd, IntPtr expectedToken)
    {
        if (expectedToken == IntPtr.Zero
            || GetCaptureIdentityToken(hwnd) != expectedToken)
            return false;
        return NativeMethods.RemoveProp(hwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName) == expectedToken;
    }

    public bool SetWindowPlacement(IntPtr hwnd, ref NativeMethods.WINDOWPLACEMENT placement)
        => NativeMethods.SetWindowPlacement(hwnd, ref placement);

    public bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags)
        => NativeMethods.SetWindowPos(hwnd, insertAfter, x, y, width, height, flags);

    public bool ShowWindow(IntPtr hwnd, int command) => NativeMethods.ShowWindow(hwnd, command);

    public bool IsWindowVisible(IntPtr hwnd) => NativeMethods.IsWindowVisible(hwnd);

    public int SetTransitionsDisabled(IntPtr hwnd, int value)
        => NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref value, sizeof(int));
}
