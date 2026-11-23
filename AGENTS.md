# TabDock — Canonical Agent Instructions

This is the repository’s compact, harness-neutral agent entrypoint. Harness-specific files must point here instead of duplicating these rules. Start with `.agent/STATE.md`; read the detailed reference only when the task needs it.

## Orient quickly

TabDock is a Windows desktop utility built with C# 12, .NET 10 LTS, WPF, and P/Invoke. `TabDock.sln` contains the WPF app and its xUnit suite; `tests/ValidationDriver/` is a separate real-input validation harness, and the GuineaPig target and compile-only Performance harness are built by project path rather than as solution members. The application uses the Shepherd model: captured windows remain independent top-level windows and are positioned over the container rather than reparented.

Important areas:

- `Services/`, `Models/`, `ViewModels/`, `Views/`, `Infrastructure/`, and `NativeMethods.cs` contain the application.
- `docs/ARCHITECTURE.md` and `docs/TESTING.md` provide focused architecture and validation references.
- `docs/internal/AGENT_GUIDE.md` is the detailed project guide preserved for progressive disclosure.
- `openspec/specs/` contains behavior specifications; active behavior changes should check it first.
- `.agent/STATE.md` is the current checkpoint; `.agent/plans/`, `.agent/decisions/`, and `.agent/investigations/` hold durable supporting records.

## Startup and execution state

For a fresh session, read this file, `.agent/STATE.md`, and the referenced active plan (if any). Keep `STATE.md` concise: objective, status, current phase, completed work, important facts, validation, blockers, and next action. Update it at milestones, after investigations or decisions, after meaningful validation, on blockers/strategy changes, before handoff or likely compaction, and before ending incomplete work. Record durable facts, not a command transcript.

Use `.agent/plans/TEMPLATE.md`, `.agent/decisions/TEMPLATE.md`, and `.agent/investigations/TEMPLATE.md` for durable records. Make the plan the source of truth for multi-step work and link it from `STATE.md`.

## Git authority and self-reference rule

Git is authoritative for the current `HEAD`, branch, `origin/main`, and
clean/dirty state. A fresh session resolves those values dynamically with
`git rev-parse HEAD`, `git branch --show-current`, `git rev-parse origin/main`,
and `git status`; `.agent/STATE.md` must not claim that an embedded SHA is the
commit containing the state file itself. Embedded SHAs describe historical or
last-substantive implementation commits only. CI run IDs are historical
evidence for the SHA they name, not a reason to create a state-only commit.
After a push, report the final SHA and CI result in the session output and
have the next session verify them independently. Do not create another commit
merely to record the preceding push or its CI run when repository content does
not otherwise need modification.

## Mainline policy

`main` is the sole integration and release authority. Short-lived topic,
development, and draft-review branches may be used when a campaign needs an
isolated workspace or a main-targeting review surface, but they are temporary
provenance containers, not parallel staging authorities. Do not create a
permanent staging hierarchy or an indefinitely stacked chain whose latest
implementation is invisible to a review surface targeting `main`. Use a
main-targeting PR when review is required; an explicitly authorized direct
push to `main` remains a supported repository workflow and is qualified by the
exact-SHA hosted gate.

## Repository exploration

For architecture, ownership, callers, dependencies, history, implementations, and broad discovery, use the project-local Repowise MCP/index first when available. Its lean profile exposes six core tools: `search_codebase`, `get_answer`, `get_risk`, `get_context`, `get_symbol`, and `get_why`. Treat retrieval as a map, then read and verify the actual source before editing. Fall back to `rg`, Git, and focused file reads when the index is unavailable, stale, incomplete, or the question requires exact current text. Avoid repeated repository-wide crawls and giant command output; expand focused output only when needed.

## Project rules and validation

- Preserve the Shepherd/no-reparent architecture and existing developer workflows.
- Keep P/Invoke declarations in `NativeMethods.cs`; use explicit `using` directives, nullable annotations, file-scoped namespaces, and normal .NET naming.
- Do not hand-edit generated OpenSpec mirrors outside their canonical source; follow the existing OpenSpec workflow when changing behavior.
- For normal source changes, build with `dotnet build TabDock.sln`. Read `docs/TESTING.md` before validation; the ValidationDriver sends real input and requires an interactive, carefully controlled run.
- Agent-infrastructure work must not change application behavior, introduce unrelated dependencies, or discard working-tree changes. Never reset, clean, or revert user work. Do not commit unless explicitly requested.
- Keep generated indexes, caches, logs, machine paths, credentials, and secrets out of Git. `.repowise/` is local and ignored; portable MCP configuration may be committed only when it contains no machine-specific paths.

## Harness map

Codex uses `.codex/config.toml` and `.codex/hooks.json`; Claude Code uses the small root `CLAUDE.md` adapter; Cline uses `.clinerules/agent-layer.md`. Kimi Code, OpenCode, and other AGENTS-aware harnesses consume this file directly. Shared MCP registration is in `.mcp.json`; harness-specific settings remain outside this canonical file.

Repository-wide instructions belong in this `AGENTS.md`; harness adapters point here. OpenSpec workflow customization has a separate canonical source: `.claude/skills/openspec-*/` and `.claude/commands/opsx/`. Do not hand-edit their generated mirrors. `scripts/sync-agent-configs.ps1` lists all synchronized targets, applies tool-specific invocation syntax, and owns the small goal/GitHub adapter templates. It does not generate unrelated harness configuration. Run it with PowerShell 7; use `-Check` for a read-only drift check. See `docs/internal/AGENT_GUIDE.md` under “Spec-driven changes (OpenSpec)” before regenerating workflows.

When a detailed procedure is needed, load the relevant `.agent/workflows/` file and then the project reference it names. Use the smallest capable model/worker for reconnaissance and routine verification; reserve deeper reasoning for architecture, risky changes, ambiguous requirements, and final decisions.

## Cross-project UX, DX, and AX principles

Cut taglines, helper text and secondary labels. If a screen needs them to make sense, fix the layout.

Make the best decision that will elevate all three: the user experience (UX), developer experience (DX), and agent experience (AX) always, without breaking anything.
