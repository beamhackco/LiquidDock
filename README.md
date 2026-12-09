# Liquid Dock

A liquid glass dock for Windows 11 that replaces the taskbar on every screen.

## Use

The installed program is `%LOCALAPPDATA%\Programs\LiquidDock\LiquidDock.exe`. Opening it again while it runs shows its settings; so does right-clicking the empty glass and choosing **Dock settings**.

| Option | What it does |
|---|---|
| `--settings` | Start and show the settings |
| `--restore` | Close the dock and bring the Windows taskbars back |
| `--keep-taskbar` | Run above the taskbar without replacing it |

Settings and pinned apps are in `%LOCALAPPDATA%\LiquidDock\dock.json`, errors in `error.log` next to it.

## Control center

Click the status icon. Switches act at once; click the text beside Wi-Fi or Focus, or right-click or hold a control until it pops, for its Windows settings. The wheel moves the sliders. **Edit Controls** changes the four controls along the bottom. Windows' own quick settings stay on Win+A and in the status icon's right-click menu.

## Date

Click the clock. It is in English; the first day of the week and the way of writing the time follow Windows' regional settings. Click a day to see how far away it is, the top to return to today, and turn months with the arrows or the wheel. Keys: arrows for days, Home and End for the week, Page Up and Page Down for months, with Shift for years. Notifications open Windows' own panel, also on Win+N.

## Safety

- The taskbars are only hidden. They come back when the dock quits.
- `LiquidDockGuard.exe`, a second name for the same file, brings them back if the dock crashes or is ended.
- If both are ended at once, run `LiquidDock.exe --restore` or restart Explorer.
- With auto-hide on, Windows' own taskbar auto-hide is switched on too, so that windows can use the full height. The original setting is remembered and put back.

## Build

```powershell
dotnet build -c Release
```

```powershell
dotnet publish -c Release -o "$env:USERPROFILE\.liquid-dock\publish"
```

Close the dock first; it locks its own file. Build output goes to `%USERPROFILE%\.liquid-dock`, outside OneDrive.

## Where things are

| File | What |
|---|---|
| `DockApp.cs` | What clicks do, Windows taskbars, menus, full screen |
| `DockScreen.cs` | The dock on one screen: windows, reserved space, auto-hide |
| `DockEngine.cs` | Render thread, paced by the screen |
| `DockScene.cs`, `Motion.cs` | Layout, springs, pointer. No drawing or Windows calls |
| `DockRenderer.cs`, `shaders/glass.hlsl` | Glass, icons, genie |
| `Genie.cs`, `MinimizeWatch.cs` | Windows flowing into their icons |
| `WindowGaps.cs`, `RoundedCorners.cs` | Maximized windows float with round corners |
| `WindowPlates.cs`, `PlateView.cs`, `ScreenSample.cs` | Prototype, off unless switched on: contrasting glass behind the window in use |
| `AppTracker.cs`, `Shell.cs` | Running and pinned apps, icons |
| `SystemIcons.cs` | The dock's own icons: recycle bin, control center, date |
| `GlassPanel.cs`, `GlassScene.cs`, `GlassView.cs` | What glass panels share: window, motion and light, drawing |
| `ControlCenter*.cs`, `SystemControls.cs` | Control center, and what its controls do in Windows |
| `Calendar*.cs` | Date panel |
| `ControlGlyphs.cs` | Symbols and text of the panels |
| `GlassStyle.cs` | Sizes, glass and motion values |

## Tests

`--bench out.csv` records frame times during a scripted hover, `--framelog out.csv --seconds 20` during real use, both with `--screen 1` or `2`. `--shot folder` renders every state, and the panels, to images without touching the screen.
