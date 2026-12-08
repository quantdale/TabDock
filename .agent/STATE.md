# TabDock agent state

## 2026-12-08 product evolution Phase B — Gate A approved (`plan-rev-2026-12-08-phase-a-r2`), T1 (`PR-1`) qualified locally and entering PR review

Gate A approved `2026-12-08` on baseline `bbefa430a3e7f9f08dc64e4bdd1cdbd41b4ab91a` for all 7 OpenSpec changes (`plan-rev-2026-12-08-phase-a-r2`, see [MASTER_PLAN.md](plans/MASTER_PLAN.md)). Campaign **T1 (`t1-foundation-ci-and-native-hardening`, archived as `2026-12-08-t1-foundation-ci-and-native-hardening`)** completed all local implementation, OpenSpec sync/archive, and canonical Release qualification on `feat/t1-foundation-ci-and-native-hardening`: `validate.ps1 -Configuration Release -Ci -Publish` PASS (`1,144/1,144` xUnit, `0` compiler warnings, `0` NuGet/npm vulnerabilities, `cross-spawn@7.1.2` override for `F-001`, synthetic resource stability PASS, support-bundle privacy PASS), `release-tooling-tests.ps1` (`190/190` PASS), `ValidationStorageSafety.Tests.ps1` (`24/24` PASS), `ValidationDriver --selftest all` (`211/211` PASS), `sync-agent-configs.ps1 -Check` (`142` files, `0` differences), and `openspec validate --all --strict --no-interactive` (`45/45` PASS). Next: hosted CI + mandatory `@codex review` on PR-1 -> merge to `main` -> Campaign **T2 (`PR-2`)**. Session-cached `.NET 10.0.404` SDK used strictly via process-local `PATH`. External physical desktop, Windows 10/11 independent-machine, and DigiCert HSM signing/publication gates remain external.

## 2026-11-23 successor hardening — local work complete

See the [campaign plan and evidence](plans/successor-hardening-2026-11-23.md). Migrated the self-contained artifact to .NET 10 LTS, fixed persistence salvage and inline search discoverability, and repaired portable qualification planning, tooling provenance and evidence privacy. Release/Debug passed 1,115 tests; native-free driver passed 211; release tooling passed 190; storage safety passed 24. Same-host unsigned candidate export/run/import passed with synthetic topology; the physical gate rejected that evidence. Resolve branch and SHA from Git. Qualified native desktop, an independent Windows matrix, real signing and publication remain external.

## Historical — 2026-11-13 audit campaign

Repository-wide audit/remediation is **complete**. See the [outcome report](investigations/repository-audit-2026-11-13.md) and [audit plan](plans/repository-audit-2026-11-13.md) for eighteen verified findings, repairs, regression evidence, rejected hypotheses and qualification limits. Repeated source/diff/counterexample passes found no further verified actionable defect; this is not a guarantee that no undiscovered defects remain.

## Git handoff

- Historical audit baseline is `a85280fe46a09da717da462db8c07c9d55095a1d`; work was prepared on `audit/repository-20261113`. Resolve current HEAD, branch, origin/main and working-tree state from Git.
- After audit completion, the user explicitly authorized committing the audit and pushing directly to `main`, without force. Final publication SHA and exact-SHA hosted CI result belong in the session output and must be independently verified on the next session; do not create a state-only follow-up commit.
- Session-owned benchmark worktree removed via Git. Pre-existing `.kilo/worktrees/neighborly-air` untouched; no short-TEMP directory created.
- Evidence: `_AgentArtifacts/TabDock/sessions/20261113-pi-repository-audit/` outside Git. Artifacts carry baseline commit metadata plus the uncommitted patch, not a clean release-candidate identity.

## Final verification

- `completion-validation.log`: canonical Release/CI/publish PASS; **1,102** unit tests, zero build warnings/errors; audited NuGet restores, npm full-dev audit zero vulnerabilities; 39 specs; auxiliary builds, ABI/CLI/storage/privacy/publish and synthetic resource gates.
- `completion-debug.log`: normal solution build zero warnings/errors; **1,102** Debug tests pass (65 additional cases versus baseline).
- `completion-deterministic.log`: **211** native-free driver self-tests, synthetic topology and run-manifest PASS.
- `completion-release-tooling.log`: **184** tests PASS; `completion-storage-safety.log`: **24** checks PASS.
- App/unit and separate-driver dotnet-format analyzer reports empty; 20 PowerShell scripts and 4 workflow YAML files parse; 142 generated agent files have zero drift.
- PSScriptAnalyzer 1.24.0 obtained only in session artifacts: zero errors, 261 reviewed warnings, mostly CLI/style advisories. Three added warnings are intentional missing-file catches and a test variable consumed by an AST-extracted step. Active C# LSP probes were inconclusive, not clean-file evidence.
- Trace benchmarks have mixed timings and unchanged allocations; no speedup or regression claim.

## Qualification limits

Shepherd/no-reparent, fail-closed HWND identity and journal durability preserved. No unattended real input, production-profile mutation, display changes, signing or deployment. Physical mixed-DPI, cross-machine Windows 10/11, native interactive/browser behavior, long physical soaks and production signing remain unqualified; headless tests cannot certify them. Reparse checks are defensive preflight, not a concurrent-adversary filesystem sandbox.

The historical audit was integrated on `main` and its exact-SHA build succeeded. See the active plan above for successor work.
