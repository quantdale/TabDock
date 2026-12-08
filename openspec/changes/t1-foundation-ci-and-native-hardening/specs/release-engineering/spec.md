## MODIFIED Requirements

### Requirement: Windows compatibility is a production evidence gate
Because TabDock's authoritative `<Version>` advertises supported Windows 10 editions and Windows 11 x64, production publication SHALL require `windowsCompatibility` evidence with PASS entries for both a real supported Windows 10 x64 system and a real Windows 11 x64 system, each recording the OS build, operator, ISO-8601 completion time, the `--selftest-native-abi` evidence, exact candidate identity, and a verified qualification-bundle reference. Compatibility evidence SHALL state `syntheticTopology=false` and SHALL not be replay-only or deterministic-simulation evidence. Missing, malformed, mismatched, `FAIL`, blocked, synthetic, or non-candidate-bound reports SHALL block production publication. Windows 10 evidence SHALL NOT be fabricated; removing the Windows 10 support claim is an explicit product decision, never a silent gate-simplification.

#### Scenario: Windows 10 remains unproven
- **WHEN** a production release is requested without real Windows 10 x64 PASS evidence, native ABI evidence, and an exact candidate-bound bundle
- **THEN** publication is refused

#### Scenario: Synthetic compatibility evidence is submitted
- **WHEN** a Windows compatibility report contains `syntheticTopology=true`, replay provenance, or a candidate hash different from the final candidate
- **THEN** the compatibility gate is rejected and remains blocked

## ADDED Requirements

### Requirement: Release workflows, runbooks, and specs SHALL reflect shipped behavior and complete schema-3 evidence contracts
`.github/workflows/publish-release.yml` SHALL NOT emit stale known limitations superseded by shipped `presentation-integrity` drift reconciliation. `docs/release/final-smoke.md` and `docs/release/mixed-dpi-qualification.md` SHALL document complete schema-3 `release-external-evidence.json` templates accepted by `Test-ExternalEvidenceFile -RequireQualificationBundle`. Repository documentation SHALL reference the authoritative `.NET 10` build paths, `virtual-topology-lab-2026-08-24-v2`, and `ScenarioCatalog.cs` rather than historical `net8.0-windows`, `v1`, or manual switch instructions.

#### Scenario: Operator runbook schema-3 templates pass Test-ExternalEvidenceFile structure checks
- **WHEN** an operator populates the schema-3 template from `docs/release/final-smoke.md` or `docs/release/mixed-dpi-qualification.md`
- **THEN** all required schema-3 fields (`qualificationBundle`, `observedTopology`, `machineReport`, hashes) are present and accepted by `scripts/release-tooling.ps1`
