# advanced-tab-management

## Purpose

Defines power-user tab management capabilities for captured windows in TabDock:
custom tab labels, tab pinning with contiguous prefix and drag-zone clamping,
lossless transactional cross-workspace tab transfer, horizontal overflow
navigation, keyboard-first Quick Switcher (`Ctrl+K` / `Ctrl+1..9`), bulk
detach/close respecting pinned tabs, and configurable middle-click behavior.

## Requirements

### Requirement: Users SHALL be able to rename captured tabs and reset custom labels

TabDock SHALL expose `Rename tab` (via tab context menu and `F2`) and `Reset title` (when `CustomLabel` is set). Trimmed non-empty labels SHALL persist via `CapturedWindow.CustomLabel` and `RequestDurableSave`, override live WinEvent title updates (`EVENT_OBJECT_NAMECHANGE`), and update both ordinary and split-composite accessible names; clearing the label SHALL restore live `OriginalTitle`.

#### Scenario: Custom tab label survives WinEvent title change and restart

- **WHEN** a user renames a captured tab to `"API Server"` and the guest window changes its native title
- **THEN** the tab continues displaying `"API Server"`, `state.json` persists `CustomLabel = "API Server"`, and choosing `Reset title` restores the live guest title

### Requirement: Tab pinning SHALL enforce a contiguous prefix and protect against accidental removal

Pinned tabs (`IsPinned == true`) SHALL occupy a contiguous prefix `[0..pinnedCount-1]` in `Group.Members` and `DisplayTabs`. Drag-reordering (`TabStripDragProjection`) SHALL clamp pinned tabs within the pinned zone and unpinned tabs within the unpinned zone. Pinned tabs SHALL hide the inline pop-out `×` button and SHALL be skipped by `Detach others` / `Close others`. `GroupManager.MoveTab` SHALL use `Members.Move` and preserve the active member when an inactive tab is moved.

#### Scenario: Pinning an inactive tab moves it into the pinned prefix without switching the active guest

- **WHEN** tab index 2 is pinned while tab index 1 is active
- **THEN** tab index 2 moves into the pinned prefix, `IsPinned` persists to `state.json`, and the previously active guest remains active and visible

### Requirement: Cross-workspace transfer SHALL preserve identity, enforce exclusive ownership, and recover transactionally on failure

`GroupManager.TransferTab` SHALL enforce exclusive single-live-owner semantics (a live HWND belongs to at most one workspace and at most one live composite at any instant). Before mutating membership it SHALL verify `IsCurrentCapturedWindow(member)`, cleanly exit or adjust any source split relationship, and hide the guest via Shepherd if visible in the source workspace (failing closed on `RecoveryPending` or stale identity). On any pre-commit or presentation failure, `TransferTab` SHALL roll back transactionally so the guest remains exclusively owned by the source workspace without stranding, double ownership, or desktop release. On success, it SHALL preserve the capture token, `CustomLabel`, and `IsPinned` state, activate the guest in the target container, and trigger one durable save.

#### Scenario: Moving a tab to another workspace preserves identity without desktop release

- **WHEN** the user selects `Move to workspace -> Workspace B` from a tab's context menu
- **THEN** the guest is never released to standalone desktop placement, its capture token and custom label remain intact, it is removed from `Workspace A` and owned exclusively by `Workspace B`, and it becomes active in `Workspace B`

#### Scenario: Transfer failure rolls back without conflicting ownership

- **WHEN** `TransferTab` encounters `RecoveryPending` or a stale identity check while hiding the guest in `Workspace A`
- **THEN** the transfer aborts transactionally, `Workspace B` never receives the member, and `Workspace A` retains exclusive ownership with recovery evidence intact

### Requirement: Tab overflow and Quick Switcher SHALL provide fast keyboard and mouse navigation

`TabsListBox` SHALL support horizontal mouse-wheel scrolling and expose an overflow tab-list button (`AutomationId="TabOverflowButton"`). Container shortcuts `Ctrl+1` through `Ctrl+9` SHALL activate the corresponding visible tab, and `Ctrl+K` SHALL open a read-only keyboard-first Quick Switcher (`TabSearchPolicy`) filtering captured tabs, workspaces, and common commands without mutating `Group.Members` order.

#### Scenario: Quick Switcher filters and activates a tab in another workspace

- **WHEN** the user presses `Ctrl+K`, types a substring matching a tab title or executable name, and presses `Enter`
- **THEN** the matching tab is activated (focusing its workspace container if cross-workspace) and `Group.Members` order is unchanged
