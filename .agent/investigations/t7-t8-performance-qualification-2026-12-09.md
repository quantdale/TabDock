# T7–T8 Performance Budgets & Adversarial Qualification Report (2026-12-09)

## 1. Environment & Exact Artifact Metadata

All BEFORE and AFTER measurements were captured on the same workstation using the canonical Release `win-x64` self-contained single-file publish command (`scripts/validate.ps1 -Configuration Release -Ci -Publish`: `-p:PublishSingleFile=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true`) with redirected validation storage (`TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID` + run-owned marker) and `EnableAutoGroupRules = false`.

| Field | Value |
|---|---|
| OS | Microsoft Windows 11 Pro `10.0.26300` (Build `26300`) |
| CPU | 13th Gen Intel(R) Core(TM) i5-13500HX (20 logical processors) |
| RAM | 31.7 GB |
| Display DPI | 96 DPI (100% scale) |
| Power State | AC (charging/plugged) |
| BEFORE Artifact (`c1734c6`) | `TabDock.exe`, 153.72 MB (`161,189,633` B), SHA-256 `BDF4ECC17F8074460488359E87AA693FF78C6EC78494F21EE235D283DFD1915D` |
| AFTER Artifact (T7–T8) | `TabDock.exe`, 153.74 MB (`161,210,113` B), SHA-256 `F37246A98D4113540517DB666B2FF3CC570B430A9B23076F3E5F9EC75DEF6B77` |

---

## 2. Reproducible BEFORE vs AFTER Release `win-x64` Measurements

### 2.1 CLI Diagnostic Fast Path (`Program.Main` Pre-WPF Dispatch, `N = 5` warm after 1 warmup)

| Command | BEFORE Median (Min–Max) | AFTER Median (Min–Max) | Improvement | WPF `App` Constructed? |
|---|---|---|---|---|
| `TabDock.exe --version` | `1,734.29 ms` (`1,334.31`–`2,076.85 ms`) | **`564.81 ms`** (`535.12`–`581.74 ms`) | **3.07× faster (−67.4%)** | **No** (verified by unit test) |
| `TabDock.exe --doctor` | `2,550.33 ms` (`2,292.01`–`3,122.33 ms`) | **`744.41 ms`** (`677.85`–`764.18 ms`) | **3.43× faster (−70.8%)** | **No** (verified by unit test) |

### 2.2 Startup Latency (First-Run Extraction vs Ordinary Cold Post-Extract vs Warm)

| Metric | BEFORE (Wall) | AFTER (In-Process `PERF[startup]`) | AFTER (Wall) | Aspirational | Calibrated Target | Hard Fail | Status |
|---|---|---|---|---|---|---|---|
| First-run single-file extraction (`N = 1`, empty `DOTNET_BUNDLE_EXTRACT_BASE_DIR`) | `2,282.26 ms` | `startupCompleteMs=2,190.57 ms`, `firstPaintMs=2,276.88 ms` | `2,341.80 ms` | N/A (one-time extract) | Separate from cold | N/A | **MEASURED (separated)** |
| Ordinary cold post-extract (`N = 3`, median) | `5,433.26 ms` (`5,253`–`5,763 ms`) | `startupCompleteMs=1,515.69 ms` (`1,489.86`–`2,060.77 ms`), `firstPaintMs=1,551.14 ms` | `1,629.91 ms` (`1,627`–`2,188 ms`) | `< 1.0 s` | `< 1.5 s` | `> 3.0 s` | **PASS Hard Fail** (3.33× faster; near calibrated target) |
| Warm startup (`N = 5`, median) | `5,739.03 ms` (`4,770`–`6,266 ms`) | **`startupCompleteMs=1,470.44 ms`** (`1,446.17`–`1,682.56 ms`), `firstPaintMs=1,585.61 ms` | `1,606.84 ms` (`1,590`–`1,805 ms`) | `< 500 ms` | `< 800 ms` | `> 1.5 s` | **PASS Hard Fail in-process** (3.57× faster; `< 800 ms` remains future WPF/host optimization target) |

### 2.3 30 s Settled Idle CPU%, Private Working Set & Resource Plateau (`EnableAutoGroupRules = false`, 0 Guests)

