using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Networking.Connectivity;

namespace LiquidDock;

internal enum Network { None, Wifi, Wired }

/// <summary>What the taskbar's corner used to show. Two equal values look the same.</summary>
internal sealed record SystemStatus(string Time, string Date, string LongDate, Network Network, int? Volume, int? Battery, bool Charging, string? Language)
{
    /// <summary>Dates are in English, like the panel the tile opens.</summary>
    private static readonly CultureInfo Dates = CalendarPanel.English();

    public static SystemStatus Read()
    {
        var now = DateTime.Now;
        var culture = CultureInfo.CurrentCulture;
        bool h24 = culture.DateTimeFormat.ShortTimePattern.Contains('H');
        return new SystemStatus(
            now.ToString(h24 ? "HH:mm" : "h:mm", culture),
            now.ToString("ddd d", Dates),
            now.ToString("dddd, d MMMM yyyy", Dates),
            ReadNetwork(), ReadVolume(), ReadBattery(out bool charging), charging, ReadLanguage());
    }

    /// <summary>Full sentence for the label.</summary>
    public string Describe()
    {
        var parts = new List<string> { Network switch { Network.Wifi => "Wi-Fi", Network.Wired => "Ethernet", _ => "No internet" } };
        if (Volume is { } v) parts.Add(v == 0 ? "muted" : $"volume {v}%");
        if (Battery is { } b) parts.Add($"battery {b}%{(Charging ? ", charging" : "")}");
        if (Language is { } l) parts.Add(l);
        return string.Join(" · ", parts);
    }

    private static Network ReadNetwork()
    {
        try
        {
            var p = NetworkInformation.GetInternetConnectionProfile();
            return p is null ? Network.None : p.IsWlanConnectionProfile ? Network.Wifi : Network.Wired;
        }
        catch (COMException) { return Network.None; }
    }

    private static int? ReadBattery(out bool charging)
    {
        charging = false;
        if (!GetSystemPowerStatus(out var s) || (s.BatteryFlag & 128) != 0 || s.BatteryLifePercent > 100) return null;
        charging = s.ACLineStatus == 1;
        return s.BatteryLifePercent;
    }

    private static int? ReadVolume() => Volumes() is { } v ? v.Muted ? 0 : (int)MathF.Round(v.Level * 100) : null;

    /// <summary>Volume of the sound output, if there is one, after optionally changing it.</summary>
    /// <param name="level">0 to 1. Also ends muting.</param>
    internal static (float Level, bool Muted)? Volumes(float? level = null)
    {
        object? enumerator = null, device = null, volume = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            if (((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(0 /* render */, 1 /* multimedia */, out var d) != 0) return null;
            device = d;
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (d.Activate(ref iid, 23 /* CLSCTX_ALL */, 0, out volume) != 0) return null;
            var v = (IAudioEndpointVolume)volume;
            if (level is { } wanted)
            {
                v.SetMasterVolumeLevelScalar(wanted, 0);
                v.SetMute(false, 0);
            }
            v.GetMute(out bool muted);
            v.GetMasterVolumeLevelScalar(out float now);
            return (now, muted);
        }
        catch (Exception e) when (e is COMException or InvalidCastException) { return null; }
        finally
        {
            foreach (var o in new[] { volume, device, enumerator }) if (o is not null) Marshal.ReleaseComObject(o);
        }
    }

    /// <summary>Input language of the window in front, if there is more than one to choose from.</summary>
    private static string? ReadLanguage()
    {
        if (GetKeyboardLayoutList(0, null) < 2) return null;
        uint thread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        int lang = (int)((long)GetKeyboardLayout(thread) & 0xFFFF);
        try { return lang == 0 ? null : new CultureInfo(lang).TwoLetterISOLanguageName.ToUpperInvariant(); }
        catch (CultureNotFoundException) { return null; }
    }

    // ---- Tiles, drawn on a 256 x 256 canvas ----

    private static readonly Color Ink = Color.FromArgb(28, 28, 32), Accent = Color.FromArgb(36, 98, 235);

    public IconImage ClockTile(int size) => SystemIcons.Date(size, Date.Split(' ')[0], Date.Split(' ')[^1], Time);

    /// <summary>A dot on it when the battery is nearly empty.</summary>
    public IconImage StatusTile(int size) => SystemIcons.Switches(size, Battery is <= 20 && !Charging);

    /// <summary>A screen with a bar along its bottom: the Windows taskbar.</summary>
    public static IconImage TaskbarTile(int size) => IconImage.Build(size, false, g =>
    {
        Glyph(g, '', new RectangleF(68, 48, 120, 120), Ink);
        using var bar = new SolidBrush(Accent);
        using var path = IconImage.Rounded(new RectangleF(60, 176, 136, 28), 14);
        g.FillPath(bar, path);
    }, redrawSmall: true);

    internal static readonly string GlyphFont = new InstalledFontCollection().Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    private static void Glyph(Graphics g, char c, RectangleF r, Color color) => SystemIcons.Text(g, c.ToString(), GlyphFont, r.Width * 0.78f, color, r);

    // ---- Windows ----

    [StructLayout(LayoutKind.Sequential)]
    private struct POWER { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32")] private static extern bool GetSystemPowerStatus(out POWER s);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32")] private static extern int GetKeyboardLayoutList(int count, nint[]? list);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, nint args, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint n);
        [PreserveSig] int UnregisterControlChangeNotify(nint n);
        [PreserveSig] int GetChannelCount(out int count);
        [PreserveSig] int SetMasterVolumeLevel(float level, nint ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, nint ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float level, nint ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, nint ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, nint ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
