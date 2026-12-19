# TabDock — Local Development State & Technical Memory

- **Scope:** Local daily-driver Windows desktop utility (no public code-signing, DigiCert HSM, or multi-stage external release ceremony).
- **Branch:** `local-reboot` (branched from `main` at `pre-local-reboot` tag `6e45b9d`).
- **Status:** Phase 7 finalization ready to merge to `main` (`1,353/1,353` xUnit tests, `214/214` ValidationDriver selftests, `50`-cycle headless resource profile `0` leak deltas, `Performance` benchmarks green, `5/5` live `ValidationDriver` + `GuineaPig` scenarios green, live full-stack GUI-spawned `--watchdog` kill-recovery verified in `139 ms`, mixed standard-overlapped + custom-chrome 2-pane split alignment verified at `0 px` edge error before/after divider nudge, slim `2.9 MB` framework-dependent R2R Release installed at `%LOCALAPPDATA%\TabDock\app\TabDock.exe`, 0 binding errors, 9/9 global hotkeys + `--tray` quiet launch verified live).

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
- Isolate hung (`IsHungAppWindow`) and slow-drag (>5 ms budget) guests onto `SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE` / `ShowWindowAsync` outside `DeferWindowPos` batches; abort `DeferredWindowPositionBatch` immediately if `BeginDeferWindowPos`/`DeferWindowPos` returns `IntPtr.Zero`.
- Compensate standard overlapped windows for invisible DWM resize borders (`DWMWA_EXTENDED_FRAME_BOUNDS` vs `GetWindowRect`), and re-verify `IsWindow` + live membership between Pass 1 and Pass 2 of cross-DPI positioning.
- Capture frozen preview frames (`GuestPreviewSnapshotService`) before `SW_HIDE`, rejecting blank/pure-black frames via 8×8 luminance sampling; filter phantom `ApplicationFrameHost.exe` shells without an active uncloaked `CoreWindow`; badge higher-integrity UIPI windows `"Admin (Elevated)"` as non-capturable in the picker.
- `TransferTab` suspends target split (failing closed on `RecoveryPending`) before mutating membership and defers `EmptiedByPopOut` until post-commit.

### 3. WPF Motion, Memory & Threading
- Never copy animated brushes into local `Background`/`BorderBrush` (local values override style triggers/bindings). Use hit-test-transparent overlay layers + frozen theme brushes (`po:Freeze="True"` on `Theme.Dark.xaml`/`Theme.Light.xaml`, frozen in `ThemeService.ApplyToApplication` and `ColorToBrushConverter`, and animation clocks cleared via `BeginAnimation(..., null)` on completion in `MotionProfile.cs`).
- Apply `DWMWA_USE_IMMERSIVE_DARK_MODE` (`20`) strictly *before* `DWMWA_WINDOW_CORNER_PREFERENCE` (`33`) and `DWMWA_SYSTEMBACKDROP_TYPE` (`38`) in `WindowChromeTheme.cs` to prevent white-frame flashes on dark window creation.
- `DependencyPropertyDescriptor.AddValueChanged` retains controls indefinitely unless owned per-element and detached on `Unloaded`/disable/template swap. Always unsubscribe container events cleanly on close even when empty-group auto-close fires.
- Keep icon extraction off the UI thread via bounded LRU queue, `Freeze()` before UI publication.
- Never run `PlayEntrance` animations with lingering clocks holding `Opacity`/`RenderTransform` forever; use `FillBehavior.Stop` on `Loaded`.

### 4. Performance & Packaging
- **Never enable `EnableCompressionInSingleFile=true`** — decompressing assemblies into private anonymous memory adds ~77 MB idle Private Working Set.
- `scripts/install-local.ps1` defaults to a slim **framework-dependent + ReadyToRun single-file** publish (`2.9 MB` vs `153.9 MB` self-contained) when `Microsoft.WindowsDesktop.App 10.*` is installed locally, with `-SelfContained` retained as an explicit switch.
- Support `--tray` / `--minimized` quiet background startup (`StartupOptions`) and register `"<exe>" --tray` when the user enables *"Launch TabDock at Windows sign-in (minimized to tray)"* in Settings.
- Preserve `Program.Main` pre-WPF CLI fast path (`--version`, `--doctor`, `--rescue`, `--selftest-native-abi`, `--watchdog`).
- Keep `DiagnosticTrace` opt-in (never allocate per-event trace records/dictionaries on every WinEvent in normal daily usage) and avoid uncompiled regex allocations in routine logging paths.
- Live `--resource-soak` shows a benign CLR ThreadPool idle-thread retirement transient (~19.5–23.5 s uptime, `+3` handles for ~4 s); `ResourceSeriesAnalyzer` must not flag single-step dip-and-return-to-baseline as `LateGrowth`.
- Native Antigravity guardrails live in `.agents/rules/win32-wpf-invariants.md` and `.agents/hooks.json` (fast incremental build hook on `.cs`/`.xaml` edits).

### 5. Local Storage Paths
- Runtime state, settings, templates, recovery journal, and logs live in `%APPDATA%\TabDock\` (overridable via `TABDOCK_DATA_DIR` for isolated testing).
- Local Release install target: `%LOCALAPPDATA%\TabDock\app` via `scripts/install-local.ps1`.
