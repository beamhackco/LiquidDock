using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime;
using System.Text;
using Windows.Graphics.DirectX.Direct3D11;

namespace LiquidDock;

/// <summary>
/// The render thread. It owns the scene and the GPU, and is paced by the screen.
/// Menus, shell calls and icon loading happen elsewhere and only post to it, so
/// nothing they do can delay a frame. Idle means asleep: no frames are drawn.
/// </summary>
internal sealed class DockEngine : IDisposable
{
    private GlassStyle _style;
    private readonly Size _size;
    private readonly float _scale;
    private readonly nint _monitor, _hwnd;
    private readonly IReadOnlyList<(nint Hwnd, Rectangle Screen)> _overlays;
    private readonly bool[] _overlayShown;
    private readonly Rectangle _bounds;
    private readonly Point _origin; // window position inside the monitor
    private readonly double _hz;
    private readonly bool _ownRefresh;

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _quit;

    private DockRenderer _renderer = null!;
    private IDirect3DDevice _winrt = null!;
    private readonly GenieStage _genies = new();
    private bool _genieChanged, _genieBehind;
    private int _layoutVersion = -1;
    private volatile Dictionary<nint, Rectangle> _icons = [];
    private volatile Dictionary<nint, (GenieState State, bool Ready)> _genieStates = [];
    private WindowBackdrop? _live;
    private volatile GlassView[] _panels = []; // replaced, never changed
    private readonly List<(Func<DockRenderer, GlassView> Make, nint Hwnd)> _toRehearse = [];
    private PlateView? _plate;
    private bool _wantLive, _dirty, _warm;
    private Bitmap? _wallpaper;
    private Rectangle _lastArea, _lastRest;
    private bool _hidden;

    public DockScene Scene { get; }

    /// <summary>Raised on the render thread when the mouse area changes: the area now (empty while hidden), and at rest.</summary>
    public event Action<Rectangle, Rectangle>? InputAreaChanged;
    /// <summary>Raised on the render thread when the dock has slid out of view, or starts to come back.</summary>
    public event Action<bool>? HiddenChanged;
    public event Action<Exception>? Failed;
    /// <summary>Raised on the render thread: an overlay window is needed, or no longer is.</summary>
    public event Action<nint, bool>? OverlayChanged;
    /// <summary>Raised on the render thread: a window's picture is in place, so show the window itself.</summary>
    public event Action<nint>? ReadyToRestore;
    /// <summary>Raised on the render thread: the panel of this window has faded out.</summary>
    public event Action<nint>? PanelHidden;
    /// <summary>Raised on the render thread: the plate behind a window has faded out.</summary>
    public event Action? PlateHidden;

    /// <summary>Test hook: replaces the real pointer. Gets seconds since start.</summary>
    public Func<double, PointF?>? PointerScript;
    /// <summary>Test hook: records every frame.</summary>
    public FrameLog? Log;

    public DockEngine(GlassStyle style, Size size, float scale, nint monitor, Rectangle bounds, Point origin, double hz, nint hwnd, IReadOnlyList<(nint Hwnd, Rectangle Screen)> overlays, bool ownRefresh)
    {
        _ownRefresh = ownRefresh;
        (_style, _size, _scale, _monitor, _bounds, _origin, _hz, _hwnd) = (style, size, scale, monitor, bounds, origin, hz, hwnd);
        (_overlays, _overlayShown) = (overlays, new bool[overlays.Count]);
        Scene = new DockScene(style, size, scale);
        _genies.FindIcon = h => !Blocked && Scene.IconOf(h) is { } icon
            ? (new PointF(icon.Centre.X + _bounds.X + _origin.X, icon.Centre.Y + _bounds.Y + _origin.Y), icon.Size) : null;
        _genies.ReadyToRestore += h => ReadyToRestore?.Invoke(h);
        _genies.Done += h => ThreadPool.QueueUserWorkItem(_ => Transitions.Set(h, false));
        _thread = new Thread(Run) { IsBackground = true, Name = "Dock render", Priority = ThreadPriority.Highest };
    }

