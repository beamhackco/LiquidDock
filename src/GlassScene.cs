using System.Drawing;

namespace LiquidDock;

/// <summary>Everything in the glass panels that can be pressed or slid.</summary>
internal enum ControlId
{
    Wifi, WifiMore, Bluetooth, Share, Focus, FocusMore, TaskView, Cast, Previous, Play, Next, Media,
    Display, Sound, Output, Slot1, Slot2, Slot3, Slot4, Edit,
    Today, Month, MonthBack, MonthNext, Notifications, ClockApp, CalendarApp,
    /// <summary>The first of the calendar's days; the others follow.</summary>
    Day,
}

/// <summary>One piece of glass. Lengths are in DIPs, from the corner of the controls.</summary>
internal sealed class ControlTile(ControlId id, float x, float y, float w, float h, float radius, float curve)
{
    public readonly ControlId Id = id;
    public readonly RectangleF Rect = new(x, y, w, h);
    public readonly float Radius = radius, Curve = curve;
    public readonly List<ControlTarget> Targets = [];
    public Spring Show, Dim = new(1);
    /// <summary>The pointer is over it, it is pressed, it has been held for a while, it has popped.</summary>
    public Spring Hover, Press, Hold, Pop;
    /// <summary>How far it is pulled towards the pointer, in DIPs.</summary>
    public Spring LeanX, LeanY;
    public float Delay;

    /// <summary>A single button, rather than several controls on one piece of glass.</summary>
    public bool Single => Targets.Count == 1 && Targets[0].Rect == Rect;
    /// <summary>A round button with just a symbol.</summary>
    public bool Symbol => Single && Rect.Width == Rect.Height;
    /// <summary>How far it is raised, 0 to 1.</summary>
    public float Depth => 0.25f * Hover.Value + 0.30f * Press.Value + 0.35f * Hold.Value + 0.10f * Pop.Value;

    /// <summary>
    /// How much larger it is now. The same few DIPs for any size, and always less than
    /// the gap, so nothing balloons or crowds its neighbours.
    /// </summary>
    /// <param name="hover">Count the growth under the pointer. Not for text, which must stay sharp.</param>
    public (float X, float Y) Swell(bool hover)
    {
        float size = MathF.Max(Rect.Width, Rect.Height);
        float grow = (hover ? (Single ? 1.6f : 0.9f) * Hover.Value : 0) + 1.7f * Press.Value + 1.6f * Hold.Value + 1.6f * Pop.Value;
        float k = 1 + 2 * grow / size, pull = ControlCenterScene.Cell / size;
        float x = MathF.Abs(LeanX.Value) * pull, y = MathF.Abs(LeanY.Value) * pull; // stretches the way it is pulled
        return (k + 0.010f * x - 0.005f * y, k + 0.010f * y - 0.005f * x);
    }

    /// <summary>Reaches halfway to its neighbours, so nothing flickers on the way from one to the next.</summary>
    public bool Contains(PointF p) => ControlTarget.Inside(RectangleF.Inflate(Rect, 6, 6), Radius + 6, p.X, p.Y);
}

/// <summary>Something inside a tile that takes the pointer.</summary>
internal sealed class ControlTarget(ControlId id, ControlTile tile, RectangleF rect, float radius)
{
    public readonly ControlId Id = id;
    public readonly ControlTile Tile = tile;
    public readonly RectangleF Rect = rect;
    public readonly float Radius = radius;
    public Spring Hover, Press, On;
    /// <summary>The symbol's little jump when it does its work.</summary>
    public Spring Bounce;
    /// <summary>Where it was switched, which is where its light spreads from.</summary>
    public PointF SwitchedAt = new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    public bool Contains(float x, float y) => Rect == Tile.Rect ? Tile.Contains(new PointF(x, y)) : Inside(Rect, Radius, x, y);

    public static bool Inside(RectangleF r, float radius, float x, float y)
    {
        if (!r.Contains(x, y)) return false;
        float dx = MathF.Max(0, MathF.Max(r.Left + radius - x, x - (r.Right - radius)));
        float dy = MathF.Max(0, MathF.Max(r.Top + radius - y, y - (r.Bottom - radius)));
        return dx * dx + dy * dy <= radius * radius;
    }
}

