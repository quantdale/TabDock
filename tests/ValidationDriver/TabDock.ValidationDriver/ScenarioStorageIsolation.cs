using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace TabDock.ValidationDriver;

/// <summary>
/// Opt-in (<c>--isolated-storage</c>) product-storage isolation for real-input
/// scenarios. When enabled, every TabDock launched through
/// <see cref="GuardedProc.SpawnGuarded"/> receives the paired A02 validation
/// inputs (<c>TABDOCK_VALIDATION_STATE_ROOT</c> + <c>TABDOCK_VALIDATION_RUN_ID</c>)
/// bound to a freshly created, marker-owned directory whose read-only child
/// proof was verified against the exact candidate BEFORE the first mutating
/// launch. The production profile (<c>%APPDATA%\TabDock</c>) is then never
/// read, snapshotted, deleted, or restored by the scenario: state, journal,
/// logs, settings and templates all resolve beneath the run-owned root.
/// APPDATA/LOCALAPPDATA redirects are defense in depth only.
/// </summary>
internal static class ScenarioStorageIsolation
{
    private static readonly object Gate = new();
    private static int s_sequence;
    private static string? s_parent;
    private static string? s_root;
    private static string? s_runId;
    private static string? s_candidate;

    /// <summary>True when the run was started with <c>--isolated-storage</c>.</summary>
    public static bool Enabled { get; set; }

    /// <summary>The verified run-owned product root for the current scenario, or null.</summary>
    public static string? ActiveRoot
    {
        get { lock (Gate) return s_root; }
    }

    /// <summary>
    /// Directory the scenario's TabDock uses for state.json, logs and journals.
    /// Isolated runs resolve to the run-owned root; legacy runs keep the
    /// historical production-profile path (with snapshot/restore).
    /// </summary>
    public static string ProductDirectory
    {
        get
        {
            lock (Gate)
            {
                if (s_root != null)
                    return s_root;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TabDock");
        }
    }

    /// <summary>
    /// Creates and proves a fresh run-owned root for one scenario. Throws (and
    /// therefore refuses to start TabDock) when the child proof is missing,
    /// stale or mismatched; never falls back to the production profile.
    /// </summary>
    public static void Prepare(string scenario)
    {
        if (!Enabled)
            return;

        Release();
        string runId = TestRunProvenance.RunId;
        string candidate = Path.GetFullPath(Scenarios.TabDockExe);
        int sequence = Interlocked.Increment(ref s_sequence);
        string parent = Path.Combine(
            Path.GetTempPath(),
            "TabDock-Validation",
            "isolated",
            $"{TestRunProvenance.RunIdCompact}-{sequence:D3}");
        Directory.CreateDirectory(parent);
        string root = ValidationStorageProof.CreateRunOwnedRoot(parent, runId, candidate);
        string? refusal = ValidationStorageProof.VerifyChildProof(candidate, root, runId, candidate);
        if (refusal != null)
        {
            ValidationStorageProof.TryCleanupRunOwnedRoot(root, runId, candidate, out _);
            throw new InvalidOperationException(
                $"isolated storage preflight refused scenario '{scenario}' ({refusal}); refusing to start TabDock against an unverified root.");
        }

        Directory.CreateDirectory(Path.Combine(parent, "appdata", "Roaming"));
        Directory.CreateDirectory(Path.Combine(parent, "appdata", "Local"));
        lock (Gate)
        {
            s_parent = parent;
            s_root = root;
            s_runId = runId;
            s_candidate = candidate;
        }
        GuardedProc.Log($"  STORAGE[isolated] scenario={scenario} proof=verified root=<run-owned>/{Path.GetFileName(parent)}/validation-product; production profile untouched.");
    }

    /// <summary>
    /// Applies the paired validation inputs to a TabDock launch. No-op for
    /// other executables, when isolation is disabled, or when the caller
    /// (for example the resource soak) already supplied its own proven root.
    /// </summary>
    public static void Apply(ProcessStartInfo psi)
    {
        if (!Enabled || !IsTabDockCandidate(psi.FileName))
            return;
        if (psi.Environment.ContainsKey(ValidationStorageProof.RootEnvironmentVariable))
            return;

        string? root;
        string? runId;
        string? parent;
        lock (Gate)
        {
            root = s_root;
            runId = s_runId;
            parent = s_parent;
        }
        if (root == null || runId == null || parent == null)
            throw new InvalidOperationException("isolated storage is enabled but no verified run-owned root is prepared; refusing to launch TabDock.");
        if (psi.UseShellExecute)
            throw new InvalidOperationException("isolated storage requires UseShellExecute=false so the validation environment reaches TabDock; refusing to launch.");

        psi.Environment[ValidationStorageProof.RootEnvironmentVariable] = root;
        psi.Environment[ValidationStorageProof.RunIdEnvironmentVariable] = runId;
        psi.Environment["APPDATA"] = Path.Combine(parent, "appdata", "Roaming");
        psi.Environment["LOCALAPPDATA"] = Path.Combine(parent, "appdata", "Local");
    }

    /// <summary>
    /// Ownership-checked cleanup of the current scenario's root. A lost or
    /// ambiguous marker retains the tree for review; the scope is never
    /// broadened beyond the run-owned directory.
    /// </summary>
    public static void Release()
    {
        string? root;
        string? runId;
        string? candidate;
        string? parent;
        lock (Gate)
        {
            root = s_root;
            runId = s_runId;
            candidate = s_candidate;
            parent = s_parent;
            s_root = null;
            s_runId = null;
            s_candidate = null;
            s_parent = null;
        }
        if (root == null || runId == null || candidate == null || parent == null)
            return;

        // Retain the scenario's own product log as run evidence before the
        // ownership-checked cleanup removes the run-owned root. The log lives
        // in the isolated root, never in the production profile.
        try
        {
            string log = Path.Combine(root, "logs", "TabDock.log");
            if (File.Exists(log))
            {
                string destination = Path.Combine(
                    TestRunProvenance.ArtifactDirectory,
                    $"tabdock-{TestRunProvenance.CurrentScenario}-{Path.GetFileName(parent)}.log");
                File.Copy(log, destination, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            GuardedProc.Log($"  STORAGE[isolated] could not retain the scenario product log: {ex.GetType().Name}.");
        }

        if (!ValidationStorageProof.TryCleanupRunOwnedRoot(root, runId, candidate, out string? refusal))
        {
            GuardedProc.Log($"  STORAGE[isolated] cleanup retained run-owned root for review ({refusal}).");
            return;
        }
        try
        {
            string appdata = Path.Combine(parent, "appdata");
            if (Directory.Exists(appdata))
                Directory.Delete(appdata, recursive: true);
            if (Directory.Exists(parent) && Directory.GetFileSystemEntries(parent).Length == 0)
                Directory.Delete(parent);
        }
        catch (Exception ex)
        {
            GuardedProc.Log($"  STORAGE[isolated] scratch cleanup left residue: {ex.GetType().Name}.");
        }
    }

    private static bool IsTabDockCandidate(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(fileName),
                Path.GetFullPath(Scenarios.TabDockExe),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
