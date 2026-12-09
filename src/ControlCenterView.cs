using System.Drawing;
using System.Numerics;
using Vortice.Direct3D11;

namespace LiquidDock;

/// <summary>Draws the control center's controls.</summary>
internal sealed class ControlCenterView(DockRenderer renderer, ControlCenterScene scene, nint hwnd, float scale) : GlassView(renderer, scene, hwnd, scale)
{
    public new ControlCenterScene Scene { get; } = scene;

    public static Size WindowSize(float scale) => WindowSize(new SizeF(ControlCenterScene.Width, ControlCenterScene.Height), scale);

    protected override void DrawContent(ControlTile t, in Place p, float on)
    {
        switch (t.Id)
        {
            case ControlId.Wifi: DrawWifi(p); break;
            case ControlId.Focus: DrawFocus(p); break;
            case ControlId.Media: DrawMedia(p); break;
            case ControlId.Display: DrawDisplay(p); break;
            case ControlId.Sound: DrawSound(p); break;
            case ControlId.Edit:
                Text(p, Scene.Editing ? "Done" : "Edit Controls", 48, 12, 12.5f, true, true, 90, centred: true);
                break;
            default: DrawRound(t, p, on); break;
        }
    }

    private void DrawRound(ControlTile t, in Place p, float on)
    {
        var glyph = t.Id switch
        {
            ControlId.Bluetooth => GlyphId.BluetoothOff,
            ControlId.Share => GlyphId.Share,
            ControlId.TaskView => GlyphId.TaskView,
            ControlId.Cast => GlyphId.Cast,
            _ => ControlChoice.Of(Scene.Slots[t.Id - ControlId.Slot1]).Glyph,
        };
        float alpha = t.Id == ControlId.Bluetooth && Scene.State.Bluetooth == Power.Missing ? 0.35f : 1;
        // On a lit tile the symbol takes the accent colour, or ink for dark mode.
        var lit = t.Id == ControlId.Bluetooth ? Accent with { W = 0 } : Slate with { W = 0 };
        var ink = Vector4.Lerp(White, lit, on);
        ink.W *= Calmer(t.Targets[0]);
        float k = Lively(t.Targets[0]);
        if (t.Id == ControlId.Bluetooth) Cross(p, GlyphId.BluetoothOff, GlyphId.Bluetooth, t.Targets[0].On.Value, 32, 32, ink, alpha, k);
        else Glyph(p, glyph, 32, 32, ink, alpha, k);
    }

    private void DrawWifi(in Place p)
    {
        var s = Scene.State;
        var circle = Scene.Of(ControlId.Wifi);
        Disc(p, circle, Accent, s.Wifi == Power.Missing ? 0.5f : 1);
        Cross(p, GlyphId.WifiOff, GlyphId.Wifi, circle.On.Value, 32, 32, White, s.Wifi == Power.Missing ? 0.4f : 1, Lively(circle));
        string detail = s.Wifi switch { Power.On => s.Network ?? "Not connected", Power.Off => "Off", _ => "Not available" };
        Text(p, "Wi-Fi", 57, 24.5f, 13, true, false, 78);
        Text(p, detail, 57, 40.5f, 12, false, true, 78);
    }

    private void DrawFocus(in Place p)
    {
        var circle = Scene.Of(ControlId.Focus);
        Disc(p, circle, Indigo, 1);
        Glyph(p, GlyphId.Moon, 32, 32, White, 1, Lively(circle));
        bool on = Scene.State.Focus == Power.On;
        Text(p, "Focus", 57, on ? 24.5f : 32, 13, true, false, 78);
        if (on) Text(p, "On", 57, 40.5f, 12, false, true, 78);
    }

    private void DrawMedia(in Place p)
    {
        var m = Scene.State.Media;
        var half = new Vector2(p.Length(25));
        var at = p.At(39, 39);
        if (m?.Art is { } art)
        {
            _ctx.PSSetShaderResource(0, Image(art, art.Size, art.Size, art.Mips));
            Box(_psArt, at, half, 16 * _s, p.Length(13), p.Alpha, new Ink { Power = 2.5f });
        }
        else
        {
            Box(_psFill, at, half, 1, p.Length(13), p.Alpha, new Ink { Color = White with { W = 0.17f }, Power = 2.5f });
            if (m is not null) Glyph(p, GlyphId.Note, 39, 39, White, 0.9f);
        }

        if (m is null || m.Artist.Length == 0) Text(p, m?.Title is { Length: > 0 } title ? title : "Now Playing", 16.5f, 92, 13, true, false, 110);
        else
        {
            Text(p, m.Title, 16.5f, 78, 13, true, false, 110);
            Text(p, m.Artist, 16.5f, 93.5f, 11.5f, false, true, 110);
        }
        Button(p, ControlId.Previous, GlyphId.Previous, 33.5f);
        Button(p, ControlId.Play, GlyphId.Play, 70.5f);
        Button(p, ControlId.Next, GlyphId.Next, 107.5f);
    }

