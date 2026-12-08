## ADDED Requirements

### Requirement: Populating a restored group SHALL retire stale persisted tab placeholders
When live windows are captured into a restored group that previously held `PersistedTabs`, `GroupManager` SHALL clear `PersistedTabs` and reset `PersistedActiveIndex` so subsequent release or closure of those live windows cannot resurrect obsolete pre-restart metadata or leave phantom empty groups persisted.

#### Scenario: Repopulating and emptying a restored group does not resurrect old tabs
- **WHEN** a group restored with persisted tabs `[A, B]` captures live window `C` and the user later releases `C`
- **THEN** `Group.PersistedTabs` is empty and saving state does not resurrect `[A, B]`

### Requirement: Group close and session teardown SHALL batch durable state saves
`GroupManager.CloseGroup` SHALL release all members with `requestSave: false` and issue a single durable `state.json` save after the loop. `App.Application_SessionEnding` followed by `Application_Exit` SHALL avoid redundant duplicate durable saves once teardown has persisted layout intent.

#### Scenario: Closing a populated group performs one durable state commit
- **WHEN** `GroupManager.CloseGroup` closes a workspace containing 5 captured tabs
- **THEN** `PersistenceService` performs exactly one durable `state.json` write

### Requirement: Transient save I/O errors SHALL NOT permanently disable session persistence, and partial salvage SHALL quarantine evidence
`PersistenceService._stateLoadFailed` SHALL be `volatile` and latched only for load-time unreadable/unsupported/directory failures, never for transient save-time I/O errors. When `TryReadStateFile` salvages valid groups from a partially corrupt file, it SHALL preserve a quarantine copy of the raw damaged bytes before returning salvaged state. Failed `CommitJson` writes SHALL perform best-effort cleanup of orphan `.tmp` / `.bak.tmp` files.

#### Scenario: Single transient AV lock during save does not break later saves
- **WHEN** a save encounters a transient `IOException` classifying `state.json` as unreadable after a healthy load
- **THEN** that save is skipped and logged, and subsequent saves succeed once the transient lock clears

#### Scenario: Partial salvage preserves raw damaged evidence
- **WHEN** `state.json` contains one valid group and one malformed group record
- **THEN** `TryReadStateFile` copies the raw bytes to a quarantine file before returning the salvaged group
