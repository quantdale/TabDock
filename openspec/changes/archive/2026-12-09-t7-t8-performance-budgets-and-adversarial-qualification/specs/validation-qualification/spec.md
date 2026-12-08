## ADDED Requirements

### Requirement: Seeded stateful model-based tests SHALL verify orchestration invariants across randomized operation sequences
`tests/UnitTests/StatefulOrchestrationModelTests.cs` SHALL execute deterministic seeded randomized sequences of workspace creation/deletion, capture/release, pinning, cross-workspace transfer, 2/3/4-pane composite create/suspend/resume/resize/swap, external destroy/hide/minimize/drift events, topology changes, and crash-journal rescue against an abstract reference oracle. On any invariant violation (duplicate ownership, lost hidden window, wrong visibility, leaked provenance, or guest termination), the test SHALL output the exact seed and minimal operation trace.

#### Scenario: Seeded randomized orchestration sweep upholds all invariants
- **WHEN** `StatefulOrchestrationModelTests` runs 500+ seeded operation sequences across group, layout, WinEvent, and crash-rescue seams
- **THEN** every sequence preserves single-owner uniqueness, exact expected visibility, journal consistency, and zero unintended guest process termination

### Requirement: QA tooling SHALL include Firefox and preserve honest external qualification boundaries
`scripts/qa-split.ps1` SHALL accept `Firefox` in its `-Browser` parameter alongside `Edge`, `Brave`, `Chrome`, and `All`. Real-app compatibility and physical mixed-DPI/OS/signing gates SHALL continue reporting `BLOCKED_SUPERVISED`, `BLOCKED_ENVIRONMENT`, or `BLOCKED_EXTERNAL` whenever physical hardware, supervision, or HSM signing prerequisites are absent.

#### Scenario: qa-split.ps1 dispatches Firefox browser shard cleanly
- **WHEN** an operator runs `scripts/qa-split.ps1 -Tier browser -Browser Firefox` in a supervised session
- **THEN** the script validates the `Firefox` option and invokes the `firefox-normal` catalog scenarios
