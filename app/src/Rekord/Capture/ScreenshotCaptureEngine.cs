using System;
using System.Runtime.InteropServices;
using Rekord.Native;
using Rekord.SystemServices;
using RekordCore;
using SkiaSharp;

namespace Rekord.Capture;

public sealed class ScreenshotCaptureResult : IDisposable
{
    public SKBitmap Bitmap { get; }
    public SizeD LogicalSize { get; }
    public double DpiScale { get; }
    public bool IsWindowCapture { get; }

    public ScreenshotCaptureResult(SKBitmap bitmap, SizeD logicalSize, double dpiScale, bool isWindowCapture = false)
    {
        Bitmap = bitmap;
        LogicalSize = logicalSize;
        DpiScale = Math.Max(1.0, dpiScale);
        IsWindowCapture = isWindowCapture;
    }

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// Captures crisp full-resolution single frames for a selected screen region (Per-Monitor DPI V2 GDI BitBlt)
/// or a snapped top-level window (PrintWindow PW_RENDERFULLCONTENT with automatic region fallback).
/// </summary>
public static class ScreenshotCaptureEngine
{
    public static ScreenshotCaptureResult CaptureRegion(
        DisplayMonitor monitor,
        RectD logicalLocalRect,
        bool includeCursor = false)
    {
        var scale = Math.Max(1.0, monitor.DpiScale);
        var relX = Math.Clamp((int)Math.Round(logicalLocalRect.X * scale), 0, Math.Max(0, monitor.PhysicalWidth - 1));
        var relY = Math.Clamp((int)Math.Round(logicalLocalRect.Y * scale), 0, Math.Max(0, monitor.PhysicalHeight - 1));
        var physW = Math.Clamp((int)Math.Round(logicalLocalRect.Width * scale), 1, Math.Max(1, monitor.PhysicalWidth - relX));
        var physH = Math.Clamp((int)Math.Round(logicalLocalRect.Height * scale), 1, Math.Max(1, monitor.PhysicalHeight - relY));

        var srcX = monitor.PhysicalX + relX;
        var srcY = monitor.PhysicalY + relY;

        var bitmap = CaptureDesktopRect(srcX, srcY, physW, physH, includeCursor);
        return new ScreenshotCaptureResult(
            bitmap,
            new SizeD(physW / scale, physH / scale),
            scale,
            isWindowCapture: false
        );
    }

    public static ScreenshotCaptureResult CaptureWindowOrRegion(
        IntPtr windowHandle,
        DisplayMonitor monitor,
        RectD fallbackLogicalLocalRect,
        bool includeCursor = false)
    {
        if (windowHandle != IntPtr.Zero && Win32Interop.IsWindowVisible(windowHandle) && !Win32Interop.IsIconic(windowHandle))
        {
            var captured = TryCaptureWindowViaPrintWindow(windowHandle, monitor.DpiScale);
            if (captured is not null)
                return captured;
        }

        return CaptureRegion(monitor, fallbackLogicalLocalRect, includeCursor);
    }

    private static ScreenshotCaptureResult? TryCaptureWindowViaPrintWindow(IntPtr hWnd, double dpiScale)
    {
        if (!Win32Interop.GetWindowRect(hWnd, out var winRect) || winRect.Width <= 0 || winRect.Height <= 0)
            return null;

        Win32Interop.RECT dwmRect;
        var hasDwm = Win32Interop.DwmGetWindowAttribute(
            hWnd,
            Win32Interop.DWMWA_EXTENDED_FRAME_BOUNDS,
            out dwmRect,
            Marshal.SizeOf<Win32Interop.RECT>()
        ) == 0 && dwmRect.Width > 0 && dwmRect.Height > 0;

        var screenDc = Win32Interop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;

        var memDc = Win32Interop.CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }

        var hBmp = Win32Interop.CreateCompatibleBitmap(screenDc, winRect.Width, winRect.Height);
        if (hBmp == IntPtr.Zero)
        {
            Win32Interop.DeleteDC(memDc);
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }

