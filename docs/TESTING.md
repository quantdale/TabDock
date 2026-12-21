# TabDock — Testing & Validation Playbook

Canonical verification guide for TabDock. All PowerShell scripts automatically resolve the .NET 10 SDK declared in [global.json](../global.json) via `scripts/Resolve-DotNet.ps1`. If running `dotnet` directly in an interactive shell whose default `PATH` lacks .NET 10, first run `. .\scripts\Resolve-DotNet.ps1; Use-TabDockDotNet`.

---

## 1. Headless vs. Live-Desktop Safety Matrix

| Mode / Command | Sends `SendInput`? | Touches `%APPDATA%\TabDock`? | Unattended Safe? | Purpose |
| --- | --- | --- | --- | --- |
| `scripts/dev-doctor.ps1` | No | No | **Yes** | SDK & environment preflight |
| `scripts/validate.ps1 -Fast` | No | No | **Yes** | Fast local dev loop (`TabDock.sln`, `Category!=Slow`, `--selftest-native-abi`) |
| `scripts/validate.ps1` (default) | No | No | **Yes** | Builds all 5 projects, full xUnit suite, ABI + isolated recovery + privacy smokes |
| `scripts/validate.ps1 -Full` | No | No | **Yes** | Default + `--resource-headless`, `ValidationStorageSafety.Tests.ps1`, `ValidationDriver --selftest all` |
| `scripts/validate.ps1 -Ci` | No | No | **Yes** | Audited restore, full builds & tests, `--resource-headless`, `npm audit`, and OpenSpec validation (unlike `-Full`, GitHub Actions runs `ValidationStorageSafety.Tests.ps1` and `ValidationDriver --selftest all` as separate workflow steps) |
| `scripts/validate.ps1 -Publish` | No | No | **Yes** | Release `win-x64` self-contained + framework-dependent single-file publish `--version` smokes |
| `dotnet test tests/UnitTests/...` | No | No | **Yes** | Focused unit tests (`test.runsettings` sets `TreatNoTestsAsError=true`) |
| `ValidationDriver --selftest all` | No | No | **Yes** | Deterministic contract, isolation, and replay self-tests |
| `ValidationDriver --resource-headless` | No | No | **Yes** | Bounded synthetic resource-lifecycle + visual-performance measurement gate |
| `scripts/perf.ps1` | No | No | **Yes** | Non-gating micro-benchmarks (`artifacts/perf/`) |
| `scripts/qa-split.ps1 -Tier deterministic` | No | No | **Yes** | Deterministic split policy/geometry/unit verification |
| `ValidationDriver --resource-soak` | No | No (A02 isolated) | Local opt-in | Spawns real run-owned `TabDock.exe` and samples OS handles/USER/GDI/memory read-only |
| `scripts/measure-startup.ps1` | **LIVE UI** | **Yes** (refuses non-empty state/journal) | **No** | Launches real `TabDock.exe` launcher to time cold/warm startup (requires `-AllowLiveDesktop` in CI / non-interactive shells or interactive `YES`) |
| `ValidationDriver --yes <scenario\|shard\|all>` / `validate.ps1 -Scenario` | **YES (`SendInput`)** | No by default (`--isolated-storage`; `--live-appdata` opt-out) | **NO — Supervised only** | Real mouse/keyboard desktop qualification under `DesktopQualificationLease` (`validate.ps1 -Scenario` requires `-AllowLiveDesktop` in CI / non-interactive shells) |
| `scripts/qa-split.ps1 -Tier controlled\|interactive\|browser\|stress\|compare\|all` | **YES (`SendInput`)** | No by default (`--isolated-storage`) | **NO — Supervised only** | Real-input split qualification tiers (requires `-AllowLiveDesktop` in CI / non-interactive shells) |
| `TabDock.exe --recover-pending` | Native window restore | **Yes** (leased) | **NO — Supervised only** | Interactive operator recovery for legacy tokenless v1/v2 `.pending` journals |

