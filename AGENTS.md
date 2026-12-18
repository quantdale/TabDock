# TabDock — Agent Instructions

Canonical guide for working in the TabDock repository. Start with `.agent/LOCAL_STATE.md` for current status and distilled Win32/WPF lessons; read `docs/ARCHITECTURE.md`, `docs/TESTING.md`, or `docs/internal/AGENT_GUIDE.md` only when deeper detail is needed.

## Product Philosophy

TabDock is a local Windows desktop utility (C# 12, .NET 10, WPF, Win32 P/Invoke) that groups arbitrary running Windows applications into tabbed and split container windows using the **Shepherd model** (captured windows remain independent top-level windows positioned over the container — never reparented).

- **Product first:** Judge success by how TabDock feels on a real Windows desktop — instant tab switching, zero lost or stranded windows, crisp native dark/light chrome, and effortless daily UX.
- **Clarity over chrome:** Cut taglines, helper text, and secondary labels. If a screen needs them to make sense, fix the layout.
- **Elevate UX, DX, and AX together** without breaking Shepherd safety invariants.

## Repository Layout

- `TabDock.sln` — WPF application (`TabDock.csproj`) and xUnit suite (`tests/UnitTests/`).
- `tests/ValidationDriver/` (`TabDock.ValidationDriver`, `TabDock.GuineaPig`) and `tests/Performance/` — standalone test/benchmark harnesses built by project path.
- `Services/`, `Models/`, `ViewModels/`, `Views/`, `Infrastructure/`, `Themes/`, `NativeMethods.cs` — application code.
- `scripts/install-local.ps1` — local Release publish & shortcut installer.
- `openspec/specs/` — active behavioral specifications.
- `.agent/LOCAL_STATE.md` — current checkpoint and distilled technical memory.

## Engineering Rules

- Preserve the Shepherd (no-reparent) architecture and the "Never Lose a Window" crash/exit recovery guarantee.
- Keep P/Invoke declarations in `NativeMethods.cs`; use explicit `using` directives, nullable annotations, file-scoped namespaces, and standard .NET naming.
- Build and verify with `dotnet build TabDock.sln` and `dotnet test TabDock.sln`. Also verify standalone harnesses (`GuineaPig`, `ValidationDriver`, `Performance`) compile when modifying shared internals.
- Keep generated indexes, caches, logs, credentials, and machine-specific paths out of Git. Never reset or discard user work without explicit approval.
