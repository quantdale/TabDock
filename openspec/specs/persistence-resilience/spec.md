# persistence-resilience

## Purpose
Covers robustness of persisted group metadata in `state.json`, including tolerance for malformed entries, unique runtime identifiers, preservation of corrupt or unreadable files, accent-color validation, and the single-instance guard that protects shared persistence files.
## Requirements
### Requirement: One malformed group cannot discard the rest of the restore
`PersistenceService.Load` SHALL tolerate malformed entries in `state.json` on a per-item basis: null group entries are dropped, a null `Tabs` list is treated as empty, and a group that fails to restore does not prevent the remaining groups from restoring.

#### Scenario: A state file with one bad group restores the good ones
- **WHEN** `state.json` contains three groups, one of which is malformed (null entry, null `Tabs`, or otherwise unrestorable)
- **THEN** the two well-formed groups are restored normally, the malformed one is skipped and logged, and the load does not throw

#### Scenario: Damage does not turn the layout into an authoritative empty state
- **WHEN** malformed entries are skipped and no materialized group survives
- **THEN** the file is treated as corrupt under the preservation and backup rules, rather than overriding a recoverable backup with an empty layout
- **AND** an intact empty primary (including valid legacy zero-tab shells) still takes precedence over the backup

#### Scenario: Tab salvage preserves saved active intent
- **WHEN** malformed tabs are omitted from a materialized group
- **THEN** the surviving saved active tab retains selection after compaction; if it was omitted, the next surviving tab is selected or the last surviving tab if there is no next tab

### Requirement: Restored group identifiers are unique
`PersistenceService.Load` SHALL retain every otherwise-restorable group while
replacing an empty or duplicate persisted group ID with a newly generated
unique ID. The replacement SHALL be logged, and the first occurrence of a
valid ID SHALL remain unchanged.

#### Scenario: Duplicate group IDs do not collapse restored groups
- **WHEN** `state.json` contains multiple valid groups with the same ID, or a group with an empty ID
- **THEN** all valid groups are restored, each has a unique non-empty ID, and the later duplicate or empty ID is replaced and logged

### Requirement: A corrupt state file is preserved before being replaced
When `state.json` cannot be deserialized, `PersistenceService` SHALL rename the unreadable file to a collision-safe `state.json.corrupt-<timestamp>` name before returning an empty state, and `Save` SHALL preserve the pre-overwrite file as `state.json.bak`, so a failed load is never silently followed by the evidence being overwritten with empty state.

#### Scenario: A corrupt state file survives the next save
- **WHEN** `state.json` is truncated or otherwise unparseable, TabDock starts, and any state change triggers a save
- **THEN** the original corrupt content still exists on disk under the `.corrupt-<timestamp>` (or `.bak`) name after the save completes

### Requirement: An unreadable existing state file is not overwritten by an empty fallback
When an existing `state.json` cannot be read because of an I/O or access
failure, `PersistenceService.Load` SHALL return an empty restore result for the
current run but mark the load as unsafe. Any later `Save` in that process SHALL
skip replacing the unreadable file with empty state and SHALL log the reason.
Parseable corruption remains handled by the quarantine requirement above.

#### Scenario: A read failure cannot erase potentially valid state
- **WHEN** `state.json` exists but a read/access failure prevents `PersistenceService.Load` from inspecting it, and a state change or exit path later requests a save
- **THEN** the save is skipped, the original unreadable file is not replaced by an empty state, and the failure is logged

### Requirement: A persisted accent color that fails to parse falls back to the default
When a restored group's `AccentColor` string cannot be parsed by `ColorConverter.ConvertFromString`, the restore SHALL substitute the default `#2196F3` instead of propagating the invalid value, so a hand-edited or corrupt color can never produce a fully transparent, non-hit-testable container window.

#### Scenario: An invalid persisted color yields a normal container
- **WHEN** `state.json` contains a group with `"AccentColor": "not-a-color"`
- **THEN** the restored group uses the default accent color and its container renders and hit-tests normally

### Requirement: Only one product-mutating TabDock owner runs at a time
Normal `App.OnStartup` and the mutating `--recover-pending` command SHALL
acquire the same named `Global\TabDock` product-mutation lease. A second
normal or recovery process SHALL log the contention and exit gracefully
instead of sharing `state.json` / `hidden-windows.json` with the first
(last-writer-wins temp-file replacement would silently discard one instance's
groups, double-rescue journaled windows, or race pending-entry retirement).
Read-only diagnostic commands SHALL remain usable without this lease.

#### Scenario: A second mutating owner exits without touching shared state
- **WHEN** TabDock or supervised recovery already owns the product-mutation
  lease and another normal or recovery process is launched
