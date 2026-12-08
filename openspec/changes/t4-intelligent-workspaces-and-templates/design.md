# Design: T4 — Intelligent Workspaces & Templates

## Separation of Concerns
- **`state.json` (v3, `PersistenceService`):** Transient session state (open workspaces, live tabs, active tab, pinned flags, active layout). NEVER authorizes executable launching.
- **`templates.json` (v1, `TemplatesService`):** User-authored reusable blueprints (`WorkspaceTemplate` + `WorkspaceTemplateSlot`), stored via `AtomicJsonFileStore` under `ProductStorage`'s `"templates"` role.
- **`hidden-windows.json` (v3, `WindowShepherdService`):** Crash-recovery journal only; strictly separate from routine workspace restoration.

## Restoration & Matching Pipeline
1. **Pure Matcher (`Services/WorkspaceWindowMatcher.cs`):**
   - Takes `IReadOnlyList<WorkspaceTemplateSlot>` (or `Group.PersistedTabs`) and a fresh `CapturePickerViewModel`-equivalent snapshot of eligible live `WindowCaptureTarget`s (already filtered for visible, non-tool, non-own, non-captured, non-cloaked).
   - Assigns bipartite 1:1 matches strictly:
     - **Tier 1:** Case-insensitive canonical `ExePath` + exact `WindowClass` + normalized title hint match (unique).
     - **Tier 2:** Canonical `ExePath` + exact `WindowClass` when cardinality is exactly 1 candidate to 1 slot.
     - **Tier 3:** Anything with >1 eligible candidate or >1 competing slot -> `Ambiguous(candidates)`.
     - Unmatched slots -> `Missing`.
2. **Non-Blocking Restore Preview (`ViewModels/WorkspaceRestoreViewModel.cs`):**
   - Shown inline inside a restored container (airspace-safe, bounded height like inline capture) or from the Dashboard template card.
   - Pre-checks Tier 1/2 matches, shows candidate dropdowns for `Ambiguous`, shows `Missing` (with an optional `"Launch"` checkbox ONLY when both `settings.Intelligence.AllowTemplateAppLaunch` and `slot.AllowLaunch` are explicitly true).
   - Clicking **Restore** revalidates every target through `WindowShepherdService.Capture` immediately before admission and reports per-item outcome (`Attached`, `Refused`, `Failed`, `Skipped`).
3. **Bounded Launch Watch (`Services/WorkspaceRestorationService.cs`):**
   - Follows `docs/internal/guarded-spawn-pattern.md`: hard spawn cap per restoration (max 8), `CancellationTokenSource` overall timeout (20 s), `UseShellExecute = false`, canonical regular-file check (refuse missing/directory/reparse-point-to-unexpected targets).
   - Installs a process-scoped `SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, ..., idProcess: pid, ...)` per launched PID (unhooked immediately on first eligible top-level window or timeout).
   - Tracks launched PIDs only for capture matching — NEVER kills user-launched applications on timeout/cancel!
4. **Opt-In Rules & Startup (`Services/WorkspaceRuleEngine.cs`, `Services/StartupRegistrationService.cs`):**
   - Rules default OFF; `Suggest` mode displays a non-intrusive toast/banner; `AutoGroup` requires explicit per-rule opt-in and maintains a per-session `"deliberately closed / detached"` exclusion set so a manually detached or closed app is never silently re-captured.
   - Startup registration writes/removes only `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\TabDock` when explicitly toggled by the user in Settings, and is hard-blocked whenever `ProductStorage.Current.IsValidationRoot` is true.

## Refero Grounding
- Dashboard workspace switcher & template selection informed by Refero Runway `80112037-77c9-41b0-9ee3-4c7cf316f03c` and Dock `5b57070d-3b5d-4813-b0f8-d18b681a685a`, adapted to TabDock's compact dark/light WPF density with zero marketing chrome.
