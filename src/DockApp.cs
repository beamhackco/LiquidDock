using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>Runs the docks on all screens: what clicks do, the Windows taskbars, menus and full screen.</summary>
internal sealed class DockApp
{
    public const string ClassName = "LiquidDock", InputTitle = "Liquid Dock Input", ControllerTitle = "Liquid Dock Controller";

    public const uint WM_SETTINGS = WM_APP + 4;
    private const uint WM_RUN = WM_APP + 1, WM_FULLCHECK = WM_APP + 3, WM_CORNERS = WM_APP + 5, WM_PLATE = WM_APP + 6;
    private const int CmdWindow = 1000, CmdNew = 1, CmdPin = 2, CmdUnpin = 3, CmdClose = 4, CmdOpen = 5, CmdAutoHide = 6, CmdSettings = 7,
        CmdPeek = 9, CmdQuit = 10, CmdQuick = 11, CmdNotes = 12;
    private const int PeekTimer = 1, RebuildTimer = 2, BarsTimer = 3, SizeTimer = 4, CornersTimer = 5, GapTimer = 6, PlateTimer = 7, PeekHotkey = 1;

    private GlassStyle _style;
    private readonly Settings _settings;
    private readonly WndProc _proc; // keeps the delegate alive for the window class
    private readonly uint _shellHook = RegisterWindowMessageW("SHELLHOOK");
    private readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly ConcurrentQueue<Action> _uiQueue = new();
    private readonly nint _controller; // hidden; gets everything that isn't about one screen
    private readonly MinimizeWatch _watch;
    private readonly WinEventProc _winEvent;
    private readonly nint[] _hooks;
    private readonly Watchdog _watchdog = new();

    private List<DockScreen> _screens = [];
    private AppTracker? _tracker;
    private IReadOnlyList<DockEntry> _entries = [];
    private HashSet<nint> _hiddenBars = [];
    private readonly RoundedCorners _corners;
    private readonly WindowGaps _gaps = new();
    private readonly WindowPlates _plates;
    private float _gap;
    private bool _live, _replace, _peeking, _fullCheckQueued, _cornersQueued, _plateQueued;
    private long _peekUntil;

    public DockApp(Settings settings, bool? live, bool? replace)
    {
        _settings = settings;
        _style = GlassStyle.From(settings);
        _live = live ?? settings.Live;
        _replace = replace ?? settings.ReplaceTaskbar;
        _proc = HandleMessage;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(0, 32512 /* IDC_ARROW */),
            lpszClassName = ClassName,
        };
        if (RegisterClassExW(ref wc) == 0) throw new Win32Exception();
        AllowDarkMenus();
        _controller = CreateWindowExW(WS_EX_TOOLWINDOW, ClassName, ControllerTitle, WS_POPUP, 0, 0, 0, 0, 0, 0, wc.hInstance, 0);
        if (_controller == 0) throw new Win32Exception();

        _corners = new RoundedCorners(RunOnUi);
        _plates = new WindowPlates(_controller, PlateTimer, RunOnUi, _corners);
        _gap = WindowGaps.Clamp(settings.Gap);
        _winEvent = OnWinEvent;
        _hooks =
        [
            SetWinEventHook(0x0003, 0x0003, 0, _winEvent, 0, 0, 2), // foreground
            SetWinEventHook(0x000A, 0x000B, 0, _winEvent, 0, 0, 2), // dragging starts, ends
            SetWinEventHook(0x0016, 0x0017, 0, _winEvent, 0, 0, 2), // minimize
            SetWinEventHook(0x8001, 0x8004, 0, _winEvent, 0, 0, 2), // destroy, show, hide, reorder
            SetWinEventHook(0x800B, 0x800B, 0, _winEvent, 0, 0, 2), // move, size
            SetWinEventHook(0x8017, 0x8018, 0, _winEvent, 0, 0, 2), // cloak
        ];
        if (_replace) StartReplacing();
        Rebuild();
        RegisterShellHookWindow(_controller);