- **THEN** the second process logs the contention and exits without reading or
  writing shared state or pending evidence, and the first owner is unaffected

#### Scenario: Read-only diagnostics remain independent
- **WHEN** TabDock or supervised recovery owns the product-mutation lease
- **THEN** `--version`, `--doctor`, `--pending-recovery`, and
  `--support-bundle` can still perform their existing read-only contract

### Requirement: Primary state classification SHALL control backup recovery
State restore SHALL distinguish missing, valid, supported-legacy, unsupported-future, corrupt, and unreadable primary state. A valid backup SHALL be used only when the primary is missing or has been proven corrupt and safely quarantined/preserved. Unreadable and future-version primary files SHALL remain in place and SHALL block later overwrites.

An absent Version SHALL retain supported legacy-version semantics. A present Version SHALL be a positive 32-bit JSON integer token; strings, null, booleans, objects, arrays, fractional numbers, out-of-range numbers, and nonpositive integers SHALL be classified corrupt without escaping the load boundary as type-conversion exceptions. A representable future integer version SHALL remain unsupported rather than corrupt.

If corruption cannot be preserved or a usable backup cannot be established, subsequent synchronous, asynchronous, emergency, and exit saves SHALL NOT overwrite unresolved primary/backup evidence with empty restored state. Unexpected load failures SHALL also leave later saves protected until an authoritative restore has been established. A successful backup restore SHALL preserve recovered group/tab intent through cleanup saves.

#### Scenario: Malformed primary recovers a valid backup
- **WHEN** `state.json` is malformed, is quarantined successfully, and `state.json.bak` is valid
- **THEN** the backup groups restore and the malformed evidence remains preserved

#### Scenario: An unreadable primary is not replaced by backup or empty state
- **WHEN** reading the primary fails with access/IO error
- **THEN** the backup is not treated as authoritative for this run, later saves are skipped, and the primary remains untouched

#### Scenario: A future version is preserved
- **WHEN** the primary contains a syntactically valid unsupported future schema version
- **THEN** it is reported as unsupported, neither it nor its state is rewritten, and no older backup silently replaces it

#### Scenario: Wrong-type Version cannot destroy a valid backup during cleanup
- **WHEN** the primary Version is each of a string, null, boolean, object, and array, a valid materialized backup exists, and emergency/exit saves follow restore
- **THEN** no type-conversion exception escapes, corrupt input is preserved before fallback, and recovered group/tab intent remains available rather than being replaced with an empty primary and malformed backup

#### Scenario: Invalid numeric versions are corruption
- **WHEN** Version is fractional, nonpositive, or outside the schema-integer range
- **THEN** restore classifies corruption and follows the same preservation and backup rules as malformed JSON

#### Scenario: Preservation failure blocks later saves
- **WHEN** malformed primary evidence cannot be quarantined or preserved and cleanup requests a save
- **THEN** the primary and existing backup remain unchanged and the failure is reported without an empty-state replacement

#### Scenario: Missing Version retains legacy compatibility
- **WHEN** an otherwise supported state file has no Version property
- **THEN** it restores under the supported legacy rules and retains its materialized metadata on the next save

### Requirement: Supported older state SHALL migrate explicitly
The current schema version SHALL be explicit; supported older versions SHALL
migrate in memory and future versions SHALL never be silently downgraded.

#### Scenario: Version one survives the first save without field loss
- **WHEN** a version-one fixture loads and a later save occurs
- **THEN** it is written as the current version with all supported group/tab fields preserved

### Requirement: Unmaterialized empty groups SHALL NOT accumulate
Fresh group shells with neither live members nor persisted tab metadata SHALL
not be written to `state.json`. Valid legacy records with no tabs SHALL be
skipped during restore, while groups containing persisted tab metadata SHALL
remain recoverable as empty-at-runtime layout intent.

#### Scenario: A fresh empty shell is omitted from a save
- **WHEN** a save contains a new empty group and a group with persisted tab metadata
- **THEN** only the materialized group is written

#### Scenario: A legacy empty record is ignored without dropping a sibling
- **WHEN** a valid state contains one zero-tab group and one group with a persisted tab
- **THEN** the zero-tab group is not restored and the materialized group is restored

### Requirement: The persistence backup SHALL be staged durably before primary replacement
`PersistenceService.CommitJson` SHALL treat the backup as a staged
sub-transaction of the save: when the primary exists, the next backup SHALL be
built by reading the primary once, durably flushing a candidate at a temporary
path, and atomically installing that candidate over `state.json.bak`. The
previous backup SHALL remain intact until the atomic install instant, and a
failure while constructing, flushing, or installing the backup candidate SHALL
leave both the previous backup and the primary untouched, SHALL log the
failure, and SHALL NOT advance the saved-content marker. When no primary
exists the backup stage SHALL be skipped so an existing valid backup is never
destroyed merely because the primary is absent. The single-writer gate,
latest-wins generation gate, unchanged-save optimization, and all load-side
classification/quarantine rules are unaffected.

