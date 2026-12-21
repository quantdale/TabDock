# TabDock — Local Development State & Technical Memory

- **Scope:** Local daily-driver Windows desktop utility (no public code-signing, DigiCert HSM, or multi-stage external release ceremony).
- **Branch:** `main`
- **Current Checkpoint:** Stabilized on `main` with `Directory.Build.props`, shared `global.json`-aware SDK resolution (`scripts/Resolve-DotNet.ps1`), tiered headless validation (`scripts/validate.ps1 -Fast`, default, `-Full`, `-Ci`, `-Publish`), `tests/UnitTests/test.runsettings` (`TreatNoTestsAsError=true`), validation-root-scoped `ProductMutationLease`, and expanded structural/seam guardrails (`ArchitectureInvariantsTests`, `HungGuestIsolationTests`, `ResourceLifecycleSeamTests`, `DiagnosticCommandLineTests`). Slim framework-dependent ReadyToRun Release installs via `scripts/install-local.ps1` to `%LOCALAPPDATA%\TabDock\app\TabDock.exe`.

## Distilled Win32, DPI, WPF & Performance Lessons (Preserve Always)

### 1. PerMonitorV2 DPI & Native Positioning
- Under `PerMonitorV2`, `SetWindowPos`, `DeferWindowPos`, and `GetWindowRect` operate in **physical screen pixels** for every target window awareness (including DPI-unaware guests). Never switch the UI thread to `DPI_AWARENESS_CONTEXT_UNAWARE` for positioning or reading rects — doing so causes USER32 to double-scale physical coords by `monitorDpi / 96` and creates nested `WndProc` DPI-context poisoning hazards.
- Apply 96-DPI logical→physical scaling only to `WM_GETMINMAXINFO` min-track responses (and for System-aware guests on heterogeneous monitors, scale by `targetDpi / systemDpi`).
- Use a bounded DPI-quantization rect epsilon (`1–6 px` for non-PMv2 guests; strict `1 px` for PMv2) to prevent spurious drift/re-glue churn.
- `MonitorDpiService` caches use synchronized invalidation generations with native probes kept outside locks; prefer per-monitor `InvalidateDpiCache(monitor)` on `WM_DPICHANGED`.
- Runtime `WINDOWPLACEMENT` ABI on x64 Windows is **44 bytes** (not SDK's 60 bytes), verified by `--selftest-native-abi`.
- Cap live `GetWindow` Z-order walks at 4,096 probes to prevent infinite cycles.

### 2. Shepherd Z-Order, Identity & Crash Safety
- Captured windows are **never reparented**; they remain independent top-level windows positioned over `NativeHwndHost`.
- `EndDeferWindowPos` can return success while leaving `containerHwnd` interleaved between cross-process split panes — verify `ZOrder.IsChainOrdered` afterward and repair relative to `readyPanes[0]` without `HWND_TOP`.
- `IsPairingSatisfied` must tolerate visible non-topmost popups/tool windows owned by the guest (`GW_OWNER` / `GA_ROOTOWNER`) to prevent reorder ping-pong.
- `WinEventMonitor` dispatches carry monitor-lifetime generation; `GuestLifecycleService` must retain exact captured-object identity and never force `SW_HIDE` on a currently visible guest due to a stale `visibleAtCallback == false`.
- `OrphanWindowRescue` (`hidden-windows.json`) must run at the earliest possible point after single-instance lease acquisition and be callable headlessly via `--rescue`. Always populate fallback normal bounds from `OriginalBounds` when `GetWindowPlacement` fails.
- Out-of-process crash watchdog (`TabDock.exe --watchdog <hostPid> <journalPath> [hostStartTicks]`) runs pre-WPF (~7.6 MB private RAM, 0% CPU `WaitForSingleObject`), verifies `TabDock.CapturedWindowToken` via `WindowIdentityGate`, and automatically restores hidden guests (~144 ms live) if the host is force-killed (`taskkill /F`).
- Isolate hung (`IsHungAppWindow`) and slow-drag (>5 ms budget) guests onto `SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE` / `ShowWindowAsync` outside `DeferWindowPos` batches (`Services/WindowShepherdService.Geometry.cs`, `ShouldUseAsyncPosition`, `IsHungAppWindowImpl`); abort `DeferredWindowPositionBatch` immediately if `BeginDeferWindowPos`/`DeferWindowPos` returns `IntPtr.Zero`.
- Compensate standard overlapped windows for invisible DWM resize borders (`DWMWA_EXTENDED_FRAME_BOUNDS` vs `GetWindowRect`), and re-verify `IsWindow` + live membership between Pass 1 and Pass 2 of cross-DPI positioning.
- Capture frozen preview frames (`GuestPreviewSnapshotService`) before `SW_HIDE`, rejecting blank/pure-black frames via 8×8 luminance sampling; filter phantom `ApplicationFrameHost.exe` shells without an active uncloaked `CoreWindow`; badge higher-integrity UIPI windows `"Admin (Elevated)"` as non-capturable in the picker.
- `TransferTab` suspends target split (failing closed on `RecoveryPending`) before mutating membership and defers `EmptiedByPopOut` until post-commit.

### 3. WPF Motion, Memory & Threading
- Never copy animated brushes into local `Background`/`BorderBrush` (local values override style triggers/bindings). Use hit-test-transparent overlay layers + frozen theme brushes (`po:Freeze="True"` on `Themes/Theme.Dark.xaml`/`Themes/Theme.Light.xaml`, frozen in `ThemeService.ApplyToApplication` and `ColorToBrushConverter`, and animation clocks cleared via `BeginAnimation(..., null)` on completion in `MotionProfile.cs`).
- Apply `DWMWA_USE_IMMERSIVE_DARK_MODE` (`20`) strictly *before* `DWMWA_SYSTEMBACKDROP_TYPE` (`38`) and `DWMWA_WINDOW_CORNER_PREFERENCE` (`33`) in `WindowChromeTheme.cs` to prevent white-frame flashes on dark window creation.
- `DependencyPropertyDescriptor.AddValueChanged` retains controls indefinitely unless owned per-element and detached on `Unloaded`/disable/template swap. Always unsubscribe container events cleanly on close even when empty-group auto-close fires.
- Keep icon extraction off the UI thread via bounded LRU queue, `Freeze()` before UI publication.
- Never run `PlayEntrance` animations with lingering clocks holding `Opacity`/`RenderTransform` forever; use `FillBehavior.Stop` on `Loaded`.

### 4. Performance & Packaging
- **Never enable `EnableCompressionInSingleFile=true`** — decompressing assemblies into private anonymous memory adds ~77 MB idle Private Working Set.
- `scripts/install-local.ps1` defaults to a slim **framework-dependent + ReadyToRun single-file** publish (~3 MB vs ~154 MB self-contained) when `Microsoft.WindowsDesktop.App 10.*` is installed locally, with `-SelfContained` retained as an explicit switch.
- Support `--tray` / `--minimized` quiet background startup (`StartupOptions`) and register `"<exe>" --tray` when the user enables *"Launch TabDock at Windows sign-in (minimized to tray)"* in Settings.
- Preserve `Program.Main` pre-WPF CLI fast path (`--version`, `--doctor`, `--rescue`, `--selftest-native-abi`, `--watchdog`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--validation-storage-probe`).
- Keep `DiagnosticTrace` opt-in (never allocate per-event trace records/dictionaries on every WinEvent in normal daily usage) and avoid uncompiled regex allocations in routine logging paths.
- Live `--resource-soak` shows a benign CLR ThreadPool idle-thread retirement transient (~19.5–23.5 s uptime, `+3` handles for ~4 s); `ResourceSeriesAnalyzer` must not flag single-step dip-and-return-to-baseline as `LateGrowth`.
- Native agent guardrails live in `.agents/rules/win32-wpf-invariants.md`, `.agents/hooks.json` (`.agents/scripts/post-edit-build.ps1`), and `tests/UnitTests/ArchitectureInvariantsTests.cs`.

### 5. Local Storage Paths, A02 Isolation & Live-Desktop Guards
- Runtime state (`state.json` v3), settings, templates, recovery journal (`hidden-windows.json` v3), and logs live in `%APPDATA%\TabDock\`.
- Isolated process testing/qualification uses the fail-closed **A02 validation-storage contract** (`Services/ProductStorage.cs`, `scripts/ValidationStorage.ps1`): paired `TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID` validated against `tabdock-validation-run.marker.json`, with a validation-root-scoped `ProductMutationLease` (`Global\TabDock-<SID>-val-<hash>`) so isolated validation runs never collide with a live user instance and never fall back to `%APPDATA%\TabDock\`.
- Real-input `ValidationDriver` scenarios default to `--isolated-storage` (`ScenarioStorageIsolation.cs`, propagating the verified A02 temp root to all relaunches; `--live-appdata` is an explicit opt-out). Live-desktop wrapper scripts (`scripts/validate.ps1 -Scenario`, `scripts/qa-split.ps1` non-`deterministic` tiers including `-Tier compare`, and `scripts/measure-startup.ps1`) require `-AllowLiveDesktop` in unattended/CI or redirected-stdin shells.
- Local Release install target: `%LOCALAPPDATA%\TabDock\app` via `scripts/install-local.ps1`.

## Parked / Deferred Structural Backlog

Intentionally deferred to avoid unnecessary churn until triggered by concrete product work:

- **Split `Views/ContainerWindow.xaml.cs`:** Further partial-file decomposition of container orchestration.
- **Consolidate linked-compile files into a shared class library:** Replacing `<Compile Include>` sharing across `TabDock.ValidationDriver` and `TabDock.UnitTests` (currently guarded against drift by `ArchitectureInvariantsTests`).
- **Cross-service window eligibility unification:** Consolidating duplicate window-filter predicates across picker, workspace matcher, and capture paths.
- **Broad `WindowShepherdService` redesign:** Deeper structural refactor beyond its current three cohesive partial files.
- **Deferred hung-window synchronous call sites & mixed z-order interleaving:** Converting remaining synchronous calls in `RestoreForMutation`, `PairVisibleGuestsInOrder`, `SetGuestBelow`, and `ReleaseVisible`, plus mixed hung/healthy pane z-order interleaving policy.
