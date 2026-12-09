using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace LiquidDock;

/// <summary>Icon artwork placed on a square tile, with all its smaller sizes ready for the GPU.</summary>
internal sealed class IconImage
{
    /// <summary>
    /// Four times the resting icon, so one of the smaller sizes matches the resting icon
    /// pixel for pixel and looks sharp.
    /// </summary>
    public static int SizeFor(GlassStyle style, float scale) => 4 * (int)MathF.Round(style.IconSize * scale);

    /// <summary>Premultiplied BGRA, largest first.</summary>
    public required byte[][] Mips { get; init; }
    public required int Size { get; init; }
    public required bool DarkTile { get; init; }
    /// <summary>Stands by itself, without a tile behind it.</summary>
    public bool Bare { get; init; }

    /// <summary>Takes any icon. Full squares fill the tile, everything else sits on it.</summary>
    public static IconImage FromBitmap(Bitmap source, int size)
    {
        var bounds = ContentBounds(source);
        bool full = IsFullBleed(source, bounds);
        bool dark = !full && IsNearWhite(source, bounds);

        float box = full ? 260 : 256 * 0.74f;
        float k = box / Math.Max(bounds.Width, bounds.Height);
        var dest = new RectangleF((256 - bounds.Width * k) / 2, (256 - bounds.Height * k) / 2, bounds.Width * k, bounds.Height * k);
        return Build(size, dark, g =>
        {
            using var attrs = new ImageAttributes();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(source, [dest.Location, new PointF(dest.Right, dest.Top), new PointF(dest.Left, dest.Bottom)],
                bounds, GraphicsUnit.Pixel, attrs);
        });
    }

    /// <summary>Draws the artwork by code, on a 256 x 256 canvas.</summary>
    /// <param name="redrawSmall">Draw each size afresh, so text stays sharp when small.</param>
    public static IconImage Build(int size, bool darkTile, Action<Graphics> draw, bool redrawSmall = false, bool bare = false)
    {
        using var canvas = Draw(size, draw);
        var mips = new List<byte[]> { Bytes(canvas) };
        for (int s = size / 2; s >= 12 && mips.Count < 5; s /= 2)
        {
            using var small = redrawSmall ? Draw(s, draw) : Shrink(canvas, s);
            mips.Add(Bytes(small));
        }
        return new IconImage { Mips = [.. mips], Size = size, DarkTile = darkTile, Bare = bare };
    }

    private static Bitmap Draw(int size, Action<Graphics> draw)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        HighQuality(g);
        g.ScaleTransform(size / 256f, size / 256f);
        draw(g);
        return bmp;
    }

    private static Bitmap Shrink(Bitmap source, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        HighQuality(g);
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(source, new Rectangle(0, 0, size, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
        return bmp;
    }

    private static void HighQuality(Graphics g)
    {
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        g.CompositingQuality = CompositingQuality.HighSpeed; // no gamma conversion of premultiplied pixels
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    internal static byte[] Bytes(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var bytes = new byte[bmp.Width * bmp.Height * 4];
            for (int y = 0; y < bmp.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * bmp.Width * 4, bmp.Width * 4);
            return bytes;
        }
        finally { bmp.UnlockBits(data); }
    }

    private static Rectangle ContentBounds(Bitmap b)
    {
        var px = Bytes(b);
        int w = b.Width, h = b.Height; // each read is a GDI+ call, too slow per pixel
        int l = w, t = h, r = -1, bt = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[(y * w + x) * 4 + 3] > 10)
                {
                    l = Math.Min(l, x); r = Math.Max(r, x);
                    t = Math.Min(t, y); bt = Math.Max(bt, y);
                }
        return r < 0 ? new Rectangle(Point.Empty, b.Size) : Rectangle.FromLTRB(l, t, r + 1, bt + 1);
    }

    /// <summary>True if the artwork is opaque all the way along the tile's own outline.</summary>
    private static bool IsFullBleed(Bitmap b, Rectangle r)
    {
        if (Math.Abs(r.Width - r.Height) > 0.06 * Math.Max(r.Width, r.Height)) return false;
        int solid = 0;
        const int samples = 96;
        for (int i = 0; i < samples; i++)
        {
            double a = 2 * Math.PI * i / samples;
            double c = Math.Cos(a), s = Math.Sin(a);
            // Superellipse of power 5, close to the tile's shape, 5% inside the edge.
            double k = Math.Pow(Math.Pow(Math.Abs(c), 5) + Math.Pow(Math.Abs(s), 5), -0.2) * 0.95;
            int x = (int)(r.X + r.Width * (0.5 + 0.5 * c * k)), y = (int)(r.Y + r.Height * (0.5 + 0.5 * s * k));
            if (b.GetPixel(Math.Clamp(x, 0, b.Width - 1), Math.Clamp(y, 0, b.Height - 1)).A > 200) solid++;
        }
        return solid >= samples * 0.93;
    }

    private static bool IsNearWhite(Bitmap b, Rectangle r)
    {
        double sum = 0, sat = 0, weight = 0;
        for (int y = r.Top; y < r.Bottom; y += 3)
            for (int x = r.Left; x < r.Right; x += 3)
            {
                var c = b.GetPixel(x, y);
                sum += c.A * c.GetBrightness();
                sat += c.A * (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / 255.0;
                weight += c.A;
            }
        return weight > 0 && sum / weight > 0.84 && sat / weight < 0.18;
    }
}

/// <summary>An icon's name, drawn once as white text.</summary>
internal sealed class LabelImage
{
    public required byte[] Pixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }

    public static LabelImage Create(string text, float scale)
    {
        if (text.Length > 60) text = text[..59] + "…";
        using var font = new Font("Segoe UI", 13 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
        SizeF size;
        using (var probe = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(probe))
            size = g.MeasureString(text, font, PointF.Empty, format);

        // Even sizes centre exactly on whole pixels.
        int w = ((int)MathF.Ceiling(size.Width) + 3) & ~1, h = ((int)MathF.Ceiling(size.Height) + 1) & ~1;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(text, font, Brushes.White, new PointF(1, 0), format);
        }
        return new LabelImage { Pixels = IconImage.Bytes(bmp), Width = w, Height = h };
    }
}