    private void Button(in Place p, ControlId id, GlyphId glyph, float x)
    {
        var target = Scene.Of(id);
        float press = target.Press.Value, bounce = Scene.Calm ? 0 : target.Bounce.Value;
        float glow = 0.11f * target.Hover.Value + 0.12f * press;
        // A patch of light comes up behind it.
        if (glow > 0.002f) Fill(p.At(x, 117), p.Length(17) * (Scene.Calm ? 1 : 0.7f + 0.3f * target.Hover.Value + 0.05f * press), p.Alpha, White with { W = glow }, 2);
        // Without anything playing the keys stay, as in the reference, but quieter.
        float alpha = Scene.State.Media is null || Scene.Available(target) ? 1 : 0.35f;
        float k = 1 + 0.06f * target.Hover.Value - 0.12f * press + 0.4f * bounce;
        if (Scene.Calm) k = 1;
        if (id == ControlId.Play) { Cross(p, GlyphId.Play, GlyphId.Pause, target.On.Value, x, 117, White, alpha, k, shrink: 0.5f); return; }
        // The skip keys dart the way they skip.
        float way = id == ControlId.Next ? 1 : -1;
        var dart = p with { Move = p.Move + new Vector2(way * (2 * press + 9 * bounce) * _s, 0) };
        Glyph(Scene.Calm ? p : dart, glyph, x, 117, White with { W = Calmer(target) }, alpha, k);
    }

    private void DrawDisplay(in Place p)
    {
        Text(p, "Display", 16, 18.5f, 13, true, false, 200);
        float alpha = Scene.Display.Known is null ? 0.4f : 1;
        Glyph(p, GlyphId.SunSmall, 21, 42, White, alpha);
        Glyph(p, GlyphId.SunLarge, 272, 42, White, alpha);
        Slider(p, Scene.Display, alpha);
    }

    private void DrawSound(in Place p)
    {
        Text(p, "Sound", 16, 18.5f, 13, true, false, 200);
        float alpha = Scene.Sound.Known is null ? 0.4f : 1;
        Glyph(p, Scene.State.Muted ? GlyphId.SpeakerMuted : GlyphId.SpeakerLow, 20, 42, White, alpha);
        Glyph(p, GlyphId.SpeakerHigh, 236, 42, White, alpha);
        Slider(p, Scene.Sound, alpha);

        var output = Scene.Of(ControlId.Output);
        float k = Lively(output);
        Fill(p.At(267, 42), p.Length(13) * (Scene.Calm ? 1 : 1 + 0.06f * output.Hover.Value + 0.06f * output.Press.Value), p.Alpha, White with { W = 0.20f + 0.08f * output.Hover.Value + 0.12f * output.Press.Value }, 2);
        Glyph(p, GlyphId.Output, 267, 42, White, 1, k);
    }

    private void Slider(in Place p, ControlSlider s, float alpha)
    {
        float value = Math.Clamp(s.Value.Value, 0, 1), y = ControlSlider.Y;
        Vector2 a = p.At(s.Left, y), b = p.At(s.Right, y);
        // The knob glides between pixels, so it isn't rounded like everything else.
        var knob = new Vector2(a.X + (s.KnobAt(value) - s.Left) / (s.Right - s.Left) * (b.X - a.X), a.Y);
        float h = p.Length(4 + 0.8f * s.Grab.Value);
        Box(_psFill, (a + b) / 2, new Vector2((b.X - a.X) / 2, h), 1, h, p.Alpha * alpha, new Ink { Power = 2 }, paramA: 1);
        if (s.Known is null) return;
        // Held, the knob lifts into a larger, clear lens. Speed draws it out.
        float hold = s.Grab.Value, squash = s.Squash.Value;
        float grow = Scene.Calm ? 1 : 1 + 0.06f * s.Target.Hover.Value * (1 - hold) + 0.32f * hold;
        var half = new Vector2(p.Length(ControlSlider.KnobWidth / 2) * (1 + 0.16f * squash), p.Length(ControlSlider.KnobHeight / 2) * (1 - 0.12f * squash)) * grow;
        // Ends just under the knob, which can be see-through.
        float end = knob.X - half.X + 1.5f * h;
        if (end > a.X + 2 * h) Box(_psFill, new Vector2((a.X + end) / 2, a.Y), new Vector2((end - a.X) / 2, h), 1, h, p.Alpha * alpha, new Ink { Color = White with { W = 0.97f }, Power = 2 });
        Box(_psLens, knob, half, 14 * _s, half.Y, p.Alpha * alpha, new Ink { Color = new Vector4(knob.X, a.X, b.X, h), Power = 2.2f, On = Math.Clamp(hold, 0, 1) }, paramB: 0.14f + 0.04f * s.Target.Hover.Value + 0.10f * hold);
    }
}
