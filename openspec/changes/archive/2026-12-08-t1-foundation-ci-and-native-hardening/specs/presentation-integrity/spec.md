## ADDED Requirements

### Requirement: Hide provenance SHALL track queued hide operations per HWND and only register visible transitions
`GuestHideProvenance` SHALL maintain a bounded per-HWND FIFO queue of expected hide records keyed by capture token and event time. `WindowShepherdService.Hide`, `ReleaseIntentionalHide`, and `ReleaseVisible` (`!OriginallyVisible`) SHALL register expected hides only when a visible-to-hidden `SW_HIDE` transition actually occurs, preventing rapid tab-switch false ejections, stale over-crediting, and `RecoveryPending` hide/show oscillation loops.

#### Scenario: Rapid tab cycling consumes multiple queued hides without ejecting the active tab
- **WHEN** a workspace rapidly switches `A -> B -> A -> B -> A` before queued `EVENT_OBJECT_HIDE` callbacks drain
- **THEN** both queued hides for `A` are matched and consumed by `GuestHideProvenance` and `A` remains captured and active

#### Scenario: Already-hidden guest does not bank a phantom hide credit
- **WHEN** `WindowShepherdService.Hide` is called on a guest whose `previouslyVisible` state is `false`
- **THEN** no expected-hide record is enqueued and a genuine guest self-hide within 15 seconds is still detected and torn down

#### Scenario: ReleaseIntentionalHide rollback on RecoveryPending does not oscillate
- **WHEN** `ReleaseIntentionalHide` hides a visible guest, fails `JournalClear`, and rolls back via `SW_SHOW`
- **THEN** the queued `EVENT_OBJECT_HIDE` is consumed by `GuestHideProvenance` and does not re-enter `RemoveDeadMember`

### Requirement: Shepherd DPI probing, mixed-awareness deferral, and F11 exit recovery SHALL be bounded and cached
`WindowShepherdService` SHALL use `MonitorDpiService.Probe` (cached) and probe guest DPI at most once per `GetEffectiveMinTrackSize` call. `GuestDpiPositionScope.EnterForWindows` SHALL permit atomic `DeferWindowPos` whenever all participating guests share the same thread-context requirement (including System-aware paired with PerMonitor-aware) and SHALL NOT emit false native-failure diagnostics on expected mixed-awareness fallback. `_pendingBrowserFullscreenExits` SHALL expire after a bounded deadline (750 ms) and `NativePresentationRestorePolicy.IsBorderlessGeometryMismatch` SHALL require monitor-bounds agreement before bypassing positioning.

#### Scenario: System-aware and PerMonitor-aware pair uses atomic DeferWindowPos
- **WHEN** a System-aware guest and a PerMonitor-aware guest are positioned together in split mode
- **THEN** `GuestDpiPositionScope.EnterForWindows` succeeds without switching thread DPI context and executes a single atomic `DeferWindowPos` batch

#### Scenario: Unresponsive borderless Chromium window does not permanently wedge positioning
- **WHEN** a borderless Chromium guest does not restore caption/frame styles within 750 ms of a posted F11 exit request
- **THEN** the pending fullscreen-exit entry expires and Shepherd resumes normal `SetGuestWindowPos` positioning

### Requirement: Chrome popups, modal dialogs, settle listeners, and admission retries SHALL preserve z-order and focus invariants
Keyboard-invoked tab context menus (`Apps` / `Shift+F10`) SHALL subscribe `Closed` cleanup, track `_openTabContextMenu`, and support `SplitCompositeViewModel`. Modal dialogs (`DeleteGroupRequested`, capture-results) SHALL elevate the container above active Shepherd guests and restore z-order on close; `App` modal alerts SHALL resolve a live visible owner or use an ownerless overload. `DisarmSplitPresentationSettle` SHALL unsubscribe `CompositionTarget.Rendering` using a view-owned subscription flag. `App.OnTabNavigationHotkeyPressed` SHALL be a no-op while `_pickerOpen` is true. `App.SyncWinEventMonitor` SHALL restore `CaptureAllowed` when returning to idle during a transient hook-install retry.

#### Scenario: Keyboard context menu balances popup chrome depth
- **WHEN** a user opens a tab or split-composite context menu via `Apps` or `Shift+F10` and dismisses it
- **THEN** `_popupChromeDepth` returns to `0` and post-popup z-order reconciliation runs normally

#### Scenario: Releasing the last guest during transient WinEvent retry restores capture admission
- **WHEN** `WinEventMonitor.Start` fails transiently and the last captured guest is released before the retry timer fires
- **THEN** `SyncWinEventMonitor` stops the retry timer and restores `CaptureAllowed = true` provided journal storage is healthy and no permanent failure occurred

### Requirement: Split policy, layout coordinator, Unicode titles, and timers SHALL uphold defensive contracts
`SplitPresentationPolicy.FocusMember` and `SplitPresentationController.FocusMember` SHALL be no-ops while the pair is dormant; `DefinePair` SHALL forward `focusedMember` through `Reconfigure` and key policy identities on per-instance tokens rather than raw `Hwnd.ToString("X")`. `PresentationLayoutCoordinator.RequestRelayout` SHALL remain exception-safe. `NativeMethods.GetWindowTextLength` SHALL use `CharSet.Unicode`, `WinEventMonitor.OnWinEvent` SHALL fast-reject non-reorder child events before calling `GetDesktopWindow()`, `ReplaceableDispatcherTimer` SHALL clear `_timer` after one-shot completion, and Win32 error codes SHALL be captured before clobbering calls in `HotkeyService.Register` and `NativeMethods.GetWindowRect`.

#### Scenario: Dormant FocusMember is rejected without corrupting active guest
- **WHEN** `FocusMember` is called while `PairPresented` is `false`
- **THEN** the split state and active non-member guest remain unchanged

#### Scenario: Emoji window titles are measured with Unicode length
- **WHEN** `NativeMethods.GetWindowTextString` reads a title containing multi-code-unit emoji
- **THEN** `GetWindowTextLength` uses `CharSet.Unicode` and returns the complete untruncated title
