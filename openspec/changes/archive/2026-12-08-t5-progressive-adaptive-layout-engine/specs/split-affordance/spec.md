## MODIFIED Requirements

### Requirement: Split affordance SHALL project presented and dormant actions

When a relationship is presented, the affordance (`AutomationId="SplitAffordance"`) SHALL expose focus LEFT and focus RIGHT (or slot-named) actions labeled with actual member titles (e.g., `"Focus Left: Terminal"`), Swap panes, Vertical/Horizontal orientation toggle, ratio presets (`50/50`, `60/40`, `70/30`), bounded 3/4-pane preset actions when sufficient tabs exist, temporary pane maximize/restore, and end split actions as applicable. When a relationship is dormant, the affordance SHALL expose member-titled resume/show split actions and end split (supporting multiple disjoint composites when defined). Actions SHALL preserve slot identity, dormant relationships, composite behavior, existing member-removal semantics, and all existing `AutomationId`s (`SplitAffordance`, `SplitHalfLeft`, `SplitHalfRight`, `SplitCloseLeft`, `SplitCloseRight`, `SplitCompositeItem`), routed exclusively through `SplitPresentationController` with zero duplicate state authority.

#### Scenario: Presented pair exposes focus and end actions
- **WHEN** a split pair is presented
- **THEN** the affordance exposes member-titled focus LEFT, focus RIGHT, Swap panes, orientation toggle, ratio presets, and end split, and focusing a member keeps both panes presented

#### Scenario: Dormant pair exposes resume and end actions
- **WHEN** a split relationship is dormant behind an unrelated active tab
- **THEN** the affordance exposes member-titled resume/show actions and end split; resuming restores the pair through the existing guarded path

#### Scenario: Ending dormant split retains the unrelated active tab
- **WHEN** the user ends a dormant relationship
- **THEN** the relationship is cleared, the unrelated active tab remains the full-width active guest, and former members return to ordinary hidden tabs

#### Scenario: Member removal invalidates an open affordance safely
- **WHEN** a split member leaves while the split menu/control is open
- **THEN** stale actions become no-ops, the pair is cleared through existing member-removal semantics, and any survivor promotion/dormant non-member preservation remains unchanged
