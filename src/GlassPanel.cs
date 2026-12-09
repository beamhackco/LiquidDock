using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// A glass panel of one screen: its window. It opens above an icon in the dock and closes
/// when anything else is used. UI thread.
/// </summary>
internal abstract class GlassPanel : IDisposable
{
    private const float DockGap = 14, EdgeGap = 12;

    protected readonly ScreenInfo _info;
    protected readonly DockEngine _engine;
    protected readonly Action<Action> _onUi;
    private readonly GlassScene _scene;
    private readonly Func<DockRenderer, GlassView> _make;
    private readonly Size _size;
    protected Rectangle _window;
    private nint _before;
    private bool _buttonDown, _tracking, _disposed;
    protected bool _menu;

    public nint Hwnd { get; }
    public bool IsOpen { get; private set; }
    /// <summary>It opened or closed.</summary>
    public event Action<bool>? OpenChanged;
    /// <summary>Test hook: gets what would be done instead of doing it.</summary>
    public Action<ControlId, float>? Intercept { get; init; }

    /// <param name="onUi">Runs something on the UI thread.</param>
    /// <param name="make">Makes what draws it, on the render thread.</param>
    protected GlassPanel(string title, ScreenInfo info, DockEngine engine, GlassScene scene, Size window, Func<nint, Func<DockRenderer, GlassView>> make, Action<Action> onUi)
    {
        (_info, _engine, _scene, _size, _onUi) = (info, engine, scene, window, a => onUi(() => { if (!_disposed) a(); }));
        Hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP, DockApp.ClassName, title, WS_POPUP,
            info.Bounds.X, info.Bounds.Y, _size.Width, _size.Height, 0, 0, GetModuleHandleW(null), 0);
        if (Hwnd == 0) throw new Win32Exception();
        _make = make(Hwnd);
        _scene.Pressed += id => _onUi(() => Do(id));
        _scene.MoreWanted += id => _onUi(() => More(id));
        _scene.CloseWanted += () => _onUi(() => Close(true));
        _engine.PanelHidden += h => { if (h == Hwnd) _onUi(() => { if (!IsOpen) ShowWindow(Hwnd, 0); }); };
        GlassView.Prepare(info.Scale);
        _engine.PreparePanel(_make, Hwnd);
    }

    /// <summary>A control was used.</summary>
    protected abstract void Do(ControlId id);
    /// <summary>A control's details were asked for, with the right button or by holding it.</summary>
    protected abstract void More(ControlId id);
    protected virtual void Opened(bool open) { }

    // ---- Opening and closing ----

    /// <param name="anchorX">Where the dock's icon rests, on the desktop.</param>
    /// <param name="dockTop">Upper edge of the dock, on the desktop.</param>
    public void Toggle(float anchorX, float dockTop)
    {
        if (IsOpen) { Close(true); return; }
        float s = _info.Scale;
        float w = _scene.Size.Width * s, h = _scene.Size.Height * s, margin = MathF.Round(GlassScene.Margin * s);
        float left = Math.Clamp(anchorX - w / 2, _info.Bounds.Left + EdgeGap * s, MathF.Max(_info.Bounds.Left + EdgeGap * s, _info.Bounds.Right - EdgeGap * s - w));
        float top = MathF.Max(_info.Bounds.Top + EdgeGap * s, dockTop - DockGap * s - h);
        _window = new Rectangle((int)(MathF.Round(left) - margin), (int)(MathF.Round(top) - margin), _size.Width, _size.Height);
        var anchor = new PointF((anchorX - left) / s, (dockTop - top) / s + 30);

        IsOpen = true;
        _before = GetForegroundWindow();
        Opened(true);
        bool calm = SystemParametersInfoW(0x1042 /* GETCLIENTAREAANIMATION */, 0, out int animations, 0) && animations == 0;
        _engine.Post(() => _scene.Calm = calm);
        _engine.OpenPanel(_make, Hwnd, _window, anchor);
        SetWindowPos(Hwnd, -1 /* TOPMOST */, _window.X, _window.Y, _window.Width, _window.Height, SWP_SHOWWINDOW | SWP_NOACTIVATE);
        SetForegroundWindow(Hwnd); // so it hears when something else is used
        OpenChanged?.Invoke(true);
    }

    /// <param name="giveBack">Return to the window that was in front before.</param>
    public void Close(bool giveBack)
    {
        if (!IsOpen) return;
        IsOpen = false;
        Opened(false);
        _engine.Post(_scene.Hide);
        OpenChanged?.Invoke(false);
        if (giveBack && GetForegroundWindow() == Hwnd && IsWindow(_before) && IsWindowVisible(_before)) SetForegroundWindow(_before);
    }

    /// <summary>Closes, then does something that takes over the screen or another window.</summary>
    protected void Leave(Action action, int delay = 0)
    {
        Close(true);
        if (delay == 0) action();
        else ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(delay); _onUi(action); });
    }

    // ---- Messages ----

    private const uint WM_ACTIVATE = 0x6, WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, WM_MOUSEWHEEL = 0x20A;

    /// <summary>Returns null for messages it doesn't handle.</summary>
    public virtual nint? HandleMessage(uint msg, nint w)
    {
        switch (msg)
        {
            case WM_PAINT: ValidateRect(Hwnd, 0); return 0;
            case WM_ERASEBKGND: return 1;
            case WM_CLOSE: Close(true); return 0;
            case WM_ACTIVATE when (w & 0xFFFF) == 0 && !_menu: Close(false); return 0;
            case WM_KEYDOWN:
                int key = (int)w;
                bool shift = GetKeyState(0x10) < 0;
                _engine.Post(() => _scene.Key(key, shift));
                return 0;
            case WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var t = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2 /* TME_LEAVE */, hwndTrack = Hwnd };
                    _tracking = TrackMouseEvent(ref t);
                }
                Pointer(_scene.PointerMove);
                return 0;
            case WM_MOUSELEAVE:
                _tracking = false;
                if (!_buttonDown) _engine.Post(_scene.PointerLeave);
                return 0;
            case WM_LBUTTONDOWN:
                SetCapture(Hwnd);
                _buttonDown = true; // after SetCapture, which may first report a capture being lost
                Pointer(_scene.PointerDown);
                return 0;
            case WM_LBUTTONUP:
                if (!_buttonDown) return 0;
                _buttonDown = false;
                ReleaseCapture();
                Pointer(_scene.PointerUp);
                return 0;
            case WM_CAPTURECHANGED:
                if (_buttonDown) { _buttonDown = false; _engine.Post(_scene.PointerCancel); }
                return 0;
            case WM_RBUTTONUP: Pointer(_scene.RightClick); return 0;
            case WM_MOUSEWHEEL:
                float notches = (short)(w >> 16) / 120f;
                Pointer((x, y) => _scene.Wheel(x, y, notches));
                return 0;
        }
        return null;
    }

    private void Pointer(Action<float, float> action)
    {
        GetCursorPos(out var pt);
        float x = pt.X - _window.X, y = pt.Y - _window.Y;
        _engine.Post(() => action(x, y));
    }

    [DllImport("user32")] private static extern short GetKeyState(int key);
    [DllImport("user32")] private static extern bool SystemParametersInfoW(uint action, uint param, out int value, uint flags);

    /// <summary>The engine must have stopped, or be about to.</summary>
    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DestroyWindow(Hwnd);
    }
}
