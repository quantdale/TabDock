## ADDED Requirements

### Requirement: Tab strip and Quick Switcher SHALL provide roving keyboard focus and target-named actions
`TabsListBox` SHALL use roving keyboard focus (`KeyboardNavigation.TabNavigation="Once"`) with Left/Right arrow navigation across tabs and split halves instead of requiring 2N Tab stops. Inline `TabClose`, `SplitCloseLeft`, and `SplitCloseRight` buttons SHALL include the target tab's display title in `AutomationProperties.Name` (`"Pop out {Title}"`). `F2` SHALL initiate inline rename on the focused tab or workspace header, and `Ctrl+K` Quick Switcher SHALL support Up/Down/Enter/Escape keyboard operation with proper focus restoration on dismiss.

#### Scenario: Keyboard user traverses the tab strip with a single Tab stop
- **WHEN** a keyboard user presses `Tab` into `TabsListBox` containing 8 captured tabs
- **THEN** focus lands once on the active tab item, Left/Right arrows move between tabs, and pressing `Tab` again advances to the next chrome control without stepping through all 8 tabs and close buttons

#### Scenario: Close button announces the specific tab title to UI Automation
- **WHEN** UI Automation inspects `TabClose` on a tab titled `"Terminal"`
- **THEN** `AutomationProperties.Name` includes `"Terminal"` (e.g., `"Pop out Terminal"`)
