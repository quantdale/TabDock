# progressive-layout-engine

## Purpose

Provides a bounded progressive adaptive layout engine (1..4 panes) backed by `WindowShepherdService` as the sole native guest presentation and mutation authority, with exact physical-pixel geometry, PerMonitorV2 DPI-scaled splitters, min-track clamping, predictable degradation on viewport shrink or monitor disconnect, temporary pane maximize/restore, and multiple disjoint persistent composites per workspace persisted in `state.json` v3.

## Requirements

### Requirement: Shepherd SHALL position and z-order 2 to 4 pane layouts in one atomic native authority
`WindowShepherdService.PositionGuestsDeferred`, `PairVisibleGuestsInOrder`, `PairGuestsBelowPopup`, and `IsForegroundWithinWorkspace` SHALL accept an ordered list of 2 to 4 visible guests, positioning them in one `BeginDeferWindowPos` batch in physical screen pixels (`pane[0] -> pane[1] -> ... -> pane[n-1] -> containerHwnd`) with per-guest identity revalidation before each `DeferWindowPos` call. Guests SHALL remain independent top-level HWNDs with zero reparenting and zero parallel positioning authorities.

#### Scenario: Four-pane QuadGrid layout commits in one BeginDeferWindowPos batch
- **WHEN** a workspace presents a `QuadGrid` layout of 4 captured guests
- **THEN** Shepherd validates each guest's live identity, queues all 4 panes plus the container pin in one `DeferredWindowPositionBatch`, and verifies z-order chain ordering via `ZOrder.IsChainOrdered`

### Requirement: LayoutGeometryEngine SHALL guarantee exact pixel abutment, DPI-scaled splitters, min-track clamping, and predictable degradation
`LayoutGeometryEngine` SHALL compute physical-pixel rectangles for `Single`, `DualColumns`, `DualRows`, `TripleMainLeft`, `TripleMainTop`, `TripleColumns`, and `QuadGrid` with zero unintended overlaps, zero rounding gaps, explicit optional divider gutter (`0px` flush mode or DPI-scaled `4 DIP` physical gutter), signed-origin safety, and `long`-saturated minimum-content-size propagation. In `4px` gutter mode, the non-activating owned splitter SHALL scale cleanly with PerMonitorV2 DPI and expose accessible interaction targets without encroaching on guest client input. In `0px` flush mode, users SHALL remain able to resize splits via menu presets, keyboard nudging (`Ctrl+Alt+[` / `]`), and split-bar controls with zero guest-input interference. `ClampRatioForMinima` SHALL prevent interactive or keyboard divider adjustment from shrinking any pane below its native `WM_GETMINMAXINFO` minimum. When available work area cannot satisfy all panes' minima, TabDock SHALL degrade predictably (refusing or stepping down to fewer panes without closing any guest process) while retaining recoverable layout intent.

#### Scenario: Divider ratio adjustment clamps strictly to native guest minimum widths
- **WHEN** a user drags or nudges a dual-pane divider toward a guest whose `MinTrackSize.Width` is 500 px inside a 1000 px container
- **THEN** `ClampRatioForMinima` clamps the effective ratio so the guest's assigned width never drops below 500 px and no resize oscillation occurs

#### Scenario: Flush 0px mode remains keyboard- and preset-resizable without touching guest input
- **WHEN** a user configures `DividerThicknessDip = 0` (flush abutment) on a dual-pane split and presses `Ctrl+Alt+]` or chooses `60/40` in `Split ▾`
- **THEN** the split ratio updates smoothly with zero overlap, zero gap, and zero overlay window covering guest client hit-testing

#### Scenario: Insufficient viewport degrades a 4-pane preset safely
- **WHEN** a container is moved or resized onto a narrow monitor whose work area cannot fit all 4 panes' minimum widths
- **THEN** TabDock degrades predictably without overlapping guests or closing any guest process, and restores full layout when sufficient area returns

### Requirement: Workspaces SHALL support multiple disjoint persistent composites and temporary pane maximize
A workspace SHALL support one or more disjoint `LayoutComposite` groups coexisting with ordinary single-window tabs. A live captured HWND SHALL belong to at most one live composite at any time. Selecting a non-member tab or another composite SHALL journal-safely suspend the currently presented composite without destroying its membership; clicking any member of a dormant composite SHALL resume its exact arrangement. Users SHALL be able to temporarily maximize a single pane within a composite and restore the composite arrangement.

#### Scenario: Switching between two composites in one workspace preserves both arrangements
- **WHEN** workspace W contains disjoint composites `[A | B]` and `[C / D]` plus ordinary tab `E`
- **THEN** selecting `E` leaves both composites dormant, selecting `[C / D]` presents `C` and `D` in their saved horizontal split while `[A | B]` remains dormant, and clicking `A` resumes `[A | B]` with exact ratios
