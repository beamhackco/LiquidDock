using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;

namespace LiquidDock;

/// <summary>
/// Test mode: renders the dock over an image without touching the screen, in several
/// states, one file each. --shot folder [--bg image] [--scale 1]
/// </summary>
internal static class TestShots
{
    public static int Run(string folder, string? bg, string? scaleArg, string? icon)
    {
        float scale = float.Parse(scaleArg ?? "1", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(folder);
        var (monitor, bounds, _, _) = Native.PrimaryMonitor();
        using Bitmap source = bg is not null ? new Bitmap(bg) : Wallpaper.Compose(bounds);
        using var backdrop = source.Clone(new Rectangle(Point.Empty, source.Size), PixelFormat.Format32bppRgb);

        var style = new GlassStyle { IconSize = float.Parse(icon ?? "48", CultureInfo.InvariantCulture) };
        int h = style.WindowHeight(scale);
        var size = new Size(backdrop.Width, h);
        var at = new Point(0, backdrop.Height - h);
        using var renderer = new DockRenderer(style, size, scale, monitor);
        renderer.SetWallpaper(backdrop);

        IReadOnlyList<DockEntry> entries = [];
        var tracker = new AppTracker(Settings.Load(), style, [scale]) { ShowSystem = true };
        using (var ready = new ManualResetEventSlim())
        {
            tracker.Changed += (_, list) => { entries = list; ready.Set(); };
            tracker.Start();
            ready.Wait(15000);
        }
        tracker.Dispose();

        var scene = new DockScene(style, size, scale);
        scene.SetEntries(entries);
        void Step(double seconds) { for (int i = 0; i < seconds * 144; i++) scene.Update(1 / 144f); }
        void Save(string name)
        {
            using var dock = renderer.RenderToBitmap(scene, at);
            using var full = new Bitmap(backdrop);
            using (var g = Graphics.FromImage(full)) g.DrawImageUnscaled(dock, at);
            full.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
        }

        Step(1);
        Save("rest");
        var target = scene.Items[Math.Min(3, scene.Items.Count - 1)];
        float cy = scene.Panel.Top + scene.Panel.Height / 2;
        scene.PointerMove(target.DrawX, cy);
        Step(0.07); Save("hover-70ms");
        Step(1); Save("hover");
        scene.PointerDown(target.DrawX, cy);
        Step(0.3); Save("press");
        scene.PointerMove(target.DrawX + 90 * scale, cy - 30 * scale);
        Step(0.15); Save("drag-150ms");
        Step(0.6); Save("drag");
        scene.PointerUp(target.DrawX, cy);
        scene.PointerLeave();
        Step(1);
        scene.Bounce(target.Entry.Key, 2);
        Step(0.31); Save("bounce");
        ControlCenterShots(folder, renderer, backdrop, scale);
        CalendarShots(folder, renderer, backdrop, scale);
        return 0;
    }

    /// <summary>The control center near the top right corner, like on a Mac.</summary>
    private static void ControlCenterShots(string folder, DockRenderer renderer, Bitmap backdrop, float scale)
    {
        var scene = new ControlCenterScene(scale);
        using var view = new ControlCenterView(renderer, scene, 0, scale);
        var size = ControlCenterView.WindowSize(scale);
        var at = new Point(backdrop.Width - size.Width, 0);
        void Step(double seconds) { for (int i = 0; i < seconds * 144; i++) scene.Update(1 / 144f); }
        void Save(string name)
        {
            using var picture = view.RenderToBitmap(at);
            using var full = new Bitmap(size.Width, size.Height);
            using (var g = Graphics.FromImage(full))
            {
                g.DrawImage(backdrop, new Rectangle(Point.Empty, size), new Rectangle(at, size), GraphicsUnit.Pixel);
                g.DrawImageUnscaled(picture, Point.Empty);
            }
            full.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
        }
        PointF Of(ControlId id)
        {
            var r = scene.Of(id).Rect;
            return new PointF((r.X + r.Width / 2 + ControlCenterScene.Margin) * scale, (r.Y + r.Height / 2 + ControlCenterScene.Margin) * scale);
        }

        // As in the reference: everything off, nothing playing.
        scene.SetState(new ControlState { Wifi = Power.Off, Bluetooth = Power.Off, Focus = Power.Off, Brightness = 1, Volume = 0.95f });
        scene.Show(new PointF(ControlCenterScene.Width - 60, ControlCenterScene.Height + 40));
        Step(0.09); Save("control-center-90ms");
        Step(1.2); Save("control-center");

        using var art = IconArt();
        scene.SetState(new ControlState
        {
            Wifi = Power.On, Network = "Home network with a long name", Bluetooth = Power.On, Focus = Power.On, Dark = true, Brightness = 0.4f, Volume = 0.3f,
            Media = new MediaState("A song title that is too long", "Some artist", true, true, true, IconImage.Build(256, false, g => g.DrawImage(art, 0, 0, 256, 256))),
        });
        Step(1); Save("control-center-on");
        scene.SetState(scene.State with { Wifi = Power.Missing, Network = null, Bluetooth = Power.Missing, Brightness = null, Volume = null, Media = null });
        Step(1); Save("control-center-missing");
        scene.SetState(scene.State with { Wifi = Power.Off, Bluetooth = Power.Off, Focus = Power.Off, Dark = false, Brightness = 0.6f, Volume = 0.5f, Muted = true });
        var p = Of(ControlId.Bluetooth);
        scene.PointerMove(p.X, p.Y); Step(0.5); Save("control-center-hover");
        scene.PointerDown(p.X, p.Y); Step(0.3); Save("control-center-press");
        scene.PointerCancel();
        scene.Key(0x09, false); scene.Key(0x09, false); scene.Key(0x09, false); Step(0.5); Save("control-center-keyboard");
        p = Of(ControlId.Edit);
        scene.PointerDown(p.X, p.Y); scene.PointerUp(p.X, p.Y); Step(0.6); Save("control-center-edit");
    }

    private static void CalendarShots(string folder, DockRenderer renderer, Bitmap backdrop, float scale)
    {
        // A Thursday, in the panel's own English and two other kinds of calendar.
        var now = new DateTime(2026, 11, 26, 9, 41, 0);
        foreach (string culture in new[] { "English", "th-TH", "ar-SA" })
        {
            var scene = new CalendarScene(scale, culture == "English" ? CalendarPanel.English() : CultureInfo.GetCultureInfo(culture), now);
            using var view = new CalendarView(renderer, scene, 0, scale);
            var size = CalendarView.WindowSize(scale);
            var at = new Point(backdrop.Width - size.Width, 0);
            void Step(double seconds) { for (int i = 0; i < seconds * 144; i++) scene.Update(1 / 144f); }
            void Save(string name)
            {
                using var picture = view.RenderToBitmap(at);
                using var full = new Bitmap(size.Width, size.Height);
                using (var g = Graphics.FromImage(full))
                {
                    g.DrawImage(backdrop, new Rectangle(Point.Empty, size), new Rectangle(at, size), GraphicsUnit.Pixel);
                    g.DrawImageUnscaled(picture, Point.Empty);
                }
                full.Save(Path.Combine(folder, $"calendar-{culture}{name}.png"), ImageFormat.Png);
            }
            PointF Of(ControlId id)
            {
                var r = scene.Of(id).Rect;
                return new PointF((r.X + r.Width / 2 + GlassScene.Margin) * scale, (r.Y + r.Height / 2 + GlassScene.Margin) * scale);
            }
            scene.Show(new PointF(CalendarScene.Width - 60, CalendarScene.Height + 40));
            Step(1.5); Save("");
            if (culture != "English") continue;
            var p = Of(ControlId.Day + 9);
            scene.PointerMove(p.X, p.Y); Step(0.5); Save("-hover");
            scene.PointerDown(p.X, p.Y); Step(0.05); scene.PointerUp(p.X, p.Y); Step(0.6); Save("-selected");
            p = Of(ControlId.MonthNext);
            scene.PointerMove(p.X, p.Y); Step(0.2); scene.PointerDown(p.X, p.Y); Step(0.05); scene.PointerUp(p.X, p.Y); Step(0.08); Save("-turning");
            Step(1); scene.PointerLeave(); Step(0.5); Save("-next");
            scene.Key(0x27, false); Step(0.5); Save("-keyboard");
        }
    }

    private static Bitmap IconArt()
    {
        var b = new Bitmap(256, 256);
        using var g = Graphics.FromImage(b);
        using var fill = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 256, 256), Color.Coral, Color.Indigo, 45f);
        g.FillRectangle(fill, 0, 0, 256, 256);
        return b;
    }
}
