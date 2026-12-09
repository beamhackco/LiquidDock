using System.Drawing;

namespace LiquidDock;

/// <summary>Everything after App sits to the right of the separator.</summary>
internal enum EntryKind { Start, App, Taskbar, Status, Clock, RecycleBin }

/// <summary>What the dock should show. Built off the render thread, never changed afterwards.</summary>
internal sealed record DockEntry(string Key, string Name, EntryKind Kind, bool Pinned, IReadOnlyList<nint> Windows, IconImage Icon, LabelImage Label);

/// <summary>One icon and its animation state. Lives on the render thread.</summary>
internal sealed class DockItem(DockEntry entry)
{
    public DockEntry Entry = entry;
    public Spring X, Presence, Dot, Press, Lift, DragY;
    public bool Removing, Dragging, Thrown;
    public float BounceTime = -1;
    public int BounceHopsLeft;

    // Computed each frame, in window pixels.
    public float DrawX, DrawBottom, DrawSize, DrawAlpha;
}

/// <summary>
/// The dock's layout, motion and pointer logic. No drawing and no Windows calls,
/// so it can be driven by tests.
/// </summary>
internal sealed class DockScene
{
    private GlassStyle _s;
    private readonly float _scale, _winW, _winH;
    private readonly List<DockItem> _items = [];
    private Spring _left, _right, _hover, _pointer, _labelAlpha, _labelX, _labelY, _sepX;
    private Spring _show = new(1);
    private bool _laidOut;

    private bool _inside;
    private float _cx, _cy;
    private DockItem? _pressed, _labelItem;
    private float _downX, _downY, _grabX, _grabY;
    private Spring _catchX, _catchY; // closes the gap between the icon and the hand when a drag starts
    private float _dragVx, _dragVy, _lastDragX, _lastDragY;
    private IReadOnlyList<DockEntry>? _pending;

    public DockScene(GlassStyle style, Size window, float scale)
    {
        (_s, _scale, _winW, _winH) = (style, scale, window.Width, window.Height);
    }

    public IReadOnlyList<DockItem> Items => _items;
    public DockItem? LabelItem => _labelAlpha.Value > 0.002f ? _labelItem : null;
    public float LabelAlpha => _labelAlpha.Value;
    public float LabelX => _labelX.Value;
    public float LabelY => _labelY.Value;
    public float SeparatorX { get; private set; }
    public float SeparatorAlpha { get; private set; }

    /// <summary>The glass panel as currently drawn.</summary>
    public RectangleF Panel { get; private set; }
    /// <summary>Counts layout changes.</summary>
    public int LayoutVersion { get; private set; }
    public float DotY { get; private set; }

    public event Action<DockEntry>? Clicked;
    public event Action<DockEntry>? MiddleClicked;
    /// <summary>The entry is null when the empty glass was clicked.</summary>
    public event Action<DockEntry?>? MenuRequested;
    /// <summary>Keys of the pinned apps in their new order.</summary>
    public event Action<IReadOnlyList<string>>? Reordered;

    private float _fit = 1; // below 1 when all icons wouldn't fit at the chosen size
    /// <summary>Size of everything, relative to 48 px icons.</summary>
    public float K => _s.K * _fit;
    private float Dip(float v) => v * _scale * K;
    private float PanelBottomRest => _winH - MathF.Round(Dip(_s.BottomGap));
    private float PanelHeight => MathF.Round(Dip(_s.PanelHeight));
    private float IconSize => MathF.Round(_s.IconSize * _fit * _scale);
    private float IconInset => MathF.Round((PanelHeight - IconSize) / 2);
    private float HideOffset => (1 - _show.Value) * (PanelHeight + Dip(_s.BottomGap) + Dip(14));

    /// <summary>Area that takes mouse input at rest.</summary>
    public RectangleF RestArea => RectangleF.FromLTRB(_left.Target, PanelBottomRest - PanelHeight, _right.Target, _winH);

    /// <summary>Area that magnified icons can reach.</summary>
    public RectangleF HoverArea
    {
        get
        {
            float grow = Dip(_s.MagnifyRange) * (_s.MagnifyScale - 1) / 2;
            float rise = MathF.Max(0, IconSize * (_s.MagnifyScale - 1) - IconInset) + Dip(4);
            var r = RestArea;
            return RectangleF.FromLTRB(r.Left - grow, r.Top - rise, r.Right + grow, r.Bottom);
        }
    }

    /// <summary>Something else is open right above the dock.</summary>
    public bool LabelsOff { get; set; }

