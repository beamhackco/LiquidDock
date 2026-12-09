using System.Drawing;
using System.Runtime.InteropServices;
using static LiquidDock.Native;

namespace LiquidDock;

/// <summary>The control center of one screen, and what its controls do. UI thread.</summary>
internal sealed class ControlCenter : GlassPanel
{
    private readonly Action<Action<Settings>> _change;
    private readonly ControlCenterScene _scene;
    private readonly SystemControls _controls;

    /// <param name="change">Changes a setting and saves it.</param>
    public ControlCenter(ScreenInfo info, DockEngine engine, Settings settings, Action<Action> onUi, Action<Action<Settings>> change)
        : this(info, engine, new ControlCenterScene(info.Scale), settings, onUi, change) { }

    private ControlCenter(ScreenInfo info, DockEngine engine, ControlCenterScene scene, Settings settings, Action<Action> onUi, Action<Action<Settings>> change)
        : base("Control Center", info, engine, scene, ControlCenterView.WindowSize(info.Scale), hwnd => r => new ControlCenterView(r, scene, hwnd, info.Scale), onUi)
    {
        (_scene, _change) = (scene, change);
        _scene.SetSlots(ControlChoice.Clean(settings.Controls));
        _scene.Slid += (id, v) => Slide(id, v); // straight on, the pointer is waiting
        _controls = new SystemControls(info, s => _engine.Post(() => _scene.SetState(s)));
        _controls.Refresh();
    }

    protected override void Opened(bool open) => _controls.Watch(open);

    // ---- What the controls do ----

    private void Slide(ControlId id, float v)
    {
        if (Intercept is { } test) { test(id, v); return; }
        if (id == ControlId.Sound) _controls.SetVolume(v);
        else _controls.SetBrightness(v);
    }

    protected override void Do(ControlId id)
    {
        if (Intercept is { } test) { test(id, 0); return; }
        switch (id)
        {
            case ControlId.Wifi: _controls.ToggleWifi(); break;
            case ControlId.WifiMore: Leave(() => Shell.Open("ms-availablenetworks:")); break;
            case ControlId.Bluetooth: _controls.ToggleBluetooth(); break;
            case ControlId.Share: Leave(() => Shell.Open("ms-settings:crossdevice")); break;
            case ControlId.Focus: _controls.ToggleFocus(); break;
            case ControlId.FocusMore: Leave(() => Shell.Open("ms-settings:notifications")); break;
            case ControlId.TaskView: Leave(() => DockApp.WinKey(0x09 /* TAB */)); break;
            case ControlId.Cast: Leave(() => DockApp.WinKey('K')); break;
            case ControlId.Previous: _controls.Previous(); break;
            case ControlId.Play: _controls.PlayPause(); break;
            case ControlId.Next: _controls.Next(); break;
            case ControlId.Output: Leave(() => Shell.Open("ms-settings:sound")); break;
            case >= ControlId.Slot1 and <= ControlId.Slot4: Run(_scene.Slots[id - ControlId.Slot1]); break;
        }
    }

    private void Run(string choice)
    {
        switch (choice)
        {
            case ControlChoice.DarkMode: _controls.ToggleDark(); break;
            case ControlChoice.Calculator: Leave(() => Shell.Open("calculator:")); break;
            case ControlChoice.Timer: Leave(() => Shell.Open("ms-clock:")); break;
            case ControlChoice.Screenshot: Leave(() => Shell.Open("ms-screenclip:"), 320); break; // once it is out of the picture
            case ControlChoice.Settings: Leave(() => Shell.Open("ms-settings:")); break;
            case ControlChoice.Lock: Leave(() => LockWorkStation()); break;
            case ControlChoice.Clipboard: Leave(() => DockApp.WinKey('V')); break;
            case ControlChoice.Emoji: Leave(() => DockApp.WinKey(0xBE /* period */)); break;
            case ControlChoice.TaskManager: Leave(() => Shell.Open("taskmgr.exe")); break;
            case ControlChoice.Notepad: Leave(() => Shell.Open("notepad.exe")); break;
        }
    }

    /// <summary>The right button: its Windows settings page, or another control for this place.</summary>
    protected override void More(ControlId id)
    {
        if (Intercept is { } test && id is not (>= ControlId.Slot1 and <= ControlId.Slot4)) { test(id, 1); return; }
        switch (id)
        {
            case ControlId.Wifi or ControlId.WifiMore: Leave(() => Shell.Open("ms-settings:network-wifi")); break;
            case ControlId.Bluetooth: Leave(() => Shell.Open("ms-settings:bluetooth")); break;
            case ControlId.Focus or ControlId.FocusMore: Leave(() => Shell.Open("ms-settings:notifications")); break;
            case ControlId.Display: Leave(() => Shell.Open("ms-settings:display")); break;
            case ControlId.Sound or ControlId.Output: Leave(() => Shell.Open("ms-settings:sound")); break;
            case >= ControlId.Slot1 and <= ControlId.Slot4: Choose(id - ControlId.Slot1); break;
        }
    }

    private void Choose(int slot)
    {
        nint menu = CreatePopupMenu();
        var slots = _scene.Slots;
        for (int i = 0; i < ControlChoice.All.Count; i++)
            AppendMenuW(menu, MF_STRING | (slots[slot] == ControlChoice.All[i].Id ? MF_CHECKED : 0), i + 1, ControlChoice.All[i].Name);
        var r = _scene.Of(ControlId.Slot1 + slot).Rect;
        float s = _info.Scale;
        int x = _window.X + (int)((ControlCenterScene.Margin + r.X) * s), y = _window.Y + (int)((ControlCenterScene.Margin + r.Y - 8) * s);
        _menu = true;
        int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_BOTTOMALIGN, x, y, 0, Hwnd, 0);
        _menu = false;
        DestroyMenu(menu);
        if (cmd == 0) return;

        var next = slots.ToList();
        string wanted = ControlChoice.All[cmd - 1].Id;
        int other = next.IndexOf(wanted);
        if (other >= 0) next[other] = next[slot]; // each control once: they trade places
        next[slot] = wanted;
        _engine.Post(() => _scene.SetSlots(next));
        _change(saved => saved.Controls = next);
    }

    public override void Dispose()
    {
        _controls.Dispose();
        base.Dispose();
    }

    [DllImport("user32")] private static extern bool LockWorkStation();
}
