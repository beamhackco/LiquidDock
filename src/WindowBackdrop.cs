using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ApiInformation = Windows.Foundation.Metadata.ApiInformation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>
/// Live pictures of the windows behind the dock, on the GPU. Only those windows are
/// captured, so a window that isn't changing costs nothing while the dock animates,
/// and the dock itself stays visible in screenshots.
/// </summary>
internal sealed class WindowBackdrop : IDisposable
{
    private const int MaxLayers = 4;

    private readonly ID3D11Device _device;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly Lock _stripLock = new();
    private Rectangle _strip; // screen area the dock can refract
    private readonly Action _wake;
    private readonly AutoResetEvent _scan = new(true);
    private readonly Thread _thread;
    private volatile bool _quit, _scanned;
    private volatile WindowLayer[] _published = [];
    private WindowLayer[] _current = [];

    /// <summary>Windows behind the dock, front to back. Render thread only.</summary>
    public IReadOnlyList<WindowLayer> Layers => _current;
    /// <summary>Every window's picture has arrived. Render thread only.</summary>
    public bool Ready => _scanned && ReferenceEquals(_published, _current) && Array.TrueForAll(_current, l => l.Texture is not null);

    /// <param name="wake">Called on worker threads when something behind the dock may have changed.</param>
    public WindowBackdrop(ID3D11Device device, IDirect3DDevice winrtDevice, Rectangle strip, Action wake)
    {
        (_device, _winrtDevice, _strip, _wake) = (device, winrtDevice, strip, wake);
        _thread = new Thread(Run) { IsBackground = true, Name = "Window watch" };
        _thread.Start();
    }

    /// <summary>The dock changed size.</summary>
    public void SetStrip(Rectangle strip)
    {
        lock (_stripLock) _strip = strip;
        _scan.Set();
    }

    /// <summary>A window moved, opened, closed or changed order.</summary>
    public void WindowsChanged() => _scan.Set();

    /// <summary>Takes new frames. Returns true if anything inside <paramref name="area"/> (screen px) changed.</summary>
    public bool Update(Rectangle area)
    {
        bool changed = false;
        var next = _published;
        if (!ReferenceEquals(next, _current))
        {
            foreach (var old in _current)
                if (Array.IndexOf(next, old) < 0) old.Dispose(); // only here, so it is never in use
            _current = next;
            changed = true;
        }
        foreach (var layer in _current) changed |= layer.Update(_device, _winrtDevice, area);
        return changed;
    }

    private void Run()
    {
        try
        {
            while (!_quit)
            {
                Scan();
                _scanned = true;
                _scan.WaitOne(2000); // events do the work; the timeout only catches what they miss
                if (!_quit) Thread.Sleep(6); // one scan per burst of events
            }
        }
        catch (Exception e) { Program.LogError(e); }
    }

