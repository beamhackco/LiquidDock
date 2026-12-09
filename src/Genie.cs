using System.Drawing;
using Vortice.Direct3D11;
using Windows.Graphics.DirectX.Direct3D11;

namespace LiquidDock;

internal enum GenieState
{
    /// <summary>The pointer is on the minimize button: a live picture is kept ready.</summary>
    Armed,
    /// <summary>The picture covers the real window exactly.</summary>
    Held,
    Minimizing,
    /// <summary>Minimized; the picture is kept for the way back.</summary>
    Stored,
    Restoring,
    /// <summary>Back in place, covering the real window until it has drawn itself.</summary>
    Landing,
}

/// <summary>One window flowing into or out of its dock icon.</summary>
internal sealed class Genie(nint hwnd, RectangleF window) : IDisposable
{
    public readonly nint Hwnd = hwnd;
    /// <summary>The window's visible frame, in screen pixels.</summary>
    public readonly RectangleF Window = window;
    public GenieState State;
    /// <summary>Radius of the corners, for a maximized window; its picture has square ones.</summary>
    public float Radius;
    /// <summary>The top corners are round as well.</summary>
    public bool RoundTop;
    public WindowLayer? Live;
    public ID3D11ShaderResourceView? Picture;
    private ID3D11Texture2D? _pictureTexture;

    /// <summary>0 = the window in place, 1 = inside the icon.</summary>
    public Spring Progress;
    public Spring Alpha = new(1);
    public float Landing, LandedAt = float.MaxValue;

    /// <summary>Where the icon is, in screen pixels.</summary>
    public PointF Icon;
    public float IconSize;

    /// <summary>Everything the window may cover on its way, in screen pixels.</summary>
    public Rectangle Reach => Rectangle.Inflate(Rectangle.Round(RectangleF.Union(Window, new RectangleF(Icon.X - IconSize / 2, Icon.Y, IconSize, 1))), 2, 2);

    public bool OnScreen => State is GenieState.Held or GenieState.Minimizing or GenieState.Restoring or GenieState.Landing;
    public ID3D11ShaderResourceView? Texture => Picture ?? Live?.Texture;
    public SizeF Used => Picture is null && Live is not null ? Live.Used : new SizeF(1, 1);

    /// <summary>Keeps the current picture, with smaller sizes so it stays smooth while it shrinks.</summary>
    public bool Freeze(ID3D11Device device, ID3D11DeviceContext ctx)
    {
        if (Live?.Texture is not { } srv) return false;
        Keep(srv, device, ctx);
        Live.Dispose();
        Live = null;
        return true;
    }

    private void Keep(ID3D11ShaderResourceView srv, ID3D11Device device, ID3D11DeviceContext ctx)
    {
        int w = Math.Max(1, (int)Window.Width), h = Math.Max(1, (int)Window.Height);
        using var resource = srv.Resource;
        using var source = resource.QueryInterface<ID3D11Texture2D>();
        var d = source.Description;
        w = Math.Min(w, (int)d.Width); h = Math.Min(h, (int)d.Height);
        Picture?.Dispose();
        _pictureTexture?.Dispose();
        _pictureTexture = device.CreateTexture2D(new Texture2DDescription(d.Format, (uint)w, (uint)h, 1, 0,
            BindFlags.ShaderResource | BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.GenerateMips));
        ctx.CopySubresourceRegion(_pictureTexture, 0, 0, 0, 0, source, 0, new Vortice.Mathematics.Box(0, 0, 0, w, h, 1));
        Picture = device.CreateShaderResourceView(_pictureTexture);
        ctx.GenerateMips(Picture);
    }

    /// <summary>An invisible one that exercises the whole path, so the first real one starts without a hitch.</summary>
    public static Genie Rehearsal(ID3D11Device device, ID3D11DeviceContext ctx, RectangleF window, PointF icon)
    {
        var g = new Genie(1, window) { State = GenieState.Minimizing, Icon = icon, IconSize = 48 };
        g.Alpha.Set(0);
        using var tex = device.CreateTexture2D(new Texture2DDescription(Vortice.DXGI.Format.B8G8R8A8_UNorm, (uint)window.Width, (uint)window.Height, 1, 1, BindFlags.ShaderResource));
        using var srv = device.CreateShaderResourceView(tex);
        g.Keep(srv, device, ctx);
        g.Progress.Target = 1.06f;
        return g;
    }

