using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace LiquidDock;

internal enum GlyphId
{
    Wifi, WifiOff, Bluetooth, BluetoothOff, Share, Moon, TaskView, Cast, Previous, Next, Play, Pause, Note,
    SunSmall, SunLarge, SpeakerLow, SpeakerHigh, SpeakerMuted, Output,
    DarkMode, Calculator, Timer, Screenshot, Settings, Lock, Clipboard, Emoji, TaskManager, Notepad,
    Back, Forward, Bell, Clock, Calendar,
}

/// <summary>
/// A picture in two colours: red stands for the first one, green for the second. The
/// largest size comes first; Width and Height are the size it is shown at.
/// </summary>
internal sealed record InkImage(byte[][] Mips, int Width, int Height)
{
    /// <summary>Pixels of the largest size per pixel shown.</summary>
    public int Density => 1 << (Mips.Length - 1);
}

/// <summary>The control center's symbols and text.</summary>
internal static class ControlGlyphs
{
    /// <summary>Symbols are drawn on a square of this many DIPs.</summary>
    public const int Size = 32;

    private static readonly ConcurrentDictionary<(GlyphId, int), InkImage> Cache = [];

    public static int Pixels(float scale) => 2 * (int)MathF.Round(Size * scale / 2);

    public static InkImage Get(GlyphId id, float scale) => Cache.GetOrAdd((id, Pixels(scale)), k => Render(k.Item1, k.Item2));

    /// <summary>Draws them all, so opening the control center never waits.</summary>
    public static void Prepare(float scale)
    {
        foreach (var id in Enum.GetValues<GlyphId>()) Get(id, scale);
    }

