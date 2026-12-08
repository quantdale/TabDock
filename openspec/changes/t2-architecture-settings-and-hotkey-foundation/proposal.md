## Why

TabDock currently has no persistent user settings model (`settings.json`), hardcodes four global shortcuts in `HotkeyService`, uses `state.json` schema v2 without stable tab IDs, pinning, window-class hints, template bindings, or layout persistence, and concentrates 4,475 lines across two `ContainerWindow` partial files. Establishing a clean settings store, v2→v3 state migrator, live-rebindable hotkey service, and modular container coordinators after T1 provides the shared architecture required by T3–T6 without creating duplicate persistence or state authorities.

## What Changes

- **Shared Atomic Storage & Persistent Settings (`settings.json` v1):** Extract `AtomicJsonFileStore` from `PersistenceService` (preserving `WriteThrough`, `Flush(true)`, `.bak.tmp`/`.tmp` replacement, quarantine, and forward-version refusal); add `"settings"` and `"templates"` to `ProductStorage.StorageRoles`; introduce source-generated `Models/UserSettings.cs` and `Services/SettingsService.cs` with live `SettingsChanged` notifications and sanitized summary reporting in `--doctor`.
- **State Schema v2 → v3 Migration (`StateSchemaMigrator`):** Add a pure in-memory v1→v2→v3 migrator with a one-shot `state.v2.pre-upgrade.bak` safety copy before the first v3 write, adding `TabId`, `IsPinned`, `WindowClass`, `TemplateId`, and `PersistedLayoutState` while preserving fail-closed forward-version refusal.
- **Configurable Live-Rebindable Hotkeys (`HotkeyService` & `HotkeyRegistrationPolicy`):** Generalize hardcoded hotkey IDs/combos into `HotkeyAction`, `HotkeyGesture`, and per-action `HotkeyBindingResult` (`Registered`, `ExternalConflict`, `InternalConflict`, `InvalidGesture`, `Disabled`, `Win32Error`), supporting live `ApplyBindings(...)` without tearing down the message-only `HwndSource`, while keeping display-driver-colliding `Ctrl+Alt+Left/Right` blocked/warned.
- **Container Modularization & Dead Seam Cleanup:** Extract chrome-popup depth tracking, modal elevation, and tab-drag coordination out of `ContainerWindow.xaml.cs` into cohesive internal coordinators (updating `InteractionSourceContractTests.cs` in lockstep), remove verified dead commands (`StartRenameCommand`, `FinishRenameCommand`, `CloseGroupCommand`, `CloseRequested`), and clean up `CaptureFailureReport` total-failure wording and `GroupManager.IsOwnWindow` lock scope.

## Capabilities

### New Capabilities

- `user-settings-preferences`: Versioned, atomic, storage-isolated `settings.json` persistence, forward-version refusal, corrupt quarantine with safe defaults, live `SettingsChanged` notifications, and sanitized diagnostic summary.

### Modified Capabilities

- `persistence-resilience`: Extend `state.json` from schema v2 to schema v3 via pure in-memory `StateSchemaMigrator` with one-shot pre-upgrade v2 backup and additive tab/layout/template fields while retaining forward-version refusal.
- `focus-independent-tab-navigation`: Generalize global hotkey registration to user-configurable `HotkeyAction` bindings with live rebinding, internal/OS conflict detection, and safe display-driver collision guards.

## Impact

- **Affected Code:** `Services/ProductStorage.cs`, `Services/PersistenceService.cs`, `Services/AtomicJsonFileStore.cs` (new), `Services/SettingsService.cs` (new), `Services/StateSchemaMigrator.cs` (new), `Services/HotkeyService.cs`, `Services/HotkeyRegistrationPolicy.cs`, `Services/GroupManager.cs`, `Services/CaptureFailureReport.cs`, `Models/UserSettings.cs` (new), `Models/PersistedState.cs`, `Models/Group.cs`, `Models/CapturedWindow.cs`, `Models/Diagnostics.cs`, `ViewModels/GroupViewModel.cs`, `Views/ContainerWindow.xaml.cs`, `App.xaml.cs`, `tests/UnitTests/InteractionSourceContractTests.cs`.
- **Dependencies:** Depends on `t1-foundation-ci-and-native-hardening`.
- **Non-Goals:** No Settings window UI yet (delivered in T6), no template matching engine yet (T4), no multi-pane geometry yet (T5).
