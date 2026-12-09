using System.Collections;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Networking.Connectivity;

namespace LiquidDock;

/// <summary>
/// Reads and changes what the control center shows. Has its own thread, because some of
/// these calls take a while. Only looks while something is watching.
/// </summary>
internal sealed class SystemControls : IDisposable
{
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly AutoResetEvent _kick = new(false);
    private readonly Thread _thread;
    private readonly Action<ControlState> _changed;
    private volatile bool _quit, _watching;
    private readonly ScreenInfo _screen;

    private ControlState _state = new();
    private float? _wantedVolume, _wantedBrightness;
    private readonly Lock _wantedLock = new();
    // A switch takes a moment; until then the old value must not flicker back.
    private readonly Dictionary<string, (Power Value, long Until)> _expected = [];
    private IReadOnlyList<Radio>? _radios;
    private GlobalSystemMediaTransportControlsSessionManager? _media;
    private (string Title, string Artist, IconImage? Art)? _lastArt;
    private Display? _display;

    /// <param name="changed">Called on this class's thread.</param>
    public SystemControls(ScreenInfo screen, Action<ControlState> changed)
    {
        (_screen, _changed) = (screen, changed);
        _thread = new Thread(Run) { IsBackground = true, Name = "System controls" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Starts or stops keeping the state up to date.</summary>
    public void Watch(bool on)
    {
        _watching = on;
        if (on) Post(() => _radios = null); // one may have been plugged in
        else _kick.Set();
    }

    /// <summary>Reads everything once, so it is there when it is needed.</summary>
    public void Refresh() => Post(() => { });

    private void Post(Action a)
    {
        _commands.Enqueue(a);
        _kick.Set();
    }

    private void Run()
    {
        while (!_quit)
        {
            bool asked = false;
            while (_commands.TryDequeue(out var c)) { Try(c); asked = true; }
            bool slid = ApplyWanted();
            if (asked || _watching) Read(quick: slid);
            _kick.WaitOne(_watching ? 1200 : Timeout.Infinite);
        }
        _display?.Dispose();
    }

    private static readonly ConcurrentDictionary<Type, bool> Noted = [];

    /// <summary>One thing not working must not stop the others, and never the dock.</summary>
    private static T? Try<T>(Func<T?> f)
    {
        try { return f(); }
        catch (Exception e)
        {
            // What Windows is known to answer passes in silence; anything else is noted once.
            bool known = e is ExternalException or AggregateException or InvalidCastException or UnauthorizedAccessException or TargetInvocationException
                or InvalidOperationException or IOException or ArgumentException or System.Security.SecurityException;
            if (!known && Noted.TryAdd(e.GetType(), true)) Program.LogError(e);
            return default;
        }
    }

    private static void Try(Action a) => Try<object>(() => { a(); return null; });

    private static T? Wait<T>(IAsyncOperation<T> op)
    {
        var task = op.AsTask();
        return task.Wait(4000) ? task.Result : default;
    }

    // ---- Reading ----

    private void Read(bool quick)
    {
        var volume = Try(() => SystemStatus.Volumes());
        var s = _state with { Volume = volume?.Level, Muted = volume?.Muted ?? false };
        if (!quick)
        {
            s = s with { Dark = Try(ReadDark), Media = Try(ReadMedia), Focus = Expect("focus", Try(ReadFocus)) };
            Publish(s); // what is quick to know first
            _radios ??= Try(() => Wait(Radio.GetRadiosAsync()));
            s = s with
            {
                Wifi = Expect("wifi", RadioState(RadioKind.WiFi)),
                Bluetooth = Expect("bluetooth", RadioState(RadioKind.Bluetooth)),
                Network = Try(ReadNetwork),
                Brightness = Try(() => (_display ??= Display.For(_screen))?.Read()),
            };
        }
        Publish(s);
    }

    private void Publish(ControlState s)
    {
        if (s == _state) return;
        _state = s;
        _changed(s);
    }

    private Power Expect(string what, Power actual)
    {
        if (!_expected.TryGetValue(what, out var e)) return actual;
        if (actual != e.Value && Environment.TickCount64 < e.Until) return e.Value;
        _expected.Remove(what);
        return actual;
    }

    private Radio? RadioOf(RadioKind kind) => _radios?.FirstOrDefault(r => r.Kind == kind);

    private Power RadioState(RadioKind kind) => RadioOf(kind) is not { } r ? Power.Missing : Try(() => (object)r.State) switch
    {
        Windows.Devices.Radios.RadioState.On => Power.On,
        Windows.Devices.Radios.RadioState.Off => Power.Off,
        _ => Power.Missing,
    };

    private static string? ReadNetwork()
    {
        var p = NetworkInformation.GetInternetConnectionProfile();
        return p is { IsWlanConnectionProfile: true } ? p.ProfileName : null;
    }

    private const string ThemeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static bool ReadDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ThemeKey);
        return key?.GetValue("AppsUseLightTheme") is 0;
    }

