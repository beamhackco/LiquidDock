using System.ComponentModel;
using System.Drawing;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// Keeps a thin strip free along the edges of every screen, so maximized windows float
/// with the wallpaper around them. Windows does the rest, and gives the strips back by
/// itself if the dock's process dies. UI thread only.
/// </summary>
internal sealed class WindowGaps : IDisposable
{
    /// <summary>In DIPs.</summary>
    public const float Max = 32;

    public static float Clamp(float gap) => Math.Clamp(gap, 0, Max);

    private sealed class Strip(ScreenInfo screen, ScreenEdge edge, nint hwnd)
    {
        public readonly ScreenInfo Screen = screen;
        public readonly ScreenEdge Edge = edge;
        public readonly nint Hwnd = hwnd;
        public readonly ReservedSpace Space = new(hwnd, DockScreen.WM_APPBAR, edge);
    }

    private List<ScreenInfo> _screens = [];
    private List<Strip> _strips = [];
    private Func<ScreenInfo, bool> _dockHoldsBottom = _ => false;
    private float _gap;

    public bool Owns(nint hwnd) => _strips.Exists(s => s.Hwnd == hwnd);

    /// <summary>Sets up the screens. Does nothing to strips that are already right.</summary>
    /// <param name="dockHoldsBottom">Whether the dock itself keeps the space at the bottom of a screen.</param>
    public void Rebuild(List<ScreenInfo> screens, Func<ScreenInfo, bool> dockHoldsBottom)
    {
        _dockHoldsBottom = dockHoldsBottom;
        bool same = screens.Count == _screens.Count &&
            screens.Zip(_screens).All(p => p.First.Handle == p.Second.Handle && p.First.Bounds == p.Second.Bounds && p.First.Scale == p.Second.Scale);
        if (!same)
        {
            Clear();
            _screens = screens;
            foreach (var screen in screens)
                foreach (var edge in Enum.GetValues<ScreenEdge>())
                    _strips.Add(new Strip(screen, edge, Create(screen)));
        }
        Apply(_gap);
    }

    private static nint Create(ScreenInfo screen)
    {
        nint h = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, DockApp.ClassName, "Liquid Dock Gap", WS_POPUP,
            screen.Bounds.X, screen.Bounds.Y, 1, 1, 0, 0, GetModuleHandleW(null), 0);
        return h != 0 ? h : throw new Win32Exception();
    }

    /// <summary>Changes the width of the gap, in DIPs. 0 removes it.</summary>
    public void Apply(float gap)
    {
        _gap = gap;
        foreach (var s in _strips) Apply(s);
    }

    private void Apply(Strip s)
    {
        if (Thickness(s) is var px and > 0) s.Space.Add(s.Screen.Bounds, px);
        else s.Space.Release();
    }

    private int Thickness(Strip s) =>
        s.Edge == ScreenEdge.Bottom && _dockHoldsBottom(s.Screen) ? 0 : (int)MathF.Round(_gap * s.Screen.Scale);

    /// <summary>How much of a screen's bottom these strips keep.</summary>
    public int BottomOf(ScreenInfo screen) =>
        _strips.Find(s => s.Edge == ScreenEdge.Bottom && s.Screen.Handle == screen.Handle) is { } s && s.Space.Active ? Thickness(s) : 0;

    /// <summary>Something else at the screen's edges changed.</summary>
    public void Moved(nint hwnd)
    {
        if (_strips.Find(s => s.Hwnd == hwnd) is { } s) Apply(s);
    }

    /// <summary>Explorer restarted and lost its records.</summary>
    public void Forget()
    {
        foreach (var s in _strips) s.Space.Forget();
        Apply(_gap);
    }

    private void Clear()
    {
        foreach (var s in _strips)
        {
            s.Space.Release();
            DestroyWindow(s.Hwnd);
        }
        _strips = [];
        _screens = [];
    }

    public void Dispose() => Clear();
}