/// <summary>
/// A panel made of pieces of glass: its motion, light and pointer logic. No drawing and no
/// Windows calls, so it can be driven by tests. Lives on the render thread.
/// </summary>
internal abstract class GlassScene(float scale)
{
    // Measured from the reference: everything sits on a grid of round cells.
    public const float Cell = 64, Gap = 13, Pitch = Cell + Gap;
    /// <summary>Room around the panel for shadows and overshoot.</summary>
    public const float Margin = 40;
    protected const float Big = 28, Curve = 2.5f;

    /// <summary>Holding a control this long pops it; letting go then opens its details. Seconds.</summary>
    public const float HoldTime = 0.5f;
    private const float HoldStart = 0.12f; // an ordinary click ends before this

    private readonly float _scale = scale;
    private readonly List<ControlTile> _tiles = [];
    private readonly List<ControlTarget> _targets = []; // the ones on top first
    private ControlTarget? _pressed, _over, _focus;
    private bool _open;
    private float _age;

    private PointF _pointer, _grip; // where the pointer is, and where it went down
    private bool _near, _popped;
    private float _held;
    private ControlTile? _overTile;
    private Spring _lampX, _lampY, _lamp, _touch, _spread;
    private PointF _touchAt;

    protected ControlTile Add(ControlTile t)
    {
        _tiles.Add(t);
        return t;
    }

    protected ControlTile Add(ControlId id, int column, int row, int columns, int rows, float radius, float curve)
    {
        var t = new ControlTile(id, column * Pitch, row * Pitch, columns * Pitch - Gap, rows * Pitch - Gap, radius, curve);
        _tiles.Add(t);
        return t;
    }

    protected void Round(ControlId id, int column, int row) => Whole(id, Add(id, column, row, 1, 1, Cell / 2, 2));

    protected ControlTarget Target(ControlId id, ControlTile tile, RectangleF rect, float radius)
    {
        var t = new ControlTarget(id, tile, rect, radius);
        tile.Targets.Add(t);
        _targets.Add(t);
        return t;
    }

    protected void Whole(ControlId id, ControlTile tile) => Target(id, tile, tile.Rect, tile.Radius);
    protected void Circle(ControlId id, ControlTile tile, float x, float y, float r) =>
        Target(id, tile, new RectangleF(tile.Rect.X + x - r, tile.Rect.Y + y - r, 2 * r, 2 * r), r);
    public IReadOnlyList<ControlTile> Tiles => _tiles;
    /// <summary>In DIPs.</summary>
    public abstract SizeF Size { get; }
    public bool Open => _open;
    public bool Visible => _tiles.Exists(t => t.Show.Value > 0.002f);
    /// <summary>What the keyboard would press, once the keyboard has been used.</summary>
    public ControlTarget? Focused { get => _focus; protected set => _focus = value; }
    /// <summary>Animations are switched off in Windows.</summary>
    public bool Calm { get; set; }
    /// <summary>Where the dock's icon is, so the controls can grow out of it. From the corner of the controls.</summary>
    public PointF Anchor { get; private set; }
    /// <summary>The light that follows the pointer over all the glass.</summary>
    public (PointF At, float Strength) PointerLight => (new PointF(_lampX.Value, _lampY.Value), _lamp.Value);
    /// <summary>The light that starts under a press and spreads.</summary>
    public (PointF At, float Strength, float Spread) TouchLight => (_touchAt, MathF.Max(0, _touch.Value), _spread.Value);
    /// <summary>Set when something must be drawn although nothing moves.</summary>
    public bool Changed { get; set; }

    public event Action<ControlId>? Pressed;
    /// <summary>Right click.</summary>
    public event Action<ControlId>? MoreWanted;
    /// <summary>The pointer or the keyboard asked to close it.</summary>
    public event Action? CloseWanted;

    public ControlTarget Of(ControlId id) => _targets.Find(t => t.Id == id)!;

    protected void Switch(ControlId id, bool on)
    {
        var t = Of(id);
        t.On.Target = on ? 1 : 0;
        if (!Visible) t.On.Set(t.On.Target);
    }

