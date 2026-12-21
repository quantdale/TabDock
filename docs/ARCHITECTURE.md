# TabDock — Architecture Map

Compact system architecture for maintainers and agents working on TabDock: a C# 12 / .NET 10 / WPF Windows desktop utility that merges independent top-level windows into tabbed and split containers under the **Shepherd** model — guests are positioned, z-ordered, shown, and hidden over the container's content area, but **never reparented or restyled**. For a complete file-to-test lookup, start with [CODEBASE_MAP.md](CODEBASE_MAP.md).

All native interop is centralized in `NativeMethods.cs` (zero third-party NuGet dependencies in the product; the product-mutation mutex uses the runtime's `System.Threading.AccessControl` ACL API).

---

## 1. Shepherd Presentation Authority (`WindowShepherdService` Partial Files)

`WindowShepherdService` is TabDock's sole native presentation write authority, organized into three cohesive partial files:

- **`Services/WindowShepherdService.cs`** — capture/release/hide transactions, identity-checked mutation boundaries, DWM transition suppression (`DWMWA_TRANSITIONS_FORCEDISABLED` read-before-mutate and restored on release/rescue), foreground handoff (`SetForeground`), `RaiseContainerForChrome`, `PairZOrderBehind`, and hung-guest `ShowWindowAsync` isolation.
- **`Services/WindowShepherdService.Geometry.cs`** — physical-pixel guest placement (`PositionAndShow`, `PositionGuest`, `PositionGuestsDeferred`), `DWMWA_EXTENDED_FRAME_BOUNDS` invisible resize-border compensation, cross-DPI two-pass re-verification, `WM_GETMINMAXINFO` bounded min-track probing (100 ms timeout + identity-scoped cache), and hung/slow-drag async isolation (`ShouldUseAsyncPosition`, `IsHungAppWindowImpl` → `SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE` outside `DeferWindowPos` batches).
- **`Services/WindowShepherdService.JournalAndRescue.cs`** — synchronous write-through v3 crash journal (`hidden-windows.json`), `JournalCapture`/`JournalHide`/`JournalClear`/`FlushJournal`, `RescueOrphanedWindows`, and tokenless legacy v1/v2 `.pending` preservation.

Supporting native primitives:
- `Services/DeferredWindowPositionBatch.cs` — chains returned `HDWP` handles, aborts immediately if `BeginDeferWindowPos`/`DeferWindowPos` returns `IntPtr.Zero`, validates each guest before queuing, and falls back only on native Defer/End failure.
- `Services/ZOrder.cs` — relative order checks (`IsOrderedAbove`, `IsChainOrdered`) with a 4,096-probe cycle cap; tolerates invisible IME/accessibility helpers and guest-owned non-topmost popups (`GW_OWNER`/`GA_ROOTOWNER`).
- `Services/WindowIdentityGate.cs` — two-tier identity gate (`Match` / `Mismatch` / `Unverifiable`). Hot layout tier checks `IsWindow`, PID, GUI thread, class, live `CapturedWindow` binding, and zero-allocation HWND property token (`TabDock.CapturedWindowToken`). Strong tier (hide, release, foreground, delayed restore, dirty min-track probe, teardown, rescue) adds executable path and `GetProcessTimes` process-start identity.
- `Services/GuestHideProvenance.cs` — unified expected-hide ledger keyed by per-capture token so `GuestLifecycleService.OnWindowHidden` distinguishes intentional presentation hides from guest-initiated tray hides without active-tab inference.
- `Services/GuestPreviewSnapshotService.cs` — captures frozen preview bitmaps before `SW_HIDE`, rejecting blank/pure-black frames via 8×8 luminance sampling.

---

## 2. Startup, Storage Isolation & Shutdown Sequences

### Pre-WPF entry (`Program.cs`)
`Program.Main` (`[STAThread]`) handles pre-WPF CLI commands (`--version`, `--doctor`, `--rescue`, `--selftest-native-abi`, `--watchdog`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--validation-storage-probe`) before instantiating WPF `App` or loading `App.xaml`. Before GUI startup (and for every non-probe, non-watchdog CLI command), it enforces the A02 fail-closed `ProductStorage.Current.IsUsable` check (`exit 4` on invalid/mismatched validation-storage inputs — never falling back to `%APPDATA%\TabDock`).

### WPF startup (`App.xaml.cs`)
`App` constructs `LoggingService` and attaches `AppDomain.UnhandledException` before `InitializeComponent()`. `Application_Startup` runs:

1. **Product-mutation lease (`Services/ProductMutationLease.cs`)** — acquires a SID-scoped, ACL-protected (`MutexAcl`, `Synchronize | Modify | ReadPermissions`, owner = current user SID, no Everyone/inherited access) named mutex: `Global\TabDock-<SID>` for production storage, or `Global\TabDock-<SID>-val-<hash>` for an A02 validation root. Normal TabDock and supervised `--recover-pending` are mutually exclusive per storage root; read-only diagnostics never acquire the lease.
2. **Stale temp cleanup** — removes orphaned `state.json.tmp` / `hidden-windows.json.tmp` under the resolved root.
3. **Service construction** — `SettingsService`, `ThemeService`, `TemplatesService`, `IconService`, `WindowShepherdService`, `PersistenceService`, `GroupManager`, `WinEventMonitor`, `HotkeyService`, `TrayIconService`, `CrashWatchdogService`.
4. **`GuestLifecycleService.Attach(_events)`** — binds all WinEvent policy behind one call.
5. **`MonitoringNeededChanged += SyncWinEventMonitor`** — gates hook installation on active captured members.
6. **`WindowShepherdService.RescueOrphanedWindows(_log)`** — drains `hidden-windows.json` before opening containers.
7. **`_groups.RestoreState()`** — loads `state.json` (v3).
8. **Main window, tray & global hotkeys** — initializes `MainViewModel`, applies `StartupOptions` (`--tray`/`--minimized` quiet launch vs visible `MainWindow`), registers up to 9 customizable global hotkeys with `MOD_NOREPEAT` (`HotkeyService`; `Ctrl+Alt+Left`/`Right` is intentionally avoided due to display-driver screen-rotation hotkey collisions, using `Ctrl+Alt+PageUp`/`PageDown` for tab cycling instead).
9. **Container restoration** — opens containers for restored groups (per-group failure logged and skipped, never fatal).
10. **`SyncWinEventMonitor()`** — no-op until first capture; logs `TabDock startup complete.`.

### Shutdown, crash & watchdog paths (`App.Lifecycle.cs`, `CrashWatchdogService.cs`)
`GroupManager.EmergencyReleaseAll` is the single release-all primitive and `App.FlushJournalGuarded` finalizes the synchronous journal state via `_shepherd.FlushJournal()`. `ContainerWindow.IsAppShuttingDown` is set before shutdown so `Closing` skips confirmation prompts.

| Path | Behavior |
| --- | --- |
| `Application_Exit` | `EmergencyReleaseAll` → `SaveState` → `FlushJournalGuarded` → stop watchdog & dispose events/hotkey/tray/mutex/logger |
| `Application_DispatcherUnhandledException` | `SaveStateGuarded` → `FlushJournalGuarded` → `EmergencyReleaseAll` → `Shutdown(1)` |
| `CurrentDomain_UnhandledException` | Terminating: thread-safe log only. Non-terminating: marshals save/flush/release to UI dispatcher with a 1 s deadline |
| `Application_SessionEnding` | One-way/idempotent teardown via `SessionEndingPolicy`: save/flush, release guests, stop WinEvent dispatch/retry, normalize layout intent, `Shutdown(0)` (never resumes half-torn-down if OS cancels logoff) |
| Out-of-process crash watchdog (`--watchdog`) | Spawned when windows are captured; idles at 0% CPU (`WaitForSingleObject` on GUI process handle). On hard kill (`taskkill /F`), validates captured tokens via `WindowIdentityGate` and rescues hidden guests automatically |

---

## 3. Capture, Tab Switching, Layout & Split Presentation

### Capture & admission
- **Authority:** `GroupManager.CaptureAdmission` (`Services/CaptureAdmissionState.cs`) is the sole admission authority projected to Launcher, Container inline capture, and standalone `CapturePickerWindow`. Admission failure (unhealthy WinEvent hooks or unavailable journal storage) blocks capture with canonical reasons; missing global hotkeys only hide/warn about shortcuts while keeping UI buttons usable.
- **Picker filtering & identity:** Cheapest-first enumeration (visible → non-tool → titled → non-own → non-captured → non-cloaked, filtering phantom `ApplicationFrameHost.exe` shells without active `CoreWindow`, badging elevated UIPI windows non-capturable). Picker continuity keys (HWND, PID, thread, process-start ticks, class, exe path) are UI projections; `WindowIdentityGate.EvaluateBeforeCaptureToken` + Shepherd's pre-token recheck remain authoritative.
- **Capture transaction:** Rejects dead/own/elevated targets and failed DPI probes (fail-closed); snapshots 44-byte `WINDOWPLACEMENT`, original bounds, process identity, and original DWM transition attribute; commits durable v3 journal **before** `SetProp` token installation and DWM suppression; registers member in `GroupManager`'s O(1) HWND index and starts WinEvent hooks. Provisional picker-created groups close cleanly if every selected capture fails.

### Tab switching & initial presentation
- `GroupViewModel.SetActiveTab` → `GroupManager.SwitchActiveTab` → `ContainerWindow.SyncShepherdActiveWindow`: **position/show incoming guest first** (restoring iconic guests via identity-checked Shepherd operation; rolling back on pending restore/hide), capture preview snapshot before hiding outgoing guest via `_shepherd.Hide` (journal-before-hide).
- `ContainerWindow_ContentRendered` runs `InitialPresentationReconciliationPolicy` once after WPF's first render so final z-order is established after layout settles.

### Movement synchronization & coalesced relayout
- `WM_WINDOWPOSCHANGED`, `LocationChanged`, `SizeChanged`, `LayoutUpdated`, and `WM_EXITSIZEMOVE` funnel through `Services/PresentationLayoutCoordinator.cs` (`RequestRelayout`): at most one Render-priority batch per WPF frame.
- `RequestRelayout` latches `ensureFinalPass` across already-pending frames so `WM_EXITSIZEMOVE` final z-order reconciliation survives queued frames; `pending` clears before `execute` so mid-callback re-queues schedule the next frame; queued callbacks never discard silently against stale generations.
- Minimize hides visible guests synchronously; restore/maximize re-glues via coalesced post-layout relayout against the final `NativeHwndHost` screen rect.

### Split presentation & multi-pane composites
- **Authorities:** `SplitPresentationController` + pure `SplitPresentationPolicy` (commit-on-success via `IPresentationOperations`), `LayoutGeometryEngine` / `SplitGeometry` (2-to-4 pane partition math in physical pixels), `SplitAffordancePolicy` (persistent `Split ▾` menu), `SplitInteractionPolicy` (hit-test classifier), `PaneContainmentCoordinator` / `PaneContainmentPolicy` (bounded refusal guards).
- **Identity & dormant pairs:** Split holds `CapturedWindow` references (surviving tab reorder) and tracks presented vs dormant state separately. Clicking a non-member tab suspends the pair journal-safely while preserving the composite `[ A | B ]` in `GroupViewModel.DisplayTabs`; clicking any composite half resumes the pair via `FocusSplitMember`. Split ends only on explicit exit/replacement or member removal (survivor promoted on presented removal).
- **Batched positioning & z-order repair:** `PositionGuestsDeferred` writes panes + container pin in one `DeferWindowPos` transaction (isolating hung or slow-drag guests onto `SWP_ASYNCWINDOWPOS` outside the batch). After `EndDeferWindowPos`, `ZOrder.IsChainOrdered` verifies the container did not interleave between cross-process panes and repairs relative to `readyPanes[0]` without `HWND_TOP`.
- **TabDock temporary chrome (`ChromePopupCoordinator`, `ModalElevationCoordinator`):** Opening context/color/workspace menus, inline capture/restore panels, rename box, or close dialogs raises the container without hiding guests and suppresses z-order reasserts until closed, then reconciles once with `forceZOrder`. Destructive group-close dialogs are additionally nonce-guarded per HWND.

### Release & pop-out
- Pop-out paths: tab close/undock button, middle-click, tab-strip drag leaving container bounds (`TabDragCoordinator`), or context menu **Undock to desktop**. Native guest title-bar drags (`EVENT_SYSTEM_MOVESIZEEND`) always re-glue to the assigned pane and never pop out a tab.
- Release removes the member from `Group.Members`, verifies strong identity before each native step, restores 44-byte `WINDOWPLACEMENT` (falling back to `OriginalBounds` if invalid), restores visibility and DWM transition state, removes the exact capture token, and clears the journal entry only after required native operations succeed. Unverifiable probes retain the journal entry for retry.

---

## 4. DPI & Multi-Monitor Architecture

- **PerMonitorV2 physical coordinates:** TabDock runs `PerMonitorV2` (`app.manifest`). `SetWindowPos`, `DeferWindowPos`, and `GetWindowRect` operate in physical screen pixels for all guest awareness modes (including known DPI-unaware guests). Production code **never** switches the UI thread to `DPI_AWARENESS_CONTEXT_UNAWARE` (locked by `ArchitectureInvariantsTests`).
- **Contract-correct monitor DPI probing (`Services/MonitorDpiService.cs`):** Production does not call `GetDpiForMonitor` (documented unsuitable from PMv2 threads). `NativeMonitorDpiProbe` verifies PMv2 thread context, creates a hidden PMv2 helper HWND on the target monitor, reads `GetDpiForWindow(helper)`, and destroys the helper in `finally`. Caches use synchronized invalidation generations with native probes outside locks and per-monitor invalidation on `WM_DPICHANGED`.
- **Min-track & maximize bounds:** 96-DPI logical→physical scaling applies only to `WM_GETMINMAXINFO` min-track results (or `targetDpi / systemDpi` for System-aware guests on heterogeneous monitors). `WM_GETMINMAXINFO` uses the work area of the monitor containing the container with no primary-monitor WPF `MaxWidth`/`MaxHeight` clamp.
- **Quantization tolerance:** Bounded rect epsilon (`1–6 px` for non-PMv2 guests; strict `1 px` for PMv2) prevents spurious drift/re-glue loops.

---

## 5. WinEvent Pipeline & Native Replay Boundary

`WinEventMonitor.Start` installs `EVENT_OBJECT_DESTROY`, `EVENT_SYSTEM_FOREGROUND`, `EVENT_OBJECT_REORDER`, `EVENT_OBJECT_NAMECHANGE`, `EVENT_SYSTEM_MINIMIZESTART`, `EVENT_OBJECT_HIDE`, `EVENT_OBJECT_LOCATIONCHANGE`, and ranged `EVENT_SYSTEM_MOVESIZESTART..END` hooks as a bounded 3-attempt transaction. Partial installs unwind; retry exhaustion after guests are captured releases/normalizes guests, disables capture admission, and warns the user.

- **Callback admission (`Services/WinEventRoutingPolicy.cs`):** Rejects non-zero `idObject/idChild` and zero HWNDs, then performs an O(1) dictionary probe (`GroupManager.TryGetCapturedMember`) — never `GetAncestor` and never scanning `Groups`. Desktop `EVENT_OBJECT_REORDER` (`GetDesktopWindow`) is the single exception: it snapshots `GetForegroundWindow()` at callback time for UI-thread revalidation.
- **Post, never Send:** Survivors dispatch via `SynchronizationContext.Post` carrying monitor-lifetime generation; the UI handler re-verifies `_running` and re-resolves exact object identity before invoking `GuestLifecycleService`.
- **Native-free replay seam:** `tests/UnitTests/TestInfrastructure/NativeInteractionReplay.cs` (also linked into `ValidationDriver`) replays WinEvent routing, stale identity refusal, drag phase, and inline-capture handoff fixtures (`tests/ValidationDriver/fixtures/native-replay/*.json`) without creating HWNDs.

| WinEvent | Handler (`GuestLifecycleService`) | Effect |
| --- | --- | --- |
| `EVENT_OBJECT_DESTROY` | `OnWindowDestroyed` | Log `destroyed; removing its tab` → `RemoveDeadMember(show: true)` |
| `EVENT_OBJECT_HIDE` | `OnWindowHidden` | Consult `GuestHideProvenance` ledger by capture token; unledgered live hide → log `hid itself` → `RemoveDeadMember(show: false)` |
| `EVENT_SYSTEM_MINIMIZESTART` | `OnWindowMinimized` | 200 ms deferred `RestoreMinimizedWindow` (`GuestMinimizeRecoveryPolicy`), re-checking iconic + visible + active |
| `EVENT_SYSTEM_MOVESIZESTART/END` | `OnGuestMoveSize` | Re-glue guest to assigned pane on move/size end (never releases tab) |
| `EVENT_OBJECT_LOCATIONCHANGE` | `OnLocationChanged` | Coalesced per-HWND drift check via `GuestPresentationDriftPolicy` → bounded `ReconcilePresentationDrift` |
| `EVENT_SYSTEM_FOREGROUND` | `OnForegroundChanged` | `PairZOrderBehindGuest` → `shepherd.PairZOrderBehind` |
| `EVENT_OBJECT_REORDER` (desktop) | `OnZOrderChanged` | Revalidate callback-time foreground HWND; if captured guest, repair pairing |
| `EVENT_OBJECT_NAMECHANGE` | `DebounceNameChanged` | 250 ms per-HWND debounce → update `OriginalTitle` + refresh tab label (custom label wins) |

---

## 6. Persistence, Settings, Templates & Crash Journal

All files resolve through `Services/ProductStorage.cs` beneath `%APPDATA%\TabDock\` (or a marker-verified A02 validation root via `TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID`, fail-closed).

- **`state.json` — schema v3 (`Models/PersistedState.cs`, `PersistedState.CurrentVersion = 3`):** Stores group metadata (id, name, accent, active index, optional template id, `PersistedLayoutState` with multi-pane composites) and per-tab metadata (`TabId`, pinned state, exe path, window class, titles, custom label, bounds, `WasMaximized`). **No live HWNDs, app content, or credentials are persisted.**
  - `StateSchemaMigrator` migrates v1/v2 in memory; when upgrading from v2, `PersistenceService` writes a one-shot pre-upgrade backup to `PreUpgradeV2BackupPath` (`state.json.v2.pre-upgrade.bak`) before committing v3.
  - Writes go through `Services/AtomicJsonFileStore.cs` (`.bak` copy + write-through `.tmp` + atomic replace). Corrupt primaries are quarantined before valid-backup recovery; unreadable or unsupported future-version files are preserved untouched and block later overwrites. Fresh empty groups are not serialized.
- **`settings.json` (`Services/SettingsService.cs`)** and **`templates.json` (`Services/TemplatesService.cs`):** Store user preferences (theme, density, reduced motion, split defaults, startup-to-tray, 9 hotkey bindings) and saved workspace templates / auto-group rules (`WorkspaceRuleEngine`, `WorkspaceRestorationService`).
- **`hidden-windows.json` — schema v3 crash journal (`WindowShepherdService.JournalAndRescue.cs`):** Stores HWND, PID, GUI thread, exe path, class, process-start identity, per-capture HWND token, original visibility, 44-byte `WINDOWPLACEMENT`, and original DWM transition state. Written synchronously with write-through before any capture/hide mutation; intentional tray hides receive durable `DoNotRescue`; legacy tokenless v1/v2 records are preserved in `hidden-windows.json.pending*` for read-only `--pending-recovery` inspection and supervised `--recover-pending` execution (`Services/PendingRecoveryService.cs`). If durable journal storage is unavailable, capture admission is disabled.

---

## 7. Production Diagnostics & Read-Only Supportability

Diagnostics are strictly read-only and never acquire `ProductMutationLease` or invoke Shepherd writes:

- `BuildIdentity` reads generated assembly metadata (`AssemblyInformationalVersion`, `AssemblyMetadata`) without build timestamps; SHA-256 hashes are computed only on explicit diagnostic/version commands.
- `NativeSnapshotService` observes top-level HWNDs, process identity, geometry, visibility/cloak state, monitor/DPI, and z-order neighbors without sending pointer-bearing cross-process messages.
- `LogicalSnapshotCapture` captures detached desired group/split DTOs on the UI thread (`Ctrl+Alt+Shift+D`) without triggering layout or Shepherd operations.
- `DiagnosticTrace` is an opt-in lock-protected 1024-entry ring (no per-WinEvent allocations during ordinary daily use).
- `DiagnosticReportService` redacts user profile paths, usernames, machine names, raw titles, and credential-like tokens from `--doctor` and `--support-bundle` ZIP outputs.

---

## 8. Key Log-Line Index

`%APPDATA%\TabDock\logs\TabDock.log` (1 MB rotation, `LoggingService`). The log file stays open with `FileShare.ReadWrite` for the process lifetime — external readers must open with `FileShare.ReadWrite`. `Log()` enqueues to a bounded non-blocking background writer.

| Substring | Emitter | Meaning |
| --- | --- | --- |
| `SHEPHERD[position] guest=0x… rect=…` | `WindowShepherdService.Geometry.cs` | Guest positioned/shown (hot path — keep free of extra P/Invokes) |
| `Shepherd-captured 0x…` / `Shepherd-released 0x…` | `WindowShepherdService.cs` | Capture succeeded / release completed |
| `SHEPHERD[hide] guest=0x…` | `WindowShepherdService.cs` | Inactive guest hidden |
| `SHEPHERD[bring-to-front]` / `SHEPHERD[split-foreground]` | `WindowShepherdService.cs` | Foreground re-assert / split foreground handoff |
| `SHEPHERD[re-glue]` / `SHEPHERD[drift-reconcile]` | `ContainerWindow.xaml.cs` | Move/size or presentation-drift re-glue |
| `SHEPHERD[rescue]` / `SHEPHERD[journal-pending]` | `WindowShepherdService.JournalAndRescue.cs` | Startup orphan rescue / legacy `.pending` quarantine |
| `SHEPHERD[position-fail]` | `WindowShepherdService.Geometry.cs` | First positioning failure per HWND |
| `Switched group {id} to tab {i}` / `Reordered tab` / `Released tab` | `GroupManager.cs` | Tab switch, reorder, and release events |
| `… destroyed; removing its tab.` / `… hid itself` / `… minimized` | `GuestLifecycleService.cs` | WinEvent guest lifecycle actions |
| `WinEventMonitor started` / `WinEventMonitor stopped.` | `WinEventMonitor.cs` | Hook lifecycle |
| `EMERGENCY RELEASE:` | `GroupManager.cs` | Exit/crash emergency release |
| `SPLIT[enter]/[suspend]/[single]/[resume]/[settled]/[member-gone]/[exit]/[focus]` | `ContainerWindow.Split.cs` / `.xaml.cs` | Split presentation transitions |
| `STATE[transition]` / `ENV[startup]` / `ENV[launcher]` / `ENV[container]` | `App.xaml.cs` / `ContainerWindow.xaml.cs` | Bounded state & environment fingerprints |

---

## 9. Related Documentation

- [CODEBASE_MAP.md](CODEBASE_MAP.md) — single-read project, linked-compile, subsystem, script, and unit test map
- [FRONTEND.md](FRONTEND.md) — theme dictionaries, design tokens, DWM chrome ordering, airspace rule, AutomationIds
- [TESTING.md](TESTING.md) — headless vs. live-desktop safety matrix, verification commands, diagnostics, and ValidationDriver playbook
- [internal/AGENT_GUIDE.md](internal/AGENT_GUIDE.md) — coding style, guarded-spawn rules, performance invariants, and OpenSpec workflow
- [../.agent/LOCAL_STATE.md](../.agent/LOCAL_STATE.md) — distilled Win32, DPI, WPF, and packaging lessons
