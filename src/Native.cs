using System.Drawing;
using System.Runtime.InteropServices;

namespace LiquidDock;

internal sealed record ScreenInfo(nint Handle, Rectangle Bounds, Rectangle Work, float Scale, bool Primary);

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    public const uint WS_POPUP = 0x80000000;
    public const uint WS_CAPTION = 0xC00000, WS_THICKFRAME = 0x40000, WS_MINIMIZEBOX = 0x20000;
    public const uint WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_LAYERED = 0x80000,
        WS_EX_NOREDIRECTIONBITMAP = 0x200000, WS_EX_NOACTIVATE = 0x8000000;
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, DWMWA_CLOAKED = 14;
    public const uint GW_OWNER = 4;
    public const int HSHELL_GETMINRECT = 5;

    public const uint WM_DESTROY = 0x2, WM_PAINT = 0xF, WM_ERASEBKGND = 0x14, WM_SETTINGCHANGE = 0x1A, WM_MOUSEACTIVATE = 0x21,
        WM_DISPLAYCHANGE = 0x7E, WM_NCHITTEST = 0x84, WM_ENDSESSION = 0x16, WM_TIMER = 0x113, WM_HOTKEY = 0x312, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_MBUTTONUP = 0x208, WM_MOUSELEAVE = 0x2A3, WM_CLOSE = 0x10,
        WM_RBUTTONUP = 0x205, WM_CAPTURECHANGED = 0x215, WM_DPICHANGED = 0x2E0, WM_APP = 0x8000;

    public const int MA_NOACTIVATE = 3, HTCLIENT = 1, HTTRANSPARENT = -1;
    public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_HIDEWINDOW = 0x80, SWP_SHOWWINDOW = 0x40;
    public const int HSHELL_WINDOWACTIVATED = 4, HSHELL_FLASH = 0x8006;
    public const uint SPI_SETDESKWALLPAPER = 0x14, SPI_SETWORKAREA = 0x2F;
    public const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_SEPARATOR = 0x800;
    public const uint TPM_RETURNCMD = 0x100, TPM_BOTTOMALIGN = 0x20;

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32")] public static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] public static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] public static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport("user32")] public static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] public static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32")] public static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32")] public static extern void PostQuitMessage(int code);
    [DllImport("user32")] public static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] public static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] public static extern bool ReleaseCapture();
    [DllImport("user32")] public static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32")] public static extern nint LoadCursorW(nint inst, nint id);
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] public static extern nint CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool AppendMenuW(nint menu, uint flags, nint id, string? text);
    [DllImport("user32")] public static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32")] public static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] public static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32")] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO mi);
    [DllImport("shcore")] public static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32")] public static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);

    [DllImport("combase", CharSet = CharSet.Unicode)] public static extern int WindowsCreateString(string s, int len, out nint hstring);
    [DllImport("combase")] public static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase")] public static extern int RoGetActivationFactory(nint classId, ref Guid iid, out nint factory);
    [DllImport("d3d11")] public static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [DllImport("user32")] public static extern nint MonitorFromWindow(nint hwnd, uint flags);
    private delegate bool MonitorProc(nint monitor, nint dc, ref RECT r, nint l);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorProc proc, nint l);

    /// <summary>Every screen, the main one first.</summary>
    public static List<ScreenInfo> Screens()
    {
        var list = new List<ScreenInfo>();
        EnumDisplayMonitors(0, 0, (nint h, nint _, ref RECT _, nint _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfoW(h, ref mi);
            GetDpiForMonitor(h, 0, out uint dpi, out _);
            list.Add(new ScreenInfo(h, mi.rcMonitor.ToRectangle(), mi.rcWork.ToRectangle(), dpi / 96f, (mi.dwFlags & 1) != 0));
            return true;
        }, 0);
        return [.. list.OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.X)];
    }

    /// <summary>The primary monitor: handle, bounds, work area and DPI scale.</summary>
    public static (nint Handle, Rectangle Bounds, Rectangle Work, float Scale) PrimaryMonitor()
    {
        nint h = MonitorFromPoint(default, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(h, ref mi);
        GetDpiForMonitor(h, 0, out uint dpi, out _);
        return (h, mi.rcMonitor.ToRectangle(), mi.rcWork.ToRectangle(), dpi / 96f);
    }

    [StructLayout(LayoutKind.Sequential)] public struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int r0, r1, r2, r3, r4, r5, r6, r7;
    }

    public delegate bool EnumWindowsProc(nint hwnd, nint l);

    [DllImport("user32")] public static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32")] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32")] public static extern nint SetTimer(nint hwnd, nint id, uint ms, nint proc);
    [DllImport("user32")] public static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("user32")] public static extern nint WindowFromPoint(POINT pt);
    [DllImport("user32")] public static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern nint FindWindowW(string cls, string? title);
    [DllImport("user32")] public static extern bool EnumWindows(EnumWindowsProc proc, nint l);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] public static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] public static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] public static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(nint hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(nint hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32")] public static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32")] public static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] public static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] public static extern nint GetDesktopWindow();
    [DllImport("user32")] public static extern nint GetLastActivePopup(nint hwnd);
    [DllImport("user32")] public static extern bool ShowWindowAsync(nint hwnd, int cmd);
    [DllImport("user32")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
    [DllImport("user32")] public static extern bool RegisterShellHookWindow(nint hwnd);
    [DllImport("user32")] public static extern bool DeregisterShellHookWindow(nint hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32")] public static extern void keybd_event(byte vk, byte scan, uint flags, nint extra);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFOEX mi);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODE dm);
    public delegate void WinEventProc(nint hook, uint ev, nint hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32")] public static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32")] public static extern bool UnhookWinEvent(nint hook);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);
    [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("user32")] public static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("kernel32")] public static extern uint WaitForSingleObjectEx(nint handle, uint ms, bool alertable);
    [DllImport("kernel32")] public static extern bool CloseHandle(nint handle);
    [DllImport("avrt", CharSet = CharSet.Unicode)] public static extern nint AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("uxtheme", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);

    /// <summary>Lets menus follow the Windows dark theme. Undocumented, so failure is fine.</summary>
    public static void AllowDarkMenus()
    {
        try { SetPreferredAppMode(1 /* AllowDark */); } catch (EntryPointNotFoundException) { }
    }

    public static double RefreshRate(nint monitor)
    {
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
        var dm = new DEVMODE { dmDeviceName = "", dmFormName = "", dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        bool ok = GetMonitorInfoW(monitor, ref mi) && EnumDisplaySettingsW(mi.szDevice, -1, ref dm);
        return ok && dm.dmDisplayFrequency > 1 ? dm.dmDisplayFrequency : 60;
    }
}
