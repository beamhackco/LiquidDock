using System.Drawing;
using System.Numerics;

namespace LiquidDock;

/// <summary>Draws the date panel.</summary>
internal sealed class CalendarView(DockRenderer renderer, CalendarScene scene, nint hwnd, float scale) : GlassView(renderer, scene, hwnd, scale)
{
    private const float Slide = 26; // how far a month comes in from, in DIPs

    public new CalendarScene Scene { get; } = scene;

    public static Size WindowSize(float scale) => WindowSize(new SizeF(CalendarScene.Width, CalendarScene.Height), scale);

    protected override void DrawContent(ControlTile t, in Place p, float on)
    {
        switch (t.Id)
        {
            case ControlId.Today: DrawHead(p); break;
            case ControlId.Month: DrawMonth(p); break;
            case ControlId.Notifications:
                var bell = t.Targets[0];
                Fill(p.At(32, 32), p.Length(18), p.Alpha, White with { W = 0.21f + 0.07f * bell.Hover.Value + 0.12f * bell.Press.Value }, 2);
                Glyph(p, GlyphId.Bell, 32, 32, White, 1, Lively(bell));
                Text(p, "Notifications", 57, 32, 13, true, false, 80);
                break;
            case ControlId.ClockApp: Glyph(p, GlyphId.Clock, 32, 32, White with { W = Calmer(t.Targets[0]) }, 1, Lively(t.Targets[0])); break;
            case ControlId.CalendarApp: Glyph(p, GlyphId.Calendar, 32, 32, White with { W = Calmer(t.Targets[0]) }, 1, Lively(t.Targets[0])); break;
        }
    }

    private void DrawHead(in Place p)
    {
        int away = Scene.Away;
        string when = away switch { 0 => "", 1 => " · tomorrow", -1 => " · yesterday", > 0 => $" · in {away:N0} days", _ => $" · {-away:N0} days ago" };
        Text(p, Scene.Weekday + when, 18, 23, 13, true, false, 176);
        Text(p, Scene.LongDate, 18, 42, 12.5f, false, true, 176);
        Text(p, Scene.Time, CalendarScene.Width - 18, 32, 28, true, false, 110, right: true);
    }

    private void DrawMonth(in Place p)
    {
        Chevron(p, ControlId.MonthBack, GlyphId.Back, 231, -1);
        Chevron(p, ControlId.MonthNext, GlyphId.Forward, 267, 1);
        for (int c = 0; c < 7; c++)
            Text(p with { Alpha = p.Alpha * (Scene.Month.Weekend(c) ? 0.6f : 0.85f) }, Scene.Month.Weekday(c), CalendarScene.ColumnAt(c), 59, 11, true, true, 34, centred: true);

        float t = Math.Clamp(Scene.Turned, 0, 1);
        if (Scene.Leaving is { } old && t < 1)
            DrawDays(p with { Move = p.Move - new Vector2(Scene.Way * Slide * t * _s, 0), Alpha = p.Alpha * MathF.Max(0, 1 - 2.6f * t) }, old, current: false);
        DrawDays(Scene.Leaving is null ? p : p with { Move = p.Move + new Vector2(Scene.Way * Slide * (1 - t) * _s, 0), Alpha = p.Alpha * Math.Clamp((t - 0.3f) / 0.7f, 0, 1) }, Scene.Month, current: true);
    }

    private void Chevron(in Place p, ControlId id, GlyphId glyph, float x, float way)
    {
        var target = Scene.Of(id);
        float press = target.Press.Value, bounce = Scene.Calm ? 0 : target.Bounce.Value;
        float light = 0.12f + 0.10f * target.Hover.Value + 0.12f * press;
        Fill(p.At(x, 27), p.Length(14) * (Scene.Calm ? 1 : 1 + 0.06f * target.Hover.Value + 0.05f * press), p.Alpha, White with { W = light }, 2);
        // Darts the way it turns.
        var dart = Scene.Calm ? p : p with { Move = p.Move + new Vector2(way * (1.2f * press + 7 * bounce) * _s, 0) };
        Glyph(dart, glyph, x, 27, White);
    }

    private void DrawDays(in Place p, CalendarMonth month, bool current)
    {
        Text(p, month.Title, 18, 27, 15, true, false, 180);
        for (int i = 0; i < CalendarMonth.Days; i++)
        {
            var at = CalendarScene.DayAt(i);
            bool within = month.Within(i);
            var target = Scene.Of(ControlId.Day + i);
            if (current)
            {
                // Today is solid white, which shows on glass of any colour; the chosen day is glass,
                // and a hovered one just lights up.
                bool today = Scene.IsToday(i);
                float chosen = target.On.Value, hover = target.Hover.Value, press = target.Press.Value;
                float r = p.Length(CalendarScene.DayRadius) * (Scene.Calm ? 1 : 1 + 0.05f * hover + 0.05f * press + 0.12f * target.Bounce.Value);
                if (today) Fill(p.At(at.X, at.Y), r * 0.94f, p.Alpha * (within ? 1 : 0.5f), White with { W = 0.96f }, 2);
                float glass = 0.13f * hover + 0.14f * press + 0.26f * chosen;
                if (glass > 0.002f && !today) Fill(p.At(at.X, at.Y), r * (Scene.Calm ? 1 : 0.8f + 0.2f * MathF.Max(chosen, hover)), p.Alpha, White with { W = MathF.Min(0.45f, glass) }, 2);
                if (today && chosen > 0.01f) Ring(p.At(at.X, at.Y), r * (0.94f + 0.06f * chosen) + 1.5f * _s * chosen, p.Alpha * chosen * 0.75f);
            }
            float alpha = within ? month.Weekend(i % 7) ? 0.78f : 1 : 0.36f;
            bool lit = current && Scene.IsToday(i);
            if (lit) alpha = 1;
            float k = current && !Scene.Calm ? 1 + 0.5f * target.Bounce.Value : 1;
            Text(p with { Alpha = p.Alpha * alpha, K = p.K * k }, month.Number(i).ToString(Scene.Culture), at.X, at.Y, 13, lit || current && Scene.IsSelected(i), false, 34, centred: true, ink: lit ? Accent with { W = 0 } : null);
        }
    }

    private void Ring(Vector2 centre, float radius, float alpha) =>
        Box(_psFill, centre, new Vector2(radius), 1, radius, alpha, new Ink { Color = White, Power = 2, Ring = 1.5f * _s });
}