    // ---- What each panel decides for itself ----

    /// <summary>Does it have anything to control?</summary>
    public virtual bool Available(ControlTarget t) => true;
    /// <summary>Can it be used right now?</summary>
    public virtual bool Enabled(ControlTarget t) => Available(t);
    /// <summary>Holding it opens something.</summary>
    protected virtual bool HasMore(ControlTarget t) => false;
    /// <summary>The Tab key stops here.</summary>
    protected virtual bool TabStop(ControlTarget t) => Enabled(t);
    /// <summary>Takes the pointer itself from here on, instead of being pressed.</summary>
    protected virtual bool BeginDrag(ControlTarget t, PointF p) => false;
    protected virtual bool Dragging => false;
    protected virtual void DragTo(PointF p) { }
    protected virtual void EndDrag() { }
    protected virtual void Opening() { }
    protected virtual bool UpdateOwn(float dt) => false;
    /// <param name="notches">Of the wheel, up is positive.</param>
    public virtual void Wheel(float x, float y, float notches) { }

    protected virtual void Activate(ControlTarget t)
    {
        Bounce(t);
        Press(t.Id);
    }

    protected void Bounce(ControlTarget t) { if (!Calm) t.Bounce.Velocity = 8; }
    protected void Press(ControlId id) => Pressed?.Invoke(id);
    protected void More(ControlId id) => MoreWanted?.Invoke(id);
    protected void AskToClose() => CloseWanted?.Invoke();

    // ---- Opening and closing ----

    /// <param name="anchor">In DIPs from the corner of the controls.</param>
    public void Show(PointF anchor)
    {
        Anchor = anchor;
        _open = true;
        _focus = null;
        _age = 0;
        Opening();
        foreach (var t in _tiles)
        {
            // The nearest pieces start first.
            float dx = t.Rect.X + t.Rect.Width / 2 - anchor.X, dy = t.Rect.Y + t.Rect.Height / 2 - anchor.Y;
            t.Delay = Calm ? 0 : MathF.Sqrt(dx * dx + dy * dy) / 9000;
            t.Dim.Set(1);
            t.Hover.Set(0);
            t.Press.Set(0);
            t.Hold.Set(0);
            t.Pop.Set(0);
            t.LeanX.Set(0);
            t.LeanY.Set(0);
        }
    }

    public void Hide()
    {
        _open = false;
        PointerCancel();
        PointerLeave();
        _focus = null;
    }

    // ---- Pointer, in window pixels ----

    protected PointF Local(float x, float y) => new(x / _scale - Margin, y / _scale - Margin);

    private ControlTarget? TargetAt(PointF p) => _targets.Find(t => t.Contains(p.X, p.Y) && Enabled(t));

    public void PointerMove(float x, float y)
    {
        if (!_open) return;
        var p = Local(x, y);
        _pointer = p;
        _near = Dragging || _pressed is not null || RectangleF.Inflate(new RectangleF(PointF.Empty, Size), Gap, Gap).Contains(p);
        if (Dragging) { DragTo(p); return; }
        var at = TargetAt(p);
        Hover(at);
        _overTile = _tiles.Find(t => t.Contains(p) && t.Targets.Exists(Enabled));
        if (_pressed is { } held)
        {
            bool still = Held(held, p);
            held.Press.Target = still ? 1 : 0; // drag away cancels, drag back re-arms
        }
    }

    /// <summary>A little room around a pressed button, so a moving hand doesn't let go of it.</summary>
    private static bool Held(ControlTarget t, PointF p) => ControlTarget.Inside(RectangleF.Inflate(t.Rect, 12, 12), t.Radius > 0 ? t.Radius + 12 : 0, p.X, p.Y);

    public void PointerLeave()
    {
        if (Dragging) return;
        _near = false;
        _overTile = null;
        Hover(null);
    }

    private void Hover(ControlTarget? t)
    {
        if (t == _over) return;
        if (_over is not null) _over.Hover.Target = 0;
        if (t is not null) t.Hover.Target = 1;
        _over = t;
    }