    private MediaState? ReadMedia()
    {
        _media ??= Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
        if (_media?.GetCurrentSession() is not { } session) return null;
        var playback = session.GetPlaybackInfo();
        bool playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var p = Wait(session.TryGetMediaPropertiesAsync());
        if (p is null) return null;

        // Artwork often arrives a moment after the title.
        if (_lastArt is not { } last || last.Title != p.Title || last.Artist != p.Artist || last.Art is null)
            _lastArt = (p.Title, p.Artist, p.Thumbnail is null ? null : Try(() => LoadArt(p.Thumbnail)));
        return new MediaState(p.Title, p.Artist, playing, playback.Controls.IsPreviousEnabled, playback.Controls.IsNextEnabled, _lastArt?.Art);
    }

    private static IconImage? LoadArt(Windows.Storage.Streams.IRandomAccessStreamReference reference)
    {
        using var stream = Wait(reference.OpenReadAsync());
        if (stream is null) return null;
        using var net = stream.AsStreamForRead();
        using var picture = new Bitmap(net);
        // The middle of it, as a square.
        int side = Math.Min(picture.Width, picture.Height);
        var from = new Rectangle((picture.Width - side) / 2, (picture.Height - side) / 2, side, side);
        return IconImage.Build(256, false, g =>
        {
            using var attrs = new System.Drawing.Imaging.ImageAttributes();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(picture, new Rectangle(0, 0, 256, 256), from.X, from.Y, side, side, GraphicsUnit.Pixel, attrs);
        });
    }

    // ---- Changing ----

    public void SetVolume(float v) { lock (_wantedLock) _wantedVolume = v; _kick.Set(); }
    public void SetBrightness(float v) { lock (_wantedLock) _wantedBrightness = v; _kick.Set(); }

    /// <summary>Only the newest position of a slider matters.</summary>
    private bool ApplyWanted()
    {
        float? volume, brightness;
        lock (_wantedLock)
        {
            (volume, brightness) = (_wantedVolume, _wantedBrightness);
            (_wantedVolume, _wantedBrightness) = (null, null);
        }
        if (volume is { } v) Try(() => { SystemStatus.Volumes(v); });
        if (brightness is { } b && _display is { } d) Try(() => d.Set(b));
        return volume is not null || brightness is not null;
    }

    public void ToggleWifi() => ToggleRadio(RadioKind.WiFi, "wifi");
    public void ToggleBluetooth() => ToggleRadio(RadioKind.Bluetooth, "bluetooth");

    private void ToggleRadio(RadioKind kind, string what) => Post(() =>
    {
        if (RadioOf(kind) is not { } radio) return;
        var target = RadioState(kind) == Power.On ? Power.Off : Power.On;
        _expected[what] = (target, Environment.TickCount64 + 5000);
        Publish(kind == RadioKind.WiFi ? _state with { Wifi = target } : _state with { Bluetooth = target }); // at once, not when it is done
        if (Wait(Radio.RequestAccessAsync()) != RadioAccessStatus.Allowed ||
            Wait(radio.SetStateAsync(target == Power.On ? Windows.Devices.Radios.RadioState.On : Windows.Devices.Radios.RadioState.Off)) != RadioAccessStatus.Allowed)
            _expected.Remove(what); // Windows said no
    });

    public void ToggleFocus() => Post(() =>
    {
        var target = _state.Focus == Power.On ? Power.Off : Power.On;
        if (!SetFocus(target == Power.On)) { Shell.Open("ms-settings:notifications"); return; }
        _expected["focus"] = (target, Environment.TickCount64 + 2500);
        Publish(_state with { Focus = target });
    });

    public void ToggleDark() => Post(() =>
    {
        int light = ReadDark() ? 1 : 0;
        using (var key = Registry.CurrentUser.CreateSubKey(ThemeKey))
        {
            key.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
        }
        Publish(_state with { Dark = light == 0 });
        SendMessageTimeoutW(0xFFFF /* everyone */, Native.WM_SETTINGCHANGE, 0, "ImmersiveColorSet", 0x2 /* ABORTIFHUNG */, 200, out _);
    });

    public void PlayPause() => WithMedia(s => s.TryTogglePlayPauseAsync());
    public void Next() => WithMedia(s => s.TrySkipNextAsync());
    public void Previous() => WithMedia(s => s.TrySkipPreviousAsync());

    private void WithMedia(Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> action) => Post(() =>
    {
        if (_media?.GetCurrentSession() is { } session) Wait(action(session));
    });

    // ---- Do not disturb. Undocumented, so failure is fine. ----

    private static Power ReadFocus()
    {
        ulong name = 0xD83063EA3BF1C75; // the active quiet hours profile: 0 = off
        uint size = 4;
        if (NtQueryWnfStateData(ref name, 0, 0, out _, out uint value, ref size) != 0 || size != 4) return Power.Off;
        return value != 0 ? Power.On : Power.Off;
    }

