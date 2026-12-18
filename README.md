# Earbud Controller

A small Windows tray app for **Philips TAQ2000** true-wireless earbuds. It shows what Windows doesn't (per-bud and case battery, charging state, firmware) and gives you the earbud settings from the phone app — game mode, sound presets, dynamic bass, auto power-off — on your PC, with global keyboard shortcuts.

Other Bluetooth earbuds work too, for diagnostics only (connection, Windows battery reading, audio mode, signal).

> Not affiliated with, endorsed by, or supported by Philips or TP Vision. "Philips" is a trademark of its owner and is used here only to say which earbuds this works with.

<p align="center"><img src="docs/quick-panel.png" width="360" alt="Quick panel"></p>

| Dashboard | Settings |
|---|---|
| ![Dashboard](docs/dashboard.png) | ![Settings](docs/settings.png) |

<p align="center"><img src="docs/pill.png" alt="Shortcut popup"><br><sub>Popup shown above the taskbar when you use a shortcut</sub></p>

<sub>Screenshots use made-up demo data (`EarbudInfo.exe --demo-shot docs\dashboard.png`).</sub>

## Features

- **Quick panel** (`Ctrl+9` or click the tray icon) — battery rings for left, right and case; one-click game mode, dynamic bass and sound preset; now-playing with album art, play/pause, previous/next, shuffle and repeat.
- **Dashboard** — battery and charging, controls, audio mode (stereo vs. hands-free), default output, signal strength, firmware/chip info, and an activity log.
- **Global shortcuts**, all changeable in Settings:

  | Action | Default |
  |---|---|
  | Show quick panel | `Ctrl+9` |
  | Next sound preset | `Ctrl+Alt+E` |
  | Game mode | `Ctrl+Alt+G` |
  | Shuffle / Repeat | `Ctrl+Alt+S` / `Ctrl+Alt+R` |
  | Play/pause, previous, next, dynamic bass | not set |

  Shortcut changes show a small pill above the taskbar, like Windows' volume popup.
- **Low-battery alerts** at 20% and 10% for each bud and the case.
- **Default earbuds** and automatic switching to whichever pair connects.
- Lives in the tray and starts with Windows (optional). Light on memory: about 2 MB in Task Manager while it sits in the tray, about 30 MB with the dashboard open.
- Confirmation chime when game mode or dynamic bass switches.

## Requirements

- Windows 10 (1809+) or Windows 11, with Bluetooth LE.
- .NET Framework 4.8 (built into current Windows). No other dependencies.
- The earbuds paired with Windows as usual.

## Build and install

No Visual Studio needed — it builds with the C# compiler that ships with Windows.

```powershell
git clone https://github.com/Jentcold/earbud-controller.git
cd earbud-controller
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

`install.ps1` copies the app to `%LOCALAPPDATA%\Programs\Earbud Info`, adds a Start menu entry (so it shows up in Windows search), sets it to start with Windows in the tray, and starts it. `uninstall.ps1` removes all of that.

Or just run `bin\EarbudInfo.exe` after building.

## How it works

- **Windows side:** connection state, the battery value Windows reports, audio endpoints (via Core Audio) and now-playing (via Windows media controls).
- **Earbud side (Philips only):** the earbuds expose a vendor Bluetooth LE service that the official Philips Headphones app uses. This app speaks the same small command protocol to read battery/settings and change settings. See [PROTOCOL.md](PROTOCOL.md) for the details, worked out for interoperability.

### Safety

- The app only ever writes Philips control frames to the Philips control characteristic. Read commands are sent on their own; change commands are sent only when you click a control or press a shortcut.
- It never touches the earbuds' **firmware-update** service (`FF12`) — writing there could damage the earbuds.
- Use at your own risk. Tested on a TAQ2000 with firmware V2.0.4.6. Other Philips models that use the Philips Headphones app may work but are untested.

## Files the app keeps

Next to the exe: `EarbudInfo.settings.txt` (your settings) and `EarbudInfo.le-addresses.txt` (your earbuds' Bluetooth LE address, so the control channel connects quickly). Both are local only.

## Contributing

Issues and pull requests are welcome — especially reports from other Philips models (model, firmware version shown in the dashboard, and what worked).

## License

[MIT](LICENSE)
