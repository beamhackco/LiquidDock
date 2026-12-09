using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace LiquidDock;

/// <summary>How the plate behind a window looks. Lengths in pixels, the frame on the desktop.</summary>
/// <param name="Cut">Radius of the window's own corners, where the plate is cut out.</param>
/// <param name="Curve">Their curve.</param>
/// <param name="Tone">Brightness of the glass, 0 to 1.</param>
/// <param name="Under">How far it reaches under the window, so no gap shows between them; and further at its corners.</param>
/// <param name="Behind">What the glass shows, a quarter of the screen's size. Null keeps the picture it has.</param>
internal sealed record PlateLook(Rectangle Frame, float Rim, float Cut, float Curve, float Tone, SizeF Under, ScreenSample? Behind);

/// <summary>
/// Draws the glass plate behind a window on one screen, with the dock's GPU device and on
/// its render thread. Only the rim around the window is drawn, and only while it changes.
/// </summary>
internal sealed class PlateView : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Plate { public Vector4 Hole; public float HoleRadius, HolePower, Tone, Rim; public Vector4 Under; }

    private const float ShadowReach = 26;

    private readonly DockRenderer _r;
    private readonly DockRenderer.Kit _kit;
    private readonly ID3D11DeviceContext _ctx;
    private readonly Rectangle _screen;
    private readonly float _s;
    private readonly Size _tex;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _frameBuffer, _quadBuffer, _plateBuffer;
    private readonly ID3D11RasterizerState _solid;
    private readonly (ID3D11Texture2D Tex, ID3D11RenderTargetView Rtv, ID3D11ShaderResourceView Srv) _a, _b;
    private readonly DockRenderer.Surface? _surface;

    private PlateLook? _look;
    private ScreenSample? _behind;
    private bool _blurValid, _shown;
    private Spring _show, _tone;

    /// <summary>A new frame is needed.</summary>
    public bool Dirty { get; private set; }
    /// <summary>It has just faded out completely.</summary>
    public event Action? Hidden;

    private static Task<byte[]>? _code;

    /// <summary>Compiles in the background.</summary>
    public static void Prepare() => _code ??= Task.Run(() => DockRenderer.Compile(DockRenderer.LoadShader(), "PS_Plate", "ps_5_0"));

    /// <param name="hwnd">A window that covers the screen; 0 to draw only to bitmaps.</param>
    public PlateView(DockRenderer renderer, nint hwnd, Rectangle screen, float scale)
    {
        (_r, _kit, _ctx, _screen, _s) = (renderer, renderer.Shared, renderer.Context, screen, scale);
        Prepare();
        var d = renderer.Device;
        _ps = d.CreatePixelShader(_code!.Result);
        _frameBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DockRenderer.Frame>(), BindFlags.ConstantBuffer));
        _quadBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DockRenderer.Quad>(), BindFlags.ConstantBuffer));
        _plateBuffer = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Plate>(), BindFlags.ConstantBuffer));
        _solid = d.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
        _tex = ScreenSample.SizeFor(screen.Size);
        _a = renderer.CreateTarget(_tex);
        _b = renderer.CreateTarget(_tex);
        if (hwnd == 0) return;
        _surface = new DockRenderer.Surface();
        _surface.Create(renderer, hwnd, screen.Size, 2, 1);
    }

    public void Show(PlateLook look)
    {
        if (look.Behind is not null) (_behind, _blurValid) = (look.Behind, false);
        if (!_shown) _tone.Set(look.Tone);
        _tone.Target = look.Tone;
        _look = look;
        _show.Target = 1;
        _shown = Dirty = true;
    }

    /// <summary>The window's own brightness changed.</summary>
    public void SetTone(float tone)
    {
        _tone.Target = tone;
        Dirty = _shown;
    }

    public void Hide() => _show.Target = 0;

    /// <summary>Returns true while anything is moving.</summary>
    public bool Update(float dt)
    {
        if (!_shown) return false;
        bool moving = _show.Step(dt, _show.Target > 0 ? 0.30f : 0.05f, 1, 0.004f);
        moving |= _tone.Step(dt, 0.5f, 1, 0.002f);
        Dirty |= moving;
        if (!moving && _show.Target == 0)
        {
            _shown = false;
            Dirty = true; // one last, empty frame
            Hidden?.Invoke();
        }
        return moving;
    }

    /// <summary>Returns false if the GPU device was lost.</summary>
    public bool Present()
    {
        if (!Dirty || _surface is null) return true;
        Dirty = false;
        try
        {
            Draw(_surface.Rtv);
            Native.WaitForSingleObjectEx(_surface.Waitable, 0, false);
            return _surface.Swap.Present(0, PresentFlags.None).Success;
        }
        catch (SharpGen.Runtime.SharpGenException) { return false; }
    }

    /// <summary>For tests.</summary>
    public Bitmap RenderToBitmap() => _r.ToBitmap(_screen.Size, Draw);

    private void Draw(ID3D11RenderTargetView output)
    {
        var nothing = new Vortice.Mathematics.Color4(0, 0, 0, 0);
        float show = Math.Clamp(_show.Value, 0, 1);
        if (_look is not { } look || _behind is null || show <= 0.002f)
        {
            _ctx.ClearRenderTargetView(output, nothing);
            return;
        }

        var f = new DockRenderer.Frame
        {
            SrcRect = new Vector4(0, 0, 1, 1),
            BlurSigma = MathF.Max(0.6f, 3 * _s / 4),
            WinSize = new Vector2(_screen.Width, _screen.Height),
            BlurSize = new Vector2(_tex.Width * 4, _tex.Height * 4),
            Scale = _s,
            Thickness = 14 * _s,
            Dispersion = 0.05f,
            ShadowAlpha = 0.14f,
            ShadowSigma = 9 * _s,
            ShadowDrop = 3 * _s,
        };
        _ctx.PSSetSampler(0, _kit.Sampler);
        _ctx.PSSetConstantBuffer(0, _frameBuffer);
        _ctx.PSSetConstantBuffer(1, _quadBuffer);
        _ctx.PSSetConstantBuffer(5, _plateBuffer);
        _ctx.VSSetConstantBuffer(0, _frameBuffer);
        _ctx.VSSetConstantBuffer(1, _quadBuffer);
        _ctx.RSSetState(_solid);
        if (!_blurValid) Blur(f);

        _ctx.PSSetShaderResource(0, null!);
        _ctx.OMSetRenderTargets(output);
        _ctx.RSSetViewport(0, 0, _screen.Width, _screen.Height);
        _ctx.ClearRenderTargetView(output, nothing);
        _ctx.OMSetBlendState(_kit.Blend);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.VSSetShader(_kit.Quad);
        _ctx.PSSetShader(_ps);
        _ctx.UpdateSubresource(f, _frameBuffer);
        _ctx.PSSetShaderResource(1, _a.Srv);

        // Comes out from behind the window.
        float rim = look.Rim * (0.35f + 0.65f * show);
        var w = look.Frame;
        w.Offset(-_screen.X, -_screen.Y);
        var centre = new Vector2(w.X + w.Width / 2f, w.Y + w.Height / 2f);
        var hole = new Vector2(w.Width / 2f, w.Height / 2f);
        _ctx.UpdateSubresource(new Plate
        {
            Hole = new Vector4(centre, hole.X, hole.Y),
            HoleRadius = look.Cut,
            HolePower = look.Curve,
            Tone = _tone.Value,
            Rim = rim,
            Under = new Vector4(look.Under.Width, look.Under.Height, 0, 0),
        }, _plateBuffer);

        // Four strips, so the window's whole inside costs nothing.
        float reach = ShadowReach * _s, inset = MathF.Ceiling(look.Cut) + 2;
        float l = MathF.Floor(w.Left - rim - reach), t = MathF.Floor(w.Top - rim - reach), r = MathF.Ceiling(w.Right + rim + reach), b = MathF.Ceiling(w.Bottom + rim + reach);
        float top = w.Top + inset, bottom = MathF.Max(top, w.Bottom - inset);
        foreach (var (x0, y0, x1, y1) in new[] { (l, t, r, top), (l, bottom, r, b), (l, top, w.Left + 4f, bottom), (w.Right - 4f, top, r, bottom) })
        {
            if (x1 <= x0 || y1 <= y0) continue;
            _ctx.UpdateSubresource(new DockRenderer.Quad
            {
                Rect = new Vector4(x0, y0, x1 - x0, y1 - y0),
                Alpha = show,
            }, _quadBuffer);
            _ctx.Draw(4, 0);
        }
        _ctx.PSSetShaderResource(1, null!);
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        _ctx.RSSetState(null);
    }

    private void Blur(in DockRenderer.Frame f)
    {
        using var picture = DockRenderer.Upload(_r.Device, _behind!.Width, _behind.Height, [_behind.Pixels]);
        _ctx.OMSetBlendState(null);
        Pass(_kit.Crop, picture, _a.Rtv, f);
        Pass(_kit.Blur, _a.Srv, _b.Rtv, f with { BlurDir = new Vector2(1f / _tex.Width, 0) });
        Pass(_kit.Blur, _b.Srv, _a.Rtv, f with { BlurDir = new Vector2(0, 1f / _tex.Height) });
        _ctx.PSSetShaderResource(0, null!);
        _blurValid = true;
    }

    private void Pass(ID3D11PixelShader ps, ID3D11ShaderResourceView src, ID3D11RenderTargetView dst, in DockRenderer.Frame f)
    {
        _ctx.PSSetShaderResource(0, null!); // never bound as input and output at once
        _ctx.PSSetShaderResource(1, null!);
        _ctx.OMSetRenderTargets(dst);
        _ctx.RSSetViewport(0, 0, _tex.Width, _tex.Height);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_kit.Full);
        _ctx.UpdateSubresource(f, _frameBuffer);
        _ctx.PSSetShader(ps);
        _ctx.PSSetShaderResource(0, src);
        _ctx.Draw(3, 0);
    }

    public void Dispose()
    {
        _surface?.Dispose();
        foreach (var (tex, rtv, srv) in new[] { _a, _b }) { srv.Dispose(); rtv.Dispose(); tex.Dispose(); }
        foreach (IDisposable d in new IDisposable[] { _solid, _plateBuffer, _quadBuffer, _frameBuffer, _ps }) d.Dispose();
    }
}
