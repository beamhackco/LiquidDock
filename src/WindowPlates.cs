using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>A screen that can show a plate.</summary>
internal sealed record PlateHost(ScreenInfo Info, DockEngine Engine, Func<bool> Blocked);

/// <summary>
/// Prototype: a plate of glass behind the window in use, in a tone that stands out from
/// both the window and what is around it. It fades away while the window moves, because a
/// window of its own could only trail behind. UI thread only.
/// </summary>
internal sealed class WindowPlates : IDisposable
{
    /// <summary>How far the glass shows around the window, in DIPs.</summary>
    public const float Rim = 10;
    private const float CornerCurve = 2.2f;
    private const int SwitchDelay = 140, MoveDelay = 220, FirstRecheck = 700, RecheckDelay = 5000;

    private sealed class Screen(PlateHost host)
    {
        public readonly PlateHost Host = host;
        public nint Hwnd;
        public Action? Hidden;
    }

    private readonly nint _timerWindow, _timer;
    private readonly Action<Action> _onUi;
    private readonly RoundedCorners? _corners;
    private List<Screen> _screens = [];
    private Screen? _at;
    private bool _on, _rounded, _roundTop, _sizing, _shown, _fading, _above, _disposed;
    private nint _target;
    private Rectangle _frame;
    private float _tone, _behind;
    private int _stamp;

    /// <summary>Test hook: replaces the window in use.</summary>
    public Func<nint>? Front { get; init; }
    /// <summary>The window that has, or is about to get, the plate.</summary>
    public nint Target => _target;

    /// <param name="timerWindow">Gets the timer messages; call <see cref="Tick"/> for them.</param>
    public WindowPlates(nint timerWindow, nint timer, Action<Action> onUi, RoundedCorners? corners)
    {
        (_timerWindow, _timer, _corners) = (timerWindow, timer, corners);
        _onUi = a => onUi(() => { if (!_disposed) a(); });
    }

    public bool Owns(nint hwnd) => _screens.Exists(s => s.Hwnd != 0 && s.Hwnd == hwnd);

    /// <summary>Starts over with these screens. The engines of the old ones have stopped.</summary>
    public void SetHosts(IEnumerable<PlateHost> hosts)
    {
        Clear();
        _screens = hosts.Select(h => new Screen(h)).ToList();
        Changed();
    }

    /// <param name="rounded">Maximized windows have round corners, at the bottom or all around.</param>
    public void Configure(bool on, bool rounded, bool roundTop)
    {
        if ((on, rounded, roundTop) == (_on, _rounded, _roundTop)) return;
        (_on, _rounded, _roundTop) = (on, rounded, roundTop);
        if (on) PlateView.Prepare();
        Retire();
        _target = 0;
        Changed();
    }

    // ---- Following the window ----

    /// <summary>Windows moved, changed order, or another one came to the front.</summary>
    public void Changed()
    {
        if (!_on) return;
        nint h = FrontWindow();
        var f = h == 0 ? Rectangle.Empty : FrameOf(h);
        if (h == 0 || !Fits(h, f))
        {
            if (_target != 0) Retire();
            _target = 0;
            return;
        }
        if (h == _target && f == _frame) { if (_shown) Order(); return; }
        int delay = h == _target ? MoveDelay : SwitchDelay;
        (_target, _frame) = (h, f);
        Retire();
        Wait(delay);
    }

    /// <summary>The user started or stopped dragging a window or its edge.</summary>
    public void SizeMove(nint hwnd, bool started)
    {
        if (!_on || hwnd != _target) return;
        _sizing = started;
        if (started) Retire();
        else Wait(MoveDelay);
    }

    public void Minimizing(nint hwnd)
    {
        if (hwnd != _target || hwnd == 0) return;
        Retire();
        _target = 0;
    }

