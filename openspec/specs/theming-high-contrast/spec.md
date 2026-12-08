# theming-high-contrast

## Purpose
Covers TabDock's live adaptive theming engine (`System`, `Dark`, `Light`, and top-precedence automatic Windows High Contrast via `SystemParameters.HighContrast`), live reduced-motion tracking, synchronized DWM window chrome, and lockstep `NativeHwndHost` void-brush updates.

## Requirements

### Requirement: TabDock SHALL support System, Dark, Light, and automatic High Contrast themes live
`ThemeService` SHALL resolve the active palette from `UserSettings.Appearance.ThemeMode` (`System` | `Dark` | `Light`), with `SystemParameters.HighContrast == true` unconditionally taking highest precedence and mapping `Td*` tokens to `SystemColors.*BrushKey`. Theme transitions SHALL apply live via `{DynamicResource Td...Brush}` without restarting TabDock, update `WindowChromeTheme` (`DWMWA_USE_IMMERSIVE_DARK_MODE`), and update `NativeHwndHost`'s `WM_ERASEBKGND` void brush in lockstep with `TdContentVoidBrush`.

#### Scenario: Enabling Windows High Contrast switches tokens to SystemColors without restart
- **WHEN** `SystemParameters.HighContrast` transitions to `true` while TabDock is running
- **THEN** `ThemeService` swaps in `Theme.HighContrast.xaml`, clears custom DWM caption overrides so native OS High Contrast chrome renders, and repaints `NativeHwndHost` with the system window background

#### Scenario: Switching Dark to Light updates DWM chrome and NativeHwndHost void color
- **WHEN** a user selects `Light` theme in Settings
- **THEN** `Theme.Light.xaml` becomes active, `WindowChromeTheme` sets `DWMWA_USE_IMMERSIVE_DARK_MODE = 0`, and `NativeHwndHost` invalidates and paints the matching light `TdContentVoidBrush`

### Requirement: Reduced motion SHALL track live OS animation preferences and user overrides
`MotionProfile.IsReducedMotion` SHALL evaluate live `SystemParameters.ClientAreaAnimation` (invalidated via `SystemParameters.StaticPropertyChanged`) combined with `UserSettings.Appearance.ReduceMotionOverride`, never caching the startup value permanently.

#### Scenario: Disabling Windows animation effects takes effect immediately
- **WHEN** the OS toggles `SystemParameters.ClientAreaAnimation` to `false` while TabDock is open
- **THEN** `MotionProfile.IsReducedMotion` immediately returns `true` and suppresses entrance/hover/press animations without restarting
