using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace LiquidDock;

/// <summary>Draws a panel made of pieces of glass, with the dock's GPU device and on its render thread.</summary>
internal abstract class GlassView : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    protected struct Ink { public Vector4 Color; public float Power, On, Light, Ring; public Vector2 RevealAt; public float RevealReach, Depth; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Lights { public Vector4 Pointer, Touch; }

    // Glass, in DIPs.
    private const float BlurSigma = 9, Bevel = 15, Thickness = 16, Dome = 3, ShadowReach = 34;
    private const int Buffers = 2;

    protected static readonly Vector4 White = new(1, 1, 1, 1), Accent = new(0.04f, 0.48f, 1, 1), Indigo = new(0.37f, 0.36f, 0.90f, 1), Slate = new(0.12f, 0.12f, 0.14f, 0.35f);

    private readonly DockRenderer _r;
    private readonly DockRenderer.Kit _kit;
    protected readonly ID3D11DeviceContext _ctx;
    private readonly Size _win, _area, _halfTex, _quarterTex;
    protected readonly float _s;
    private readonly int _pad, _edge;
    private readonly ID3D11PixelShader _psTile, _psInk;
    protected readonly ID3D11PixelShader _psFill, _psArt, _psLens;
    private readonly ID3D11Buffer _frameBuffer, _quadBuffer, _inkBuffer, _lightBuffer;
    private readonly ID3D11RasterizerState _solid;
    private readonly (ID3D11Texture2D Tex, ID3D11RenderTargetView Rtv, ID3D11ShaderResourceView Srv) _half, _a, _b;
    private readonly DockRenderer.Surface? _surface;
    private readonly Dictionary<object, ID3D11ShaderResourceView> _images = [];
    private readonly Dictionary<(string, float, bool, bool, int), InkImage> _texts = [];

    private WindowBackdrop? _live;
    private Rectangle _screenArea;
    private Point _origin;
    private bool _blurValid, _shown, _waiting;
    private float _waited;

    public GlassScene Scene { get; }
    public nint Hwnd { get; }
    /// <summary>A new frame is needed.</summary>
    public bool Dirty { get; private set; }
    /// <summary>It has just faded out completely.</summary>
    public event Action? Hidden;

    private static Task<byte[][]>? _code;

