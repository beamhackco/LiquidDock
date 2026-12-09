using System.Drawing;
using System.Globalization;

namespace LiquidDock;

/// <summary>
/// One month in a culture's own calendar and language, with the week starting on its day.
/// </summary>
internal sealed class CalendarMonth
{
    public const int Weeks = 6, Days = 7 * Weeks;

    private readonly CultureInfo _culture;

    /// <summary>Its first day.</summary>
    public DateTime Start { get; }
    /// <summary>The first day shown, which can belong to the month before.</summary>
    public DateTime First { get; }
    public string Title { get; }

    public CalendarMonth(DateTime day, CultureInfo culture)
    {
        _culture = culture;
        var c = culture.Calendar;
        Start = StartOf(day.Date, c);
        int before = ((int)c.GetDayOfWeek(Start) - (int)culture.DateTimeFormat.FirstDayOfWeek + 7) % 7;
        First = c.AddDays(Start, -before);
        Title = Start.ToString(culture.DateTimeFormat.YearMonthPattern, culture);
    }

    private static DateTime StartOf(DateTime d, Calendar c) => c.AddDays(d, 1 - c.GetDayOfMonth(d));

    public DateTime this[int i] => _culture.Calendar.AddDays(First, i);
    public int Number(int i) => _culture.Calendar.GetDayOfMonth(this[i]);
    public bool Within(int i) => StartOf(this[i], _culture.Calendar) == Start;

    /// <summary>The name of a column, as short as the language has it.</summary>
    public string Weekday(int column) => _culture.DateTimeFormat.ShortestDayNames[((int)_culture.DateTimeFormat.FirstDayOfWeek + column) % 7];
    public bool Weekend(int column) => ((int)_culture.DateTimeFormat.FirstDayOfWeek + column) % 7 is 0 or 6;

    /// <summary>The same day some months away, or the last one if that month is shorter. Null past what the calendar knows.</summary>
    public static DateTime? Shift(DateTime day, int months, CultureInfo culture) => Safe(() => culture.Calendar.AddMonths(day, months), culture);
    public static DateTime? ShiftYear(DateTime day, int years, CultureInfo culture) => Safe(() => culture.Calendar.AddYears(day, years), culture);
    public static DateTime? ShiftDay(DateTime day, int days, CultureInfo culture) => Safe(() => culture.Calendar.AddDays(day, days), culture);