    private void Scan()
    {
        Rectangle strip;
        lock (_stripLock) strip = _strip;
        var wanted = new List<(nint Hwnd, Rectangle Rect)>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h) || !IsRefractable(h)) return true;
            if (DwmGetWindowAttribute(h, 9 /* EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) != 0) return true;
            var rect = r.ToRectangle();
            if (!rect.IntersectsWith(strip)) return true;
            wanted.Add((h, rect));
            return wanted.Count < MaxLayers && !rect.Contains(strip); // nothing shows through a window that covers it all
        }, 0);

        var old = _published;
        bool changed = wanted.Count != old.Length;
        var list = new List<WindowLayer>(wanted.Count);
        for (int i = 0; i < wanted.Count; i++)
        {
            var (h, rect) = wanted[i];
            var layer = Array.Find(old, l => l.Hwnd == h && !l.Closed);
            if (layer is null)
            {
                layer = WindowLayer.TryCreate(h, _winrtDevice, _wake);
                if (layer is null) continue;
            }
            if (layer.Rect != rect) { layer.Rect = rect; changed = true; }
            if (i >= old.Length || old[i] != layer) changed = true;
            list.Add(layer);
        }
        if (!changed) return;
        _published = [.. list];
        _wake();
    }

    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    private static bool IsRefractable(nint h)
    {
        uint ex = (uint)GetWindowLongPtrW(h, GWL_EXSTYLE);
        if ((ex & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return false; // overlays, often invisible
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == OwnPid) return false;
        var sb = new StringBuilder(64);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "#32768" or "tooltips_class32"
            or "XamlExplorerHostIslandWindow" or "Windows.UI.Core.CoreWindow" or "TopLevelWindowForOverflowXamlIsland");
    }

    public void Dispose()
    {
        _quit = true;
        _scan.Set();
        _thread.Join(2000);
        foreach (var l in _current.Union(_published)) l.Dispose();
    }
}

/// <summary>One captured window.</summary>
internal sealed class WindowLayer : IDisposable
{
    private static readonly bool HasDirtyRegions = ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.Direct3D11CaptureFrame", "DirtyRegions");
    private static readonly bool HasInterval = ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval");

    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private Windows.Graphics.SizeInt32 _poolSize;
    private Direct3D11CaptureFrame? _frame;
    private int _pending;
    private volatile bool _closed;
    private bool _disposed;

    public nint Hwnd { get; }
    /// <summary>Where the window is on screen.</summary>
    public Rectangle Rect { get; set; }
    public bool Closed => _closed;
    /// <summary>Null until the first frame arrives.</summary>
    public ID3D11ShaderResourceView? Texture { get; private set; }
    /// <summary>Part of the texture that holds the window, as a fraction.</summary>
    public SizeF Used { get; private set; }

    private WindowLayer(nint hwnd, GraphicsCaptureItem item, IDirect3DDevice device, Action wake)
    {
        (Hwnd, _item, _poolSize) = (hwnd, item, item.Size);
        _item.Closed += (_, _) => _closed = true;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += (_, _) => { Interlocked.Increment(ref _pending); wake(); };
        _session = _pool.CreateCaptureSession(item);
        _session.IsCursorCaptureEnabled = false;
        try { _session.IsBorderRequired = false; }
        catch (UnauthorizedAccessException) { } // Windows then shows its yellow capture border
        // 60 updates a second look the same through blurred glass as 144.
        if (HasInterval) _session.MinUpdateInterval = TimeSpan.FromMilliseconds(16);
        _session.StartCapture();
    }

    /// <summary>The GPU device in the form Windows' capture needs.</summary>
    public static IDirect3DDevice WrapDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint abi));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(abi); }
        finally { Marshal.Release(abi); }
    }

    public static WindowLayer? TryCreate(nint hwnd, IDirect3DDevice device, Action wake)
    {
        try
        {
            var item = ItemFor(hwnd);
            return item.Size.Width < 1 || item.Size.Height < 1 ? null : new WindowLayer(hwnd, item, device, wake);
        }
        catch (Exception e) when (e is COMException or ArgumentException or UnauthorizedAccessException or InvalidCastException)
        {
            return null; // closing, or a window Windows doesn't allow to be captured
        }
    }

    /// <summary>Takes the newest frame. Returns true if it changed inside <paramref name="area"/> (screen px).</summary>
    public bool Update(ID3D11Device device, IDirect3DDevice winrtDevice, Rectangle area)
    {
        if (Interlocked.Exchange(ref _pending, 0) == 0 || _closed) return false;
        bool changed = false;
        while (_pool.TryGetNextFrame() is { } frame)
        {
            changed |= Texture is null || Touches(frame, area);
            Texture?.Dispose();
            _frame?.Dispose();
            _frame = frame;

            var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            var iid = typeof(ID3D11Texture2D).GUID;
            Marshal.ThrowExceptionForHR(access.GetInterface(ref iid, out nint ptr));
            using var tex = new ID3D11Texture2D(ptr);
            Texture = device.CreateShaderResourceView(tex);

            var size = frame.ContentSize;
            Used = new SizeF((float)Math.Min(size.Width, _poolSize.Width) / _poolSize.Width, (float)Math.Min(size.Height, _poolSize.Height) / _poolSize.Height);
            if (size != _poolSize && size.Width > 0 && size.Height > 0)
            {
                _poolSize = size;
                _pool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                changed = true;
                break;
            }
        }
        return changed;
    }

    private bool Touches(Direct3D11CaptureFrame frame, Rectangle area)
    {
        if (!HasDirtyRegions) return true;
        var regions = frame.DirtyRegions;
        if (regions.Count == 0) return true;
        area.Offset(-Rect.X, -Rect.Y);
        foreach (var r in regions)
            if (area.IntersectsWith(new Rectangle(r.X, r.Y, r.Width, r.Height))) return true;
        return false;
    }

    private static GraphicsCaptureItem ItemFor(nint hwnd)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(cls, cls.Length, out nint name));
        try
        {
            var iid = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref iid, out nint factory));
            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory);
                var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
                Marshal.ThrowExceptionForHR(interop.CreateForWindow(hwnd, ref itemIid, out nint abi));
                try { return GraphicsCaptureItem.FromAbi(abi); }
                finally { Marshal.Release(abi); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(name); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
        _pool.Dispose();
        Texture?.Dispose();
        _frame?.Dispose();
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(nint window, ref Guid iid, out nint result);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out nint p);
    }
}
