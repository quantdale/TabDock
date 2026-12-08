# Windows Compatibility Matrix (WINDOWPLACEMENT ABI)

**Status: evidence-based, NOT assumed. Windows 10 x64 is NOT YET TESTED.**

Publication uses external-evidence schema 3. Each imported Windows 10/11
record must reference a privacy-safe machine report, its qualification-bundle
hash, its primary run-manifest hash, the exact candidate hash, and a PASS
native-ABI result. A schema-2 record remains historical/diagnostic and cannot
pass the current publication gate.

This matrix records where the 44-byte `WINDOWPLACEMENT` user32 contract (see
`NativeMethods.cs`) has actually been proven against real user32, versus
where it remains an external qualification item. It exists because the
published SDK definition (`sizeof(WINDOWPLACEMENT)` = 60 bytes on x64 with
the trailing `rcDevice`) differs from the empirically accepted runtime
contract (44 bytes), and no single machine's evidence may be extrapolated to
untested Windows versions.

Evidence is produced by the fail-loud native ABI self-test:
`TabDock.exe --selftest-native-abi` runs against real user32 on whatever
machine executes it and prints a per-machine environment report (OS
family/build, accepted length, `GetWindowPlacement` length write-back,
`SetWindowPlacement(44)` result, `SetWindowPlacement(60)` result). Every
qualification run (`scripts/validate.ps1`, `scripts/release-qualify.ps1`
against the published artifact) executes this probe directly.

## Matrix

| Environment | OS build (evidence) | 44-byte contract | Get length write-back | Set(44) | Set(60) rejected | Status |
|-------------|---------------------|------------------|------------------------|---------|------------------|--------|
| Hosted CI `windows-latest` | Server SKU, current image | proven by every qualification run (`--selftest-native-abi`) | proven | proven | proven | PROVEN (per run) |
| Hosted CI `windows-2022` (build.yml `native-abi-evidence` job) | Server 2022 (build 20348 family) | proven by `--selftest-native-abi` | proven | proven | proven | PROVEN (per run) |
| Windows 11 x64 workstation | 10.0.26200 (Windows 11) | proven (native round trip, set/get, 60-rejection) | proven | proven | proven | PROVEN |
| Windows 11 x64 (other builds) | untested | not claimed | not claimed | not claimed | not claimed | EXTERNAL — required |
| Windows 10 x64 (recent build, e.g. 22H2 19045) | untested | not claimed | not claimed | not claimed | not claimed | EXTERNAL — required |
| Other Windows versions | untested | not claimed | not claimed | not claimed | not claimed | EXTERNAL — required |

## Rules

- A row is marked PROVEN only when `--selftest-native-abi` passed on that exact
  machine/build and the environment report was captured.
- The 44-byte contract is the empirically validated runtime behavior on the
  tested builds; the SDK documents 60 bytes. The discrepancy is documented in
  `NativeMethods.cs` and enforced by the self-test — it is not papered over.
- If a Windows build ever accepts `length == 60` or rejects `length == 44`,
  the self-test FAILS LOUDLY. The correct response is a compatibility wrapper
  decision based on that evidence, never a silent global structure-size
  change.
- Hosted CI evidence (Server SKU) is real user32 evidence for the ABI, but it
  is NOT a substitute for physical desktop qualification of the full product
  on Windows 10 x64 and Windows 11 x64.

## Operator procedure (exact, unfakeable)

Each entry must be produced against the **exact FINAL bytes from Stage A**
(byte-identical `TabDock.exe` whose SHA-256 equals `finalSignedSha256` /
`SHA256SUMS.txt`):

1. Download `tabdock-candidate-<sha>-<run-id>` from Stage A run
   `candidateWorkflowRunId` (the same artifact described in
   `release-manifest.json`).
2. Verify the hash (`Get-FileHash` == `finalSignedSha256` == `SHA256SUMS.txt`)
   and that `TabDock.exe --version` reports the candidate commit.
3. On the target Windows machine, run `TabDock.exe --selftest-native-abi` and
   capture the full environment report into `nativeAbiEvidence`. Do NOT
   substitute a different build or a local `dotnet run` result.

Expected evidence is authored **exactly once** as
`release-external-evidence.json` with `schemaVersion: 3` and bindings
`sourceCommitSha` / `artifactSha256` / `candidateWorkflowRunId` /
`candidateArtifactName` equal to the verified artifact, and every
`completedAt` an ISO-8601 timestamp not in the future (5-minute tolerance).
Any stale binding, future timestamp, or wrong schema version fails the
publication gate closed.

## Production qualification requirements

Before v1.1.0 production publication, the external compatibility gate must
record PASS evidence in `release-external-evidence.json`
(`windowsCompatibility`, schemaVersion 3 — see
`docs/release/publication-gates.md`) for at minimum:

1. a supported recent **Windows 10 x64** system (`windows10`: `status` PASS,
   OS build recorded in `build`, `operator`, ISO-8601 `completedAt` (not in
   the future), the `--selftest-native-abi` environment report in
   `nativeAbiEvidence`, and `evidence`);
