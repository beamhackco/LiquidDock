using System.Drawing;

namespace LiquidDock;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(-4 /* per-monitor v2 */);
        try
        {
            string? Arg(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
            bool? live = args.Contains("--live") ? true : args.Contains("--wallpaper") ? false : null;
            if (Arg("--watchdog") is { } pid) return Watchdog.Run(int.Parse(pid));
            if (args.Contains("--restore")) return Restore();
            if (args.Contains("--shot")) return TestShots.Run(Arg("--shot")!, Arg("--bg"), Arg("--scale"), Arg("--icon"));

            using var single = new Mutex(true, Watchdog.DockMutex, out bool first);
            if (!first)
            {
                // Opening it again shows the settings of the one that is running.
                nint running = Native.FindWindowW(DockApp.ClassName, DockApp.ControllerTitle);
                if (running != 0 && !args.Contains("--startup")) Native.PostMessageW(running, DockApp.WM_SETTINGS, 0, 0);
                return 0;
            }

            var app = new DockApp(Settings.Load(), live, args.Contains("--keep-taskbar") ? false : null) { TestScreen = int.Parse(Arg("--screen") ?? "1") - 1 };
            if (Arg("--bench") is { } bench) Bench(app, bench, args.Contains("--load"));
            if (Arg("--framelog") is { } frames)
            {
                var log = new FrameLog(20000);
                app.Engine.Post(() => app.Engine.Log = log);
                Later(1000 * int.Parse(Arg("--seconds") ?? "20"), () => log.Save(frames, ""));
            }
            if (Arg("--dump") is { } dump) Later(2500, () => { using (var b = app.Engine.Snapshot()) b.Save(dump); app.Quit(); });
            if (args.Contains("--settings")) app.ShowSettings();
            DockApp.Run();
            return 0;
        }
        catch (Exception e)
        {
            Fail(e);
            return 1;
        }
    }

    /// <summary>Emergency exit: closes the dock and brings the Windows taskbar back.</summary>
    private static int Restore()
    {
        nint dock = Native.FindWindowW(DockApp.ClassName, DockApp.ControllerTitle);
        if (dock != 0) Native.PostMessageW(dock, Native.WM_CLOSE, 0, 0);
        Thread.Sleep(1200);
        Taskbar.RestoreAutoHide(Settings.Read());
        Taskbar.ShowAll();
        return 0;
    }

    /// <summary>
    /// Smoothness test: sweeps a fake pointer over the dock with bounces on top, and
    /// records every frame. With --load, also churns memory on other threads.
    /// </summary>
    private static void Bench(DockApp app, string output, bool load)
    {
        const double warmup = 3, run = 12;
        var engine = app.Engine;
        var log = new FrameLog(8192);
        double began = -1;
        Later((int)(warmup * 1000), () => engine.Post(() =>
        {
            engine.Log = log;
            engine.PointerScript = t =>
            {
                if (began < 0) began = t;
                double e = t - began;
                var p = engine.Scene.Panel;
                if (e % 4 > 3.2) return null; // leave now and then
                float x = (float)(p.Left + p.Width * (0.5 + 0.46 * Math.Sin(e * 2.6)));
                return new PointF(x, p.Top + p.Height / 2);
            };
        }));
        for (int i = 0; i < 5; i++)
        {
            int n = i;
            Later((int)((warmup + 1 + 2 * i) * 1000), () => engine.Post(() =>
                engine.Scene.Bounce(engine.Scene.Items[n % engine.Scene.Items.Count].Entry.Key, 2)));
        }
        if (load)
            for (int t = 0; t < Environment.ProcessorCount / 2; t++)
                new Thread(() => { var keep = new List<byte[]>(); while (true) { keep.Add(new byte[4096]); if (keep.Count > 5000) keep.Clear(); } }) { IsBackground = true }.Start();
        Later((int)((warmup + run) * 1000), () =>
        {
            engine.Post(() => engine.PointerScript = null);
            Thread.Sleep(200);
            log.Save(output, $"gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)} pause_ms={GC.GetTotalPauseDuration().TotalMilliseconds:f2}");
            app.Quit();
        });
    }

    private static void Later(int ms, Action action) => new Thread(() => { Thread.Sleep(ms); action(); }) { IsBackground = true }.Start();

    public static void LogError(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.AppendAllText(Path.Combine(Settings.Folder, "error.log"), $"{DateTime.Now:u} {e}\n\n");
        }
        catch (IOException) { }
    }

    public static void Fail(Exception e)
    {
        LogError(e);
        Taskbar.ShowAll();
        Environment.Exit(1);
    }
}
