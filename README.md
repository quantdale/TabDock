# TabDock

A fast, local Windows desktop utility that groups arbitrary running applications (browsers, terminals, editors, tools) into tabbed and split workspace containers — without ever reparenting them.

Built with C# 12, .NET 10, WPF, and pure Win32 P/Invoke using the **Shepherd architecture**.

---

## Quick Install & Update

Install or update TabDock as a slim `~3 MB` ReadyToRun single-file executable in `%LOCALAPPDATA%\TabDock\app\TabDock.exe` with a Start Menu shortcut:

```powershell
pwsh -File scripts/install-local.ps1
```

Optional flags:

- `-CreateDesktopShortcut` — also create a Desktop shortcut.
- `-Launch` — start TabDock immediately after installing.
- `-SelfContained` — bundle the full .NET 10 Desktop Runtime instead of using the system-installed `Microsoft.WindowsDesktop.App 10.*` runtime.
- `-InstallDir <path>` — override the default `%LOCALAPPDATA%\TabDock\app` directory.

---

## Core Capabilities

- **Out-of-process Shepherd tabbing:** Captured windows stay independent top-level windows positioned over the workspace content area — never `SetParent`/`WS_CHILD` reparented — preserving native keyboard input, GPU acceleration, IME, and process isolation.
- **2-to-4 pane split composites:** Combine captured tabs side-by-side (`Split ▾`) with interactive divider dragging, keyboard split resizing, and automatic `DWMWA_EXTENDED_FRAME_BOUNDS` invisible-border compensation so standard overlapped windows and custom-chrome apps (VS Code, Chrome/Edge, Windows Terminal) align flush.
- **Safe Undock vs. Close workflows:**
  - **Undock to desktop** (tab undock button, middle-click, drag out, or right-click → *Undock to desktop*) returns the application untouched to its original window bounds.
  - **Close app window** is visually separated in danger accent, and closing a populated workspace prompts cleanly between **Undock All (Keep Apps Running)** and **Close All Apps**.
- **Native System Tray & `--tray` autostart:** Closing the Dashboard hides TabDock quietly to the Windows System Tray without disturbing open workspaces. Enable **Launch TabDock at Windows sign-in (minimized to tray)** in Settings (`Workspaces & Automation`), or launch with `TabDock.exe --tray` / `--minimized`.
- **Zero-CPU crash safety (`--watchdog` & `--rescue`):**
  - When windows are docked, TabDock automatically spawns a headless pre-WPF companion (`TabDock.exe --watchdog`) that idles at 0% CPU (~8 MB private RAM) waiting on the GUI process handle. If TabDock is force-killed (`taskkill /F`), the watchdog verifies captured window tokens and restores all hidden guest windows automatically in under ~200 ms.
  - On next launch — or anytime manually via `TabDock.exe --rescue` — TabDock drains `hidden-windows.json` before UI initialization.
- **Hung-guest isolation & capture-before-hide previews:** Unresponsive or slow-dragging external windows are isolated onto `SWP_ASYNCWINDOWPOS` outside `DeferWindowPos` batches so a frozen app never locks up TabDock. Frozen preview frames are captured before `SW_HIDE` with blank/black-frame rejection.

---

## Default Global Hotkeys

All 9 global hotkeys register with `MOD_NOREPEAT` and can be customized or cleared in **Settings → Shortcuts**:

| Action | Default Shortcut | Behavior |
|---|---|---|
| Capture window | `Ctrl+Alt+G` | Opens the Capture Picker (or inline capture surface) |
| Dock active window | `Ctrl+Alt+D` | Immediately docks the current foreground window |
| Quick switcher | `Ctrl+Alt+P` | Opens the keyboard workspace/tab jump switcher |
| Previous tab | `Ctrl+Alt+PageUp` | Switches to the previous tab in the active TabDock container |
| Next tab | `Ctrl+Alt+PageDown` | Switches to the next tab in the active TabDock container |
| Shrink split pane | `Ctrl+Alt+[` | Shifts the active split divider left |
| Grow split pane | `Ctrl+Alt+]` | Shifts the active split divider right |
| Emergency undock all | `Ctrl+Alt+Shift+R` | Immediately releases every captured window back to the desktop |
| Export diagnostics | `Ctrl+Alt+Shift+D` | Exports a redacted diagnostic ZIP to the Desktop |

---

## Local Data, Logs & CLI Commands

