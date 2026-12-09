using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// The dock on one screen: its windows, its render thread and its reserved space. One
/// window shows the dock and ignores the mouse; it never moves, so animations are pure
/// drawing. A second, invisible one covers just the dock and takes the mouse, so
/// everything around stays clickable.
/// </summary>
internal sealed class DockScreen : IDisposable
{
    public const uint WM_APPBAR = WM_APP + 2;

    private readonly DockApp _app;
    private GlassStyle _style;
    private readonly List<(nint Hwnd, Rectangle Screen)> _overlays = [];
    private readonly ReservedSpace _space;
    private bool _tracking, _buttonDown, _disposed;
    private bool _autoHide, _revealed;
    private Rectangle _rest;
    private long _awaySince;
    private PointF _clicked;

    private const int RevealTimer = 1, HideTimer = 2;
    private const int RevealDelay = 130, HideDelay = 450;

    public ScreenInfo Info { get; }
    public nint View { get; }
    public nint Input { get; }
    public DockEngine Engine { get; }
    public ControlCenter Controls { get; }
    public CalendarPanel Calendar { get; }
    /// <summary>Where the dock's drawing window is.</summary>
    public Rectangle Window { get; }
    public bool Visible { get; private set; } = true;
    public bool FullScreen { get; set; }
    /// <summary>Hidden for good: full screen, or the Windows taskbar is showing.</summary>
    public bool Blocked { get; private set; }
    public bool AutoHide => _autoHide;
    /// <summary>Space between maximized windows and the dock, in DIPs.</summary>
    public float Gap { get; set; }
    /// <summary>Its menu is open, so it must stay.</summary>
    public bool MenuOpen { get; set; }

    /// <param name="index">0 for the main screen.</param>
    /// <param name="bottom">Lower edge: the bottom of the screen, or the top of the taskbar.</param>
    /// <param name="overlayScreens">Screens whose windows flow into this dock.</param>
    public DockScreen(DockApp app, GlassStyle style, ScreenInfo info, int index, int bottom, IEnumerable<Rectangle> overlayScreens, bool ownRefresh)
    {
        (_app, _style, Info) = (app, style, info);
        int height = style.WindowHeight(info.Scale);
        Window = new Rectangle(info.Bounds.X, bottom - height, info.Bounds.Width, height);

        string suffix = index == 0 ? "" : $" {index + 1}";
        const uint common = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP;
        View = Create(common | WS_EX_LAYERED | WS_EX_TRANSPARENT, "Liquid Dock" + suffix, Window, 0);
        Input = Create(common, DockApp.InputTitle + suffix, new Rectangle(Window.X, Window.Y, 1, 1), View);
        foreach (var screen in overlayScreens)
            _overlays.Add((Create(common | WS_EX_LAYERED | WS_EX_TRANSPARENT, "Liquid Dock Overlay", screen, 0), screen));
        _space = new ReservedSpace(View, WM_APPBAR, ScreenEdge.Bottom);

        var origin = new Point(Window.X - info.Bounds.X, Window.Y - info.Bounds.Y);
        Engine = new DockEngine(style, Window.Size, info.Scale, info.Handle, info.Bounds, origin, RefreshRate(info.Handle), View, _overlays, ownRefresh);
        Engine.Failed += e => Program.Fail(e);
        Engine.OverlayChanged += (h, on) => OnUi(() => ShowOverlay(h, on));
        Engine.ReadyToRestore += h => OnUi(() => _app.ShowRealWindow(h));
        Engine.InputAreaChanged += (area, rest) => OnUi(() =>
        {
            _rest = rest;
            PlaceInput(area);
        });
        Engine.HiddenChanged += hidden => OnUi(() => { if (hidden && !Visible) ShowWindow(View, 0); });
        var scene = Engine.Scene;
        scene.Clicked += e =>
        {
            var at = new PointF(Window.X + scene.RestX(e.Key), Window.Y + scene.RestArea.Top);
            OnUi(() => { _clicked = at; _app.Click(this, e); });
        };
        scene.MiddleClicked += e => OnUi(() => _app.OpenNew(this, e));
        scene.MenuRequested += e => OnUi(() => _app.ShowMenu(this, e));
        scene.Reordered += keys => _app.Reorder(keys);

        Controls = new ControlCenter(info, Engine, app.Settings, OnUi, app.Change);
        Calendar = new CalendarPanel(info, Engine, OnUi);
        Controls.OpenChanged += _ => PanelsChanged();
        Calendar.OpenChanged += _ => PanelsChanged();
    }

