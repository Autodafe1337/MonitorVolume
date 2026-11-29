# MonitorVolume

MonitorVolume is a Windows 11 utility that shows the volume indicator on every monitor at once. You can see the level on whichever screen you're looking at.

Run **MonitorVolume.exe** from [Releases](../../releases). Drag the volume bar to adjust the level, or drag the rest of the panel to move it to the same relative position on every monitor, including displays with different resolutions. The indicator follows the Windows color scheme, and its outline uses the Windows accent color.

## Tray menu

Right-click the Monitor Volume tray icon to open the menu. Left-click it to show the current volume.

| Option | What it does |
| --- | --- |
| **Show Volume** | Shows the current volume on every monitor. |
| **Start with Windows** | Starts MonitorVolume when you sign in to Windows. |
| **Hide Windows Volume Indicator** | Lets MonitorVolume handle the standard volume up, volume down, and mute keys so they use its indicator. Off by default. This only applies to standard volume keys. |
| **Exit** | Closes MonitorVolume. |

## Build

Run the following from Windows PowerShell on Windows 11. It uses the .NET Framework compiler and Windows metadata included with Windows and writes **build/MonitorVolume.exe**.

~~~powershell
.\build.ps1
~~~

## License

MonitorVolume is dedicated to the public domain under [CC0 1.0 Universal](LICENSE).
