using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// Knows which apps are pinned and running. Runs on its own thread, because shell
/// and icon calls can be slow.
/// </summary>
internal sealed class AppTracker : IDisposable
{
    private sealed record PinInfo(string Key, Pin Pin, string? Target, string? AppId);
    private sealed record WindowInfo(uint Pid, string? AppId, string? Exe);

    private const string StartKey = ":start", BinKey = ":bin", TaskbarKey = ":taskbar", StatusKey = ":status", ClockKey = ":clock";
    private const string ExplorerAppId = "Microsoft.Windows.Explorer";

    /// <summary>Pictures for one display scale, so they are sharp on every screen.</summary>
    private sealed class LookSet(float scale, int iconSize)
    {
        public readonly float Scale = scale;
        public readonly int IconSize = iconSize;
        public readonly Dictionary<string, (string Name, IconImage Icon, LabelImage Label)> Looks = [];
        public IconImage? ClockIcon, StatusIcon, FullBin;
        public LabelImage? ClockLabel, StatusLabel;
        public List<DockEntry> Last = [];
    }

    private readonly Settings _settings;
    private readonly List<LookSet> _sets;
    private SystemStatus? _status;
    private bool _binFull;
    private long _binLooked = -10_000;
    private List<string> _running = [];

    /// <summary>Order of the running apps that aren't pinned. Set it to carry on from another tracker.</summary>
    public List<string> Running { get => _running; init => _running = value; }

    /// <summary>Show the clock, status and taskbar tiles.</summary>
    public bool ShowSystem { get; init; }
    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly AutoResetEvent _kick = new(false);
    private readonly Thread _thread;
    private volatile bool _quit;

    private List<PinInfo> _pins = [];
    private readonly Dictionary<nint, WindowInfo> _windows = [];
    private readonly Dictionary<string, string> _launch = [];

    /// <summary>Raised on the tracker thread, once per display scale.</summary>
    public event Action<float, IReadOnlyList<DockEntry>>? Changed;

