# TabDock — Canonical Master Evolution Plan & Audit Register

**Plan Revision:** `plan-rev-2026-12-08-phase-a-r2` *(Gate A **APPROVED** `2026-12-08` for Phase B implementation of all 7 OpenSpec changes; not public release)*
**Status:** Phase B in progress — **T1 (`PR-1`, PR #17) REMOTE INTEGRATED** on `main` (`5bf8a16c5a93772a8c6c6e28382083fcbf0f5f4f`, post-merge `main` CI run `48035682950` `success`, archived as `2026-12-08-t1-foundation-ci-and-native-hardening`); **T2 (`PR-2`, PR #18) REMOTE INTEGRATED** on `main` (`0b67966b4306ee0fa03be99d462b7c5919a779ba`, archived as `2026-12-08-t2-architecture-settings-and-hotkey-foundation`); **T3 (`PR-3`, PR #19) REMOTE INTEGRATED** on `main` (`43276eb77f4019f20d8ef0d5bf3c2474174294ff`, archived as `2026-12-08-t3-advanced-tab-management`); **T5 Checkpoint 5A (`PR-5A`, PR #20) REMOTE INTEGRATED** on `main` (`8a743ecf5720541f266d62ff412cf48af752bfb3`); **T4 (`PR-4`, PR #21) REMOTE INTEGRATED** on `main` (`9f9cebd650b5be9e0b96d91cd3554a9668a2add6`, archived as `2026-12-08-t4-intelligent-workspaces-and-templates`); **Campaign T5 Checkpoints 5B & 5C (`PR-5B/C`: `t5-progressive-adaptive-layout-engine`, Tasks 2.1–3.2)** qualified locally on `feat/t5-5bc-multi-pane-and-composites` (synced & archived as `2026-12-08-t5-progressive-adaptive-layout-engine`) and entering PR-5B/C hosted CI + independent adversarial review (owner authorized substituting independent adversarial subagent review + hosted green CI for Phase B PRs while GitHub Codex code-review quota is exhausted)
**Repository:** `quantdale/TabDock` (`https://github.com/quantdale/TabDock.git`)
**Verified Baseline:** `main == origin/main == bbefa430a3e7f9f08dc64e4bdd1cdbd41b4ab91a` (clean working tree; Git freshness: **CURRENT**; latest exact-SHA hosted CI `build` run `45121634631` succeeded `2026-11-23`; zero open PRs/issues)
**Updated:** `2026-12-08`

---

## 1. Executive Summary

This is the **single canonical master roadmap** for evolving TabDock into a lightweight, premium, intelligent, local-first Windows workspace and universal window-tab manager under the eight confirmed owner decisions while preserving every protected architectural and safety foundation.

**Protected Foundations Verified Intact (Zero Weakening Permitted):**
1. `.NET 10 LTS` / C# 12 / WPF self-contained single-file `win-x64` distribution (no Electron/WinUI/Avalonia rewrite, no Native AOT).
2. `WindowShepherdService` as sole native guest presentation/mutation authority; guests remain independent top-level HWNDs (zero reparenting, zero `SetParent`, zero `AttachThreadInput`, zero parallel positioning authorities).
3. Two-tier fail-closed HWND identity (`WindowIdentityGate`, per-capture HWND token, `ReleasedCloseNonce`, `WinEventMonitor` generation + reference revalidation).
4. Durable crash-recovery journal (`hidden-windows.json` v3, write-through journal-before-hide) and DACL-verified `Global\TabDock-<SID>` mutex lease (`ProductMutationLease`).
5. Fail-closed UIPI/elevation guard (`asInvoker`, no auto-elevation).
6. Zero guest process termination on capture, release, detach, workspace deletion, layout change, restoration, or failure.
7. Local-first, offline-capable core with privacy-safe sanitized diagnostics and storage isolation (`ProductStorage`).
8. Exact-artifact provenance, `DesktopQualificationLease` supervised physical input safety, and fail-closed Stage A/B release/signing gates.

---

## 2. Repository Coverage Map, Branch Hygiene & Verified Toolchain Provenance

| Area | Scope | Inspection Depth | Notes / Exclusions |
|---|---|---|---|
| Native & Lifecycle (`NativeMethods.cs`, `App.xaml.cs`, 22 `Services/*`) | 24 files | 100% line-by-line | Verified all 8 invariants + 13 confirmed defects |
| Domain, Layout & Persistence (`Models/*`, 19 `Services/*`) | 25 files | 100% line-by-line | Verified 13 confirmed defects + 6A.2/3/4/7 gaps |
| WPF UI, ViewModels, Chrome & Motion (`App.xaml`, `Views/*`, `ViewModels/*`, `Infrastructure/*`, `Converters/*`) | 22 files | 100% line-by-line | Verified 18 confirmed UI/a11y/theme/chrome findings |
| Diagnostics, Perf, Scripts, CI & Docs | 45+ files | 100% line-by-line / structural | Verified privacy gap, CI gaps, startup root causes |
| Unit Tests (`tests/UnitTests/*`) | 110 files | Full survey + deep reads | 1,115/1,115 Release tests pass live |
| ValidationDriver & GuineaPig | Catalog, resource, topology, safety | Deep reads + live `--selftest all` | 211/211 self-tests pass live; zero `SendInput` in Phase A |
| Canonical OpenSpec Specs (`openspec/specs/*`) | 39 specs | Full inventory + canonical sync check | 39/39 pass; all 9 delta specs verified against canonical headings |
| **Exclusions** | `openspec/changes/archive/`, `.kilo/worktrees/neighborly-air`, supervised physical desktop/signing | Excluded by design | Historical archives; external worktree untouched; physical/signing unauthorized in Phase A |

### Session-Cached `.NET 10.0.404` SDK Provenance & Integrity (Owner Decision #6)
- **Path:** `D:\Documents\tryPython\_AgentArtifacts\TabDock\sessions\20261123-pi-successor\dotnet`
- **Archive & Signature Integrity:** SHA-512 verified (`sdk-install.log`: `dotnet-sdk.zip: OK`); live `Get-AuthenticodeSignature` on `dotnet.exe` is **`Valid`**, `Subject: CN=.NET, O=Microsoft Corporation, L=Redmond, S=Washington, C=US`, `Thumbprint: BB793DB742624269BB5F4515BBE9A3DF418F588D`.
- **Version & `global.json` Compatibility:** SDK `10.0.404` (commit `2ab2854867`, MSBuild `18.9.15+2ab285486`), Host `.NET 10.0.15` (commit `8e0f8ed231`), `Microsoft.WindowsDesktop.App 10.0.15`, `win-x64` — exact match for `global.json` (`10.0.404`, `rollForward: latestFeature`, `allowPrerelease: false`). Used strictly via process-local `$env:PATH`; **zero global installations or persistent environment modifications**.

### Branch & Worktree Classification
| Branch / Worktree | Commit | Relation to `main` (`bbefa43`) | Classification |
|---|---|---|---|
| `main` | `bbefa43` | `== origin/main` | Sole integration & release authority |
| `hardening/runtime-and-recovery` | `bbefa43` | 0 ahead / 0 behind | Fully integrated; safe cleanup candidate post-approval |
| `audit/repository-20261113` | `a85280f` | 0 ahead / 7 behind | Fully integrated ancestor |
| `ux/capture-keyboard-layout` | `a85280f` | 0 ahead / 7 behind | Fully integrated ancestor |
| `.kilo/worktrees/neighborly-air` | `eafe922` (detached) | 0 ahead / 20 behind | Pre-existing external-harness worktree; **leave untouched** |

---

## 3. Baseline Validation Evidence (`bbefa43`, 2026-12-08)

| Check | Exact Command | Result | Evidence / Notes |
|---|---|---|---|
| Canonical Release CI+Publish | `.\scripts\validate.ps1 -Configuration Release -Ci -Publish` | **FAIL (P0 CI Blocker `F-001`)** | Passed NuGet audit (0 vulns), 4 Release builds (0 warnings), **1,115/1,115** xUnit tests, headless resource gate (synthetic, 900 visual samples), Native ABI (`Win 11 26300`, 44-byte `WINDOWPLACEMENT`), `--version`, `--doctor`, `--pending-recovery`, redirected recovery smoke, support-bundle privacy. **Failed at `npm audit --include=dev --audit-level=low` in `tools/openspec/`.** |
| Release Tooling Suite | `pwsh -File scripts\release-tooling-tests.ps1` | **PASS** | **190/190** passed |
| Validation Storage Safety | `pwsh -File scripts\tests\ValidationStorageSafety.Tests.ps1` | **PASS** | **24/24** checks passed |
| Deterministic Driver Self-Test | `dotnet run --project tests\ValidationDriver\...\TabDock.ValidationDriver.csproj -c Release --no-restore --no-build -- --selftest all --configuration Release --rid none` | **PASS** | **211/211** passed + `virtual-topology-lab` PASS (`syntheticTopology=true`) |
| OpenSpec Strict Validation | `.\tools\openspec\node_modules\.bin\openspec.cmd validate --all --strict --no-interactive` | **PASS** | **46/46** passed (7 changes + 39 canonical specs) |
| Agent Config Drift | `pwsh -File scripts\sync-agent-configs.ps1 -Check` | **PASS** | **142** generated files, **0** differences |

### Reconciled `F-001` (`tools/openspec`) Exposure & Advisory Breakdown (Owner Decision #5)
- **Installed vulnerable dependency:** `cross-spawn@7.0.6` (`tools/openspec/package-lock.json:26,558-564`), transitive under `@fission-ai/openspec@1.8.0`.
- **Count reconciliation:** `npm audit --include=dev --json` reports `metadata.vulnerabilities = { critical: 2, total: 2 }` because npm counts **2 vulnerable package nodes** (`node_modules/cross-spawn` + `node_modules/@fission-ai/openspec`, rolled up to highest severity `critical`) across **3 distinct GitHub Security Advisories**:
  1. `GHSA-ghv9-86vm-4v8m` (**Critical**, CWE-78, `>=7.0.0 <7.1.0`): Windows batch-file command injection
  2. `GHSA-m6qr-m48x-3xhh` (**High**, CWE-88, `>=7.0.4 <7.1.0`): Windows backslash-quote argument injection
  3. `GHSA-w3gc-668g-rf8f` (**High**, CVSS 8.1, CWE-78, `>=7.0.0 <7.1.1`): Windows non-plain-path command injection
- **Exposure boundary:** Strictly **development-toolchain / CI validation exposure** (`tools/openspec/` devDependencies). **Zero exposure in the distributed `TabDock.exe` product**, which ships zero npm or third-party NuGet runtime dependencies.
- **Remediation verification gate:** Resolve via a justified repository-local OpenSpec upgrade or compatible dependency override, explicitly verifying `npm ls cross-spawn --all` and `tools/openspec/package-lock.json` confirm every resolved `cross-spawn` 7.x instance is `>= 7.1.1` (or another verified compatible patched version), `npm ci --ignore-scripts` succeeds, and `npm audit --include=dev --audit-level=low` exits 0 (preserving mandatory auditing).

---

## 4A. Complete Traceability Matrix (8 Owner Decisions, Candidate Capabilities & Findings → OpenSpec & Acceptance)

| Source / Workstream | Candidate Capability / Finding Scope | Disposition | OpenSpec Change ID | Spec / Task Anchor | Primary Acceptance Criteria |
|---|---|---|---|---|---|
| **Decision #1 / 6A.1** | CI `cross-spawn` CVE (`F-001`), CI gates (`F-029`), release docs (`F-006`, `F-028`) | **Proposed (P0/P1)** | `t1-foundation-ci-and-native-hardening` | `ci-tooling`, `release-engineering`, Tasks `1.1–1.2`, `4.1–4.2` | `npm audit` 0 vulns (`cross-spawn >= 7.1.1`), `ValidationStorageSafety` + `sync-agent-configs -Check` in CI, schema-3 templates pass `Test-ExternalEvidenceFile` |
| **Decision #1, #8 / 6A.1** | Native lifecycle, DPI cache, `DeferWindowPos`, F11 deadline, popup/modal/settle leaks (`F-002..F-004`, `F-011..F-018`, `F-023..F-024`, `F-031`, `F-035`) | **Proposed (P1/P2)** | `t1-foundation-ci-and-native-hardening` | `presentation-integrity`, Tasks `2.1–2.5` | Rapid switch FIFO provenance, zero `RecoveryPending` oscillation, System+PerMonitor `DeferWindowPos`, 750ms F11 fallback, balanced `_popupChromeDepth`, modal elevation, zero `CompositionTarget.Rendering` leak |
| **Decision #1, #8 / 6A.7** | Persistence resurrection, N+1 fsyncs, save latch, partial salvage, rebound recovery, privacy redaction (`F-005`, `F-019..F-022`, `F-025..F-027`) | **Proposed (P1/P2)** | `t1-foundation-ci-and-native-hardening` | `persistence-resilience`, `pending-recovery-visibility`, `diagnostic-privacy`, `production-diagnostics`, Tasks `3.1–3.3` | Zero `PersistedTabs` resurrection, 1 fsync `CloseGroup`, transient-save recovery, rebound abandon retires cleanly, MachineName/domain/bare-URL redacted |
| **Decision #2, #8 / 6A.7** | `AtomicJsonFileStore`, `settings.json` v1, `state.json` v3 migration, live-rebindable `HotkeyService`, `ContainerWindow` modularization (`F-010`, `F-036`) | **Proposed** | `t2-architecture-settings-and-hotkey-foundation` | `user-settings-preferences`, `persistence-resilience`, `focus-independent-tab-navigation`, Tasks `1.1–4.3` | Isolated `settings`/`templates` roles, lossless v2→v3 + `.v2.pre-upgrade.bak`, live hotkey rebind + conflict detection, `InteractionSourceContractTests` green |
| **Decision #2 / 6A.2** | Custom tab rename (`F2`), pinning + drag-zone clamp, transactional cross-workspace `TransferTab`, overflow scroll/menu, `Ctrl+K` Quick Switcher, `Ctrl+1..9`, roving focus (`F-033`, `F-037`) | **Proposed** | `t3-advanced-tab-management` | `advanced-tab-management`, `accessibility-keyboard-completeness`, Tasks `1.1–3.3` | Exclusive single-live-owner transfer with transactional rollback, pinned prefix invariant, roving `TabNavigation="Once"`, `"Pop out {Title}"` UIA |
| **Decision #2 / 6A.2** | Universal live-HWND cloning / global unrelated-app shortcut interception | **Rejected** | *(None)* | `t3/proposal.md` Non-Goals | Violates single-HWND identity & OS shortcut boundaries |
| **Decision #3 / 6A.3** | Separate `templates.json` v1, deterministic tiered `WorkspaceWindowMatcher`, fail-closed ambiguity UI, structured default-OFF `AllowLaunch`, opt-in rules & reversible startup, upgraded `MainWindow` Dashboard (`F-032`) | **Proposed** | `t4-intelligent-workspaces-and-templates` | `workspace-restoration-templates`, `startup-group-visibility`, Tasks `1.1–4.2` | Zero silent guessing on ambiguity, structured exe+args (`UseShellExecute=false`), imported/damaged templates force `AllowLaunch=false` & rules OFF, zero hooks when disabled, accurate live-vs-saved Dashboard |
| **Decision #3 / 6A.3** | Auto-launching from `state.json` or promising unsaved document/terminal/agent session recovery | **Rejected** | *(None)* | `t4/proposal.md` Non-Goals | Security risk & impossible across arbitrary third-party apps |
| **Decision #4 / 6A.4** | Shepherd N-pane (2–4) atomic deferral, `LayoutGeometryEngine`, V/H dual-pane + swap + DPI-scaled `4px` gutter & `0px` flush mode + `WM_GETMINMAXINFO` clamp (5A), 3/4-pane presets + degradation (5B), multiple persistent composites + temporary maximize (5C) | **Proposed (Gated 5A→5B→5C)** | `t5-progressive-adaptive-layout-engine` | `progressive-layout-engine`, `split-affordance`, `focus-independent-tab-navigation`, Tasks `1.1–3.2` | Exact pixel abutment, zero overlap/gap, DPI-scaled splitter & flush-mode keyboard/preset resize, strict single-live-owner invariant, gated 5A/5B/5C checkpoints |
| **Decision #4 / 6A.4** | Arbitrary N-way tiling (`>4` panes), stretched guest screenshots, global `Ctrl+Alt+Left/Right` | **Deferred / Rejected** | *(None)* | `t5/proposal.md` Non-Goals | High complexity/minimum-size failure risk; graphics-driver shortcut collision |
| **Decision #5 / 6A.5** | Adaptive System/Dark/Light + top-precedence High Contrast `ThemeService`, live reduced-motion, lockstep `NativeHwndHost` void brush, 2-row compact chrome (`<=80`/`<=72` DIPs), `SettingsWindow` (`Ctrl+,`), `EmptyStateOverlay` tracking, copy/a11y polish (`F-007..F-009`, `F-030`, `F-033`, `F-038`) | **Proposed** | `t6-native-premium-wpf-experience` | `theming-high-contrast`, `ui-ux-hardening`, Tasks `1.1–3.3` | Refero-grounded UI, multi-theme renders (`420x300` & `980x640`), `CaptionCenteringTests` green, zero `TABDOCK_TRACE_BINDINGS` errors, zero GDI brush leaks |
| **Decision #5 / 6A.5** | Vertical tab strip, acrylic/blur compositing, decorative image/asset generation, framework migration | **Deferred / Rejected** | *(None)* | `t6/proposal.md` Non-Goals | Preserves low chrome overhead, contrast, WPF performance, and protected foundation |
| **Decision #6, #7 / 6A.6, 13A** | CLI pre-WPF `Program.Main`, deferred startup, sub-ms `RuntimeTelemetry`, real-process CPU% + `PrivateWorkingSetSize` ceilings, 500+-seed `StatefulOrchestrationModelTests`, Firefox in `qa-split.ps1`, compatibility matrix (`F-034`, `F-039`) | **Proposed** | `t7-t8-performance-budgets-and-adversarial-qualification` | `performance-budgets`, `resource-lifecycle-qualification`, `validation-qualification`, Tasks `1.1–3.3` | Baseline-first Release measurements against aspirational/calibrated/hard-fail budgets, disabled-automation zero-hook proof, 500+-seed oracle pass |
| **Decision #7 / 13A** | Supervised `SendInput`, physical mixed-DPI hardware, independent Windows 10/11 machines, extended physical soaks, DigiCert HSM signing & Stage B publication | **Externally Blocked** | *(Preserved unchanged)* | `release-engineering`, `qualification-control-plane` | Remains `BLOCKED_SUPERVISED` / `BLOCKED_ENVIRONMENT` / `BLOCKED_EXTERNAL` until separately authorized; never blocks approved PR integration |

---

## 4B. Canonical OpenSpec Synchronization Verification Matrix (All 9 Amended Deltas)

Every delta spec touching an existing capability was independently verified line-by-line against `openspec/specs/<capability>/spec.md` so `openspec sync` and `openspec archive` never duplicate, weaken, contradict, or drop canonical requirements or scenarios. **Reconciled counts:** across the 9 originally audited delta files, **7 delta files carry 9 `## MODIFIED Requirements`** (`ci-tooling` [3], `diagnostic-privacy` [1], `release-engineering` [1], `t2/focus-independent-tab-navigation` [1], `startup-group-visibility` [1], `split-affordance` [1], `ui-ux-hardening` [1]) and **2 delta files remain purely `## ADDED Requirements`** (`t3/accessibility-keyboard-completeness`, `t5/focus-independent-tab-navigation`):

| # | Change & Delta Spec Path | Delta Kind | Canonical Heading Matched / Verified | Synchronization Guarantee |
|---|---|---|---|---|
| 1 | `t1/specs/ci-tooling/spec.md` | `MODIFIED` (3) + `ADDED` (1) | `Hosted OpenSpec validation SHALL use a reviewed lifecycle policy`, `OpenSpec validation uses repository-owned locked tooling`, `Every hosted OpenSpec install SHALL use the repository-owned pin` | Updates hardcoded `1.8.0` to locked patched pin (`cross-spawn >= 7.1.1`) while preserving scripts-disabled & all 6 original scenarios; adds new CI gates cleanly |
| 2 | `t1/specs/diagnostic-privacy/spec.md` | `MODIFIED` (1) | `Support-bundle text SHALL not contain personal paths or secrets` | Preserves both original scenarios verbatim; extends with MachineName/domain/bare-URL/path-context/icon redaction (zero duplication) |
| 3 | `t1/specs/release-engineering/spec.md` | `MODIFIED` (1) + `ADDED` (1) | `Windows compatibility is a production evidence gate` | Updates `v1.0.0` → authoritative `<Version>` preserving both original scenarios verbatim; adds runbook/release-notes requirement cleanly |
| 4 | `t2/specs/focus-independent-tab-navigation/spec.md` | `MODIFIED` (1) | `Global tab navigation SHALL use the reserved PageUp/PageDown shortcuts` | Preserves `Ctrl+Alt+PageUp/PageDown` defaults, `MOD_NOREPEAT`, local `Ctrl+Tab`, and all 3 original scenarios verbatim; adds configurable live rebinding & conflict detection |
| 5 | `t3/specs/accessibility-keyboard-completeness/spec.md` | `ADDED` (1) | *(Verified non-overlapping with canonical lines 10–87)* | Refines roving `TabNavigation="Once"`, `F2`, `Ctrl+K`, and target-named close buttons without weakening existing scenarios |
| 6 | `t4/specs/startup-group-visibility/spec.md` | `MODIFIED` (1) + `ADDED` (1) | `Startup does not steal foreground from the user` | Preserves no-foreground-stealing guarantee and both original scenarios verbatim; reconciles lines 37–39 for optional user-enabled startup; adds Dashboard requirement |
| 7 | `t5/specs/focus-independent-tab-navigation/spec.md` | `ADDED` (1) | *(Verified non-overlapping with T2's `MODIFIED`)* | Extends `TabNavigationPolicy.ResolveCtrlTab` to 2–4 presented panes with `backward` support while preserving 2-pane LEFT/RIGHT cycling |
| 8 | `t5/specs/split-affordance/spec.md` | `MODIFIED` (1) | `Split affordance SHALL project presented and dormant actions` | Preserves all 4 original scenarios verbatim & all `AutomationId`s; extends with member titles, swap/orientation/ratio/3–4-pane presets, and multi-composite projection |
| 9 | `t6/specs/ui-ux-hardening/spec.md` | `MODIFIED` (1) + `ADDED` (2) | `Native content marker SHALL paint the shared content-void color` | Preserves all 5 original scenarios & `TabDockContentHost` class name; generalizes static COLORREF lockstep to active-theme `TdContentVoidBrush` + dynamic `WM_ERASEBKGND`; adds 2-row chrome & SettingsWindow |

---

## 5. Prioritized Findings Register (`F-001` – `F-039`)

*(Full line-numbered findings table preserved from Phase A audit: `F-001` P0 CI `cross-spawn@7.0.6` blocker; `F-002`–`F-010` P1 UI/z-order/settle-leak/privacy/release-notes/chrome/theme/architecture; `F-011`–`F-034` P2 native lifecycle/DPI/F11/persistence/recovery/telemetry/UX; `F-035`–`F-039` P3 hygiene — every finding mapped in Section 4A above and assigned concrete unchecked tasks in `t1-*` through `t7-t8-*`.)*

---

## 6. Performance Budget & Measurement Protocol Matrix (Owner Decision #1, Section 6A.6)

**Measurement Protocol (Mandatory Baseline-First Rule):**
- **Build & Environment:** Self-contained Release `win-x64` exact artifact, AC power, recorded OS build/CPU/RAM/monitor DPI, settled warmup before sampling.
- **Workloads:** (a) Idle 0-guest settled 30 s, (b) Idle N-guest (4 captured tabs) settled 30 s, (c) Automation-disabled vs automation-enabled overhead comparison, (d) High-tab-count (12 tabs), (e) Multi-pane (2–4 panes), (f) Repeated lifecycle churn.
- **Sample Sizes & Statistics:** `N >= 50`–`100` samples (minimum `N >= 30`, increased where variance requires for defensible percentile claims) reporting **median, P95, and P99** for tab switch, workspace switch, and layout adjust; `N >= 5` warm / `N >= 3` ordinary cold runs for startup (explicitly separating **first-run single-file extraction overhead** from **ordinary cold startup**); 30 s settled window for idle CPU and Private Working Set. Reproducible baseline measurements MUST be captured before asserting optimization wins.

| Metric | Aspirational Goal (Ideal) | Calibrated Release Target | Hard Failure Threshold | Measurement Mechanism |
|---|---|---|---|---|
| **Idle CPU** (machine-total & single-core) | `<0.2%` | `<0.2%` | `>1.0%` | `GetProcessTimes` over 30 s settled window (`--resource-soak`) |
| **Idle Private Working Set** | `<75 MB` | `<90 MB` | `>150 MB` | `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` (`--resource-soak`) |
| **Warm Startup** (single-file) | `<500 ms` | `<800 ms` | `>1.5 s` | In-process `Program.Main` → `FirstPaint` & `StartupComplete` (`N>=5`) |
| **Cold Startup** (post-extract) | `<1.0 s` | `<1.5 s` | `>3.0 s` | Same, fresh process cache (`N>=3`; first-ever AV scan noted separately) |
| **P95 Already-Running Tab Switch** | `<50 ms` | `<50 ms` | `>100 ms` | Sub-ms `RuntimeTelemetry` (`N>=30`, median/P95/P99) |
| **P95 Already-Running Workspace Switch** | `<100 ms` | `<100 ms` | `>250 ms` | Sub-ms `RuntimeTelemetry` (`N>=30`, median/P95/P99) |
| **Interactive Layout Adjust** | `<=16.6 ms` (60 FPS) | `<=16.6 ms` P95 | Visible stutter / `>33 ms` P95 | `RuntimeTelemetry` per-frame `RequestRelayout` (`N>=30`) |
| **Handle / Memory Plateau** | Flat plateau | Bounded plateau | Unbounded growth / leak | `--resource-headless` (CI) + `--resource-soak` (handles, USER/GDI, threads, windows, Private WS) |
| **Disabled-Automation Overhead** | `0` extra hooks / `~0%` CPU | `0` desktop create/show hooks | Any unrequested hook or measurable idle CPU delta | WinEvent hook audit + feature-off vs feature-on idle comparison |

---

## 7. Cross-Cutting Per-Campaign Qualification & 6-Stage Lifecycle Status Vocabulary

### Cross-Cutting Campaign Rule (T1–T6, Not Deferred to T7–T8)
Every implementation campaign (`T1` through `T6`) MUST pass its own cross-cutting qualification gate before merging or advancing:
1. **Correctness & Native Safety:** Unit/regression tests proving all invariants (Shepherd sole authority, fail-closed identity, journal-before-hide, zero guest kills).
2. **Resource & Handle Stability:** `--resource-headless` plateau + relevant leak checks (GDI brushes, timers, `CompositionTarget.Rendering`, event subscriptions).
3. **Compatibility & Contract Safety:** `scripts/validate.ps1 -Configuration Release -Ci -Publish`, `ValidationDriver --selftest all`, `scripts/release-tooling-tests.ps1`, `scripts/tests/ValidationStorageSafety.Tests.ps1`, `scripts/sync-agent-configs.ps1 -Check`.
4. **Visual & Accessibility Checks (UI-touching campaigns T3, T4, T5, T6):** Off-screen WPF renders (`TABDOCK_REVIEW_RENDER_ROOT`) at minimum (`420x300`) and default (`980x640`) sizes, `FrontendDesignContractTests` / `FrontendInteractionRegressionTests`, and zero `TABDOCK_TRACE_BINDINGS` errors.

### Explicit 6-Stage Lifecycle Status Vocabulary
| Stage | Meaning | Can Unavailable External Hardware / Signing Block This Stage? |
|---|---|---|
| **IMPLEMENTED** | Code and unit tests written for the approved OpenSpec change | No |
| **LOCALLY VERIFIED** | Full local Release qualification (`validate.ps1 -Ci -Publish`, unit, tooling, storage safety, deterministic driver, off-screen renders) passes | No |
| **REMOTE INTEGRATED** | Scoped PR merged to `main` after exact-SHA freshness, green hosted `build.yml`, and mandatory GitHub `@codex review` on final head SHA | **No** (approved engineering integration proceeds cleanly) |
| **DESKTOP QUALIFIED** | Supervised real-input `ValidationDriver` runs (`DesktopQualificationLease`) + real-app compatibility cells pass | Yes (`BLOCKED_SUPERVISED` / `BLOCKED_ENVIRONMENT`) |
| **RELEASE QUALIFIED** | Exact Stage A signed candidate (`digicert-stm` HSM) + schema-3 external evidence (physical mixed-DPI, Windows 10 & 11 machines, human smoke) pass | Yes (`BLOCKED_EXTERNAL`) |
| **PUBLISHED** | Stage B `publish-release.yml` publishes the exact retained Stage A bytes under derived tag `v<Version>` | Yes (`BLOCKED_EXTERNAL` + separate owner authorization) |

---

## 8. Dependency-Ordered PR Integration Strategy & T5 Incremental Checkpoints

```mermaid
flowchart TD
    T0["T0: Audit & Gate A (plan-rev-2026-12-08-phase-a-r2)"] --> PR1["PR-1: T1 Foundation, CI & Native Hardening"]
    PR1 --> PR2["PR-2: T2 Settings, v3 Schema, Hotkeys & Modularization"]
    PR2 --> PR3["PR-3: T3 Advanced Tab Management"]
    PR2 --> PR5A["PR-5A: T5 Checkpoint 5A (Enhanced Dual-Pane & N-Pane Shepherd)"]
    PR3 --> PR4["PR-4: T4 Intelligent Workspaces, Templates & Dashboard"]
    PR5A --> PR5BC["PR-5B/C: T5 Checkpoints 5B (3/4-Pane) & 5C (Multi-Composite)"]
    PR4 --> PR6["PR-6: T6 Adaptive Theme, 2-Row Chrome & Settings UI"]
    PR5BC --> PR6
    PR6 --> PR7["PR-7: T7-T8 Performance Budgets, Telemetry & Stateful Model"]
```

- **Independently Reviewable Main-Targeting PR Train:** Instead of one monolithic PR, Phase B delivers focused, dependency-ordered PRs targeting `main` (`PR-1` through `PR-7`, with `T5` explicitly split at Checkpoint 5A so enhanced dual-pane is independently reviewed and qualified before 3/4-pane and multi-composite extensions).
- **Mandatory Per-PR Merge Gates:** On every PR, verify `origin/main` freshness, green exact-SHA hosted `build.yml`, mandatory GitHub Codex PR review (`@codex review`) on the final head SHA with all valid findings fixed, strict `openspec validate --all --strict --no-interactive`, and repository protection rules. Sync/archive each OpenSpec change ONLY when its complete approved requirements and acceptance criteria are satisfied (do **not** prematurely archive multi-PR changes such as `T5` after `PR-5A`; archive `T5` only after Checkpoints `5A`, `5B`, and `5C` are all complete and verified).
- **T5 Incremental Qualification Checkpoints:**
  - **Checkpoint 5A Gate:** Enhanced dual-pane (V/H, ratio, swap, DPI-scaled `4px` gutter & `0px` flush resizing, `WM_GETMINMAXINFO` clamping, v3 persistence) MUST pass full unit/geometry/fuzz/resource/visual gates before starting 5B.
  - **Checkpoint 5B Gate:** Bounded 3/4-pane presets (`TripleMainLeft`, `TripleMainTop`, `TripleColumns`, `QuadGrid`) + recursive min-size degradation + N-pane `Ctrl+Tab` MUST pass before starting 5C.
  - **Checkpoint 5C Gate:** Multiple disjoint persistent composites + single-live-owner invariant + temporary maximize + monitor-disconnect fallback completes T5.

---

## 9. Resolved Owner Decisions Summary (Gate A Amendment `r2`)

1. **Performance budgets:** Calibrated single-file WPF targets accepted with reproducible baseline measurements required first; original ideal targets retained as aspirational goals; full workloads/percentiles/disabled-automation overhead defined (Section 6).
2. **Layout ownership:** Exclusive single-live-owner semantics + multiple inert template associations; `TransferTab` preserves identity, prevents conflicting native ownership, and rolls back transactionally on failure (`t3`, `t5`).
3. **Splitters:** Optional DPI-scaled `4px` gutter and `0px` flush mode with accessible targets, keyboard resizing, flush-mode resizing, `WM_GETMINMAXINFO` clamping, and fail-closed degradation without guest-input interference (`t5`).
4. **Workspace restoration:** `MetadataOnly` default, fail-closed ambiguity, default-OFF `AllowLaunch` using structured executable identity + arguments (`UseShellExecute = false`), and forced reset of `AllowLaunch = false` / rule `Enabled = false` on imported, migrated, or damaged templates (`t4`).
5. **OpenSpec dependency remediation (`F-001`):** Justified repo-local upgrade or compatible override with mandatory resolved-tree verification (`cross-spawn` 7.x `>= 7.1.1`), reconciled 2-package/3-advisory accounting, dev-toolchain vs distributed-product distinction, and mandatory `npm audit` preserved (`t1`).
6. **SDK:** Session-cached `.NET 10.0.404` SDK verified via SHA-512 (`sdk-install.log`), Microsoft Authenticode (`Valid`), and `global.json` match (`10.0.404`); process-local `PATH` only, zero global installs or persistent env changes.
