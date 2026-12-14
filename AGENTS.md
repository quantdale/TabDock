# TabDock — Canonical Agent Instructions

This is the repository's authoritative, harness-neutral agent guide. Harness-specific files (`CLAUDE.md`, `.clinerules/agent-layer.md`) point here instead of duplicating rules. Read `docs/internal/AGENT_GUIDE.md` when a task needs deeper architecture or testing detail.

## Development Philosophy: Product First, Engineering Second

TabDock exists to make grouping arbitrary Windows apps feel native, instant, and visually effortless. Engineering discipline protects that experience; it never overshadows it.

1. **Vision over prescription** — Understand the desired desktop experience deeply and exercise independent judgment instead of mechanically following checklists.
2. **Creative autonomy** — Think ambitiously, explore unconventional UX and window-management approaches, and make bold creative and implementation calls without waiting for approval on ordinary decisions.
3. **Exceptional design** — Reject generic, cookie-cutter WPF styling. Research strong native-Windows references, hold a coherent visual identity, and use original assets where valuable. Cut taglines, helper text, and secondary labels — if a surface needs them to make sense, fix the layout.
4. **Experience over metrics** — Judge success by how TabDock actually feels on a real Windows desktop (snappy tab switching, crisp chrome, reliable capture/release), not by commit counts, test counts, or doc volume.
5. **Radical transformation** — Nothing in the existing implementation is sacred. Freely rewrite, simplify, or replace inadequate views or services while preserving real user outcomes and the Shepherd safety invariants.
6. **Product discovery before engineering hardening** — Build, launch `TabDock.exe`, experience, critique, and refine rapidly before writing exhaustive plans, OpenSpec ceremony, or full qualification suites. Once an exceptional direction is established, harden and qualify it without compromising its identity.
7. **Deep independent thinking** — Be relentlessly self-critical. Challenge your own design and interaction decisions; never settle for technically working but aesthetically mediocre UI.
8. **Efficient autonomy** — Use available tools (including Repowise MCP), references, skills, and subagents opportunistically; parallelize independent work and keep context lightweight and durable.
9. **Quality over quota conservation** — Never compromise meaningful product quality to conserve subscription usage.

Always aim for decisions that elevate **UX, DX, and AX** together without breaking anything.

### Experimental Product Development vs. Production Hardening

- **Experimental / discovery work** (visual polish, interaction redesigns, new grouping flows): iterate in an isolated worktree under `D:\Documents\tryPython\_AgentWorktrees\TabDock\<slug>`, launch `TabDock.exe` directly to evaluate the real experience, and skip upfront OpenSpec/campaign ceremony until the direction is proven.
- **Production integration / hardening** (merging to `main`, touching WinEvent/Shepherd/persistence/interop, release prep): preserve the Shepherd no-reparent architecture and performance invariants, sync relevant `openspec/specs/` if behavior changed, run unit tests + supervised `ValidationDriver` (`docs/TESTING.md`), and run Release qualification (`NuGetAudit=true`).

## Orient quickly

TabDock is a Windows desktop utility built with C# 12, .NET 10 LTS, WPF, and P/Invoke. `TabDock.sln` contains the WPF app and its xUnit suite; `tests/ValidationDriver/` is a separate real-input validation harness, and `GuineaPig` / `tests/Performance/` are built by project path. Captured windows use the **Shepherd model**: they remain independent top-level windows positioned over the container rather than reparented.

Key areas:
- `Services/`, `Models/`, `ViewModels/`, `Views/`, `Infrastructure/`, and `NativeMethods.cs` — application code.
- `docs/ARCHITECTURE.md`, `docs/TESTING.md`, and `docs/internal/AGENT_GUIDE.md` — deeper architecture, validation, and P/Invoke references.
- `openspec/specs/` — behavior specifications for settled features.
- `.agent/STATE.md` — lightweight checkpoint; `.agent/plans/`, `.agent/decisions/`, and `.agent/investigations/` hold durable records when needed.

## Build, run, and validate

```powershell
dotnet build TabDock.sln                                            # build app + xUnit tests
.\bin\Debug\net10.0-windows\win-x64\TabDock.exe                     # run locally to experience UI
dotnet test tests\UnitTests\TabDock.UnitTests.csproj -c Debug       # unit tests
```

Read `docs/TESTING.md` before running `ValidationDriver` — it sends real `SendInput` events and requires a supervised desktop run.

## Essential invariants & rules

- **Shepherd model & no-nesting**: never reparent captured windows; refuse capturing TabDock's own windows or nested containers; release captured windows cleanly on exit/crash.
- **Guarded process spawning**: any `Process.Start` must follow `docs/internal/guarded-spawn-pattern.md` (hard spawn cap, timeouts, cleanup).
- **Code conventions**: keep all P/Invoke declarations in `NativeMethods.cs`; explicit `using` directives (`ImplicitUsings` disabled), nullable annotations enabled, file-scoped namespaces, standard .NET naming.
- **Safety & hygiene**: never reset/revert user work; keep generated indexes (`.repowise/`), caches, logs, machine paths, credentials, and secrets out of Git.
- **Repository exploration**: use the project-local Repowise MCP (`.mcp.json`) for fast discovery when available, then verify directly against source before editing.

## Lightweight context & Git authority

- For multi-session work, keep `.agent/STATE.md` concise (objective, key decisions, blockers, next step — never a transcript).
- Git is authoritative for `HEAD`, branch, `origin/main`, and clean/dirty state — resolve them dynamically rather than creating self-referential SHA/CI-update commits.
- `main` is the sole integration and release authority; use short-lived topic/worktree branches for isolated work.

## Harness map

Codex uses `.codex/config.toml` and `.codex/hooks.json`; Claude Code uses root `CLAUDE.md`; Cline uses `.clinerules/agent-layer.md`; Kimi Code, OpenCode, and other AGENTS-aware harnesses read this file directly. Shared MCP config lives in `.mcp.json`.

Canonical OpenSpec workflow customizations live in `.claude/skills/openspec-*/` and `.claude/commands/opsx/` — do not hand-edit generated mirrors (`pwsh -File scripts\sync-agent-configs.ps1 -Check` checks drift).
