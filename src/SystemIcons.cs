using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LiquidDock;

/// <summary>The dock's own icons, drawn by code on a 256 x 256 canvas.</summary>
internal static class SystemIcons
{
    private static readonly Color Ink = Color.FromArgb(34, 34, 38), Red = Color.FromArgb(255, 59, 48);

    // ---- Recycle bin: a frosted tub that the dock's glass shows through ----

    public static IconImage Bin(int size, bool full) => IconImage.Build(size, false, g => DrawBin(g, full), bare: true);

    private static void DrawBin(Graphics g, bool full)
    {
        const float top = 62, bottom = 232;
        // As large as the tiles beside it.
        g.TranslateTransform(128, 136);
        g.ScaleTransform(1.12f, 1.12f);
        g.TranslateTransform(-128, -136);
        using (var soft = new GraphicsPath())
        {
            soft.AddEllipse(48, 216, 160, 32);
            using var shade = new PathGradientBrush(soft) { CenterColor = Color.FromArgb(70, 0, 0, 0), SurroundColors = [Color.Transparent] };
            g.FillPath(shade, soft);
        }

        // The far wall, seen through the opening.
        using (var mouth = IconImage.Rounded(new RectangleF(28, 40, 200, 44), 22))
        using (var dark = new LinearGradientBrush(new RectangleF(28, 38, 200, 48), Color.FromArgb(205, 118, 124, 134), Color.FromArgb(175, 172, 178, 188), 90f))
            g.FillPath(dark, mouth);

        if (full)
        {
            Paper(g, Color.FromArgb(250, 250, 252), 44, 66, 60, 26, 100, 40, 108, 84, 52, 88);
            Paper(g, Color.FromArgb(255, 196, 46), 92, 66, 106, 22, 146, 34, 142, 86, 98, 86);
            Paper(g, Color.FromArgb(72, 152, 255), 134, 70, 152, 28, 196, 46, 190, 86, 140, 88);
            Paper(g, Color.FromArgb(255, 112, 96), 168, 74, 186, 40, 214, 62, 206, 88, 172, 90);
            Paper(g, Color.FromArgb(232, 234, 240), 74, 78, 92, 48, 128, 56, 136, 92, 80, 92);
        }

        // The front wall, frosted.
        using var body = Tub(26, 230, 46, 210, top, bottom, 34);
        using (var frost = new LinearGradientBrush(new RectangleF(0, top - 2, 256, bottom - top + 4), Color.White, Color.White, 90f))
        {
            frost.InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(172, 250, 251, 253), Color.FromArgb(218, 243, 245, 249), Color.FromArgb(240, 222, 226, 233)],
                Positions = [0, 0.45f, 1],
            };
            g.FillPath(frost, body);
        }
        var state = g.Save();
        g.SetClip(body, CombineMode.Intersect);
        if (full) // the paper's colours, blurred by the frost
            foreach (var (x, c) in new[] { (64f, Color.FromArgb(46, 255, 255, 255)), (116f, Color.FromArgb(44, 255, 190, 40)), (160f, Color.FromArgb(44, 60, 140, 255)), (194f, Color.FromArgb(40, 255, 100, 84)) })
            {
                using var spot = new GraphicsPath();
                spot.AddEllipse(x - 44, top - 34, 88, 120);
                using var glow = new PathGradientBrush(spot) { CenterColor = c, SurroundColors = [Color.FromArgb(0, c)] };
                g.FillPath(glow, spot);
            }
        // Light falls in from the left and gathers at the right edge.
        using (var left = new LinearGradientBrush(new RectangleF(20, 0, 60, 256), Color.FromArgb(150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f)) g.FillRectangle(left, 21, top, 58, 180);
        using (var right = new LinearGradientBrush(new RectangleF(190, 0, 46, 256), Color.FromArgb(0, 96, 104, 118), Color.FromArgb(78, 96, 104, 118), 0f)) g.FillRectangle(right, 191, top, 44, 180);
        using (var floor = new LinearGradientBrush(new RectangleF(0, 196, 256, 40), Color.FromArgb(0, 110, 118, 130), Color.FromArgb(80, 110, 118, 130), 90f)) g.FillRectangle(floor, 0, 197, 256, 38);
        g.Restore(state);
        // A dark hairline for light backgrounds, a light one for dark backgrounds.
        using (var dark = new Pen(Color.FromArgb(70, 120, 128, 142), 4.5f)) g.DrawPath(dark, body);
        using (var edge = new Pen(Color.FromArgb(150, 255, 255, 255), 2.2f)) g.DrawPath(edge, body);

        // Its lip.
        using (var lip = IconImage.Rounded(new RectangleF(23, 60, 210, 15), 7.5f))
        using (var shine = new LinearGradientBrush(new RectangleF(23, 59, 210, 17), Color.FromArgb(252, 255, 255, 255), Color.FromArgb(235, 214, 218, 226), 90f))
        {
            g.FillPath(shine, lip);
            using var under = new Pen(Color.FromArgb(80, 120, 128, 142), 1.6f);
            g.DrawPath(under, lip);
        }
    }

    /// <summary>Narrower at the bottom, with round corners there.</summary>
    private static GraphicsPath Tub(float l0, float r0, float l1, float r1, float top, float bottom, float radius)
    {
        var p = new GraphicsPath();
        float slope = (l1 - l0) / (bottom - top), y = bottom - radius;
        p.AddLine(l0, top, r0, top);
        p.AddLine(r0, top, r1 + slope * radius, y);
        p.AddBezier(r1 + slope * radius, y, r1 + 1, bottom - radius * 0.35f, r1 - radius * 0.35f, bottom, r1 - radius, bottom);
        p.AddLine(r1 - radius, bottom, l1 + radius, bottom);
        p.AddBezier(l1 + radius, bottom, l1 + radius * 0.35f, bottom, l1 - 1, bottom - radius * 0.35f, l1 - slope * radius, y);
        p.CloseFigure();
        return p;
    }

    /// <summary>A crumpled sheet: a shape with one face in shadow.</summary>
    private static void Paper(Graphics g, Color c, params float[] xy)
    {
        var points = new PointF[xy.Length / 2];
        for (int i = 0; i < points.Length; i++) points[i] = new PointF(xy[2 * i], xy[2 * i + 1]);
        using var fill = new SolidBrush(c);
        using var join = new Pen(c, 5) { LineJoin = LineJoin.Round };
        g.FillPolygon(fill, points);
        g.DrawPolygon(join, points);
        using var shade = new SolidBrush(Color.FromArgb(38, 0, 0, 0));
        var middle = new PointF(points.Average(p => p.X), points.Average(p => p.Y));
        g.FillPolygon(shade, [points[2], points[3], middle]);
    }

    /// <summary>Is there anything in the recycle bin?</summary>
    public static bool BinFull()
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBinW(null, ref info) == 0 && info.i64NumItems > 0;
    }

    // ---- Control center: two switches ----

    /// <param name="alert">Something needs a look, such as a low battery.</param>
    public static IconImage Switches(int size, bool alert) => IconImage.Build(size, false, g =>
    {
        // Over the whole tile, whose shape the dock cuts out.
        using (var back = new LinearGradientBrush(new RectangleF(-4, -4, 264, 264), Color.FromArgb(154, 155, 162), Color.FromArgb(92, 93, 99), 90f)) g.FillRectangle(back, -4, -4, 264, 264);
        // One switched on, so solid with its knob cut out; one off, so an outline with a solid knob.
        using var white = new SolidBrush(Color.White);
        using (var on = new GraphicsPath(FillMode.Alternate))
        {
            using var pill = IconImage.Rounded(new RectangleF(52, 58, 152, 64), 32);
            on.AddPath(pill, false);
            on.AddEllipse(148, 66, 48, 48);
            g.FillPath(white, on);
        }
        using (var line = new Pen(Color.White, 12))
        using (var off = IconImage.Rounded(new RectangleF(58, 140, 140, 52), 26))
            g.DrawPath(line, off);
        g.FillEllipse(white, 66, 148, 36, 36);
        if (!alert) return;
        using var dot = new SolidBrush(Red);
        g.FillEllipse(dot, 190, 20, 44, 44);
    });

    // ---- Date: weekday, day and, because there is no menu bar, the time ----

    public static IconImage Date(int size, string weekday, string day, string time) => IconImage.Build(size, false, g =>
    {
        Text(g, weekday, "Segoe UI Semibold", 50, Red, new RectangleF(0, 8, 256, 56));
        Text(g, day, "Segoe UI", 102, Ink, new RectangleF(0, 46, 256, 112));
        Text(g, time, "Segoe UI Semibold", time.Length > 4 ? 74 : 78, Ink, new RectangleF(0, 158, 256, 80));
    }, redrawSmall: true);

    public static void Text(Graphics g, string text, string family, float size, Color color, RectangleF r, FontStyle style = FontStyle.Regular)
    {
        using var font = new Font(family, size, style, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        g.DrawString(text, font, brush, r, format);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size, i64NumItems; }

    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string? root, ref SHQUERYRBINFO info);
}