    private void PanelsChanged()
    {
        bool open = Controls.IsOpen || Calendar.IsOpen;
        MenuOpen = open;
        Engine.Post(() => Engine.Scene.LabelsOff = open);
    }

    /// <summary>Opens or closes the control center above the icon that was clicked.</summary>
    public void ToggleControls()
    {
        Calendar.Close(false);
        Controls.Toggle(_clicked.X, _clicked.Y);
    }

    /// <summary>The same for the date panel.</summary>
    public void ToggleCalendar()
    {
        Controls.Close(false);
        Calendar.Toggle(_clicked.X, _clicked.Y);
    }

    /// <summary>Something else is being used.</summary>
    public void ClosePanels()
    {
        Controls.Close(false);
        Calendar.Close(false);
    }

    private static nint Create(uint exStyle, string title, Rectangle r, nint owner)
    {
        nint h = CreateWindowExW(exStyle, DockApp.ClassName, title, WS_POPUP, r.X, r.Y, r.Width, r.Height, owner, 0, GetModuleHandleW(null), 0);
        return h != 0 ? h : throw new Win32Exception();
    }

    private void OnUi(Action a) => _app.RunOnUi(() => { if (!_disposed) a(); });

    public void Start(bool live, bool genie)
    {
        Engine.GenieOn = genie;
        Engine.Start();
        LoadWallpaper();
        if (live) Engine.SetLive(true);
        ShowWindow(View, 8 /* SW_SHOWNA */);
    }

