namespace LiquidDock;

internal enum Power { Missing, Off, On }

/// <summary>What is playing.</summary>
internal sealed record MediaState(string Title, string Artist, bool Playing, bool CanPrevious, bool CanNext, IconImage? Art);

/// <summary>What the control center shows. Never changed afterwards.</summary>
internal sealed record ControlState
{
    public Power Wifi { get; init; }
    /// <summary>Name of the connected network.</summary>
    public string? Network { get; init; }
    public Power Bluetooth { get; init; }
    /// <summary>Do not disturb.</summary>
    public Power Focus { get; init; }
    public bool Dark { get; init; }
    /// <summary>0 to 1; null if this screen's brightness can't be changed.</summary>
    public float? Brightness { get; init; }
    /// <summary>0 to 1; null if there is no sound output.</summary>
    public float? Volume { get; init; }
    public bool Muted { get; init; }
    public MediaState? Media { get; init; }
}

/// <summary>A control that can be put in one of the four places along the bottom.</summary>
internal sealed record ControlChoice(string Id, string Name, GlyphId Glyph)
{
    public const string DarkMode = "DarkMode", Calculator = "Calculator", Timer = "Timer", Screenshot = "Screenshot", Settings = "Settings",
        Lock = "Lock", Clipboard = "Clipboard", Emoji = "Emoji", TaskManager = "TaskManager", Notepad = "Notepad";

    public static readonly IReadOnlyList<ControlChoice> All =
    [
        new(DarkMode, "Dark mode", GlyphId.DarkMode),
        new(Calculator, "Calculator", GlyphId.Calculator),
        new(Timer, "Timer", GlyphId.Timer),
        new(Screenshot, "Screenshot", GlyphId.Screenshot),
        new(Settings, "Windows settings", GlyphId.Settings),
        new(Lock, "Lock screen", GlyphId.Lock),
        new(Clipboard, "Clipboard history", GlyphId.Clipboard),
        new(Emoji, "Emoji", GlyphId.Emoji),
        new(TaskManager, "Task Manager", GlyphId.TaskManager),
        new(Notepad, "Notepad", GlyphId.Notepad),
    ];

    public static readonly IReadOnlyList<string> Defaults = [DarkMode, Calculator, Timer, Screenshot];

    public static ControlChoice Of(string id) => All.FirstOrDefault(c => c.Id == id) ?? All[0];

    /// <summary>Saved choices, with anything unusable replaced.</summary>
    public static IReadOnlyList<string> Clean(IReadOnlyList<string>? saved) =>
        saved is { Count: 4 } && saved.All(s => All.Any(c => c.Id == s)) ? saved : Defaults;
}
