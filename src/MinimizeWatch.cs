using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// Notices when the pointer reaches a window's minimize button, when it is pressed, and
/// when windows minimize or come back. Runs on its own thread so it reacts at once.
/// It only looks from outside; nothing is put into other programs.
/// </summary>
internal sealed class MinimizeWatch : IDisposable
{
    private const int HTCLIENT_ = 1, HTCAPTION_ = 2, HTTRANSPARENT_ = -1, HTMINBUTTON = 8;

    private readonly Thread _thread;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private WinEventProc? _proc;
    private uint _threadId;

    private POINT _lastPoint;
    private bool _lastDown;
    private nint _armed, _pressed, _onOtherButton;
    private long _leftAt;

    /// <summary>The pointer is on the minimize button. Returns false to ignore this window.</summary>
    public Func<nint, bool>? Arm;
    public event Action<nint>? Disarm, Press, Minimizing, Restored;

    public MinimizeWatch()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Minimize watch", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            _threadId = GetCurrentThreadId();
            _proc = (_, ev, h, obj, _, _, _) =>
            {
                if (obj != 0) return;
                if (ev == 0x0016) { if (h == _pressed) _pressed = 0; if (h == _armed) _armed = 0; Minimizing?.Invoke(h); }
                else if (ev == 0x0017) Restored?.Invoke(h);
            };
            nint hook = SetWinEventHook(0x0016, 0x0017, 0, _proc, 0, 0, 2);
            nint timer = SetTimer(0, 0, 12, 0);
            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                if (msg.message == WM_TIMER) Tick();
                DispatchMessageW(ref msg);
            }
            KillTimer(0, timer);
            UnhookWinEvent(hook);
        }
        catch (Exception e) { Program.LogError(e); }
    }

    private void Tick()
    {
        GetCursorPos(out var pt);
        bool down = GetAsyncKeyState(1 /* VK_LBUTTON */) < 0;
        bool moved = pt.X != _lastPoint.X || pt.Y != _lastPoint.Y;
        bool clicked = down && !_lastDown;
        if (!moved && down == _lastDown && _armed == 0) return;
        _lastPoint = pt;
        _lastDown = down;

        if (_pressed != 0)
        {
            // Held down: wait to see whether it really minimizes.
            if (down) return;
            _pressed = 0;
            _leftAt = Environment.TickCount64;
            return;
        }

        nint over = moved || clicked ? MinimizeButtonAt(pt) : _armed;
        if (moved || clicked)
        {
            if (over != 0 && over != _armed && !down)
            {
                Release();
                if (Arm?.Invoke(over) == true) _armed = over;
            }
            if (over == 0 && _onOtherButton == _armed) Release(); // straight to maximize or close: their own animation must work
            if (over == _armed) _leftAt = 0;
            else if (_leftAt == 0) _leftAt = Environment.TickCount64;
            if (clicked && over != 0 && over == _armed)
            {
                _pressed = over;
                Press?.Invoke(over);
            }
        }
        if (_armed != 0 && _leftAt != 0 && Environment.TickCount64 - _leftAt > 260) Release();
    }

    private void Release()
    {
        if (_armed == 0) return;
        nint h = _armed;
        _armed = 0;
        _leftAt = 0;
        Disarm?.Invoke(h);
    }

    /// <summary>The window whose minimize button is at this point, or 0.</summary>
    private nint MinimizeButtonAt(POINT pt)
    {
        _onOtherButton = 0;
        nint child = WindowFromPoint(pt);
        nint root = GetAncestor(child, 2 /* GA_ROOT */);
        if (root == 0) return 0;
        if (DwmGetWindowAttribute(root, 9 /* EXTENDED_FRAME_BOUNDS */, out RECT f, Marshal.SizeOf<RECT>()) != 0) return 0;
        float scale = Math.Max(1, GetDpiForWindow(root) / 96f);
        // Only near the top right corner, so nothing is asked anywhere else.
        float fromRight = (f.Right - pt.X) / scale, fromTop = (pt.Y - f.Top) / scale;
        if (fromRight is < 0 or > 240 || fromTop is < 0 or > 56) return 0;
        GetWindowThreadProcessId(root, out uint pid);
        if (pid == _ownPid) return 0;

        _onOtherButton = root;
        int hit = HitTest(root, pt);
        if (hit == HTMINBUTTON) return root;
        if (child != root && HitTest(child, pt) == HTMINBUTTON) return root;
        if (hit is not (HTCLIENT_ or HTCAPTION_ or HTTRANSPARENT_)) return 0; // another button, or an edge
        if (((uint)GetWindowLongPtrW(root, GWL_STYLE) & WS_MINIMIZEBOX) == 0) return 0;

        // Classic windows and File Explorer don't say which button it is, but Windows
        // knows where the strip of three buttons sits; minimize is the first.
        if (DwmGetWindowAttribute(root, 5 /* CAPTION_BUTTON_BOUNDS */, out RECT c, Marshal.SizeOf<RECT>()) == 0 && c.Right - c.Left > 60 &&
            GetWindowRect(root, out var w))
        {
            int left = w.Left + c.Left, third = (c.Right - c.Left) / 3;
            return pt.X >= left && pt.X < left + third && pt.Y < w.Top + c.Bottom ? root : 0;
        }
        return hit == HTCLIENT_ && fromRight is >= 93 and < 139 && fromTop < 34 ? root : 0;
    }

    private static int HitTest(nint h, POINT pt)
    {
        nint packed = (nint)(((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF));
        return SendMessageTimeoutW(h, WM_NCHITTEST, 0, packed, 0x2 /* ABORTIFHUNG */, 25, out nint result) == 0 ? 0 : (int)result;
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessageW(_threadId, 0x12 /* WM_QUIT */, 0, 0);
        _thread.Join(500);
    }

    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
}