    /// <summary>Compiles and draws what the first opening needs, in the background.</summary>
    public static void Prepare(float scale)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { ControlGlyphs.Prepare(scale); } catch (Exception e) { Program.LogError(e); }
        });
        _code ??= Task.Run(() =>
        {
            string hlsl = DockRenderer.LoadShader();
            return new[] { "PS_Tile", "PS_Fill", "PS_Ink", "PS_Art", "PS_Lens" }.Select(n => DockRenderer.Compile(hlsl, n, "ps_5_0")).ToArray();
        });
    }

    protected static Size WindowSize(SizeF panel, float scale) => new(
        2 * (int)MathF.Ceiling((panel.Width / 2 + GlassScene.Margin) * scale),
        2 * (int)MathF.Ceiling((panel.Height / 2 + GlassScene.Margin) * scale));

    /// <param name="hwnd">0 to draw only to bitmaps.</param>
    protected GlassView(DockRenderer renderer, GlassScene scene, nint hwnd, float scale)
    {
        (_r, Scene, Hwnd, _s, _kit, _ctx) = (renderer, scene, hwnd, scale, renderer.Shared, renderer.Context);
        _win = WindowSize(scene.Size, scale);
        _edge = (int)MathF.Round(GlassScene.Margin * scale);

        // The backdrop at half, then a quarter of its size: a wide blur for little work.
        _pad = (int)MathF.Ceiling(8 * scale) * 4;
        _quarterTex = new Size((_win.Width + 2 * _pad + 3) / 4, (_win.Height + 2 * _pad + 3) / 4);
        _halfTex = _quarterTex * 2;
        _area = _quarterTex * 4;
        _half = renderer.CreateTarget(_halfTex);
        _a = renderer.CreateTarget(_quarterTex);
        _b = renderer.CreateTarget(_quarterTex);

        Prepare(scale);
        var code = _code!.Result;
        var d = renderer.Device;
        (_psTile, _psFill, _psInk, _psArt, _psLens) = (d.CreatePixelShader(code[0]), d.CreatePixelShader(code[1]), d.CreatePixelShader(code[2]), d.CreatePixelShader(code[3]), d.CreatePixelShader(code[4]));
        _frameBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DockRenderer.Frame>(), BindFlags.ConstantBuffer));
        _quadBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DockRenderer.Quad>(), BindFlags.ConstantBuffer));
        _inkBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Ink>(), BindFlags.ConstantBuffer));
        _lightBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Lights>(), BindFlags.ConstantBuffer));
        _solid = d.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));

        if (hwnd != 0)
        {
            _surface = new DockRenderer.Surface();
            _surface.Create(renderer, hwnd, _win, Buffers, 1);
        }
    }

    /// <param name="origin">The window's corner on its screen.</param>
    /// <param name="screenArea">The window on the desktop.</param>
    /// <param name="live">Pictures of the windows behind it, or null for just the wallpaper.</param>
    public void Open(Point origin, Rectangle screenArea, PointF anchor, WindowBackdrop? live)
    {
        _live?.Dispose();
        (_live, _origin, _screenArea) = (live, origin, screenArea);
        _blurValid = false;
        _waiting = live is not null && !Scene.Visible; // the glass must not change under the eye
        _waited = 0;
        _shown = Dirty = true;
        Scene.Show(anchor);
    }

    /// <summary>Opens and closes once without showing it, so the first real time isn't slowed by compiling code.</summary>
    public void Rehearse(float dt)
    {
        if (_surface is null || Scene.Visible || Scene.Open) return;
        Scene.Show(new PointF(Scene.Size.Width / 2, Scene.Size.Height + 30));
        for (int i = 0; i < 90; i++)
        {
            if (i == 60) Scene.Hide();
            Scene.Update(dt);
            _blurValid = false;
            Draw(_surface.Rtv, _origin);
            _ctx.Flush();
        }
        for (int i = 0; i < 600 && Scene.Update(dt); i++) { }
        Scene.Changed = false;
    }

    /// <summary>Returns true while anything is moving.</summary>
    public bool Update(float dt)
    {
        if (!_shown) return false;
        if (_live is not null && _live.Update(_screenArea)) { _blurValid = false; Dirty = true; }
        if (_waiting && _waited < 0.15f && !_live!.Ready)
        {
            _waited += dt;
            return true;
        }
        _waiting = false;

        bool moving = Scene.Update(dt);
        Dirty |= moving | Scene.Changed;
        Scene.Changed = false;
        if (!moving && !Scene.Open)
        {
            _shown = false;
            Dirty = true; // one last, empty frame
            _live?.Dispose();
            _live = null;
            Hidden?.Invoke();
        }
        return moving;
    }

    /// <summary>A window moved, opened, closed or changed order. Any thread.</summary>
    public void WindowsChanged() => Volatile.Read(ref _live)?.WindowsChanged();

    /// <summary>The wallpaper changed.</summary>
    public void InvalidateBackdrop() { _blurValid = false; Dirty = _shown; }

    /// <summary>Returns false if the GPU device was lost.</summary>
    public bool Present()
    {
        if (!Dirty || _surface is null) return true;
        Dirty = false;
        try
        {
            Draw(_surface.Rtv, _origin);
            Native.WaitForSingleObjectEx(_surface.Waitable, 0, false);
            return _surface.Swap.Present(0, PresentFlags.None).Success;
        }
        catch (SharpGen.Runtime.SharpGenException) { return false; }
    }

    /// <summary>For tests.</summary>
    public Bitmap RenderToBitmap(Point origin)
    {
        _blurValid = false;
        return _r.ToBitmap(_win, rtv => Draw(rtv, origin));
    }

    private void Draw(ID3D11RenderTargetView output, Point origin)
    {
        var (wallpaper, wallpaperSize) = _r.Wallpaper;
        var nothing = new Vortice.Mathematics.Color4(0, 0, 0, 0);
        if (wallpaper is null) { _ctx.ClearRenderTargetView(output, nothing); return; }

        var f = new DockRenderer.Frame
        {
            SrcRect = new Vector4((float)(origin.X - _pad) / wallpaperSize.Width, (float)(origin.Y - _pad) / wallpaperSize.Height,
                (float)_area.Width / wallpaperSize.Width, (float)_area.Height / wallpaperSize.Height),
            BlurSigma = BlurSigma * _s / 4,
            Pad = _pad,
            WinSize = new Vector2(_win.Width, _win.Height),
            BlurSize = new Vector2(_area.Width, _area.Height),
            Scale = _s,
            Bevel = Bevel * _s,
            Thickness = Thickness * _s,
            Dome = Dome * _s,
            Dispersion = 0.05f,
            TintMul = 0.97f,
            TintAdd = 0.118f,
            RimTop = 0.20f,
            RimSide = 0.15f,
            ShadowAlpha = 0.075f,
            ShadowSigma = 7 * _s,
            ShadowDrop = 2.5f * _s,
        };

        _ctx.PSSetSampler(0, _kit.Sampler);
        _ctx.PSSetConstantBuffer(0, _frameBuffer);
        _ctx.PSSetConstantBuffer(1, _quadBuffer);
        _ctx.PSSetConstantBuffer(3, _inkBuffer);
        _ctx.PSSetConstantBuffer(4, _lightBuffer);
        _ctx.VSSetConstantBuffer(0, _frameBuffer);
        _ctx.VSSetConstantBuffer(1, _quadBuffer);
        _ctx.RSSetState(_solid);
        if (!_blurValid && Scene.Visible)
        {
            DrawBackdrop(f, wallpaper, origin);
            _blurValid = true;
        }

        _ctx.PSSetShaderResource(0, null!);
        _ctx.OMSetRenderTargets(output);
        _ctx.RSSetViewport(0, 0, _win.Width, _win.Height);
        _ctx.ClearRenderTargetView(output, nothing);
        if (Scene.Visible)
        {
            _ctx.OMSetBlendState(_kit.Blend);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            _ctx.VSSetShader(_kit.Quad);
            _ctx.UpdateSubresource(f, _frameBuffer);
            _ctx.PSSetShaderResource(1, _a.Srv);
            var (lampAt, lamp) = Scene.PointerLight;
            var (touchAt, touch, spread) = Scene.TouchLight;
            _ctx.UpdateSubresource(new Lights
            {
                Pointer = new Vector4(Pixel(lampAt), lamp, 46 * _s),
                Touch = new Vector4(Pixel(touchAt), touch, (22 + 78 * spread) * _s),
            }, _lightBuffer);
            // What is raised lies over its neighbours.
            foreach (var t in Scene.Tiles) if (t.Depth < 0.3f) DrawTile(t);
            foreach (var t in Scene.Tiles) if (t.Depth >= 0.3f) DrawTile(t);
        }
        _ctx.PSSetShaderResource(0, null!);
        _ctx.PSSetShaderResource(1, null!);
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        _ctx.RSSetState(null);
    }

    // ---- What is behind ----

    private void DrawBackdrop(in DockRenderer.Frame f, ID3D11ShaderResourceView wallpaper, Point origin)
    {
        _ctx.OMSetBlendState(null);
        Pass(_kit.Crop, wallpaper, _half.Rtv, _halfTex, f);

        if (_live is { Layers.Count: > 0 })
        {
            _ctx.OMSetBlendState(_kit.Blend);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            _ctx.VSSetShader(_kit.Quad);
            _ctx.PSSetShader(_kit.Layer);
            _ctx.UpdateSubresource(f with { WinSize = f.BlurSize }, _frameBuffer);
            for (int i = _live.Layers.Count - 1; i >= 0; i--)
            {
                var layer = _live.Layers[i];
                if (layer.Texture is null) continue;
                var r = layer.Rect;
                _ctx.PSSetShaderResource(0, layer.Texture);
                _ctx.UpdateSubresource(new DockRenderer.Quad
                {
                    Rect = new Vector4(r.X - _screenArea.X + _pad, r.Y - _screenArea.Y + _pad, r.Width, r.Height),
                    ParamA = layer.Used.Width,
                    ParamB = layer.Used.Height,
                }, _quadBuffer);
                _ctx.Draw(4, 0);
            }
            _ctx.OMSetBlendState(null);
        }

        Pass(_kit.Crop, _half.Srv, _a.Rtv, _quarterTex, f with { SrcRect = new Vector4(0, 0, 1, 1) });
        Pass(_kit.Blur, _a.Srv, _b.Rtv, _quarterTex, f with { BlurDir = new Vector2(1f / _quarterTex.Width, 0) });
        Pass(_kit.Blur, _b.Srv, _a.Rtv, _quarterTex, f with { BlurDir = new Vector2(0, 1f / _quarterTex.Height) });
    }

    private void Pass(ID3D11PixelShader ps, ID3D11ShaderResourceView src, ID3D11RenderTargetView dst, Size size, in DockRenderer.Frame f)
    {
        _ctx.PSSetShaderResource(0, null!); // never bound as input and output at once
        _ctx.PSSetShaderResource(1, null!);
        _ctx.OMSetRenderTargets(dst);
        _ctx.RSSetViewport(0, 0, size.Width, size.Height);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_kit.Full);
        _ctx.UpdateSubresource(f, _frameBuffer);
        _ctx.PSSetShader(ps);
        _ctx.PSSetShaderResource(0, src);
        _ctx.Draw(3, 0);
    }

    // ---- Tiles ----

    /// <summary>Where a tile is now: maps lengths inside it (DIPs) to pixels.</summary>
    protected readonly record struct Place(float Left, float Top, Vector2 Centre, Vector2 Move, Vector2 K, float Alpha, float S)
    {
        // Whole pixels at rest, so everything is sharp.
        public Vector2 At(float x, float y) => Centre + Move + (new Vector2(Left + MathF.Round(x * S), Top + MathF.Round(y * S)) - Centre) * K;
        public float Length(float dips) => dips * S * (K.X + K.Y) / 2;
    }

    private Vector2 Pixel(PointF dips) => new(_edge + dips.X * _s, _edge + dips.Y * _s);

    private void DrawTile(ControlTile t)
    {
        float show = t.Show.Value;
        if (show <= 0.002f) return;
        var r = t.Rect;
        float left = _edge + MathF.Round(r.Left * _s), top = _edge + MathF.Round(r.Top * _s), right = _edge + MathF.Round(r.Right * _s), bottom = _edge + MathF.Round(r.Bottom * _s);
        var centre = new Vector2((left + right) / 2, (top + bottom) / 2);

        // Grows out of the icon it came from. Under the pointer it swells, and gives way
        // like gel when it is held and pulled.
        float k = Scene.Calm ? 1 : 0.8f + 0.2f * show;
        var move = Scene.Calm ? Vector2.Zero : (Pixel(Scene.Anchor) - centre) * (0.10f * (1 - show));
        var lean = new Vector2(t.LeanX.Value, t.LeanY.Value) * _s;
        var glass = Scene.Calm ? Vector2.One : Vec(t.Swell(hover: true)) * k;
        var inside = Scene.Calm ? Vector2.One : Vec(t.Swell(hover: t.Symbol)) * k;
        float light = 0.5f * t.Hover.Value + 0.35f * t.Press.Value + 0.35f * t.Hold.Value;

        var p = new Place(left, top, centre, move + 0.45f * lean, glass, Math.Clamp(show * 1.25f, 0, 1), _s);
        var half = new Vector2(right - left, bottom - top) / 2 * glass;
        var ink = new Ink { Power = t.Curve, Light = light, Depth = Math.Clamp(t.Depth, 0, 1.2f) };
        float on = 0;
        if (t.Single)
        {
            var button = t.Targets[0];
            var from = Pixel(button.SwitchedAt);
            ink.On = button.On.Value;
            ink.RevealAt = from;
            ink.RevealReach = half.Length() + (from - centre).Length();
            float soft = 0.3f * ink.RevealReach;
            on = ink.On >= 1 ? 1 : Math.Clamp((ink.On * (ink.RevealReach + soft) - (from - centre).Length()) / soft, 0, 1); // as bright as the glass behind the symbol
        }
        Box(_psTile, centre + p.Move, half, ShadowReach * _s, t.Radius * _s * MathF.Min(glass.X, glass.Y), p.Alpha, ink);

        // The symbol floats a little above its glass, so it leans further.
        var content = p with { K = inside, Move = move + lean, Alpha = p.Alpha * t.Dim.Value };
        DrawContent(t, content, on);
        if (Scene.Focused is { } focused && focused.Tile == t) DrawFocusRing(t, focused, p);
    }

    /// <param name="on">How far it is switched on, for a single button.</param>
    protected abstract void DrawContent(ControlTile t, in Place p, float on);

    private static Vector2 Vec((float X, float Y) v) => new(v.X, v.Y);

    /// <summary>A symbol's size: it grows under the pointer and jumps when it does its work.</summary>
    protected float Lively(ControlTarget t) => Scene.Calm ? 1 : 1 + 0.05f * t.Hover.Value + 0.04f * t.Press.Value + 0.55f * t.Bounce.Value;

    /// <summary>A symbol's second colour gives way to the first as it is used, so it never drowns in the light.</summary>
    protected static float Calmer(ControlTarget t) => 1 - Math.Clamp(0.5f * t.Hover.Value + 0.5f * t.Press.Value, 0, 0.9f);

    /// <summary>One symbol turning into another.</summary>
    protected void Cross(in Place p, GlyphId off, GlyphId on, float t, float x, float y, Vector4 ink, float alpha, float k, float shrink = 0)
    {
        if (t < 1) Glyph(p, off, x, y, ink, alpha * (1 - t), k * (1 - shrink * t));
        if (t > 0) Glyph(p, on, x, y, ink, alpha * t, k * (1 - shrink * (1 - t)));
    }

    /// <summary>The round switch inside a longer tile.</summary>
    protected void Disc(in Place p, ControlTarget circle, Vector4 lit, float alpha)
    {
        float r = circle.Radius * (Scene.Calm ? 1 : 1 + 0.05f * circle.Hover.Value + 0.06f * circle.Press.Value + 0.12f * circle.Bounce.Value);
        float light = 0.07f * circle.Hover.Value + 0.12f * circle.Press.Value;
        var at = p.At(32, 32);
        float on = circle.On.Value;
        if (on < 1) Fill(at, p.Length(r), p.Alpha * alpha, White with { W = 0.21f + light }, 2);
        if (on > 0) Fill(at, p.Length(r) * (0.55f + 0.45f * on), p.Alpha * alpha, (lit + new Vector4(light, light, light, 0)) with { W = MathF.Min(1, 1.6f * on) }, 2);
    }

    private void DrawFocusRing(ControlTile t, ControlTarget focused, in Place p)
    {
        var r = focused.Rect;
        r.Offset(-t.Rect.X, -t.Rect.Y);
        r.Inflate(3, 3);
        Vector2 a = p.At(r.Left, r.Top), b = p.At(r.Right, r.Bottom);
        float radius = p.Length(focused.Radius > 0 ? focused.Radius + 3 : 12);
        Box(_psFill, (a + b) / 2, (b - a) / 2, 2, radius, p.Alpha, new Ink { Color = White, Power = focused.Radius > 0 ? 2.1f : 2.5f, Ring = 2 * _s });
    }

    // ---- Pieces ----

    protected void Glyph(in Place p, GlyphId id, float x, float y, Vector4 ink, float alpha = 1, float k = 1)
    {
        var image = ControlGlyphs.Get(id, _s);
        // On a lit tile both colours are the same.
        Picture(image, p.At(x, y), p.K * k, p.Alpha * alpha, ink);
    }

    protected void Text(in Place p, string text, float x, float y, float size, bool bold, bool second, float maxWidth, bool centred = false, bool right = false, Vector4? ink = null)
    {
        var key = (text, size, bold, second, (int)MathF.Round(maxWidth * _s));
        if (!_texts.TryGetValue(key, out var image))
        {
            if (_texts.Count > 240) ForgetTexts(); // titles come and go
            _texts[key] = image = ControlGlyphs.Text(text, size * _s, bold, second, key.Item5);
        }
        var at = p.At(x, y);
        if (!centred) at.X += (right ? 1 - image.Width / 2f : image.Width / 2f - 1) * p.K.X;
        Picture(image, at, p.K, p.Alpha, ink ?? White with { W = 0.55f }); // calmer than symbols, to stay readable
    }

    private void Picture(InkImage image, Vector2 at, Vector2 k, float alpha, Vector4 ink)
    {
        _ctx.PSSetShaderResource(0, Image(image, image.Width * image.Density, image.Height * image.Density, image.Mips));
        Box(_psInk, at, new Vector2(image.Width, image.Height) / 2 * k, 0, 0, alpha, new Ink { Color = ink, Power = 2 });
    }

    protected void Fill(Vector2 centre, float radius, float alpha, Vector4 color, float power) =>
        Box(_psFill, centre, new Vector2(radius), 1, radius, alpha, new Ink { Color = color, Power = power });

    protected void Box(ID3D11PixelShader ps, Vector2 centre, Vector2 half, float reach, float radius, float alpha, Ink ink, float paramA = 0, float paramB = 0)
    {
        if (half.X <= 0 || half.Y <= 0) return;
        // Whole-pixel quad, so its edges never clip the shape's soft edge.
        float l = MathF.Floor(centre.X - half.X - reach), t = MathF.Floor(centre.Y - half.Y - reach);
        float r = MathF.Ceiling(centre.X + half.X + reach), b = MathF.Ceiling(centre.Y + half.Y + reach);
        _ctx.PSSetShader(ps);
        _ctx.UpdateSubresource(ink, _inkBuffer);
        _ctx.UpdateSubresource(new DockRenderer.Quad
        {
            Rect = new Vector4(l, t, r - l, b - t),
            Center = centre,
            HalfSize = half,
            Radius = MathF.Min(radius, MathF.Min(half.X, half.Y)),
            Alpha = alpha,
            ParamA = paramA,
            ParamB = paramB,
        }, _quadBuffer);
        _ctx.Draw(4, 0);
    }

    protected ID3D11ShaderResourceView Image(object key, int w, int h, byte[][] mips)
    {
        if (_images.TryGetValue(key, out var srv)) return srv;
        if (key is IconImage) // only ever one piece of artwork
            foreach (var old in _images.Keys.OfType<IconImage>().ToList()) { _images[old].Dispose(); _images.Remove(old); }
        return _images[key] = DockRenderer.Upload(_r.Device, w, h, mips);
    }

    private void ForgetTexts()
    {
        foreach (var text in _texts.Values)
            if (_images.Remove(text, out var srv)) srv.Dispose();
        _texts.Clear();
    }

    public void Dispose()
    {
        _live?.Dispose();
        _surface?.Dispose();
        foreach (var srv in _images.Values) srv.Dispose();
        foreach (var (tex, rtv, srv) in new[] { _half, _a, _b }) { srv.Dispose(); rtv.Dispose(); tex.Dispose(); }
        foreach (IDisposable d in new IDisposable[] { _solid, _lightBuffer, _inkBuffer, _quadBuffer, _frameBuffer, _psLens, _psArt, _psInk, _psFill, _psTile }) d.Dispose();
    }
}
