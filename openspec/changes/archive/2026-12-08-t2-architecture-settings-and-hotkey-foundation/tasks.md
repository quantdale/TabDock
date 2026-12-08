# Tasks: T2 — Architecture, Settings & Hotkey Foundation

## 1. Shared Atomic Store & Persistent User Settings
- [x] 1.1 Extract `Services/AtomicJsonFileStore.cs` from `PersistenceService` (single-writer gate, `.bak.tmp -> .bak`, `.tmp -> primary`, `WriteThrough` + `Flush(true)`, quarantine & temp cleanup) and verify all existing `Persistence*Tests` remain green.
- [x] 1.2 Add `"settings"` and `"templates"` to `ProductStorage.StorageRoles` and update `ValidationStorageRootTests` / `scripts/tests/ValidationStorageSafety.Tests.ps1` to verify role isolation.
- [x] 1.3 Add `Models/UserSettings.cs` (registered in `TabDockJsonContext`) and `Services/SettingsService.cs` with `Load`, `Update`, `SettingsChanged`, forward-version refusal, corrupt quarantine fallback, and sanitized summary in `DiagnosticReportService` (`--doctor`); add comprehensive unit tests.

## 2. State Schema v2 → v3 Migration
- [x] 2.1 Add additive v3 fields (`TabId`, `IsPinned`, `WindowClass`, `MatchTitleHint`, `TemplateSlotId`, `TemplateId`, `PersistedLayoutState`, `LastActiveUtc`) to `Models/PersistedState.cs`, `Models/Group.cs`, and `Models/CapturedWindow.cs`.
- [x] 2.2 Implement `Services/StateSchemaMigrator.cs` (v1→v2→v3 in-memory migration + one-shot `state.v2.pre-upgrade.bak` before first v3 write) and update `StateSchemaVersionPolicy` to `CurrentVersion = 3`; add migration, rollback-backup, and future-version refusal unit tests.

## 3. Generalized Configurable Hotkey Service
- [x] 3.1 Introduce `HotkeyAction`, `HotkeyGesture`, and `HotkeyBindingResult` in `Services/HotkeyRegistrationPolicy.cs` and `Services/HotkeyService.cs`, supporting live `ApplyBindings(...)`, internal/external conflict detection, and `Ctrl+Alt+Left/Right` collision protection.
- [x] 3.2 Wire `SettingsService` shortcut bindings into `App.xaml.cs` and expose per-action status to `MainViewModel` and `--doctor`; add unit tests for live rebinding and conflict rejection.

## 4. ContainerWindow Modularization & Dead Seam Cleanup
- [x] 4.1 Extract `ChromePopupCoordinator`, `ModalElevationCoordinator`, and `TabDragCoordinator` from `Views/ContainerWindow.xaml.cs` while keeping `WindowShepherdService` as sole native authority; update `tests/UnitTests/InteractionSourceContractTests.cs` in lockstep.
- [x] 4.2 Remove unused `StartRenameCommand`, `FinishRenameCommand`, `CloseGroupCommand`, and `CloseRequested` from `ViewModels/GroupViewModel.cs`; fix `CaptureFailureReport.Build` total-failure wording; move `GroupManager.IsOwnWindow` PID check outside `_lock`.
- [x] 4.3 Cross-cutting T2 qualification gate: verify settings/v3 migration & pre-upgrade rollback safety, storage-isolation roles (`ValidationStorageSafety.Tests.ps1`), `InteractionSourceContractTests` lockstep, `--resource-headless` plateau, `scripts/validate.ps1 -Configuration Release -Ci -Publish`, and `ValidationDriver --selftest all` with zero warnings or regressions.
