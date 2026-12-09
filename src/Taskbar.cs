using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>The Windows taskbars, one per screen. Hidden ones keep running.</summary>
internal static class Taskbar
{
    /// <summary>Every taskbar and the screen it is on.</summary>
    public static List<(nint Hwnd, nint Monitor)> All()
    {
        var list = new List<(nint, nint)>();
        if (FindWindowW("Shell_TrayWnd", null) is var main and not 0) list.Add((main, MonitorFromWindow(main, 2)));
        nint other = 0;
        while ((other = FindWindowExW(0, other, "Shell_SecondaryTrayWnd", null)) != 0) list.Add((other, MonitorFromWindow(other, 2)));
        return list;
    }

    // Async, so a busy Explorer can't block the dock.
    public static void Hide(nint bar) => ShowWindowAsync(bar, 0 /* SW_HIDE */);
    public static void Show(nint bar) => ShowWindowAsync(bar, 8 /* SW_SHOWNA */);

    public static void ShowAll()
    {
        foreach (var (bar, _) in All()) Show(bar);
    }

    /// <summary>
    /// Windows' own auto-hide setting. While it is on, hidden taskbars keep no space, so an
    /// auto-hiding dock can leave the whole screen to the windows.
    /// </summary>
    public static bool AutoHide
    {
        get => ((long)ReservedSpace.Send(4 /* GETSTATE */, 0, 0) & 1) != 0;
        set => ReservedSpace.Send(10 /* SETSTATE */, FindWindowW("Shell_TrayWnd", null), value ? 1 : 0);
    }

    /// <summary>Puts Windows' setting back to what it was before the dock changed it.</summary>
    public static void RestoreAutoHide(Settings? s)
    {
        if (s?.WindowsAutoHideBefore is not { } before) return;
        AutoHide = before;
        s.WindowsAutoHideBefore = null;
        s.Save();
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string cls, string? title);
}

/// <summary>In the order Windows numbers them.</summary>
internal enum ScreenEdge { Left, Top, Right, Bottom }

/// <summary>
/// Reserves room for the dock so maximized windows stop above it. Windows releases it
/// by itself if the dock's process dies.
/// </summary>
internal sealed class ReservedSpace(nint hwnd, uint callback, ScreenEdge edge)
{
    public const int PosChanged = 1, FullScreenApp = 2;

    private bool _registered;
    private RECT _set;

    public bool Active => _registered;

    /// <summary>Bottom edge only: keeps this much above the bottom of the screen, counting what a hidden taskbar holds.</summary>
    public void Apply(Rectangle screen, int total) => Set(screen, total, (ref RECT r) => r.Top = Math.Min(screen.Bottom - total, r.Bottom));

    /// <summary>Keeps a strip of this thickness, inside whatever else is at that edge.</summary>
    public void Add(Rectangle screen, int thickness) => Set(screen, thickness, (ref RECT r) =>
    {
        switch (edge)
        {
            case ScreenEdge.Left: r.Right = r.Left + thickness; break;
            case ScreenEdge.Top: r.Bottom = r.Top + thickness; break;
            case ScreenEdge.Right: r.Left = r.Right - thickness; break;
            default: r.Top = r.Bottom - thickness; break;
        }
    });

    private delegate void Adjust(ref RECT r);

    private void Set(Rectangle screen, int thickness, Adjust adjust)
    {
        var d = Data();
        if (!_registered)
        {
            d.uCallbackMessage = callback;
            _registered = SHAppBarMessage(0 /* NEW */, ref d) != 0;
            _set = default;
        }
        d.uEdge = (uint)edge;
        d.rc = new RECT { Left = screen.Left, Top = screen.Top, Right = screen.Right, Bottom = screen.Bottom };
        switch (edge)
        {
            case ScreenEdge.Left: d.rc.Right = d.rc.Left + thickness; break;
            case ScreenEdge.Top: d.rc.Bottom = d.rc.Top + thickness; break;
            case ScreenEdge.Right: d.rc.Left = d.rc.Right - thickness; break;
            default: d.rc.Top = d.rc.Bottom - thickness; break;
        }
        SHAppBarMessage(2 /* QUERYPOS */, ref d);
        adjust(ref d.rc);
        // Setting it tells every other strip, so only when something really changed.
        if (d.rc.Left == _set.Left && d.rc.Top == _set.Top && d.rc.Right == _set.Right && d.rc.Bottom == _set.Bottom) return;
        _set = d.rc;
        SHAppBarMessage(3 /* SETPOS */, ref d);
    }

    /// <summary>Explorer restarted and forgot about us.</summary>
    public void Forget() => _registered = false;

    public void Release()
    {
        if (!_registered) return;
        _registered = false;
        var d = Data();
        SHAppBarMessage(1 /* REMOVE */, ref d);
    }

    /// <summary>Sends a message about the taskbar itself.</summary>
    public static nint Send(uint message, nint bar, nint value)
    {
        var d = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = bar, lParam = value };
        return SHAppBarMessage(message, ref d);
    }

    private APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = hwnd };

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public nint hWnd;
        public uint uCallbackMessage, uEdge;
        public RECT rc;
        public nint lParam;
    }

    [DllImport("shell32")] private static extern nint SHAppBarMessage(uint msg, ref APPBARDATA data);
}

/// <summary>
/// A second tiny process that brings the taskbar back if the dock dies for any reason.
/// It runs under its own name, so ending the dock by name doesn't end it too.
/// </summary>
internal sealed class Watchdog : IDisposable
{
    public const string DockMutex = "LiquidDock.SingleInstance";

    private Process? _process;
    private volatile bool _stopped;
    private int _restarts;

    public void Start()
    {
        _stopped = false;
        if (_process is { HasExited: false }) return;
        // The same file under another name, so ending the dock by name doesn't end both.
        string self = Environment.ProcessPath!;
        string guard = Path.Combine(Path.GetDirectoryName(self)!, "LiquidDockGuard.exe");
        try { if (File.Exists(guard) && File.GetLastWriteTimeUtc(guard) != File.GetLastWriteTimeUtc(self)) File.Delete(guard); } // from an older version
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!File.Exists(guard)) CreateHardLinkW(guard, self, 0);
        string exe = File.Exists(guard) ? guard : self;
        _process = Process.Start(new ProcessStartInfo(exe, $"--watchdog {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true });
        if (_process is null) return;
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => { if (!_stopped && _restarts++ < 5) Start(); };
    }

    public void Dispose()
    {
        _stopped = true;
        try { _process?.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process?.Dispose();
        _process = null;
    }

    /// <summary>The watchdog process itself.</summary>
    public static int Run(int dockPid)
    {
        nint dock = OpenProcess(0x00100000 /* SYNCHRONIZE */, false, (uint)dockPid);
        if (dock != 0) WaitForSingleObjectEx(dock, 0xFFFFFFFF, false);
        Thread.Sleep(150);
        // A new dock may already have taken over.
        if (Mutex.TryOpenExisting(DockMutex, out var other)) { other.Dispose(); return 0; }
        Taskbar.RestoreAutoHide(Settings.Read());
        for (int i = 0; i < 20; i++) // Explorer may be restarting as well
        {
            Taskbar.ShowAll();
            Thread.Sleep(250);
            if (Taskbar.All() is { Count: > 0 } bars && bars.TrueForAll(b => IsWindowVisible(b.Hwnd))) break;
        }
        return 0;
    }

    [DllImport("kernel32")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool CreateHardLinkW(string link, string file, nint security);
}