    public AppTracker(Settings settings, GlassStyle style, IEnumerable<float> scales)
    {
        _settings = settings;
        _sets = scales.Select(s => new LookSet(s, IconImage.SizeFor(style, s))).ToList();
        _thread = new Thread(Run) { IsBackground = true, Name = "App tracker" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start() => _thread.Start();

    /// <summary>Something about the open windows changed.</summary>
    public void Refresh() => _kick.Set();

    public void Pin(string key) => Post(() =>
    {
        if (_pins.Any(p => p.Key == key) || !_launch.TryGetValue(key, out var path)) return;
        _settings.Pins.Add(new Pin(path, _sets[0].Looks.TryGetValue(key, out var l) ? l.Name : System.IO.Path.GetFileNameWithoutExtension(path)));
        PinsChanged();
    });

    public void Unpin(string key) => Post(() =>
    {
        if (_pins.Find(p => p.Key == key) is not { } info) return;
        _settings.Pins.Remove(info.Pin);
        PinsChanged();
    });

    public void Reorder(IReadOnlyList<string> keys) => Post(() =>
    {
        var order = new List<Pin>();
        foreach (var key in keys)
        {
            if (_pins.Find(p => p.Key == key) is { } info) order.Add(info.Pin);
            else if (_launch.TryGetValue(key, out var path)) order.Add(new Pin(path, _sets[0].Looks[key].Name)); // a running app dropped among the pins
        }
        if (order.SequenceEqual(_settings.Pins)) return;
        _settings.Pins.Clear();
        _settings.Pins.AddRange(order);
        PinsChanged();
    });

    /// <summary>How to start the app behind a key.</summary>
    public string? LaunchPath(string key) { lock (_launch) return _launch.GetValueOrDefault(key); }

    private void Post(Action a) { _commands.Enqueue(a); _kick.Set(); }

    private void Run()
    {
        try
        {
            LoadPins();
            bool woken = true;
            long lastScan = 0;
            while (!_quit)
            {
                while (_commands.TryDequeue(out var c)) c();
                bool statusChanged = ShowSystem && UpdateStatus();
                // Window events wake this up; the 4 s timeout only catches what they miss.
                if (woken || statusChanged || Environment.TickCount64 - lastScan > 4000)
                {
                    Scan();
                    lastScan = Environment.TickCount64;
                }
                int toNextMinute = 60_000 - (int)(DateTime.Now.TimeOfDay.TotalMilliseconds % 60_000) + 15;
                woken = _kick.WaitOne(ShowSystem ? Math.Min(1000, toNextMinute) : 4000);
                if (woken && !_quit) Thread.Sleep(40);
            }
        }
        catch (Exception e) { Program.Fail(e); }
    }

    /// <summary>Redraws only the tiles whose content changed.</summary>
    private bool UpdateStatus()
    {
        var s = SystemStatus.Read();
        if (s == _status) return false;
        var old = _status;
        _status = s;
        foreach (var set in _sets)
        {
            if (old is null || old.Time != s.Time || old.Date != s.Date) set.ClockIcon = s.ClockTile(set.IconSize);
            if (old is null || old.LongDate != s.LongDate) set.ClockLabel = LabelImage.Create(s.LongDate, set.Scale);
            if (old is null || old with { Time = s.Time, Date = s.Date, LongDate = s.LongDate } != s)
            {
                set.StatusIcon = s.StatusTile(set.IconSize);
                set.StatusLabel = LabelImage.Create(s.Describe(), set.Scale);
            }
        }
        return true;
    }

    private void PinsChanged()
    {
        _settings.Save();
        LoadPins();
    }

    private void LoadPins()
    {
        var list = new List<PinInfo>();
        foreach (var pin in _settings.Pins)
        {
            string? target = null, appId = null;
            if (pin.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) (target, appId) = Shell.ReadShortcut(pin.Path);
            else if (pin.Path.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase)) appId = pin.Path[17..];
            else target = pin.Path;
            if (target is null && appId is null && pin.Name == "File Explorer") appId = ExplorerAppId;

            string key = (appId ?? target ?? pin.Path).ToLowerInvariant();
            if (list.Any(p => p.Key == key)) continue;
            list.Add(new PinInfo(key, pin, target, appId));
            lock (_launch) _launch[key] = pin.Path;
        }
        _pins = list;
    }

    // ---- Windows ----

    private void Scan()
    {
        var groups = new Dictionary<string, List<nint>>();
        var order = new List<string>();
        var seen = new HashSet<nint>();

        EnumWindows((h, _) =>
        {
            if (!IsAppWindow(h)) return true;
            seen.Add(h);
            if (!_windows.TryGetValue(h, out var info))
            {
                GetWindowThreadProcessId(h, out uint pid);
                string? exe = Shell.ExeOfProcess(pid);
                string? appId = Shell.AppIdOfWindow(h) ?? Shell.AppIdOfProcess(pid);
                if (ClassName(h) == "CabinetWClass") appId = ExplorerAppId;
                info = new WindowInfo(pid, appId, exe);
                _windows[h] = info;
            }
            string? key = KeyFor(info);
            if (key is null) return true;
            if (!groups.TryGetValue(key, out var list)) { groups[key] = list = []; order.Add(key); }
            list.Add(h); // front to back
            return true;
        }, 0);
        foreach (var dead in _windows.Keys.Where(k => !seen.Contains(k)).ToList()) _windows.Remove(dead);

        // Running apps keep the order they first appeared in, not the window stacking order.
        var pinned = _pins.Select(p => p.Key).ToHashSet();
        var running = _running.Where(k => !pinned.Contains(k) && groups.ContainsKey(k)).ToList();
        running.AddRange(order.AsEnumerable().Reverse().Where(k => !pinned.Contains(k) && !running.Contains(k)));
        _running = running;

        if (Environment.TickCount64 - _binLooked > 3000)
        {
            _binFull = SystemIcons.BinFull();
            _binLooked = Environment.TickCount64;
        }
        foreach (var set in _sets)
        {
            var entries = BuildEntries(set, groups);
            if (Same(entries, set.Last)) continue;
            set.Last = entries;
            Changed?.Invoke(set.Scale, entries);
        }
    }

    private List<DockEntry> BuildEntries(LookSet set, Dictionary<string, List<nint>> groups)
    {
        var entries = new List<DockEntry>();
        var (n, i, l) = Look(set, StartKey, () => "Start", () => StartIcon(set.IconSize));
        entries.Add(new DockEntry(StartKey, n, EntryKind.Start, true, [], i, l));

        foreach (var p in _pins)
        {
            (n, i, l) = Look(set, p.Key, () => p.Pin.Name, () => LoadIcon(p.Pin.Path, p.Target, set.IconSize));
            entries.Add(new DockEntry(p.Key, n, EntryKind.App, true, groups.GetValueOrDefault(p.Key) ?? [], i, l));
        }
        foreach (var key in _running)
        {
            var info = _windows[groups[key][0]];
            (n, i, l) = Look(set, key, () => NameFor(info), () => LoadIcon(PathFor(info), info.Exe, set.IconSize));
            lock (_launch) if (!_launch.ContainsKey(key)) _launch[key] = PathFor(info) ?? "";
            entries.Add(new DockEntry(key, n, EntryKind.App, false, groups[key], i, l));
        }

        if (ShowSystem && _status is not null)
        {
            (n, i, l) = Look(set, TaskbarKey, () => "Show Windows taskbar", () => SystemStatus.TaskbarTile(set.IconSize));
            entries.Add(new DockEntry(TaskbarKey, n, EntryKind.Taskbar, true, [], i, l));
            entries.Add(new DockEntry(StatusKey, "Control Center", EntryKind.Status, true, [], set.StatusIcon!, set.StatusLabel!));
            entries.Add(new DockEntry(ClockKey, "Clock", EntryKind.Clock, true, [], set.ClockIcon!, set.ClockLabel!));
        }
        (n, i, l) = Look(set, BinKey, () => Shell.DisplayName("shell:RecycleBinFolder") ?? "Recycle Bin", () => SystemIcons.Bin(set.IconSize, false));
        if (_binFull) i = set.FullBin ??= SystemIcons.Bin(set.IconSize, true);
        entries.Add(new DockEntry(BinKey, n, EntryKind.RecycleBin, true, [], i, l));
        return entries;
    }

    private static bool Same(List<DockEntry> a, List<DockEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Key != b[i].Key || a[i].Pinned != b[i].Pinned || a[i].Name != b[i].Name || a[i].Icon != b[i].Icon || a[i].Label != b[i].Label || !a[i].Windows.SequenceEqual(b[i].Windows)) return false;
        return true;
    }

