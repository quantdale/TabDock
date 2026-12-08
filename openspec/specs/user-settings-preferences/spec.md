# user-settings-preferences Specification

## Purpose
TBD - created by archiving change t2-architecture-settings-and-hotkey-foundation. Update Purpose after archive.
## Requirements
### Requirement: User preferences SHALL persist in a versioned, storage-isolated settings.json file
TabDock SHALL store user preferences in `settings.json` inside `ProductStorage.Current.EffectiveDirectory`, registered as `"settings"` in `ProductStorage.StorageRoles` alongside `"templates"`. Serialization SHALL use source-generated `System.Text.Json` (`Models/UserSettings.cs`, `Version = 1`) via the shared `AtomicJsonFileStore` (`WriteThrough` + `Flush(true)` + `.bak.tmp`/`.tmp` replacement) with conservative defaults (`Theme = System`, `Density = Comfortable`, `MiddleClickAction = Detach`, `DefaultSplitRatio = 0.5`, `StartupRestoreMode = MetadataOnly`, `AllowTemplateAppLaunch = false`, `EnableAutoGroupRules = false`).

#### Scenario: Missing settings file initializes safe defaults without crashing
- **WHEN** TabDock starts in a clean profile with no `settings.json`
- **THEN** `SettingsService` loads default `UserSettings` in memory without creating invalid state or altering existing workspace behavior

#### Scenario: Future settings schema version is preserved and blocks overwrites
- **WHEN** `settings.json` contains `Version > CurrentVersion`
- **THEN** `SettingsService` refuses to overwrite the file, runs in memory with safe defaults, and reports the unsupported schema version in `--doctor`

#### Scenario: Corrupt settings file is quarantined and falls back safely
- **WHEN** `settings.json` contains malformed JSON
- **THEN** `SettingsService` quarantines the corrupt file to `settings.json.corrupt.<timestamp>`, restores from `.bak` if valid or falls back to safe defaults, and allows subsequent explicit user saves

### Requirement: Settings changes SHALL propagate live without restarting TabDock
`SettingsService` SHALL expose `UserSettings Current` and a `SettingsChanged` event so appearance, shortcut, tab, layout, and opt-in intelligence consumers react live without requiring an application restart.

#### Scenario: Updating a preference persists atomically and notifies subscribers
- **WHEN** a caller updates a setting through `SettingsService.Update(...)`
- **THEN** the new `settings.json` is committed atomically and `SettingsChanged` fires with the updated snapshot