2. **Windows 11 x64** (`windows11`: same structure; build recorded — the
   10.0.26200 workstation already proven locally may be cited);
3. the hosted Windows CI environment (proven automatically on every run:
   `validate.ps1 -Ci` executes `--selftest-native-abi` directly, and
   `build.yml` runs it independently on windows-2022).

Each external entry needs the machine's OS build and the `--selftest-native-abi`
environment report recorded with the release evidence. The Stage B publication gate fails closed when
`windowsCompatibility` is missing, malformed, `FAIL`, `BLOCKED_EXTERNAL`, or
lacks either the Windows 10 or the Windows 11 entry. Externally visible gate
statuses are exactly `PASS` / `FAIL` / `BLOCKED_EXTERNAL` /
`BLOCKED_ENVIRONMENT`. Windows 10 evidence must NOT be fabricated if no
Windows 10 environment exists — the gate stays `BLOCKED_EXTERNAL` until a real
run. Dropping Windows 10 from the supported OS is a product decision that must
be made explicitly (README, release notes, manifest/support metadata, this
matrix) — never silently to pass the gate.

## Risk-Based Real-App Compatibility Matrix

In addition to the `WINDOWPLACEMENT` OS ABI matrix above, TabDock tracks
supervised real-app guest compatibility across high-risk Windows windowing
classes. Headless unit tests and synthetic `--resource-headless` runs NEVER
satisfy these cells; every physical cell requires a supervised desktop run
against the exact release artifact and reports `BLOCKED_SUPERVISED`,
`BLOCKED_ENVIRONMENT`, or `BLOCKED_EXTERNAL` when supervision, physical
hardware, or installed target apps are absent.

| Guest Class | Representative Apps | Key Risks Qualified | Driver / Script Entrypoint | Unsupervised / Missing-Prereq Status |
|-------------|---------------------|---------------------|----------------------------|--------------------------------------|
| Chromium multi-process | Microsoft Edge, Google Chrome, Brave | Custom DWM frame, GPU swap-chain / occlusion, F11 borderless fullscreen, omnibox keyboard focus, tab-drag detach | `scripts/qa-split.ps1 -Tier browser -Browser Edge\|Chrome\|Brave` | `BLOCKED_SUPERVISED` / `SKIP_BROWSER_NOT_INSTALLED` |
| Gecko / Firefox | Mozilla Firefox | Custom non-client chrome, independent process/window lifecycle, split persistence & resize settle | `scripts/qa-split.ps1 -Tier browser -Browser Firefox` | `BLOCKED_SUPERVISED` / `SKIP_BROWSER_NOT_INSTALLED` |
| Electron / WebView | VS Code, Electron desktop apps | Frameless titlebar, DWM invisible border insets, multi-window focus/popup ownership, GPU backing store | Supervised `ValidationDriver` real-app capture & split playbook | `BLOCKED_SUPERVISED` |
| Modern Terminal / WinUI 3 | Windows Terminal | DirectComposition / XAML Islands, tab strip hit-testing, resize reflow under split panes | `ValidationDriver --guest wt` (supervised) | `BLOCKED_SUPERVISED` |
| Shell / WinUI / UWP | File Explorer (`CabinetWClass`) | Shell-owned explorer process reuse, UWP/WinUI cloaking, DWM extended frame bounds | Supervised desktop capture/release & journal-rescue playbook | `BLOCKED_SUPERVISED` |
| Classic Win32 / WPF | `TabDock.GuineaPig`, Notepad, classic Win32 tools | `WINDOWPLACEMENT` 44-byte restore, `WS_THICKFRAME` / min-track clamp, DPI scale transitions | `scripts/qa-split.ps1 -Tier controlled\|interactive\|stress` | `BLOCKED_SUPERVISED` (deterministic subset in CI) |

### External Qualification Boundaries (Never Loosened)

The following release gates remain strictly fail-closed and cannot be
satisfied by synthetic or single-machine developer runs:

1. **Physical Mixed-DPI Multi-Monitor Qualification (`BLOCKED_ENVIRONMENT` / `BLOCKED_SUPERVISED`):** Requires physical multi-monitor hardware with distinct scale factors (e.g., 100% + 150%) and supervised desktop execution.
2. **Independent Windows 10 x64 & Windows 11 x64 Machine Qualification (`BLOCKED_EXTERNAL`):** Requires executing the exact Stage A candidate artifact (`TabDock.exe --selftest-native-abi` and `run-qualification-package.ps1`) on independent physical Windows 10 and Windows 11 machines and importing schema-3 evidence via `import-qualification-report.ps1`.
3. **Long Physical Resource Soak (`BLOCKED_SUPERVISED`):** Requires supervised `--resource-soak` on a run-owned TabDock process (measuring `GetProcessTimes` CPU% and `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` with `Idle CPU <= 1.0%` and `Idle Private WS <= 150 MB` ceilings); `--resource-headless` remains labeled `SYNTHETIC` and never satisfies physical soak gates.
4. **DigiCert HSM Code Signing (`BLOCKED_EXTERNAL`):** Requires the production DigiCert HSM signing workflow in Stage A; unsigned or local builds never satisfy Stage B publication gates.