**Standing safety rule:** Never run synthesized desktop input (`SendInput` / UIA clicks) unattended on a live desktop. Live runs require active human supervision and a valid `DesktopQualificationLease`. In CI or non-interactive (redirected stdin) shells, `scripts/validate.ps1 -Scenario`, `scripts/qa-split.ps1` (any tier other than `deterministic`, including `-Tier compare`), and `scripts/measure-startup.ps1` refuse to run unless `-AllowLiveDesktop` is explicitly passed.

---

## 2. Canonical Verification Commands

```powershell
# 0. Machine preflight (fresh shell / new machine)
pwsh -NoProfile -File scripts\dev-doctor.ps1

# 1. Fast dev loop (~seconds; builds TabDock.sln, runs Category!=Slow tests, native ABI probe)
pwsh -NoProfile -File scripts\validate.ps1 -Fast

# 2. Focused unit test run (after build; zero-match filters fail via test.runsettings)
dotnet test tests\UnitTests\TabDock.UnitTests.csproj --no-build --filter "FullyQualifiedName~ArchitectureInvariantsTests"

# 3. Default headless gate (builds all 5 projects, full xUnit suite incl. Slow, ABI & privacy smokes)
pwsh -NoProfile -File scripts\validate.ps1

# 4. Full offline CI-parity gate (adds --resource-headless, storage safety tests, ValidationDriver --selftest all)
pwsh -NoProfile -File scripts\validate.ps1 -Configuration Release -Full

# 5. CI qualification + Release publish smokes (requires network/npm for audits)
pwsh -NoProfile -File scripts\validate.ps1 -Configuration Release -Ci -Publish
```

### Key Guardrail Suites in `tests/UnitTests/`

`tests/UnitTests/TabDock.UnitTests.csproj` binds `tests/UnitTests/test.runsettings` (`RunConfiguration.TreatNoTestsAsError=true`), so mistyped `--filter` expressions fail loudly instead of silently passing with 0 tests. Slow soak/torture tests carry `[Trait("Category", "Slow")]` and are excluded by `-Fast` (`--filter 'Category!=Slow'`) while still running in default, `-Full`, and `-Ci`.

- **`ArchitectureInvariantsTests`** — enforces no `SetParent` / guest `WS_CHILD`, centralized P/Invoke in `NativeMethods.cs`, no `DPI_AWARENESS_CONTEXT_UNAWARE` thread switches, `po:Freeze="True"` on Dark/Light theme brushes, `EnableCompressionInSingleFile` never `true`, DWM attribute ordering in `WindowChromeTheme.cs`, `App.Lifecycle.cs` emergency-release/cleanup invariants, linked `<Compile Include>` resolution and `docs/CODEBASE_MAP.md` parity, documentation link integrity, and zero phantom environment-variable claims.
- **`HungGuestIsolationTests`** — verifies unresponsive guests (`IsHungAppWindowImpl`) bypass synchronous `ShowWindow`/`DeferWindowPos` onto async paths (`ShowWindowAsync` / `SWP_ASYNCWINDOWPOS`) with clean hide-provenance tracking and idempotent interactive-drag transitions.
- **`ResourceLifecycleSeamTests`** — exercises real production `PersistenceService`, `DiagnosticTrace`, and `WinEventMonitor` seams under repeated churn with zero temp-file residue.
- **`DiagnosticCommandLineTests` & `DiagnosticCommandLineParserTests`** — verifies stdout/stderr stream routing, exit codes, and lease-refusal diagnostics for pre-WPF CLI commands.
- **`FrontendDesignContractTests`, `FrontendInteractionRegressionTests`, `CaptionCenteringTests`, `ReleaseCandidateUiContractTests`** — locks design tokens, AutomationIds, `* Auto *` caption centering, airspace rules, keyboard routing, and contrast.
- **`GeometryTests`, `LayoutGeometryEngineTests`, `MonitorDpiSeamTests`, `GuestPresentationDriftPolicyTests`, `NativeInteractionReplayTests`** — exhaustive split partition matrix/fuzz, DPI probe/min-track scaling, presentation-drift policy, and native-free WinEvent/drag replay fixtures (`tests/ValidationDriver/fixtures/native-replay/*.json`).

