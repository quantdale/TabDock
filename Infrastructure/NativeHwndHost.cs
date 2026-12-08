using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace TabDock.Infrastructure;

/// <summary>
/// A plain native child window that marks exactly where the container's content
/// area sits on screen — nothing is ever reparented into it. It exists so that
/// "where is the docked position" has a single, externally-discoverable answer
/// (a real HWND with a known class name, findable via EnumChildWindows) that
/// both production code (<see cref="TabDock.Views.ContainerWindow.GetContentAreaScreenRect"/>)
/// and the real-input test harness can query identically via GetClientRect +
/// ClientToScreen, in physical pixels, with no DPI math needed on either side.
///
/// The visible void color tracks the active theme's <c>TdContentVoidBrush</c>
/// token dynamically via <see cref="VoidBrushProperty"/> / <see cref="VoidColorProperty"/>
/// and <c>WM_ERASEBKGND</c>, deterministically destroying replaced GDI brushes
/// on color change and in <see cref="DestroyWindowCore"/> (zero GDI handle leaks).
/// </summary>
public class NativeHwndHost : HwndHost
{
    private const string WindowClass = "TabDockContentHost";
    internal const uint DefaultVoidColorRef = 0x000D0907; // Dark TdContentVoidBrush #07090D -> 0x00BBGGRR
    private static readonly Color DefaultVoidColor = Color.FromRgb(0x07, 0x09, 0x0D);
    private static readonly NativeMethods.WndProc s_wndProc = new(NativeMethods.DefWindowProc);
    private static bool s_classRegistered;

    public static readonly DependencyProperty VoidBrushProperty =
        DependencyProperty.Register(
            nameof(VoidBrush),
            typeof(Brush),
            typeof(NativeHwndHost),
            new PropertyMetadata(null, OnVoidBrushChanged));

    public static readonly DependencyProperty VoidColorProperty =
        DependencyProperty.Register(
            nameof(VoidColor),
            typeof(Color),
            typeof(NativeHwndHost),
            new PropertyMetadata(DefaultVoidColor, OnVoidColorChanged));

    private IntPtr _hwnd;
    private IntPtr _voidBrushHandle;
    private uint _voidColorRef = DefaultVoidColorRef;

    public Brush? VoidBrush
    {
        get => (Brush?)GetValue(VoidBrushProperty);
        set => SetValue(VoidBrushProperty, value);
    }

    public Color VoidColor
    {
        get => (Color)GetValue(VoidColorProperty);
        set => SetValue(VoidColorProperty, value);
    }

    internal uint CurrentVoidColorRef => _voidColorRef;
    internal IntPtr ActiveVoidBrushHandle => _voidBrushHandle;

    internal static uint ToColorRef(Color color) =>
        (uint)(color.R | (color.G << 8) | (color.B << 16));

