# qualification-control-plane

## Purpose

Provides one typed, portable, fail-closed evidence control plane for
ValidationDriver qualification and release-candidate decisions, from scenario
planning through offline verification and independent-machine import.
## Requirements
### Requirement: Scenario qualification SHALL have one canonical catalog

Every dispatchable ValidationDriver scenario SHALL be represented exactly once
in a versioned catalog entry containing its stable ID, dispatch identifier,
shard, execution class, guest family, required applications or browsers,
interactive/input requirements, topology requirements, supervision and
destructive-state classification, expected runtime budget, default inclusion
policy, and release-evidence eligibility. CLI listing and validation,
capability preflight, shard projection, documentation contracts, and
orchestration SHALL be derived from that catalog.

#### Scenario: An unregistered dispatch handler fails closed

- **WHEN** a dispatchable scenario has no catalog entry or a catalog entry has
  no resolvable handler
- **THEN** startup validation returns `FAIL_HARNESS` and the scenario cannot run
  or contribute evidence

#### Scenario: A scenario cannot belong to incompatible shards

- **WHEN** catalog validation finds duplicate IDs, incompatible shard
  assignments, an unknown shard, or a shard over its declared runtime/count
  budget
- **THEN** catalog validation fails before any TabDock or guest process is
  launched

### Requirement: Qualification manifests SHALL form a verified hierarchy

A direct scenario or shard run SHALL emit a versioned child manifest in an
isolated artifact directory. An `all` invocation SHALL create a distinct
parent run identity and manifest that imports every attempted child manifest,
verifies schema, run kind, candidate commit and executable hashes, driver
identity, shard identity, timestamps, outcomes, artifact existence, catalog
generation, exact scenario membership, and visual/performance evidence when
declared. The parent SHALL record aggregate outcome counts, capability
observations, first-attempt-authoritative rerun lineage, child-manifest hashes,
and relative links to result, JUnit, timeline, visual manifest, review, and
resource artifacts.

When a child emits visual evidence, the hierarchy SHALL index the visual
manifest and every required retained/derived artifact by normalized relative
path and SHA-256, verify candidate/run/scenario/attempt continuity, preserve
explicit unavailable and derived-failure records, and retain packet/result
hashes and visual verdict separately from native outcome. When a child emits
performance evidence, the hierarchy SHALL retain mode, sample/distribution
summary, selected budgets, resource comparison, and synthetic/physical
classification.

Historical child/parent manifests that predate visual or performance evidence
SHALL remain valid under their original supported schema. New manifests SHALL
never infer visual/performance evidence or review from absence.

#### Scenario: A valid full hierarchy is aggregated

- **WHEN** every declared child manifest and linked artifact passes its
  schema/hash/path/identity checks
- **THEN** the parent contains each shard and scenario/attempt exactly once,
  preserves blocked/skipped/flaky outcomes, retains visual verdicts and
  measured-resource dimensions separately, and derives counts from imported
  evidence

#### Scenario: A child declares visual evidence

- **WHEN** a child manifest declares a visual-manifest artifact
- **THEN** parent import verifies the visual-manifest path/hash and its declared
  candidate/run/scenario/attempt identity before accepting the child evidence

#### Scenario: A visual review is present

- **WHEN** a child contains a visual-review packet/result
- **THEN** the hierarchy retains the packet/result hashes and
  `VISUAL_OK`/`VISUAL_SUSPECT`/`VISUAL_DEFECT`/
  `REVIEW_UNAVAILABLE` dimension separately from the canonical scenario
  outcome

#### Scenario: A visual artifact or performance record is stale

- **WHEN** a child visual/resource artifact is missing, malformed, duplicated,
  path-escaping, tampered, stale, or bound to another candidate/run/attempt
- **THEN** parent import records `FAIL_HARNESS` or the declared gate's non-pass
  result and never infers success from process completion

#### Scenario: Historical hierarchy contains no visual fields

- **WHEN** a supported historical child/parent manifest has no visual or
  performance section
- **THEN** it remains verifiable under its declared schema and no visual,
  packet, review, or resource PASS is synthesized

#### Scenario: A child exit code disagrees with its manifest

- **WHEN** a child process exits with a result that disagrees with its verified
  child manifest
- **THEN** the parent records `FAIL_HARNESS` for that shard and the parent run
  cannot be release PASS

#### Scenario: A partial or tampered `all` run is imported

- **WHEN** a child manifest is missing, malformed, stale, duplicated, tampered,
  assigned to the wrong shard, bound to another candidate, or absent after
  timeout/cancellation
- **THEN** the parent records `FAIL_HARNESS` and never infers success from
  process completion alone