    /// <summary>Own windows don't count: the control center must not take the plate away.</summary>
    private nint FrontWindow()
    {
        if (Front is { } test) return test();
        nint h = GetForegroundWindow();
        if (h == 0) return 0;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == (uint)Environment.ProcessId) return _target != 0 && IsWindow(_target) ? _target : 0;
        nint root = GetAncestor(h, 3 /* GA_ROOTOWNER */);
        return AppTracker.IsAppWindow(root) ? root : 0;
    }

    /// <summary>Radius of the corners Windows gives a window, in DIPs. Nominally 8 and 4; these fit what it draws.</summary>
    private static float CornerOf(nint h)
    {
        if (IsZoomed(h) || IsWindowArranged(h)) return 0; // maximized and snapped windows are square
        return DwmGetWindowAttribute(h, 33 /* WINDOW_CORNER_PREFERENCE */, out int kind, 4) != 0 ? 9 : kind switch { 1 => 0, 3 => 4.5f, _ => 9 };
    }

    private static Rectangle FrameOf(nint h) =>
        DwmGetWindowAttribute(h, 9 /* EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0 ? r.ToRectangle() : Rectangle.Empty;

    /// <summary>An ordinary window, not full screen, on a screen that shows its dock.</summary>
    private bool Fits(nint h, Rectangle f)
    {
        if (IsIconic(h) || !IsWindowVisible(h) || f.Width < 160 || f.Height < 100) return false;
        if (((uint)GetWindowLongPtrW(h, GWL_STYLE) & (WS_CAPTION | 0x40000 /* THICKFRAME */)) == 0) return false;
        return ScreenOf(h) is { } s && !s.Host.Blocked() && !f.Contains(s.Host.Info.Bounds);
    }

    private Screen? ScreenOf(nint h)
    {
        nint monitor = MonitorFromWindow(h, 2 /* NEAREST */);
        return _screens.Find(s => s.Host.Info.Handle == monitor);
    }

    private void Wait(int ms) => SetTimer(_timerWindow, _timer, (uint)ms, 0);

    /// <summary>Fades out, and forgets anything on its way.</summary>
    private void Retire()
    {
        _stamp++;
        KillTimer(_timerWindow, _timer);
        if (!_shown) return;
        _shown = false;
        _fading = true;
        _at!.Host.Engine.HidePlate();
    }

    /// <summary>The timer: the window has been still for a moment, or it is time to look again.</summary>
    public void Tick()
    {
        KillTimer(_timerWindow, _timer);
        if (!_on || _target == 0) return;
        // Looking at the screen and fading a surface this large in both make a flowing window stutter.
        if (_screens.Exists(s => s.Host.Engine.Flowing)) { Wait(60); return; }
        if (_shown) { Recheck(); return; }
        if (_sizing) { Wait(100); return; }
        var f = FrameOf(_target);
        if (f != _frame) { _frame = f; Wait(MoveDelay / 2); return; }
        if (_fading) { Wait(30); return; } // must be gone before the screen is looked at
        if (!Fits(_target, f) || ScreenOf(_target) is not { } screen) return;

        int stamp = _stamp;
        nint target = _target;
        Sample(screen, sample =>
        {
            if (stamp != _stamp || target != _target || _sizing || FrameOf(target) != f) return;
            Show(screen, f, sample);
        });
    }

    private void Sample(Screen screen, Action<ScreenSample> then)
    {
        var bounds = screen.Host.Info.Bounds;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { if (ScreenSample.Take(bounds) is { } sample) _onUi(() => then(sample)); }
            catch (Exception e) { Program.LogError(e); }
        });
    }

    private static Rectangle Local(Rectangle f, Screen s)
    {
        f.Offset(-s.Host.Info.Bounds.X, -s.Host.Info.Bounds.Y);
        return f;
    }

    private void Show(Screen screen, Rectangle f, ScreenSample sample)
    {
        if (screen.Hwnd == 0) Create(screen);
        float s = screen.Host.Info.Scale;
        bool round = _rounded && IsZoomed(_target);
        // The pieces that round a maximized window lie above it and show the wallpaper, so
        // there the glass has to lie above them.
        _above = round;
        (float inside, _behind) = sample.Edges(Local(f, screen));
        _tone = PlateContrast.Tone(inside, _behind);
        _at = screen;
        _shown = true;
        // Under the window it reaches in a little. Over the rounding pieces only their own
        // soft edge is covered, or it would show as a dark line.
        var under = _above ? new SizeF(0, 1.2f) : new SizeF(3, 0);
        var look = new PlateLook(f, MathF.Round(Rim * s), (round ? RoundedCorners.Radius : CornerOf(_target)) * s, round ? RoundedCorners.Power : CornerCurve, _tone, under, sample);
        SetWindowPos(screen.Hwnd, 0, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Order();
        screen.Host.Engine.ShowPlate(look, screen.Hwnd);
        Wait(FirstRecheck); // it may still have been drawing itself
    }

    /// <summary>The window, or what is around it, may have turned dark or light.</summary>
    private void Recheck()
    {
        var screen = _at!;
        int stamp = _stamp;
        var f = _frame;
        Sample(screen, sample =>
        {
            if (stamp != _stamp || !_shown) return;
            (float inside, _behind) = sample.Edges(Local(f, screen)); // the background is looked at beyond the plate
            float tone = PlateContrast.Tone(inside, _behind, _tone);
            if (tone != _tone) screen.Host.Engine.SetPlateTone(_tone = tone);
        });
        Wait(RecheckDelay);
    }

    /// <summary>Directly under the window, or directly over the pieces that round it.</summary>
    private void Order()
    {
        const uint next = 2, previous = 3, keep = SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE;
        nint plate = _at!.Hwnd;
        if (!_above)
        {
            if (GetWindow(_target, next) != plate) SetWindowPos(plate, _target, 0, 0, 0, 0, keep);
            return;
        }
        nint top = _corners?.TopPiece(_target) ?? _target;
        if (GetWindow(top, previous) != plate) SetWindowPos(plate, GetWindow(top, previous), 0, 0, 0, 0, keep);
    }

    private void Create(Screen s)
    {
        var b = s.Host.Info.Bounds;
        s.Hwnd = CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP,
            DockApp.ClassName, "Liquid Dock Plate", WS_POPUP, b.X, b.Y, b.Width, b.Height, 0, 0, GetModuleHandleW(null), 0);
        if (s.Hwnd == 0) throw new Win32Exception();
        s.Hidden = () => _onUi(() =>
        {
            if (_at != s) return;
            _fading = false;
            if (!_shown && s.Hwnd != 0) ShowWindow(s.Hwnd, 0);
        });
        s.Host.Engine.PlateHidden += s.Hidden;
    }

    private void Clear()
    {
        _stamp++;
        KillTimer(_timerWindow, _timer);
        foreach (var s in _screens)
        {
            if (s.Hidden is not null) s.Host.Engine.PlateHidden -= s.Hidden;
            if (s.Hwnd != 0) DestroyWindow(s.Hwnd);
        }
        _screens = [];
        (_at, _target, _shown, _fading, _sizing) = (null, 0, false, false, false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }

    [DllImport("user32")] private static extern bool IsWindowArranged(nint hwnd);
}