    /// <summary>Where an icon rests, in window pixels.</summary>
    public float RestX(string key) => _items.Find(i => i.Entry.Key == key) is { } item ? item.X.Target : _winW / 2;

    public bool Hovering => _inside || _pressed is not null;
    public bool Visible => _show.Target > 0.5f;

    /// <summary>The icon of a window's app as drawn now: centre and size in window pixels.</summary>
    public (PointF Centre, float Size)? IconOf(nint hwnd)
    {
        foreach (var i in _items)
            if (!i.Removing && i.Entry.Windows.Contains(hwnd)) return (new PointF(i.DrawX, i.DrawBottom - i.DrawSize / 2), i.DrawSize);
        return null;
    }

    /// <summary>Where each window's icon rests, in window pixels.</summary>
    public Dictionary<nint, Rectangle> RestingIcons()
    {
        var map = new Dictionary<nint, Rectangle>();
        int size = (int)IconSize, bottom = (int)(PanelBottomRest - IconInset);
        foreach (var i in _items)
            if (!i.Removing)
                foreach (nint h in i.Entry.Windows) map[h] = new Rectangle((int)(i.X.Target - IconSize / 2), bottom - size, size, size);
        return map;
    }

    /// <summary>Changes size and magnification; everything glides to its new place.</summary>
    public void Configure(GlassStyle style)
    {
        _s = style;
        if (_laidOut) Layout();
    }

    // ---- Content ----

