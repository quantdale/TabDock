## MODIFIED Requirements

### Requirement: Global tab navigation SHALL use the reserved PageUp/PageDown shortcuts

TabDock SHALL default global previous/next TabDock-tab navigation to `Ctrl+Alt+PageUp` and `Ctrl+Alt+PageDown` (with repeated-key suppression `MOD_NOREPEAT`), retain local `Ctrl+Tab` and `Ctrl+Shift+Tab` behavior, and support user-configurable `HotkeyAction` and `HotkeyGesture` bindings via `HotkeyService` and `HotkeyRegistrationPolicy` with live `ApplyBindings(...)` rebinding over the existing message-only `HwndSource`, per-action registration status (`Registered`, `ExternalConflict`, `InternalConflict`, `InvalidGesture`, `Disabled`, `Win32Error`), duplicate internal binding rejection, and graphics-driver collision protection for `Ctrl+Alt+Left`/`Ctrl+Alt+Right`.

#### Scenario: Global next and previous navigate in the shared tab order
- **WHEN** a scoped global next or previous shortcut is received for a group with multiple tabs
- **THEN** the same canonical tab-navigation decision used by local Ctrl+Tab navigation selects the corresponding next or previous target, including wraparound

#### Scenario: Presented split preserves pair cycling
- **WHEN** global navigation is received while a split pair is presented
- **THEN** navigation cycles the pair members using LEFT/RIGHT identity semantics and does not use presentation-strip indices

#### Scenario: Dormant split preserves relationship semantics
- **WHEN** global navigation is received while a split relationship is dormant
- **THEN** navigation follows the ordinary authoritative tab order and any member activation uses the existing dormant-resume path

#### Scenario: Live rebinding updates a shortcut without restarting TabDock
- **WHEN** a user changes the capture shortcut from `Ctrl+Alt+G` to `Ctrl+Alt+K` and applies settings
- **THEN** `HotkeyService` unregisters the previous binding, registers `Ctrl+Alt+K` on the live `HwndSource`, and reports `Registered`

#### Scenario: Duplicate internal binding is rejected before Win32 registration
- **WHEN** two `HotkeyAction` entries are assigned the same `HotkeyGesture`
- **THEN** `HotkeyRegistrationPolicy` classifies the conflict as `InternalConflict` and preserves the prior valid registrations