        _watch = new MinimizeWatch { Arm = h => ScreenOf(h)?.Engine.ArmGenie(h) ?? false };
        _watch.Disarm += h => Genie(h, e => e.DisarmGenie(h));
        _watch.Press += h => Genie(h, e => e.HoldGenie(h));
        _watch.Minimizing += h => Genie(h, e => e.StartGenie(h));
        _watch.Restored += h => Genie(h, e => e.WindowRestored(h));
    }

    /// <summary>Test hook: which screen the tests look at.</summary>
    public int TestScreen { get; init; }
    public DockEngine Engine => _screens[Math.Min(TestScreen, _screens.Count - 1)].Engine;

    private void Each(Action<DockEngine> action)
    {
        foreach (var s in Volatile.Read(ref _screens)) action(s.Engine);
    }

    /// <summary>Does something on the dock that holds this window's picture, if any.</summary>
    private void Genie(nint hwnd, Action<DockEngine> action) => Each(e => { if (e.GenieOf(hwnd) is not null) action(e); });

    /// <summary>The dock a window belongs to: the one on its own screen, or the main one.</summary>
    private DockScreen? ScreenOf(nint hwnd)
    {
        var screens = Volatile.Read(ref _screens);
        nint monitor = MonitorFromWindow(hwnd, 2 /* NEAREST */);
        return screens.Find(s => s.Info.Handle == monitor) ?? screens.FirstOrDefault();
    }

    /// <summary>Sets up one dock per screen, after starting or when screens or settings changed.</summary>
    private void Rebuild()
    {
        KillTimer(_controller, RebuildTimer);
        _tracker?.Dispose();
        foreach (var s in _screens) s.Dispose();

        var all = Screens();
        var chosen = _settings.AllScreens ? all : all.Take(1).ToList();
        var bare = all.Except(chosen).Select(s => s.Bounds).ToList(); // windows there flow into the main dock
        double fastest = all.Max(s => RefreshRate(s.Handle));
        var screens = chosen.Select((info, i) => new DockScreen(this, _style, info, i, DockBottom(info),
            i == 0 ? bare.Prepend(info.Bounds) : [info.Bounds], ownRefresh: RefreshRate(info.Handle) < fastest * 0.95)).ToList();
        Volatile.Write(ref _screens, screens);

        foreach (var s in screens)
        {
            s.Gap = _gap;
            s.SetAutoHide(AutoHiding);
            if (_replace) s.Reserve();
        }
        _gaps.Rebuild(all, info => _replace && _screens.Exists(s => s.Info.Handle == info.Handle));
        _gaps.Apply(_gap);
        SyncWindowsAutoHide();
        ArrangeTaskbars(); // after reserving, which makes Explorer lay out and show its taskbars again
        SetTimer(_controller, BarsTimer, 400, 0);

        _tracker = NewTracker(null);
        _corners.Rebuild(all);
        ApplyRounding();
        _plates.SetHosts(screens.Select(s => new PlateHost(s.Info, s.Engine, () => s.Blocked || s.FullScreen)));
        foreach (var s in screens) s.Start(_live, _settings.Genie);
        LoadBareWallpapers();
        _tracker.Start();
        UpdateVisible();
        QueueFullScreenCheck();
    }

    /// <summary>Where a dock's lower edge belongs.</summary>
    private int DockBottom(ScreenInfo info) => _replace ? info.Bounds.Bottom : info.Work.Bottom + _gaps.BottomOf(info);

    /// <summary>With a gap around them, maximized windows are round at the top as well.</summary>
    private void ApplyRounding()
    {
        bool on = _settings.RoundCorners, top = on && _gap > 0;
        _corners.Configure(on, top);
        _plates.Configure(_settings.Plate, on, top);
        Each(e => (e.RoundMaximized, e.RoundTop) = (on, top));
    }

    private void GapChanged()
    {
        KillTimer(_controller, GapTimer);
        _gap = WindowGaps.Clamp(_settings.Gap);
        foreach (var s in _screens)
        {
            s.Gap = _gap;
            if (_replace) s.Reserve();
        }
        _gaps.Apply(_gap);
        ApplyRounding();
        ArrangeTaskbars();
        SetTimer(_controller, BarsTimer, 400, 0);
    }

    /// <summary>A screen's wallpaper, from any thread.</summary>
    public void WallpaperLoaded(ScreenInfo info, Bitmap picture) => _corners.SetWallpaper(info, picture);

    /// <summary>Screens without a dock still need theirs for rounded corners.</summary>
    private void LoadBareWallpapers()
    {
        foreach (var info in Screens())
        {
            if (_screens.Exists(s => s.Info.Handle == info.Handle)) continue;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { using var picture = Wallpaper.Compose(info.Bounds); WallpaperLoaded(info, picture); }
                catch (Exception e) { Program.LogError(e); }
            });
        }
    }

    private AppTracker NewTracker(AppTracker? previous)
    {
        var screens = _screens;
        var tracker = new AppTracker(_settings, _style, screens.Select(s => s.Info.Scale).Distinct()) { ShowSystem = _replace, Running = previous?.Running ?? [] };
        tracker.Changed += (scale, list) =>
        {
            foreach (var s in screens) if (s.Info.Scale == scale) s.SetEntries(list);
            RunOnUi(() => _entries = list);
        };
        return tracker;
    }

    // ---- Settings ----

    public Settings Settings => _settings;

    /// <summary>The dock hides by itself only where it has the bottom edge to itself.</summary>
    private bool AutoHiding => _replace && _settings.AutoHide;

    /// <summary>Changes a setting and applies it at once. Call from any thread.</summary>
    public void Change(Action<Settings> change) => RunOnUi(() =>
    {
        change(_settings);
        _settings.Save();

        var style = GlassStyle.From(_settings);
        bool resized = style.IconSize != _style.IconSize;
        if (style != _style)
        {
            _style = style;
            foreach (var s in _screens) s.Configure(style);
        }
        if (resized) SetTimer(_controller, SizeTimer, 350, 0); // once the slider rests
        Each(e => e.GenieOn = _settings.Genie);
        ApplyRounding();
        if (WindowGaps.Clamp(_settings.Gap) != _gap) SetTimer(_controller, GapTimer, 250, 0); // once the slider rests
        if (_settings.Live != _live) Each(e => e.SetLive(_live = _settings.Live));

        bool hiding = AutoHiding;
        if (_screens.Exists(s => s.AutoHide != hiding))
        {
            foreach (var s in _screens) { s.SetAutoHide(hiding); if (_replace) s.Reserve(); }
            SyncWindowsAutoHide();
            ArrangeTaskbars();
            SetTimer(_controller, BarsTimer, 400, 0);
        }

        if (_settings.ReplaceTaskbar != _replace)
        {
            _replace = _settings.ReplaceTaskbar;
            if (_replace) StartReplacing(); else StopReplacing();
            Rebuild();
            if (!_replace) QueueRebuild(); // once Windows has given the space back, move above the taskbars
        }
        else if (_screens.Count != (_settings.AllScreens ? Screens().Count : 1)) Rebuild();
    });

    /// <summary>Sharp icons and the right space for the new size.</summary>
    private void SizeChanged()
    {
        KillTimer(_controller, SizeTimer);
        var old = _tracker;
        _tracker = NewTracker(old);
        old?.Dispose();
        _tracker.Start();
        if (_replace) foreach (var s in _screens) s.Reserve();
        ArrangeTaskbars();
        SetTimer(_controller, BarsTimer, 400, 0);
    }

    /// <summary>
    /// While every taskbar is replaced by a hiding dock, Windows' own auto-hide is on, so
    /// the hidden taskbars keep no space. The user's setting is remembered and put back.
    /// </summary>
    private void SyncWindowsAutoHide()
    {
        bool want = AutoHiding && _screens.Count == Screens().Count;
        if (want && _settings.WindowsAutoHideBefore is null)
        {
            _settings.WindowsAutoHideBefore = Taskbar.AutoHide;
            _settings.Save(); // before changing anything
        }
        if (want) { if (!Taskbar.AutoHide) Taskbar.AutoHide = true; }
        else Taskbar.RestoreAutoHide(_settings);
    }

    public void ShowSettings() => SettingsWindow.Open(this);

    /// <summary>Screen changes come in bursts; wait for the last one.</summary>
    public void QueueRebuild() => SetTimer(_controller, RebuildTimer, 500, 0);

    public void RunOnUi(Action a)
    {
        _uiQueue.Enqueue(a);
        PostMessageW(_controller, WM_RUN, 0, 0);
    }

    public void Reorder(IReadOnlyList<string> keys) => _tracker?.Reorder(keys);

    // ---- Windows taskbars ----

    private void StartReplacing()
    {
        _watchdog.Start(); // before anything is hidden
        RegisterHotKey(_controller, PeekHotkey, 0x1 | 0x2 | 0x4000 /* ALT, CONTROL, NOREPEAT */, 'T');
    }

    private void StopReplacing()
    {
        UnregisterHotKey(_controller, PeekHotkey);
        KillTimer(_controller, PeekTimer);
        _peeking = false;
        foreach (var s in _screens) s.Release();
        Taskbar.RestoreAutoHide(_settings);
        Taskbar.ShowAll();
        _hiddenBars = [];
        _watchdog.Dispose();
    }

    /// <summary>Hides the taskbars on screens that have a dock, and shows the others.</summary>
    private void ArrangeTaskbars()
    {
        var hide = new HashSet<nint>();
        if (_replace)
            foreach (var (bar, monitor) in Taskbar.All())
                if (_screens.Exists(s => s.Info.Handle == monitor)) hide.Add(bar);
        foreach (nint bar in _hiddenBars.Except(hide)) Taskbar.Show(bar);
        _hiddenBars = hide;
        if (!_peeking) foreach (nint bar in hide) Taskbar.Hide(bar);
    }

    public void SpaceChanged(DockScreen s)
    {
        if (_replace) s.Reserve();
    }

    /// <summary>Shows the Windows taskbars for a moment, for example to reach tray icons.</summary>
    private void TogglePeek()
    {
        if (!_replace) return;
        _peeking = !_peeking;
        if (_peeking)
        {
            _peekUntil = Environment.TickCount64 + 4000;
            foreach (nint bar in _hiddenBars) Taskbar.Show(bar);
            SetTimer(_controller, PeekTimer, 120, 0);
        }
        else
        {
            KillTimer(_controller, PeekTimer);
            foreach (nint bar in _hiddenBars) Taskbar.Hide(bar);
        }
        UpdateVisible();
    }

    /// <summary>Ends the peek once the pointer has been away from the taskbars for a moment.</summary>
    private void CheckPeek()
    {
        if (!_peeking) return;
        long now = Environment.TickCount64;
        GetCursorPos(out var pt);
        bool over = false;
        foreach (nint bar in _hiddenBars) over |= GetWindowRect(bar, out var r) && r.ToRectangle().Contains(pt.X, pt.Y);
        if (!over)
        {
            nint root = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
            over = WindowClass(root) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TopLevelWindowForOverflowXamlIsland" or "XamlExplorerHostIslandWindow"
                or "Windows.UI.Core.CoreWindow" or "#32768" or "ControlCenterWindow" or "Xaml_WindowedPopupClass";
        }
        if (over) _peekUntil = Math.Max(_peekUntil, now + 1200);
        else if (now > _peekUntil) TogglePeek();
    }

    private void ExplorerRestarted()
    {
        RegisterShellHookWindow(_controller);
        if (_replace) foreach (var s in _screens) s.ReserveAgain();
        _gaps.Forget();
        ArrangeTaskbars();
        SetTimer(_controller, BarsTimer, 1000, 0);
    }

    // ---- Full screen ----

    private void UpdateVisible()
    {
        foreach (var s in _screens) s.SetBlocked(s.FullScreen || _peeking);
    }

    private void QueuePlate()
    {
        if (_plateQueued || !_settings.Plate) return;
        _plateQueued = true;
        PostMessageW(_controller, WM_PLATE, 0, 0);
    }

    private void QueueCorners()
    {
        if (_cornersQueued) return;
        _cornersQueued = true;
        PostMessageW(_controller, WM_CORNERS, 0, 0);
    }

    public void QueueFullScreenCheck()
    {
        if (_fullCheckQueued) return;
        _fullCheckQueued = true;
        PostMessageW(_controller, WM_FULLCHECK, 0, 0);
    }

    /// <summary>
    /// Each screen on its own: a full-screen video on one screen must not be covered just
    /// because the other screen is being used.
    /// </summary>
    private void CheckFullScreen()
    {
        nint front = GetForegroundWindow();
        nint frontMonitor = IsContent(front) ? MonitorFromWindow(front, 2) : 0;
        foreach (var s in _screens)
            s.FullScreen = Covers(frontMonitor == s.Info.Handle ? front : TopWindowOn(s.Info), s.Info.Bounds);
        UpdateVisible();
        QueuePlate();
    }

    /// <summary>The frontmost window on a screen: full screen of any kind, or an app's window.</summary>
    private static nint TopWindowOn(ScreenInfo screen)
    {
        nint found = 0;
        EnumWindows((h, _) =>
        {
            if (!IsContent(h) || MonitorFromWindow(h, 2) != screen.Handle) return true;
            if (!Covers(h, screen.Bounds) && !AppTracker.IsAppWindow(h)) return true; // tooltips and the like
            found = h;
            return false;
        }, 0);
        return found;
    }

    /// <summary>A visible window of some program: not the desktop, the shell or an invisible overlay.</summary>
    private static bool IsContent(nint h)
    {
        if (h == 0 || !IsWindowVisible(h) || IsIconic(h)) return false;
        uint ex = (uint)GetWindowLongPtrW(h, GWL_EXSTYLE);
        if ((ex & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;
        return WindowClass(h) is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow"
            or "Windows.UI.Core.CoreWindow" or "ForegroundStaging" or "MultitaskingViewFrame" or "TaskSwitcherWnd" or "ControlCenterWindow");
    }

    /// <summary>
    /// Full screen, not just maximized. A maximized window with a title bar, or a frame that
    /// overhangs the edges, can cover the screen too. A browser that goes full screen while
    /// maximized stays maximized, but drops its frame and fits the screen exactly.
    /// </summary>
    private static bool Covers(nint h, Rectangle screen)
    {
        if (h == 0 || !GetWindowRect(h, out var r) || !r.ToRectangle().Contains(screen)) return false;
        uint style = (uint)GetWindowLongPtrW(h, GWL_STYLE);
        if ((style & WS_CAPTION) == WS_CAPTION) return false;
        return !IsZoomed(h) || (r.ToRectangle() == screen && (style & WS_THICKFRAME) == 0);
    }

    // ---- Messages ----

    private void OnWinEvent(nint hook, uint ev, nint h, int obj, int child, uint thread, uint time)
    {
        // The desktop itself reports that its windows changed order.
        if (ev == 0x8004 && obj == -4 /* OBJID_CLIENT */ && h == GetDesktopWindow()) { _corners.Update(); QueuePlate(); return; }
        if (obj != 0 || child != 0) return;
        foreach (var s in _screens) if (s.Owns(h)) return;
        if (_corners.Owns(h) || _gaps.Owns(h) || _plates.Owns(h)) return;
        if (ev is 0x000A or 0x000B) { _plates.SizeMove(h, ev == 0x000A); return; }
        if (ev == 0x0016) _plates.Minimizing(h);
        if (ev is 0x0003 or 0x0016 or 0x0017 || h == _plates.Target) QueuePlate();
        foreach (var s in _screens) s.Engine.WindowsChanged();

        if (ev == 0x0003)
        {
            foreach (var s in _screens) s.ClosePanels(); // something else is being used
            _corners.Update(); // at once: the window that came forward now covers its corner pieces
            SetTimer(_controller, CornersTimer, 60, 0); // and again, in case Windows reorders only after saying so
        }
        else if (ev != 0x800B || _corners.Rounds(h) || h == GetForegroundWindow()) QueueCorners();

        // Explorer sometimes brings its taskbars back by itself, or makes new ones.
        if (ev == 0x8002 && _replace && !_peeking && (_hiddenBars.Contains(h) || WindowClass(h) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"))
            ArrangeTaskbars();
        if (ev is 0x0003 or 0x0016 or 0x8001 or 0x8003 || (ev == 0x800B && h == GetForegroundWindow())) QueueFullScreenCheck();
    }

    private nint HandleMessage(nint hwnd, uint msg, nint w, nint l)
    {
        try
        {
            if (hwnd == _controller && _controller != 0)
            {
                if (msg == _shellHook)
                {
                    if (((int)w & 0xFFFF) == HSHELL_GETMINRECT) return AnswerMinRect(l) ? 1 : 0;
                    ShellEvent((int)w & 0xFFFF, l);
                    return 0;
                }
                if (msg == _taskbarCreated) { ExplorerRestarted(); return 0; }
                switch (msg)
                {
                    case WM_RUN: while (_uiQueue.TryDequeue(out var a)) a(); return 0;
                    case WM_FULLCHECK: _fullCheckQueued = false; CheckFullScreen(); return 0;
                    case WM_CORNERS: _cornersQueued = false; _corners.Update(); return 0;
                    case WM_PLATE: _plateQueued = false; _plates.Changed(); return 0;
                    case WM_TIMER when w == PlateTimer: _plates.Tick(); return 0;
                    case WM_TIMER when w == PeekTimer: CheckPeek(); return 0;
                    case WM_TIMER when w == RebuildTimer: Rebuild(); return 0;
                    case WM_TIMER when w == SizeTimer: SizeChanged(); return 0;
                    case WM_TIMER when w == GapTimer: GapChanged(); return 0;
                    case WM_TIMER when w == CornersTimer: KillTimer(_controller, CornersTimer); _corners.Update(); return 0;
                    case WM_SETTINGS: ShowSettings(); return 0;
                    case WM_TIMER when w == BarsTimer: KillTimer(_controller, BarsTimer); ArrangeTaskbars(); return 0;
                    case WM_HOTKEY when w == PeekHotkey: TogglePeek(); return 0;
                    case WM_DISPLAYCHANGE: QueueRebuild(); return 0;
                    case WM_SETTINGCHANGE when (uint)w == SPI_SETDESKWALLPAPER:
                        foreach (var s in _screens) s.LoadWallpaper();
                        LoadBareWallpapers();
                        return 0;
                    case WM_SETTINGCHANGE when (uint)w == SPI_SETWORKAREA && !_replace:
                        // The taskbar moved or changed size, rather than our own gaps.
                        if (_screens.Exists(s => Screens().Find(i => i.Handle == s.Info.Handle) is not { } now || DockBottom(now) != s.Window.Bottom)) QueueRebuild();
                        return 0;
                    case WM_ENDSESSION when w != 0: if (_replace) StopReplacing(); return 0;
                    case WM_CLOSE: DestroyWindow(_controller); return 0;
                    case WM_DESTROY: Shutdown(); return 0;
                }
            }
            else if (_gaps.Owns(hwnd) && msg == DockScreen.WM_APPBAR)
            {
                if (w == ReservedSpace.PosChanged) _gaps.Moved(hwnd);
                return 0;
            }
            else
            {
                foreach (var s in _screens)
                    if (s.Owns(hwnd) && s.HandleMessage(hwnd, msg, w) is { } result) return result;
            }
        }
        catch (Exception e)
        {
            Program.Fail(e); // an exception must not cross the native window procedure
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    private void Shutdown()
    {
        foreach (var hook in _hooks) UnhookWinEvent(hook);
        _plates.Dispose();
        _corners.Dispose();
        _gaps.Dispose();
        _watch.Dispose();
        Transitions.RestoreAll();
        if (_replace) StopReplacing();
        DeregisterShellHookWindow(_controller);
        _tracker?.Dispose();
        foreach (var s in _screens) s.Dispose();
        PostQuitMessage(0);
    }

    private void ShellEvent(int code, nint hwnd)
    {
        if (code == HSHELL_FLASH && _entries.FirstOrDefault(e => e.Windows.Contains(hwnd)) is { } entry)
            foreach (var s in _screens) s.Bounce(entry.Key, 1); // the app wants attention
        _tracker?.Refresh();
        QueueFullScreenCheck();
    }

    /// <summary>
    /// Windows asks where a window shrinks to or grows from. Explorer has already filled in
    /// its taskbar button; this puts the dock icon there instead. The desktop waits for the
    /// answer, so it must be quick.
    /// </summary>
    private bool AnswerMinRect(nint info)
    {
        nint hwnd = Marshal.ReadIntPtr(info);
        if (ScreenOf(hwnd) is not { Blocked: false } s || s.Engine.IconOf(hwnd) is not { } r) return false;
        // The rectangle is stored as four 16-bit numbers.
        int at = IntPtr.Size;
        foreach (int v in new[] { r.Left, r.Top, r.Right, r.Bottom }) { Marshal.WriteInt16(info, at, (short)v); at += 2; }
        return true;
    }

    private static string WindowClass(nint h)
    {
        var sb = new StringBuilder(64);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    // ---- Actions ----

    public void Click(DockScreen screen, DockEntry e)
    {
        switch (e.Kind)
        {
            case EntryKind.Start: WinKey(); return;
            case EntryKind.Status: screen.ToggleControls(); return;
            case EntryKind.Clock: screen.ToggleCalendar(); return;
            case EntryKind.Taskbar: TogglePeek(); return;
            case EntryKind.RecycleBin: Shell.Open("explorer.exe", "shell:RecycleBinFolder"); return;
        }

        var windows = e.Windows.Where(IsWindow).ToList();
        if (windows.Count == 0) { OpenNew(screen, e); return; }

        nint front = GetForegroundWindow();
        // Windows can report a window as in front even after it was minimized.
        if (!windows.Contains(front) || IsIconic(front)) Activate(windows[0]);
        else if (windows.Count == 1) Minimize(front);
        else ShowMenu(screen, e, windowsOnly: true);
    }

    /// <summary>Presses the Windows key, alone or with another key.</summary>
    public static void WinKey(int key = 0)
    {
        keybd_event(0x5B, 0, 0, 0);
        if (key != 0)
        {
            keybd_event((byte)key, 0, 0, 0);
            keybd_event((byte)key, 0, 2, 0);
        }
        keybd_event(0x5B, 0, 2 /* KEYUP */, 0);
    }

    /// <summary>Minimizes a window into its icon on its own screen.</summary>
    private void Minimize(nint h)
    {
        if (ScreenOf(h)?.Engine is not { } engine) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            bool ready = engine.ArmGenie(h);
            for (int i = 0; ready && i < 40 && !engine.GenieReady(h); i++) Thread.Sleep(4);
            ready = ready && engine.GenieReady(h);
            if (ready)
            {
                engine.HoldGenie(h);
                Thread.Sleep(24); // the picture is on screen before the window goes
            }
            else engine.DisarmGenie(h);
            ShowWindowAsync(h, 6 /* SW_MINIMIZE */);
            Thread.Sleep(700);
            if (!IsIconic(h)) engine.DisarmGenie(h); // the app refused
        });
    }

    /// <summary>The picture is in place, so bring the window itself back underneath it.</summary>
    public void ShowRealWindow(nint h)
    {
        Transitions.Set(h, true);
        ShowWindowAsync(h, 9 /* SW_RESTORE */);
        SetForegroundWindow(h);
    }

    private void Activate(nint h)
    {
        if (IsIconic(h))
        {
            // It comes back out of the dock it went into, whichever dock was clicked.
            foreach (var s in _screens)
                if (s.Engine.GenieOf(h) is GenieState.Stored or GenieState.Minimizing or GenieState.Restoring)
                {
                    s.Engine.ToggleGenie(h);
                    return;
                }
            ShowWindowAsync(h, 9 /* SW_RESTORE */);
        }
        nint popup = GetLastActivePopup(h);
        SetForegroundWindow(popup != 0 && IsWindowVisible(popup) ? popup : h);
    }

    public void OpenNew(DockScreen screen, DockEntry e)
    {
        if (e.Kind != EntryKind.App || _tracker?.LaunchPath(e.Key) is not { Length: > 0 } path) return;
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) Shell.Open("explorer.exe", path);
        else Shell.Open(path);
        screen.Bounce(e.Key, e.Windows.Count == 0 ? 12 : 1);
    }

    public void ShowMenu(DockScreen screen, DockEntry? e, bool windowsOnly = false)
    {
        nint menu = CreatePopupMenu();
        var windows = e?.Windows.Where(IsWindow).ToList() ?? [];
        if (e is { Kind: EntryKind.App })
        {
            for (int i = 0; i < windows.Count && i < 20; i++)
            {
                var sb = new StringBuilder(80);
                GetWindowTextW(windows[i], sb, sb.Capacity);
                AppendMenuW(menu, MF_STRING | (windows[i] == GetForegroundWindow() ? MF_CHECKED : 0), CmdWindow + i, sb.ToString().Replace("&", "&&"));
            }
            if (!windowsOnly)
            {
                if (windows.Count > 0) AppendMenuW(menu, MF_SEPARATOR, 0, null);
                AppendMenuW(menu, MF_STRING, CmdNew, windows.Count > 0 ? "New window" : "Open");
                AppendMenuW(menu, MF_STRING, e.Pinned ? CmdUnpin : CmdPin, e.Pinned ? "Remove from dock" : "Keep in dock");
                if (windows.Count > 0)
                {
                    AppendMenuW(menu, MF_SEPARATOR, 0, null);
                    AppendMenuW(menu, MF_STRING, CmdClose, windows.Count > 1 ? "Close all windows" : "Close window");
                }
            }
        }
        else
        {
            if (e is { Kind: EntryKind.RecycleBin })
            {
                AppendMenuW(menu, MF_STRING, CmdOpen, "Open");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
            }
            if (e is { Kind: EntryKind.Clock })
            {
                AppendMenuW(menu, MF_STRING, CmdNotes, "Windows notifications and calendar");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
            }
            if (e is { Kind: EntryKind.Status })
            {
                AppendMenuW(menu, MF_STRING, CmdQuick, "Windows quick settings");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
            }
            if (_replace) AppendMenuW(menu, MF_STRING, CmdAutoHide, _settings.AutoHide ? "Turn hiding off" : "Turn hiding on");
            if (_replace) AppendMenuW(menu, MF_STRING, CmdPeek, "Show the Windows taskbar for a moment\tCtrl+Alt+T");
            AppendMenuW(menu, MF_STRING, CmdSettings, "Dock settings…");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CmdQuit, "Quit Liquid Dock");
        }

        GetCursorPos(out var pt);
        SetForegroundWindow(screen.Input); // so the menu closes when you click elsewhere
        int top = screen.Window.Bottom - (int)((_style.PanelHeight + _style.BottomGap + 14) * _style.K * screen.Info.Scale);
        screen.MenuOpen = true;
        int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_BOTTOMALIGN, pt.X, Math.Min(pt.Y, top), 0, screen.Input, 0);
        screen.MenuOpen = false;
        DestroyMenu(menu);

        switch (cmd)
        {
            case >= CmdWindow: Activate(windows[cmd - CmdWindow]); break;
            case CmdNew: OpenNew(screen, e!); break;
            case CmdPin: _tracker?.Pin(e!.Key); break;
            case CmdUnpin: _tracker?.Unpin(e!.Key); break;
            case CmdClose: foreach (var h in windows) PostMessageW(h, WM_CLOSE, 0, 0); break;
            case CmdOpen: Click(screen, e!); break;
            case CmdAutoHide: Change(s => s.AutoHide = !s.AutoHide); break;
            case CmdSettings: ShowSettings(); break;
            case CmdPeek: TogglePeek(); break;
            case CmdQuick: WinKey('A'); break;
            case CmdNotes: WinKey('N'); break;
            case CmdQuit: DestroyWindow(_controller); break;
        }
    }

    public void Quit() => RunOnUi(() => DestroyWindow(_controller));

    public static void Run()
    {
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }
}
