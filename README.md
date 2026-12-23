# NHL-2009-Launcher-Tool
Unofficial launcher for NHL 09 on PC. Adds modern resolutions and refresh rates (4K, 240Hz and up), true widescreen, anti-aliasing, sharper textures, and Xbox/PlayStation button layouts.

<img width="776" height="649" alt="The launcher window" src="screenshot.png" />


# NHL 09 Launcher

An unofficial launcher that brings the PC version of NHL 09 up to date for modern monitors and controllers.

## Features
- Dynasty Mode: turn off the salary cap, the salary minimum, or both
- Works with ReShade (fixes matches freezing while they load)
- Any resolution and refresh rate Windows offers for your main monitor, including 4K and 240Hz
- True widescreen that shows more of the rink instead of stretching the picture, or classic 4:3
- Anti-aliasing up to 8x and 16x anisotropic filtering
- Xbox, PlayStation or original controller button layouts
- Finds your game folder automatically
- One-click restore of the original display settings

## Requirements
- Windows 10 or 11
- Your own installed, working copy of NHL 09 for PC (no game files are included)

## How to use
1. Download `NHL09Launcher.exe` and run it.
2. Check that it found your game folder. If not, press **Browse**.
3. Pick your settings and press **PLAY**.

## Good to know
- Menus stay at 800x600. Your chosen resolution applies to matches.
- If matches run too fast, use 60 Hz with VSync on.
- If effects go missing or the game won't start, lower anti-aliasing or turn it off.
- For ReShade, choose **DirectX 9** when its setup asks, and always start the game with the launcher's **PLAY** button. If depth effects such as ambient occlusion don't work, turn anti-aliasing off.
- The salary switches may affect computer teams too. The limits for a single player and the smallest roster size stay.
- If your PlayStation controller runs through Steam or DS4Windows, try the Xbox layout.
- If the game is in Program Files, you may need to run the launcher as administrator.
- Windows or your antivirus may show a warning, because the launcher is unsigned and changes the game's memory while it runs. The full source code is here to read.

## What it changes
The launcher edits the display settings in `preload\fmisc.viv` and first saves a backup as `fmisc.viv.launcher-backup`. The other fixes are applied in memory while the game runs. `nhl2009.exe` is never modified.

## Tested on
Windows 11, RTX 4090, 2560x1440 at 144Hz. Other setups and game versions may behave differently, so please open an issue if something doesn't work.

## Build it yourself
Run this in the source folder:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /optimize /win32icon:NHL09Launcher.ico /out:NHL09Launcher.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll NHL09Launcher.cs
```

## Disclaimer
This is a fan project. It is not affiliated with or endorsed by Electronic Arts, the NHL or the NHLPA. All trademarks belong to their owners.
