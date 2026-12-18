# TabDock — Local Development State & Technical Memory

- **Scope:** Local daily-driver Windows desktop utility (no public code-signing, DigiCert HSM, or multi-stage external release ceremony).
- **Branch:** `local-reboot` (branched from `main` at `pre-local-reboot` tag `6e45b9d`).
- **Status:** Local daily-driver reboot complete (Phases 1–5 verified: 1,335/1,335 unit tests, all 5 projects 0 warnings/errors, Release installed at `%LOCALAPPDATA%\TabDock\app\TabDock.exe`, 0 binding errors, 9/9 global hotkeys + native Win32 system tray verified live).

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
- `TransferTab` suspends target split (failing closed on `RecoveryPending`) before mutating membership and defers `EmptiedByPopOut` until post-commit.

### 3. WPF Motion, Memory & Threading
- Never copy animated brushes into local `Background`/`BorderBrush` (local values override style triggers/bindings). Use hit-test-transparent overlay layers + frozen theme brushes.
- `DependencyPropertyDescriptor.AddValueChanged` retains controls indefinitely unless owned per-element and detached on `Unloaded`/disable/template swap. Always unsubscribe container events cleanly on close even when empty-group auto-close fires.
- Keep icon extraction off the UI thread via bounded LRU queue, `Freeze()` before UI publication.
- Never run `PlayEntrance` animations with lingering clocks holding `Opacity`/`RenderTransform` forever; use `FillBehavior.Stop` on `Loaded`.

### 4. Performance & Packaging
- **Never enable `EnableCompressionInSingleFile=true`** — decompressing assemblies into private anonymous memory adds ~77 MB idle Private Working Set (`209 MB` vs `~130 MB` uncompressed memory-mapped single-file).
- Preserve `Program.Main` pre-WPF CLI fast path (`--version`, `--doctor`, `--rescue`, `--selftest-native-abi`).
- Keep `DiagnosticTrace` opt-in (never allocate per-event trace records/dictionaries on every WinEvent in normal daily usage) and avoid uncompiled regex allocations in routine logging paths.
- Live `--resource-soak` shows a benign CLR ThreadPool idle-thread retirement transient (~19.5–23.5 s uptime, `+3` handles for ~4 s); `ResourceSeriesAnalyzer` must not flag single-step dip-and-return-to-baseline as `LateGrowth`.

### 5. Local Storage Paths
- Runtime state, settings, templates, recovery journal, and logs live in `%APPDATA%\TabDock\` (overridable via `TABDOCK_DATA_DIR` for isolated testing).
- Local Release install target: `%LOCALAPPDATA%\TabDock\app` via `scripts/install-local.ps1`.