    /// <summary>Nothing may flow into this dock now: full screen, or the Windows taskbar is showing.</summary>
    public volatile bool Blocked;
    /// <summary>Windows flow into their icons.</summary>
    public volatile bool GenieOn = true;
    /// <summary>Maximized windows have round bottom corners.</summary>
    public volatile bool RoundMaximized = true;
    /// <summary>And round top corners.</summary>
    public volatile bool RoundTop;

    public void Start() => _thread.Start();

    /// <summary>Changes size, magnification or glass while running.</summary>
    public void Configure(GlassStyle style) => Post(() =>
    {
        _style = style;
        Scene.Configure(style);
        _renderer.Style = style;
        _dirty = true;
    });

    /// <summary>Runs something on the render thread before the next frame.</summary>
    public void Post(Action action)
    {
        _commands.Enqueue(action);
        _wake.Set();
    }

    /// <summary>A window moved, opened, closed or changed order.</summary>
    public void WindowsChanged()
    {
        Volatile.Read(ref _live)?.WindowsChanged();
        foreach (var p in _panels) p.WindowsChanged();
    }

    /// <summary>Shows a glass panel in its own window.</summary>
    public void OpenPanel(Func<DockRenderer, GlassView> make, nint hwnd, Rectangle window, PointF anchor) => Post(() =>
    {
        _toRehearse.RemoveAll(p => p.Hwnd == hwnd);
        Panel(make, hwnd).Open(new Point(window.X - _bounds.X, window.Y - _bounds.Y), window, anchor,
            _wantLive ? new WindowBackdrop(_renderer.Device, _winrt, window, () => _wake.Set()) : null);
    });

    /// <summary>Shows the plate of glass behind a window, in a window that covers the screen.</summary>
    public void ShowPlate(PlateLook look, nint hwnd) => Post(() =>
    {
        if (_plate is null)
        {
            _plate = new PlateView(_renderer, hwnd, _bounds, _scale);
            _plate.Hidden += () => PlateHidden?.Invoke();
        }
        _plate.Show(look);
    });

    public void SetPlateTone(float tone) => Post(() => _plate?.SetTone(tone));
    public void HidePlate() => Post(() => { if (_plate is { } p) p.Hide(); else PlateHidden?.Invoke(); });

    /// <summary>Gets a panel ready while nothing else is going on.</summary>
    public void PreparePanel(Func<DockRenderer, GlassView> make, nint hwnd) => Post(() => _toRehearse.Add((make, hwnd)));

    private GlassView Panel(Func<DockRenderer, GlassView> make, nint hwnd)
    {
        if (Array.Find(_panels, p => p.Hwnd == hwnd) is { } there) return there;
        var panel = make(_renderer);
        panel.Hidden += () => PanelHidden?.Invoke(hwnd);
        _panels = [.. _panels, panel];
        return panel;
    }

    public void SetLive(bool on) => Post(() => { _wantLive = on; ApplyLive(); _renderer.InvalidateBackdrop(); _dirty = true; });

    /// <summary>Takes ownership of the bitmap.</summary>
    public void SetWallpaper(Bitmap bmp) => Post(() =>
    {
        _wallpaper?.Dispose();
        _wallpaper = bmp;
        _renderer.SetWallpaper(bmp);
        foreach (var p in _panels) p.InvalidateBackdrop();
        _dirty = true;
    });

