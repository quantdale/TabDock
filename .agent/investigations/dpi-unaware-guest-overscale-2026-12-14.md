# Investigation: DPI-unaware guests over-scaled on scaled monitors

**Date:** 2026-12-14  
**Branch:** `experiment/studio-reboot`  
**Status:** Fixed in product; physically re-verified (see "Verification").

## How it was found

The visual-evidence packets for `dual-monitor-mixed-dpi-transfer` and
`split-two-auto` (generated on 2026-12-14, never reviewed before) showed the
default GuineaPig guest (WinForms, no manifest: **DPI-unaware**) visually
shifted right/down inside the TabDock content area on the 120-DPI primary
monitor and overflowing the container's right edge, while the 96-DPI secondary
looked correct. All native assertions in those runs passed.

The identity-failure diagnostics from `global-tab-navigation` gave matching
numbers for one pig: `GetWindowRect` (driver, via `NativeMethods.GetWindowRect`)
= `256,53 1300x1087` = exactly the container content rect, but the UIA
bounding rectangle (physical) = `320,66 1625x1359` = **1.25×**.

The same visual offset reproduces with the untouched baseline executable
(`artifacts\owner-testing\win-x64-6e45b9d\TabDock.exe`, run
`7252ffe4-9980-4ea9-bd03-003f777c39e6`), so this is **pre-existing on `main`**,
not introduced by the Studio Reboot.

## Root cause (measured, not inferred)

A disposable, input-free probe (`scratch/dpiprobe`, PerMonitorV2 process, one
unaware GuineaPig) positioned the pig to the physical rect `256,160 800x600`
on the 120-DPI monitor and read it back three ways:

| Positioning call | GetWindowRect (PMv2) | GetWindowRect (unaware ctx) | DWM frame (physical) |
| --- | --- | --- | --- |
| `SetWindowPos` from **PMv2** context | `256,160 800x600` ✅ | `205,128 640x480` | `265,160 782x591` ✅ |
| `SetWindowPos` from **unaware** context | `320,200 1000x750` ❌ | `256,160 800x600` | `329,200 982x741` ❌ |

Cross-monitor moves from PMv2 (120→96, 96→120, single call, re-apply) all
landed exactly on the requested physical rect — no double scaling in either
direction. On the 96-DPI monitor both variants are identical.

`GuestDpiPositionScope` (introduced by `bc678ef`, record
`dpi-positioning-repair-provenance-2026-09-02.md`) switched the thread to
`DPI_AWARENESS_CONTEXT_UNAWARE` for unaware guests **while still passing the
physical rect**, so USER32 interpreted it as 96-DPI logical and multiplied by
the monitor scale. `NativeMethods.GetWindowRect` applied the same switch for
reads, returning the logical rect, which made every product self-check and
every driver geometry assertion agree with the wrong placement. That earlier
record states that no pre-fix failure was ever observed; its premise (PMv2
`SetWindowPos`/`GetWindowRect` are virtualized for unaware targets) is
contradicted by the measurement above.

## Fix

* `Services/GuestDpiPositionScope.cs`: never switches the thread DPI context;
  keeps fail-closed admission (unknown awareness / failed probe / zero HWND ⇒
  unavailable). Mixed-awareness batches are now atomic (one PMv2 context fits
  all awarenesses).
* `NativeMethods.GetWindowRect`: plain PMv2 read (physical for every target).
* `Services/WindowShepherdService.cs`: removed the now-impossible
  mixed-awareness branch in the deferred batch path.
* Tests rewritten to the measured contract (`GuestDpiPositionScopeTests`,
  `ShepherdNPaneGeneralizationTests`), including a regression guard that the
  unaware context is never requested. Min-track logical→physical scaling for
  unaware guests is a separate, unchanged boundary.

Because the ValidationDriver links the same `NativeMethods.cs`, its
`IsDocked`/content-rect assertions now read physical rectangles and are no
longer blind to this class of defect.

## Verification

See the session report for the exact post-fix runs (isolated storage, visual
packets reviewed at full resolution).

## Known Windows OS Limitation (Mixed-DPI Monitor Straddle)

If a DPI-unaware guest's requested physical rectangle simultaneously straddles
two monitors of different DPIs (e.g., `left=270` on a 120-DPI monitor and
`right=1995` on an adjacent 96-DPI monitor), Windows USER32 virtualizes the
two edges using their respective monitors' DPIs before DWM-scaling the resulting
logical size, causing the guest to overshoot the pane width until the container
lies wholly within one monitor. `MoveContainerToMonitor` in
`Scenarios.PhysicalCertification.cs` accounts for `target.Dpi / currentDpi`
when centering test containers so post-`WM_DPICHANGED` bounds stay cleanly
inside the target monitor.
