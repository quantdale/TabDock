# Design: T7–T8 — Performance Budgets & Adversarial Qualification

## 1. Startup Optimization (Addressing ~1.6 s Warm Baseline)
1. **CLI Pre-WPF Fast Path (`Program.cs`):**
   - Set `<StartupObject>TabDock.Program</StartupObject>` in `TabDock.csproj` (or replace auto-generated `App.Main` via `<ApplicationDefinition>` -> `<Page>` for `App.xaml`).
   - `Program.Main(string[] args)` checks `DiagnosticCommandLine.TryParse(args, ...)` FIRST; if it is a CLI command (`--version`, `--doctor`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--selftest-native-abi`, `--validation-storage-probe`), execute and return immediately without constructing `App` or parsing WPF XAML.
2. **Deferred Post-Paint Initialization (`App.xaml.cs`):**
   - Keep only safety-critical steps synchronous before `MainWindow.Show()`: `ProductMutationLease`, `WindowShepherdService.RescueOrphanedWindows`, and `_groups.RestoreState`.
   - Defer `CleanupStaleTempFiles`, `EnvironmentFingerprint.DescribeMonitors`, `RefreshLauncherRecoveryAttention`, and `HotkeyService.Register` to `DispatcherPriority.Background` / `ContentRendered` (with capture admission remaining gated until startup hooks/recovery finish cleanly).
3. **On-Demand Resource Dictionaries:**
   - Move `SettingsWindow`, `CapturePickerWindow`, and `QuickSwitcherPopup` specialized styles out of `App.xaml` into window-merged dictionaries so startup only parses core launcher/container tokens.
4. **In-Process Milestone Timing:**
   - Log `PERF[startup] firstPaintMs=... startupCompleteMs=...` using `Stopwatch` from `Program.Main` entry, and update `scripts/measure-startup.ps1` to parse these exact milestones rather than relying solely on 40 ms log polling.

## 2. Real Resource & Latency Instrumentation
- **`Services/RuntimeTelemetry.cs`:** Store `double` ms via `Stopwatch.GetElapsedTime(start).TotalMilliseconds` in bounded ring buffers (256 samples per metric: `TabSwitch`, `WorkspaceSwitch`, `LayoutAdjust`, `Startup`), compute median/P95/max on demand, and include sanitized summaries in `--doctor` / `--support-bundle`.
- **`ResourceNativeMethods.cs` / `ResourceSnapshotProbe.cs`:** Add `GetProcessTimes` and `PROCESS_MEMORY_COUNTERS_EX2` (`PrivateWorkingSetSize`) P/Invokes (falling back cleanly to `BLOCKED` if unavailable, never zero).

## 3. Seeded Stateful / Model-Based Qualification
- **`tests/UnitTests/StatefulOrchestrationModelTests.cs`:**
  - Deterministic PRNG (`Random(seed)`) driving an abstract `OracleState` alongside real `GroupManager`, `SplitPresentationController`, `LayoutGeometryEngine`, `GuestHideProvenance`, `WinEventRoutingPolicy`, and fake `IWindowIdentityNativeApi`/`IWindowCaptureNativeApi`/`IWindowReleaseNativeApi` Shepherd seams.
  - Checks 6 invariants after EVERY step: (1) single workspace & single composite ownership per live HWND, (2) pinned-prefix contiguity, (3) visible guest set matches presented composite or active tab, (4) every hidden guest has a valid journal record, (5) zero guest process kills, (6) crash + `RescueOrphanedWindows` restores all identity-valid non-`DoNotRescue` guests.
  - Includes a deterministic shrinker/trace printer logging `(seed, stepIndex, actionList)` on failure.

## 4. Exact-Artifact & Supervised External Gates
- Preserves all existing `scripts/release-qualify.ps1`, `export-qualification-package.ps1`, `run-qualification-package.ps1`, `import-qualification-report.ps1`, `merge-qualification-evidence.ps1`, and Stage A/B contracts unchanged; never allows synthetic PASS to satisfy physical mixed-DPI, Windows 10/11 independent-machine, long physical soak, or DigiCert HSM signing gates.