### Requirement: Qualification bundles SHALL be portable and offline-verifiable

A qualification bundle SHALL bind a source commit, semantic version, exact
candidate executable hash, driver hash, catalog/schema generations,
run-manifest hashes, timestamps, privacy-safe OS/environment classification,
capability observations, outcome counts, and an artifact index of normalized
relative paths. An offline verifier SHALL validate all hashes, paths, required
artifacts, schema versions, candidate/source consistency, outcome summaries,
and bundle invariants without launching TabDock, a guest, a model, or trusting
console output.

When visual evidence is declared, the artifact index SHALL include each visual
manifest, required retained raw PNG/contact-sheet artifact, derived-failure
record, and visual-review packet/result. Verification SHALL re-hash visual
bytes and validate strict required collections, packet-to-image bindings,
review-result-to-packet/image bindings, manifest packet links,
candidate/run/scenario/attempt continuity, privacy classes, and the rule that
unacknowledged required or derived visual failures cannot claim PASS. When
performance evidence is declared, the index SHALL include the measurement
report and selected budget/provenance record.

A bundle SHALL NOT silently include unrestricted desktop imagery merely because
visual evidence exists. Portable inclusion follows the explicit visual
privacy/retention policy. Historical bundles without visual fields remain
valid under their original schema and do not synthesize visual evidence.

#### Scenario: Evidence bytes are modified after capture

- **WHEN** a referenced manifest, result, JUnit, timeline, visual PNG,
  contact-sheet, review packet/result, measurement report, or driver artifact
  changes or is removed
- **THEN** offline verification fails and identifies the relative artifact and
  violated hash/existence contract

#### Scenario: A reviewed screenshot no longer matches the result

- **WHEN** a visual-review result references a packet/image hash whose bytes in
  the bundle differ from the reviewed evidence
- **THEN** offline verification rejects the review and the bundle cannot claim
  the associated visual-review gate

#### Scenario: An unsafe or duplicate path is supplied

- **WHEN** an artifact index contains an absolute path, traversal segment,
  duplicate path, or path that resolves outside the bundle root
- **THEN** verification fails before accepting the artifact as evidence

#### Scenario: An unsafe bundle path is supplied

- **WHEN** an artifact index contains an absolute path, traversal segment,
  duplicate path, or path that resolves outside the bundle root
- **THEN** offline verification fails before reading or accepting the artifact
  as qualification evidence

#### Scenario: Win32 aliases and filesystem redirection cannot escape portable paths

- **WHEN** an artifact path names an alternate data stream, reserved device (including superscript-digit COM/LPT aliases), trimmed-name alias, or an existing junction/symlink component beneath the bundle root
- **THEN** PowerShell offline verification, child-manifest import, and the driver's visual path policy reject it before reading or accepting the artifact

#### Scenario: Child evidence cannot be read

- **WHEN** a child manifest or indexed artifact is locked, missing, or unreadable
- **THEN** import returns a structured `FAIL_HARNESS` result rather than throwing out of the parent aggregation
- **AND** the child manifest hash binds the same byte snapshot that is parsed

#### Scenario: A staging destination redirects writes

- **WHEN** an existing junction/symlink redirects an imported evidence destination outside the candidate or handoff root
- **THEN** merge refuses before creating directories or copying evidence through that destination
- **AND** candidate bytes and the redirected directory remain unchanged

#### Scenario: An unsupported bundle schema is supplied

- **WHEN** the bundle uses a future schema or a schema outside the explicitly
  accepted migration window
- **THEN** verification returns a deterministic unsupported-schema failure
  rather than partially accepting the bundle
#### Scenario: A visual review packet/result is stale

- **WHEN** packet/result hashes, strict collections, image bindings, derived
  failure acknowledgements, candidate/run/attempt identity, or manifest links
  disagree
- **THEN** offline verification rejects the visual review and the related gate
  cannot claim PASS

#### Scenario: Historical bundle contains no visual evidence

- **WHEN** a supported historical qualification bundle predates visual and
  performance schemas
- **THEN** it remains verifiable under its declared historical schema and no
  visual/performance PASS is synthesized

### Requirement: Qualification planning and remote evidence import SHALL be defensive

The driver SHALL provide a no-input planning mode that explains catalog
scenarios required for a requested gate and classifies each as runnable,
blocked, skipped, or optional from a privacy-safe capability snapshot.
Independent-machine reports SHALL be structured, candidate-bound,
hash-verifiable, and importable without executing returned scripts or
binaries; imported evidence SHALL retain its machine identity and
synthetic/physical classification.

Planning SHALL report the declared visual-evidence mode, packet/review
requiredness, performance measurement mode/budget availability, and whether
the current environment can collect approved scopes and resource signals.
Planning SHALL not invoke a model, launch applications, capture the desktop, or
claim that a measured budget or supervised visual acceptance exists.

