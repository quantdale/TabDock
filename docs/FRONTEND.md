# TabDock — Frontend Guide

Maintainer reference for the WPF frontend: the theme dictionaries and shared design system, the native window chrome and airspace contracts the Shepherd model depends on, and the automation contracts `ValidationDriver` and accessibility tooling rely on.

---

## Where the UI Lives

| Surface | Window | Contents |
| --- | --- | --- |
| Launcher | `Views/MainWindow.xaml` | Workspace list, capture entry point, Settings button, pending-recovery and admission banners |
| Picker | `Views/CapturePickerWindow.xaml` | Standalone capture flow (hotkey/launcher): filter, destination, elevated-window badges, footer |
| Container | `Views/ContainerWindow.xaml` | Custom-chrome workspace window: true-centered caption, tabs/composites, split affordance, inline capture & restore panels, empty state |
| Settings | `Views/SettingsWindow.xaml` | Theme/density/motion preferences, split defaults, startup-to-tray toggle, 9 customizable global shortcuts |
| Quick Switcher | `Views/QuickSwitcherPopup.xaml` | Keyboard-first workspace/tab jump popup (`Ctrl+Alt+P`) |
| Workspace Close | `Views/WorkspaceCloseDialog.xaml` | Safe prompt choosing between **Undock All (Keep Apps Running)** and **Close All Apps** |

`App.xaml` owns shared control styles and typography. Palette brushes live in `Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, and `Themes/Theme.HighContrast.xaml`, swapped at runtime by `Services/ThemeService.cs`. Window-local resources exist only for surface-specific chrome (such as caption buttons, chrome pills, and tab-close styles in `Views/ContainerWindow.xaml`).

---

## Themes & Design Tokens (`Themes/Theme.*.xaml` + `App.xaml`)

Color resources are `SolidColorBrush` entries prefixed `Td` and resolved via `DynamicResource` so runtime switching between Dark, Light, and OS High Contrast updates every open surface immediately:

- **Theme dictionaries:** `Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, and `Themes/Theme.HighContrast.xaml`. Every `SolidColorBrush` in `Theme.Dark.xaml` and `Theme.Light.xaml` MUST specify `po:Freeze="True"` (enforced by `ArchitectureInvariantsTests.ThemeDictionary_AllSolidColorBrushesSpecifyFreezeTrue`).
- **Surfaces:** `TdWindowBackgroundBrush`, `TdChromeBrush`, `TdSurfaceBrush`, `TdSurfaceRaisedBrush`, `TdSurfaceInteractiveBrush`, `TdSurfaceHoverBrush`, `TdInputBrush`, `TdContentVoidBrush`.
- **Decorative & control edges:** `TdBorderBrush`, `TdBorderStrongBrush`. Enabled control boundaries use `TdControlBorderBrush` independently of card decoration; unchecked selection-control boundaries are tested at >= 3:1 contrast against input, row, and selected-row fills.
- **Text hierarchy:** `TdTextBrush`, `TdTextMutedBrush`, `TdTextSubtleBrush`.
- **Accent & selection:** `TdAccentBrush`, `TdAccentTextBrush`, `TdAccentSoftBrush`, `TdPrimaryFillBrush`. Hover/press feedback is supplied by hit-test-transparent template overlays and `Infrastructure/MotionProfile.cs` — never copy animated brushes into local `Background`/`BorderBrush`.
- **Focus & split state:** `TdFocusBrush`, `TdSplitActiveBrush`, `TdSplitHoverBrush`. Semantic state and keyboard focus remain independent.
- **Status & scroll:** `TdWarningBrush`, `TdWarningSurfaceBrush`, `TdWarningBorderBrush`, `TdWarningIconSurfaceBrush`, `TdDangerBrush`, `TdDangerSurfaceBrush`, `TdDangerBorderBrush`, `TdDangerHoverBrush`, `TdScrollThumbBrush`, `TdScrollThumbHoverBrush`.

