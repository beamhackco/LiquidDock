using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// Rounds the corners of maximized windows, which Windows always leaves square. Small
/// click-through pieces showing the wallpaper sit directly above the window, so anything
/// in front of the window is in front of them too. UI thread only.
/// </summary>
internal sealed class RoundedCorners : IDisposable
{
    /// <summary>Measured from macOS, in DIPs, with the curve of the dock's own corners.</summary>
    public const float Radius = 26, Power = 2.4f;

    private sealed class Corner(bool right, bool top)
    {
        public readonly bool Right = right, Top = top;
        public nint Hwnd;
        public Rectangle At;
        public bool Shown, Stale = true;
    }

    private sealed class Screen(ScreenInfo info)
    {
        public readonly ScreenInfo Info = info;
        public readonly int Size = (int)MathF.Round(Radius * info.Scale);
        public readonly Corner[] Corners = [new(false, false), new(true, false), new(false, true), new(true, true)];
        /// <summary>The wallpaper along the left and right edge of the screen, from top to bottom.</summary>
        public Bitmap? Left, Right;
        public nint Target;
    }

    private readonly Action<Action> _onUi;
    private List<Screen> _screens = [];
    private bool _on, _topToo;

    /// <param name="onUi">Runs something on the UI thread.</param>
    public RoundedCorners(Action<Action> onUi) => _onUi = onUi;

    /// <param name="on">Round the bottom corners.</param>
    /// <param name="topToo">And the top ones, for windows that don't touch the top of the screen.</param>
    public void Configure(bool on, bool topToo)
    {
        if ((on, topToo) == (_on, _topToo)) return;
        (_on, _topToo) = (on, topToo);
        Update();
    }

    public bool Owns(nint hwnd) => _screens.Exists(s => Array.Exists(s.Corners, c => c.Hwnd == hwnd));

    /// <summary>The frontmost piece on a window, or the window itself if it has none.</summary>
    public nint TopPiece(nint hwnd) => _screens.Find(s => s.Target == hwnd)?.Corners.LastOrDefault(c => c.Shown)?.Hwnd ?? hwnd;

    /// <summary>Is this one of the windows being rounded?</summary>
    public bool Rounds(nint hwnd) => _screens.Exists(s => s.Target == hwnd);

    /// <summary>Starts over for these screens. Wallpapers are handed in with <see cref="SetWallpaper"/>.</summary>
    public void Rebuild(IEnumerable<ScreenInfo> screens)
    {
        Clear();
        foreach (var info in screens)
        {
            var s = new Screen(info);
            foreach (var c in s.Corners) c.Hwnd = Create();
            _screens.Add(s);
        }
        Update();
    }