    /// <summary>Would this window have a button on the taskbar?</summary>
    public static bool IsAppWindow(nint h)
    {
        if (!IsWindowVisible(h) || GetWindowTextLengthW(h) == 0) return false;
        uint ex = (uint)GetWindowLongPtrW(h, GWL_EXSTYLE);
        bool app = (ex & WS_EX_APPWINDOW) != 0;
        if (!app && (GetWindow(h, GW_OWNER) != 0 || (ex & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0)) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false; // other desktop, or suspended
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == OwnPid) return false;
        return ClassName(h) is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow");
    }

    private string? KeyFor(WindowInfo w)
    {
        foreach (var p in _pins)
            if (p.AppId is not null && w.AppId is not null &&
                (p.AppId.Equals(w.AppId, StringComparison.OrdinalIgnoreCase) || w.AppId.StartsWith(p.AppId + ".", StringComparison.OrdinalIgnoreCase)))
                return p.Key;
        foreach (var p in _pins)
        {
            if (p.Target is null || w.Exe is null) continue;
            if (p.Target.Equals(w.Exe, StringComparison.OrdinalIgnoreCase) && (w.AppId is null || p.AppId is null)) return p.Key;
            // Some installers pin a launcher that starts the app from a versioned subfolder.
            if (System.IO.Path.GetFileName(p.Target).Equals("Update.exe", StringComparison.OrdinalIgnoreCase) &&
                w.Exe.StartsWith(System.IO.Path.GetDirectoryName(p.Target) + "\\", StringComparison.OrdinalIgnoreCase)) return p.Key;
        }
        return (w.AppId ?? w.Exe)?.ToLowerInvariant();
    }

    private static string? PathFor(WindowInfo w)
    {
        if (w.AppId is not null && Shell.DisplayName(@"shell:AppsFolder\" + w.AppId) is not null) return @"shell:AppsFolder\" + w.AppId;
        return w.Exe;
    }

    private static string NameFor(WindowInfo w)
    {
        if (w.AppId is not null && Shell.DisplayName(@"shell:AppsFolder\" + w.AppId) is { Length: > 0 } name) return name;
        if (w.Exe is null) return "App";
        try
        {
            if (FileVersionInfo.GetVersionInfo(w.Exe).FileDescription?.Trim() is { Length: > 0 } d) return d;
        }
        catch (IOException) { }
        return System.IO.Path.GetFileNameWithoutExtension(w.Exe);
    }

    // ---- Icons ----

    private static (string Name, IconImage Icon, LabelImage Label) Look(LookSet set, string key, Func<string> name, Func<IconImage> icon)
    {
        if (set.Looks.TryGetValue(key, out var look)) return look;
        string n = name();
        return set.Looks[key] = (n, icon(), LabelImage.Create(n, set.Scale));
    }

    private static IconImage LoadIcon(string? path, string? fallback, int iconSize)
    {
        foreach (var p in new[] { path, fallback })
        {
            if (string.IsNullOrEmpty(p)) continue;
            try { using var bmp = Shell.Icon(p); if (bmp is not null) return IconImage.FromBitmap(bmp, iconSize); }
            catch (Exception e) when (e is COMException or ArgumentException or ExternalException) { Program.LogError(e); }
        }
        return IconImage.Build(iconSize, false, g =>
        {
            using var brush = new SolidBrush(Color.FromArgb(150, 160, 175));
            using var path2 = IconImage.Rounded(new RectangleF(64, 64, 128, 128), 28);
            g.FillPath(brush, path2);
        });
    }

    /// <summary>Four rounded tiles.</summary>
    private static IconImage StartIcon(int iconSize) => IconImage.Build(iconSize, false, g =>
    {
        const float size = 72, gap = 14, start = (256 - 2 * size - gap) / 2;
        for (int i = 0; i < 4; i++)
        {
            var r = new RectangleF(start + (i % 2) * (size + gap), start + (i / 2) * (size + gap), size, size);
            using var fill = new LinearGradientBrush(new RectangleF(start, start, 2 * size + gap, 2 * size + gap), Color.FromArgb(92, 200, 255), Color.FromArgb(40, 98, 240), 60f);
            using var path = IconImage.Rounded(r, 18);
            g.FillPath(fill, path);
        }
    });

    private static string ClassName(nint h)
    {
        var sb = new StringBuilder(128);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose()
    {
        _quit = true;
        _kick.Set();
    }
}
