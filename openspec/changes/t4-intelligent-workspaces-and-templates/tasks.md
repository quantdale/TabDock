# Tasks: T4 — Intelligent Workspaces & Templates

## 1. Reusable Workspace Templates (`templates.json` v1)
- [ ] 1.1 Create `Models/WorkspaceTemplate.cs` (registered in `TabDockJsonContext`) and `Services/TemplatesService.cs` backed by `AtomicJsonFileStore` under `ProductStorage`'s `"templates"` role, supporting create, update, rename, delete, save-from-group, forward-version refusal, and corrupt quarantine; add unit tests.

## 2. Deterministic Window Matcher & Restore Preview
- [ ] 2.1 Implement pure `Services/WorkspaceWindowMatcher.cs` (Tier 1 Exe+Class+Title, Tier 2 unique Exe+Class, Tier 3 Ambiguous zero-guessing, Missing) and unit-test ambiguous multi-instance Chrome/VS Code, missing apps, elevated exclusions, and title drift.
- [ ] 2.2 Implement `Services/WorkspaceRestorationService.cs` and `ViewModels/WorkspaceRestoreViewModel.cs` with live pre-attach `WindowShepherdService.Capture` revalidation, per-item honest status reporting, cancellation, and non-blocking inline restore surface in `ContainerWindow`.

## 3. Optional Explicitly-Authorized Launch, Rules & Startup (All Default OFF)
- [ ] 3.1 Implement opt-in bounded launching in `WorkspaceRestorationService` (`UseShellExecute = false`, structured `CanonicalExePath` + `IReadOnlyList<string> Arguments` + validated `WorkingDirectory` with zero shell command strings, spawn cap, 20 s timeout, process-scoped `EVENT_OBJECT_SHOW` hook with guaranteed unhook, zero killing of launched user apps, and forced `AllowLaunch = false` / rule `Enabled = false` on imported/migrated/salvaged templates); add fault/timeout/import-safety unit tests.
- [ ] 3.2 Implement `Services/WorkspaceRuleEngine.cs` (default OFF, per-rule `Suggest`/`AutoGroup`, pause/disable, deliberately-closed/detached exclusion set, zero background hooks when disabled) and `Services/StartupRegistrationService.cs` (HKCU Run toggle, hard-blocked in validation roots); add unit tests.

## 4. Compact Workspace Dashboard (`MainWindow.xaml`)
- [ ] 4.1 Upgrade `Views/MainWindow.xaml` and `ViewModels/MainViewModel.cs` with Workspaces/Templates views, accurate live-vs-saved singular/plural counts, inline Rename/Save-as-template/Delete actions, `"Copy command"` on `PendingRecoveryBanner`, and `"Dashboard"` in `ContainerWindow`'s `Workspace ▾` menu.
- [ ] 4.2 Cross-cutting T4 qualification gate: verify disabled-automation zero-hook overhead, launch/import refusal tests, off-screen WPF renders (`TABDOCK_REVIEW_RENDER_ROOT`) for the Dashboard and Restore preview sheet, zero `TABDOCK_TRACE_BINDINGS` errors, `--resource-headless` plateau, `scripts/validate.ps1 -Configuration Release -Ci -Publish`, `ValidationDriver --selftest all`, and existing `MainWindow` AutomationIds (`LauncherCaptureButton`, `LauncherEmptyStateHeading`, `PendingRecoveryBanner`, etc.).