#### Scenario: A failed backup candidate write preserves the previous backup
- **WHEN** writing or flushing the `state.json.bak.tmp` candidate fails during a save
- **THEN** `state.json.bak` still contains its previous content, `state.json` is untouched, the failure is logged, and a subsequent save succeeds and produces a fresh coherent backup

#### Scenario: A failed backup install preserves the previous backup
- **WHEN** the atomic replacement of `state.json.bak` fails
- **THEN** the primary is untouched and the previous backup remains usable whenever filesystem semantics permit

#### Scenario: A missing primary does not destroy the backup
- **WHEN** a save runs while `state.json` does not exist and a valid `state.json.bak` exists
- **THEN** the existing backup is preserved and the new primary is written normally

#### Scenario: A crash after the backup stage but before primary installation loses no state
- **WHEN** the process dies after the backup was installed but before the primary replacement completed
- **THEN** the primary still contains its previous content, the backup contains a copy of that same previous content, and no valid state was lost

#### Scenario: Stale temporary artifacts never become authoritative
- **WHEN** an interrupted save leaves `state.json.tmp` or `state.json.bak.tmp` behind and the application later loads or saves
- **THEN** load classification reads only `state.json` and `state.json.bak`, the next save truncates and reuses the temporary paths, and no temporary artifact is ever treated as durable state

#### Scenario: Backup staging failure is recoverable by retry
- **WHEN** any backup-stage boundary fails once and the fault is removed
- **THEN** the next save completes the full transaction (backup installed, primary installed) without requiring a restart

### Requirement: Latest admitted save intent SHALL survive unchanged-content optimization
Every admitted immutable save snapshot SHALL participate in request ordering even when it equals the last completed disk content. After admitted writes settle successfully, the primary SHALL contain the latest requested snapshot, including when an older different snapshot was queued or already committing. An unchanged optimization SHALL skip I/O only when no earlier admitted work can leave different final content. Synchronous safety saves SHALL return only after their request has passed the serialized durability decision; async settlement SHALL observe the latest admitted request. Failed writes SHALL preserve complete evidence and remain retryable rather than being marked saved on enqueue.

#### Scenario: A synchronous return to A supersedes an in-flight B
- **WHEN** A is durably saved, async B is held inside its write transaction, and a newer synchronous A is requested before B finishes
- **THEN** after the writer gate is released and the synchronous save returns, the primary contains A rather than B

#### Scenario: An asynchronous return to A supersedes an in-flight B
- **WHEN** A is durably saved, async B is held in flight, and a newer async A is requested
- **THEN** awaiting the latest admitted settlement after release leaves A on disk

#### Scenario: Idle unchanged state performs no replacement transaction
- **WHEN** A is already durably saved and no different write can remain in flight when A is requested again
- **THEN** the completed primary/backup set remains unchanged without a redundant replacement transaction

#### Scenario: The latest snapshot remains retryable after failure
- **WHEN** the final admitted write fails at a staged backup or primary boundary and the same snapshot is requested after the fault is removed
- **THEN** prior evidence remains complete during failure and the retry durably installs the requested state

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

### Requirement: State schema SHALL migrate v1 and v2 files to v3 in memory with one-shot pre-upgrade backup
`PersistenceService` SHALL upgrade `state.json` to schema version 3 using a pure `StateSchemaMigrator` supporting in-memory v1→v2→v3 migration. Additive v3 fields (`PersistedTab.TabId`, `IsPinned`, `WindowClass`, `MatchTitleHint`, `TemplateSlotId`; `PersistedGroup.TemplateId`, `Layout`, `LastActiveUtc`) SHALL default safely when migrating from v1/v2. Before the first v3 write replaces an existing v2 file, `PersistenceService` SHALL create a bounded one-shot `state.v2.pre-upgrade.bak` copy. Files with `Version > 3` SHALL continue to fail closed without overwriting.

#### Scenario: Existing v2 state migrates losslessly to v3 in memory
- **WHEN** TabDock loads a valid v2 `state.json`
- **THEN** all groups, accents, active indices, and persisted tabs load identically, missing `TabId`s are synthesized deterministically, and disk is not mutated during `Load()`

#### Scenario: First v3 save over an existing v2 file writes a one-shot backup
- **WHEN** a session that loaded a v2 `state.json` performs its first durable v3 save
- **THEN** the original v2 bytes are preserved in `state.v2.pre-upgrade.bak` before `state.json` is atomically replaced with v3

