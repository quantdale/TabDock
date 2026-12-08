# Tasks: T6 — Native-Premium WPF Experience

## 1. Adaptive Theme System & Live High Contrast / Reduced Motion
- [ ] 1.1 Create `Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, and `Themes/Theme.HighContrast.xaml` (`SystemColors.*BrushKey`), tokenize raw hex overlays in `App.xaml`/`MainWindow.xaml`, and migrate `{StaticResource Td...Brush}` to `{DynamicResource Td...Brush}`.
- [ ] 1.2 Implement `Services/ThemeService.cs` (`System`/`Dark`/`Light` + top-precedence `SystemParameters.HighContrast`), live `SystemEvents.UserPreferenceChanged` + `SystemParameters.StaticPropertyChanged` sync, live `MotionProfile.IsReducedMotion` + theme-refresh hooks, `WindowChromeTheme.ApplyTheme`, and dynamic `NativeHwndHost` `WM_ERASEBKGND` void brush (with guaranteed GDI brush disposal); add unit tests.

## 2. Compact 2-Row Chrome & Settings Surface
- [ ] 2.1 Refactor `Views/ContainerWindow.xaml` `WorkspaceBand` to fold `GroupSelector` and `SplitAffordance` inline left of `TabsListBox` (`<= 80` DIP Comfortable / `<= 72` DIP Compact), preserving `CaptionBand` `* Auto *` geometry and all existing `AutomationId`s.
- [ ] 2.2 Implement `Views/SettingsWindow.xaml`, `Views/SettingsWindow.xaml.cs`, and `ViewModels/SettingsViewModel.cs` (`AutomationId="SettingsWindow"`, `Ctrl+,`) covering Appearance, Shortcuts (searchable table + conflict badges + Restore Defaults), Tabs & Layouts, Workspaces & Opt-In Automation, and Diagnostics; wire entry points from `MainWindow` and `ContainerWindow`.

## 3. Accessibility, Airspace & Copy Polish
- [ ] 3.1 Fix `EmptyStateOverlay` move/resize tracking and keyboard reachability; cut `AGENTS.md`-violating taglines/helper copy (`"Your windows belong here"`, `"Add a window to begin."`, permanent healthy-state hotkey footer); unify `"Workspace"` vocabulary across menus/dialogs/picker while preserving `AutomationId`s.
- [ ] 3.2 Fix `TdCheckBox` focus layout shift, `MotionProfile.EnableCheckmarkFeedbackProperty` ownerType (`typeof(MotionProfile)`), rename Escape/Enter redundant saves, `>= 11px` minimum font sizes, and missing `AutomationId`s.
- [ ] 3.3 Cross-cutting T6 qualification gate: update `FrontendDesignContractTests` and `FrontendInteractionRegressionTests` for Dark/Light/High-Contrast contrast & layout fixtures (`420x300` and `980x640`), verify live reduced-motion and `NativeHwndHost` GDI brush disposal (`--resource-headless` handle stability), verify zero `TABDOCK_TRACE_BINDINGS` errors, inspect rendered PNGs across themes/sizes, and run `scripts/validate.ps1 -Configuration Release -Ci -Publish` + `ValidationDriver --selftest all`.