Typography: UI text uses `Segoe UI Variable Text, Segoe UI` (display headings add `Segoe UI Variable Display`); monospace diagnostics use `Cascadia Mono, Consolas`; caption glyphs use `Segoe Fluent Icons, Segoe MDL2 Assets`. Text styles: `TdHeading` (22), `TdSubheading` (15), `TdSectionLabel` (11 semi-bold), `TdBodyMuted` (12).

---

## Component Styles & Keyboard Routing

- **Keyed styles:** `TdCard`, `TdBadge`; `TdButton` (base) with `TdPrimaryButton`, `TdSecondaryButton`, `TdGhostButton`, `TdToolbarButton`, `TdDangerButton`; `TdTextBox`, `TdComboBox`, `TdCheckBox`, `TdListItem`, `TdFocusVisualStyle`, `TdScrollThumb`, `TdVerticalScrollBar`, `TdHorizontalScrollBar`.
- **Implicit styles (system-theme-leak suppression — do not remove):** `ContextMenu`, `MenuItem`, `Separator`, `ToolTip`, `ComboBoxItem`, `ScrollBar`, and app-level `ListBoxItem` alignment defaults.
- Buttons and inputs communicate focus without growing borders or shifting content. `FocusVisualStyle` is nulled where a custom cue exists.
- `Infrastructure/CaptureSelection.cs` (`CaptureSelection.EnableRowKeyboard`) forwards unmodified Space on a focused capture row to its candidate's checked state, leaves focused checkboxes to native activation, and ignores repeated toggles. Launcher Enter falls back to the selected workspace only from a navigation container; a nested Open button keeps its row-specific command.
- Search does not remove checked targets from capture. Summaries disclose nonzero hidden-selection counts; bulk Clear removes all checks without clearing the search query; trimmed titles/paths remain available as tooltips.

---

## Adaptive Window Chrome (`Infrastructure/WindowChromeTheme.cs`)

- Standard-chrome windows (`Views/MainWindow.xaml.cs`, `Views/CapturePickerWindow.xaml.cs`, `Views/SettingsWindow.xaml.cs`, `Views/WorkspaceCloseDialog.xaml.cs`) call `WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme)` from `SourceInitialized` (and re-apply on runtime theme changes).
- `WindowChromeTheme.ApplyTheme` sets DWM attributes in strict order — `DWMWA_USE_IMMERSIVE_DARK_MODE` (`20`) **before** `DWMWA_SYSTEMBACKDROP_TYPE` (`38`) and `DWMWA_WINDOW_CORNER_PREFERENCE` (`33`), followed by caption/text/border colors (or `DWMWA_COLOR_DEFAULT` in High Contrast). This ordering prevents white non-client frame flashes on dark window creation and is locked by `ArchitectureInvariantsTests.WindowChromeTheme_AppliesImmersiveDarkModeBeforeBackdropAndCorners`. All `DWMWA_*` constants live in `NativeMethods.cs`.
- `Views/ContainerWindow.xaml` uses custom `WindowChrome` with `CaptionHeight="38"` and a true-centered `* Auto *` title grid. `CaptionCenteringTests` locks the geometry; do not restructure the caption columns.
- Any new standard-chrome window MUST call `WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme)` in `SourceInitialized`.

---

## Airspace Rule & Dynamic Void Brush (`Infrastructure/NativeHwndHost.cs`)

The container's native content marker (`NativeHwndHost`, class `TabDockContentHost`) is a child HWND and always paints above WPF siblings. Any overlay that must appear over it must live in a `Popup` (see `EmptyStateOverlay`, an activation-gated popup that closes while the inline capture panel is open). A sibling `Grid` child is invisible at runtime even though the XAML designer renders it; `FrontendDesignContractTests` guards the nesting.

Because the marker paints above siblings, its native background is the visible void wherever no guest covers the content rect (empty workspace, tab-switch gaps, layout gaps):

- `Views/ContainerWindow.xaml` binds `NativeHwndHost.VoidBrush="{DynamicResource TdContentVoidBrush}"`.
- `NativeHwndHost` registers `VoidBrushProperty` / `VoidColorProperty` and handles `WM_ERASEBKGND` with a per-instance solid GDI brush matching the active theme (`Dark` `#07090D` → `0x000D0907`, `Light` `#E6E8F0` → `0x00F0E8E6`, or OS High Contrast window color), deterministically calling `DeleteObject` whenever the brush is replaced or the host window is destroyed (zero GDI handle leaks).
- The fallback class brush registered in `RegisterClassEx` matches Dark `TdContentVoidBrush` (`0x000D0907`) and is locked by `FrontendDesignContractTests.NativeContentHostFillMatchesSharedContentVoidToken`.

