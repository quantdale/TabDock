## Why

Today, restored TabDock workspaces reopen as passive empty placeholder shells with no reusable template library, no eligible-running-window restoration assistant, no opt-in launch or rule automation, and a launcher (`MainWindow.xaml`) that displays `"0 captured windows"` for restored groups and hides itself with no way back once a container opens. Confirmed Owner Decision #3 directs evolving TabDock into an intelligent hybrid workspace manager where manual workspaces remain the safe default and reusable templates, eligible-window restoration, explicitly authorized launching, and opt-in rules are progressively disclosed with honest partial-restoration reporting.

## What Changes

- **Reusable Workspace Templates (`templates.json` v1):** Add `Models/WorkspaceTemplate.cs` and `Services/TemplatesService.cs` backed by `AtomicJsonFileStore` inside `ProductStorage` (`"templates"` role), cleanly separated from live `state.json`. Users can save any workspace as a named template (accent, ordered app slots with canonical exe/class/optional title hint, preferred layout preset, preferred monitor hint, optional shortcut, and default-OFF `AllowLaunch` flag) and create/update/delete templates.
- **Safe Eligible-Running-Window Restoration (`WorkspaceWindowMatcher`):** Add a pure tiered matcher (Tier 1 Exact Exe+Class+Title → Tier 2 Unique Exe+Class → Tier 3 Ambiguous) backing a non-blocking **Restore Workspace** preview/sheet in restored containers and the launcher. Zero silent guessing on ambiguous candidates (user picks via dropdown or skips); live capture admission revalidates every target through `WindowShepherdService.Capture` immediately before attach, reporting honest per-item status (`Attached`, `Ambiguous`, `Missing`, `Refused/Elevated`, `Failed`) with cancel/retry.
- **Optional Explicitly-Authorized App Launching (Default OFF):** Store `AllowLaunch = false` by default only on explicit `WorkspaceTemplateSlot` entries (never in `state.json`). When explicitly enabled by the user, launch via `ProcessStartInfo { UseShellExecute = false }` with canonical validated executable path, bounded concurrency/timeout, and a process-scoped `SetWinEventHook(EVENT_OBJECT_SHOW, ..., idProcess: launchedPid)` watch that unhooks on settle/timeout so idle CPU remains zero.
- **Optional Rule-Based & Startup Automation (Default OFF):** Add per-rule opt-in workspace rules (`Suggest` default | `AutoGroup` opt-in, pause/disable, loop prevention, never capturing elevated/system/unrelated windows or reviving deliberately closed apps) and user-controlled reversible Windows startup registration (never enabled in dev/tests).
- **Compact Workspace Dashboard (`MainWindow.xaml`):** Upgrade `MainWindow.xaml` into a compact Workspaces + Templates dashboard with accurate live-vs-saved status & singular/plural counts, inline rename/delete/save-as-template actions, a `"Copy command"` button on `PendingRecoveryBanner`, and a `"Dashboard"` item in `ContainerWindow`'s `Workspace ▾` menu.

## Capabilities

### New Capabilities

- `workspace-restoration-templates`: Separate versioned `templates.json` blueprints, tiered fail-closed `WorkspaceWindowMatcher` with zero-guessing ambiguity resolution, live Shepherd admission on attach, per-slot default-OFF authorized launching with process-scoped event watch, and opt-in rule/startup automation.

### Modified Capabilities

- `startup-group-visibility`: Upgrade `MainWindow` into a compact Workspaces/Templates dashboard with accurate live-vs-saved counts, pluralization, inline workspace management, recovery command copy, and container-to-dashboard navigation.

## Impact

- **Affected Code:** `Models/WorkspaceTemplate.cs` (new), `Models/WorkspaceRule.cs` (new), `Services/TemplatesService.cs` (new), `Services/WorkspaceWindowMatcher.cs` (new), `Services/WorkspaceRestorationService.cs` (new), `Services/WorkspaceRuleEngine.cs` (new), `Services/StartupRegistrationService.cs` (new), `ViewModels/MainViewModel.cs`, `ViewModels/WorkspaceRestoreViewModel.cs` (new), `Views/MainWindow.xaml`, `Views/MainWindow.xaml.cs`, `Views/ContainerWindow.xaml.cs`, `App.xaml.cs`.
- **Dependencies:** Depends on `t2-architecture-settings-and-hotkey-foundation` (`AtomicJsonFileStore`, `SettingsService`, `state.json` v3 `WindowClass`/`TemplateId`) and `t3-advanced-tab-management`.
- **Non-Goals:** Never auto-launches apps from `state.json`, never promises restoration of unsaved documents/terminal sessions/agent state, never installs always-on desktop `EVENT_OBJECT_CREATE` hooks when rules are disabled, never silently enables Windows startup registration.
