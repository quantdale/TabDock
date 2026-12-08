## ADDED Requirements

### Requirement: State schema SHALL migrate v1 and v2 files to v3 in memory with one-shot pre-upgrade backup
`PersistenceService` SHALL upgrade `state.json` to schema version 3 using a pure `StateSchemaMigrator` supporting in-memory v1→v2→v3 migration. Additive v3 fields (`PersistedTab.TabId`, `IsPinned`, `WindowClass`, `MatchTitleHint`, `TemplateSlotId`; `PersistedGroup.TemplateId`, `Layout`, `LastActiveUtc`) SHALL default safely when migrating from v1/v2. Before the first v3 write replaces an existing v2 file, `PersistenceService` SHALL create a bounded one-shot `state.v2.pre-upgrade.bak` copy. Files with `Version > 3` SHALL continue to fail closed without overwriting.

#### Scenario: Existing v2 state migrates losslessly to v3 in memory
- **WHEN** TabDock loads a valid v2 `state.json`
- **THEN** all groups, accents, active indices, and persisted tabs load identically, missing `TabId`s are synthesized deterministically, and disk is not mutated during `Load()`

#### Scenario: First v3 save over an existing v2 file writes a one-shot backup
- **WHEN** a session that loaded a v2 `state.json` performs its first durable v3 save
- **THEN** the original v2 bytes are preserved in `state.v2.pre-upgrade.bak` before `state.json` is atomically replaced with v3