    public void LoadWallpaper() => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            if (_disposed) return;
            var picture = Wallpaper.Compose(Info.Bounds);
            _app.WallpaperLoaded(Info, picture);
            Engine.SetWallpaper(picture); // takes it over
        }
        catch (Exception e) { Program.LogError(e); }
    });

    public void SetEntries(IReadOnlyList<DockEntry> list) => Engine.Post(() =>
    {
        Engine.Scene.SetEntries(list);
        Engine.ContentChanged();
    });

    public void Bounce(string key, int hops) => Engine.Post(() => Engine.Scene.Bounce(key, hops));

    public bool Owns(nint hwnd) => hwnd == View || hwnd == Input || hwnd == Controls.Hwnd || hwnd == Calendar.Hwnd || _overlays.Exists(o => o.Hwnd == hwnd);

    // ---- Space and visibility ----

    /// <summary>Keeps maximized windows above the dock, unless it hides by itself.</summary>
    public void Reserve()
    {
        int gap = (int)MathF.Round(Gap * Info.Scale);
        if (!_autoHide) _space.Apply(Info.Bounds, _style.ReservedHeight(Info.Scale, Gap));
        else if (gap > 0) _space.Add(Info.Bounds, gap);
        else _space.Release();
    }

    public void Release() => _space.Release();

    /// <summary>Explorer restarted and lost its records.</summary>
    public void ReserveAgain()
    {
        _space.Forget();
        Reserve();
    }

    public void Configure(GlassStyle style)
    {
        _style = style;
        Engine.Configure(style);
    }

    public void SetAutoHide(bool on)
    {
        _autoHide = on;
        _revealed = false;
        KillTimer(Input, HideTimer);
        Update();
    }

    public void SetBlocked(bool blocked)
    {
        if (blocked == Blocked) return;
        Blocked = blocked;
        Engine.Blocked = blocked;
        _revealed = false;
        if (blocked) ClosePanels();
        Update();
    }

    private void Update()
    {
        bool visible = !Blocked && (!_autoHide || _revealed);
        if (visible != Visible)
        {
            Visible = visible;
            if (visible) SetWindowPos(View, -1 /* TOPMOST */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Engine.Post(() => Engine.Scene.SetVisible(visible));
        }
        if (!visible) PlaceInput(Rectangle.Empty);
    }

    /// <summary>The pointer rests on the bottom edge of the screen.</summary>
    private void Reveal()
    {
        KillTimer(Input, RevealTimer);
        GetCursorPos(out var pt);
        if (!_autoHide || Blocked || _revealed || !EdgeStrip().Contains(pt.X, pt.Y)) return;
        _revealed = true;
        _awaySince = 0;
        Update();
        SetTimer(Input, HideTimer, 90, 0);
    }

    /// <summary>Slides away once the pointer has been elsewhere for a moment.</summary>
    private void CheckHide()
    {
        if (!_autoHide || !_revealed) { KillTimer(Input, HideTimer); return; }
        GetCursorPos(out var pt);
        bool busy = _buttonDown || MenuOpen || EdgeStrip().Contains(pt.X, pt.Y) || (GetWindowRect(Input, out var r) && r.ToRectangle().Contains(pt.X, pt.Y));
        long now = Environment.TickCount64;
        if (busy) _awaySince = 0;
        else if (_awaySince == 0) _awaySince = now;
        else if (now - _awaySince > HideDelay)
        {
            KillTimer(Input, HideTimer);
            _revealed = false;
            Update();
        }
    }

    /// <summary>The thin strip at the bottom edge that brings a hidden dock back.</summary>
    private Rectangle EdgeStrip() => new(Window.X + _rest.X, Window.Bottom - 2, _rest.Width, 2);

    private void PlaceInput(Rectangle r)
    {
        if (r.IsEmpty && _autoHide && !Blocked && !_revealed && !_rest.IsEmpty)
        {
            var e = EdgeStrip();
            SetWindowPos(Input, -1 /* TOPMOST */, e.X, e.Y, e.Width, e.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            return;
        }
        if (r.IsEmpty) { ShowWindow(Input, 0); return; }
        SetWindowPos(Input, 0, Window.X + r.X, Window.Y + r.Y, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private void ShowOverlay(nint overlay, bool on)
    {
        // Just below the dock.
        if (on) SetWindowPos(overlay, View, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        else ShowWindow(overlay, 0);
    }

    // ---- Messages ----

    /// <summary>Returns null for messages it doesn't handle.</summary>
    public nint? HandleMessage(nint hwnd, uint msg, nint w)
    {
        if (hwnd == Controls.Hwnd) return Controls.HandleMessage(msg, w);
        if (hwnd == Calendar.Hwnd) return Calendar.HandleMessage(msg, w);
        switch (msg)
        {
            case WM_PAINT: ValidateRect(hwnd, 0); return 0;
            case WM_ERASEBKGND: return 1;
            case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
            case WM_APPBAR:
                if (w == ReservedSpace.PosChanged) _app.SpaceChanged(this);
                if (w == ReservedSpace.FullScreenApp) _app.QueueFullScreenCheck();
                return 0;
            case WM_DPICHANGED when hwnd == View: _app.QueueRebuild(); return 0;
        }
        if (hwnd != Input) return null;

        switch (msg)
        {
            case WM_TIMER when w == RevealTimer: Reveal(); return 0;
            case WM_TIMER when w == HideTimer: CheckHide(); return 0;
            case WM_MOUSEMOVE when !Visible:
                SetTimer(Input, RevealTimer, RevealDelay, 0); // a moment's rest, so brushing the edge does nothing
                return 0;
            case WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var t = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2 /* TME_LEAVE */, hwndTrack = hwnd };
                    _tracking = TrackMouseEvent(ref t);
                }
                // The release can get lost, for example when another window takes the mouse.
                if (_buttonDown && (w & 1 /* MK_LBUTTON */) == 0)
                {
                    _buttonDown = false;
                    ReleaseCapture();
                    Engine.Post(Engine.Scene.PointerCancel);
                }
                Pointer((s, x, y) => s.PointerMove(x, y));
                return 0;
            case WM_MOUSELEAVE:
                _tracking = false;
                if (!_buttonDown) Engine.Post(Engine.Scene.PointerLeave);
                return 0;
            case WM_LBUTTONDOWN:
                SetCapture(hwnd);
                _buttonDown = true; // after SetCapture, which may first report a capture being lost
                Pointer((s, x, y) => s.PointerDown(x, y));
                return 0;
            case WM_LBUTTONUP:
                if (!_buttonDown) return 0;
                _buttonDown = false;
                ReleaseCapture();
                Pointer((s, x, y) => s.PointerUp(x, y));
                return 0;
            case WM_CAPTURECHANGED:
                if (_buttonDown) { _buttonDown = false; Engine.Post(Engine.Scene.PointerCancel); }
                return 0;
            case WM_MBUTTONUP: Pointer((s, x, y) => s.MiddleClick(x, y)); return 0;
            case WM_RBUTTONUP: Pointer((s, x, y) => s.RequestMenu(x, y)); return 0;
        }
        return null;
    }

    private void Pointer(Action<DockScene, float, float> action)
    {
        GetCursorPos(out var pt);
        float x = pt.X - Window.X, y = pt.Y - Window.Y;
        Engine.Post(() => action(Engine.Scene, x, y));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _space.Release();
        Engine.Dispose();
        Controls.Dispose();
        Calendar.Dispose();
        foreach (var (h, _) in _overlays) DestroyWindow(h);
        DestroyWindow(Input);
        DestroyWindow(View);
    }
}