    public void PointerDown(float x, float y)
    {
        if (!_open) return;
        PointerCancel();
        PointerMove(x, y);
        _focus = null;
        var p = Local(x, y);
        if (TargetAt(p) is not { } t)
        {
            // Between the pieces nothing happens; around them is outside.
            if (!new RectangleF(PointF.Empty, Size).Contains(p)) CloseWanted?.Invoke();
            return;
        }
        (_grip, _touchAt, _held, _popped) = (p, p, 0, false);
        _touch.Target = 1;
        _spread.Set(0);
        _spread.Target = 1;
        if (BeginDrag(t, p)) return;
        _pressed = t;
        t.Press.Target = 1;
    }

    public void PointerUp(float x, float y)
    {
        if (Dragging)
        {
            EndDrag();
            _touch.Target = 0;
            PointerMove(x, y);
            return;
        }
        if (_pressed is not { } t) return;
        bool popped = _popped;
        Release();
        var p = Local(x, y);
        if (_open && Held(t, p) && Enabled(t))
        {
            t.SwitchedAt = p;
            if (popped) MoreWanted?.Invoke(t.Id);
            else Activate(t);
        }
        PointerMove(x, y);
    }

    public void PointerCancel()
    {
        EndDrag();
        Release();
    }

    private void Release()
    {
        if (_pressed is { } t) t.Press.Target = 0;
        _pressed = null;
        _popped = false;
        _touch.Target = 0;
    }

    public void RightClick(float x, float y)
    {
        if (_open && TargetAt(Local(x, y)) is { } t) MoreWanted?.Invoke(t.Id);
    }

    // ---- Keyboard ----

    protected const int VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B, VkSpace = 0x20, VkPageUp = 0x21, VkPageDown = 0x22, VkEnd = 0x23, VkHome = 0x24,
        VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28;

    public virtual void Key(int vk, bool shift)
    {
        if (!_open) return;
        Changed = true;
        switch (vk)
        {
            case VkEscape: CloseWanted?.Invoke(); break;
            case VkTab: FocusNext(shift ? -1 : 1); break;
            case VkLeft or VkUp: FocusNext(-1); break;
            case VkRight or VkDown: FocusNext(1); break;
            case VkReturn or VkSpace when _focus is { } t && Enabled(t):
                t.SwitchedAt = new PointF(t.Rect.X + t.Rect.Width / 2, t.Rect.Y + t.Rect.Height / 2);
                Activate(t);
                break;
        }
    }

    /// <summary>In reading order.</summary>
    protected void FocusNext(int step)
    {
        var order = _targets.Where(TabStop).OrderBy(t => t.Tile.Rect.Y).ThenBy(t => t.Tile.Rect.X).ThenBy(t => t.Rect.X + t.Rect.Width / 2).ToList();
        if (order.Count == 0) return;
        int at = _focus is null ? (step > 0 ? -1 : 0) : order.IndexOf(_focus);
        _focus = order[((at + step) % order.Count + order.Count) % order.Count];
    }

    // ---- Frame ----

    /// <summary>Advances everything. Returns true while anything is still moving.</summary>
    public bool Update(float dt)
    {
        bool moving = false;
        _age += dt;
        foreach (var t in _tiles)
        {
            bool wanted = _open && _age >= t.Delay;
            moving |= _open && !wanted;
            t.Show.Target = wanted ? 1 : 0;
            moving |= t.Show.Step(dt, wanted ? 0.36f : 0.18f, wanted && !Calm ? 0.8f : 1, 0.001f);
            moving |= t.Dim.Step(dt, 0.26f, 1, 0.002f);
        }
        moving |= UpdateHold(dt);
        foreach (var t in _tiles) moving |= UpdateTouch(t, dt);
        foreach (var t in _targets)
        {
            moving |= t.Hover.Step(dt, t.Hover.Target > 0 ? 0.16f : 0.32f, 1, 0.002f);
            moving |= t.Press.Step(dt, t.Press.Target > 0 ? 0.14f : 0.40f, t.Press.Target > 0 ? 1 : Bouncy, 0.001f);
            moving |= t.On.Step(dt, 0.34f, 1, 0.002f);
            moving |= t.Bounce.Step(dt, 0.36f, 0.42f, 0.002f);
        }
        moving |= UpdateOwn(dt);
        return moving | UpdateLight(dt);
    }