    public void Dispose()
    {
        Live?.Dispose();
        Live = null;
        Picture?.Dispose();
        Picture = null;
        _pictureTexture?.Dispose();
        _pictureTexture = null;
    }
}

/// <summary>All windows currently flowing in or out. Lives on the render thread.</summary>
internal sealed class GenieStage : IDisposable
{
    private const int MaxStored = 12;

    private readonly List<Genie> _all = [];

    public IReadOnlyList<Genie> All => _all;
    public bool OnScreen { get; private set; }
    /// <summary>Anything that may need the overlay window soon.</summary>
    public bool Wanted => _all.Exists(g => g.State != GenieState.Stored);

    /// <summary>Finds a window's icon: centre and size in screen pixels.</summary>
    public Func<nint, (PointF Centre, float Size)?> FindIcon = _ => null;
    /// <summary>The picture is in place: show the real window now.</summary>
    public event Action<nint>? ReadyToRestore;
    /// <summary>This window is done; Windows may animate it again.</summary>
    public event Action<nint>? Done;

    private Genie? Find(nint h) => _all.Find(g => g.Hwnd == h);

    /// <summary>State of every window, for other threads.</summary>
    public Dictionary<nint, (GenieState State, bool Ready)> Snapshot() => _all.ToDictionary(g => g.Hwnd, g => (g.State, g.Texture is not null));

    public void Arm(nint h, RectangleF window, WindowLayer layer, float radius, bool roundTop)
    {
        if (Find(h) is { } old)
        {
            if (old.State != GenieState.Armed && old.State != GenieState.Stored) { layer.Dispose(); return; }
            Remove(old);
        }
        _all.Add(new Genie(h, window) { Live = layer, Radius = radius, RoundTop = roundTop });
    }

    /// <summary>The pointer left without minimizing.</summary>
    public bool Disarm(nint h)
    {
        if (Find(h) is not { State: GenieState.Armed or GenieState.Held } g) return false;
        Remove(g);
        return true;
    }

    /// <summary>Covers the window with its own live picture.</summary>
    public void Hold(nint h)
    {
        if (Find(h) is { State: GenieState.Armed } g && g.Texture is not null) g.State = GenieState.Held;
    }

    /// <summary>The window is minimizing: flow into the icon.</summary>
    public void Start(nint h, ID3D11Device device, ID3D11DeviceContext ctx)
    {
        if (Find(h) is not { State: GenieState.Armed or GenieState.Held } g) return;
        if (FindIcon(h) is null || !g.Freeze(device, ctx)) { Remove(g); Done?.Invoke(h); return; }
        g.State = GenieState.Minimizing;
        g.Progress.Set(0);
        g.Progress.Target = 1.06f; // past the end, so it disappears at speed
        g.Alpha.Set(1);
    }

    /// <summary>Flows out of the icon, or turns around if it is still on its way.</summary>
    public void Toggle(nint h)
    {
        if (Find(h) is not { } g) return;
        switch (g.State)
        {
            case GenieState.Stored:
                g.Progress.Set(1);
                goto case GenieState.Minimizing;
            case GenieState.Minimizing:
                g.State = GenieState.Restoring;
                g.Progress.Target = -0.015f;
                g.Alpha.Set(1);
                break;
            case GenieState.Restoring:
                g.State = GenieState.Minimizing;
                g.Progress.Target = 1.06f;
                break;
        }
    }

    /// <summary>The real window is back on screen.</summary>
    public void WindowRestored(nint h)
    {
        if (Find(h) is not { } g) return;
        if (g.State == GenieState.Landing) g.LandedAt = g.Landing + 0.07f; // a few frames to draw itself
        else if (g.State != GenieState.Armed) { Remove(g); Done?.Invoke(h); } // restored some other way
    }

    private void Remove(Genie g)
    {
        _all.Remove(g);
        g.Dispose();
    }