    private static DateTime? Safe(Func<DateTime> f, CultureInfo culture)
    {
        try
        {
            var d = f();
            // Two months of room, for the days shown around the month.
            return d > culture.Calendar.MinSupportedDateTime.AddDays(70) && d < culture.Calendar.MaxSupportedDateTime.AddDays(-70) ? d : null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

/// <summary>The date panel: today, a month, and ways on to Windows' own pages.</summary>
internal sealed class CalendarScene : GlassScene
{
    public const float Width = 4 * Cell + 3 * Gap, Height = Cell + Gap + MonthHeight + Gap + Cell;
    public const float MonthHeight = 288, DayRadius = 16;

    private readonly CultureInfo _culture;

    public CalendarScene(float scale, CultureInfo culture, DateTime now) : base(scale)
    {
        _culture = culture;
        Now = now;
        Selected = now.Date;
        Month = new CalendarMonth(now, culture);

        var head = Add(new ControlTile(ControlId.Today, 0, 0, Width, Cell, Big, Curve));
        var month = Add(new ControlTile(ControlId.Month, 0, Cell + Gap, Width, MonthHeight, Big, Curve));
        float foot = Cell + Gap + MonthHeight + Gap;
        var notes = Add(new ControlTile(ControlId.Notifications, 0, foot, 2 * Pitch - Gap, Cell, Cell / 2, 2.15f));
        var clock = Add(new ControlTile(ControlId.ClockApp, 2 * Pitch, foot, Cell, Cell, Cell / 2, 2));
        var app = Add(new ControlTile(ControlId.CalendarApp, 3 * Pitch, foot, Cell, Cell, Cell / 2, 2));
        Whole(ControlId.Today, head);
        Circle(ControlId.MonthBack, month, 231, 27, 14);
        Circle(ControlId.MonthNext, month, 267, 27, 14);
        for (int i = 0; i < CalendarMonth.Days; i++)
        {
            var at = DayAt(i);
            Circle(ControlId.Day + i, month, at.X, at.Y, DayRadius);
        }
        Whole(ControlId.Notifications, notes);
        Whole(ControlId.ClockApp, clock);
        Whole(ControlId.CalendarApp, app);
        Mark();
    }

    /// <summary>The centre of a day, inside the month's tile.</summary>
    public static PointF DayAt(int i) => new(ColumnAt(i % 7), 87 + i / 7 * 34);
    public static float ColumnAt(int column) => 12 + (Width - 24) / 7 * (column + 0.5f);

    public override SizeF Size => new(Width, Height);
    public CultureInfo Culture => _culture;
    public DateTime Now { get; private set; }
    public DateTime Selected { get; private set; }
    public CalendarMonth Month { get; private set; }
    /// <summary>The month that is sliding away, and which way the new one comes in: 1 from the right.</summary>
    public CalendarMonth? Leaving { get; private set; }
    public int Way { get; private set; }
    /// <summary>0 to 1: how far the new month has come in.</summary>
    public float Turned => _turn.Value;

    private Spring _turn = new(1);

    public bool IsToday(int i) => Month[i].Date == Now.Date;
    public bool IsSelected(int i) => Month[i].Date == Selected;

    /// <summary>Whole days from today.</summary>
    public int Away => (Selected - Now.Date).Days;

    public string Weekday => Selected.ToString("dddd", _culture);
    public string LongDate => Selected.ToString("d MMMM yyyy", _culture);
    public string Time => Now.ToString(_culture.DateTimeFormat.ShortTimePattern, _culture);

    /// <summary>The time moved on; at midnight the marked day moves too, unless another one was chosen.</summary>
    public void SetNow(DateTime now)
    {
        bool midnight = now.Date != Now.Date, follow = Selected == Now.Date;
        if (!midnight && now.Hour == Now.Hour && now.Minute == Now.Minute) { Now = now; return; }
        Now = now;
        Changed = true;
        if (!midnight) return;
        if (follow) Select(now.Date);
        else Mark();
    }

    protected override void Opening()
    {
        // Always opens on today.
        Selected = Now.Date;
        Month = new CalendarMonth(Now, _culture);
        Leaving = null;
        _turn.Set(1);
        Mark(atOnce: true);
    }

    /// <summary>Shows a day, turning to its month if needed.</summary>
    public void Select(DateTime day)
    {
        Selected = day.Date;
        GoTo(day);
        Mark();
    }

    private void GoTo(DateTime day)
    {
        var next = new CalendarMonth(day, _culture);
        Changed = true;
        if (next.Start == Month.Start) return;
        Way = next.Start > Month.Start ? 1 : -1;
        Leaving = Month;
        Month = next;
        // Turning again before the last turn has ended carries its speed along.
        _turn.Value = Calm ? 1 : 0;
        _turn.Target = 1;
        Mark(atOnce: true);
    }

    private void Turn(int months)
    {
        if (CalendarMonth.Shift(Month.Start, months, _culture) is { } d) GoTo(d);
    }

    private void Mark(bool atOnce = false)
    {
        for (int i = 0; i < CalendarMonth.Days; i++)
        {
            var t = Of(ControlId.Day + i);
            t.On.Target = IsSelected(i) ? 1 : 0;
            if (atOnce) t.On.Set(t.On.Target);
        }
    }

    // ---- What its buttons do ----

    private static bool IsDay(ControlTarget t) => t.Id is >= ControlId.Day;

    protected override bool HasMore(ControlTarget t) => t.Id is ControlId.Today or ControlId.Notifications or ControlId.ClockApp or ControlId.CalendarApp;

    protected override void Activate(ControlTarget t)
    {
        Bounce(t);
        switch (t.Id)
        {
            case ControlId.Today: Select(Now.Date); break;
            case ControlId.MonthBack: Turn(-1); break;
            case ControlId.MonthNext: Turn(1); break;
            case >= ControlId.Day: Select(Month[t.Id - ControlId.Day]); break;
            default: Press(t.Id); break;
        }
    }

    /// <summary>The wheel over the month turns it.</summary>
    public override void Wheel(float x, float y, float notches)
    {
        if (!Open || !Of(ControlId.MonthBack).Tile.Rect.Contains(Local(x, y))) return;
        if (notches != 0) Turn(notches > 0 ? -1 : 1);
    }

    // ---- Keyboard: the keys a grid of dates is expected to have ----

    /// <summary>The whole month is one stop, at the selected day.</summary>
    protected override bool TabStop(ControlTarget t) => !IsDay(t) || (t.Id - ControlId.Day) is var i && IsSelected(i);

    public override void Key(int vk, bool shift)
    {
        if (!Open) return;
        bool onDays = Focused is null || IsDay(Focused);
        DateTime? to = !onDays ? null : vk switch
        {
            VkLeft => CalendarMonth.ShiftDay(Selected, -1, _culture),
            VkRight => CalendarMonth.ShiftDay(Selected, 1, _culture),
            VkUp => CalendarMonth.ShiftDay(Selected, -7, _culture),
            VkDown => CalendarMonth.ShiftDay(Selected, 7, _culture),
            VkHome => CalendarMonth.ShiftDay(Selected, -Column(Selected), _culture),
            VkEnd => CalendarMonth.ShiftDay(Selected, 6 - Column(Selected), _culture),
            VkPageUp => shift ? CalendarMonth.ShiftYear(Selected, -1, _culture) : CalendarMonth.Shift(Selected, -1, _culture),
            VkPageDown => shift ? CalendarMonth.ShiftYear(Selected, 1, _culture) : CalendarMonth.Shift(Selected, 1, _culture),
            _ => null,
        };
        if (to is not { } day)
        {
            bool dayKey = onDays && vk is >= VkPageUp and <= VkDown;
            if (!dayKey) base.Key(vk, shift); // at the end of what the calendar knows, nothing moves
            return;
        }
        Select(day);
        for (int i = 0; i < CalendarMonth.Days; i++) if (IsSelected(i)) Focused = Of(ControlId.Day + i);
        Changed = true;
    }

    private int Column(DateTime d) => ((int)_culture.Calendar.GetDayOfWeek(d) - (int)_culture.DateTimeFormat.FirstDayOfWeek + 7) % 7;

    protected override bool UpdateOwn(float dt)
    {
        bool moving = _turn.Step(dt, 0.34f, 1, 0.002f);
        if (!moving) Leaving = null;
        return moving;
    }
}
