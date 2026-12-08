# Tasks: T3 — Advanced Tab Management

## 1. Custom Tab Labels & Pinning
- [x] 1.1 Implement `GroupManager.SetTabCustomLabel`, `GroupManager.SetTabPinned`, and active-preserving `GroupManager.MoveTab` (`Members.Move`); add unit tests for custom label persistence, pinned prefix invariant, and inactive-tab reorder.
- [x] 1.2 Extend `TabStripDragProjection` with `pinnedCount` boundary clamping and add unit tests verifying pinned and unpinned drag zones cannot cross.
- [x] 1.3 Wire `Rename tab` / `Reset title` / `Pin tab` / `Unpin tab` into tab context menus, `F2` inline edit, and compact pinned tab styling (hiding inline `×` on pinned tabs); switch `TabClose` trigger to mouse-up inside bounds.

## 2. Cross-Workspace Transfer & Bulk Tab Actions
- [x] 2.1 Implement `GroupManager.TransferTab(source, target, member, targetIndex)` with split-exit, journal-safe hide, capture-token preservation, and single durable save; add unit tests including `RecoveryPending` fail-closed refusal and split-member transfer.
- [x] 2.2 Add `"Move to workspace ▸"` submenu (plus `"+ New workspace"`), `Detach others`, and `Close others` (skipping pinned tabs) to the tab context menu, and wire `UserSettings.Tabs.MiddleClickAction`.

## 3. Overflow Navigation, Quick Switcher & Keyboard A11y
- [x] 3.1 Add horizontal mouse-wheel scroll on `TabsListBox`, overflow dropdown button (`AutomationId="TabOverflowButton"`), and `Ctrl+1..9` tab jump.
- [x] 3.2 Implement pure `Services/TabSearchPolicy.cs`, `ViewModels/QuickSwitcherViewModel.cs`, and airspace-safe `Ctrl+K` Quick Switcher popup (`RaiseContainerForChrome` + focus restoration); add unit tests for ranking, cross-workspace activation, and non-mutation of `Group.Members`.
- [x] 3.3 Cross-cutting T3 qualification gate: update `TabsListBox` to `KeyboardNavigation.TabNavigation="Once"` (roving arrow focus) and add target-named `AutomationProperties.Name` (`"Pop out {Title}"`) on `TabClose`, `SplitCloseLeft`, and `SplitCloseRight`; verify transactional `TransferTab` rollback/single-owner tests, off-screen WPF renders (`TABDOCK_REVIEW_RENDER_ROOT`) for pinned/overflow/Quick Switcher states, zero `TABDOCK_TRACE_BINDINGS` errors, `--resource-headless` plateau, and `scripts/validate.ps1 -Configuration Release -Ci -Publish`.
