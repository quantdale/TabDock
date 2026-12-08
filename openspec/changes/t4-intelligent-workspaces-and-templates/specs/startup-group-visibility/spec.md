## MODIFIED Requirements

### Requirement: Startup does not steal foreground from the user
The startup z-order reconciliation SHALL issue no foreground call (`SetForegroundWindow`/`Activate`) of its own. If, after TabDock starts, the user activates another application, TabDock SHALL respect that activation and SHALL NOT repeatedly re-raise or re-activate its own windows to take foreground back. The reconciliation SHALL raise restored containers in the NORMAL z-order band **without taking focus** — it changes visible z-order (the intended surface establishment) but never changes which window has focus. Optional user-enabled Windows startup registration SHALL preserve the exact same non-foreground-stealing, normal-band z-order behavior.

#### Scenario: external activation is respected after startup
- **WHEN** the user activates an unrelated application after TabDock has started and settled
- **THEN** that application stays foreground and TabDock does not steal it back

#### Scenario: reconciliation changes z-order but not focus
- **WHEN** TabDock starts and raises a restored group container in the normal z-order band
- **THEN** the container is raised above any overlapping unrelated window without taking focus, and the foreground window is unchanged

## ADDED Requirements

### Requirement: Launcher dashboard SHALL accurately report live vs saved workspace state and provide inline management
`MainWindow` SHALL function as a compact Workspaces and Templates dashboard. Each workspace row SHALL display accurate singular/plural counts distinguishing live captured windows from saved placeholder metadata (e.g., `"1 window"`, `"3 saved"` rather than `"0 captured windows"` for restored groups), provide inline actions (Rename, Save as template, Delete), offer a one-click `"Copy command"` action on `PendingRecoveryBanner`, and remain reachable from any open `ContainerWindow`'s `Workspace ▾ -> Dashboard` menu item.

#### Scenario: Restored workspace displays saved count instead of zero captured windows
- **WHEN** TabDock restarts with a persisted workspace containing 3 saved tabs and 0 live members
- **THEN** the dashboard row displays `"3 saved"` with a Restore action rather than `"0 captured windows"`

#### Scenario: User returns to the dashboard from an open container
- **WHEN** a container is open (launcher hidden) and the user chooses `Workspace ▾ -> Dashboard`
- **THEN** `MainWindow` is shown and activated without closing or disturbing any open workspace container
