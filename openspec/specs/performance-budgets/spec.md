# performance-budgets Specification

## Purpose

Defines calibrated, reproducible Release `win-x64` performance budgets, the
pre-WPF CLI diagnostic fast path, deferred post-paint startup initialization,
and sub-millisecond `RuntimeTelemetry` reporting.

## Requirements

### Requirement: CLI diagnostic commands SHALL execute without initializing WPF Application or loading App.xaml

A custom `Program.Main` entry point SHALL parse and execute CLI diagnostic and recovery commands (`--version`, `--doctor`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--selftest-native-abi`, `--validation-storage-probe`) before constructing WPF `Application` or parsing `App.xaml`, reducing CLI overhead and avoiding unnecessary WPF/D3D initialization.

#### Scenario: Running --version or --doctor bypasses WPF Application startup

- **WHEN** `TabDock.exe --version` or `TabDock.exe --doctor` is invoked
- **THEN** the command completes through `Program.Main` without instantiating `App` or loading WPF resource dictionaries

### Requirement: Release builds SHALL enforce reproducible baseline-backed budgets and sub-millisecond telemetry

`RuntimeTelemetry` SHALL record sub-millisecond `double` millisecond timings (median, P95, P99) for startup milestones (`FirstPaint`, `StartupComplete`), ordinary already-running tab switches, workspace switches, and interactive layout adjustments with zero hot-path allocations when disabled, and SHALL export sanitized summaries in `--doctor` and `--support-bundle`. All optimization claims SHALL be backed by comparable Release `win-x64` before/after baseline measurements recording hardware/OS/DPI, AC power state, settled warmup, workloads (idle 0-guest, idle N-guest, automation-disabled vs automation-enabled overhead, high-tab-count, multi-pane, repeated churn), and sample sizes (`N >= 30` for switch/layout P95/P99; `N >= 5` warm and `N >= 3` cold for startup; 30 s settled window for idle CPU/WS).

Budgets SHALL retain original ideal targets as aspirational optimization goals alongside calibrated single-file WPF Release targets and hard failure thresholds:
- **Idle CPU (machine-total & single-core):** Target `<0.2%`, Hard Fail `>1.0%`
- **Idle Private Working Set (`PROCESS_MEMORY_COUNTERS_EX2`):** Aspirational `<75 MB`, Calibrated Target `<90 MB`, Hard Fail `>150 MB`
- **Warm Startup (single-file):** Aspirational `<500 ms`, Calibrated Target `<800 ms`, Hard Fail `>1.5 s`
- **Cold Startup (post-extract):** Aspirational `<1.0 s`, Calibrated Target `<1.5 s`, Hard Fail `>3.0 s`
- **P95 Already-Running Tab Switch:** Target `<50 ms`, Hard Fail `>100 ms`
- **P95 Already-Running Workspace Switch:** Target `<100 ms`, Hard Fail `>250 ms`
- **Interactive Layout Adjust:** Target `<=16.6 ms` P95 (60 FPS)
- **Handle / Memory Plateau & Disabled-Automation Overhead:** Bounded plateau on handles/USER/GDI/threads/windows/Private WS; zero extra desktop WinEvent hooks and negligible CPU/memory delta when optional automation/launch features are disabled.

#### Scenario: RuntimeTelemetry preserves sub-millisecond durations and surfaces in doctor

- **WHEN** `TABDOCK_RUNTIME_TELEMETRY=1` is enabled and tab/workspace switches occur
- **THEN** `RuntimeTelemetry` records fractional-millisecond latencies without truncating sub-1ms transitions to `0` and `--doctor` / `--support-bundle` emits sanitized count/median/P95/P99 summaries

#### Scenario: Disabled automation incurs zero background hook overhead

- **WHEN** optional rules and app launching are disabled during a settled 30 s idle soak
- **THEN** zero desktop-wide `EVENT_OBJECT_CREATE`/`EVENT_OBJECT_SHOW` hooks are installed and idle CPU remains within `<0.2%` target / `<=1.0%` hard fail
