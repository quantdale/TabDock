# workspace-restoration-templates Specification

## Purpose
Reusable workspace templates stored separately from transient live session state, deterministic zero-guessing window restoration with live Shepherd admission, and strictly opt-in bounded launching, rule automation, and startup registration.

## Requirements

### Requirement: Reusable workspace templates SHALL be stored separately from transient live session state
TabDock SHALL persist user-authored `WorkspaceTemplate` blueprints in `templates.json` (schema v1) via `AtomicJsonFileStore` under `ProductStorage`'s `"templates"` role, independent of `state.json`. Each `WorkspaceTemplateSlot` SHALL record logical application identity (`ExePath`, `WindowClass`, optional `TitleHint`), optional layout slot/monitor hint, and an explicit `AllowLaunch` flag defaulting to `false`. Saved templates SHALL NEVER hold live HWNDs or conflict with live ownership.

#### Scenario: Saving a live workspace as a template persists blueprint intent without live HWNDs
- **WHEN** the user saves an open workspace as template `"Dev Stack"`
- **THEN** `templates.json` stores the template slots (executable path, class, optional custom label/layout preset) with `AllowLaunch = false` and zero live HWND values

### Requirement: Eligible-window restoration SHALL match deterministically, refuse silent guessing on ambiguity, and revalidate live admission
`WorkspaceWindowMatcher` SHALL classify eligible already-running desktop windows against template/restored slots in tiers: Tier 1 (canonical `ExePath` + exact `WindowClass` + title match), Tier 2 (unique 1:1 `ExePath` + `WindowClass`), and Tier 3 (Ambiguous when multiple candidates or slots collide). Ambiguous matches SHALL require explicit user selection via the Restore preview UI or remain unattached. Every selected candidate SHALL pass `WindowShepherdService.Capture` live admission immediately before attachment, and partial restoration SHALL report exact per-slot outcomes (`Attached`, `Ambiguous`, `Missing`, `Refused`, `Failed`) with cancel and retry.

#### Scenario: Ambiguous multi-instance candidates are never silently guessed
- **WHEN** a template slot expects `chrome.exe` and three eligible Chrome windows are running with no unique title match
- **THEN** `WorkspaceWindowMatcher` classifies the slot as `Ambiguous`, lists the three candidates for explicit user selection, and attaches nothing for that slot until the user chooses

#### Scenario: Missing or elevated apps yield honest partial restoration
- **WHEN** a 3-slot template has 1 eligible running app, 1 elevated app, and 1 not-running app
- **THEN** the eligible app attaches cleanly via Shepherd while the elevated app reports `Refused` and the absent app reports `Missing` without terminating or mutating any unrelated process

### Requirement: Optional app launching and rule/startup automation SHALL be strictly opt-in, structured, and bounded
Optional launching SHALL be disabled by default (`UserSettings.Intelligence.AllowTemplateAppLaunch == false` and `slot.AllowLaunch == false`), SHALL execute only validated structured executable identities (`CanonicalExePath`, optional structured `IReadOnlyList<string> Arguments`, optional validated `WorkingDirectory`) via `ProcessStartInfo { UseShellExecute = false }` (never arbitrary shell command strings or scraped foreign command lines), and SHALL observe window appearance through a bounded, process-scoped `EVENT_OBJECT_SHOW` hook (`idProcess: launchedPid`) that unhooks immediately on settle or timeout. Imported, migrated, or damaged/salvaged templates SHALL forcibly reset `AllowLaunch = false` and rule `Enabled = false` so they can NEVER silently enable automation or application launching. Optional workspace rules and Windows startup registration SHALL default to OFF, support pause/disable and loop prevention, never re-capture deliberately closed apps, and incur zero background hook overhead when disabled.

#### Scenario: Disabled automation installs zero extra WinEvent hooks
- **WHEN** `EnableAutoGroupRules` is `false` and no launch watch is active
- **THEN** TabDock installs zero desktop-wide `EVENT_OBJECT_CREATE`/`EVENT_OBJECT_SHOW` hooks and preserves zero-cost idle behavior

#### Scenario: Imported or damaged templates cannot silently enable launching or automation
- **WHEN** a template file is imported, migrated, or partially salvaged with `AllowLaunch: true` or enabled rules
- **THEN** `TemplatesService` resets `AllowLaunch = false` and rule `Enabled = false` until the user explicitly re-enables them in TabDock UI
