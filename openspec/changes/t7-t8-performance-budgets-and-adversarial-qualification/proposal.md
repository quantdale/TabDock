## Why

Our performance and qualification audit revealed three major gaps against Confirmed Owner Decisions #6 and #7:
1. Warm startup is currently ~1.6 s R2R (`docs/TESTING.md:299-302`, failing the `<1.5 s` threshold) because CLI diagnostic commands eagerly construct WPF `Application` / parse 658-line `App.xaml`, non-critical startup work runs synchronously before `Show()`, and `measure-startup.ps1` polls logs every 40 ms.
2. `ValidationDriver --resource-soak` measures neither process CPU% nor Private Working Set (`PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize`) and enforces no absolute ceilings, while `RuntimeTelemetry` instruments only one split transition, truncates sub-ms timings to `long` ms, and is never exported.
3. No seeded stateful/model-based orchestration test exercises random interleaved group/capture/pin/transfer/multi-pane/WinEvent/crash-rescue sequences against an abstract oracle, `scripts/qa-split.ps1` omits Firefox, and real-app compatibility cells remain unformalized.

## What Changes

- **Startup Fast Path & Lazy Loading:** Add a custom `Program.Main()` entry point that dispatches CLI diagnostic commands (`--version`, `--doctor`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--selftest-native-abi`, `--validation-storage-probe`) before initializing WPF `Application` or parsing `App.xaml`; defer non-critical post-paint startup tasks (`CleanupStaleTempFiles`, `EnvironmentFingerprint`, `RefreshLauncherRecoveryAttention`, `HotkeyService.Register`) to `ContentRendered`/`Background`; split heavy container/picker/settings templates into on-demand resource dictionaries; record in-process startup milestones (`StartTime` → `FirstPaint` → `StartupComplete`).
- **Calibrated Performance Budgets & Sub-ms Telemetry:** Formalize realistic, reproducible Release performance budgets in `performance-budgets` (Idle CPU `<0.2%` / `>1.0%`; Idle Private WS `<90 MB` target / `<75 MB` stretch / `>150 MB` fail; single-file Warm startup `<800 ms` target / `>1.5 s` fail; Cold post-extract `<1.5 s` target / `>3.0 s` fail; P95 tab switch `<50 ms` / `>100 ms`; P95 workspace switch `<100 ms` / `>250 ms`; interactive layout adjust `<=16.6 ms` / 60 FPS target; handle/memory plateau). Upgrade `RuntimeTelemetry` to sub-millisecond `double` ms across tab switch, workspace switch, layout adjust, and startup phases, and surface sanitized summaries in `--doctor` / `--support-bundle`.
- **Real-Process CPU% & Private Working Set Qualification:** Add `GetProcessTimes` CPU% (normalized machine-total and single-core) and `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` + absolute ceiling assertions to `ResourceSnapshotProbe` and `--resource-soak` (preserving strict separation from synthetic `--resource-headless`).
- **Seeded Stateful Model-Based Qualification & Compatibility Matrix:** Add `tests/UnitTests/StatefulOrchestrationModelTests.cs` running seeded randomized interleaved sequences (groups, capture/release, pin/transfer, 2/3/4-pane composites, external destroy/hide/minimize/drift, topology change, crash+journal rescue) against an abstract oracle with minimal failing-trace output; add `Firefox` to `scripts/qa-split.ps1`; expand real-app compatibility matrix playbooks while honestly preserving `BLOCKED_SUPERVISED` / `BLOCKED_ENVIRONMENT` / `BLOCKED_EXTERNAL` gates for physical mixed-DPI, independent Windows 10/11 machines, long physical soaks, and DigiCert HSM signing.

## Capabilities

### New Capabilities

- `performance-budgets`: Calibrated, reproducible Release performance budgets (idle CPU, idle Private WS, warm/cold startup, P95 tab/workspace switch, 60 FPS layout adjust), CLI pre-WPF fast path, deferred post-paint initialization, and sub-ms `RuntimeTelemetry` reporting.

### Modified Capabilities

- `resource-lifecycle-qualification`: Add real-process `GetProcessTimes` CPU%, `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize`, and absolute ceiling checks to `ResourceSnapshotProbe` / `--resource-soak` while keeping synthetic vs physical evidence strictly separated.
- `validation-qualification`: Add deterministic seeded stateful/model-based orchestration qualification (`StatefulOrchestrationModelTests`), Firefox support in `scripts/qa-split.ps1`, and risk-based real-app compatibility matrix reporting without loosening physical or signing gates.

## Impact

- **Affected Code:** `Program.cs` (new custom entry point), `TabDock.csproj` (`<StartupObject>`), `App.xaml`, `App.xaml.cs`, `Services/RuntimeTelemetry.cs`, `Services/DiagnosticReportService.cs`, `Views/ContainerWindow.xaml.cs`, `tests/ValidationDriver/TabDock.ValidationDriver/ResourceNativeMethods.cs`, `ResourceSnapshotProbe.cs`, `ResourceStability.cs`, `ResourceSoakRunner.cs`, `tests/UnitTests/StatefulOrchestrationModelTests.cs` (new), `scripts/measure-startup.ps1`, `scripts/qa-split.ps1`, `docs/release/compatibility-matrix.md`.
- **Dependencies:** Depends on T1–T6 so budgets, telemetry, and stateful model tests qualify the complete evolved product.
- **Non-Goals:** No relaxation of physical mixed-DPI, Windows 10/11 independent-machine, or DigiCert HSM signing gates; no unattended `SendInput` on personal desktops.