All user data and logs live in `%APPDATA%\TabDock\`. Isolated validation/qualification runs (including `ValidationDriver` real-input scenarios, which default to `--isolated-storage` with explicit `--live-appdata` opt-out) never touch `%APPDATA%\TabDock\`; instead they bind a marker-verified temporary root via the paired A02 environment variables `TABDOCK_VALIDATION_STATE_ROOT` and `TABDOCK_VALIDATION_RUN_ID` (enforced fail-closed by `Services/ProductStorage.cs` and `scripts/ValidationStorage.ps1`):

- `state.json` — v3 workspace groups, accent colors, tab order, and saved layout metadata
- `settings.json` — theme, density, reduced motion, split defaults, and custom shortcuts
- `templates.json` — saved workspace templates and auto-group rules
- `hidden-windows.json` — v3 crash-recovery journal (empty when no windows are captured)
- `logs\TabDock.log` — rotating local diagnostic log

Useful pre-WPF CLI commands (run headlessly without opening the GUI):

```powershell
TabDock.exe --tray                  # Launch quietly into the System Tray
TabDock.exe --rescue                # Emergency rescue of any orphaned hidden windows
TabDock.exe --version               # Print version, commit, runtime, and SHA-256
TabDock.exe --doctor                # Print a sanitized local environment & HWND report
TabDock.exe --support-bundle        # Export a redacted diagnostic ZIP bundle
TabDock.exe --selftest-native-abi   # Verify the x64 44-byte WINDOWPLACEMENT Win32 contract
TabDock.exe --pending-recovery      # Inspect any legacy .pending recovery evidence
TabDock.exe --recover-pending       # Supervised interactive recovery for legacy .pending files
```

---

## Known OS Constraints

- **Elevated (Administrator) windows (Windows UIPI):** A standard-user TabDock process cannot position, hide, or foreground elevated Administrator windows. The Capture Picker detects per-window process integrity and displays an **Admin (Elevated)** badge with capture disabled for those windows. Run TabDock elevated if you need to group Administrator windows.
- **Cross-reboot window handles:** Win32 `HWND`s do not persist across OS restarts. TabDock saves workspace names, accents, templates, and executable metadata so you can restore or repopulate workspaces cleanly after reboot.
- **DPI-unaware legacy apps:** TabDock runs `PerMonitorV2` and positions outer window frames in physical pixels; Windows bitmap-scales legacy DPI-unaware app interiors identically to standalone execution.

---

## Developer Setup, Build & Test

### Prerequisites

- Windows 10/11 x64
- **.NET 10 SDK** matching [global.json](global.json) (`winget install Microsoft.DotNet.SDK.10`)
- PowerShell 7 (`pwsh`)
- Node.js / npm (only required for CI OpenSpec validation under `tools/openspec/`)

Run the preflight check if setting up a fresh machine (all scripts resolve the .NET 10 SDK automatically via `scripts/Resolve-DotNet.ps1`):

```powershell
pwsh -NoProfile -File scripts\dev-doctor.ps1
```

### Verification Commands (Headless, Safe Anytime)

```powershell
# Fast local loop (solution build, Category!=Slow unit tests, native ABI probe)
pwsh -NoProfile -File scripts\validate.ps1 -Fast

# Default validation gate (builds all 5 projects, full xUnit suite, ABI & privacy smokes)
pwsh -NoProfile -File scripts\validate.ps1

# Full offline CI-parity gate (adds --resource-headless, storage-safety tests, ValidationDriver --selftest all)
pwsh -NoProfile -File scripts\validate.ps1 -Configuration Release -Full

# Publish smokes (self-contained + framework-dependent Release single-file)
pwsh -NoProfile -File scripts\validate.ps1 -Configuration Release -Publish

# Performance micro-benchmarks (non-gating)
pwsh -NoProfile -File scripts\perf.ps1
```

### Documentation Map

- [AGENTS.md](AGENTS.md) — product philosophy, fastest workflow, and engineering rules
- [docs/CODEBASE_MAP.md](docs/CODEBASE_MAP.md) — single-read index of all projects, linked compiles, subsystems, scripts, and unit tests
- [.agent/LOCAL_STATE.md](.agent/LOCAL_STATE.md) — distilled Win32, DPI, WPF, and packaging invariants
- [docs/README.md](docs/README.md) — architecture, frontend contracts, and testing documentation