    private static InkImage Render(GlyphId id, int px)
    {
        // Four times as large, because parts are cut out and cutting isn't smooth.
        using var big = new Bitmap(px * 4, px * 4, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(big))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.ScaleTransform(px * 4f / Size, px * 4f / Size);
            using var pen = new Art(g);
            Draw(id, pen);
        }
        // Twice the size as well, so a symbol stays sharp while it grows.
        return new InkImage([Shrink(big, px * 2), Shrink(big, px)], px, px);
    }

    private static byte[] Shrink(Bitmap big, int px)
    {
        using var small = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.DrawImage(big, new Rectangle(0, 0, px, px));
        }
        return IconImage.Bytes(small);
    }

    // ---- Text ----

    /// <param name="size">Pixels.</param>
    /// <param name="maxWidth">Longer text ends in an ellipsis. Pixels.</param>
    /// <param name="second">Use the second colour.</param>
    public static InkImage Text(string text, float size, bool bold, bool second, int maxWidth)
    {
        using var font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        SizeF measured;
        using (var probe = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(probe))
            measured = g.MeasureString(text, font, PointF.Empty, format);
        int w = Math.Min(maxWidth, (int)MathF.Ceiling(measured.Width) + 3), h = ((int)MathF.Ceiling(measured.Height) + 1) & ~1;
        w = Math.Max(2, (w + 1) & ~1);
        h = Math.Max(2, h);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.DrawString(text, font, second ? Brushes.Lime : Brushes.Red, new RectangleF(1, 0, w - 1, h), format);
        }
        var pixels = IconImage.Bytes(bmp);
        for (int i = 0; i < pixels.Length; i++) pixels[i] = Fuller[pixels[i]];
        return new InkImage([pixels], w, h);
    }

    /// <summary>Light text on dark looks thinner than it is; this makes up for it.</summary>
    private static readonly byte[] Fuller = [.. Enumerable.Range(0, 256).Select(i => (byte)MathF.Round(255 * MathF.Pow(i / 255f, 0.74f)))];

    // ---- Symbols ----

    /// <summary>Draws in the first or second colour, and cuts out.</summary>
    private sealed class Art(Graphics g) : IDisposable
    {
        private readonly SolidBrush _first = new(Color.Red), _second = new(Color.Lime), _cut = new(Color.Transparent);

        private SolidBrush Brush(int ink) => ink == 2 ? _second : _first;

        public void Cut(Action draw)
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.SmoothingMode = SmoothingMode.None;
            draw();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingMode = CompositingMode.SourceOver;
        }

        private SolidBrush Pick(int ink) => ink == 0 ? _cut : Brush(ink);

        private Pen Pen(float width, int ink) => new(Pick(ink), width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

        /// <param name="ink">1 or 2 for a colour, 0 to cut out.</param>
        private void With(int ink, Action draw) { if (ink == 0) Cut(draw); else draw(); }

        public void Line(float width, int ink, params float[] xy) => With(ink, () =>
        {
            using var pen = Pen(width, ink);
            g.DrawLines(pen, Points(xy));
        });

        public void Arc(float cx, float cy, float r, float start, float sweep, float width, int ink, bool flat = false) => With(ink, () =>
        {
            using var pen = Pen(width, ink);
            if (flat) pen.StartCap = pen.EndCap = LineCap.Flat;
            g.DrawArc(pen, cx - r, cy - r, 2 * r, 2 * r, start, sweep);
        });

        public void Pie(float cx, float cy, float r, float start, float sweep, int ink) => With(ink, () => g.FillPie(Pick(ink), cx - r, cy - r, 2 * r, 2 * r, start, sweep));

        public void Disc(float cx, float cy, float r, int ink) => With(ink, () => g.FillEllipse(Pick(ink), cx - r, cy - r, 2 * r, 2 * r));

        public void Ring(float cx, float cy, float r, float width, int ink) => With(ink, () =>
        {
            using var pen = Pen(width, ink);
            g.DrawEllipse(pen, cx - r, cy - r, 2 * r, 2 * r);
        });

        public void Box(float x, float y, float w, float h, float r, int ink) => With(ink, () =>
        {
            using var path = IconImage.Rounded(new RectangleF(x, y, w, h), r);
            g.FillPath(Pick(ink), path);
        });

        public void Frame(float x, float y, float w, float h, float r, float width, int ink) => With(ink, () =>
        {
            using var path = IconImage.Rounded(new RectangleF(x, y, w, h), r);
            using var pen = Pen(width, ink);
            g.DrawPath(pen, path);
        });

        /// <summary>A filled shape with corners rounded by <paramref name="round"/>.</summary>
        public void Solid(float round, int ink, params float[] xy) => With(ink, () =>
        {
            var points = Points(xy);
            g.FillPolygon(Pick(ink), points);
            using var pen = Pen(round, ink);
            g.DrawPolygon(pen, points);
        });

        /// <summary>A symbol from Windows' own icon font.</summary>
        public void Font(char c, float size)
        {
            using var font = new Font(SystemStatus.GlyphFont, size, FontStyle.Regular, GraphicsUnit.Pixel);
            using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip };
            g.DrawString(c.ToString(), font, _first, new RectangleF(0, 0, Size, Size), format);
        }

        private static PointF[] Points(float[] xy)
        {
            var p = new PointF[xy.Length / 2];
            for (int i = 0; i < p.Length; i++) p[i] = new PointF(xy[2 * i], xy[2 * i + 1]);
            return p;
        }

        public void Dispose() { _first.Dispose(); _second.Dispose(); _cut.Dispose(); }
    }

    private static void Draw(GlyphId id, Art a)
    {
        switch (id)
        {
            case GlyphId.Wifi: Waves(a, 1); break;
            case GlyphId.WifiOff:
                Waves(a, 2);
                a.Line(4.6f, 0, 8.6f, 7.6f, 23.8f, 22.8f);
                a.Line(1.7f, 1, 8.6f, 7.6f, 23.8f, 22.8f);
                break;
            case GlyphId.Bluetooth: Rune(a); break;
            case GlyphId.BluetoothOff:
                Rune(a);
                a.Line(5.2f, 0, 7.6f, 8, 24.2f, 24.4f);
                a.Line(1.8f, 1, 7.6f, 8, 24.2f, 24.4f);
                break;
            case GlyphId.Share:
                a.Disc(16, 16, 2.1f, 1);
                a.Arc(16, 16, 4.9f, 132, 276, 1.7f, 1);
                a.Arc(16, 16, 7.9f, 129, 282, 1.7f, 1);
                a.Arc(16, 16, 10.9f, 127, 286, 1.7f, 1);
                break;
            case GlyphId.Moon:
                a.Disc(15.6f, 16.2f, 9.2f, 1);
                a.Disc(20.6f, 11.6f, 8.2f, 0);
                break;
            case GlyphId.TaskView:
                for (int i = 0; i < 3; i++) a.Box(2.6f, 6.4f + i * 7.3f, 4.6f, 4.6f, 1, 1);
                a.Frame(11, 7.6f, 18, 16.8f, 3, 2.2f, 2);
                break;
            case GlyphId.Cast:
                a.Frame(3, 6, 18.6f, 13.6f, 3.4f, 2, 1);
                a.Box(7.6f, 10.2f, 23, 18.2f, 5, 0);
                a.Frame(9.6f, 12.2f, 18.6f, 13.6f, 3.4f, 2, 1);
                break;
            case GlyphId.Previous:
                a.Solid(1.4f, 2, 15.2f, 11.2f, 15.2f, 20.8f, 6.6f, 16);
                a.Solid(1.4f, 2, 25, 11.2f, 25, 20.8f, 16.4f, 16);
                break;
            case GlyphId.Next:
                a.Solid(1.4f, 2, 16.8f, 11.2f, 16.8f, 20.8f, 25.4f, 16);
                a.Solid(1.4f, 2, 7, 11.2f, 7, 20.8f, 15.6f, 16);
                break;
            case GlyphId.Play: a.Solid(2.2f, 1, 9.4f, 8, 9.4f, 24, 24, 16); break;
            case GlyphId.Pause:
                a.Box(9.2f, 7.4f, 5, 17.2f, 1.6f, 1);
                a.Box(17.8f, 7.4f, 5, 17.2f, 1.6f, 1);
                break;
            case GlyphId.Note:
                a.Disc(11, 22, 3.4f, 2);
                a.Disc(21.6f, 20, 3.4f, 2);
                a.Line(2, 2, 13.4f, 22, 13.4f, 9.4f, 24, 7.4f, 24, 20);
                a.Line(3.4f, 2, 13.6f, 10.4f, 23.8f, 8.4f);
                break;
            case GlyphId.SunSmall: Sun(a, 3.1f, 5.9f, 5.9f, 1.2f); break;
            case GlyphId.SunLarge: Sun(a, 3.3f, 6, 7.7f, 1.2f); break;
            case GlyphId.SpeakerLow: Speaker(a, 16.2f); break;
            case GlyphId.SpeakerHigh:
                Speaker(a, 12.4f);
                a.Arc(13.4f, 16, 3.6f, -40, 80, 1.3f, 1);
                a.Arc(13.4f, 16, 6.6f, -38, 76, 1.3f, 1);
                a.Arc(13.4f, 16, 9.6f, -36, 72, 1.3f, 1);
                break;
            case GlyphId.SpeakerMuted:
                Speaker(a, 16.2f);
                a.Line(3.6f, 0, 8, 8.6f, 22, 23.4f);
                a.Line(1.6f, 1, 8, 8.6f, 22, 23.4f);
                break;
            case GlyphId.Output:
                a.Disc(16, 15.2f, 1.6f, 1);
                a.Arc(16, 15.2f, 3.7f, 140, 260, 1.15f, 1);
                a.Arc(16, 15.2f, 5.9f, 136, 268, 1.15f, 1);
                a.Arc(16, 15.2f, 8.1f, 133, 274, 1.15f, 1);
                a.Solid(2.6f, 0, 16, 18.2f, 20.6f, 23, 11.4f, 23);
                a.Solid(1, 1, 16, 18.2f, 20.6f, 23, 11.4f, 23);
                break;
            case GlyphId.DarkMode:
                a.Disc(16, 16, 11.2f, 1);
                a.Pie(16, 16, 9, 90, 180, 0);
                a.Disc(16, 16, 4.8f, 1);
                a.Pie(16, 16, 4.8f, -90, 180, 0);
                break;
            case GlyphId.Calculator:
                a.Box(8, 4.4f, 16, 23.2f, 3.4f, 1);
                a.Box(10.4f, 7, 11.2f, 5.4f, 1.4f, 0);
                for (int y = 0; y < 3; y++)
                    for (int x = 0; x < 3; x++) a.Disc(11.8f + x * 4.2f, 16 + y * 4, 1.25f, 0);
                break;
            case GlyphId.Timer:
                a.Arc(16, 16, 10, -90, 318, 2.1f, 2);
                a.Line(2.1f, 2, 16, 6, 16, 9.4f);
                a.Solid(1.4f, 1, 10.6f, 10.6f, 17.6f, 15.4f, 15.4f, 17.6f);
                a.Disc(16.2f, 16.2f, 1.9f, 1);
                break;
            case GlyphId.Screenshot:
                foreach (int sx in new[] { -1, 1 })
                    foreach (int sy in new[] { -1, 1 })
                    {
                        float x = 16 + 10.4f * sx, y = 16 + 10.4f * sy;
                        a.Line(2, 2, x - 5.2f * sx, y, x - 2.2f * sx, y, x - 0.6f * sx, y - 0.6f * sy, x, y - 2.2f * sy, x, y - 5.2f * sy);
                    }
                a.Box(9.4f, 12, 13.2f, 9.6f, 2.2f, 1);
                a.Box(12.8f, 10.2f, 6.4f, 4, 1.4f, 1);
                a.Disc(16, 16.6f, 3.5f, 0);
                a.Disc(16, 16.6f, 2.2f, 1);
                break;
            case GlyphId.Back: a.Line(2.1f, 1, 18.2f, 11, 13.2f, 16, 18.2f, 21); break;
            case GlyphId.Forward: a.Line(2.1f, 1, 13.8f, 11, 18.8f, 16, 13.8f, 21); break;
            case GlyphId.Bell:
                a.Pie(16, 14.4f, 6.4f, 180, 180, 1);
                a.Solid(1.2f, 1, 9.9f, 14.2f, 22.1f, 14.2f, 22.8f, 19.6f, 24.2f, 21, 7.8f, 21, 9.2f, 19.6f);
                a.Disc(16, 8, 1.6f, 1);
                a.Pie(16, 23, 2.7f, 0, 180, 1);
                break;
            case GlyphId.Clock:
                a.Ring(16, 16, 10.2f, 2, 2);
                a.Line(2, 1, 16, 10, 16, 16, 20, 18.4f);
                break;
            case GlyphId.Calendar:
                a.Frame(6, 7.4f, 20, 18.4f, 4, 2, 2);
                a.Line(2, 2, 6.4f, 13, 25.6f, 13);
                a.Line(2, 1, 11.4f, 5.4f, 11.4f, 9);
                a.Line(2, 1, 20.6f, 5.4f, 20.6f, 9);
                a.Box(10.4f, 16.2f, 4.4f, 4.4f, 1.2f, 1);
                break;
            case GlyphId.Settings: a.Font('', 23); break;
            case GlyphId.Lock: a.Font('', 22); break;
            case GlyphId.Clipboard: a.Font('', 22); break;
            case GlyphId.Emoji: a.Font('', 23); break;
            case GlyphId.TaskManager: a.Font('', 23); break;
            case GlyphId.Notepad: a.Font('', 22); break;
        }
    }

    private static void Waves(Art a, int ink)
    {
        const float x = 16, y = 22;
        a.Pie(x, y, 4, 225, 90, ink);
        a.Arc(x, y, 7.4f, 225, 90, 2.9f, ink, flat: true);
        a.Arc(x, y, 12, 225, 90, 2.9f, ink, flat: true);
    }

    private static void Rune(Art a) => a.Line(1.9f, 1, 10, 10.8f, 21, 20.6f, 15.8f, 25.4f, 15.8f, 6.6f, 21, 11.4f, 10, 21.2f);

    private static void Sun(Art a, float disc, float from, float to, float width)
    {
        a.Disc(16, 16, disc, 2);
        for (int i = 0; i < 8; i++)
        {
            (float s, float c) = MathF.SinCos(i * MathF.PI / 4);
            a.Line(width, 2, 16 + c * from, 16 + s * from, 16 + c * to + 0.01f, 16 + s * to);
        }
    }

    private static void Speaker(Art a, float x) =>
        a.Solid(1.2f, 1, x - 6.4f, 13.6f, x - 4, 13.6f, x, 10.4f, x, 21.6f, x - 4, 18.4f, x - 6.4f, 18.4f);
}
