using System.Drawing;

namespace LiquidDock;

/// <summary>A slider's travel inside its tile.</summary>
internal sealed class ControlSlider(ControlTarget target, float left, float right)
{
    public const float KnobWidth = 35, KnobHeight = 21, Y = 42;
    public readonly ControlTarget Target = target;
    public readonly float Left = left, Right = right;
    public Spring Value, Grab, Squash;
    public float? Known;
    public bool Dragging;
    public long HoldUntil;
    public float Offset;

    public float KnobAt(float value) => Left + KnobWidth / 2 + value * (Right - Left - KnobWidth);
    public float ValueAt(float x) => Math.Clamp((x - Left - KnobWidth / 2) / (Right - Left - KnobWidth), 0, 1);
}

/// <summary>The control center's layout and what its controls show.</summary>
internal sealed class ControlCenterScene : GlassScene
{
    public const float Width = 4 * Cell + 3 * Gap, Height = 489;

    private readonly ControlSlider[] _sliders;
    private ControlSlider? _drag;
    private bool _editing;

    public ControlCenterScene(float scale) : base(scale)
    {
        var wifi = Add(ControlId.Wifi, 0, 0, 2, 1, Cell / 2, 2.15f);
        var media = Add(ControlId.Media, 2, 0, 2, 2, Big, Curve);
        Round(ControlId.Bluetooth, 0, 1);
        Round(ControlId.Share, 1, 1);
        var focus = Add(ControlId.Focus, 0, 2, 2, 1, Cell / 2, 2.15f);
        Round(ControlId.TaskView, 2, 2);
        Round(ControlId.Cast, 3, 2);
        var display = Add(ControlId.Display, 0, 3, 4, 1, Big, Curve);
        var sound = Add(ControlId.Sound, 0, 4, 4, 1, Big, Curve);
        for (int i = 0; i < 4; i++) Round(ControlId.Slot1 + i, i, 5);
        var edit = new ControlTile(ControlId.Edit, (Width - 96) / 2, 465, 96, 24, 12, 2);
        Add(edit);

        Circle(ControlId.Wifi, wifi, 32, 32, 18);
        Whole(ControlId.WifiMore, wifi);
        Circle(ControlId.Focus, focus, 32, 32, 18);
        Whole(ControlId.FocusMore, focus);
        Circle(ControlId.Previous, media, 33.5f, 117, 18);
        Circle(ControlId.Play, media, 70.5f, 117, 19);
        Circle(ControlId.Next, media, 107.5f, 117, 18);
        Whole(ControlId.Edit, edit);
        Display = new ControlSlider(Track(ControlId.Display, display, 32, 259), 32, 259);
        Circle(ControlId.Output, sound, 267, 42, 13);
        Sound = new ControlSlider(Track(ControlId.Sound, sound, 30, 221), 30, 221);
        _sliders = [Display, Sound];
    }

    private ControlTarget Track(ControlId id, ControlTile tile, float left, float right) =>
        Target(id, tile, new RectangleF(tile.Rect.X + left - 5, tile.Rect.Y + ControlSlider.Y - 16, right - left + 10, 32), 0);

    public override SizeF Size => new(Width, Height);
    public ControlSlider Display { get; }
    public ControlSlider Sound { get; }
    public ControlState State { get; private set; } = new();
    /// <summary>The four controls along the bottom.</summary>
    public IReadOnlyList<string> Slots { get; private set; } = ControlChoice.Defaults;
    public bool Editing => _editing;

    public event Action<ControlId, float>? Slid;

    // ---- Content ----

    public void SetState(ControlState s)
    {
        State = s;
        Changed = true;
        Switch(ControlId.Wifi, s.Wifi == Power.On);
        Switch(ControlId.Bluetooth, s.Bluetooth == Power.On);
        Switch(ControlId.Focus, s.Focus == Power.On);
        Switch(ControlId.Play, s.Media is { Playing: true });
        SwitchSlots();
        Follow(Display, s.Brightness);
        Follow(Sound, s.Muted ? 0 : s.Volume);
    }

    public void SetSlots(IReadOnlyList<string> slots)
    {
        Slots = slots;
        Changed = true;
        SwitchSlots();
    }

    private void SwitchSlots()
    {
        for (int i = 0; i < 4; i++) Switch(ControlId.Slot1 + i, Slots[i] == ControlChoice.DarkMode && State.Dark);
    }

    private void Follow(ControlSlider s, float? value)
    {
        s.Known = value;
        if (s.Dragging || Environment.TickCount64 < s.HoldUntil) return; // the hand knows better
        s.Value.Target = value ?? 0;
        if (!Visible) s.Value.Set(s.Value.Target);
    }

