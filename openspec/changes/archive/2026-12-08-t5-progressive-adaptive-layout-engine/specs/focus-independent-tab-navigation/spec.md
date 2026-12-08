## ADDED Requirements

### Requirement: Composite tab navigation SHALL cycle forward and backward across all presented panes
`TabNavigationPolicy.ResolveCtrlTab` SHALL accept an ordered list of 2 to 4 presented composite members and cycle forward (`Ctrl+Tab`) or backward (`Ctrl+Shift+Tab`) through them in deterministic slot order, while preserving ordinary tab-strip navigation when no composite is presented.

#### Scenario: Ctrl+Shift+Tab cycles backward through a 3-pane layout
- **WHEN** a 3-pane composite `[A, B, C]` is presented with `A` focused and the user presses `Ctrl+Shift+Tab`
- **THEN** focus moves to `C` without hiding `A` or `B`