    private static nint Create()
    {
        nint h = CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            DockApp.ClassName, "Liquid Dock Corner", WS_POPUP, 0, 0, 1, 1, 0, 0, GetModuleHandleW(null), 0);
        return h != 0 ? h : throw new Win32Exception();
    }

    /// <summary>A screen's wallpaper. Only its left and right edge are kept. Call from any thread.</summary>
    public void SetWallpaper(ScreenInfo info, Bitmap wallpaper)
    {
        int width = Math.Min(wallpaper.Width, (int)MathF.Ceiling((Radius + WindowGaps.Max + 2) * info.Scale));
        Bitmap Cut(int x) => wallpaper.Clone(new Rectangle(x, 0, width, wallpaper.Height), PixelFormat.Format32bppRgb);
        Bitmap left = Cut(0), right = Cut(wallpaper.Width - width);
        _onUi(() =>
        {
            if (_screens.Find(s => s.Info.Handle == info.Handle) is not { } s) { left.Dispose(); right.Dispose(); return; }
            s.Left?.Dispose();
            s.Right?.Dispose();
            (s.Left, s.Right) = (left, right);
            foreach (var c in s.Corners) c.Stale = true;
            Update();
        });
    }

    /// <summary>Puts the pieces where they belong now.</summary>
    public void Update()
    {
        foreach (var s in _screens)
        {
            s.Target = _on ? TopMaximized(s.Info.Handle) : 0;
            RECT f = default;
            if (s.Target != 0 && DwmGetWindowAttribute(s.Target, 9 /* EXTENDED_FRAME_BOUNDS */, out f, Marshal.SizeOf<RECT>()) != 0) s.Target = 0;
            var frame = Rectangle.Intersect(f.ToRectangle(), s.Info.Bounds);
            if (s.Target != 0 && frame == s.Info.Bounds && (_topToo || !HasCaption(s.Target))) s.Target = 0; // really full screen
            if (s.Target == 0)
            {
                foreach (var c in s.Corners) Hide(c);
                continue;
            }
            foreach (var c in s.Corners)
            {
                if (c.Top && (!_topToo || frame.Top <= s.Info.Bounds.Top)) { Hide(c); continue; }
                Show(s, c, new Rectangle(c.Right ? frame.Right - s.Size : frame.Left, c.Top ? frame.Top : frame.Bottom - s.Size, s.Size, s.Size));
            }
            Stack(s);
        }
    }

    private static bool HasCaption(nint h) => ((uint)GetWindowLongPtrW(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;

    /// <summary>Directly above the window: never over anything that covers it.</summary>
    private static void Stack(Screen s)
    {
        const uint GW_HWNDPREV = 3;
        nint below = s.Target;
        foreach (var c in s.Corners)
        {
            if (!c.Shown) continue;
            nint above = GetWindow(below, GW_HWNDPREV);
            if (above != c.Hwnd) SetWindowPos(c.Hwnd, above /* or 0, the top */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
            below = c.Hwnd;
        }
    }

    /// <summary>The frontmost maximized window on a screen.</summary>
    private static nint TopMaximized(nint monitor)
    {
        nint found = 0;
        EnumWindows((h, _) =>
        {
            if (!IsZoomed(h) || MonitorFromWindow(h, 2) != monitor || !AppTracker.IsAppWindow(h)) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    private static void Hide(Corner c)
    {
        if (!c.Shown) return;
        c.Shown = false;
        ShowWindow(c.Hwnd, 0);
    }

    private static void Show(Screen s, Corner c, Rectangle at)
    {
        // Where the piece is inside the kept wallpaper.
        var strip = c.Right ? s.Right : s.Left;
        int x = strip is null ? 0 : at.X - (c.Right ? s.Info.Bounds.Right - strip.Width : s.Info.Bounds.X), y = at.Y - s.Info.Bounds.Y;
        if (strip is null || x < 0 || y < 0 || x + at.Width > strip.Width || y + at.Height > strip.Height) { Hide(c); return; }

        if (c.Stale || c.At != at)
        {
            c.At = at;
            c.Stale = false;
            Paint(c, strip, x, y);
        }
        if (c.Shown) return;
        c.Shown = true;
        ShowWindow(c.Hwnd, 8 /* SW_SHOWNA */);
    }

    /// <summary>Wallpaper outside the curve, nothing inside it.</summary>
    private static void Paint(Corner c, Bitmap strip, int left, int top)
    {
        int n = c.At.Width;
        var data = strip.LockBits(new Rectangle(left, top, n, n), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var pixels = new byte[n * n * 4];
        try
        {
            for (int y = 0; y < n; y++) Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * n * 4, n * 4);
        }
        finally { strip.UnlockBits(data); }

        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float a = Outside(c.Right ? n - 1 - x : x, c.Top ? n - 1 - y : y, n);
                int i = (y * n + x) * 4;
                for (int k = 0; k < 3; k++) pixels[i + k] = (byte)MathF.Round(pixels[i + k] * a);
                pixels[i + 3] = (byte)MathF.Round(255 * a);
            }

        nint screen = GetDC(0), dc = CreateCompatibleDC(screen), bitmap = 0, old = 0;
        try
        {
            var header = new BITMAPINFOHEADER { biSize = 40, biWidth = n, biHeight = -n, biPlanes = 1, biBitCount = 32 };
            bitmap = CreateDIBSection(dc, ref header, 0, out nint bits, 0, 0);
            if (bitmap == 0) return;
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            old = SelectObject(dc, bitmap);
            var pos = new POINT { X = c.At.X, Y = c.At.Y };
            var size = new POINT { X = n, Y = n };
            var zero = new POINT();
            uint blend = 0x01FF0000; // source over, opaque, per-pixel alpha
            UpdateLayeredWindow(c.Hwnd, screen, ref pos, ref size, dc, ref zero, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            if (old != 0) SelectObject(dc, old);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(0, screen);
        }
    }

    /// <summary>How much of a pixel lies outside the curve of a bottom left corner.</summary>
    private static float Outside(int x, int y, int n)
    {
        int hits = 0;
        const int sub = 6;
        for (int j = 0; j < sub; j++)
            for (int i = 0; i < sub; i++)
            {
                float dx = 1 - (x + (i + 0.5f) / sub) / n, dy = (y + (j + 0.5f) / sub) / n;
                if (MathF.Pow(dx, Power) + MathF.Pow(dy, Power) > 1) hits++;
            }
        return hits / (float)(sub * sub);
    }

    private void Clear()
    {
        foreach (var s in _screens)
        {
            foreach (var c in s.Corners) DestroyWindow(c.Hwnd);
            s.Left?.Dispose();
            s.Right?.Dispose();
        }
        _screens = [];
    }

    public void Dispose() => Clear();

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biX, biY, biClrUsed, biClrImportant; }

    [DllImport("user32")] private static extern bool UpdateLayeredWindow(nint hwnd, nint dst, ref POINT pos, ref POINT size, nint src, ref POINT srcPos, int key, ref uint blend, uint flags);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);
}