    private static bool SetFocus(bool on) => Try(() =>
    {
        var type = Type.GetTypeFromCLSID(new Guid("f53321fa-34f8-4b7f-b9a3-361877cb94cf"));
        if (type is null || Activator.CreateInstance(type) is not IQuietHoursSettings settings) return (object)false;
        try { return settings.SetUserSelectedProfile("Microsoft.QuietHoursProfile." + (on ? "PriorityOnly" : "Unrestricted")) == 0; }
        finally { Marshal.ReleaseComObject(settings); }
    }) is true;

    [ComImport, Guid("6bff4732-81ec-4ffb-ae67-b6c1bc29631f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IQuietHoursSettings
    {
        [PreserveSig] int GetUserSelectedProfile(out nint profile);
        [PreserveSig] int SetUserSelectedProfile([MarshalAs(UnmanagedType.LPWStr)] string profile);
    }

    [DllImport("ntdll")] private static extern int NtQueryWnfStateData(ref ulong name, nint type, nint scope, out uint stamp, out uint data, ref uint size);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, string l, uint flags, uint timeout, out nint result);

    public void Dispose()
    {
        _quit = true;
        _kick.Set();
    }

    // ---- Brightness of one screen ----

    /// <summary>A built-in panel through Windows, any other screen by asking the screen itself.</summary>
    private abstract class Display : IDisposable
    {
        public abstract float? Read();
        public abstract void Set(float v);
        public virtual void Dispose() { }

        public static Display? For(ScreenInfo screen)
        {
            if (Panel.Instance() is { } name && name.Contains("\\" + HardwareId(screen) + "\\", StringComparison.OrdinalIgnoreCase)) return new Panel();
            return Monitor.Open(screen.Handle);
        }

        /// <summary>Model code of the screen, such as ABC1234.</summary>
        private static string HardwareId(ScreenInfo screen)
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
            var d = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>(), DeviceName = "", DeviceString = "", DeviceID = "", DeviceKey = "" };
            if (!GetMonitorInfoW(screen.Handle, ref mi) || !EnumDisplayDevicesW(mi.szDevice, 0, ref d, 0)) return "?";
            var parts = d.DeviceID.Split('\\');
            return parts.Length > 1 ? parts[1] : "?";
        }
    }

    private sealed class Panel : Display
    {
        // Late-bound by hand: the dynamic keyword fails on the second use of these objects.
        private static object? Get(object o, string name) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        private static object? Call(object o, string name, params object[] args) => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);

        private static IEnumerable Query(string name) =>
            (IEnumerable)Call(Marshal.BindToMoniker(@"winmgmts:\\.\root\wmi"), "ExecQuery", "SELECT * FROM " + name)!;

        /// <summary>Identifies the built-in panel, or null if there is none.</summary>
        public static string? Instance() => Try(() =>
        {
            foreach (object m in Query("WmiMonitorBrightness")) return Get(m, "InstanceName") as string;
            return null;
        });

        public override float? Read()
        {
            foreach (object m in Query("WmiMonitorBrightness")) return Convert.ToInt32(Get(m, "CurrentBrightness")) / 100f;
            return null;
        }

        public override void Set(float v)
        {
            foreach (object m in Query("WmiMonitorBrightnessMethods")) Call(m, "WmiSetBrightness", 1, (byte)MathF.Round(v * 100));
        }
    }

    private sealed class Monitor(PHYSICAL_MONITOR[] all, uint min, uint max) : Display
    {
        private float? _last;

        public static Monitor? Open(nint screen)
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(screen, out uint n) || n == 0) return null;
            var all = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(screen, n, all)) return null;
            if (GetMonitorBrightness(all[0].Handle, out uint min, out _, out uint max) && max > min) return new Monitor(all, min, max);
            DestroyPhysicalMonitors(n, all);
            return null;
        }

        /// <summary>Asking the screen is slow, so it is asked once and remembered.</summary>
        public override float? Read()
        {
            if (_last is null && GetMonitorBrightness(all[0].Handle, out _, out uint now, out _)) _last = (now - min) / (float)(max - min);
            return _last;
        }

        public override void Set(float v)
        {
            SetMonitorBrightness(all[0].Handle, (uint)MathF.Round(min + v * (max - min)));
            _last = v;
        }

        public override void Dispose() => DestroyPhysicalMonitors((uint)all.Length, all);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR { public nint Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public Native.RECT rcMonitor, rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFOEX mi);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string device, uint index, ref DISPLAY_DEVICE d, uint flags);
    [DllImport("dxva2")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint monitor, out uint count);
    [DllImport("dxva2", CharSet = CharSet.Unicode)] private static extern bool GetPhysicalMonitorsFromHMONITOR(nint monitor, uint count, [Out] PHYSICAL_MONITOR[] all);
    [DllImport("dxva2", CharSet = CharSet.Unicode)] private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] all);
    [DllImport("dxva2")] private static extern bool GetMonitorBrightness(nint monitor, out uint min, out uint now, out uint max);
    [DllImport("dxva2")] private static extern bool SetMonitorBrightness(nint monitor, uint value);
}
