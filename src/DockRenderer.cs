using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;

namespace LiquidDock;

/// <summary>Draws the dock. Owns the D3D device and, for a window, its swap chain.</summary>
internal sealed class DockRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        public Vector4 SrcRect;
        public Vector2 BlurDir; public float BlurSigma, Pad;
        public Vector2 WinSize, BlurSize;
        public float Scale, CornerPower, Bevel, Thickness;
        public float Dome, Dispersion, TintMul, TintAdd;
        public float RimTop, RimBottom, RimSide, ShadowAlpha;
        public float ShadowSigma, ShadowDrop; public Vector2 PanelX;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Quad
    {
        public Vector4 Rect;
        public Vector2 Center, HalfSize;
        public float Radius, Alpha, ParamA, ParamB;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenieParams { public Vector4 Win, Icon, Shape, Map, Rect, Used; }

    private GlassStyle _style;
    private float _k = 1;
    private readonly Size _win;
    private readonly float _scale;
    private readonly ID3D11DeviceContext _ctx;
    private readonly ID3D11VertexShader _vsFull, _vsQuad, _vsGenie;
    private readonly ID3D11PixelShader _psCrop, _psLayer, _psBlur, _psGlass, _psIcon, _psDot, _psSeparator, _psLabel, _psGenie;
    private readonly ID3D11Buffer _frameBuffer, _quadBuffer, _genieBuffer;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11BlendState _blend;
    private readonly ID3D11Texture2D _texA, _texB;
    private readonly ID3D11RenderTargetView _rtvA, _rtvB;
    private readonly ID3D11ShaderResourceView _srvA, _srvB;
    private readonly int _pad;
    private readonly Size _blurArea, _blurTex;

    private readonly Dictionary<object, ID3D11ShaderResourceView> _images = [];
    private readonly HashSet<object> _liveImages = [];

    private bool _blurValid;
    private Rectangle _blurRegion;
    private readonly ID3D11RasterizerState _scissor;
    private int _presented;
    private Point _blurOrigin;
    private Rectangle _drawn, _lastDrawn;

    // One frame in the queue keeps the pointer lag lowest; a second one measured no smoother.
    private const int Latency = 1, Buffers = 2;

    private IDXGISwapChain2? _swap;
    private nint _frameWaitable;
    private readonly IDXGIOutput? _output;

    /// <summary>
    /// Wait for the screen's own refresh. Needed on a screen that is slower than another
    /// one, because Windows hands out frames at the fastest screen's rate.
    /// </summary>
    public bool OwnRefresh { get; init; }
    private ID3D11RenderTargetView? _swapRtv;
    private IDCompositionDevice? _dcomp;
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _visual;
    private ID3D11Texture2D? _wallpaperTex;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context => _ctx;
    public GlassStyle Style { set { _style = value; _blurValid = false; } }
    /// <summary>Windows flowing in or out; the glass refracts them too.</summary>
    public IReadOnlyList<Genie> Genies { get; set; } = [];
    public string AdapterName { get; }

    /// <summary>Windows drawn over the wallpaper behind the glass, front to back.</summary>
    public IReadOnlyList<WindowLayer> Layers { get; set; } = [];
    /// <summary>Top left of the wallpaper on screen.</summary>
    public Point MonitorOrigin { get; set; }
    private ID3D11ShaderResourceView? _wallpaper;
    private Size _wallpaperSize;

    /// <summary>What the control center draws with, so nothing is made twice.</summary>
    internal sealed record Kit(ID3D11VertexShader Full, ID3D11VertexShader Quad, ID3D11PixelShader Crop, ID3D11PixelShader Layer, ID3D11PixelShader Blur,
        ID3D11SamplerState Sampler, ID3D11BlendState Blend);
    internal Kit Shared => new(_vsFull, _vsQuad, _psCrop, _psLayer, _psBlur, _sampler, _blend);
    internal (ID3D11ShaderResourceView? View, Size Size) Wallpaper => (_wallpaper, _wallpaperSize);

    public DockRenderer(GlassStyle style, Size windowPx, float scale, nint monitor)
    {
        _style = style; _win = windowPx; _scale = scale;

        using (var adapter = PickAdapter(monitor, out _output))
        {
            AdapterName = adapter.Description1.Description;
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, null!,
                out ID3D11Device device, out ID3D11DeviceContext ctx).CheckError();
            Device = device; _ctx = ctx;
        }

        string hlsl = LoadShader();
        _vsFull = Device.CreateVertexShader(Compile(hlsl, "VS_Full", "vs_5_0"));
        _vsQuad = Device.CreateVertexShader(Compile(hlsl, "VS_Quad", "vs_5_0"));
        _psCrop = Device.CreatePixelShader(Compile(hlsl, "PS_Crop", "ps_5_0"));
        _psLayer = Device.CreatePixelShader(Compile(hlsl, "PS_Layer", "ps_5_0"));
        _psBlur = Device.CreatePixelShader(Compile(hlsl, "PS_Blur", "ps_5_0"));
        _psGlass = Device.CreatePixelShader(Compile(hlsl, "PS_Glass", "ps_5_0"));
        _psIcon = Device.CreatePixelShader(Compile(hlsl, "PS_Icon", "ps_5_0"));
        _psDot = Device.CreatePixelShader(Compile(hlsl, "PS_Dot", "ps_5_0"));
        _psSeparator = Device.CreatePixelShader(Compile(hlsl, "PS_Separator", "ps_5_0"));
        _psLabel = Device.CreatePixelShader(Compile(hlsl, "PS_Label", "ps_5_0"));
        _vsGenie = Device.CreateVertexShader(Compile(hlsl, "VS_Genie", "vs_5_0"));
        _psGenie = Device.CreatePixelShader(Compile(hlsl, "PS_Genie", "ps_5_0"));
        _genieBuffer = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<GenieParams>(), BindFlags.ConstantBuffer));
        _frameBuffer = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Frame>(), BindFlags.ConstantBuffer));
        _quadBuffer = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Quad>(), BindFlags.ConstantBuffer));
        _sampler = Device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        _scissor = Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid) { ScissorEnable = true });
        _blend = Device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));

        // Blurred copy of the backdrop, half size, reaching past the window so
        // refraction never reads outside it.
        _pad = (int)MathF.Ceiling(16 * scale) * 2;
        _blurTex = new Size((_win.Width + 2 * _pad + 1) / 2, (_win.Height + 2 * _pad + 1) / 2);
        _blurArea = new Size(_blurTex.Width * 2, _blurTex.Height * 2);
        (_texA, _rtvA, _srvA) = CreateTarget(_blurTex);
        (_texB, _rtvB, _srvB) = CreateTarget(_blurTex);
    }

    /// <summary>The GPU that drives the dock's monitor, so frames never cross between GPUs.</summary>
    private static IDXGIAdapter1 PickAdapter(nint monitor, out IDXGIOutput? screen)
    {
        screen = null;
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory6>(false);
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter is not null; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output is not null; o++)
            {
                if (output.Description.Monitor == monitor) { screen = output; return adapter; }
                output.Dispose();
            }
            adapter.Dispose();
        }
        return factory.EnumAdapterByGpuPreference<IDXGIAdapter1>(0, GpuPreference.MinimumPower);
    }

    /// <summary>Shows the output in a window, with per-pixel transparency.</summary>
    public void AttachTo(nint hwnd)
    {
        using var dxgi = Device.QueryInterface<IDXGIDevice>();
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        using (var swap1 = factory.CreateSwapChainForComposition(Device, new SwapChainDescription1
        {
            Width = (uint)_win.Width,
            Height = (uint)_win.Height,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = Buffers,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        }, null))
            _swap = swap1.QueryInterface<IDXGISwapChain2>();
        _swap.MaximumFrameLatency = Latency;
        try { using var d1 = Device.QueryInterface<IDXGIDevice1>(); d1.SetGPUThreadPriority(7); }
        catch (SharpGen.Runtime.SharpGenException) { } // not allowed on some systems
        _frameWaitable = _swap.FrameLatencyWaitableObject;
        using (var back = _swap.GetBuffer<ID3D11Texture2D>(0))
            _swapRtv = Device.CreateRenderTargetView(back);

        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgi);
        _dcomp.CreateTargetForHwnd(hwnd, true, out _target!).CheckError();
        _visual = _dcomp.CreateVisual();
        _visual.SetContent(_swap).CheckError();
        _target.SetRoot(_visual).CheckError();
        _dcomp.Commit().CheckError();
    }

    /// <summary>Blocks until the screen is ready for a new frame.</summary>
    public void WaitForFrame()
    {
        nint waitable = _combined ? _overlays[0].Waitable : _frameWaitable;
        if (waitable != 0) Native.WaitForSingleObjectEx(waitable, 250, true);
        _ticket = waitable;
        if (OwnRefresh) _output?.WaitForVBlank();
    }

    public void SetWallpaper(Bitmap bmp)
    {
        _wallpaper?.Dispose();
        _wallpaperTex?.Dispose();
        var data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            _wallpaperTex = Device.CreateTexture2D(
                new Texture2DDescription(Format.B8G8R8X8_UNorm, (uint)bmp.Width, (uint)bmp.Height, 1, 1, BindFlags.ShaderResource, ResourceUsage.Immutable),
                new SubresourceData(data.Scan0, (uint)data.Stride));
        }
        finally { bmp.UnlockBits(data); }
        _wallpaper = Device.CreateShaderResourceView(_wallpaperTex);
        _wallpaperSize = bmp.Size;
        _blurValid = false;
    }

    /// <summary>Draws the next frame. Returns false if the GPU device was lost.</summary>
    public bool Present(DockScene scene, Point windowInBackdrop)
    {
        if (_swap is null || _swapRtv is null) return true;
        try
        {
            // Two surfaces that change every frame cost Windows noticeably more than one.
            // So while a window flows over this screen, the dock is drawn on the overlay
            // too and its own surface rests. Around a switch both show the dock for a
            // moment, so it can't blink.
            bool combine = false;
            if (_overlays.Count > 0)
                foreach (var g in Genies) combine |= g.OnScreen && g.Reach.IntersectsWith(_overlays[0].Screen);
            bool switched = combine != _combined;
            if (switched) (_combined, _restIn) = (combine, 3);

            bool ok = true;
            if (_combined || switched) ok &= PresentCombined(scene, windowInBackdrop);
            if (!_combined) ok &= PresentDock(scene, windowInBackdrop);
            if (_restIn > 0 && --_restIn == 0) ok &= _combined ? EmptyDock() : EmptyOverlay(_overlays[0]);
            for (int i = 1; i < _overlays.Count; i++) ok &= PresentOther(_overlays[i]);
            return ok;
        }
        catch (SharpGen.Runtime.SharpGenException) { return false; }
    }

    /// <summary>False for a few frames after a switch, which must still be drawn.</summary>
    public bool Settled => _restIn == 0;

    private bool _combined;
    private int _restIn;
    private nint _ticket;

    /// <summary>
    /// Every frame uses one ticket of its own surface. Frames shown without one would
    /// leave spare tickets behind, and later frames would come too early.
    /// </summary>
    private void UseTicket(nint waitable)
    {
        if (_ticket == waitable) _ticket = 0;
        else if (waitable != 0) Native.WaitForSingleObjectEx(waitable, 0, false);
    }

    private bool PresentDock(DockScene scene, Point origin)
    {
        Draw(scene, _swapRtv!, origin, Point.Empty, clear: true);
        // Outside these bounds every buffer is empty, so Windows only has to recompose them.
        var dirty = Rectangle.Intersect(Join(_drawn, _lastDrawn), new Rectangle(Point.Empty, _win));
        _lastDrawn = _drawn;
        if (dirty.IsEmpty) dirty = new Rectangle(0, 0, 1, 1);
        UseTicket(_frameWaitable);
        // The first frames must replace each whole buffer.
        if (_presented < Buffers) { _presented++; return _swap!.Present(1, PresentFlags.None).Success; }
        Span<Vortice.RawRect> rects = [Raw(dirty)];
        return _swap!.Present1(1, PresentFlags.None, rects, null, null).Success;
    }

    private bool EmptyDock()
    {
        _ctx.ClearRenderTargetView(_swapRtv!, new Vortice.Mathematics.Color4(0, 0, 0, 0));
        _lastDrawn = Rectangle.Empty;
        _presented = 0; // the other buffer still holds the dock
        UseTicket(_frameWaitable);
        return _swap!.Present(1, PresentFlags.None).Success;
    }

    private static Vortice.RawRect Raw(Rectangle r) => new(r.Left, r.Top, r.Right, r.Bottom);

    /// <summary>Call when the backdrop's pixels changed.</summary>
    public void InvalidateBackdrop() => _blurValid = false;

    /// <summary>Draws without showing, so shaders and code are warm before the first real frame.</summary>
    public void DrawHidden(DockScene scene, Point windowInBackdrop)
    {
        if (_swapRtv is null) return;
        Draw(scene, _swapRtv, windowInBackdrop, Point.Empty, clear: true);
        _ctx.Flush();
    }

    /// <summary>Which refreshes were missed, as reported by the display system.</summary>
    public bool TryGetStatistics(out Vortice.DXGI.FrameStatistics stats)
    {
        stats = default;
        return _swap is not null && _swap.GetFrameStatistics(out stats).Success;
    }

    public uint LastPresentCount => _swap?.LastPresentCount ?? 0;

    /// <summary>Draws to a bitmap, for tests.</summary>
    public Bitmap RenderToBitmap(DockScene scene, Point windowInBackdrop) => ToBitmap(_win, rtv => Draw(scene, rtv, windowInBackdrop, Point.Empty, clear: true));

    /// <summary>Draws anything to a bitmap, for tests.</summary>
    internal Bitmap ToBitmap(Size size, Action<ID3D11RenderTargetView> draw)
    {
        var (tex, rtv, srv) = CreateTarget(size, Format.B8G8R8A8_UNorm);
        using (tex) using (rtv) using (srv)
        {
            draw(rtv);
            using var staging = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)size.Width, (uint)size.Height,
                1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            _ctx.CopyResource(staging, tex);
            var map = _ctx.Map(staging, 0, MapMode.Read);
            try
            {
                using var view = new Bitmap(size.Width, size.Height, (int)map.RowPitch, PixelFormat.Format32bppPArgb, map.DataPointer);
                return new Bitmap(view);
            }
            finally { _ctx.Unmap(staging, 0); }
        }
    }

    /// <summary>Frees textures of icons that left the dock.</summary>
    public void TrimImages(DockScene scene)
    {
        _liveImages.Clear();
        foreach (var i in scene.Items) { _liveImages.Add(i.Entry.Icon); _liveImages.Add(i.Entry.Label); }
        foreach (var key in _images.Keys.Where(k => !_liveImages.Contains(k)).ToList())
        {
            _images[key].Dispose();
            _images.Remove(key);
        }
    }

    /// <param name="origin">The dock window's corner on its screen.</param>
    /// <param name="at">Where in the output to draw.</param>
    private void Draw(DockScene scene, ID3D11RenderTargetView output, Point origin, Point at, bool clear)
    {
        if (_wallpaper is null) return;
        float s = _scale;
        _k = scene.K;
        var f = new Frame
        {
            SrcRect = new Vector4(
                (float)(origin.X - _pad) / _wallpaperSize.Width, (float)(origin.Y - _pad) / _wallpaperSize.Height,
                (float)_blurArea.Width / _wallpaperSize.Width, (float)_blurArea.Height / _wallpaperSize.Height),
            BlurSigma = MathF.Max(0.3f, _style.BlurSigma * s / 2),
            Pad = _pad,
            WinSize = new Vector2(_win.Width, _win.Height),
            BlurSize = new Vector2(_blurArea.Width, _blurArea.Height),
            Scale = s,
            CornerPower = _style.CornerPower,
            Bevel = _style.Bevel * s * _k,
            Thickness = _style.Thickness * s * _k,
            Dome = _style.Dome * s * _k,
            Dispersion = _style.Dispersion,
            TintMul = _style.TintMul,
            TintAdd = _style.TintAdd,
            RimTop = _style.RimTop,
            RimBottom = _style.RimBottom,
            RimSide = _style.RimSide,
            ShadowAlpha = _style.ShadowAlpha,
            ShadowSigma = _style.ShadowSigma * s,
            ShadowDrop = _style.ShadowDrop * s,
            PanelX = new Vector2(scene.Panel.Left, scene.Panel.Right),
        };

        _ctx.PSSetSampler(0, _sampler);
        _ctx.PSSetConstantBuffer(0, _frameBuffer);
        _ctx.PSSetConstantBuffer(1, _quadBuffer);
        _ctx.VSSetConstantBuffer(0, _frameBuffer);
        _ctx.VSSetConstantBuffer(1, _quadBuffer);

        // Only the part that can show through the glass or a label.
        var reach = scene.HoverArea;
        var region = Rectangle.Intersect(new Rectangle(Point.Empty, _blurTex), Rectangle.FromLTRB(
            (int)((reach.Left - 60 * s + _pad) / 2), (int)((reach.Top - 110 * s * _k + _pad) / 2),
            (int)((reach.Right + 60 * s + _pad) / 2) + 1, _blurTex.Height));
        if (!_blurValid || _blurOrigin != origin || !_blurRegion.Contains(region))
        {
            _blurRegion = region;
            _ctx.RSSetState(_scissor);
            _ctx.RSSetScissorRect(region.X, region.Y, region.Width, region.Height);
            _ctx.OMSetBlendState(null);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.VSSetShader(_vsFull);
            BackdropPass(_psCrop, _wallpaper, _rtvA, f);
            if (Layers.Count > 0) DrawLayers(f, origin);
            DrawGenies(_rtvA, _blurTex, new Vector4(MonitorOrigin.X + origin.X - _pad, MonitorOrigin.Y + origin.Y - _pad, _blurArea.Width, _blurArea.Height));
            _ctx.OMSetBlendState(null);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.VSSetShader(_vsFull);
            _ctx.PSSetConstantBuffer(0, _frameBuffer);
            BackdropPass(_psBlur, _srvA, _rtvB, f with { BlurDir = new Vector2(1f / _blurTex.Width, 0) });
            BackdropPass(_psBlur, _srvB, _rtvA, f with { BlurDir = new Vector2(0, 1f / _blurTex.Height) });
            _ctx.RSSetState(null);
            (_blurValid, _blurOrigin) = (true, origin);
        }

        _ctx.PSSetShaderResource(0, null!);
        _ctx.OMSetRenderTargets(output);
        _ctx.RSSetViewport(at.X, at.Y, _win.Width, _win.Height);
        if (clear) _ctx.ClearRenderTargetView(output, new Vortice.Mathematics.Color4(0, 0, 0, 0));
        _ctx.OMSetBlendState(_blend);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.VSSetShader(_vsQuad);
        _ctx.UpdateSubresource(f, _frameBuffer);
        _ctx.PSSetShaderResource(1, _srvA);

        _drawn = Rectangle.Empty;
        DrawShapes(scene);

        _ctx.PSSetShaderResource(0, null!);
        _ctx.PSSetShaderResource(1, null!);
    }

    /// <summary>Draws the captured windows over the wallpaper, back to front.</summary>
    private void DrawLayers(in Frame f, Point origin)
    {
        _ctx.OMSetBlendState(_blend);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.VSSetShader(_vsQuad);
        _ctx.PSSetShader(_psLayer);
        _ctx.UpdateSubresource(f with { WinSize = f.BlurSize }, _frameBuffer);
        for (int i = Layers.Count - 1; i >= 0; i--)
        {
            var layer = Layers[i];
            if (layer.Texture is null) continue;
            var r = layer.Rect;
            _ctx.PSSetShaderResource(0, layer.Texture);
            _ctx.UpdateSubresource(new Quad
            {
                Rect = new Vector4(r.X - MonitorOrigin.X - origin.X + _pad, r.Y - MonitorOrigin.Y - origin.Y + _pad, r.Width, r.Height),
                ParamA = layer.Used.Width,
                ParamB = layer.Used.Height,
            }, _quadBuffer);
            _ctx.Draw(4, 0);
        }
        _ctx.OMSetBlendState(null);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_vsFull);
    }

    /// <summary>Draws every window that is flowing. Map: screen px of the target's corner, and its size.</summary>
    private Rectangle DrawGenies(ID3D11RenderTargetView target, Size targetSize, Vector4 map)
    {
        var drawn = Rectangle.Empty;
        foreach (var g in Genies)
        {
            if (!g.OnScreen || g.Texture is null) continue;
            var shape = new GenieShape(g.Window, g.Icon, g.Progress.Value);
            float half = g.IconSize * 0.36f;
            float l = MathF.Min(g.Window.Left, g.Icon.X - half) - 1, r = MathF.Max(g.Window.Right, g.Icon.X + half) + 1;
            float t = MathF.Min(shape.Top, shape.Bottom) - 1, b = MathF.Max(shape.Top, shape.Bottom) + 1;
            l = MathF.Floor(l); t = MathF.Floor(t); r = MathF.Ceiling(r); b = MathF.Ceiling(b);
            _ctx.UpdateSubresource(new GenieParams
            {
                Win = new Vector4(g.Window.Left, g.Window.Top, g.Window.Right, g.Window.Bottom),
                Icon = new Vector4(g.Icon.X - half, g.Icon.X + half, g.Icon.Y, shape.Alpha * g.Alpha.Value),
                Shape = new Vector4(shape.Top, shape.Bottom, shape.Funnel, g.RoundTop ? 1 : 0),
                Map = map,
                Rect = new Vector4(l, t, r - l, b - t),
                Used = new Vector4(g.Used.Width, g.Used.Height, g.Radius, RoundedCorners.Power),
            }, _genieBuffer);
            _ctx.OMSetRenderTargets(target);
            _ctx.RSSetViewport(0, 0, targetSize.Width, targetSize.Height);
            _ctx.OMSetBlendState(_blend);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            _ctx.VSSetShader(_vsGenie);
            _ctx.VSSetConstantBuffer(2, _genieBuffer);
            _ctx.PSSetShader(_psGenie);
            _ctx.PSSetConstantBuffer(2, _genieBuffer);
            _ctx.PSSetSampler(0, _sampler);
            _ctx.PSSetShaderResource(0, g.Texture);
            _ctx.Draw(4, 0);
            var box = Rectangle.FromLTRB((int)(l - map.X), (int)(t - map.Y), (int)(r - map.X), (int)(b - map.Y));
            drawn = drawn.IsEmpty ? box : Rectangle.Union(drawn, box);
        }
        return drawn;
    }

    // ----     // ---- The overlays above all windows, one per screen ----

    /// <summary>What a window besides the dock's own shows.</summary>
    internal class Surface : IDisposable
    {
        public IDXGISwapChain2 Swap = null!;
        public nint Waitable;
        public ID3D11RenderTargetView Rtv = null!;
        private IDCompositionTarget _target = null!;
        private IDCompositionVisual _visual = null!;

        public void Create(DockRenderer r, nint hwnd, Size size, int buffers, int latency)
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
            using var swap1 = factory.CreateSwapChainForComposition(r.Device, new SwapChainDescription1
            {
                Width = (uint)size.Width,
                Height = (uint)size.Height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = (uint)buffers,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
                Flags = SwapChainFlags.FrameLatencyWaitableObject,
            }, null);
            Swap = swap1.QueryInterface<IDXGISwapChain2>();
            Swap.MaximumFrameLatency = (uint)latency;
            Waitable = Swap.FrameLatencyWaitableObject;
            using (var back = Swap.GetBuffer<ID3D11Texture2D>(0)) Rtv = r.Device.CreateRenderTargetView(back);
            r._dcomp!.CreateTargetForHwnd(hwnd, true, out _target!).CheckError();
            _visual = r._dcomp.CreateVisual();
            _visual.SetContent(Swap).CheckError();
            _target.SetRoot(_visual).CheckError();
            r._dcomp.Commit().CheckError();
        }

        public void Dispose()
        {
            Native.CloseHandle(Waitable);
            _visual.Dispose();
            _target.Dispose();
            Rtv.Dispose();
            Swap.Dispose();
        }
    }

    private sealed class Overlay : Surface
    {
        public required Rectangle Screen;
        /// <summary>What was drawn in each of the last three frames: the windows, and the dock.</summary>
        public (Rectangle Windows, Rectangle Dock) Drawn, DrawnBefore, DrawnEarlier;
        public int Presented;
    }

    // The flow doesn't follow the pointer, so it can afford one more frame in the queue.
    // That hides late wake-ups, which a surface this large is prone to.
    private const int OverlayBuffers = 3, OverlayLatency = 2;
    private readonly List<Overlay> _overlays = [];
    private ID3D11DeviceContext1? _ctx1;

    /// <summary>Prepares drawing into a window that covers one screen. The dock's own screen comes first.</summary>
    public void AttachOverlay(nint hwnd, Rectangle screen)
    {
        var overlay = new Overlay { Screen = screen };
        overlay.Create(this, hwnd, screen.Size, OverlayBuffers, OverlayLatency);
        _overlays.Add(overlay);
    }

    /// <summary>Does a flowing window reach behind the dock?</summary>
    public bool GenieBehindDock(Point origin)
    {
        int top = MonitorOrigin.Y + origin.Y - _pad;
        foreach (var g in Genies)
            if (g.OnScreen && new GenieShape(g.Window, g.Icon, g.Progress.Value).Bottom >= top) return true;
        return false;
    }

    /// <summary>Draws the flowing windows, and the dock in front of them, on the dock's own screen.</summary>
    private bool PresentCombined(DockScene scene, Point origin)
    {
        var o = _overlays[0];
        return Show(o, DrawCombined(scene, origin, o), 1);
    }

    private (Rectangle Windows, Rectangle Dock) DrawCombined(DockScene scene, Point origin, Overlay o)
    {
        Wipe(o);
        var screen = new Rectangle(Point.Empty, o.Screen.Size);
        var windows = Rectangle.Intersect(screen, DrawGenies(o.Rtv, o.Screen.Size, new Vector4(o.Screen.X, o.Screen.Y, o.Screen.Width, o.Screen.Height)));
        var at = new Point(origin.X + MonitorOrigin.X - o.Screen.X, origin.Y + MonitorOrigin.Y - o.Screen.Y);
        Draw(scene, o.Rtv, origin, at, clear: false);
        var dock = _drawn;
        dock.Offset(at);
        return (windows, Rectangle.Intersect(screen, dock));
    }

    /// <summary>Draws the flowing windows on a screen without a dock.</summary>
    private bool PresentOther(Overlay o)
    {
        bool wanted = false;
        foreach (var g in Genies) wanted |= g.OnScreen && g.Reach.IntersectsWith(o.Screen);
        if (!wanted && o.Drawn.Windows.IsEmpty) return true; // nothing here, and nothing to wipe
        Wipe(o);
        var windows = Rectangle.Intersect(new Rectangle(Point.Empty, o.Screen.Size),
            DrawGenies(o.Rtv, o.Screen.Size, new Vector4(o.Screen.X, o.Screen.Y, o.Screen.Width, o.Screen.Height)));
        return Show(o, (windows, Rectangle.Empty), 0);
    }

    private bool EmptyOverlay(Overlay o)
    {
        _ctx.ClearRenderTargetView(o.Rtv, new Vortice.Mathematics.Color4(0, 0, 0, 0));
        o.Presented = 0; // the other buffers still hold pictures
        o.Drawn = o.DrawnBefore = o.DrawnEarlier = default;
        UseTicket(o.Waitable);
        return o.Swap.Present(0, PresentFlags.None).Success;
    }

    /// <summary>
    /// The buffers take turns, so this one holds what was drawn three frames ago. Wiping
    /// just that is far cheaper than wiping the whole screen.
    /// </summary>
    private void Wipe(Overlay o)
    {
        _ctx1 ??= _ctx.QueryInterface<ID3D11DeviceContext1>();
        _ctx.PSSetShaderResource(0, null!);
        var nothing = new Vortice.Mathematics.Color4(0, 0, 0, 0);
        if (o.Presented < OverlayBuffers) { _ctx.ClearRenderTargetView(o.Rtv, nothing); return; }
        if (!o.DrawnEarlier.Windows.IsEmpty) _ctx1.ClearView(o.Rtv, nothing, [Raw(o.DrawnEarlier.Windows)]);
        if (!o.DrawnEarlier.Dock.IsEmpty) _ctx1.ClearView(o.Rtv, nothing, [Raw(o.DrawnEarlier.Dock)]);
    }

    private bool Show(Overlay o, (Rectangle Windows, Rectangle Dock) drawn, uint sync)
    {
        _ctx.PSSetShaderResource(0, null!);
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        var windows = Join(drawn.Windows, o.Drawn.Windows);
        var dock = Join(drawn.Dock, o.Drawn.Dock);
        (o.DrawnEarlier, o.DrawnBefore, o.Drawn) = (o.DrawnBefore, o.Drawn, drawn);
        UseTicket(o.Waitable);
        if (o.Presented < OverlayBuffers) { o.Presented++; return o.Swap.Present(sync, PresentFlags.None).Success; }
        Span<Vortice.RawRect> rects = stackalloc Vortice.RawRect[2];
        int n = 0;
        if (!windows.IsEmpty) rects[n++] = Raw(windows);
        if (!dock.IsEmpty) rects[n++] = Raw(dock);
        if (n == 0) rects[n++] = new Vortice.RawRect(0, 0, 1, 1);
        return o.Swap.Present1(sync, PresentFlags.None, rects[..n], null, null).Success;
    }

    private static Rectangle Join(Rectangle a, Rectangle b) => a.IsEmpty ? b : b.IsEmpty ? a : Rectangle.Union(a, b);

    /// <summary>Draws the combined picture without showing it.</summary>
    public void DrawHiddenCombined(DockScene scene, Point origin)
    {
        if (_overlays.Count == 0 || _wallpaper is null) return;
        DrawCombined(scene, origin, _overlays[0]);
        _ctx.Flush();
    }

    private void DrawShapes(DockScene scene)
    {
        float s = _scale;
        var panel = scene.Panel;
        _ctx.PSSetShader(_psGlass);
        Shape(panel.Left, panel.Top, panel.Right, panel.Bottom, GlassStyle.ShadowReach * s, _style.Radius * s * _k, 1);

        if (scene.SeparatorAlpha > 0)
        {
            _ctx.PSSetShader(_psSeparator);
            float h = _style.IconSize * s * 0.42f, cy = (panel.Top + panel.Bottom) / 2, w = MathF.Max(1, MathF.Round(s)) / 2;
            Shape(scene.SeparatorX - w, cy - h, scene.SeparatorX + w, cy + h, 1, 0, scene.SeparatorAlpha);
        }

        _ctx.PSSetShader(_psDot);
        foreach (var i in scene.Items)
        {
            float dot = i.Dot.Value * (1 - i.Lift.Value);
            if (dot < 0.01f) continue;
            float r = _style.DotRadius * s * _k * MathF.Max(0, dot);
            Shape(i.DrawX - r, scene.DotY - r, i.DrawX + r, scene.DotY + r, 1, r, Math.Clamp(dot, 0, 1) * i.DrawAlpha);
        }

        _ctx.PSSetShader(_psIcon);
        foreach (var i in scene.Items) if (!i.Dragging) DrawIcon(i);
        foreach (var i in scene.Items) if (i.Dragging) DrawIcon(i);

        if (scene.LabelItem is { } item)
        {
            var label = item.Entry.Label;
            _ctx.PSSetShader(_psLabel);
            _ctx.PSSetShaderResource(0, Image(label, label.Width, label.Height, [label.Pixels]));
            float w = label.Width / 2f + MathF.Round(11 * s), h = label.Height / 2f + MathF.Round(5 * s);
            // Grows out of its icon: rises and scales in with the fade.
            float y = scene.LabelY - h + (1 - scene.LabelAlpha) * 5 * s;
            Shape(scene.LabelX - w, y - h, scene.LabelX + w, y + h, 14 * s, h * 0.9f, scene.LabelAlpha);
        }
    }

    private void DrawIcon(DockItem i)
    {
        if (i.DrawAlpha < 0.004f || i.DrawSize < 1) return;
        var icon = i.Entry.Icon;
        _ctx.PSSetShaderResource(0, Image(icon, icon.Size, icon.Size, icon.Mips));
        float h = i.DrawSize / 2;
        Shape(i.DrawX - h, i.DrawBottom - i.DrawSize, i.DrawX + h, i.DrawBottom, i.DrawSize * 0.18f,
            _style.IconRadius / GlassStyle.BaseIcon * i.DrawSize, i.DrawAlpha, i.Press.Value, icon.Bare ? 2 : icon.DarkTile ? 1 : 0);
    }

    private void Shape(float l, float t, float r, float b, float reach, float radius, float alpha, float a = 0, float bParam = 0)
    {
        // Whole-pixel quad, so its edges never clip the shape's soft edge.
        float ql = MathF.Floor(l - reach), qt = MathF.Floor(t - reach), qr = MathF.Ceiling(r + reach), qb = MathF.Ceiling(b + reach);
        var q = new Quad
        {
            Rect = new Vector4(ql, qt, qr - ql, qb - qt),
            Center = new Vector2((l + r) / 2, (t + b) / 2),
            HalfSize = new Vector2((r - l) / 2, (b - t) / 2),
            Radius = radius,
            Alpha = alpha,
            ParamA = a,
            ParamB = bParam,
        };
        _ctx.UpdateSubresource(q, _quadBuffer);
        _ctx.Draw(4, 0);
        var bounds = Rectangle.FromLTRB((int)ql, (int)qt, (int)qr, (int)qb);
        _drawn = _drawn.IsEmpty ? bounds : Rectangle.Union(_drawn, bounds);
    }

    private ID3D11ShaderResourceView Image(object key, int w, int h, byte[][] mips)
    {
        if (_images.TryGetValue(key, out var srv)) return srv;
        return _images[key] = Upload(Device, w, h, mips);
    }

    /// <summary>A picture as a texture. Premultiplied BGRA, largest size first.</summary>
    internal static ID3D11ShaderResourceView Upload(ID3D11Device device, int w, int h, byte[][] mips)
    {
        var pins = new GCHandle[mips.Length];
        var data = new SubresourceData[mips.Length];
        for (int m = 0; m < mips.Length; m++)
        {
            pins[m] = GCHandle.Alloc(mips[m], GCHandleType.Pinned);
            data[m] = new SubresourceData(pins[m].AddrOfPinnedObject(), (uint)((w >> m) * 4));
        }
        try
        {
            using var tex = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, 1, (uint)mips.Length,
                BindFlags.ShaderResource, ResourceUsage.Immutable), data.AsSpan());
            return device.CreateShaderResourceView(tex);
        }
        finally { foreach (var p in pins) p.Free(); }
    }

    private void BackdropPass(ID3D11PixelShader ps, ID3D11ShaderResourceView src, ID3D11RenderTargetView dst, in Frame f)
    {
        _ctx.PSSetShaderResource(0, null!); // never bound as input and output at once
        _ctx.PSSetShaderResource(1, null!);
        _ctx.OMSetRenderTargets(dst);
        _ctx.RSSetViewport(0, 0, _blurTex.Width, _blurTex.Height);
        _ctx.UpdateSubresource(f, _frameBuffer);
        _ctx.PSSetShader(ps);
        _ctx.PSSetShaderResource(0, src);
        _ctx.Draw(3, 0);
    }

    internal (ID3D11Texture2D, ID3D11RenderTargetView, ID3D11ShaderResourceView) CreateTarget(Size size, Format format = Format.R16G16B16A16_Float)
    {
        var tex = Device.CreateTexture2D(new Texture2DDescription(format, (uint)size.Width, (uint)size.Height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource));
        return (tex, Device.CreateRenderTargetView(tex), Device.CreateShaderResourceView(tex));
    }

    internal static string LoadShader()
    {
        using var s = typeof(DockRenderer).Assembly.GetManifestResourceStream("glass.hlsl")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    internal static byte[] Compile(string source, string entry, string profile) =>
        Compiler.Compile(source, entry, "glass.hlsl", profile, ShaderFlags.OptimizationLevel3).ToArray();

    public void Dispose()
    {
        Layers = [];
        Genies = [];
        foreach (var o in _overlays) o.Dispose();
        _overlays.Clear();
        foreach (var srv in _images.Values) srv.Dispose();
        _images.Clear();
        if (_frameWaitable != 0) { Native.CloseHandle(_frameWaitable); _frameWaitable = 0; }
        foreach (IDisposable? d in new IDisposable?[]
        {
            _output, _ctx1, _visual, _target, _dcomp, _swapRtv, _swap, _wallpaper, _wallpaperTex, _srvA, _srvB, _rtvA, _rtvB, _texA, _texB,
            _scissor, _blend, _sampler, _genieBuffer, _quadBuffer, _frameBuffer, _psGenie, _vsGenie, _psLabel, _psSeparator, _psDot, _psIcon, _psGlass, _psBlur, _psLayer, _psCrop, _vsQuad, _vsFull, _ctx, Device,
        }) d?.Dispose();
    }
}