    private static void OnVoidBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NativeHwndHost host && e.NewValue is SolidColorBrush solid)
            host.UpdateVoidColor(solid.Color);
    }

    private static void OnVoidColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NativeHwndHost host && e.NewValue is Color color)
            host.UpdateVoidColor(color);
    }

    private void UpdateVoidColor(Color color)
    {
        uint nextColorRef = ToColorRef(color);
        if (nextColorRef == _voidColorRef && (_hwnd == IntPtr.Zero || _voidBrushHandle != IntPtr.Zero))
            return;

        _voidColorRef = nextColorRef;
        if (_hwnd != IntPtr.Zero)
        {
            ReplaceVoidBrushHandle(_voidColorRef);
            NativeMethods.InvalidateRect(_hwnd, IntPtr.Zero, true);
        }
    }

    private void ReplaceVoidBrushHandle(uint colorRef)
    {
        IntPtr nextBrush = NativeMethods.CreateSolidBrush(colorRef);
        if (nextBrush == IntPtr.Zero)
            return;

        IntPtr previous = _voidBrushHandle;
        _voidBrushHandle = nextBrush;
        if (previous != IntPtr.Zero)
            NativeMethods.DeleteObject(previous);
    }

    private void ReleaseVoidBrushHandle()
    {
        IntPtr previous = _voidBrushHandle;
        _voidBrushHandle = IntPtr.Zero;
        if (previous != IntPtr.Zero)
            NativeMethods.DeleteObject(previous);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        if (!s_classRegistered)
        {
            IntPtr hInstance = NativeMethods.GetModuleHandle(null);
            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
                hInstance = hInstance,
                hCursor = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_ARROW),
                // A brush handed to RegisterClassEx is owned by the system for the
                // class's lifetime — it must never be DeleteObject'd. Initial fallback
                // matches Dark TdContentVoidBrush (#07090D -> COLORREF 0x000D0907);
                // live theme updates paint via per-instance WM_ERASEBKGND brush.
                hbrBackground = NativeMethods.CreateSolidBrush(0x000D0907),
                lpszClassName = WindowClass,
            };

            ushort classAtom = NativeMethods.RegisterClassEx(ref wc);
            if (classAtom == 0)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
                {
                    if (wc.hbrBackground != IntPtr.Zero)
                        NativeMethods.DeleteObject(wc.hbrBackground);
                    throw new InvalidOperationException($"RegisterClassEx failed: {NativeMethods.FormatLastError()}");
                }

                // The existing class owns its own background brush. The brush
                // created for this failed registration was never transferred
                // to the system and must be released here.
                if (wc.hbrBackground != IntPtr.Zero)
                    NativeMethods.DeleteObject(wc.hbrBackground);
            }
            s_classRegistered = true;
        }

        if (VoidBrush is SolidColorBrush initialBrush)
            _voidColorRef = ToColorRef(initialBrush.Color);
        else
            _voidColorRef = ToColorRef(VoidColor);

        ReplaceVoidBrushHandle(_voidColorRef);

        _hwnd = NativeMethods.CreateWindowEx(
            0,
            WindowClass,
            "TabDock Content Host",
            NativeMethods.WS_CHILD | NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS | NativeMethods.WS_VISIBLE,
            0,
            0,
            100,
            100,
            hwndParent.Handle,
            IntPtr.Zero,
            NativeMethods.GetModuleHandle(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            ReleaseVoidBrushHandle();
            throw new InvalidOperationException($"CreateWindowEx failed: {NativeMethods.FormatLastError()}");
        }

        return new HandleRef(this, _hwnd);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_ERASEBKGND && _voidBrushHandle != IntPtr.Zero && wParam != IntPtr.Zero)
        {
            if (NativeMethods.GetClientRect(hwnd, out NativeMethods.RECT rc))
            {
                NativeMethods.FillRect(wParam, ref rc, _voidBrushHandle);
                handled = true;
                return new IntPtr(1);
            }
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        try
        {
            NativeMethods.DestroyWindow(hwnd.Handle);
        }
        finally
        {
            _hwnd = IntPtr.Zero;
            ReleaseVoidBrushHandle();
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            ReleaseVoidBrushHandle();
        }
    }

    public IntPtr HostWindowHandle => _hwnd;

    /// <summary>
    /// Sizes the host HWND in physical pixels so it matches the WPF element bounds
    /// on high-DPI monitors — this is the only thing the marker needs to keep in
    /// sync; there is no guest content to re-layout alongside it.
    /// </summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        Size result = base.ArrangeOverride(finalSize);
        if (_hwnd != IntPtr.Zero)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int width = (int)Math.Max(1, Math.Round(finalSize.Width * dpi.DpiScaleX));
            int height = (int)Math.Max(1, Math.Round(finalSize.Height * dpi.DpiScaleY));

            NativeMethods.GetClientRect(_hwnd, out NativeMethods.RECT rc);
            if (rc.Width != width || rc.Height != height)
            {
                NativeMethods.SetWindowPos(
                    _hwnd,
                    IntPtr.Zero,
                    0,
                    0,
                    width,
                    height,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
        }
        return result;
    }
}
