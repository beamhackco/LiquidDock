using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LiquidDock;

/// <summary>Reproduces the desktop background of one monitor as a bitmap.</summary>
internal static class Wallpaper
{
    private enum Position { Center, Tile, Stretch, Fit, Fill, Span }

    public static Bitmap Compose(Rectangle monitor)
    {
        var (path, position, background) = Query(monitor);
        var canvas = new Bitmap(monitor.Width, monitor.Height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(canvas);
        g.Clear(background);

        using var image = TryLoad(path);
        if (image is null) return canvas;

        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        if (position == Position.Tile)
        {
            for (int y = 0; y < monitor.Height; y += image.Height)
                for (int x = 0; x < monitor.Width; x += image.Width)
                    g.DrawImage(image, x, y, image.Width, image.Height);
            return canvas;
        }

        // Span covers the whole virtual desktop; everything else covers this monitor.
        var area = new Rectangle(Point.Empty, monitor.Size);
        if (position == Position.Span)
        {
            var v = SystemInformation.VirtualScreen;
            area = new Rectangle(v.X - monitor.X, v.Y - monitor.Y, v.Width, v.Height);
        }

        float sx = (float)area.Width / image.Width, sy = (float)area.Height / image.Height;
        (sx, sy) = position switch
        {
            Position.Center => (1f, 1f),
            Position.Stretch => (sx, sy),
            Position.Fit => (Math.Min(sx, sy), Math.Min(sx, sy)),
            _ => (Math.Max(sx, sy), Math.Max(sx, sy)),
        };
        float w = image.Width * sx, h = image.Height * sy;
        var dest = Rectangle.Round(new RectangleF(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe at the image border
        g.DrawImage(image, dest, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attrs);
        return canvas;
    }

    private static (string? Path, Position Position, Color Background) Query(Rectangle monitor)
    {
        try
        {
            var dw = (IDesktopWallpaper)new DesktopWallpaperClass();
            string? path = null;
            uint count = dw.GetMonitorDevicePathCount();
            for (uint i = 0; i < count && path is null; i++)
            {
                string id = dw.GetMonitorDevicePathAt(i);
                try
                {
                    // Throws for monitors that are known but not attached.
                    dw.GetMonitorRECT(id, out var r);
                    if (r.Left == monitor.Left && r.Top == monitor.Top) path = dw.GetWallpaper(id);
                }
                catch (COMException) { }
            }
            return (path, (Position)dw.GetPosition(), ColorTranslator.FromWin32((int)dw.GetBackgroundColor()));
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            return (null, Position.Fill, Color.Black);
        }
    }

    private static Image? TryLoad(string? path)
    {
        // Windows keeps its own copy, which still works if the original was moved
        // or is an online-only OneDrive file.
        string transcoded = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        foreach (var candidate in new[] { path, transcoded })
        {
            if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate)) continue;
            try { return Image.FromFile(candidate); }
            catch (Exception e) when (e is OutOfMemoryException or IOException or ArgumentException or ExternalException) { }
        }
        return null;
    }

    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass { }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
        uint GetMonitorDevicePathCount();
        void GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId, out Native.RECT rect);
        void SetBackgroundColor(uint color);
        uint GetBackgroundColor();
        void SetPosition(int position);
        int GetPosition();
    }
}
