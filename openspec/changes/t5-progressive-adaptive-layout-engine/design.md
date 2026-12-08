# Design: T5 — Progressive Adaptive Layout Engine

## Single Coherent Model (No Parallel Split Systems)
Replace the binary `(Left, Right, PairPresented)` tuple inside `SplitPresentationPolicy` / `SplitPresentationController` with one clean immutable model (`Models/LayoutComposite.cs`):

```csharp
public enum LayoutPresetKind
{
    Single,
    DualColumns,    // [0 | 1]
    DualRows,       // [0 / 1]
    TripleMainLeft, // [0 | (1 / 2)]
    TripleMainTop,  // [0 / (1 | 2)]
    TripleColumns,  // [0 | 1 | 2]
    QuadGrid        // [(0 | 1) / (2 | 3)]
}

public sealed record LayoutComposite(
    Guid CompositeId,
    LayoutPresetKind Preset,
    IReadOnlyList<string> SlotMemberIds,
    double PrimaryRatio,
    double SecondaryRatio,
    int DividerThicknessPx,
    string? TemporarilyMaximizedMemberId = null);
```

## Shepherd N-Pane Authority Generalization
- `WindowShepherdService.PositionGuestsDeferred(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd)`: validates each guest immediately before queuing `DeferWindowPos`, chains `HWND_TOP -> pane[0] -> ... -> pane[n-1] -> containerHwnd`, and isolates per-pane F11 fullscreen bypass so one misbehaving browser never freezes sibling panes.
- `GuestDpiPositionScope.EnterForWindows(ReadOnlySpan<IntPtr> hwnds)`: succeeds atomically whenever all panes share the same thread-context requirement (`Unaware` vs `System|PerMonitor`).
- `ZOrder.IsChainOrdered(ReadOnlySpan<IntPtr> chain, Func<IntPtr, IntPtr> getNext)`: single O(W) walk verifying relative ordering of `N+1` windows while tolerating interleaved invisible/IME helper HWNDs.
- `GuestPresentationDriftPolicy.EvaluateLayout(ReadOnlySpan<GuestDriftInput> panes, bool shouldBeVisible)` & `GuestLifecycleService.IsMemberPresented(match)`: replace binary `IsInSplit` / `left*` / `right*` branches.

## Shepherd-Safe Interactive Splitter
- When `DividerThicknessDip > 0` (default `4` DIPs scaled to physical px, configurable to `0` for flush abutment), `LayoutGeometryEngine` reserves an exact physical gutter between adjacent panes.
- `ContainerWindow` positions a thin, non-activating owned splitter `Popup` strictly inside that physical gutter (never reparenting guests). Dragging clamps the live ratio via `LayoutGeometryEngine.ClampRatioForMinima` and commits through `RequestRelayout()` (one coalesced Render pass per frame).

## Incremental Rollout & Persistence
- **Phase 5A:** Dual-pane Vertical/Horizontal + adjustable ratio + swap + presets + keyboard nudge + gutter + `state.json` v3 `PersistedLayoutState`.
- **Phase 5B:** 3- and 4-pane presets + recursive min-size propagation + graceful degradation + `TabNavigationPolicy` N-pane cycling.
- **Phase 5C:** Multiple disjoint persistent composites per workspace (`GroupViewModel.DisplayTabs` supporting N `CompositeTabViewModel`s) + temporary pane maximize + monitor-disconnect fallback.
- **Regression lock:** All existing 2-pane 50/50 split unit tests (`SplitPresentationPolicyTests`, `SplitPresentationControllerTests`, `GeometryTests`, `SplitAffordancePolicyTests`) remain 100% passing as special cases of `DualColumns(0.5, dividerPx: 0)`.
