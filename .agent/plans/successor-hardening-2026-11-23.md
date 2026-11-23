# Plan: successor hardening and release readiness

**Status:** local engineering complete; external qualification pending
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
- [x] P1 release qualification: reproduced portable planner crash outside a checkout and fixed explicit candidate/driver binding. Native summaries now read the emitted monitor list; synthetic summaries read the actual lab report. The live bundle rejected its own evidence because it emitted absolute executable paths and the verifier rejected the numeric lab title-assertion counter. Evidence now emits basenames while live identity retains full paths; the verifier permits only the exact nonnegative numeric lab field without allowing text titles. The retained-candidate bridge also refuses stale or incomplete tooling: even a clean checkout had ignored binaries stamped with an older commit. Builds now run from the candidate checkout, and both managed assembly stamps are checked before copying.

## Handoff

**External gates:** no supervised desktop or separate Windows 10/11 hardware qualification, real signing, or publication. No native capture, physical input, browser, DPI transfer, screen-reader or long-soak PASS is implied. The baseline exact-SHA hosted build passed; the topic branch requires its own hosted gate before integration.

**Evidence:** `final-validation.log` / `final-debug.log`: 1,115 tests each, zero compiler warnings/errors, 39 specs, audited restores and npm full-tree audit, CLI/storage/privacy/resource checks, and self-contained `.NET 10.0.15` smoke. `deterministic.log`: 211 driver self-tests. `release-tooling-final-count.log`: 190 checks; `storage-safety.log`: 24 checks; actionlint passed, existing workflow line-length findings remain. `dev-and-drift.log`: SDK preflight and 142 generated files with no drift. `final-wpf/`: render inspection at 420×300 and 980×640 before and after filtering. Read-only .NET analyzer pass exited zero; C# LSP remained unavailable. Trace runner smoke produced timings, not a controlled improvement claim.

**Clean artifact evidence:** `local-qualification-final.log` documents a complete same-host unsigned release/export/run/import for historical implementation `c85510c` (synthetic topology), and `synthetic-physical-refusal.log` proves physical import rejected it. Consult session output for the final clean SHA and artifact verification; this file does not self-reference its commit.
