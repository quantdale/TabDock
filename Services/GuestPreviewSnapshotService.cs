using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Captures a frozen preview frame of a visible, non-iconic guest window before
/// <c>SW_HIDE</c> hides it, rejecting pure-black or fully-transparent frames so
/// valid cached previews are never overwritten with blank bitmaps.
/// </summary>
public static class GuestPreviewSnapshotService
{
    private const int SampleGridSteps = 8;

    /// <summary>
    /// Attempts to capture a non-blank frozen preview snapshot of <paramref name="window"/>
    /// while it is visible and non-iconic. If the window is minimized/iconic, records
    /// <see cref="CapturedWindow.WasCapturedMinimized"/> and preserves any previous valid
    /// preview snapshot. Hung windows are skipped immediately so capture never blocks.
    /// </summary>
    public static bool CapturePreviewIfVisible(CapturedWindow window)
    {
        if (window == null || window.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(window.Hwnd))
            return false;

        if (NativeMethods.IsHungAppWindow(window.Hwnd))
            return false;

        if (NativeMethods.IsIconic(window.Hwnd))
        {
            window.WasCapturedMinimized = true;
            return false;
        }

        if (!NativeMethods.IsWindowVisible(window.Hwnd))
            return false;

        window.WasCapturedMinimized = false;

        if (!NativeMethods.GetVisibleWindowRect(window.Hwnd, out NativeMethods.RECT rect))
            return false;

        int width = rect.Width;
        int height = rect.Height;
        if (width < 16 || height < 16 || width > 8192 || height > 8192)
            return false;

        BitmapSource? captured = CaptureViaPrintWindow(window.Hwnd, width, height);
        if (captured == null)
            return false;

        window.PreviewSnapshot = captured;
        return true;
    }

    private static BitmapSource? CaptureViaPrintWindow(IntPtr hwnd, int width, int height)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return null;

            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return null;

            hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (hBitmap == IntPtr.Zero)
                return null;

            oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);
            bool ok = NativeMethods.PrintWindow(hwnd, memDc, NativeMethods.PW_RENDERFULLCONTENT);
            if (!ok)
                ok = NativeMethods.PrintWindow(hwnd, memDc, 0);
            if (!ok)
                return null;

            BitmapSource raw = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            // Convert to Bgra32 if needed and reject pure-black / fully-transparent frames.
            BitmapSource bgra = raw.Format == PixelFormats.Bgra32
                ? raw
                : new FormatConvertedBitmap(raw, PixelFormats.Bgra32, null, 0);

            int stride = bgra.PixelWidth * 4;
            byte[] pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);

            if (IsFrameBlankOrPureBlack(pixels, bgra.PixelWidth, bgra.PixelHeight, stride))
                return null;

            if (bgra.CanFreeze)
                bgra.Freeze();
            return bgra;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
                NativeMethods.SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Samples an 8×8 interior grid of a BGRA32 frame and returns true if every
    /// sampled pixel is pure black (R=G=B=0) or fully transparent (A=0).
    /// Prevents blank DWM/occlusion captures from overwriting valid cached previews.
    /// </summary>
    internal static bool IsFrameBlankOrPureBlack(byte[] bgraPixels, int width, int height, int stride)
    {
        if (bgraPixels == null || width <= 0 || height <= 0 || stride < width * 4 || bgraPixels.Length < stride * height)
            return true;

        int stepsX = Math.Min(SampleGridSteps, width);
        int stepsY = Math.Min(SampleGridSteps, height);

        for (int gy = 0; gy < stepsY; gy++)
        {
            int y = (int)(((gy + 0.5) * height) / stepsY);
            if (y >= height) y = height - 1;
            int rowOffset = y * stride;

            for (int gx = 0; gx < stepsX; gx++)
            {
                int x = (int)(((gx + 0.5) * width) / stepsX);
                if (x >= width) x = width - 1;
                int offset = rowOffset + (x * 4);

                byte b = bgraPixels[offset];
                byte g = bgraPixels[offset + 1];
                byte r = bgraPixels[offset + 2];
                byte a = bgraPixels[offset + 3];

                // Reject pure black (R=G=B=0) or fully transparent (A=0).
                if (a != 0 && (r != 0 || g != 0 || b != 0))
                    return false;
            }
        }

        return true;
    }
}