#### Scenario: A remote report contains untrusted visual/resource evidence

- **WHEN** an imported report contains malformed fields, candidate/source/hash
  mismatch, unsupported environment, future timestamp, executable/script
  content, path/privacy violation, or invalid visual/performance binding
- **THEN** import fails closed and no external release gate changes

#### Scenario: Stale qualification tooling is not bound to a retained candidate

- **WHEN** a clean candidate checkout has ignored build output from a different source commit or missing companion files
- **THEN** the bridge builds matching tooling or refuses prebuilt tooling whose managed assembly source stamp or runtime file set does not match, without replacing the retained candidate

#### Scenario: A portable machine package plans without a source checkout

- **WHEN** the packaged driver runs on a Windows machine without a TabDock checkout
- **THEN** planning uses the package's explicit candidate and driver identities and rejects a mismatched plan before scenario execution
- **AND** the machine report summarizes native monitor observations only for a physical run, or the actual virtual topology lab for a deterministic run

#### Scenario: Planning runs without input

- **WHEN** a visual/performance plan is requested
- **THEN** it emits policy/capability/budget blocks without starting TabDock,
  sending input, recording the desktop, sampling a process, or invoking a
  multimodal reviewer

#### Scenario: Remote report includes restricted visual imagery without policy

- **WHEN** a returned package contains real-app/desktop-restricted screenshots
  that the originating package/run policy did not authorize
- **THEN** import rejects those artifacts and the related visual gate remains
  non-pass

#### Scenario: A second machine returns an untrusted report

- **WHEN** an imported report contains malformed fields, a candidate/source/hash
  mismatch, an unsupported OS classification, a future timestamp, or
  executable/script content
- **THEN** import fails closed and no external release gate is changed

#### Scenario: Planning runs on an unsafe desktop

- **WHEN** planning is requested without sending input
- **THEN** it emits a machine-readable plan with capability blocks and never
  starts TabDock, a guest, or a physical scenario

### Requirement: Portable topology evidence SHALL bind monitor geometry and physical classification

Topology evidence SHALL index virtual-screen geometry, monitor/work rectangles,
primary identity, effective DPI/scale, relative placement, candidate/run/attempt
identity, and explicit synthetic/physical classification. Offline verification
SHALL reject missing, stale, contradictory, or candidate-mismatched topology
records.

A physical gate SHALL reject synthetic topology, visual packets bound to another
snapshot, or results whose physical topology/DPI capability was not proven
before input.

#### Scenario: Physical transfer bundle has matching topology evidence
- **WHEN** a child declares physical mixed-DPI transfer
- **THEN** verifier matches child, visual evidence, and before/after topology snapshots to the same candidate/run/scenario/attempt

#### Scenario: Synthetic topology is relabeled
- **WHEN** a bundle uses synthetic topology for physical mixed-DPI/title/transfer
- **THEN** verification fails closed

### Requirement: Real-app planning SHALL be defensive and capability-derived

The driver SHALL provide a no-input planning mode that explains real-app catalog scenarios required for the gate and classifies each as runnable/blocked/skipped/optional from the privacy-safe application/topology snapshot. Capability discovery SHALL run before state isolation, process launch, or input. Every scenario SHALL declare the `RequiresInteractiveSession`, `InputRequirement`, `RequiresSupervision`, `DestructiveState`, `GuestFamily`, and `RequiredApplications`/`RequiredBrowsers` that the catalog already carries; `chrome-normal`/`edge-normal`/`brave-normal`/`notepad-broker`/`wt` SHALL be the only real-app families, and an unregistered real app SHALL fail closed as `FAIL_HARNESS`.

#### Scenario: Real-app planning runs without input
- **WHEN** `plan realApp` or `plan all` is requested
- **THEN** it emits policy/capability/lease blocks without starting TabDock, sending input, capturing, or invoking a reviewer

### Requirement: Real-app qualification manifests SHALL be verifiable

Child/shard manifests for real-app cells SHALL carry candidate/executable/driver SHA, catalog generation, HWND/process-start identity, run-owned/adopted, lease/topology, artifactIndex paths/hashes, and visual-privacy facts. Parent aggregation SHALL verify shard identity, outcome, artifact existence, and first-attempt lineage; a missing or tampered child SHALL be `FAIL_HARNESS`.

#### Scenario: Real-app child manifest is stale
- **WHEN** a `browser-fullscreen-contained` child manifest names a different candidate or its packet hash differs from bytes on disk
- **THEN** parent/import verification rejects it and the release gate cannot claim `PASS`

