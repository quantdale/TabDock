# TabDock — Detailed Developer & Agent Reference

Progressively-loaded conventions and guardrails for maintainers and coding agents. For the compact entrypoint read [AGENTS.md](../../AGENTS.md); for single-read file, linked-compile, script, and unit-test lookup read [CODEBASE_MAP.md](../CODEBASE_MAP.md).

---

## 1. Core Architectural Constraints

- **Shepherd model (never reparent):** Captured windows stay independent top-level windows positioned and z-ordered over `NativeHwndHost`. Never call `SetParent` or apply `WS_CHILD` to external guests (enforced by `ArchitectureInvariantsTests`).
- **No nested groups:** `GroupManager.IsOwnWindow` tracks the current PID and registered container + `NativeHwndHost` HWNDs; `WindowShepherdService.Capture` refuses own-process windows.
- **Standard-user app (`asInvoker`):** Target process integrity is checked fail-closed; elevated Administrator windows are badged non-capturable unless TabDock itself runs elevated.
- **HWNDs never persist across reboots:** `state.json` (schema v3, `PersistedState.CurrentVersion = 3`) stores group/layout/tab metadata only; live window handles are never persisted.
- **Never Lose a Window:** Every normal exit, dispatcher crash, `SessionEnding`, and force-kill (`--watchdog` companion + startup `--rescue` draining `hidden-windows.json` v3) restores identity-verified hidden guests.

---

## 2. Technology Stack & Project Conventions

