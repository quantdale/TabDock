## Why

Our UI/UX audit confirmed that TabDock's container chrome currently consumes 3 rows (~116–127 DIPs vertical, or ~39–42% of window height at `MinHeight=300`), the entire application is hardcoded dark-only (`{StaticResource}` + `ApplyDarkChrome` + static `NativeHwndHost` brush) and breaks Windows High Contrast, `MotionProfile.DetectedReducedMotion` ignores live OS animation-setting changes, `EmptyStateOverlay` detaches on move/resize and is unreachable by Tab, no Settings surface exists, and several surfaces retain `AGENTS.md`-violating helper copy and `"Workspace"` vs `"Group"` vocabulary drift. Confirmed Owner Decision #5 directs an adaptive native-premium WPF experience grounded in Refero research and real Windows renders.

## What Changes

- **Adaptive Theme & High-Contrast Engine (`ThemeService`):** Split `App.xaml` brushes into `Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, and `Themes/Theme.HighContrast.xaml` (`SystemColors.*BrushKey`); migrate `{StaticResource Td...Brush}` → `{DynamicResource Td...Brush}` and tokenize hardcoded hex overlays; sync live `SystemEvents.UserPreferenceChanged` + `SystemParameters.StaticPropertyChanged` (including live `MotionProfile.IsReducedMotion` updates); generalize `WindowChromeTheme.ApplyTheme` (`DWMWA_USE_IMMERSIVE_DARK_MODE`); add dynamic `WM_ERASEBKGND` void-brush sync in `NativeHwndHost` matching `TdContentVoidBrush`.
- **Compact 2-Row Container Chrome:** Move `Workspace ▾` (`GroupSelector`) and `Split ▾` (`SplitAffordance`) from the dedicated 37px top toolbar row inline to the left of `TabsListBox` inside `WorkspaceBand`, reclaiming **37–42 DIPs** vertical guest viewport (~78 DIP Comfortable / ~70 DIP Compact) while preserving `CaptionBand`'s `* Auto *` true-centered title (`CaptionCenteringTests`), `CaptionHeight="38"`, and every existing `AutomationId`.
- **Dedicated Settings Window (`Views/SettingsWindow.xaml`, `Ctrl+,`):** Accessible from `MainWindow` header (`LauncherSettingsButton`) and `ContainerWindow`'s `Workspace ▾ -> Settings`. Organized into Appearance (Theme/Density/Reduced Motion), Shortcuts (searchable keybinding table + conflict badges + Restore Defaults per Refero Missive `dfb71cf0`), Tabs & Layouts, Workspaces & Opt-In Automation, and Diagnostics (Export Support Bundle / Open Logs).
- **Accessibility, Airspace & Copy Polish:** Track `LocationChanged`/`SizeChanged` and keyboard reachability on `EmptyStateOverlay`; remove `AGENTS.md`-violating taglines/helper text (`"Your windows belong here"`, `"Add a window to begin."`, permanent healthy-state hotkey footer); unify `"Workspace"` vocabulary across menus/dialogs/picker while preserving `AutomationId`s; fix `TdCheckBox` 1px focus layout shift, `MotionProfile.EnableCheckmarkFeedbackProperty` ownerType (`typeof(MotionProfile)`), rename Escape/Enter redundant saves, `>= 11px` minimum typography, and missing `AutomationId`s.

## Capabilities

### New Capabilities

- `theming-high-contrast`: Live adaptive System/Dark/Light theming with top-precedence Windows High Contrast (`SystemParameters.HighContrast`), live reduced-motion tracking, synchronized DWM window chrome, and lockstep `NativeHwndHost` void-brush updates.

### Modified Capabilities

- `ui-ux-hardening`: Compact 2-row container chrome (~70–78 DIPs), Comfortable/Compact density, dedicated `SettingsWindow` (`Ctrl+,`), airspace-safe `EmptyStateOverlay` tracking, unified `"Workspace"` copy without taglines/helper text, zero-shift checkbox focus, and `>= 11px` typography.

## Impact

- **Affected Code:** `App.xaml`, `Themes/Theme.Dark.xaml` (new), `Themes/Theme.Light.xaml` (new), `Themes/Theme.HighContrast.xaml` (new), `Services/ThemeService.cs` (new), `Infrastructure/WindowChromeTheme.cs`, `Infrastructure/NativeHwndHost.cs`, `Infrastructure/MotionProfile.cs`, `Views/SettingsWindow.xaml` (new), `Views/SettingsWindow.xaml.cs` (new), `ViewModels/SettingsViewModel.cs` (new), `Views/ContainerWindow.xaml`, `Views/ContainerWindow.xaml.cs`, `Views/MainWindow.xaml`, `Views/CapturePickerWindow.xaml`, `tests/UnitTests/FrontendDesignContractTests.cs`, `tests/UnitTests/FrontendInteractionRegressionTests.cs`.
- **Dependencies:** Depends on `t2-architecture-settings-and-hotkey-foundation`, `t3-advanced-tab-management`, `t4-intelligent-workspaces-and-templates`, and `t5-progressive-adaptive-layout-engine`.
- **Non-Goals:** No decorative artwork campaigns, no heavy acrylic/blur compositing that hurts contrast or frame time, no framework migration away from WPF.
