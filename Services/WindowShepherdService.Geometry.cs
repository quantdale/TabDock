using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using TabDock.Models;

namespace TabDock.Services;

public sealed partial class WindowShepherdService
{
    /// <summary>
    /// Detects a non-zoomed borderless fullscreen presentation before the
    /// pane-containment minimum-size probe. F11 browsers can report a native
    /// minimum equal to the full monitor while in that mode; the caller posts
    /// the browser's own F11 accelerator before attempting exact pane layout.
    /// </summary>
    private static bool NeedsNativePresentationRestore(
        CapturedWindow window,
        NativeMethods.RECT assigned,
        out bool bypassNativeMinimum)
    {
        bypassNativeMinimum = false;
        bool iconic = NativeMethods.IsIconic(window.Hwnd);
        bool zoomed = NativeMethods.IsZoomed(window.Hwnd);
        if (iconic || zoomed)
            return true;
        if (!NativeMethods.GetWindowRect(window.Hwnd, out NativeMethods.RECT observed))
            return false;

        uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(
            window.Hwnd,
            NativeMethods.GWL_STYLE).ToInt64());
        NativeMethods.RECT? monitorBounds = null;
        IntPtr monitor = NativeMethods.MonitorFromWindow(window.Hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var monitorInfo = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            if (NativeMethods.GetMonitorInfo(monitor, ref monitorInfo))
                monitorBounds = monitorInfo.rcMonitor;
        }

