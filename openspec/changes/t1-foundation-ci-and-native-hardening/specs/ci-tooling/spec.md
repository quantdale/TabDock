## MODIFIED Requirements

### Requirement: Hosted OpenSpec validation SHALL use a reviewed lifecycle policy

The hosted build SHALL install the repository-owned exact `@fission-ai/openspec` version locked in `tools/openspec/package-lock.json` (with every resolved `cross-spawn` 7.x instance at `>= 7.1.1` or another verified compatible patched version) with lifecycle scripts disabled unless a reviewed package-specific requirement proves a script is necessary. The workflow SHALL not globally approve arbitrary npm scripts or suppress installation stderr. The validation command SHALL still run successfully under that policy.

#### Scenario: The pinned CLI validates with scripts disabled

- **WHEN** CI installs the repository-pinned `@fission-ai/openspec` package using `--ignore-scripts`
- **THEN** `openspec --version` SHALL report the locked version from `tools/openspec/package-lock.json` and `openspec validate --all --no-interactive` SHALL pass

#### Scenario: An optional completion postinstall is not approved broadly

- **WHEN** the pinned package's postinstall only offers an opt-in shell completion hint
- **THEN** CI SHALL keep lifecycle scripts disabled rather than enabling all pending scripts or adding a global ignore-scripts override

### Requirement: OpenSpec validation uses repository-owned locked tooling

Local and hosted validation SHALL use the repository-owned exact `@fission-ai/openspec` dependency and resolved dependency tree from `tools/openspec/package-lock.json` (with all resolved `cross-spawn` 7.x instances verified at `>= 7.1.1` or another compatible patched version). Installation SHALL use `npm ci --ignore-scripts`; validation SHALL invoke the local binary and SHALL not require a globally installed OpenSpec CLI.

#### Scenario: Clean locked install validates

- **WHEN** a clean environment runs `npm ci --ignore-scripts` in `tools/openspec`
- **THEN** the local CLI reports the locked version from `tools/openspec/package-lock.json`, `npm ls cross-spawn --all` confirms no unpatched `cross-spawn` 7.x `< 7.1.1` remains, and `openspec validate --all --no-interactive` passes

#### Scenario: Lifecycle scripts remain disabled

- **WHEN** CI installs the repository tooling
- **THEN** arbitrary npm lifecycle scripts are not enabled or globally approved

### Requirement: Every hosted OpenSpec install SHALL use the repository-owned pin

Any GitHub Actions workflow under `.github/workflows/` that installs or invokes OpenSpec, including generated Copilot or coding-agent setup jobs, SHALL install the repository-owned exact `@fission-ai/openspec` dependency from `tools/openspec` using `npm ci --ignore-scripts` (or an equivalent locked, scripts-disabled install of that exact version) and SHALL invoke that local binary. A workflow SHALL NOT run `npm install -g @fission-ai/openspec` or any other unpinned/global OpenSpec install. A generated setup workflow is not exempt from this rule.

#### Scenario: Generated Copilot setup cannot install a floating CLI

- **WHEN** a Copilot or coding-agent setup workflow is present under `.github/workflows/`
- **THEN** it does not contain `npm install -g @fission-ai/openspec` or an unpinned OpenSpec package spec, and any OpenSpec it runs reports the locked version from the repository lockfile

#### Scenario: Hosted build remains the existing pinned path

- **WHEN** `build.yml` installs OpenSpec
- **THEN** it still uses `tools/openspec` + `npm ci --ignore-scripts` and does not switch to a global install

## ADDED Requirements

### Requirement: Repository CI SHALL enforce supply-chain, storage-safety, config-drift, and bundle-privacy gates
The canonical validation script (`scripts/validate.ps1 -Ci`) and `.github/workflows/build.yml` SHALL verify that the resolved `tools/openspec` dependency tree contains zero known vulnerabilities (`npm audit --include=dev --audit-level=low` exit 0, with every resolved `cross-spawn` 7.x instance `>= 7.1.1` or another verified compatible patched version), execute `scripts/tests/ValidationStorageSafety.Tests.ps1` and `scripts/sync-agent-configs.ps1 -Check` as CI gates, validate `logical-status.json` and absence of `$env:COMPUTERNAME` in `Assert-SupportBundlePrivacy`, avoid redundant solution/project restores, and maintain Windows PowerShell 5.1 parse compatibility in `scripts/release-qualify.ps1`.

#### Scenario: OpenSpec dev-dependency audit passes with verified patched cross-spawn
- **WHEN** `scripts/validate.ps1 -Configuration Release -Ci -Publish` runs `npm audit --include=dev --audit-level=low` in `tools/openspec/`
- **THEN** the audit exits zero with zero reported vulnerabilities, every resolved `cross-spawn` 7.x instance in `package-lock.json` is `>= 7.1.1`, and `openspec validate --all --strict --no-interactive` passes

#### Scenario: Storage-safety and agent-config drift checks run in hosted CI
- **WHEN** `.github/workflows/build.yml` executes on a pull request or push to `main`
- **THEN** it executes `scripts/tests/ValidationStorageSafety.Tests.ps1` and `scripts/sync-agent-configs.ps1 -Check` and fails the build if either reports a failure or drift

#### Scenario: Support-bundle privacy smoke validates logical-status and machine name redaction
- **WHEN** `Assert-SupportBundlePrivacy` inspects the exported support ZIP
- **THEN** it requires `logical-status.json` among mandatory entries and fails if `$env:COMPUTERNAME` appears unredacted in any entry
