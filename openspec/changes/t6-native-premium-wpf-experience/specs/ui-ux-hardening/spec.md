## MODIFIED Requirements

### Requirement: Native content marker SHALL paint the shared content-void color
The container's native content-area marker HWND SHALL fill with the same RGB color as the active theme's shared WPF content-void token (`TdContentVoidBrush`) across Dark, Light, and High Contrast themes via dynamic `WM_ERASEBKGND` brush updates (disposing replaced GDI brushes deterministically in `DestroyWindowCore` / on theme switch). Because that marker is a child HWND, it paints above WPF siblings and is the visible void whenever a guest does not fully cover the content rect, including an empty workspace around the empty-state overlay, an empty workspace whose overlay is closed because the container is inactive or the inline capture panel is open, tab-switch gaps, and layout gaps. The marker's window class name SHALL remain the existing externally-discoverable content-host class (`TabDockContentHost`) so production geometry queries and the validation harness keep a single HWND identity.

The structural contract suite SHALL fail if any theme's `TdContentVoidBrush` token, the native content-host void-brush sync, or the host class name used for discovery disagree.

#### Scenario: Empty workspace void matches the shared token
- **WHEN** a container is open with zero captured tabs and the empty-state overlay is centered over the content area
- **THEN** the visible field around that overlay is the active theme's `TdContentVoidBrush` color, not the retired `#1E1E1E` host fill

#### Scenario: Inactive empty workspace shows the token void
- **WHEN** an empty container loses activation (the overlay's `IsActive` condition closes the popup) or the inline capture panel opens over an empty workspace
- **THEN** the fully uncovered native marker still paints the active theme's `TdContentVoidBrush` color

#### Scenario: Uncovered content rect does not flash the old host color
- **WHEN** the content marker is momentarily uncovered during a tab switch or layout gap
- **THEN** any visible native fill is the active theme's `TdContentVoidBrush` color

#### Scenario: Token and native COLORREF stay in lockstep
- **WHEN** the structural frontend contract tests run across Dark, Light, and High Contrast themes
- **THEN** they fail if `TdContentVoidBrush` in the active theme dictionary disagrees with `NativeHwndHost`'s rendered void color, or if the host class name used for discovery has changed

#### Scenario: Content-host identity is preserved
- **WHEN** production code or the validation harness locates the content-area marker by its known class name
- **THEN** that class name is unchanged and the marker remains a non-focusable, never-reparented child HWND

## ADDED Requirements

### Requirement: Container chrome SHALL fold workspace and split controls inline to reclaim vertical viewport
`ContainerWindow` SHALL place `Workspace ▾` (`AutomationId="GroupSelector"`) and `Split ▾` (`AutomationId="SplitAffordance"`) inline to the left of `TabsListBox` in `WorkspaceBand` rather than on a separate 37px toolbar row, maintaining total vertical chrome at `<= 80` DIPs in Comfortable density and `<= 72` DIPs in Compact density while preserving `CaptionBand`'s `* Auto *` centered title geometry, `CaptionHeight="38"`, and all existing `AutomationId`s.

#### Scenario: Container chrome height stays compact at minimum window size
- **WHEN** `ContainerWindow` is rendered at minimum size (`420x300`) in Comfortable density
- **THEN** `CaptionBand` plus `WorkspaceBand` consume `<= 80` DIPs total, `GroupSelector` and `SplitAffordance` remain visible and clickable, and `CaptionCenteringTests` passes

### Requirement: TabDock SHALL provide a dedicated Settings surface and clean accessible chrome
TabDock SHALL expose `Views/SettingsWindow.xaml` (`AutomationId="SettingsWindow"`, `Ctrl+,`) covering Appearance, Shortcuts (searchable table with conflict badges and Restore Defaults), Tabs & Layouts, Workspaces & Opt-In Automation, and Diagnostics. `EmptyStateOverlay` SHALL track container `LocationChanged`/`SizeChanged` and remain keyboard-reachable. Permanent taglines and redundant helper text (`"Your windows belong here"`, `"Add a window to begin."`, permanent healthy-state hotkey footer) SHALL be removed, UI copy SHALL standardize on `"Workspace"`, `TdCheckBox` focus SHALL NOT shift layout by changing `BorderThickness`, and UI typography SHALL stay `>= 11px`.

#### Scenario: Moving an empty container keeps EmptyStateOverlay aligned
- **WHEN** a user drags or resizes an open empty container window
- **THEN** `EmptyStateOverlay` repositions immediately to stay centered over the content area without detaching
