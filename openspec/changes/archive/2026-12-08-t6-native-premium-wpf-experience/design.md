# Design: T6 — Native-Premium WPF Experience

## Design Research Lock (Refero + Windows 11 Fluent)
- **Settings & Searchable Shortcuts:** Refero Missive `dfb71cf0-3983-4b8a-b0e2-80d0d8b89c53` (dark grouped preferences + searchable keybindings table + Restore Defaults) and Dona `39d8e3de-f09e-4d21-b03f-880df33e4100` (clean Appearance/Shortcuts navigation).
- **Theme & Reduced-Motion Controls:** Refero Clearful `79fefc18-0a0e-4b8f-9767-5663951dd602` (System/Light/Dark mode selector) and Rise `23dad935-e5a0-4b4f-8da6-02f9f3894327` (reduced-motion toggle).
- **Platform Adaptation:** Refero covers web/iOS apps; TabDock adapts these patterns to native Windows 11 Fluent / WPF conventions (Segoe UI Variable, crisp 1px borders, zero glassmorphism/backdrop blur overhead, native `SystemColors` in High Contrast).

## Technical Architecture
1. **Theme Dictionaries & Dynamic Void Brush:**
   - `App.xaml` merges a swappable `ThemeDictionary` (`Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, `Themes/Theme.HighContrast.xaml`).
   - Replace hardcoded hex brushes (`App.xaml:125,127,151,364,413`, `MainWindow.xaml:176`) with semantic tokens (`TdHoverOverlayBrush`, `TdPressedOverlayBrush`, `TdRowHoverOverlayBrush`, `TdPrimaryForegroundBrush`, `TdAccentGlyphForegroundBrush`).
   - `NativeHwndHost` exposes a `VoidColor` dependency property bound to `{DynamicResource TdContentVoidBrush}` and handles `WM_ERASEBKGND` with a per-instance GDI `CreateSolidBrush` recreated + `InvalidateRect` on color change and destroyed in `DestroyWindowCore` (zero GDI handle leaks).
   - `MotionProfile.WireBorder` re-reads base brush tokens on `ThemeService.ThemeChanged` so hover/press animations never flash stale dark colors in Light mode.
2. **2-Row Compact Chrome:**
   - Move `GroupSelector` and `SplitAffordance` to `DockPanel.Dock="Left"` inside `WorkspaceBand`, separated from `TabsListBox` by a subtle `1px` vertical divider, and dock `TabOverflowButton` on `DockPanel.Dock="Right"`.
   - `CaptionBand` (`* Auto *`, `CaptionHeight="38"`) remains untouched so `CaptionCenteringTests` stays 100% intact.
3. **A11y & Hygiene Fixes:**
   - `EmptyStateOverlay`: hook `LocationChanged`/`SizeChanged` to nudge `HorizontalOffset` (`+0.01` / `0`) forcing WPF Popup reposition, and provide keyboard-accessible `"Add windows"` activation from the empty container (`Tab` stop or direct `Enter`/`Alt+A`).
   - `TdCheckBox`: render focus ring via an overlay `Border` with constant `BorderThickness="1"` instead of growing to `2px`.
   - `MotionProfile.cs:182`: fix `EnableCheckmarkFeedbackProperty` `ownerType` from `typeof(TextBlock)` to `typeof(MotionProfile)`.
   - `ContainerWindow` rename: add `bool _cancelingRename` guard so Escape never triggers `LostFocus -> SaveState()` and Enter saves exactly once.

## Visual & Accessibility Verification Plan (Phase B)
- Render off-screen WPF fixtures (`TABDOCK_REVIEW_RENDER_ROOT`) at minimum (`420x300`) and default (`980x640`) sizes across **Dark**, **Light**, and **High Contrast** themes for `MainWindow`, `ContainerWindow`, `CapturePickerWindow`, and `SettingsWindow`.
- Run `FrontendDesignContractTests` (updating static-dark-only assertions to multi-theme contract assertions + contrast checks for both Dark and Light palettes) and `TABDOCK_TRACE_BINDINGS` verifying zero `System.Windows.Data Error` lines.
