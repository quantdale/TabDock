# TabDock — Agent Instructions

Canonical guide for working in the TabDock repository. Start with [.agent/LOCAL_STATE.md](.agent/LOCAL_STATE.md) for current status and distilled Win32/WPF lessons, and [docs/CODEBASE_MAP.md](docs/CODEBASE_MAP.md) for a single-read index of all projects, linked-compile files, subsystems, scripts, and unit tests. Read [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), [docs/TESTING.md](docs/TESTING.md), [docs/FRONTEND.md](docs/FRONTEND.md), or [docs/internal/AGENT_GUIDE.md](docs/internal/AGENT_GUIDE.md) only when deeper detail is needed.

## Product Philosophy

TabDock is a local Windows desktop utility (C# 12, .NET 10, WPF, Win32 P/Invoke) that groups arbitrary running Windows applications into tabbed and split container windows using the **Shepherd model** (captured windows remain independent top-level windows positioned over the container — never reparented).

- **Product first:** Judge success by how TabDock feels on a real Windows desktop — instant tab switching, zero lost or stranded windows, crisp native dark/light/high-contrast chrome, and effortless daily UX.
- **Clarity over chrome:** Cut taglines, helper text, and secondary labels. If a screen needs them to make sense, fix the layout.
- **Elevate UX, DX, and AX together** without breaking Shepherd safety invariants.

## Repository Layout

- `TabDock.sln` — WPF application (`TabDock.csproj`) and xUnit suite (`tests/UnitTests/TabDock.UnitTests.csproj`).
- `tests/ValidationDriver/` (`TabDock.ValidationDriver`, `TabDock.GuineaPig`) and `tests/Performance/` — standalone harnesses built by project path.
- `Services/`, `Models/`, `ViewModels/`, `Views/`, `Infrastructure/`, `Converters/`, `Themes/`, `NativeMethods.cs` — application code.
- `scripts/install-local.ps1` — local Release publish & shortcut installer; `openspec/specs/` — active behavioral specifications.
- **Linked-compile blast radius:** `TabDock.ValidationDriver.csproj` directly `<Compile Include>`s shared production/test files (`NativeMethods.cs`, `ProductStorage.cs`, `MonitorDpiService.cs`, `WinEventRoutingPolicy.cs`, `SplitGeometry.cs`, `LayoutGeometryEngine.cs`, `NativeInteractionReplay.cs`, and core `Models/*.cs`), and `TabDock.UnitTests.csproj` directly `<Compile Include>`s visual/resource contract files from `ValidationDriver`. Always rebuild affected standalone harnesses when touching any linked file (see [docs/CODEBASE_MAP.md](docs/CODEBASE_MAP.md) for the exact lists guarded by `ArchitectureInvariantsTests`).

## Fastest Reliable Workflow

All scripts automatically resolve the .NET 10 SDK from `global.json` via `scripts/Resolve-DotNet.ps1`. If running `dotnet` directly in an interactive shell whose default `PATH` lacks .NET 10, first run:

```powershell
. .\scripts\Resolve-DotNet.ps1; Use-TabDockDotNet
```

- **Preflight:** `pwsh -NoProfile -File scripts\dev-doctor.ps1`
- **Fast dev loop (headless):** `pwsh -NoProfile -File scripts\validate.ps1 -Fast` (builds `TabDock.sln`, runs `Category!=Slow` xUnit tests, runs `--selftest-native-abi`)
- **Focused unit test (after build):** `dotnet test tests\UnitTests\TabDock.UnitTests.csproj --no-build --filter "FullyQualifiedName~<Class>"` (`tests/UnitTests/test.runsettings` sets `TreatNoTestsAsError=true` so mistyped filters fail loudly)
- **Standard gate (headless):** `pwsh -NoProfile -File scripts\validate.ps1` (builds all 5 projects, full xUnit suite, ABI & privacy smokes)
- **Full offline parity (headless):** `pwsh -NoProfile -File scripts\validate.ps1 -Full` (adds `--resource-headless`, `ValidationStorageSafety.Tests.ps1`, and `ValidationDriver --selftest all`)
- **Isolated publish smoke (headless):** `pwsh -NoProfile -File scripts\validate.ps1 -Publish` (adds isolated Release `win-x64` self-contained and framework-dependent single-file publish smokes)

## Engineering & Safety Rules

- Preserve the Shepherd (no-reparent) architecture and the "Never Lose a Window" crash/exit recovery guarantee (`ArchitectureInvariantsTests` enforces key Win32/WPF/theme/packaging/doc invariants).
- Keep all P/Invoke declarations in `NativeMethods.cs`; use explicit `using` directives (`ImplicitUsings=disable` on main/harness projects), nullable annotations, file-scoped namespaces, and standard .NET naming.
- **Headless vs. live-desktop boundary:** Never run real-input `ValidationDriver` scenarios (`SendInput`) or `scripts/measure-startup.ps1` unattended on a live desktop. Live-desktop runs require active human supervision and a valid `DesktopQualificationLease`; wrapper scripts (`scripts/validate.ps1 -Scenario`, `scripts/qa-split.ps1` non-`deterministic` tiers including `-Tier compare`, and `scripts/measure-startup.ps1`) refuse unattended/CI or redirected-stdin execution unless `-AllowLiveDesktop` is passed.
- **Storage isolation (A02):** Production data lives in `%APPDATA%\TabDock\`. Never mutate `%APPDATA%\TabDock\` from tests or scripts. Real-input `ValidationDriver` scenarios default to `--isolated-storage` (explicit `--live-appdata` opt-out); isolated process verification uses the paired marker-verified inputs `TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID` (via `scripts/ValidationStorage.ps1`, fail-closed) with a validation-root-scoped `ProductMutationLease`.
- Keep generated indexes, caches, logs, credentials, and machine-specific paths out of Git. Never reset or discard user work without explicit approval.
