using System;

namespace TabDock.Services;

/// <summary>
/// Admission scope for positioning a captured guest in TabDock's physical
/// screen-pixel contract. TabDock is PerMonitorV2, and a PMv2 caller's
/// <c>SetWindowPos</c>/<c>GetWindowRect</c> on another top-level window use
/// physical pixels for EVERY target awareness, DPI-unaware included, across
/// cross-monitor transitions in either direction (measured on the 120/96-DPI
/// host on 2026-12-14; see
/// <c>.agent/investigations/dpi-unaware-guest-overscale-2026-12-14.md</c>).
///
/// The scope therefore never changes the calling thread's DPI context. An
/// earlier revision switched to <c>DPI_AWARENESS_CONTEXT_UNAWARE</c> for
/// unaware guests while still passing physical coordinates; USER32 then
/// treated them as 96-DPI logical values and placed the guest at
/// monitor-scale × the content rectangle (1.25× position and size on a 125%
/// monitor), overflowing the container — and the matching unaware-context
/// <c>GetWindowRect</c> read hid the error from every self-check.
///
/// What remains is the fail-closed admission: an unknown awareness or a
/// failed probe (destroyed/recycled HWND) refuses the mutation.
/// </summary>
internal readonly struct GuestDpiPositionScope : IDisposable
{
    // Test seams: replaceable native delegates for deterministic unit tests.
    // Production defaults to NativeMethods; tests may substitute fakes and must restore.
    internal static Func<IntPtr, IntPtr> GetWindowDpiAwarenessContextImpl { get; set; } = NativeMethods.GetWindowDpiAwarenessContext;
    internal static Func<IntPtr, int> GetAwarenessFromDpiAwarenessContextImpl { get; set; } = NativeMethods.GetAwarenessFromDpiAwarenessContext;

    /// <summary>
    /// Retained only so tests can prove the scope never switches the calling
    /// thread's DPI context for any awareness. Production never invokes it.
    /// </summary>
    internal static Func<IntPtr, IntPtr> SetThreadDpiAwarenessContextImpl { get; set; } = NativeMethods.SetThreadDpiAwarenessContext;

    private GuestDpiPositionScope(bool available)
    {
        IsAvailable = available;
    }

    /// <summary>Whether the caller may safely issue the physical-pixel position operation.</summary>
    public bool IsAvailable { get; }

    /// <summary>
    /// Admits positioning of one guest when its DPI awareness can be proven.
    /// A failed probe or unknown awareness refuses the mutation.
    /// </summary>
    public static GuestDpiPositionScope EnterForWindow(IntPtr hwnd)
        => new(TryGetAwareness(hwnd, out _));

    /// <summary>Admits an atomic pair when both awarenesses can be proven.</summary>
    public static GuestDpiPositionScope EnterForWindows(IntPtr first, IntPtr second)
    {
        ReadOnlySpan<IntPtr> hwnds = stackalloc IntPtr[] { first, second };
        return EnterForWindows(hwnds);
    }

    /// <summary>
    /// Admits an atomic N-pane batch (2..4 guests). Mixed awareness no longer
    /// needs a per-guest fallback: one PMv2 caller context positions every
    /// awareness in physical pixels, so a single deferred transaction is valid.
    /// </summary>
    public static GuestDpiPositionScope EnterForWindows(ReadOnlySpan<IntPtr> hwnds)
    {
        if (hwnds.IsEmpty)
            return new(false);
        foreach (IntPtr hwnd in hwnds)
        {
            if (!TryGetAwareness(hwnd, out _))
                return new(false);
        }
        return new(true);
    }

    internal static GuestDpiPositionScope EnterForAwarenessForTest(int awareness)
        => new(DpiCapturePolicy.IsKnownAwareness(awareness));

    private static bool TryGetAwareness(IntPtr hwnd, out int awareness)
    {
        awareness = 0;
        if (hwnd == IntPtr.Zero)
            return false;

        IntPtr guestContext = GetWindowDpiAwarenessContextImpl(hwnd);
        if (guestContext == IntPtr.Zero)
            return false;

        awareness = GetAwarenessFromDpiAwarenessContextImpl(guestContext);
        return DpiCapturePolicy.IsKnownAwareness(awareness);
    }

    /// <summary>No thread context is ever changed, so there is nothing to restore.</summary>
    public void Dispose()
    {
    }
}
