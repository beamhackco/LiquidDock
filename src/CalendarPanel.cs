using System.Globalization;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>The date panel of one screen, above the dock's clock. UI thread.</summary>
internal sealed class CalendarPanel : GlassPanel
{
    private const int MinuteTimer = 1;

    private readonly CalendarScene _scene;

    public CalendarPanel(ScreenInfo info, DockEngine engine, Action<Action> onUi)
        : this(info, engine, new CalendarScene(info.Scale, English(), DateTime.Now), onUi) { }

    private CalendarPanel(ScreenInfo info, DockEngine engine, CalendarScene scene, Action<Action> onUi)
        : base("Calendar", info, engine, scene, CalendarView.WindowSize(info.Scale), hwnd => r => new CalendarView(r, scene, hwnd, info.Scale), onUi)
    {
        _scene = scene;
    }

    /// <summary>English, like the rest of the dock, with the user's own first day of the week and way of writing the time.</summary>
    public static CultureInfo English()
    {
        var mine = CultureInfo.CurrentCulture.DateTimeFormat;
        var c = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        c.DateTimeFormat.FirstDayOfWeek = mine.FirstDayOfWeek;
        c.DateTimeFormat.ShortTimePattern = mine.ShortTimePattern;
        c.DateTimeFormat.ShortestDayNames = ["Su", "Mo", "Tu", "We", "Th", "Fr", "Sa"]; // single letters repeat
        return c;
    }

    protected override void Opened(bool open)
    {
        if (open)
        {
            Tick(); // before it opens on today
            SetTimer(Hwnd, MinuteTimer, 1000, 0);
        }
        else KillTimer(Hwnd, MinuteTimer);
    }

    /// <summary>Draws nothing unless the minute changed.</summary>
    private void Tick()
    {
        var now = DateTime.Now;
        _engine.Post(() => _scene.SetNow(now));
    }

    protected override void Do(ControlId id)
    {
        if (Intercept is { } test) { test(id, 0); return; }
        switch (id)
        {
            case ControlId.Notifications: Leave(() => DockApp.WinKey('N')); break;
            case ControlId.ClockApp: Leave(() => Shell.Open("ms-clock:")); break;
            case ControlId.CalendarApp: Leave(() => Shell.Open("outlookcal:")); break;
        }
    }

    protected override void More(ControlId id)
    {
        if (Intercept is { } test) { test(id, 1); return; }
        switch (id)
        {
            case ControlId.Notifications: Leave(() => Shell.Open("ms-settings:notifications")); break;
            case ControlId.Today or ControlId.ClockApp or ControlId.CalendarApp: Leave(() => Shell.Open("ms-settings:dateandtime")); break;
        }
    }

    public override nint? HandleMessage(uint msg, nint w)
    {
        if (msg == WM_TIMER && w == MinuteTimer) { Tick(); return 0; }
        return base.HandleMessage(msg, w);
    }
}
