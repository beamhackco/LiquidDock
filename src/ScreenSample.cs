using System.Drawing;
using System.Runtime.InteropServices;

namespace LiquidDock;

/// <summary>What one screen shows, a quarter of its size. Kept in memory only, never saved.</summary>
internal sealed record ScreenSample(byte[] Pixels, int Width, int Height)
{
    public static Size SizeFor(Size screen) => new(Math.Max(1, screen.Width / 4), Math.Max(1, screen.Height / 4));

    /// <summary>Takes a few milliseconds, so not on the UI or render thread.</summary>
    public static ScreenSample? Take(Rectangle screen)
    {
        var size = SizeFor(screen.Size);
        nint from = GetDC(0), dc = CreateCompatibleDC(from), bitmap = 0, old = 0;
        try
        {
            var header = new BITMAPINFOHEADER { biSize = 40, biWidth = size.Width, biHeight = -size.Height, biPlanes = 1, biBitCount = 32 };
            bitmap = CreateDIBSection(dc, ref header, 0, out nint bits, 0, 0);
            if (bitmap == 0) return null;
            old = SelectObject(dc, bitmap);
            SetStretchBltMode(dc, 3 /* COLORONCOLOR: every fourth pixel, which the blur then smooths */);
            if (!StretchBlt(dc, 0, 0, size.Width, size.Height, from, screen.X, screen.Y, screen.Width, screen.Height, 0x00CC0020 /* SRCCOPY */)) return null;
            GdiFlush();
            var pixels = new byte[size.Width * size.Height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new ScreenSample(pixels, size.Width, size.Height);
        }
        finally
        {
            if (old != 0) SelectObject(dc, old);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(0, from);
        }
    }

    /// <summary>Average brightness, 0 to 1, just inside a window's edge and a little outside it. NaN if there is nothing there.</summary>
    /// <param name="frame">In pixels from the screen's corner.</param>
    public (float Inside, float Outside) Edges(Rectangle frame)
    {
        var f = Rectangle.FromLTRB(frame.Left / 4, frame.Top / 4, frame.Right / 4, frame.Bottom / 4);
        // Past the window's own shadow, so that isn't taken for the background.
        return (Band(f, -1, -4), Band(f, 10, 5));
    }

    /// <summary>The ring between two distances from the edge; positive is outside.</summary>
    private float Band(Rectangle f, int outer, int inner)
    {
        var o = Rectangle.Inflate(f, outer, outer);
        var i = Rectangle.Inflate(f, inner, inner);
        double sum = 0;
        long n = 0;
        for (int y = Math.Max(0, o.Top); y < Math.Min(Height, o.Bottom); y++)
        {
            bool through = y >= i.Top && y < i.Bottom;
            for (int x = Math.Max(0, o.Left); x < Math.Min(Width, o.Right); x++)
            {
                if (through && x >= i.Left && x < i.Right) { x = i.Right - 1; continue; }
                int at = (y * Width + x) * 4;
                sum += 0.0722 * Pixels[at] + 0.7152 * Pixels[at + 1] + 0.2126 * Pixels[at + 2];
                n++;
            }
        }
        return n == 0 ? float.NaN : (float)(sum / n / 255);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biX, biY, biClrUsed, biClrImportant; }

    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32")] private static extern bool StretchBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, int sw, int sh, uint op);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);
}

/// <summary>Picks how bright the glass between a window and its background must be.</summary>
internal static class PlateContrast
{
    /// <summary>What accessibility guidelines ask of edges that have to be told apart.</summary>
    private const float Wanted = 3.2f; // 3, and a little for the shading of the glass

    public static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    private static float Gamma(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1 / 2.4f) - 0.055f;

    public static float Ratio(float a, float b)
    {
        float x = Linear(a) + 0.05f, y = Linear(b) + 0.05f;
        return MathF.Max(x, y) / MathF.Min(x, y);
    }

    /// <summary>Contrast with whichever side it is closer to.</summary>
    public static float Worst(float tone, float app, float behind) => MathF.Min(Ratio(tone, app), Ratio(tone, behind));

    /// <param name="app">Brightness of the window's edge, 0 to 1.</param>
    /// <param name="behind">Brightness around it.</param>
    /// <param name="now">The tone it has; only left for one that is clearly better, so it doesn't flicker.</param>
    public static float Tone(float app, float behind, float? now = null)
    {
        if (float.IsNaN(app) || float.IsNaN(behind)) return now ?? 0.5f;
        float a = Linear(app) + 0.05f, b = Linear(behind) + 0.05f, low = MathF.Min(a, b), high = MathF.Max(a, b);
        float[] choices = [Gamma(Math.Clamp(high * Wanted - 0.05f, 0, 0.92f)), Gamma(Math.Clamp(low / Wanted - 0.05f, 0.004f, 1)), Gamma(Math.Clamp(MathF.Sqrt(low * high) - 0.05f, 0, 1))];

        // Enough contrast first; among those the gentlest, closest to the background.
        float Score(float t) => MathF.Min(Wanted * 0.98f, Worst(t, app, behind)) * 10 - MathF.Abs(t - behind);
        float best = choices.MaxBy(Score);
        return now is { } n && Score(n) > Score(best) - 2.5f ? n : best;
    }
}