    /// <summary>Returns true while anything moves or a live picture on screen changed.</summary>
    public bool Update(float dt, ID3D11Device device, IDirect3DDevice winrt)
    {
        bool moving = false;
        OnScreen = false;
        for (int i = _all.Count - 1; i >= 0; i--)
        {
            var g = _all[i];
            if (g.Live is { } live && live.Update(device, winrt, Rectangle.Round(g.Window)) && g.State == GenieState.Held) moving = true;
            if (FindIcon(g.Hwnd) is { } icon) (g.Icon, g.IconSize) = icon;

            switch (g.State)
            {
                case GenieState.Minimizing:
                    g.Progress.Step(dt, 0.46f, 1, 0.0005f);
                    moving = true;
                    if (g.Progress.Value >= 1)
                    {
                        g.Progress.Set(1);
                        g.State = GenieState.Stored;
                        Done?.Invoke(g.Hwnd);
                    }
                    break;

                case GenieState.Restoring:
                    g.Progress.Step(dt, 0.5f, 1, 0.0005f);
                    moving = true;
                    if (g.Progress.Value <= 0)
                    {
                        g.Progress.Set(0);
                        g.State = GenieState.Landing;
                        (g.Landing, g.LandedAt) = (0, 0.7f); // never wait longer than this
                        ReadyToRestore?.Invoke(g.Hwnd);
                    }
                    break;

                case GenieState.Landing:
                    moving = true;
                    g.Landing += dt;
                    if (g.Landing >= g.LandedAt) g.Alpha.Target = 0;
                    g.Alpha.Step(dt, 0.12f, 1, 0.004f);
                    if (g.Alpha.Value <= 0.01f)
                    {
                        Remove(g);
                        Done?.Invoke(g.Hwnd);
                        continue;
                    }
                    break;
            }
            OnScreen |= g.OnScreen;
        }

        int stored = _all.Count(g => g.State == GenieState.Stored);
        for (int i = 0; i < _all.Count && stored > MaxStored; i++)
            if (_all[i].State == GenieState.Stored) { Remove(_all[i--]); stored--; }
        return moving;
    }

    /// <summary>Runs the code once before it matters.</summary>
    public void Rehearse(ID3D11Device device, ID3D11DeviceContext ctx, IDirect3DDevice winrt, RectangleF window, PointF icon, Action draw)
    {
        _all.Add(Genie.Rehearsal(device, ctx, window, icon));
        for (int i = 0; i < 40; i++)
        {
            if (i == 12 || i == 24) Toggle(1);
            Update(1 / 144f, device, winrt);
            _ = Snapshot();
            draw();
        }
        foreach (var g in _all.ToList()) if (g.Hwnd == 1) Remove(g);
        OnScreen = false;
    }

    /// <summary>Drops pictures of windows that no longer exist.</summary>
    public void Prune()
    {
        for (int i = _all.Count - 1; i >= 0; i--)
            if (_all[i].State == GenieState.Stored && !Native.IsWindow(_all[i].Hwnd)) Remove(_all[i]);
    }

    public void Dispose()
    {
        foreach (var g in _all) g.Dispose();
        _all.Clear();
    }
}

/// <summary>The geometry of the effect, shared by drawing and tests.</summary>
internal readonly struct GenieShape
{
    public readonly float Top, Bottom, Funnel, Alpha;

    public GenieShape(RectangleF window, PointF icon, float progress)
    {
        float u = Math.Clamp(progress, 0, 1);
        // First the sides bend towards the icon and the bottom edge reaches for it...
        Funnel = Smooth(u / 0.46f);
        Bottom = Lerp(window.Bottom, icon.Y, Smooth(u / 0.52f));
        // ...then the rest slides down the funnel.
        float t = Smooth((u - 0.14f) / 0.86f);
        Top = Lerp(window.Top, icon.Y, MathF.Pow(t, 1.25f));
        Alpha = 1 - Smooth((u - 0.94f) / 0.06f);
    }

    private static float Lerp(float a, float b, float k) => a + (b - a) * k;

    private static float Smooth(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }
}

/// <summary>Switches Windows' own window animations on or off for single windows.</summary>
internal static class Transitions
{
    private static readonly HashSet<nint> Off = [];

    public static bool Set(nint hwnd, bool off)
    {
        lock (Off) { if (off) Off.Add(hwnd); else Off.Remove(hwnd); }
        int value = off ? 1 : 0;
        return Native.DwmSetWindowAttribute(hwnd, 3 /* TRANSITIONS_FORCEDISABLED */, ref value, 4) == 0;
    }

    public static void RestoreAll()
    {
        nint[] all;
        lock (Off) all = [.. Off];
        foreach (nint h in all) Set(h, false);
    }
}