    // ---- Glass that answers to the pointer ----

    protected float Bouncy => Calm ? 1 : 0.45f;

    private bool UpdateHold(float dt)
    {
        if (_pressed is not { } t) return false;
        bool on = t.Press.Target > 0;
        _held = on ? _held + dt : 0;
        _popped = on && HasMore(t) && _held >= HoldTime;
        return on && _held < HoldTime + dt; // keep counting
    }

    private bool UpdateTouch(ControlTile t, float dt)
    {
        bool held = _pressed is { } p && p.Tile == t && p.Press.Target > 0;
        bool over = _open && _overTile == t && (_pressed is null || held) && !Dragging;
        // Pressing one of several controls only nudges the glass they share.
        t.Hover.Target = over ? 1 : 0;
        t.Press.Target = !held ? 0 : t.Single || _pressed!.Rect == t.Rect ? 1 : 0.35f;
        t.Hold.Target = held && _held > HoldStart ? t.Press.Target : 0;
        t.Pop.Target = held && _popped ? 1 : 0;

        float x = 0, y = 0;
        if (!Calm && held)
        {
            float limit = t.Symbol ? 10 : 3;
            x = Rubber(_pointer.X - _grip.X, limit) + 1.5f * Side(_grip.X - t.Rect.X, t.Rect.Width);
            y = Rubber(_pointer.Y - _grip.Y, limit) + 1.5f * Side(_grip.Y - t.Rect.Y, t.Rect.Height);
        }
        else if (!Calm && over && t.Symbol)
        {
            x = 1.5f * Side(_pointer.X - t.Rect.X, t.Rect.Width);
            y = 1.5f * Side(_pointer.Y - t.Rect.Y, t.Rect.Height);
        }
        (t.LeanX.Target, t.LeanY.Target) = (x, y);

        bool moving = t.Hover.Step(dt, over ? 0.22f : 0.34f, over && !Calm ? 0.8f : 1, 0.002f);
        moving |= t.Press.Step(dt, held ? 0.15f : 0.42f, held ? 0.9f : Bouncy, 0.001f);
        moving |= t.Hold.Step(dt, held ? 0.55f : 0.40f, held ? 1 : Bouncy, 0.001f);
        moving |= t.Pop.Step(dt, 0.30f, Bouncy, 0.001f);
        float response = held ? 0.10f : over ? 0.18f : 0.42f, damping = held || over ? 1 : Bouncy;
        moving |= t.LeanX.Step(dt, response, damping, 0.01f);
        moving |= t.LeanY.Step(dt, response, damping, 0.01f);
        return moving;
    }

    private bool UpdateLight(float dt)
    {
        _lamp.Target = _open && _near ? 1 : 0;
        if (_near)
        {
            if (_lamp.Value < 0.02f) { _lampX.Set(_pointer.X); _lampY.Set(_pointer.Y); } // lights up where the pointer came in
            (_lampX.Target, _lampY.Target) = (_pointer.X, _pointer.Y);
        }
        if (_pressed is not null || Dragging) _touchAt = _pointer; // stays under the finger
        bool moving = _lampX.Step(dt, 0.07f, 1, 0.02f);
        moving |= _lampY.Step(dt, 0.07f, 1, 0.02f);
        moving |= _lamp.Step(dt, _near ? 0.2f : 0.45f, 1, 0.002f);
        moving |= _touch.Step(dt, _touch.Target > 0 ? 0.08f : 0.5f, 1, 0.002f);
        moving |= _spread.Step(dt, 0.55f, 1, 0.002f);
        return moving;
    }

    /// <summary>-1 at one edge, 1 at the other.</summary>
    private static float Side(float at, float size) => Math.Clamp(2 * at / size - 1, -1, 1);

    /// <summary>Follows the hand with growing resistance.</summary>
    private static float Rubber(float by, float limit) => 0.55f * by * limit / (limit + 0.55f * MathF.Abs(by));
}