    public void SetEntries(IReadOnlyList<DockEntry> entries)
    {
        if (_pressed is { Dragging: true }) { _pending = entries; return; } // don't shuffle icons under the hand

        foreach (var item in _items)
            if (entries.All(e => e.Key != item.Entry.Key)) { item.Removing = true; item.Presence.Target = 0; }

        // Keep leaving items where they are and put the rest in the new order around them.
        var ordered = new List<DockItem>(entries.Count);
        foreach (var e in entries)
        {
            var item = _items.Find(i => i.Entry.Key == e.Key);
            if (item is null)
            {
                item = new DockItem(e);
                item.Presence.Target = 1;
                if (!_laidOut) item.Presence.Set(1);
                item.Dot.Set(e.Windows.Count > 0 ? 1 : 0);
                item.X.Value = float.NaN; // placed by Layout
            }
            else
            {
                if (e.Windows.Count > item.Entry.Windows.Count) EndBounce(item);
                item.Entry = e;
                item.Removing = false;
                item.Presence.Target = 1;
            }
            item.Dot.Target = e.Windows.Count > 0 ? 1 : 0;
            ordered.Add(item);
        }
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].Removing) ordered.Insert(Math.Min(i, ordered.Count), _items[i]);

        _items.Clear();
        _items.AddRange(ordered);
        Layout();
    }

    private void Layout()
    {
        LayoutVersion++;
        _fit = 1;
        int shown = _items.Count(i => !i.Removing);
        float wanted = Dip(2 * _s.Padding + shown * GlassStyle.BaseIcon + Math.Max(0, shown - 1) * _s.IconGap + _s.IconGap)
            + Dip(_s.MagnifyRange) * (_s.MagnifyScale - 1);
        _fit = MathF.Min(1, (_winW - 24 * _scale) / MathF.Max(1, wanted));
        float icon = IconSize, gap = MathF.Round(Dip(_s.IconGap)), pad = MathF.Round(Dip(_s.Padding));
        float sep = gap + MathF.Max(1, MathF.Round(_scale));
        int count = 0;
        DockItem? firstRight = null;
        foreach (var i in _items)
        {
            if (i.Removing) continue;
            if (i.Entry.Kind > EntryKind.App && count > 0) firstRight ??= i;
            count++;
        }
        bool hasSep = firstRight is not null;
        float total = 2 * pad + count * icon + Math.Max(0, count - 1) * gap + (hasSep ? sep : 0);
        float left = MathF.Round((_winW - total) / 2);

        float x = left + pad;
        foreach (var i in _items)
        {
            if (i.Removing) continue;
            if (i == firstRight)
            {
                _sepX.Target = x + MathF.Floor((sep - gap) / 2) + 0.5f;
                x += sep;
            }
            i.X.Target = x + icon / 2;
            // A new icon grows in place, at its slot.
            if (float.IsNaN(i.X.Value) || !_laidOut) i.X.Set(i.X.Target);
            x += icon + gap;
        }

        _left.Target = left;
        _right.Target = left + total;
        if (!_laidOut) { _left.Set(left); _right.Set(left + total); _sepX.Set(_sepX.Target); }
        _laidOut = true;
    }

    public void SetVisible(bool visible) => _show.Target = visible ? 1 : 0;

    public void Bounce(string key, int hops)
    {
        if (_items.Find(i => i.Entry.Key == key) is not { } item) return;
        item.BounceHopsLeft = Math.Max(item.BounceHopsLeft, hops);
        if (item.BounceTime < 0) item.BounceTime = 0;
    }

    private static void EndBounce(DockItem item) => item.BounceHopsLeft = Math.Min(item.BounceHopsLeft, 1);

    // ---- Pointer ----

    /// <summary>Pointer position in window pixels.</summary>
    public void PointerMove(float x, float y)
    {
        (_cx, _cy) = (x, y);
        if (_pressed is { Dragging: true }) return;

        if (_pressed is { } p)
        {
            float dx = x - _downX, dy = y - _downY;
            if (p.Entry.Kind == EntryKind.App && dx * dx + dy * dy > Dip(6) * Dip(6)) BeginDrag(p);
            else p.Press.Target = ItemAt(x, y) == p ? 1 : 0; // drag away cancels, drag back re-arms
            return;
        }

        bool inside = Visible && IsOver(x, y);
        if (inside && !_inside && _hover.Value < 0.02f) _pointer.Set(x); // start where the pointer came in
        _inside = inside;
    }

    public void PointerLeave() => _inside = false;

    public void PointerDown(float x, float y)
    {
        PointerCancel(); // in case a release never arrived
        PointerMove(x, y);
        if (ItemAt(x, y) is not { } item) return;
        _pressed = item;
        item.Press.Target = 1;
        (_downX, _downY) = (x, y);
        (_grabX, _grabY) = (x - item.DrawX, y - item.DrawBottom);
    }

    public void PointerUp(float x, float y)
    {
        (_cx, _cy) = (x, y);
        if (_pressed is not { } item) return;
        _pressed = null;
        item.Press.Target = 0;
        if (item.Dragging) EndDrag(item);
        else if (ItemAt(x, y) == item && !item.Removing) Clicked?.Invoke(item.Entry);
        PointerMove(x, y);
    }

    public void PointerCancel()
    {
        if (_pressed is not { } item) return;
        _pressed = null;
        item.Press.Target = 0;
        if (item.Dragging) EndDrag(item);
    }

    public void MiddleClick(float x, float y)
    {
        if (ItemAt(x, y) is { Removing: false } item) MiddleClicked?.Invoke(item.Entry);
    }

    public void RequestMenu(float x, float y)
    {
        var item = ItemAt(x, y);
        _inside = false;
        MenuRequested?.Invoke(item is { Removing: false } ? item.Entry : null);
    }

    private bool IsOver(float x, float y)
    {
        if (x >= Panel.Left && x <= Panel.Right && y >= Panel.Top && y <= _winH) return true;
        foreach (var i in _items)
            if (MathF.Abs(x - i.DrawX) <= i.DrawSize / 2 && y <= i.DrawBottom && y >= i.DrawBottom - i.DrawSize) return true;
        return false;
    }

    private DockItem? ItemAt(float x, float y)
    {
        if (!IsOver(x, y)) return null;
        DockItem? best = null;
        float bestDist = float.MaxValue;
        foreach (var i in _items)
        {
            float d = MathF.Abs(x - i.DrawX);
            // Slots touch, so there are no dead gaps between icons.
            if (d < bestDist && d <= (i.DrawSize + Dip(_s.IconGap) * (i.DrawSize / IconSize)) / 2) (best, bestDist) = (i, d);
        }
        return best;
    }

    private void BeginDrag(DockItem item)
    {
        item.Dragging = true;
        item.Press.Target = 0;
        item.Lift.Target = 1;
        // Keep the grab point, but inside the icon at its resting size.
        _grabX = Math.Clamp(_grabX, -IconSize / 2, IconSize / 2);
        _grabY = Math.Clamp(_grabY, -IconSize, 0);
        float restBottom = PanelBottomRest - IconInset;
        (_catchX.Value, _catchX.Velocity) = (item.DrawX - (_cx - _grabX), 0);
        (_catchY.Value, _catchY.Velocity) = (item.DrawBottom - restBottom - (_cy - _grabY - restBottom), 0);
        (_lastDragX, _lastDragY) = (item.DrawX, item.DrawBottom - restBottom);
        _dragVx = _dragVy = 0;
        _inside = false;
    }

    private void UpdateDrag(DockItem item, float dt)
    {
        float restBottom = PanelBottomRest - IconInset;
        float x = _cx - _grabX, dy = _cy - _grabY - restBottom;

        // Follows the hand, with growing resistance away from the dock.
        float min = _left.Value + Dip(_s.Padding), max = _right.Value - Dip(_s.Padding);
        x = x < min ? min - RubberBand(min - x, Dip(140)) : x > max ? max + RubberBand(x - max, Dip(140)) : x;
        dy = dy > 0 ? RubberBand(dy, Dip(20)) : -RubberBand(-dy, Dip(90));
        _catchX.Step(dt, 0.16f, 1, 0.02f);
        _catchY.Step(dt, 0.16f, 1, 0.02f);
        x += _catchX.Value;
        dy += _catchY.Value;

        float k = 1 - MathF.Exp(-dt / 0.03f);
        _dragVx += ((x - _lastDragX) / dt - _dragVx) * k;
        _dragVy += ((dy - _lastDragY) / dt - _dragVy) * k;
        (_lastDragX, _lastDragY) = (x, dy);
        item.X.Value = x;
        item.X.Velocity = 0;
        item.DragY.Set(dy);

        // Pinned apps move within the pinned group; a running app can be dropped into it.
        int from = _items.IndexOf(item), to = from;
        for (int i = 0; i < _items.Count; i++)
        {
            var other = _items[i];
            if (other == item || other.Removing || other.Entry.Kind != EntryKind.App) continue;
            if (item.Entry.Pinned && !other.Entry.Pinned) continue;
            if (i < to && x < other.X.Target) to = i;
            if (i > to && x > other.X.Target) to = i;
        }
        if (to != from)
        {
            _items.RemoveAt(from);
            _items.Insert(to, item);
            Layout();
        }
    }

    private void EndDrag(DockItem item)
    {
        item.Dragging = false;
        item.Thrown = true;
        item.Lift.Target = 0;
        // Carry the hand's speed into the settle so there is no seam.
        item.X.Velocity = Math.Clamp(_dragVx, -Dip(2500), Dip(2500));
        item.DragY.Target = 0;
        item.DragY.Velocity = Math.Clamp(_dragVy, -Dip(2500), Dip(2500));

        int index = _items.IndexOf(item);
        bool beforePinned = _items.Skip(index + 1).Any(i => i.Entry.Pinned && !i.Removing);
        if (item.Entry.Pinned || beforePinned)
        {
            item.Entry = item.Entry with { Pinned = true };
            Reordered?.Invoke(_items.Where(i => i.Entry is { Kind: EntryKind.App, Pinned: true } && !i.Removing).Select(i => i.Entry.Key).ToList());
        }
        if (_pending is { } p) { _pending = null; if (!item.Entry.Pinned) SetEntries(p); }
    }

    private static float RubberBand(float over, float limit) => over * limit * 0.9f / (limit + 0.9f * over);

    // ---- Frame ----

    /// <summary>Advances everything. Returns true while anything is still moving.</summary>
    public bool Update(float dt)
    {
        bool moving = false;
        bool dragging = _pressed is { Dragging: true };
        if (dragging) UpdateDrag(_pressed!, dt);

        _hover.Target = (_inside || _pressed is { Dragging: false }) && Visible ? 1 : 0;
        moving |= _hover.Step(dt, _hover.Target > 0 ? 0.26f : 0.34f, 1, 0.0005f);
        moving |= _show.Step(dt, 0.42f, 1, 0.0005f);
        moving |= _left.Step(dt, 0.38f, 1, 0.02f);
        moving |= _right.Step(dt, 0.38f, 1, 0.02f);
        moving |= _sepX.Step(dt, 0.38f, 1, 0.02f);

        // A trace of smoothing: mice report at a different rate than the screen refreshes.
        if (_inside || _pressed is { Dragging: false }) _pointer.Target = _cx;
        moving |= _pointer.Step(dt, 0.04f, 1, 0.02f);

        for (int n = _items.Count - 1; n >= 0; n--)
        {
            var i = _items[n];
            if (!i.Dragging)
            {
                bool sliding = i.X.Step(dt, 0.38f, i.Thrown ? 0.82f : 1, 0.02f);
                i.Thrown &= sliding;
                moving |= sliding;
            }
            moving |= i.Presence.Step(dt, 0.36f, i.Removing ? 1 : 0.85f, 0.001f);
            moving |= i.Dot.Step(dt, 0.32f, i.Dot.Target > 0 ? 0.75f : 1, 0.002f);
            moving |= i.Press.Step(dt, i.Press.Target > 0 ? 0.1f : 0.24f, 1, 0.002f);
            moving |= i.Lift.Step(dt, 0.28f, 0.85f, 0.001f);
            moving |= i.DragY.Step(dt, 0.36f, 0.82f, 0.02f);
            if (i.Removing && i.Presence.Value <= 0.001f && i != _pressed) { _items.RemoveAt(n); moving = true; }
        }

        // Magnification. Each point x on the resting dock moves to Magnified(x), the
        // integral of the local scale, so spacing and panel edges follow in one smooth
        // function and the point under the pointer stays still.
        // Clamped between the end icons, via the panel edges because those move smoothly.
        float ends = Dip(_s.Padding) + IconSize / 2;
        float m = Math.Clamp(_pointer.Value, _left.Value + ends, MathF.Max(_left.Value + ends, _right.Value - ends));
        float gain = (_s.MagnifyScale - 1) * _hover.Value, range = Dip(_s.MagnifyRange);
        float Magnified(float x) => x + gain * Integral(x - m, range);

        float hide = HideOffset, bottom = PanelBottomRest + hide;
        Panel = RectangleF.FromLTRB(Magnified(_left.Value), bottom - PanelHeight, Magnified(_right.Value), bottom);
        DotY = bottom - Dip(4.5f);
        SeparatorX = Magnified(_sepX.Value);
        SeparatorAlpha = 0;

        foreach (var i in _items)
        {
            float presence = MathF.Max(0, i.Presence.Value);
            float scale = 1 + gain * Window(i.X.Value - m, range) * (1 - i.Lift.Value) + 0.12f * i.Lift.Value;
            float bounce = 0;
            if (i.BounceTime >= 0)
            {
                moving = true;
                i.BounceTime += dt;
                while (i.BounceTime >= _s.BounceSeconds && i.BounceTime >= 0)
                {
                    i.BounceTime -= _s.BounceSeconds;
                    if (--i.BounceHopsLeft <= 0) i.BounceTime = -1; // only ever stops on the ground
                }
                if (i.BounceTime >= 0)
                {
                    float u = i.BounceTime / _s.BounceSeconds;
                    bounce = 4 * Dip(_s.BounceHeight) * u * (1 - u);
                }
            }
            i.DrawX = i.Dragging ? i.X.Value : Magnified(i.X.Value);
            i.DrawSize = IconSize * scale * (0.4f + 0.6f * presence);
            i.DrawAlpha = Math.Clamp(presence, 0, 1);
            i.DrawBottom = bottom - IconInset - bounce + i.DragY.Value - (1 - presence) * IconSize * 0.3f;
            if (i.Entry.Kind > EntryKind.App) SeparatorAlpha = MathF.Max(SeparatorAlpha, i.DrawAlpha);
        }

        moving |= UpdateLabel(dt, dragging);
        return moving || dragging;
    }

    private bool UpdateLabel(float dt, bool dragging)
    {
        var target = _inside && !LabelsOff && !dragging && _pressed is null ? ItemAt(_cx, _cy) : null;
        if (target is { Removing: true }) target = null;
        _labelAlpha.Target = target is null ? 0 : 1;
        if (target is not null && target != _labelItem)
        {
            bool hidden = _labelAlpha.Value < 0.05f || _labelItem is null;
            _labelItem = target;
            _labelX.Value = _labelX.Target = target.DrawX;
            _labelX.Velocity = 0;
            if (hidden) _labelY.Set(target.DrawBottom - target.DrawSize - Dip(4));
        }
        bool moving = _labelAlpha.Step(dt, target is null ? 0.2f : 0.16f, 1, 0.002f);
        if (_labelItem is { } item)
        {
            // Rests on whole pixels so the text is sharp.
            float w = item.Entry.Label.Width;
            _labelX.Target = MathF.Round(item.DrawX - w / 2f) + w / 2f;
            _labelY.Target = MathF.Round(item.DrawBottom - item.DrawSize - Dip(11));
            moving |= _labelX.Step(dt, 0.05f, 1, 0.02f);
            moving |= _labelY.Step(dt, 0.14f, 1, 0.02f);
        }
        return moving;
    }

    /// <summary>Bump: 1 at the pointer, easing to 0 at the edge of the range.</summary>
    private static float Window(float d, float range)
    {
        if (MathF.Abs(d) >= range) return 0;
        float c = MathF.Cos(MathF.PI * d / (2 * range));
        return c * c;
    }

    /// <summary>Integral of <see cref="Window"/> from 0 to d.</summary>
    private static float Integral(float d, float range)
    {
        if (d >= range) return range / 2;
        if (d <= -range) return -range / 2;
        return d / 2 + range / (2 * MathF.PI) * MathF.Sin(MathF.PI * d / range);
    }
}
