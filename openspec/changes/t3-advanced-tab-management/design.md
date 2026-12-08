# Design: T3 — Advanced Tab Management

## Component Design
1. **Custom Tab Labels (`ViewModels/TabViewModel.cs`, `Services/GroupManager.cs`):**
   - Add `GroupManager.SetTabCustomLabel(Group group, CapturedWindow member, string? label)` trimming input (empty/whitespace -> `null`), updating `member.CustomLabel`, invoking `RequestDurableSave("tab-renamed")`, and calling `TabViewModel.RefreshTitle()` (which already cascades to `SplitCompositeViewModel.AutomationName`).
   - Inline rename uses a small non-activating edit overlay or `TextBox` inside the tab item (Escape cancels without saving; Enter/LostFocus commits once).
2. **Pinning (`Models/CapturedWindow.cs`, `Services/GroupManager.cs`, `Services/TabStripDragProjection.cs`):**
   - `GroupManager.SetTabPinned(Group group, CapturedWindow member, bool pinned)` moves the member to the end of the pinned prefix (when pinning) or first unpinned slot (when unpinning) using `Members.Move` while preserving the active `CapturedWindow` reference.
   - Extend `TabStripDragProjection.AdjustForDraggedItem` with `int pinnedCount` and `bool isDraggedPinned` so pinned drags clamp to `[0, pinnedCount - 1]` and unpinned drags clamp to `[pinnedCount, count - 1]`.
3. **Cross-Workspace Transfer (`Services/GroupManager.cs`):**
   - `TransferTab(Group source, Group target, CapturedWindow member, int? targetIndex = null)`:
     1. Reject if `ReferenceEquals(source, target)` or `!_shepherd.IsCurrentCapturedWindow(member)`.
     2. If `member` is in a split in `source`, notify source container to exit/adjust split cleanly.
     3. If `member` is currently visible in `source`, call `_shepherd.Hide(member)` (fail closed if `RecoveryPending`).
     4. Remove from `source.Members` and insert into `target.Members` (respecting `IsPinned` prefix), updating `_capturedIndex` atomically without calling `_shepherd.Release`.
     5. Activate in `target` container and call `RequestDurableSave("tab-transferred")`.
4. **Quick Switcher & Overflow (`Services/TabSearchPolicy.cs`, `Views/QuickSwitcherPopup.xaml`):**
   - Pure `TabSearchPolicy.Rank(query, groups, commands)` matching `DisplayLabel`, `OriginalTitle`, `Path.GetFileNameWithoutExtension(ExePath)`, and `Group.Name` with exact-prefix > word-boundary > substring > MRU tie-breaking.
   - Hosted in an airspace-safe owned `Popup`/lightweight modal over `ContainerWindow` (following Refero Linear `7be65bdd` and Excalidraw `90a2b441` empty-state/Esc/Enter discipline) using `BeginChromePopup()` / `RaiseContainerForChrome` so it always renders cleanly above Shepherd guests.
   - Mouse-wheel horizontal scrolling on `TabsListBox` via `PreviewMouseWheel` delegating to the inner `ScrollViewer`.
   - `TabClose` pop-out triggers on mouse-up inside bounds rather than mouse-down (`PreviewMouseLeftButtonDown`), allowing pointer drag-off cancellation.

## Invariants Preserved
- Shepherd remains the sole native mutation authority; `TransferTab` never releases or reparents the guest.
- Detach (`ReleaseTab`) and Close (`WM_CLOSE`, identity-gated) remain strictly distinct; pinned tabs are never silently closed by bulk actions.
- All existing `AutomationId`s (`WorkspaceTabs`, `TabClose`, `SplitCompositeItem`, `SplitCloseLeft`, `SplitCloseRight`) remain intact.
