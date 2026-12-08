## Why

TabDock already models and persists `CapturedWindow.CustomLabel` and cleanly separates non-destructive detach (`ReleaseTab`) from destructive close (`WM_CLOSE`), yet users have no UI to rename tabs, pin tabs, search/jump across tabs, move a captured tab between workspaces without desktop release/flicker, or handle overflowing tab strips ergonomically. Delivering these power-user tab workflows directly fulfills Confirmed Owner Decision #2 (powerful manual tab management by default) while keeping persistent chrome compact.

## What Changes

- **Custom Tab Labels UI:** Expose `Rename tab` and `Reset title` in the tab context menu and via `F2` inline edit, persisting edits through `CapturedWindow.CustomLabel` + `RequestDurableSave("tab-renamed")`.
- **Tab Pinning & Non-Disruptive Reorder:** Add `IsPinned` on `CapturedWindow`/`TabViewModel`/`PersistedTab` (v3), enforce a contiguous pinned prefix (`[0..pinnedCount-1]`), clamp `TabStripDragProjection` at the pinned/unpinned boundary, render compact pinned tabs without inline `×` (preventing accidental detach), and upgrade `GroupManager.MoveTab` to use `Members.Move` while preserving the active member index.
- **Cross-Workspace Tab Transfer:** Add `GroupManager.TransferTab(Group source, Group target, CapturedWindow member, int? targetIndex)` to move a live captured guest between workspaces without releasing its capture token or flashing it on the desktop, exposed via `"Move to workspace ▸"` in the tab context menu.
- **Tab Overflow & Quick Switcher (`Ctrl+K` / `Ctrl+1..9`):** Add horizontal mouse-wheel scrolling on `TabsListBox`, an overflow tab-list dropdown (`AutomationId="TabOverflowButton"`), `Ctrl+1..9` direct tab jump, and a keyboard-first read-only `TabSearchPolicy` Quick Switcher / Command Palette (`Ctrl+K`) across tabs, workspaces, and common commands.
- **Bulk Detach/Close & Keyboard A11y:** Add `Detach others` and `Close others` (skipping pinned tabs), honor `UserSettings.Tabs.MiddleClickAction` (`Detach` default | `Close` | `None`), adopt roving keyboard focus (`KeyboardNavigation.TabNavigation="Once"`) on `TabsListBox`, and set target-specific `AutomationProperties.Name` on tab close buttons (`"Pop out {Title}"`).

## Capabilities

### New Capabilities

- `advanced-tab-management`: Custom tab label editing, tab pinning with drag-boundary clamping, lossless cross-workspace tab transfer, horizontal overflow navigation, keyboard-first Quick Switcher / Command Palette (`Ctrl+K`, `Ctrl+1..9`), and bulk detach/close respecting pinned tabs and configurable middle-click behavior.

### Modified Capabilities

- `accessibility-keyboard-completeness`: Require roving keyboard focus across `TabsListBox`, `F2` tab/workspace rename, keyboard-accessible Quick Switcher, and target-named close/pop-out buttons.

## Impact

- **Affected Code:** `Models/CapturedWindow.cs`, `Services/GroupManager.cs`, `Services/TabStripDragProjection.cs`, `Services/TabSearchPolicy.cs` (new), `ViewModels/GroupViewModel.cs`, `ViewModels/TabViewModel.cs`, `ViewModels/QuickSwitcherViewModel.cs` (new), `Views/ContainerWindow.xaml`, `Views/ContainerWindow.xaml.cs`, `Views/QuickSwitcherPopup.xaml` (new), `App.xaml.cs`.
- **Dependencies:** Depends on `t2-architecture-settings-and-hotkey-foundation` (v3 `IsPinned`/`TabId`, `SettingsService`, modularized `ContainerWindow`).
- **Non-Goals:** No live-HWND cloning/duplication (application-dependent and incompatible with single-HWND identity), no global interception of unrelated app shortcuts.