        bool borderlessMismatch = NativePresentationRestorePolicy.IsBorderlessGeometryMismatch(
            observed,
            assigned,
            style,
            monitorBounds);
        bypassNativeMinimum = IsKnownFullscreenBrowser(window) && borderlessMismatch;
        return bypassNativeMinimum;
    }

    /// <summary>
    /// Requests the known Chromium browser to leave its application-level F11
    /// mode. ShowWindow(SW_RESTORE) changes the USER32 show state but does not
    /// toggle a browser's borderless fullscreen accelerator. The request is
    /// posted only after the same strong identity and mutation-generation
    /// gates used by every captured-window mutation; no activation or style
    /// change is performed.
    /// </summary>
    private BrowserFullscreenExitOutcome RequestBrowserFullscreenExit(CapturedWindow window)
    {
        if (!IsKnownFullscreenBrowser(window)
            || !IsCurrentCapturedWindow(window, "fullscreen-exit", verifyExecutable: true, verifyProcessInstance: true)
            || !IsCurrentMutationGeneration(window, "fullscreen-exit-boundary"))
        {
            return BrowserFullscreenExitOutcome.Rejected;
        }
        long now = Environment.TickCount64;
        if (_pendingBrowserFullscreenExits.TryGetValue(window, out BrowserFullscreenExitState state))
        {
            if (state.TimedOut)
                return BrowserFullscreenExitOutcome.TimedOutFallThrough;
            if (now < state.DeadlineTicks)
                return BrowserFullscreenExitOutcome.Waiting;
            // Deadline elapsed without style restoration: mark timed out so we
            // fall through to ordinary positioning without re-posting F11 until
            // the window actually leaves borderless fullscreen.
            _pendingBrowserFullscreenExits[window] = state with { TimedOut = true };
            return BrowserFullscreenExitOutcome.TimedOutFallThrough;
        }

        const long keyDownLParam = 1L | (0x57L << 16);
        const long keyUpLParam = keyDownLParam | (1L << 30) | (1L << 31);
        bool postedDown = NativeMethods.PostMessage(
            window.Hwnd,
            NativeMethods.WM_KEYDOWN,
            new IntPtr(NativeMethods.VK_F11),
            new IntPtr(keyDownLParam));
        bool postedUp = postedDown && NativeMethods.PostMessage(
            window.Hwnd,
            NativeMethods.WM_KEYUP,
            new IntPtr(NativeMethods.VK_F11),
            new IntPtr(keyUpLParam));
        if (!postedUp)
        {
            LogPositioningFailureOnce(window.Hwnd, "PostMessage(F11 fullscreen exit)");
            return BrowserFullscreenExitOutcome.Rejected;
        }
        _pendingBrowserFullscreenExits[window] = new BrowserFullscreenExitState(
            now + BrowserFullscreenExitTimeoutMilliseconds,
            TimedOut: false);

        _log.Log($"SHEPHERD[presentation-restore-request] guest=0x{window.Hwnd.ToInt64():X} method=browser-f11");
        return BrowserFullscreenExitOutcome.Waiting;
    }

    private static bool IsKnownFullscreenBrowser(CapturedWindow window)
    {
        string executable = Path.GetFileName(window.ExePath);
        return executable.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)
            || executable.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)
            || executable.Equals("brave.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Clears an asynchronous browser-exit request after a native event shows
    /// that the browser has returned to its framed presentation. This keeps a
    /// later, independent F11 action from being mistaken for the prior request.
    /// </summary>
    internal void ObserveNativePresentation(CapturedWindow window)
    {
        if (!_pendingBrowserFullscreenExits.ContainsKey(window))
            return;
        if (!NativeMethods.IsWindow(window.Hwnd))
        {
            _pendingBrowserFullscreenExits.Remove(window);
            return;
        }

        uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(
            window.Hwnd,
            NativeMethods.GWL_STYLE).ToInt64());
        if ((style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION
            || (style & NativeMethods.WS_THICKFRAME) != 0)
        {
            _pendingBrowserFullscreenExits.Remove(window);
        }
    }

    /// <summary>
    /// Positions the guest to exactly cover <paramref name="screenRect"/> and
    /// places it immediately above <paramref name="containerHwnd"/> in
    /// z-order, then shows it. Restores the guest first if iconic or zoomed.
    /// A known Chromium guest in borderless F11 presentation receives its own
    /// identity-checked F11 accelerator and waits for the resulting
    /// LOCATIONCHANGE before exact pane layout; USER32 restore alone cannot
    /// leave browser-owned fullscreen. The capture-session journal remains
    /// until Release completes; an active guest can still be left at
    /// TabDock-controlled presentation state by a hard kill.
    /// </summary>
    public void PositionAndShow(CapturedWindow window, IntPtr containerHwnd, NativeMethods.RECT screenRect)
        => PositionAndShowCore(window, containerHwnd, screenRect, verifyProcessInstance: false);

    private void PositionAndShowCore(
        CapturedWindow window,
        IntPtr containerHwnd,
        NativeMethods.RECT screenRect,
        bool verifyProcessInstance)
    {
        RuntimeTelemetry.Instance.RecordSetWindowPos();
        if (!IsWindowImpl(containerHwnd)
            || !IsCurrentCapturedWindow(window, "position", verifyExecutable: false, verifyProcessInstance: verifyProcessInstance))
            return;

        bool restorePresentation = NeedsNativePresentationRestore(
            window,
            screenRect,
            out bool bypassNativeMinimum);
        if (bypassNativeMinimum)
        {
            if (RequestBrowserFullscreenExit(window) != BrowserFullscreenExitOutcome.TimedOutFallThrough)
                return;
        }
        else
        {
            _pendingBrowserFullscreenExits.Remove(window);
        }
        if (restorePresentation
            && !RestoreForMutation(window, "position"))
        {
            return;
        }

        bool positioned = SetGuestWindowPos(
            window,
            NativeMethods.HWND_TOP,
            screenRect.left,
            screenRect.top,
            screenRect.Width,
            screenRect.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        if (!positioned)
        {
            LogPositioningFailureOnce(window.Hwnd, "SetWindowPos(guest)");
        }

        if (!IsCurrentCapturedWindow(window, "position-before-z-order", verifyExecutable: false, verifyProcessInstance: false))
            return;
        PairZOrderBehindCore(containerHwnd, window.Hwnd, window);

        // Deliberately NOT DescribeWindow here: this is the hottest logging site
        // in the app (it runs on every LocationChanged/SizeChanged tick while a
        // container is dragged or resized) and DescribeWindow costs five extra
        // P/Invokes to report a rect that this line already carries — the one
        // this call is in the middle of applying, at that.
        _log.Log($"SHEPHERD[position] guest=0x{window.Hwnd.ToInt64():X} rect={screenRect.left},{screenRect.top},{screenRect.Width}x{screenRect.Height}");
    }

    /// <summary>
    /// Positions a guest to exactly cover <paramref name="screenRect"/> and
    /// inserts it into the z-order immediately BELOW
    /// <paramref name="insertAfter"/> (SetWindowPos places the window below its
    /// hWndInsertAfter). Split-screen building block: two guests are visible at
    /// once, so the caller establishes their relative order via
    /// <paramref name="insertAfter"/>; pass <see cref="NativeMethods.HWND_TOP"/>
    /// to raise a guest to the top. Restores the guest first if iconic or
    /// zoomed. A known Chromium guest in borderless F11 presentation receives
    /// its own identity-checked F11 accelerator and waits for the resulting
    /// LOCATIONCHANGE before exact pane layout. Clears the capture-session
    /// journal entry: an actively-shown window can still need full-state rescue
    /// after a hard kill.
    /// </summary>
    public void PositionGuest(CapturedWindow window, NativeMethods.RECT screenRect, IntPtr insertAfter)
    {
        if (!IsCurrentCapturedWindow(window, "position-split", verifyExecutable: false, verifyProcessInstance: false))
            return;

        bool restorePresentation = NeedsNativePresentationRestore(
            window,
            screenRect,
            out bool bypassNativeMinimum);
        if (bypassNativeMinimum)
        {
            if (RequestBrowserFullscreenExit(window) != BrowserFullscreenExitOutcome.TimedOutFallThrough)
                return;
        }
        else
        {
            _pendingBrowserFullscreenExits.Remove(window);
        }
        if (restorePresentation
            && !RestoreForMutation(window, "position-split"))
        {
            return;
        }


        if (!SetGuestWindowPos(
                window,
                insertAfter,
                screenRect.left,
                screenRect.top,
                screenRect.Width,
                screenRect.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW))
        {
            LogPositioningFailureOnce(window.Hwnd, "SetWindowPos(guest-split)");
        }

        // Deliberately NOT DescribeWindow here (same hot-path reason as
        // PositionAndShow): split layout runs on every move/resize tick.
        _log.Log($"SHEPHERD[position] guest=0x{window.Hwnd.ToInt64():X} rect={screenRect.left},{screenRect.top},{screenRect.Width}x{screenRect.Height}");
    }

    internal delegate IntPtr SendMessageTimeoutDelegate(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        uint flags,
        uint timeout,
        out IntPtr lpdwResult);

    internal Func<IntPtr, bool> IsHungAppWindowImpl { get; set; } = NativeMethods.IsHungAppWindow;
    internal Func<IntPtr, bool> IsWindowImpl { get; set; } = NativeMethods.IsWindow;
    internal Func<IntPtr, uint, IntPtr> MonitorFromWindowImpl { get; set; } = NativeMethods.MonitorFromWindow;
    internal Func<IntPtr, IntPtr, int, int, int, int, uint, bool> SetWindowPosImpl { get; set; } = NativeMethods.SetWindowPos;
    internal IDeferredWindowPositionApi DeferredWindowPositionApiImpl { get; set; } = NativeDeferredWindowPositionApi.Instance;
    internal Func<long, double>? ElapsedMillisecondsImpl { get; set; }
    internal SendMessageTimeoutDelegate SendMessageTimeoutImpl { get; set; } = NativeMethods.SendMessageTimeout;

    private double GetElapsedMilliseconds(long startTimestamp)
        => ElapsedMillisecondsImpl != null
            ? ElapsedMillisecondsImpl(startTimestamp)
            : System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private const double SlowMoveAsyncBudgetMs = 5.0;
    private readonly HashSet<CapturedWindow> _asyncDuringDrag = new(ReferenceEqualityComparer.Instance);
    private bool _isInteractiveContainerDrag;

    internal void SetInteractiveContainerDrag(bool active)
    {
        _isInteractiveContainerDrag = active;
        if (!active)
            _asyncDuringDrag.Clear();
    }

    internal static NativeMethods.RECT ApplyInvisibleBorderInsets(NativeMethods.RECT targetVisibleRect, NativeMethods.RECT insets)
        => new()
        {
            left = targetVisibleRect.left - Math.Clamp(insets.left, 0, 32),
            top = targetVisibleRect.top - Math.Clamp(insets.top, 0, 32),
            right = targetVisibleRect.right + Math.Clamp(insets.right, 0, 32),
            bottom = targetVisibleRect.bottom + Math.Clamp(insets.bottom, 0, 32),
        };

    internal static NativeMethods.RECT ComputeCompensatedOuterRect(IntPtr hwnd, NativeMethods.RECT targetVisibleRect)
        => NativeMethods.TryGetInvisibleBorderInsets(hwnd, out NativeMethods.RECT insets)
            ? ApplyInvisibleBorderInsets(targetVisibleRect, insets)
            : targetVisibleRect;

    private bool ShouldUseAsyncPosition(CapturedWindow window)
        => IsHungAppWindowImpl(window.Hwnd)
            || (_isInteractiveContainerDrag && _asyncDuringDrag.Contains(window));

    /// <summary>
    /// Positions one guest in the physical screen-pixel contract, compensating
    /// for invisible Windows 10/11 DWM resize borders and routing hung or
    /// high-latency drag guests to <c>SWP_ASYNCWINDOWPOS</c> so they cannot
    /// freeze TabDock's UI thread. On cross-DPI monitor transitions, executes a
    /// guarded Pass 2 settle after re-verifying <c>IsWindow</c> and live capture
    /// ownership against nested <c>WM_NCDESTROY</c> re-entrancy.
    /// </summary>
    internal bool SetGuestWindowPos(
        CapturedWindow window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags)
    {
        using GuestDpiPositionScope scope = GuestDpiPositionScope.EnterForWindow(window.Hwnd);
        if (!scope.IsAvailable)
        {
            _log.Log($"SHEPHERD[position] guest=0x{window.Hwnd.ToInt64():X} refused physical position: DPI context unavailable.");
            return false;
        }

        var visibleTarget = new NativeMethods.RECT { left = x, top = y, right = x + width, bottom = y + height };
        NativeMethods.RECT outerTarget = ComputeCompensatedOuterRect(window.Hwnd, visibleTarget);

        bool useAsync = ShouldUseAsyncPosition(window);
        if (useAsync)
        {
            uint asyncFlags = flags | NativeMethods.SWP_ASYNCWINDOWPOS | NativeMethods.SWP_NOACTIVATE;
            return SetWindowPosImpl(
                window.Hwnd,
                insertAfter,
                outerTarget.left,
                outerTarget.top,
                outerTarget.Width,
                outerTarget.Height,
                asyncFlags);
        }

        IntPtr beforeMonitor = MonitorFromWindowImpl(window.Hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        uint beforeDpi = beforeMonitor != IntPtr.Zero ? GetMonitorEffectiveDpi(beforeMonitor) : 0;

        long moveStart = _isInteractiveContainerDrag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        bool ok = SetWindowPosImpl(
            window.Hwnd,
            insertAfter,
            outerTarget.left,
            outerTarget.top,
            outerTarget.Width,
            outerTarget.Height,
            flags);
        if (moveStart != 0)
        {
            double elapsedMs = GetElapsedMilliseconds(moveStart);
            if (elapsedMs > SlowMoveAsyncBudgetMs)
                _asyncDuringDrag.Add(window);
        }

        if (!ok)
            return false;

        // Cross-DPI two-pass settle: if Pass 1 moved the guest onto a monitor
        // with a different effective DPI, Windows fires WM_DPICHANGED inside the
        // guest which can rescale its bounds. Re-verify IsWindow + live capture
        // identity first so a nested WM_NCDESTROY cannot touch a dead HWND.
        if (beforeDpi != 0 && IsWindowImpl(window.Hwnd))
        {
            IntPtr afterMonitor = MonitorFromWindowImpl(window.Hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            uint afterDpi = afterMonitor != IntPtr.Zero ? GetMonitorEffectiveDpi(afterMonitor) : 0;
            if (afterDpi != 0 && afterDpi != beforeDpi
                && IsWindowImpl(window.Hwnd)
                && IsCurrentCapturedWindow(window, "position-cross-dpi-pass2", verifyExecutable: false, verifyProcessInstance: false)
                && !IsHungAppWindowImpl(window.Hwnd))
            {
                NativeMethods.RECT settledOuter = ComputeCompensatedOuterRect(window.Hwnd, visibleTarget);
                SetWindowPosImpl(
                    window.Hwnd,
                    insertAfter,
                    settledOuter.left,
                    settledOuter.top,
                    settledOuter.Width,
                    settledOuter.Height,
                    flags);
            }
        }

        return true;
    }

    /// <summary>Queries a captured guest's effective native minimum track size (the size it refuses to shrink below) via a bounded cross-process WM_GETMINMAXINFO probe. Returns the min width/height in physical pixels, plus whether the probe was available. Callers invoke this only on dirty constraint transitions; a timeout uses the last successful value for the same captured object.</summary>
    public (int MinWidth, int MinHeight, bool Available) GetEffectiveMinTrackSize(CapturedWindow window, IntPtr? dpiTargetMonitor = null)
    {
        if (!IsWindowImpl(window.Hwnd)
            || !IsCurrentCapturedWindow(window, "min-track", verifyExecutable: true, verifyProcessInstance: true))
        {
            _minTrackCache.Remove(window);
            return (0, 0, false);
        }
        var mmi = new NativeMethods.MINMAXINFO();
        IntPtr lParam = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MINMAXINFO>());
        try
        {
            // WM_GETMINMAXINFO normally arrives from USER32 with an already
            // initialized MINMAXINFO buffer. This is an out-of-band probe,
            // so USER32 does not initialize the memory for us; an
            // AllocHGlobal buffer contains indeterminate bytes. Seed the
            // complete structure before sending it cross-process, otherwise
            // a guest that leaves one field untouched can report arbitrary
            // values (observed as a 65,535px minimum height during maximize).
            InitializeMinTrackProbeBuffer(lParam);
            IntPtr result = IntPtr.Zero;
            IntPtr handle = SendMessageTimeoutImpl(window.Hwnd, NativeMethods.WM_GETMINMAXINFO, IntPtr.Zero, lParam, NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_NORMAL, MinTrackProbeTimeoutMilliseconds, out result);
            if (handle == IntPtr.Zero)
            {
                if (_minTrackCache.TryGetValue(window, out var cached))
                {
                    _log.Log($"SHEPHERD[sizemin] guest=0x{window.Hwnd.ToInt64():X} probe timed out/failed; retaining cached minimum {cached.Width}x{cached.Height}.");
                    return (cached.Width, cached.Height, true);
                }
                _log.Log($"SHEPHERD[sizemin] guest=0x{window.Hwnd.ToInt64():X} probe timed out/failed; no cached minimum, using unconstrained fallback.");
                return (0, 0, false); // send failed / timed out / UIPI-blocked
            }
            mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
            int rawMinW = Math.Max(0, mmi.ptMinTrackSize.x);
            int rawMinH = Math.Max(0, mmi.ptMinTrackSize.y);
            (int minW, int minH) = ToPhysicalScaleForGuestPair(window.Hwnd, rawMinW, rawMinH, dpiTargetMonitor);
            _minTrackCache[window] = (minW, minH);
            _log.Log($"SHEPHERD[sizemin] guest=0x{window.Hwnd.ToInt64():X} raw={rawMinW}x{rawMinH} effective={minW}x{minH} targetMonitor=0x{(dpiTargetMonitor ?? IntPtr.Zero).ToInt64():X}");
            return (minW, minH, true);
        }
        catch (Exception ex)
        {
            _log.LogException("SHEPHERD[sizemin] probe failed", ex);
            if (_minTrackCache.TryGetValue(window, out var cached))
                return (cached.Width, cached.Height, true);
            return (0, 0, false);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(lParam);
        }
    }

    /// <summary>
    /// Initializes the native buffer used by the synthetic WM_GETMINMAXINFO
    /// probe. A real system message supplies this initialized buffer; the
    /// cross-process SendMessageTimeout seam must do so explicitly.
    /// </summary>
    internal static void InitializeMinTrackProbeBuffer(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
            throw new ArgumentNullException(nameof(lParam));
        Marshal.StructureToPtr(new NativeMethods.MINMAXINFO(), lParam, fDeleteOld: false);
    }

    /// <summary>
    /// Returns the effective physical DPI of a monitor handle, or 0 when the
    /// contract-correct PMv2 helper probe fails. Used by both the capture gate
    /// and the min-track conversion so the scale source is one authoritative
    /// helper and never runs on the per-frame glue path.
    /// </summary>
    private uint GetMonitorEffectiveDpi(IntPtr monitor)
        => _monitorDpiProbe.GetEffectiveDpi(monitor);

    /// <summary>
    /// Converts a single native minimum-track dimension a guest reported via
    /// WM_GETMINMAXINFO into the PHYSICAL-pixel space TabDock's size-constraint
    /// contract lives in. WM_GETMINMAXINFO is answered by the TARGET's own
    /// window proc, so a DPI-unaware guest fills <c>ptMinTrackSize</c> in ITS
    /// logical 96-DPI space; Windows DWM-scales that logical size by the
    /// monitor's effective DPI to get the real physical minimum the guest
    /// enforces. This is the single authoritative logical→physical boundary for
    /// guest min-track geometry — no multiplicative scaling is scattered across
    /// the codebase. Awareness-aware guests report in a space already consistent
    /// with the physical contract, and at 100% (any guest) the factor is 1, so
    /// this is a strict no-op except for an unaware guest on a scaled monitor.
    /// </summary>
    private (int Width, int Height) ToPhysicalScaleForGuestPair(IntPtr guestHwnd, int width, int height, IntPtr? dpiTargetMonitor = null)
    {
        if (width <= 0 && height <= 0)
            return (width, height);
        try
        {
            IntPtr ctx = NativeMethods.GetWindowDpiAwarenessContext(guestHwnd);
            if (ctx == IntPtr.Zero)
                return (width, height);
            int awareness = NativeMethods.GetAwarenessFromDpiAwarenessContext(ctx);
            if (!DpiCapturePolicy.IsKnownAwareness(awareness)
                || awareness == DpiCapturePolicy.DpiAwarenessPerMonitor)
                return (width, height);

            IntPtr monitor = dpiTargetMonitor
                ?? NativeMethods.MonitorFromWindow(guestHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            uint dpi = _monitorDpiProbe.GetEffectiveDpi(monitor);
            if (dpi == 0)
                return (width, height);

            if (awareness == DpiCapturePolicy.DpiAwarenessUnaware)
            {
                if (!DpiCapturePolicy.ShouldScaleUnawareMinimum(awareness, dpi))
                    return (width, height);
                return (
                    width > 0 ? SplitGeometry.ScaleUnawareLogicalToPhysical(width, dpi) : width,
                    height > 0 ? SplitGeometry.ScaleUnawareLogicalToPhysical(height, dpi) : height);
            }

            // System-aware (awareness == 1) guests answer WM_GETMINMAXINFO in
            // primary-monitor system DPI rather than the target monitor's DPI.
            uint systemDpi = NativeMethods.GetDpiForSystem();
            if (systemDpi == 0 || dpi == systemDpi)
                return (width, height);

            return (
                width > 0 ? ScaleRatioPhysical(width, dpi, systemDpi) : width,
                height > 0 ? ScaleRatioPhysical(height, dpi, systemDpi) : height);
        }
        catch (Exception)
        {
            return (width, height);
        }
    }

    internal static int ScaleRatioPhysical(int value, uint targetDpi, uint sourceDpi)
    {
        if (value <= 0 || targetDpi == 0 || sourceDpi == 0 || targetDpi == sourceDpi)
            return value;
        long scaled = ((long)value * targetDpi + sourceDpi - 1) / sourceDpi;
        return (int)Math.Clamp(scaled, 1, int.MaxValue);
    }

    /// <summary>
    /// Returns the bounded physical-pixel rect-matching tolerance for
    /// <paramref name="guestHwnd"/> on <paramref name="dpiTargetMonitor"/>
    /// (defaulting to the guest's current nearest monitor). Per-monitor-aware
    /// guests keep the strict 1px epsilon; DPI-virtualized guests receive only
    /// the exact coordinate-quantization bound from
    /// <see cref="PaneContainmentPolicy.ComputeDpiQuantizationEpsilon"/>.
    /// </summary>
    public int GetRectMatchEpsilon(IntPtr guestHwnd, IntPtr? dpiTargetMonitor = null)
    {
        if (guestHwnd == IntPtr.Zero || !NativeMethods.IsWindow(guestHwnd))
            return PaneContainmentPolicy.RectEpsilon;
        try
        {
            IntPtr ctx = NativeMethods.GetWindowDpiAwarenessContext(guestHwnd);
            if (ctx == IntPtr.Zero)
                return PaneContainmentPolicy.RectEpsilon;
            int awareness = NativeMethods.GetAwarenessFromDpiAwarenessContext(ctx);
            if (!DpiCapturePolicy.IsKnownAwareness(awareness)
                || awareness == DpiCapturePolicy.DpiAwarenessPerMonitor)
            {
                return PaneContainmentPolicy.RectEpsilon;
            }

            IntPtr monitor = dpiTargetMonitor
                ?? NativeMethods.MonitorFromWindow(guestHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero)
                return PaneContainmentPolicy.RectEpsilon;

            uint monitorDpi = _monitorDpiProbe.GetEffectiveDpi(monitor);
            uint systemDpi = NativeMethods.GetDpiForSystem();
            return PaneContainmentPolicy.ComputeDpiQuantizationEpsilon(awareness, monitorDpi, systemDpi);
        }
        catch (Exception)
        {
            return PaneContainmentPolicy.RectEpsilon;
        }
    }

    /// <summary>
    /// Positions both split guests and requests the container's local z-order
    /// in a single compositor transaction. Thin forwarding wrapper around
    /// <see cref="PositionGuestsDeferred(IReadOnlyList{GuestPanePlacement}, IntPtr)"/>.
    /// </summary>
    public void PositionGuestsDeferred(CapturedWindow top, NativeMethods.RECT topRect, CapturedWindow bottom, NativeMethods.RECT bottomRect, IntPtr containerHwnd)
        => PositionGuestsDeferred(
            new[]
            {
                new GuestPanePlacement(top, topRect),
                new GuestPanePlacement(bottom, bottomRect),
            },
            containerHwnd);

    /// <summary>
    /// Positions an ordered list of 2..4 visible guests and pins
    /// <paramref name="containerHwnd"/> behind the lowest pane in one atomic
    /// <c>BeginDeferWindowPos</c> transaction (<c>HWND_TOP -> pane[0] -> ... ->
    /// pane[n-1] -> containerHwnd</c>). Validates each guest's live identity
    /// immediately before queuing <c>DeferWindowPos</c>, and isolates per-pane
    /// F11 browser fullscreen exit bypass so one misbehaving browser never
    /// freezes sibling panes.
    /// </summary>
    public void PositionGuestsDeferred(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd)
    {
        if (orderedPanes == null || orderedPanes.Count == 0)
            return;
        if (orderedPanes.Count == 1)
        {
            PositionAndShow(orderedPanes[0].Guest, containerHwnd, orderedPanes[0].Rect);
            return;
        }

        RuntimeTelemetry.Instance.RecordSetWindowPos();
        if (!IsWindowImpl(containerHwnd))
            return;

        for (int i = 0; i < orderedPanes.Count; i++)
        {
            if (!IsCurrentCapturedWindow(orderedPanes[i].Guest, "position-split", verifyExecutable: false, verifyProcessInstance: false))
                return;
        }

        var readyPanes = new List<GuestPanePlacement>(orderedPanes.Count);
        for (int i = 0; i < orderedPanes.Count; i++)
        {
            GuestPanePlacement pane = orderedPanes[i];
            bool needsRestore = NeedsNativePresentationRestore(
                pane.Guest,
                pane.Rect,
                out bool bypassNativeMinimum);
            if (bypassNativeMinimum)
            {
                // Isolate F11 fullscreen exit wait to this pane so sibling panes
                // still position and track the container cleanly.
                if (RequestBrowserFullscreenExit(pane.Guest) != BrowserFullscreenExitOutcome.TimedOutFallThrough)
                    continue;
            }
            else
            {
                _pendingBrowserFullscreenExits.Remove(pane.Guest);
            }

            if (needsRestore && !RestoreForMutation(pane.Guest, "position-split"))
                continue;

            readyPanes.Add(pane);
        }

        if (readyPanes.Count == 0)
            return;

        // Revalidate cheap mutation generations immediately before committing
        // the deferred batch; no process-start probe occurs on this hot path.
        for (int i = 0; i < readyPanes.Count; i++)
        {
            if (!IsCurrentMutationGeneration(readyPanes[i].Guest, "position-split-before-deferred-batch"))
                return;
        }

        if (readyPanes.Count == 1)
        {
            PositionAndShow(readyPanes[0].Guest, containerHwnd, readyPanes[0].Rect);
            return;
        }

        // Hung-guest & slow-drag freeze isolation: never include an unresponsive
        // or over-budget guest HWND inside a synchronous BeginDeferWindowPos
        // batch (which would stall the entire batch and TabDock's UI thread).
        var syncPanes = new List<GuestPanePlacement>(readyPanes.Count);
        for (int i = 0; i < readyPanes.Count; i++)
        {
            GuestPanePlacement pane = readyPanes[i];
            if (ShouldUseAsyncPosition(pane.Guest))
            {
                using GuestDpiPositionScope asyncScope = GuestDpiPositionScope.EnterForWindow(pane.Guest.Hwnd);
                if (!asyncScope.IsAvailable)
                {
                    _log.Log($"SHEPHERD[position] guest=0x{pane.Guest.Hwnd.ToInt64():X} refused async physical position: DPI context unavailable.");
                    continue;
                }
                IntPtr asyncInsertAfter = i == 0 ? NativeMethods.HWND_TOP : readyPanes[i - 1].Guest.Hwnd;
                NativeMethods.RECT asyncOuter = ComputeCompensatedOuterRect(pane.Guest.Hwnd, pane.Rect);
                SetWindowPosImpl(
                    pane.Guest.Hwnd,
                    asyncInsertAfter,
                    asyncOuter.left,
                    asyncOuter.top,
                    asyncOuter.Width,
                    asyncOuter.Height,
                    NativeMethods.SWP_ASYNCWINDOWPOS | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                continue;
            }
            syncPanes.Add(pane);
        }

        if (syncPanes.Count == 0)
        {
            PairZOrderBehind(containerHwnd, readyPanes[readyPanes.Count - 1].Guest);
            return;
        }
        if (syncPanes.Count == 1)
        {
            PositionAndShow(syncPanes[0].Guest, containerHwnd, syncPanes[0].Rect);
            return;
        }

        const uint guestFlags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
        const uint containerFlags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;

        Span<IntPtr> guestHwnds = stackalloc IntPtr[syncPanes.Count];
        for (int i = 0; i < syncPanes.Count; i++)
            guestHwnds[i] = syncPanes[i].Guest.Hwnd;

        using GuestDpiPositionScope dpiScope = GuestDpiPositionScope.EnterForWindows(guestHwnds);
        if (!dpiScope.IsAvailable)
        {
            LogPositioningFailureOnce(syncPanes[0].Guest.Hwnd, "DeferWindowPos(batch:dpi-context)");
            FallbackPosition(syncPanes, containerHwnd);
            return;
        }

        var entries = new DeferredWindowPositionEntry[syncPanes.Count + 1];
        for (int i = 0; i < syncPanes.Count; i++)
        {
            GuestPanePlacement pane = syncPanes[i];
            NativeMethods.RECT outerRect = ComputeCompensatedOuterRect(pane.Guest.Hwnd, pane.Rect);
            IntPtr insertAfter = i == 0 ? NativeMethods.HWND_TOP : syncPanes[i - 1].Guest.Hwnd;
            entries[i] = new DeferredWindowPositionEntry(
                pane.Guest.Hwnd,
                insertAfter,
                outerRect.left,
                outerRect.top,
                outerRect.Width,
                outerRect.Height,
                guestFlags);
        }

        entries[syncPanes.Count] = new DeferredWindowPositionEntry(
            containerHwnd,
            syncPanes[syncPanes.Count - 1].Guest.Hwnd,
            0, 0, 0, 0,
            containerFlags);

        long batchStart = _isInteractiveContainerDrag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        DeferredWindowPositionResult result = DeferredWindowPositionBatch.Apply(
            DeferredWindowPositionApiImpl,
            entries,
            beforeDefer: index => index < syncPanes.Count
                ? IsCurrentMutationGeneration(syncPanes[index].Guest, "position-split-before-pane-defer")
                : IsWindowImpl(containerHwnd));
        if (batchStart != 0
            && GetElapsedMilliseconds(batchStart) > SlowMoveAsyncBudgetMs)
        {
            for (int i = 0; i < syncPanes.Count; i++)
                _asyncDuringDrag.Add(syncPanes[i].Guest);
        }

        if (result != DeferredWindowPositionResult.Applied)
        {
            if (result == DeferredWindowPositionResult.ValidationFailed)
            {
                LogPositioningFailureOnce(syncPanes[0].Guest.Hwnd, "DeferWindowPos(batch:validation)");
                return;
            }
            if (result != DeferredWindowPositionResult.BeginFailed)
                LogPositioningFailureOnce(syncPanes[0].Guest.Hwnd, $"DeferWindowPos(batch:{result})");
            FallbackPosition(syncPanes, containerHwnd);
            return;
        }

        // EndDeferWindowPos can report success on Windows while leaving
        // containerHwnd interleaved between panes across separate processes
        // (see PairVisibleGuestsInOrder). Verify the resulting chain and, if
        // needed, repair z-order relative to syncPanes[0] without touching
        // HWND_TOP so background z-order is never stolen.
        Span<IntPtr> expectedChain = stackalloc IntPtr[syncPanes.Count + 1];
        for (int i = 0; i < syncPanes.Count; i++)
            expectedChain[i] = syncPanes[i].Guest.Hwnd;
        expectedChain[syncPanes.Count] = containerHwnd;

        CapturedWindow lowestPane = syncPanes[syncPanes.Count - 1].Guest;
        bool chainOrdered = ZOrder.IsChainOrdered(
                expectedChain,
                static h => NativeMethods.GetWindow(h, NativeMethods.GW_HWNDNEXT))
            && IsContainerBelowGuest(containerHwnd, lowestPane.Hwnd);

        if (!chainOrdered)
        {
            const uint zOrderOnlyFlags = NativeMethods.SWP_NOMOVE
                | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOACTIVATE;

            for (int i = 1; i < syncPanes.Count; i++)
            {
                if (IsCurrentMutationGeneration(syncPanes[i].Guest, "position-split-z-order-repair"))
                {
                    SetWindowPosImpl(
                        syncPanes[i].Guest.Hwnd,
                        syncPanes[i - 1].Guest.Hwnd,
                        0, 0, 0, 0,
                        zOrderOnlyFlags);
                }
            }

            if (IsWindowImpl(containerHwnd))
            {
                SetWindowPosImpl(
                    containerHwnd,
                    lowestPane.Hwnd,
                    0, 0, 0, 0,
                    zOrderOnlyFlags);
            }

            DiagnosticRuntime.Record(
                "repair.deferred-split-z-order",
                containerHwnd,
                syncPanes[0].Guest.Hwnd,
                action: "ordered-chain-repair",
                result: IsContainerBelowGuest(containerHwnd, lowestPane.Hwnd) ? "success" : "failed");
        }

        for (int i = 0; i < syncPanes.Count; i++)
        {
            GuestPanePlacement pane = syncPanes[i];
            _log.Log($"SHEPHERD[position] guest=0x{pane.Guest.Hwnd.ToInt64():X} rect={pane.Rect.left},{pane.Rect.top},{pane.Rect.Width}x{pane.Rect.Height}");
        }
    }

    /// <summary>
    /// Per-guest fallback for <see cref="PositionGuestsDeferred(IReadOnlyList{GuestPanePlacement}, IntPtr)"/>
    /// when the deferred batch cannot be created or fails: same rects, same
    /// z-order semantics (pane[0] -> ... -> pane[n-1] -> container), just not atomic.
    /// </summary>
    private void FallbackPosition(IReadOnlyList<GuestPanePlacement> orderedPanes, IntPtr containerHwnd)
    {
        if (orderedPanes.Count == 0)
            return;

        for (int i = 0; i < orderedPanes.Count; i++)
        {
            IntPtr insertAfter = i == 0 ? NativeMethods.HWND_TOP : orderedPanes[i - 1].Guest.Hwnd;
            PositionGuest(orderedPanes[i].Guest, orderedPanes[i].Rect, insertAfter);
        }

        PairZOrderBehind(containerHwnd, orderedPanes[orderedPanes.Count - 1].Guest);
    }

}
