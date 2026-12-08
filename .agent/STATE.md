# TabDock agent state

## 2026-12-09 product evolution Phase B — T1–T6 + PR #23 (`c1734c6`) remote integrated; Final Campaign T7–T8 (`PR #25`) locally qualified (all 7 OpenSpec changes implemented & archived)

Gate A approved `2026-12-08` on historical baseline `bbefa430a3e7f9f08dc64e4bdd1cdbd41b4ab91a` for all 7 OpenSpec changes (`plan-rev-2026-12-08-phase-a-r2`, see [MASTER_PLAN.md](plans/MASTER_PLAN.md)). Remote-integrated Phase B campaigns on `main`: **T1 (`PR #17`)** (`5bf8a16c5a93772a8c6c6e28382083fcbf0f5f4f`), **T2 (`PR #18`)** (`0b67966b4306ee0fa03be99d462b7c5919a779ba`), **T3 (`PR #19`)** (`43276eb77f4019f20d8ef0d5bf3c2474174294ff`), **T5 Checkpoint 5A (`PR #20`)** (`8a743ecf5720541f266d62ff412cf48af752bfb3`), **T4 (`PR #21`)** (`9f9cebd650b5be9e0b96d91cd3554a9668a2add6`), **T5 Checkpoints 5B & 5C (`PR #22`)** (`2215b2f7b98df33f2bb9cd5bb3c10a73fe5c5c60`, archived `2026-12-08-t5-progressive-adaptive-layout-engine`), **Corrective PR #23** (`15b0e39efafbd6c3bab0b07b4f2d30e713b1dfb1`, see [codex-retrospective-reconciliation-2026-12-09.md](investigations/codex-retrospective-reconciliation-2026-12-09.md)), and **T6 (`PR #24`)** (`c1734c6475feddfdaf9f42f67bef490f30e0b7ef`, archived `2026-12-09-t6-native-premium-wpf-experience`). **Final Campaign T7–T8 (`t7-t8-performance-budgets-and-adversarial-qualification`, PR #25, `feat/t7-t8-performance-and-qualification`)** is locally implemented and qualified: pre-WPF CLI fast path (`Program.cs`, 3.07× faster `--version` / 3.43× faster `--doctor`), deferred post-paint startup + `PERF[startup]` milestones (`StartupMetrics`), sub-ms `RuntimeTelemetry` ring buffers exported in `--doctor`/`--support-bundle`, `GetProcessTimes` CPU% + `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize` + absolute ceilings in `ValidationDriver`, `512`-seed `StatefulOrchestrationModelTests`, Firefox support in `scripts/qa-split.ps1`, expanded `docs/release/compatibility-matrix.md`, before/after Release `win-x64` report ([t7-t8-performance-qualification-2026-12-09.md](investigations/t7-t8-performance-qualification-2026-12-09.md)), and archived OpenSpec `2026-12-09-t7-t8-performance-budgets-and-adversarial-qualification` (all 7 Phase B OpenSpec changes archived). Resolve current `HEAD`, branch, `origin/main`, and clean/dirty state from Git. Next: open/merge PR #25. Session-cached `.NET 10.0.404` SDK used strictly via process-local `PATH`. External physical desktop, Windows 10/11 independent-machine, and DigiCert HSM signing/publication gates remain external.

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