| Layer | Details |
| --- | --- |
| Language / Runtime | C# 12, .NET 10 (`net10.0-windows`), WPF, `Directory.Build.props` (`Nullable=enable`, `AnalysisLevel=latest-default`) |
| Native interop | Centralized in `NativeMethods.cs` (`user32`, `kernel32`, `advapi32`, `shell32`, `gdi32`, `dwmapi`); zero third-party product NuGet dependencies |
| Serialization | `System.Text.Json` with source-generated `TabDockJsonContext` |
| Persistence & settings | `state.json` v3 (with one-shot `PreUpgradeV2BackupPath` on v2→v3 upgrade), `settings.json`, `templates.json`, `hidden-windows.json` v3 under `%APPDATA%\TabDock\` |
| Global hotkeys | 9 customizable hotkeys (`MOD_NOREPEAT`) managed by `HotkeyService` + `SettingsService` |
| Local deployment | `scripts/install-local.ps1` publishes a slim framework-dependent ReadyToRun single-file Release executable to `%LOCALAPPDATA%\TabDock\app\TabDock.exe` with Start Menu shortcut (`-SelfContained` optional; **never** enable `EnableCompressionInSingleFile=true`) |

### Code Style Rules

- **Explicit `using` directives:** `ImplicitUsings` is `disable` in `TabDock.csproj`, `TabDock.ValidationDriver.csproj`, `TabDock.GuineaPig.csproj`, and `TabDock.Performance.csproj` (`enable` only in `TabDock.UnitTests.csproj`).
- **Nullable reference types enabled** across all 5 projects via `Directory.Build.props`.
- **File-scoped namespaces** everywhere (`namespace TabDock.Services;`).
- **Standard .NET naming:** PascalCase types/members, camelCase locals/parameters, `_camelCase` private fields.
- **P/Invoke centralization:** Add all new native declarations, structs, and constants to `NativeMethods.cs` only (enforced by `ArchitectureInvariantsTests`).
- **Offline vs. CI NuGet audit:** `TabDock.csproj` defaults `<NuGetAudit>false</NuGetAudit>` for offline dev reliability; `scripts/validate.ps1 -Ci` and `.github/workflows/build.yml` override with `NuGetAudit=true`, `NuGetAuditMode=all`, and vulnerability warnings as errors.
- **Commit messages:** One-line short imperative summary; no bare URLs and no `WIP`/`progress` placeholders.

---

## 3. Linked-Compile Blast Radius

Do not treat `NativeMethods.cs` as the only shared file:

- `tests/ValidationDriver/TabDock.ValidationDriver/TabDock.ValidationDriver.csproj` compiles linked production/test files directly (`NativeMethods.cs`, `ProductStorage.cs`, `MonitorDpiService.cs`, `WinEventRoutingPolicy.cs`, `SplitGeometry.cs`, `LayoutGeometryEngine.cs`, `tests/UnitTests/TestInfrastructure/NativeInteractionReplay.cs`, and core `Models/*.cs`). Many `NativeMethods.cs` symbols marked `Test-harness only` exist solely for the driver — never strip them in an "unused code" pass.
- `tests/UnitTests/TabDock.UnitTests.csproj` compiles linked visual/resource contract files directly from `ValidationDriver`.

See [CODEBASE_MAP.md](../CODEBASE_MAP.md) for both exact lists (guarded against drift by `ArchitectureInvariantsTests`), and run `pwsh -NoProfile -File scripts\validate.ps1` (default) whenever modifying any linked file so all 5 projects compile together.

---

## 4. Performance-Sensitive Invariants

Four invariants protect TabDock's runtime responsiveness and must not be regressed:

1. **O(1) WinEvent HWND resolution:** `WinEventMonitor` and `GuestLifecycleService` resolve HWNDs via `GroupManager.TryGetCapturedMember` (backed by `Group.Members`' `CollectionChanged`). Never scan `Groups` per WinEvent and never mutate the index outside `GroupManager`.
2. **Hook gating on `GroupManager.IsMonitoringNeeded`:** WinEvent hooks install on first capture and remove one dispatcher turn after last release (`App.SyncWinEventMonitor`).
3. **Keep `SHEPHERD[position]` cheap:** It fires during interactive container moves/resizes — never add extra P/Invoke helpers (such as `DescribeWindow`) to it, and keep emitting it because validation scenarios observe it.
4. **Held-open log file:** `LoggingService` keeps `%APPDATA%\TabDock\logs\TabDock.log` open with `FileShare.ReadWrite` (1 MB rotation). External readers must open with `FileShare.ReadWrite` (a bare `File.ReadAllText` hits a sharing violation while TabDock runs).

---

## 5. Guarded Process-Spawn Rules (Harnesses & Tools)

Any test harness or helper that spawns child processes (`Process.Start`) must enforce:

1. Hard spawn cap protected by a counter and lock (`GuardedProc` in `ValidationDriver`: 12-spawn cap per scenario).
2. Explicit bounded `maxRetries` — never bare retry loops.
3. Single-instance named mutex for standalone drivers.
4. Ownership-proven process tracking (`TestRunProvenance`) that terminates **only** run-owned processes on exit/timeout/Ctrl+C — never adopted external apps.
5. Hard overall timeout via `CancellationTokenSource` (10-minute driver budget).
6. Flushed diagnostic logging for every spawn/check/termination.
7. Explicit supervision confirmation (`--yes` + `DesktopQualificationLease`, defaulting to `--isolated-storage` with `--live-appdata` opt-out) for any real-input desktop scenario, plus `-AllowLiveDesktop` in wrapper scripts (`scripts/validate.ps1 -Scenario`, `scripts/qa-split.ps1` non-`deterministic` tiers, `scripts/measure-startup.ps1`) when running in CI or redirected-stdin shells.

---

## 6. Known Live Seams & Removed Footguns

- **`MainViewModel.SelectedGroup` is live:** Bound by `Views/MainWindow.xaml` and consumed by `OpenSelectedGroupCommand`. Do not delete as unused.
- **`WorkspaceRestoreViewModel.CloseRequested` is live:** Subscribed by `Views/ContainerWindow.xaml.cs` to close the inline restore panel.
- **Removed blocking icon wrappers:** Never reintroduce synchronous `IconService.GetWindowIcon(IntPtr)` or blocking `IconService.GetFileIcon(string)`. UI icon lookups use `TryGetCachedFileIcon` or bounded off-thread `GetFileIconAsync` with frozen `ImageSource`.
- **Error handling:** Log Win32 failures via `LoggingService` with `NativeMethods.FormatLastError()`. `LoggingService` itself is fail-safe and degrades to a bounded in-memory tail if storage is unavailable (while capture admission still fails closed if the crash journal cannot be written).

---

## 7. Spec-Driven Changes (OpenSpec)

Active behavioral specifications live under `openspec/specs/` (`openspec/config.yaml`, `schema: spec-driven`). Discover active changes via the pinned CLI under `tools/openspec/`:

```powershell
tools\openspec\node_modules\.bin\openspec.cmd list --json
tools\openspec\node_modules\.bin\openspec.cmd validate --all --no-interactive
```

Completed changes live under `openspec/changes/archive/`; keep relevant specs in `openspec/specs/` in sync with behavior changes.

---

## 8. Related Documentation

- [AGENTS.md](../../AGENTS.md) — canonical agent instructions, fastest workflow, and safety rules
- [CODEBASE_MAP.md](../CODEBASE_MAP.md) — complete project, linked-compile, subsystem, script, and unit test map
- [ARCHITECTURE.md](../ARCHITECTURE.md) — Shepherd architecture, WinEvent pipeline, persistence, and log-line index
- [FRONTEND.md](../FRONTEND.md) — theme dictionaries, design tokens, DWM chrome, airspace rule, and AutomationIds
- [TESTING.md](../TESTING.md) — safety matrix, verification commands, A02 storage isolation, and ValidationDriver playbook
- [LOCAL_STATE.md](../../.agent/LOCAL_STATE.md) — current checkpoint and distilled Win32/DPI/WPF lessons
