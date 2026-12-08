# Design: T2 — Architecture, Settings & Hotkey Foundation

## Architectural Goals
1. Eliminate duplicated atomic-file durability logic before adding `settings.json` (T2) and `templates.json` (T4) by extracting `Services/AtomicJsonFileStore.cs`.
2. Introduce a clean, conservative `settings.json` v1 store isolated via `ProductStorage.StorageRoles`.
3. Evolve `state.json` from v2 to v3 cleanly with a pure `StateSchemaMigrator` and one-shot `state.v2.pre-upgrade.bak` rollback protection.
4. Generalize `HotkeyService` from 4 hardcoded IDs to a data-driven `HotkeyAction` + `HotkeyGesture` registry with live rebinding and conflict diagnostics.
5. Decompose `ContainerWindow.xaml.cs` (4,099 lines) along natural ownership seams (`ChromePopupCoordinator`, `ModalElevationCoordinator`, `TabDragCoordinator`) while preserving Shepherd as sole native mutation authority and keeping `InteractionSourceContractTests.cs` green.

## Key Interfaces & Data Models
- `Services/AtomicJsonFileStore.cs`: Single-writer-gated atomic JSON persistence (`.bak.tmp -> .bak`, `.tmp -> primary`, `WriteThrough` + `Flush(true)`, quarantine helper, orphan temp cleanup). Used by `PersistenceService`, `SettingsService`, and (in T4) `TemplatesService`.
- `Models/UserSettings.cs`: Source-generated via `TabDockJsonContext`:
  - `int Version = 1`
  - `AppearanceSettings` (`ThemeMode`: `System|Dark|Light`, `DensityMode`: `Comfortable|Compact`, `ReduceMotionOverride`: `System|On`, `ShowTabIcons`: `true`)
  - `TabBehaviorSettings` (`MiddleClickAction`: `Detach|Close|None`, `ConfirmCloseMultipleTabs`: `true`, `ShowTabCloseButton`: `Always|Hover|Active`)
  - `LayoutPreferences` (`DefaultSplitOrientation`: `Vertical|Horizontal`, `DefaultSplitRatio`: `0.5`, `DividerThicknessDip`: `4`, `PersistSplitLayouts`: `true`)
  - `ShortcutPreferences` (`Dictionary<HotkeyAction, HotkeyGesture?>`)
  - `IntelligencePreferences` (`StartupRestoreMode`: `MetadataOnly`, `AllowTemplateAppLaunch`: `false`, `EnableAutoGroupRules`: `false`)
- `Services/StateSchemaMigrator.cs`: Pure static `MigrateToCurrent(JsonElement root, int sourceVersion) -> PersistedState`, covered by deterministic v1/v2/v3/v99 unit tests.
- `Services/HotkeyService.cs`: Keeps message-only `HwndSource` alive across `ApplyBindings(...)`; diffs added/removed/changed `HotkeyAction` IDs, captures `Marshal.GetLastWin32Error()` immediately on each `RegisterHotKey` failure, and preserves atomic pair rollback for `PreviousTab`/`NextTab`.

## Migration, Rollback & Risk Mitigations
- **Rollback:** `state.v2.pre-upgrade.bak` allows lossless downgrade to v2 binaries; `settings.json` is additive and ignored by older builds.
- **Test contract coupling:** `tests/UnitTests/InteractionSourceContractTests.cs` slices `Views/ContainerWindow.xaml.cs` by method names. Update those source-contract assertions in the same commit as the coordinator extraction so zero behavioral guarantees are weakened.
- **Hygiene:** Remove verified dead commands (`StartRenameCommand`, `FinishRenameCommand`, `CloseGroupCommand`, `CloseRequested` in `ViewModels/GroupViewModel.cs`), fix `CaptureFailureReport.Build` total-failure wording, and move `GroupManager.IsOwnWindow`'s `pid == CurrentProcessId` check outside `_lock`.
