---
trigger: glob
globs: "Services/**/*.cs, Infrastructure/**/*.cs, Views/**/*.cs, NativeMethods.cs"
---

# TabDock Win32 & WPF Safety Invariants

Follow these invariants whenever modifying Win32 interop, Shepherd orchestration, DPI/layout logic, or WPF chrome/motion code:

1. **Shepherd Model (No Cross-Process Reparenting):**
   - Never call `SetParent` or apply `WS_CHILD` to third-party guest windows. Captured windows remain independent top-level windows positioned over `NativeHwndHost`.
2. **PerMonitorV2 DPI & Extended Frame Bounds:**
   - TabDock runs `PerMonitorV2`. Never switch the UI thread to `DPI_AWARENESS_CONTEXT_UNAWARE` for `SetWindowPos`, `DeferWindowPos`, or `GetWindowRect` (always keep PMv2 physical screen pixels via `GuestDpiPositionScope`).
   - Account for `DWMWA_EXTENDED_FRAME_BOUNDS` vs. `GetWindowRect` transparent resize borders consistently across both placement and rect-matching checks.
   - Re-verify `IsWindow(hwnd)` and live group membership between cross-DPI pass 1 and pass 2 so nested `WM_NCDESTROY` cannot operate on a destroyed handle.
3. **Hung-Guest Freeze Isolation & `DeferWindowPos` Fail-Fast:**
   - Check `IsHungAppWindow(hwnd)` before including a guest in synchronous `SetWindowPos` / `DeferWindowPos` batches; route hung or high-latency guests to `SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE` / `ShowWindowAsync` so a frozen guest never locks TabDock's UI thread.
   - Always pre-allocate `BeginDeferWindowPos(count)`, chain the updated `HDWP` returned by every `DeferWindowPos` call, and abort immediately without calling `EndDeferWindowPos` if `IntPtr.Zero` is returned.
4. **WPF `Freezable` Brush Authority & Lifecycle Hygiene:**
   - Freeze all shared static, theme-dictionary, and converter `Freezable` resources (`po:Freeze="True"` in XAML and `if (f.CanFreeze) f.Freeze()` in C#; skip `DynamicResource`-backed High Contrast brushes where `CanFreeze == false`).
   - Never mutate shared frozen brushes in `MotionProfile`. Animate only local mutable brushes/overlays and clear animation clocks (`BeginAnimation(..., null)`) on completion or `Unloaded`.
5. **P/Invoke & Recovery Discipline:**
   - Keep all Win32 P/Invoke declarations centralized in `NativeMethods.cs`.
   - Maintain the "Never Lose a Window" guarantee: durable v3 journal writes before first presentation mutation, early orphan rescue, and out-of-process `--watchdog` safety.
