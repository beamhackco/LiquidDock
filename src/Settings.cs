using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LiquidDock;

/// <summary>A pinned app: a shortcut, an .exe, or a shell:AppsFolder path.</summary>
internal sealed record Pin(string Path, string Name);

/// <summary>Saved in %LOCALAPPDATA%\LiquidDock\dock.json.</summary>
internal sealed class Settings
{
    public List<Pin> Pins { get; set; } = [];
    public bool Live { get; set; } = true;
    public bool ReplaceTaskbar { get; set; } = true;
    public bool AllScreens { get; set; } = true;
    public bool AutoHide { get; set; }
    public bool Genie { get; set; } = true;
    public bool RoundCorners { get; set; } = true;
    /// <summary>Prototype: glass behind the window in use.</summary>
    public bool Plate { get; set; }
    /// <summary>Space around maximized windows, in DIPs.</summary>
    public float Gap { get; set; } = 12;
    public float IconSize { get; set; } = 48;
    public float Magnify { get; set; } = 1.55f;
    public float Frost { get; set; } = 3;
    /// <summary>The four controls along the bottom of the control center.</summary>
    public List<string>? Controls { get; set; }
    /// <summary>How the Windows taskbar was set before the dock changed it; null while unchanged.</summary>
    public bool? WindowsAutoHideBefore { get; set; }
    /// <summary>Version of the taskbar import that has been done.</summary>
    public int PinsImported { get; set; }

    public static string Folder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidDock");
    private static string FilePath => System.IO.Path.Combine(Folder, "dock.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        var s = Read() ?? new Settings();
        if (s.PinsImported < 2)
        {
            s.AddMissing(ReadTaskbarPins());
            s.PinsImported = 2;
            s.Save();
        }
        return s;
    }

    private static readonly Lock SaveLock = new();

    public void Save()
    {
        lock (SaveLock)
        {
            Directory.CreateDirectory(Folder);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, true);
        }
    }

    /// <summary>The settings as saved, without importing anything.</summary>
    public static Settings? Read()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) : null; }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    /// <summary>Puts pins that aren't in the dock yet next to their neighbour from the taskbar.</summary>
    private void AddMissing(List<Pin> taskbar)
    {
        int Find(Pin p) => Pins.FindIndex(x => x.Path.Equals(p.Path, StringComparison.OrdinalIgnoreCase));
        for (int i = 0; i < taskbar.Count; i++)
        {
            if (Find(taskbar[i]) >= 0) continue;
            int at = i > 0 ? Find(taskbar[i - 1]) + 1 : taskbar.Skip(1).Select(Find).FirstOrDefault(n => n >= 0, Pins.Count);
            Pins.Insert(at, taskbar[i]);
        }
    }

    /// <summary>The apps pinned to the taskbar, in order. Shortcuts are copied.</summary>
    private static List<Pin> ReadTaskbarPins()
    {
        // The order, and Store apps, are only recorded in a binary list that mentions
        // each shortcut or app by name. Names can start at odd offsets.
        var blob = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband")?.GetValue("Favorites") as byte[] ?? [];
        var names = new List<(int At, string Name)>();
        for (int offset = 0; offset < 2 && offset < blob.Length; offset++)
        {
            string text = Encoding.Unicode.GetString(blob, offset, (blob.Length - offset) / 2 * 2);
            foreach (Match m in Regex.Matches(text, @"[A-Za-z0-9.\-]+_[a-z0-9]{13}![A-Za-z0-9._\-]+")) names.Add((m.Index * 2 + offset, m.Value));
        }

        string source = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        if (Directory.Exists(source))
            foreach (string file in Directory.GetFiles(source, "*.lnk"))
            {
                int at = blob.AsSpan().IndexOf(Encoding.Unicode.GetBytes(System.IO.Path.GetFileName(file)));
                names.Add((at < 0 ? int.MaxValue : at, file));
            }

        string copies = System.IO.Path.Combine(Folder, "pins");
        Directory.CreateDirectory(copies);
        var pins = new List<Pin>();
        foreach (string name in names.OrderBy(n => n.At).Select(n => n.Name).Distinct())
        {
            if (name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string copy = System.IO.Path.Combine(copies, System.IO.Path.GetFileName(name));
                File.Copy(name, copy, true);
                pins.Add(new Pin(copy, System.IO.Path.GetFileNameWithoutExtension(name)));
            }
            else if (Shell.DisplayName(@"shell:AppsFolder\" + name) is { Length: > 0 } display) // still installed
                pins.Add(new Pin(@"shell:AppsFolder\" + name, display));
        }
        return pins;
    }
}