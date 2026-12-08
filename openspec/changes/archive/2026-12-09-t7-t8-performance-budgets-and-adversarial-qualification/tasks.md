# Tasks: T7–T8 — Performance Budgets & Adversarial Qualification

## 1. Startup Optimization & Sub-ms Telemetry
- [x] 1.1 Implement `Program.cs` CLI pre-WPF fast path (`DiagnosticCommandLine` before `App` construction), defer non-critical post-paint startup tasks (`CleanupStaleTempFiles`, `EnvironmentFingerprint`, `RefreshLauncherRecoveryAttention`, `HotkeyService.Register`), and split heavy secondary window templates into on-demand dictionaries; add unit/smoke tests verifying CLI commands bypass WPF startup.
- [x] 1.2 Upgrade `Services/RuntimeTelemetry.cs` to sub-millisecond `double` ms with bounded sample rings across `Startup`, `TabSwitch`, `WorkspaceSwitch`, and `LayoutAdjust`, and export sanitized median/P95 summaries in `--doctor` and `--support-bundle`; update `scripts/measure-startup.ps1` to record in-process milestone timestamps.

## 2. Real-Process CPU% & Private Working Set Probes
- [x] 2.1 Add `GetProcessTimes` CPU% (machine-total & single-core) and `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` + absolute ceiling assertions (`Idle CPU <= 1.0%`, `Idle Private WS <= 150 MB`) to `ResourceNativeMethods.cs`, `ResourceSnapshotProbe.cs`, `ResourceStability.cs`, and `ResourceSoakRunner.cs`; add unit and driver self-tests.

## 3. Seeded Stateful Model Tests & Compatibility Matrix
- [x] 3.1 Implement `tests/UnitTests/StatefulOrchestrationModelTests.cs` exercising 500+ seeded randomized interleaved orchestration sequences (groups, capture/release, pin/transfer, 2/3/4-pane layouts, WinEvents, topology changes, crash+rescue) against an abstract oracle with minimal failing-trace reporting.
- [x] 3.2 Add `Firefox` to `scripts/qa-split.ps1 -Browser` and update `docs/release/compatibility-matrix.md` with risk-based real-app cells (Chromium, VS Code/Electron, Windows Terminal, Explorer/WinUI, classic Win32/WPF) and explicit `BLOCKED_SUPERVISED` / `BLOCKED_EXTERNAL` external qualification procedures.
- [x] 3.3 Record reproducible before/after Release `win-x64` baseline measurements (hardware/OS/DPI, AC power, warmup, `N>=30` switch/layout median/P95/P99, `N>=5` warm / `N>=3` cold startup, 30 s idle CPU/Private WS, handle plateau, and disabled-automation overhead vs aspirational/calibrated/hard-fail budgets) on the exact Release artifact; run full `scripts/validate.ps1 -Configuration Release -Ci -Publish`, `scripts/release-tooling-tests.ps1`, `scripts/tests/ValidationStorageSafety.Tests.ps1`, and `ValidationDriver --selftest all` and record the final qualification matrix.