    private void SetEditing(bool on)
    {
        _editing = on;
        Changed = true;
        foreach (var t in Tiles) t.Dim.Target = on && t.Id is not (ControlId.Edit or >= ControlId.Slot1 and <= ControlId.Slot4) ? 0.4f : 1;
    }

    protected override void Opening() => _editing = false;

    /// <summary>Does it have anything to control?</summary>
    public override bool Available(ControlTarget t) => t.Id switch
    {
        ControlId.Wifi => State.Wifi != Power.Missing,
        ControlId.Bluetooth => State.Bluetooth != Power.Missing,
        ControlId.Previous => State.Media is { CanPrevious: true },
        ControlId.Next => State.Media is { CanNext: true },
        ControlId.Play => State.Media is not null,
        ControlId.Display => Display.Known is not null,
        ControlId.Sound => Sound.Known is not null,
        _ => true,
    };

    /// <summary>Can it be used right now?</summary>
    public override bool Enabled(ControlTarget t) => Available(t) && (!_editing || t.Id is ControlId.Edit or >= ControlId.Slot1 and <= ControlId.Slot4);

    private ControlSlider? SliderOf(ControlTarget? t) => Array.Find(_sliders, s => s.Target == t);

    /// <summary>Holding it opens something.</summary>
    protected override bool HasMore(ControlTarget t) => !_editing && t.Id is ControlId.Wifi or ControlId.WifiMore or ControlId.Bluetooth or ControlId.Focus or ControlId.FocusMore
        or ControlId.Output or >= ControlId.Slot1 and <= ControlId.Slot4;

    // ---- Sliders ----

    protected override bool Dragging => _drag is not null;

    protected override bool BeginDrag(ControlTarget t, PointF p)
    {
        if (SliderOf(t) is not { } s) return false;
        float knob = t.Tile.Rect.X + s.KnobAt(s.Value.Value);
        s.Offset = MathF.Abs(p.X - knob) <= ControlSlider.KnobWidth / 2 ? p.X - knob : 0; // keep hold where it was taken
        s.Dragging = true;
        s.Grab.Target = 1;
        _drag = s;
        Drag(s, p.X);
        return true;
    }

    protected override void DragTo(PointF p) => Drag(_drag!, p.X);

    protected override void EndDrag()
    {
        if (_drag is not { } s) return;
        _drag = null;
        s.Dragging = false;
        s.Grab.Target = 0;
        s.HoldUntil = Environment.TickCount64 + 1500; // until Windows reports the new value
    }

    private void Drag(ControlSlider s, float x)
    {
        float v = s.ValueAt(x - s.Offset - s.Target.Tile.Rect.X);
        if (v == s.Value.Target && s.Value.Value == v) return;
        s.Value.Target = v;
        Slid?.Invoke(s.Target.Id, v);
    }

    /// <summary>The wheel moves the slider under the pointer.</summary>
    public override void Wheel(float x, float y, float notches)
    {
        if (!Open || _editing) return;
        var p = Local(x, y);
        foreach (var s in _sliders)
            if (s.Known is not null && s.Target.Tile.Rect.Contains(p)) Nudge(s, notches * 0.04f);
    }

    private void Nudge(ControlSlider s, float by)
    {
        s.Value.Target = Math.Clamp(s.Value.Target + by, 0, 1);
        s.HoldUntil = Environment.TickCount64 + 1500;
        Slid?.Invoke(s.Target.Id, s.Value.Target);
    }

    protected override void Activate(ControlTarget t)
    {
        Bounce(t);
        if (t.Id == ControlId.Edit) SetEditing(!_editing);
        else if (_editing) More(t.Id);
        else Press(t.Id);
    }

    public override void Key(int vk, bool shift)
    {
        if (!Open) return;
        if (vk == VkEscape && _editing) SetEditing(false);
        else if (vk is VkLeft or VkRight && SliderOf(Focused) is { } s) Nudge(s, vk == VkLeft ? -0.05f : 0.05f);
        else if (vk is VkReturn or VkSpace && SliderOf(Focused) is not null) return;
        else base.Key(vk, shift);
        Changed = true;
    }

    protected override bool UpdateOwn(float dt)
    {
        bool moving = false;
        foreach (var s in _sliders)
        {
            moving |= s.Value.Step(dt, s.Dragging ? 0.05f : 0.2f, 1, 0.0004f);
            moving |= s.Grab.Step(dt, s.Grab.Target > 0 ? 0.24f : 0.36f, Calm ? 1 : 0.62f, 0.001f);
            // Squeezed long by speed, like gel, and wobbles out of it.
            s.Squash.Target = s.Dragging && !Calm ? MathF.Min(1, MathF.Abs(s.Value.Velocity) * (s.Right - s.Left) / 900) : 0;
            moving |= s.Squash.Step(dt, 0.16f, 0.5f, 0.004f);
        }
        return moving;
    }
}