---

## 3. CLI-Safe Diagnostics & A02 Validation-Storage Isolation

### Read-only pre-WPF diagnostics (no UI, no WinEvent hooks, no `ProductMutationLease`)

```powershell
& .\bin\Release\net10.0-windows\win-x64\TabDock.exe --version
& .\bin\Release\net10.0-windows\win-x64\TabDock.exe --doctor --output doctor.txt
& .\bin\Release\net10.0-windows\win-x64\TabDock.exe --pending-recovery
& .\bin\Release\net10.0-windows\win-x64\TabDock.exe --selftest-native-abi
& .\bin\Release\net10.0-windows\win-x64\TabDock.exe --support-bundle --output support-bundle.zip
```

- `--selftest-native-abi` verifies the live x64 44-byte `WINDOWPLACEMENT` user32 ABI contract (get/set round trip on a self-created never-shown window; Windows rejects SDK's 60-byte `rcDevice` layout with `ERROR_INVALID_PARAMETER`).
- `--doctor` exits `0` even when state is missing/malformed and never creates or mutates `%APPDATA%\TabDock`.
- `--support-bundle` (or `Ctrl+Alt+Shift+D` during a live session for an in-process logical snapshot) redacts profile paths, usernames, machine names, raw window titles, and credential patterns. `scripts/validate.ps1` verifies all required ZIP entries and redaction rules automatically.
- `--pending-recovery` is strictly read-only. Supervised `--recover-pending` acquires `ProductMutationLease`, requires selecting the entry and live candidate, and requires typing `YES`.

### A02 Validation-Storage Isolation (`Services/ProductStorage.cs`, `scripts/ValidationStorage.ps1`)

Isolated process tests never use bare `APPDATA` overrides and never mutate `%APPDATA%\TabDock`. Instead, launchers create a fresh run-owned directory with `tabdock-validation-run.marker.json` binding canonical root, run ID, and exact candidate executable path, then pass the paired environment variables:

- `TABDOCK_VALIDATION_STATE_ROOT`
- `TABDOCK_VALIDATION_RUN_ID`

Before any mutating launch, launchers run `--validation-storage-probe` and compare its machine-readable effective-root/run/candidate proof. Any missing, malformed, stale, or mismatched proof fails closed (`exit 4`) before logging, cleanup, rescue, or persistence — never falling back to `%APPDATA%\TabDock`. `ProductMutationLease` scopes its mutex name to the validation root (`Global\TabDock-<SID>-val-<hash>`) so isolated tests never block or collide with a live user instance. Cleanup re-verifies marker ownership and refuses reparse points (`scripts/tests/ValidationStorageSafety.Tests.ps1`).

---

## 4. Resource-Lifecycle Qualification: `--resource-headless` vs. `--resource-soak`

Keep these two modes strictly distinct in reporting and qualification claims:

| Aspect | `--resource-headless` (CI & `-Full` gate) | `--resource-soak` (local opt-in investigation) |
| --- | --- | --- |
| What it runs | Deterministic policy/seam profiles (`group-capture`, `split`, `layout`, `picker-icon`, `winevent`, `diagnostics`, `persistence`, `restart`) + 6-scenario visual-performance measurement runner | Same profiles + launches a fresh run-owned `TabDock.exe` in A02 isolated storage and samples real Windows process handles, USER/GDI objects, private bytes, working set, threads, and top-level window count |
| Counters | **Synthetic** (`syntheticMeasurements=true`) | **Real OS process counters** (read-only; never sends `SendInput` or mutates guest HWNDs) |
| Artifacts | `resource-stability.json`, `resource-stability.junit.xml`, `visual-performance-measurements.json/.junit.xml`, `run-manifest.json` | Same resource artifacts bound to the sampled run-owned process |
| What PASS proves | Schema, analyzer, lifecycle seam, and offline budget regression safety | Real process handle/USER/GDI/memory plateau stability over `--duration-seconds` |
| What PASS does **NOT** prove | Physical input, real OS handles/memory, mixed-DPI, or WPF motion collectability (use `MotionFeedbackLifecycleTests` for collectability) | Physical `SendInput` interaction or mixed-DPI visual correctness |

Run the headless gate directly:

```powershell
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- `
  --resource-headless --configuration Release --rid none --cycles 32 --profile all --seed 20260824 --artifact-output .\artifacts\resource-stability
```

Set `TABDOCK_RESOURCE_ARTIFACT_OUTPUT` when running `scripts/validate.ps1 -Ci` or `-Full` to retain evidence outside the temporary validation root.

---

## 5. ValidationDriver & GuineaPig Reference

Standalone harnesses (not in `TabDock.sln`):
- `tests/ValidationDriver/TabDock.ValidationDriver/` — console orchestrator (`--selftest all`, `--list`, `--plan`, `--resource-headless`, `--resource-soak`, and supervised real-input scenarios/shards).
- `tests/ValidationDriver/TabDock.GuineaPig/` — disposable WinForms guest (`--title`, `--color`, `--pulse`, `--topmost`, `--hide-on-close`, `--minimize-then-hide-on-close`, `--self-close-after`, `--click-counter-button`, `--text-box`).

### Headless inspection & self-tests (no desktop input)

```powershell
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --list
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --selftest all --configuration Release --rid none --tabdock .\bin\Release\net10.0-windows\win-x64\TabDock.exe
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --plan release --configuration Release --rid none
```

### Supervised real-input runs (exclusive desktop required)

Do not touch mouse or keyboard while running. Real-input scenarios default to `--isolated-storage` (`ScenarioStorageIsolation.cs`): the driver creates a marker-verified A02 run-owned temporary root, probes it via `--validation-storage-probe`, and propagates `TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID` to every `TabDock.exe` launch and relaunch so `%APPDATA%\TabDock` remains untouched. Pass `--live-appdata` only as an explicit opt-out when you deliberately want to run against `%APPDATA%\TabDock` (no external `TabDock.exe` may share that storage root).

```powershell
# Single scenario (defaults to --isolated-storage; pass --live-appdata only to opt out)
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --configuration Release --yes split-focus-bidirectional

# One named bounded shard (core-lifecycle, capture-group, split-core, split-render, split-focus, drag-z-order, crash-recovery, keyboard-input, dpi-multi-monitor, startup, diagnostics)
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --configuration Release --yes --shard split-focus

# All hermetic shards (each shard runs in its own guarded child with 12-spawn / 10-minute budget)
dotnet run --project tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj -c Release -- --configuration Release --yes all

# Wrapper scripts require -AllowLiveDesktop in CI or non-interactive (redirected stdin) shells:
#   scripts\validate.ps1 -Scenario <name> -AllowLiveDesktop
#   scripts\qa-split.ps1 -Tier <controlled|interactive|browser|stress|compare|all> -AllowLiveDesktop
# Split qualification orchestrator (deterministic is headless; controlled/interactive/browser/stress/compare/all are supervised)
pwsh -NoProfile -File scripts\qa-split.ps1 -Tier deterministic
```

Options of note: `--isolated-storage` (default for real-input scenarios) / `--live-appdata` (explicit opt-out; cannot be combined with `--isolated-storage` or `--resource-soak`/`--resource-headless`), `--guest <pig|wt|chrome-nogpu|chrome-gpu|chrome-normal|edge-normal|firefox-normal|codex|chatgptclassic>`, `--cycles N`, `--reruns N` (first attempt remains authoritative; pass after first-attempt failure reports `FLAKE_UNCLASSIFIED`, never best-of-N PASS), `--visual-evidence <none|failure|checkpoints|flight>`, `--visual-review-packet`, `--visual-max-bytes N` (see [.agent/workflows/visual-evidence-review.md](../.agent/workflows/visual-evidence-review.md)).

### Canonical outcome contract & exit codes

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `PASS` | `0` | Assertions passed with valid prerequisites and `DesktopQualificationLease` continuity |
| `SKIP_CAPABILITY` | `10` | Optional app/topology capability unavailable |
| `BLOCKED_CAPABILITY` | `11` | Required capability absent |
| `BLOCKED_ENVIRONMENT` | `12` | Desktop/session/foreground lease invalidated or unsafe |
| `BLOCKED_SUPERVISED` | `13` | Required operator/hardware supervision condition absent |
| `FAIL_PRODUCT` | `20` | Product assertion failed under a valid lease |
| `FAIL_HARNESS` | `21` | Driver/setup/budget/evidence infrastructure failure |
| `FLAKE_UNCLASSIFIED` | `22` | Valid first-attempt failure followed by a passing investigation rerun |

---

## 6. Performance & Startup Latency (Non-Gating)

- **In-process micro-benchmarks (headless):** `pwsh -NoProfile -File scripts\perf.ps1` runs `tests/Performance/TabDock.Performance.csproj` (`trace`, `logging`, `picker`, `persistence`) and writes JSON under `artifacts/perf/`.
- **Wall-clock startup latency (live desktop):** `pwsh -NoProfile -File scripts\measure-startup.ps1 [-Published] [-Configuration Release] [-Runs 5] [-AllowLiveDesktop]` launches `TabDock.exe` against `%APPDATA%\TabDock` and times process start → `TabDock startup complete.`. It refuses to run in CI / redirected-stdin shells without `-AllowLiveDesktop`, prompts interactively for `YES` unless `-AllowLiveDesktop` is passed, and refuses to run if TabDock is already running, `state.json`/`state.json.bak` has groups, or a recovery journal exists.

---

## 7. Manual Risk Checklist & Programmatic Repro Discipline

### Manual desktop verification categories (when changing UX, Win32, or DPI)
1. **Core interaction:** capture via `Ctrl+Alt+G` / inline panel, tab switching, drag reorder, undock (button/middle-click/drag-out/menu), native title-bar move re-glue, close from guest UI, group rename/accent, context/chrome popup stability.
2. **Guest types:** normal Win32 apps, tray-hide Electron apps (intentional hide must not resurrect on relaunch), GPU/browser windows (no black/frozen frame), elevated UIPI windows (clearly badged and refused).
3. **Crash/kill resilience:** force-kill (`taskkill /F /IM TabDock.exe`) with hidden/split tabs → verify `--watchdog` rescues hidden guests automatically and relaunch leaves valid `state.json` v3 / drained `hidden-windows.json` v3.
4. **Multi-monitor / DPI:** drag container across differently scaled monitors, maximize on larger secondary / negative-coordinate monitors, repeat Normal↔Maximized↔Minimized with active split.
5. **Tray & hotkeys:** `--tray` quiet start, closing Dashboard hides to tray, 9/9 global hotkeys and custom shortcut rebinding in Settings.

### Programmatic repro patterns (prefer over unattended `SendInput`)
- **Torn-write / persistence bugs:** reproduce against disposable temp files and unit test seams (`PersistenceService`, `AtomicJsonFileStore`) — never overwrite `%APPDATA%\TabDock`.
- **Event / state-transition mismatches:** invoke both paths directly on `GroupViewModel` / `SplitPresentationController` / `ContainerWindow` seams and diff events.
- **Timer / teardown races:** drive the state machine directly (e.g., set shutdown/closed state or invalidate `NativeHwndHost`, then invoke pending callback logic) rather than racing live wall-clock timers.

### Instrumentation verification rule
No test or scenario may assert on a log line, event, or signal absent from committed application source. Always verify any asserted log substring (e.g., `SHEPHERD[position]`, `SHEPHERD[rescue]`, `SPLIT[focus]`) directly in `Services/` or `Views/` before depending on it.