---

## Automation Contracts

`ValidationDriver` locates controls by AutomationId first; removing or renaming an ID is a breaking change. `FrontendDesignContractTests` and `ReleaseCandidateUiContractTests` lock the load-bearing set:

- **Launcher:** `LauncherCaptureButton`, `LauncherEmptyStateHeading`, `PendingRecoveryBanner`, `PendingRecoverySummary`, `PendingRecoveryInspectCommand`, `PendingRecoveryRecoverCommand`, `CaptureAdmissionStatus`, `TabNavigationAvailability`.
- **Picker:** `CaptureRefresh`, `CaptureSelectionSummary`, `CaptureGroupThese`, `CaptureCancel`, `CaptureAdmissionStatus`.
- **Container:** `ContentHost`, `GroupSelector`, `WorkspaceTabs`, `SplitAffordance`, `SplitHalfLeft`, `SplitHalfRight`, `TabClose`, `SplitCloseLeft`, `SplitCloseRight`, `SplitCompositeItem`, `AddWindowButton`, `CaptureRefresh`, `CaptureAddSelected`, `CapturePanel`, `EmptyStateOverlay`.
- **Runtime menus:** `NewGroup`, `RenameGroup`, `DeleteGroup`, `SplitAffordanceMenu`, `SplitCandidate`, `SplitScreen`, `ExitSplitScreen`, `PopOut`, `CloseWindow`.

Accessibility conventions: every interactive control and status region carries `AutomationProperties.Name` (plus `HelpText` when the action needs explanation); changing status regions use `LiveSetting`; `NativeHwndHost` is `Focusable="False"` so it is never a dead tab stop.

---

## Binding-Error Discipline

WPF binding failures log rather than throw. Keep the trace clean:

- Supply an explicit `DataContext="{x:Null}"` on panels whose `DataContext` is injected later (e.g., inline capture panel).
- Set explicit content alignment in app-level `ListBoxItem` defaults instead of relying on theme `FindAncestor` bindings.
- `Infrastructure/BindingTraceDiagnostics.cs` (`EnableIfRequested`) is opt-in: set `TABDOCK_TRACE_BINDINGS=<log path>`, exercise launcher/picker/container/settings, and confirm zero `System.Windows.Data Error` lines.

---

## Frontend Unit & Contract Tests

- `tests/UnitTests/ArchitectureInvariantsTests.cs` — frozen theme brushes (`Theme.Dark.xaml`/`Theme.Light.xaml`), DWM attribute ordering in `WindowChromeTheme.cs`.
- `tests/UnitTests/FrontendDesignContractTests.cs` — tokens, automation IDs, chrome wiring, airspace nesting, focus conventions, void brush sync.
- `tests/UnitTests/CaptionCenteringTests.cs` — true-centered `* Auto *` title geometry.
- `tests/UnitTests/BindingTraceDiagnosticsTests.cs` — opt-in binding trace diagnostics.
- `tests/UnitTests/FrontendInteractionRegressionTests.cs` — managed key routing, capture checked state, enabled-control contrast, inline candidate containment, minimum/default client layouts, hidden-target disclosure, destination keyboard focus. Optional `TABDOCK_REVIEW_RENDER_ROOT` writes off-screen WPF PNGs for review (no desktop screenshots, no `SendInput`).
- `tests/UnitTests/MotionFeedbackLifecycleTests.cs`, `MotionBrushAuthorityTests.cs`, `MotionColorStateTests.cs`, `FreezableBrushAuthorityTests.cs` — motion brush authority, clock cleanup, and collectability.
- For supervised runtime visual review on the live desktop, see [.agent/workflows/visual-evidence-review.md](../.agent/workflows/visual-evidence-review.md) and [TESTING.md](TESTING.md).
