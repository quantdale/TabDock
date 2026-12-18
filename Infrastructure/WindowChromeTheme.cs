using System;
using System.Windows;
using System.Windows.Interop;
using TabDock.Models;

namespace TabDock.Infrastructure;

/// <summary>
/// Applies TabDock's adaptive window chrome (immersive dark/light mode,
/// caption, caption text, and border colors) to standard WPF windows through
/// DWM. In High Contrast mode, custom color overrides are cleared so native OS
/// High Contrast chrome renders cleanly. Every attribute is best-effort.
/// </summary>
public static class WindowChromeTheme
{
    internal readonly record struct DwmChromePalette(
        int ImmersiveDarkMode,
        int CaptionColor,
        int TextColor,
        int BorderColor);

    internal static DwmChromePalette GetPalette(ResolvedTheme theme) => theme switch
    {
        ResolvedTheme.Dark => new DwmChromePalette(
            ImmersiveDarkMode: 1,
            CaptionColor: ToColorRef(0x0C, 0x0F, 0x14), // TdChromeBrush #0C0F14
            TextColor: ToColorRef(0xF7, 0xF8, 0xFA),    // TdTextBrush #F7F8FA
            BorderColor: ToColorRef(0x27, 0x2D, 0x38)), // TdBorderBrush #272D38
        ResolvedTheme.Light => new DwmChromePalette(
            ImmersiveDarkMode: 0,
            CaptionColor: ToColorRef(0xEC, 0xEE, 0xF4), // TdChromeBrush #ECEEF4
            TextColor: ToColorRef(0x14, 0x16, 0x1F),    // TdTextBrush #14161F
            BorderColor: ToColorRef(0xD2, 0xD6, 0xE2)), // TdBorderBrush #D2D6E2
        ResolvedTheme.HighContrast => new DwmChromePalette(
            ImmersiveDarkMode: 0,
            CaptionColor: NativeMethods.DWMWA_COLOR_DEFAULT,
            TextColor: NativeMethods.DWMWA_COLOR_DEFAULT,
            BorderColor: NativeMethods.DWMWA_COLOR_DEFAULT),
        _ => GetPalette(ResolvedTheme.Dark),
    };

    public static void ApplyDarkChrome(Window window) => ApplyTheme(window, ResolvedTheme.Dark);

    public static void ApplyTheme(Window window, ResolvedTheme theme)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        DwmChromePalette palette = GetPalette(theme);

        // Order matters on Windows 11: apply DWMWA_USE_IMMERSIVE_DARK_MODE (20)
        // strictly BEFORE DWMWA_SYSTEMBACKDROP_TYPE (38) and corner preference
        // (33) during SourceInitialized so dark-theme windows never flash a
        // white non-client frame on first creation.
        int dark = palette.ImmersiveDarkMode;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int backdrop = NativeMethods.DWMSBT_NONE;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        int cornerPref = theme == ResolvedTheme.HighContrast
            ? NativeMethods.DWMWCP_DEFAULT
            : NativeMethods.DWMWCP_ROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        int caption = palette.CaptionColor;
        int text = palette.TextColor;
        int border = palette.BorderColor;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_TEXT_COLOR, ref text, sizeof(int));
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }

    /// <summary>Packs an RGB triple into the COLORREF layout (0x00BBGGRR) DWM expects.</summary>
    internal static int ToColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);
}