        var oldObj = Win32Interop.SelectObject(memDc, hBmp);
        try
        {
            if (!Win32Interop.PrintWindow(hWnd, memDc, Win32Interop.PW_RENDERFULLCONTENT))
                return null;

            var rawBytes = ReadBgraPixels(memDc, hBmp, winRect.Width, winRect.Height, forceOpaque: true);
            if (rawBytes is null) return null;

            // Reject completely black PrintWindow frames (some GPU-exclusive windows fail PrintWindow silently)
            if (IsUniformlyBlack(rawBytes))
                return null;

            using var fullBmp = WrapBgraBitmap(rawBytes, winRect.Width, winRect.Height);

            // Crop invisible Win10/11 drop-shadow margins to DWM extended frame bounds if available
            SKBitmap finalBmp;
            if (hasDwm &&
                dwmRect.Left >= winRect.Left &&
                dwmRect.Top >= winRect.Top &&
                dwmRect.Right <= winRect.Right &&
                dwmRect.Bottom <= winRect.Bottom)
            {
                var cx = dwmRect.Left - winRect.Left;
                var cy = dwmRect.Top - winRect.Top;
                var cw = Math.Max(1, dwmRect.Width);
                var ch = Math.Max(1, dwmRect.Height);

                var info = new SKImageInfo(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
                finalBmp = new SKBitmap(info);
                using var canvas = new SKCanvas(finalBmp);
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(fullBmp, new SKRect(cx, cy, cx + cw, cy + ch), new SKRect(0, 0, cw, ch));
                canvas.Flush();
            }
            else
            {
                finalBmp = fullBmp.Copy();
            }

            var safeScale = Math.Max(1.0, dpiScale);
            return new ScreenshotCaptureResult(
                finalBmp,
                new SizeD(finalBmp.Width / safeScale, finalBmp.Height / safeScale),
                safeScale,
                isWindowCapture: true
            );
        }
        finally
        {
            Win32Interop.SelectObject(memDc, oldObj);
            Win32Interop.DeleteObject(hBmp);
            Win32Interop.DeleteDC(memDc);
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static SKBitmap CaptureDesktopRect(int srcX, int srcY, int width, int height, bool includeCursor)
    {
        var screenDc = Win32Interop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("Gagal mendapatkan desktop DC untuk screenshot.");

        var memDc = Win32Interop.CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Gagal membuat compatible DC untuk screenshot.");
        }

        var hBmp = Win32Interop.CreateCompatibleBitmap(screenDc, width, height);
        if (hBmp == IntPtr.Zero)
        {
            Win32Interop.DeleteDC(memDc);
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Gagal mengalokasikan bitmap screenshot.");
        }

        var oldObj = Win32Interop.SelectObject(memDc, hBmp);
        try
        {
            if (!Win32Interop.BitBlt(memDc, 0, 0, width, height, screenDc, srcX, srcY, Win32Interop.SRCCOPY | Win32Interop.CAPTUREBLT))
                throw new InvalidOperationException("GDI BitBlt gagal menangkap area layar.");

            if (includeCursor)
                DrawCursorOntoDc(memDc, srcX, srcY);

            var bgra = ReadBgraPixels(memDc, hBmp, width, height, forceOpaque: true)
                ?? throw new InvalidOperationException("Gagal membaca piksel bitmap screenshot.");

            return WrapBgraBitmap(bgra, width, height);
        }
        finally
        {
            Win32Interop.SelectObject(memDc, oldObj);
            Win32Interop.DeleteObject(hBmp);
            Win32Interop.DeleteDC(memDc);
            Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCursorOntoDc(IntPtr memDc, int originX, int originY)
    {
        var ci = new Win32Interop.CURSORINFO { cbSize = Marshal.SizeOf<Win32Interop.CURSORINFO>() };
        if (!Win32Interop.GetCursorInfo(ref ci) || (ci.flags & Win32Interop.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
            return;

        var drawX = ci.ptScreenPos.X - originX;
        var drawY = ci.ptScreenPos.Y - originY;
        if (Win32Interop.GetIconInfo(ci.hCursor, out var iconInfo))
        {
            drawX -= iconInfo.xHotspot;
            drawY -= iconInfo.yHotspot;
            if (iconInfo.hbmColor != IntPtr.Zero) Win32Interop.DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) Win32Interop.DeleteObject(iconInfo.hbmMask);
        }

        _ = Win32Interop.DrawIconEx(memDc, drawX, drawY, ci.hCursor, 0, 0, 0, IntPtr.Zero, Win32Interop.DI_NORMAL);
    }

    private static byte[]? ReadBgraPixels(IntPtr hdc, IntPtr hBmp, int width, int height, bool forceOpaque)
    {
        var bi = new Win32Interop.BITMAPINFO
        {
            bmiHeader = new Win32Interop.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32Interop.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        var bytes = new byte[width * height * 4];
        var lines = Win32Interop.GetDIBits(hdc, hBmp, 0, (uint)height, bytes, ref bi, Win32Interop.DIB_RGB_COLORS);
        if (lines <= 0)
            return null;

        if (forceOpaque)
        {
            for (var i = 3; i < bytes.Length; i += 4)
                bytes[i] = 255;
        }
        return bytes;
    }

    private static SKBitmap WrapBgraBitmap(byte[] bgraBytes, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var bmp = new SKBitmap(info);
        Marshal.Copy(bgraBytes, 0, bmp.GetPixels(), bgraBytes.Length);
        return bmp;
    }

    private static bool IsUniformlyBlack(byte[] bgra)
    {
        var step = Math.Max(4, (bgra.Length / 4 / 200) * 4);
        for (var i = 0; i + 2 < bgra.Length; i += step)
        {
            if (bgra[i] > 2 || bgra[i + 1] > 2 || bgra[i + 2] > 2)
                return false;
        }
        return true;
    }
}
