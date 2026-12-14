# Fresh-machine onboarding

Practical bootstrap guide for setting up a new Windows workstation or coding-agent environment so you can build, launch, and iterate on TabDock quickly. For development philosophy, architecture, and invariants, read `AGENTS.md`.

## 1. Quick bootstrap

1. Use the canonical repo or an isolated worktree under `D:\Documents\tryPython\_AgentWorktrees\TabDock\<slug>`.
2. Confirm the branch and fetch `origin/main`.
3. Read `AGENTS.md` (and `.agent/STATE.md` if resuming multi-session work). Load `README.md`, `docs/ARCHITECTURE.md`, or `docs/TESTING.md` as needed. `KNOWN_ISSUES.md` is historical evidence, not a backlog.
4. Verify the machine prerequisites below, restore .NET dependencies under the `global.json` SDK pin, and build `TabDock.sln` so you can run and experience `TabDock.exe`.

Credentials, API keys, signing material, account logins, licensed assets, and other secrets are machine/user responsibilities. Never commit them.

## 2. Supported host and prerequisites

**Primary host:** Windows 10/11 only for real product behavior; WPF/.NET desktop application.

**Required machine tools**
- Git
- .NET 10 SDK meeting the minimum version in `global.json`
- PowerShell 7+ (`pwsh`; CI and the canonical validation scripts run under pwsh)
- Node.js/npm for pinned OpenSpec tooling

**Task-dependent / optional tools**
- An up-to-date Visual Studio 2026 with Windows desktop/.NET tooling, or another C#/XAML editor
- Repowise CLI for the committed repository-intelligence MCP
- Windows UI Automation/browser installs for qualification lanes
- approved signing provider credentials only for production release Stage A


## 3. Agent setup

- Load repository instructions before acting. Prefer committed repository state over chat history.
- Repository-local skills include `goal` and the OpenSpec workflows; use the skills exposed by your harness for the current task.
- Discover and use committed agent adapter/config directories in-place; do not duplicate them globally unless the harness cannot load repository-local configuration.
- Relevant committed agent surfaces: `.agent/`, `.agents/`, `.claude/`, `.cline/`, `.codex/`, `.cursor/`, `.kilocode/`, `.kimi*/`, `.opencode/`.
- MCP policy: Use committed `.mcp.json`: `repowise mcp . --transport stdio`. Install the Repowise CLI if absent; it is codebase intelligence only and does not replace builds/tests/release evidence.
- Keep diagnostic/documentation MCPs narrow. An MCP does not grant architecture, publishing, production, or gate-bypass authority.
- Authenticate GitHub and coding-agent CLIs separately on the machine. Never store tokens in tracked files.

## 4. Bootstrap

```powershell
dotnet --info
dotnet restore TabDock.sln
# If using the committed MCP:
repowise --version
```

Do not weaken Authenticode, exact-SHA, mixed-DPI, Windows-version, or human-smoke release gates on a machine that cannot perform them.


## 5. Editor/LSP baseline

Use Roslyn/C# tooling with WPF/XAML support. The SDK pin in `global.json` is authoritative; avoid silent roll-forward to a different major SDK.

The editor is optional; reliable language diagnostics are not.

## 6. Baseline verification

```powershell
dotnet build TabDock.sln -c Debug
dotnet test tests\UnitTests\TabDock.UnitTests.csproj -c Debug
.\scripts\validate.ps1 -Configuration Release -Ci -Publish
```

A fresh machine is **development-ready** when all applicable non-external gates pass. Hardware/device/signing/account gates may remain explicitly blocked when repository state already classifies them that way.

## 7. Fresh-agent instruction

> Read `AGENTS.md` first for the **Product First, Engineering Second** philosophy and Shepherd invariants. Use `ONBOARDING.md` on a fresh machine to verify prerequisites and get `TabDock.exe` building and running locally. Read `docs/TESTING.md` before running real-input validation. Routine docs or exploratory work does not require installing optional signing or release tooling.