    private void Run()
    {
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            uint task = 0;
            Native.AvSetMmThreadCharacteristicsW("Games", ref task);
            CreateRenderer();
            Loop();
        }
        catch (Exception e) { Failed?.Invoke(e); }
        finally
        {
            _live?.Dispose();
            foreach (var p in _panels) p.Dispose();
            _plate?.Dispose();
            _genies.Dispose();
            _winrt?.Dispose();
            _renderer?.Dispose();
        }
    }

    private void CreateRenderer()
    {
        _renderer = new DockRenderer(_style, _size, _scale, _monitor) { MonitorOrigin = _bounds.Location, OwnRefresh = _ownRefresh };
        _renderer.AttachTo(_hwnd);
        foreach (var (hwnd, screen) in _overlays) _renderer.AttachOverlay(hwnd, screen);
        _renderer.Genies = _genies.All;
        _winrt = WindowLayer.WrapDevice(_renderer.Device);
        if (_wallpaper is not null) _renderer.SetWallpaper(_wallpaper);
    }

    private void Loop()
    {
        var clock = new FrameClock(_hz);
        long start = Stopwatch.GetTimestamp();
        bool moving = false, slot = false;

        while (!_quit)
        {
            if (!moving && !_dirty && PointerScript is null)
            {
                if (_warm && _toRehearse.Count > 0 && _renderer.Wallpaper.View is not null)
                {
                    var (make, hwnd) = _toRehearse[0];
                    _toRehearse.RemoveAt(0);
                    Panel(make, hwnd).Rehearse((float)(1 / _hz));
                    continue;
                }
                _wake.WaitOne();
                clock.Restart();
                if (_quit) break;
            }

            long t0 = Stopwatch.GetTimestamp();
            if (!slot) { _renderer.WaitForFrame(); slot = true; }
            long t1 = Stopwatch.GetTimestamp();

            while (_commands.TryDequeue(out var command)) command();
            if (!_warm && Scene.Items.Count > 0) { Warm(); clock.Restart(); }

            if (PointerScript is { } script)
            {
                if (script(Stopwatch.GetElapsedTime(start).TotalSeconds) is { } sp) Scene.PointerMove(sp.X, sp.Y);
                else Scene.PointerLeave();
            }
            else if (Scene.Hovering && Native.GetCursorPos(out var pt))
                Scene.PointerMove(pt.X - _bounds.X - _origin.X, pt.Y - _bounds.Y - _origin.Y); // latest position, not the last message's

            if (_live is not null && _live.Update(LiveArea())) 
            {
                _renderer.Layers = _live.Layers;
                _renderer.InvalidateBackdrop();
                _dirty = true;
            }

            bool wasMoving = moving;
            float dt = clock.Tick();
            moving = Scene.Update(dt);
            ReportInputArea();
            moving |= UpdateGenies(dt);
            foreach (var p in _panels) { moving |= p.Update(dt); _dirty |= p.Dirty; } // they keep the dock's pace
            moving |= _plate?.Update(dt) ?? false;
            _dirty |= _plate is { Dirty: true };
            if ((!Scene.Visible && !moving) != _hidden) { _hidden = !_hidden; HiddenChanged?.Invoke(_hidden); }

            if (moving || wasMoving || _dirty)
            {
                _dirty = false;
                _genieChanged = false;
                if (!_renderer.Present(Scene, _origin) || !Array.TrueForAll(_panels, p => p.Present()) || _plate?.Present() == false) { Recover(); continue; }
                if (!_renderer.Settled) _dirty = true; // still handing over between surfaces
                slot = false;
                Log?.Add(t0, t1, Stopwatch.GetTimestamp(), _renderer);
            }
        }
    }

    private bool UpdateGenies(float dt)
    {
        if (Scene.LayoutVersion != _layoutVersion)
        {
            _layoutVersion = Scene.LayoutVersion;
            var icons = Scene.RestingIcons();
            foreach (nint h in icons.Keys.ToList())
            {
                var r = icons[h];
                r.Offset(_bounds.X + _origin.X, _bounds.Y + _origin.Y);
                icons[h] = r;
            }
            _icons = icons;
            _genies.Prune();
        }
        if (_genies.All.Count == 0 && !_genieChanged && Array.IndexOf(_overlayShown, true) < 0) return false;

        bool wasOn = _genies.OnScreen;
        bool moving = _genies.Update(dt, _renderer.Device, _winrt);
        if (moving || wasOn != _genies.OnScreen || _genieChanged)
        {
            _genieChanged = _dirty = true;
            bool behind = _renderer.GenieBehindDock(_origin);
            if (behind || _genieBehind) _renderer.InvalidateBackdrop(); // the glass shows them too
            _genieBehind = behind;
        }
        _genieStates = _genies.Snapshot();
        for (int i = 0; i < _overlays.Count; i++)
        {
            bool wanted = false;
            foreach (var g in _genies.All) wanted |= g.State != GenieState.Stored && g.Reach.IntersectsWith(_overlays[i].Screen);
            wanted |= _overlayShown[i] && !_renderer.Settled; // until its last picture is wiped
            if (wanted != _overlayShown[i]) OverlayChanged?.Invoke(_overlays[i].Hwnd, _overlayShown[i] = wanted);
        }
        return moving;
    }

    // ---- Windows flowing into their icons. Safe to call from any thread. ----

    /// <summary>Where a window's icon rests on screen.</summary>
    public Rectangle? IconOf(nint hwnd) => _icons.TryGetValue(hwnd, out var r) ? r : null;
    public GenieState? GenieOf(nint hwnd) => _genieStates.TryGetValue(hwnd, out var s) ? s.State : null;
    /// <summary>A window is on its way into or out of its icon.</summary>
    public bool Flowing
    {
        get
        {
            foreach (var s in _genieStates.Values) if (s.State is not (GenieState.Armed or GenieState.Stored)) return true;
            return false;
        }
    }
    public bool GenieReady(nint hwnd) => _genieStates.TryGetValue(hwnd, out var s) && s.Ready;

    /// <summary>Gets a window's picture ready. Windows' own animation is off from here on.</summary>
    public bool ArmGenie(nint h)
    {
        if (!GenieOn || Blocked || !_icons.ContainsKey(h) || Native.IsIconic(h)) return false;
        if (Native.GetWindowDisplayAffinity(h, out uint affinity) && affinity != 0) return false; // may not be pictured
        if (Native.DwmGetWindowAttribute(h, 9 /* EXTENDED_FRAME_BOUNDS */, out Native.RECT f, 16) != 0) return false;
        var rect = f.ToRectangle();
        if (rect.Width < 120 || rect.Height < 80) return false;
        if (!Transitions.Set(h, true)) return false; // for example an app running as administrator
        var layer = WindowLayer.TryCreate(h, _winrt, () => _wake.Set());
        if (layer is null) { Transitions.Set(h, false); return false; }
        layer.Rect = rect;
        float radius = RoundMaximized && Native.IsZoomed(h) ? RoundedCorners.Radius * _scale : 0;
        bool top = RoundTop;
        PostGenie(() => _genies.Arm(h, rect, layer, radius, top));
        return true;
    }

    public void DisarmGenie(nint h) => PostGenie(() =>
    {
        if (_genies.Disarm(h)) ThreadPool.QueueUserWorkItem(_ => Transitions.Set(h, false));
    });

    public void HoldGenie(nint h) => PostGenie(() => _genies.Hold(h));
    public void StartGenie(nint h) => PostGenie(() => _genies.Start(h, _renderer.Device, _renderer.Context));
    public void ToggleGenie(nint h) => PostGenie(() => _genies.Toggle(h));
    public void WindowRestored(nint h) => PostGenie(() => _genies.WindowRestored(h));

    private void PostGenie(Action a) => Post(() => { a(); _genieChanged = true; });

    /// <summary>Plays the animations once off screen, so the first real one isn't slowed by compiling code.</summary>
    private void Warm()
    {
        _warm = true;
        float dt = (float)(1 / _hz);
        Scene.Update(dt);
        for (int i = 0; i < 72; i++)
        {
            float x = Scene.Panel.Left + Scene.Panel.Width * i / 72;
            Scene.PointerMove(x, Scene.Panel.Top + Scene.Panel.Height / 2);
            if (i == 10) Scene.Bounce(Scene.Items[0].Entry.Key, 1);
            Scene.Update(dt);
            _renderer.DrawHidden(Scene, _origin);
        }
        Scene.PointerLeave();
        for (int i = 0; i < 600 && Scene.Update(dt); i++) { }

        var c = new PointF(_bounds.X + _bounds.Width / 2f, _bounds.Bottom - 40);
        _genies.Rehearse(_renderer.Device, _renderer.Context, _winrt, new RectangleF(_bounds.X + 200, _bounds.Y + 100, 800, 500), c, () =>
        {
            _renderer.InvalidateBackdrop();
            _ = _renderer.GenieBehindDock(_origin);
            _renderer.DrawHidden(Scene, _origin);
            _renderer.DrawHiddenCombined(Scene, _origin);
        });
        _genieChanged = _dirty = true;
    }

    /// <summary>Screen area whose content can show through the glass.</summary>
    private Rectangle LiveArea()
    {
        // Just the panel and the few pixels its blur reaches. Maximized windows end above
        // that, so they needn't be captured at all.
        int reach = (int)MathF.Ceiling(4 * _scale);
        var r = Rectangle.Round(Scene.HoverArea);
        int top = (int)(Scene.RestArea.Top) - reach;
        return Rectangle.FromLTRB(_bounds.X + _origin.X + r.Left - reach, _bounds.Y + _origin.Y + top, _bounds.X + _origin.X + r.Right + reach, _bounds.Y + _origin.Y + _size.Height);
    }

    private void ReportInputArea()
    {
        var f = Scene.Hovering ? Scene.HoverArea : Scene.RestArea;
        var r = Scene.Visible && Scene.Items.Count > 0 ? Rectangle.Round(f) : Rectangle.Empty;
        var rest = Rectangle.Round(Scene.RestArea);
        if (r == _lastArea && rest == _lastRest) return;
        (_lastArea, _lastRest) = (r, rest);
        InputAreaChanged?.Invoke(r, rest);
        _live?.SetStrip(LiveArea());
    }

    private void ApplyLive()
    {
        _renderer.Layers = [];
        _live?.Dispose();
        _live = null;
        if (_wantLive) _live = new WindowBackdrop(_renderer.Device, _winrt, LiveArea(), () => _wake.Set());
    }

    /// <summary>Starts over after the GPU was reset, for example by a driver update.</summary>
    private void Recover()
    {
        _live?.Dispose();
        _live = null;
        var panels = _panels;
        _panels = [];
        foreach (var p in panels) { p.Dispose(); PanelHidden?.Invoke(p.Hwnd); }
        _plate?.Dispose();
        _plate = null;
        PlateHidden?.Invoke();
        _genies.Dispose();
        _winrt.Dispose();
        _renderer.Dispose();
        Thread.Sleep(300);
        CreateRenderer();
        ApplyLive();
        _dirty = true;
    }

    /// <summary>Icons or labels changed. Render thread only.</summary>
    public void ContentChanged()
    {
        _renderer.TrimImages(Scene);
        _dirty = true;
    }

    public Bitmap Snapshot()
    {
        Bitmap? result = null;
        using var done = new ManualResetEventSlim();
        Post(() => { result = _renderer.RenderToBitmap(Scene, _origin); done.Set(); });
        done.Wait(5000);
        return result ?? throw new TimeoutException();
    }

    public void Dispose()
    {
        _quit = true;
        _wake.Set();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(3000);
        _wallpaper?.Dispose();
    }
}

