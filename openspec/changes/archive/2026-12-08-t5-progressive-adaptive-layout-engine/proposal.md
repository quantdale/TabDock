## Why

TabDock's existing 2-pane 50/50 vertical split is tightly hardcoded across 9 layers (`SplitPresentationPolicy`, `SplitGeometry`, `SplitPresentationController`, `SplitAffordancePolicy`, `IPresentationOperations`, `WindowShepherdService`, `TabNavigationPolicy`, `SplitCompositeViewModel`, and `ContainerWindow`). Confirmed Owner Decision #4 directs evolving this into a progressive adaptive layout engine — strengthening existing persistent dual-pane semantics first, then adding horizontal/vertical orientation, adjustable divider ratios clamped to native guest minima, bounded 3- and 4-pane presets, and multiple persistent composites per workspace — while preserving Shepherd as the sole native mutation authority and keeping guests as independent top-level windows.

## What Changes

- **Generalize Shepherd N-Pane Native Authority (Zero Second Authority):** Extend `WindowShepherdService` (`PositionGuestsDeferred`, `PairVisibleGuestsInOrder`, `PairGuestsBelowPopup`, `IsForegroundWithinWorkspace`), `GuestDpiPositionScope.EnterForWindows(ReadOnlySpan<IntPtr>)`, `ZOrder.IsChainOrdered`, `GuestPresentationDriftPolicy.EvaluateLayout`, and `GuestLifecycleService.IsMemberPresented` to handle bounded `2..4` guests in one atomic `BeginDeferWindowPos` transaction.
- **Pure `LayoutGeometryEngine`:** Generalize `SplitGeometry` into `LayoutGeometryEngine` supporting `Single`, `DualColumns` (`[A | B]`), `DualRows` (`[A / B]`), `TripleMainLeft` (`[A | (B / C)]`), `TripleMainTop` (`[A / (B | C)]`), `TripleColumns` (`[A | B | C]`), and `QuadGrid` (`[(A | B) / (C | D)]`), preserving exact physical-pixel abutment, signed-origin safety, `long`-saturated min-content-size propagation, and `ClampRatioForMinima` (preventing divider drag from violating native `WM_GETMINMAXINFO` minima). Retain `SplitGeometry.Partition` as a compatibility wrapper.
- **Phase 5A — Enhanced Dual-Pane:** Vertical (`Left | Right`) and Horizontal (`Top / Bottom`) orientations, adjustable ratio (`0.15..0.85`), Swap panes, ratio presets (`50/50`, `60/40`, `70/30`), keyboard nudge (`Ctrl+Alt+[` / `]`), optional thin Shepherd-safe `4px` physical gutter splitter overlay (non-reparenting; `0px` flush option), named member titles in `Split ▾` (`Focus Left: {Title}`), and `state.json` v3 layout persistence.
- **Phase 5B — Bounded 3- & 4-Pane Presets:** Support 3- and 4-pane presets with graceful fail-closed degradation to fewer panes when available client/monitor work area cannot satisfy guest minima, plus `TabNavigationPolicy.ResolveCtrlTab` generalized across 2..4 presented panes honoring `backward`.
- **Phase 5C — Multiple Persistent Composites per Workspace:** Generalize `SplitPresentationPolicy`/`Controller` and `GroupViewModel.DisplayTabs` to support multiple disjoint persistent composites coexisting with ordinary tabs in one workspace (strict single-live-owner invariant: a live HWND belongs to at most one composite), temporary pane maximize/restore, and monitor-disconnect fallback.

## Capabilities

### New Capabilities

- `progressive-layout-engine`: Generalized Shepherd N-pane (2..4) atomic deferral, pure `LayoutGeometryEngine` with exact pixel-abutment & min-track clamping, vertical/horizontal adjustable dual-pane with swap and Shepherd-safe gutter, bounded 3/4-pane presets with predictable degradation, and multiple disjoint persistent composites per workspace persisted in `state.json` v3.

### Modified Capabilities

- `split-affordance`: Display member titles in focus/resume items, expose orientation/swap/ratio presets and bounded 3/4-pane preset controls, and project multi-composite resume/end actions without changing existing `AutomationId`s.
- `focus-independent-tab-navigation`: Generalize `TabNavigationPolicy.ResolveCtrlTab` to cycle forward and backward across 2..4 presented panes in a composite layout.

## Impact

- **Affected Code:** `Services/WindowShepherdService.cs`, `Services/GuestDpiPositionScope.cs`, `Services/ZOrder.cs`, `Services/GuestPresentationDriftPolicy.cs`, `Services/GuestLifecycleService.cs`, `Services/IPresentationOperations.cs`, `Services/SplitGeometry.cs`, `Services/LayoutGeometryEngine.cs` (new), `Models/SplitPresentationPolicy.cs`, `Models/LayoutComposite.cs` (new), `Services/SplitPresentationController.cs`, `Services/SplitAffordancePolicy.cs`, `Services/TabNavigationPolicy.cs`, `ViewModels/SplitCompositeViewModel.cs`, `ViewModels/GroupViewModel.cs`, `Views/ContainerWindow.xaml`, `Views/ContainerWindow.xaml.cs`, `Views/ContainerWindow.Split.cs`, `Models/Diagnostics.cs`.
- **Dependencies:** Depends on `t2-architecture-settings-and-hotkey-foundation` (`state.json` v3 `PersistedLayoutState`, `SettingsService` layout defaults). Parallelizable with T3/T4 after T2.
- **Non-Goals:** No arbitrary N-way tiling tree (>4 panes), no guest reparenting or stretched screenshot fakes, no global `Ctrl+Alt+Left/Right` hotkey registration (graphics-driver collision), no force-closing guests to resolve minimum-size refusal.
