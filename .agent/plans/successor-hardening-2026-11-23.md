# Plan: successor hardening and release readiness

**Status:** active
**Updated:** 2026-11-23

## Objective

Revalidate the landed repository-wide audit, close newly evidenced material gaps, then recheck the release boundary without claiming native or signed qualification from headless evidence.

## Baseline and constraints

- Clean `main` at `203b99d7c1bdc90d11a00df440fc6de96890f4f4`, equal to fresh `origin/main`; exact-SHA hosted `build` run `43555902620` succeeded. No open GitHub issues/PRs or active OpenSpec changes returned. The pre-existing detached `.kilo` worktree is out of scope.
- Local canonical Release/CI/publish passed with 1,102 xUnit tests, 39 specs, ABI and CLI/storage/privacy checks, synthetic resource evidence, and no reported npm/NuGet package advisories. Package audits do not prove support for the runtime embedded in the self-contained artifact.
- Keep Shepherd policy, native identity, settings/journal compatibility, and evidence semantics. No unattended input, production profile mutation, display changes, signing, or publication.
- Evidence: `_AgentArtifacts/TabDock/sessions/20261123-pi-successor/` outside Git. Repowise resources/tools unavailable; use actual source and Git.

## Prioritized campaigns

- [x] P1 supported runtime: migrated every project to .NET 10 LTS (C# 12), self-contained win-x64 release. Used the SHA-512-verified Microsoft SDK 10.0.404 installed only in session artifacts. Removed redundant ACL package now present in the framework; hosted SDK setup follows checkout `global.json` and historical comparison resolves that project's framework output. Release policy generation 4 rejects older candidates and requires Stage A runtime proof without Stage B execution.
- [x] P1/P2 persistence and UX: six red regression cases proved false-empty salvage and shifted active intent; 86 persistence/layout tests pass after repair. Inline capture now labels its empty search field in-place, without changing input or focus authority; 35 managed WPF interaction/classification cases and minimum/default renders pass.
- [ ] P1 release qualification: portable plan reproduced an unhandled exception outside a checkout (no explicit candidate path). Runner now binds package source/candidate/driver identity and summarizes the correct native or synthetic topology source. Verify exact unsigned artifact through local qualification, export, portable deterministic execution, offline bundle validation/import; never imply production signing or physical qualification.

## Handoff

**Active:** independent-package deterministic round trip and final adversarial review. **External gates:** supervised desktop, independent hardware/OS matrix, signing and publication are not proven in this session.

**Evidence so far:** `final-validation.log`: 1,115 Release tests, zero compiler warnings/errors, 39 specs, audited restores, npm full-tree audit, CLI/storage/privacy/resource checks and published `.NET 10.0.15` smoke. `release-tooling-final.log`: 187 tests; `storage-safety.log`: 24 checks; `workflow-final.log`: actionlint passed, no increase in existing YAML line-length findings. `final-wpf/` contains off-screen rendered evidence (not native UI or screen-reader qualification).