/// <summary>Frame times for the smoothness test.</summary>
internal sealed class FrameLog(int capacity)
{
    private readonly long[] _wait = new long[capacity], _ready = new long[capacity], _done = new long[capacity];
    private readonly uint[] _count = new uint[capacity], _statPresent = new uint[capacity], _statRefresh = new uint[capacity];
    private int _n;

    public void Add(long wait, long ready, long done, DockRenderer renderer)
    {
        if (_n >= capacity) return;
        (_wait[_n], _ready[_n], _done[_n]) = (wait, ready, done);
        _count[_n] = renderer.LastPresentCount;
        if (renderer.TryGetStatistics(out var s)) (_statPresent[_n], _statRefresh[_n]) = (s.PresentCount, s.PresentRefreshCount);
        _n++;
    }

    public void Save(string path, string header)
    {
        var sb = new StringBuilder("# ").AppendLine(header).AppendLine("wait_ms,ready_ms,done_ms,present,stat_present,stat_refresh");
        double k = 1000.0 / Stopwatch.Frequency;
        for (int i = 0; i < _n; i++)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{(_wait[i] - _wait[0]) * k:f4},{(_ready[i] - _wait[0]) * k:f4},{(_done[i] - _wait[0]) * k:f4},{_count[i]},{_statPresent[i]},{_statRefresh[i]}"));
        File.WriteAllText(path, sb.ToString());
    }
}
