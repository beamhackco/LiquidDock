<p align="center">
  <img src="docs/icon.png" width="128" height="128" alt="Liquid Dock icon" />
</p>

<h1 align="center">Liquid Dock</h1>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-8B7CF6?labelColor=0d1117" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Direct3D-11-8B7CF6?labelColor=0d1117" alt="Direct3D 11" />
  <img src="https://img.shields.io/badge/windows-11-8B7CF6?labelColor=0d1117" alt="Windows 11" />
  <a href="https://github.com/beamhackco/LiquidDock/releases/latest"><img src="https://img.shields.io/github/v/release/beamhackco/LiquidDock?label=release&color=8B7CF6&labelColor=0d1117" alt="Latest release" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-8B7CF6?labelColor=0d1117" alt="MIT licence" /></a>
  <a href="https://github.com/beamhackco/LiquidDock/stargazers"><img src="https://img.shields.io/github/stars/beamhackco/LiquidDock?style=flat&label=stars&color=8B7CF6&labelColor=0d1117" alt="GitHub stars" /></a>
</p>

<p align="center">
  <b>A liquid glass dock for Windows 11 that replaces the taskbar on every screen.</b><br>
  Icons that magnify under the pointer, windows that pour into their icon when minimized,
  and a glass control center and calendar. C# (.NET 10) + Direct3D 11.
</p>

<p align="center">
  <a href="https://github.com/beamhackco/LiquidDock/releases/latest/download/LiquidDock.exe"><img src="https://img.shields.io/badge/Download_for_Windows_11-8B7CF6?style=for-the-badge" alt="Download for Windows 11" /></a>
</p>

<p align="center">
  <b><a href="https://github.com/beamhackco/LiquidDock/releases/latest">Download Liquid Dock</a></b> · <a href="#use">How to use it</a> · <a href="#safety">Safety</a> · <a href="#build">Build</a>
</p>

<p align="center">
  <img src="docs/dock.png" width="760" alt="Liquid Dock over a colourful wallpaper, magnifying the Snipping Tool icon under the pointer" />
</p>

## What it does

Liquid Dock hides the Windows taskbar and draws a dock of real glass in its place: it bends and frosts whatever is behind it, live windows included, and renders on the GPU at your screen's refresh rate. Pinned and running apps sit side by side, icons swell under the pointer, and minimized windows flow into their icon with a genie effect. Maximized windows float with a gap and round corners.

The right end of the dock has its own icons: a **control center** for Wi-Fi, Bluetooth, Focus, brightness, volume and what's playing, a **clock** that opens a calendar, and the **recycle bin**.

<p align="center">
  <img src="docs/control-center.png" width="300" alt="The control center: Wi-Fi, Bluetooth, Now Playing, Focus, display and sound sliders" />
  &nbsp;&nbsp;
  <img src="docs/calendar.png" width="300" alt="The date panel: today's date and time above a month calendar" />
</p>

## Use

Download `LiquidDock.exe` from the [latest release](https://github.com/beamhackco/LiquidDock/releases/latest), put it in its own folder and run it. Nothing else needs installing. The exe isn't code-signed yet, so if SmartScreen stops it, click **More info → Run anyway**. Switch on **Start when I sign in** in its settings to have it start with Windows.

Opening it again while it runs shows its settings; so does right-clicking the empty glass and choosing **Dock settings**.

| Option | What it does |
|---|---|
| `--settings` | Start and show the settings |
| `--restore` | Close the dock and bring the Windows taskbars back |
| `--keep-taskbar` | Run above the taskbar without replacing it |

The settings window has icon size and magnification, the genie effect, the gap and round corners for maximized windows, auto-hide, every screen or one, replacing the taskbar, **Start when I sign in**, live glass and frost.

Settings and pinned apps are in `%LOCALAPPDATA%\LiquidDock\dock.json`, errors in `error.log` next to it. Your taskbar pins are imported the first time.

### Control center

Click the status icon. Switches act at once; click the text beside Wi-Fi or Focus, or right-click or hold a control until it pops, for its Windows settings. The wheel moves the sliders. **Edit Controls** changes the four controls along the bottom. Windows' own quick settings stay on Win+A and in the status icon's right-click menu.

### Date

Click the clock. It is in English; the first day of the week and the way of writing the time follow Windows' regional settings. Click a day to see how far away it is, the top to return to today, and turn months with the arrows or the wheel. Keys: arrows for days, Home and End for the week, Page Up and Page Down for months, with Shift for years. Notifications open Windows' own panel, also on Win+N.

## Safety

- The taskbars are only hidden. They come back when the dock quits.
- `LiquidDockGuard.exe`, a second name for the same file, brings them back if the dock crashes or is ended.
- If both are ended at once, run `LiquidDock.exe --restore` or restart Explorer.
- With auto-hide on, Windows' own taskbar auto-hide is switched on too, so that windows can use the full height. The original setting is remembered and put back.

## Build

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Windows 11.

```powershell
dotnet build -c Release
```

To make one self-contained `LiquidDock.exe` that needs nothing installed:

```powershell
dotnet publish -c Release -o "$env:USERPROFILE\.liquid-dock\publish"
```

Close the dock first; it locks its own file. Build output goes to `%USERPROFILE%\.liquid-dock`, outside OneDrive.

To uninstall, untick **Start when I sign in**, choose **Quit dock**, and delete the exe and `%LOCALAPPDATA%\LiquidDock`.

## What's where

| Part | File |
|---|---|
| What clicks do, Windows taskbars, menus, full screen | `src/DockApp.cs` |
| The dock on one screen: windows, reserved space, auto-hide | `src/DockScreen.cs` |
| Render thread, paced by the screen | `src/DockEngine.cs` |
| Layout, springs, pointer. No drawing or Windows calls | `src/DockScene.cs`, `src/Motion.cs` |
| Glass, icons, genie | `src/DockRenderer.cs`, `shaders/glass.hlsl` |
| Windows flowing into their icons | `src/Genie.cs`, `src/MinimizeWatch.cs` |
| Maximized windows float with round corners | `src/WindowGaps.cs`, `src/RoundedCorners.cs` |
| Prototype, off unless switched on: contrasting glass behind the window in use | `src/WindowPlates.cs`, `src/PlateView.cs`, `src/ScreenSample.cs` |
| Running and pinned apps, icons | `src/AppTracker.cs`, `src/Shell.cs` |
| The dock's own icons: recycle bin, control center, date | `src/SystemIcons.cs` |
| What glass panels share: window, motion and light, drawing | `src/GlassPanel.cs`, `src/GlassScene.cs`, `src/GlassView.cs` |
| Control center, and what its controls do in Windows | `src/ControlCenter*.cs`, `src/SystemControls.cs` |
| Date panel | `src/Calendar*.cs` |
| Symbols and text of the panels | `src/ControlGlyphs.cs` |
| Sizes, glass and motion values | `src/GlassStyle.cs` |
| Start when you sign in | `src/Autostart.cs` |

## Tests

```text
LiquidDock.exe --bench out.csv [--screen 1]                 frame times during a scripted hover
LiquidDock.exe --framelog out.csv --seconds 20 [--screen 1] frame times during real use
LiquidDock.exe --shot <folder> [--bg image]                 every state, and the panels, as images
```

`--shot` renders without touching the screen; the pictures in this README come from it.

## Licence

Liquid Dock is released under the [MIT licence](LICENSE). It uses [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (MIT) for Direct3D and DirectComposition.