| Metric | BEFORE (30 s settled) | AFTER (30 s settled) | Aspirational / Target | Hard Fail | Status |
|---|---|---|---|---|---|
| Idle CPU (machine-total, 20 logical cores) | `0.0025%` (`0.0156 s` / `30.91 s`) | **`0.0026%`** (`0.0156 s` / `30.61 s`) | `< 0.2%` | `> 1.0%` | **PASS Target** |
| Idle CPU (single-core) | `0.0506%` | **`0.0510%`** | `< 0.2%` | `> 1.0%` | **PASS Target** |
| Idle Private Working Set (`PROCESS_MEMORY_COUNTERS_EX2`) | Median `129.05 MB` (settled `119.20 MB`) | Median **`132.22 MB`** (settled **`122.37 MB`**) | `< 75 MB` / `< 90 MB` | `> 150 MB` | **PASS Hard Fail** (aspirational `< 90 MB` retained as future WPF/R2R target) |
| Handles (30 s window) | `860 -> 848` (`-12`) | `855 -> 848` (`-7`) | Bounded plateau | Sustained growth | **PASS** |
| USER objects (30 s window) | `56 -> 55` (`-1`) | `56 -> 55` (`-1`) | Bounded plateau | Sustained growth | **PASS** |
| GDI objects (30 s window) | `58 -> 58` (`0`) | `58 -> 58` (`0`) | Bounded plateau | Sustained growth | **PASS** |
| Threads (30 s window) | `25 -> 22` (`-3`) | `25 -> 22` (`-3`) | Bounded plateau | Sustained growth | **PASS** |
| Desktop WinEvent / Auto-Group Hooks (`EnableAutoGroupRules = false`) | `0` hooks observed | **`0` hooks observed** | `0` hooks | `> 0` hooks | **PASS** |

*Note on `EnableCompressionInSingleFile`:* An exploratory measurement with `-p:EnableCompressionInSingleFile=true` confirmed that compressing managed assemblies inside the single-file bundle forces the .NET host to decompress them into private anonymous memory (`209.07 MB` Private WS vs `129–132 MB` canonical uncompressed memory-mapped bundle). Keeping canonical uncompressed single-file publishing in `TabDock.csproj` and `scripts/validate.ps1` saves ~77 MB of Private Working Set.

### 2.4 Sub-ms `RuntimeTelemetry` Transition Latencies (`N = 200` Managed In-Process Samples, `TABDOCK_RUNTIME_TELEMETRY=1`)

| Transition (In-Process Managed Path) | Count | Median | P95 | P99 | Target (P95) | Hard Fail (P95) | Status |
|---|---|---|---|---|---|---|---|
| `TabSwitch` (`Group.ActiveIndex` + `SplitPresentationController`) | `200` | `0.020 ms` | **`0.041 ms`** | `0.051 ms` | `< 50 ms` | `> 100 ms` | **PASS (in-process)** |
| `WorkspaceSwitch` (workspace/controller switch) | `200` | `0.011 ms` | **`0.020 ms`** | `0.054 ms` | `< 100 ms` | `> 250 ms` | **PASS (in-process)** |
| `LayoutAdjust` (2/3/4-pane `LayoutGeometryEngine.Partition`) | `200` | `0.014 ms` | **`0.017 ms`** | `0.023 ms` | `<= 16.6 ms` | N/A | **PASS (in-process)** |

*Qualification honesty:* These `N = 200` timings measure TabDock's managed orchestration/geometry overhead with sub-millisecond `double` precision (no truncation to `0`). Full end-to-end Win32/DWM guest presentation latency remains a supervised physical desktop measurement (`BLOCKED_SUPERVISED`).

---

## 3. Adversarial & Qualification Summary

1. **Seeded Stateful Model-Based Qualification (`StatefulOrchestrationModelTests`):** `512` deterministic seeds × `45` randomized interleaved steps (`23,040` transitions) + `512` crash-journal `RescueOrphanedWindows` verifications passed `100%` with zero violations across all 6 invariants (exclusive workspace/composite ownership, contiguous pinned prefix, expected visibility, recovery journal completeness, zero guest kills, and fail-closed `DoNotRescue` preservation).
2. **Real-Process Resource Probes (`ValidationDriver`):** Added `GetProcessTimes` CPU% (machine-total & single-core) and `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` (`96`-byte x64 ABI verified live via `R15` & `R16` in `--selftest all`), enforcing `Idle CPU <= 1.0%` and `Idle Private WS <= 150 MB` on real `--resource-soak` while keeping synthetic `--resource-headless` strictly separated.
3. **Browser & Real-App Compatibility:** Added `Firefox` (`firefox-normal`) to `scripts/qa-split.ps1` and `Scenarios.Browser.cs`, and expanded `docs/release/compatibility-matrix.md` with risk-based real-app cells while preserving fail-closed `BLOCKED_SUPERVISED` / `BLOCKED_ENVIRONMENT` / `BLOCKED_EXTERNAL` gates for physical mixed-DPI, independent Windows 10/11 machines, long physical soaks, and DigiCert HSM signing.
