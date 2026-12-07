# Amberol Windows

<div align="center">
  <img width="100" height="100" alt="Amberol logo emblem" src="icon.png" />
  <p>A lightweight, minimalist music player for Windows inspired by GNOME's Amberol, built natively on WPF, .NET 8, C#, and NAudio.</p>

  [![Release](https://img.shields.io/github/v/release/MY-Jafari/amberol-windows?include_prereleases&style=for-the-badge&color=2563eb)](https://github.com/MY-Jafari/amberol-windows/releases/latest)
  [![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078d4?style=for-the-badge)](https://github.com/MY-Jafari/amberol-windows/releases/latest)
  [![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
</div>

## Features

- **Adaptive Rounded Window Shell:** Native 8px rounded corners and DWM shadow on Windows 11, with an 8px rounded translucent shell and cached soft drop shadow on Windows 10 (2004+). Vertical-only resizing with responsive square cover art.
- **Cover-Derived Dynamic Theme:** Accent colors and multi-layer background gradients smoothly crossfade and adapt to the current album art, with contrast-safe darkening overlays.
- **Real Audio Waveform Seek Bar:** Background-computed 256-bucket RMS+peak waveform (`WaveformService` with disk cache) rendered in a single `DrawingContext` pass (`WaveformControl`) with drag-seeking and time preview tooltip.
- **Fluid Motion System:** Central `Motion` timing/easing system with cover/backdrop crossfades, panel slide/stagger animations, smooth wheel scrolling, animated now-playing bars, and full respect for Windows "Animation effects" (`SystemParameters.ClientAreaAnimation`).
- **Perceptual Volume & Audio Safety:** Smooth `position^2` perceptual volume popover, 30ms gain ramping, 80ms anti-pop Play/Pause fades, soft-knee output limiter after EQ, and ReplayGain (`Off` / `Track` / `Album`, including Opus `R128_*` tags).
- **Queue & Session Restore:** Full queue/track/position/panel/shuffle/repeat/speed restore (paused on launch), queue search/filter, drag-to-reorder, Clear Queue with 5s Undo toast, Play Next / Add to Queue, and background drag-and-drop folder scanning.
- **Synced Lyrics & Equalizer:** Standard and enhanced `.lrc` / embedded lyrics with active-line scroll and emphasis, 10-band EQ with presets, playback speed (`0.5x`–`2.0x`), and Windows SMTC media-key integration.

## Screenshots

_Screenshots placeholder — add screenshots of the main player, queue open, lyrics open, and volume popover here._

## Supported Windows Versions & Formats

- **OS:** Windows 10 (version 2004 / build 19041 or later) and Windows 11
- **Formats:** MP3 (`.mp3`), WAV (`.wav`), FLAC (`.flac`), Ogg Vorbis (`.ogg`), Opus (`.opus`), AAC (`.aac`), M4A / ALAC (`.m4a`), WMA (`.wma`)

## Getting Started

### Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build & Run

```powershell
git clone https://github.com/MY-Jafari/amberol-windows.git
cd amberol-windows
dotnet build -c Release
.\bin\Release\net8.0-windows10.0.19041.0\amberol-win.exe
```

### Automated GitHub Releases

Pushing a version tag matching `v*` triggers [release.yml](.github/workflows/release.yml) on GitHub Actions to build and publish `amberol-win-x64-portable.zip` (self-contained) and `amberol-win-x64-dotnet8.zip` (framework-dependent):

```powershell
git tag v2.1.0
git push origin v2.1.0
```

### Debug Environment Variables

- `AMBEROL_FPS=1` — Displays a live `CompositionTarget.Rendering` FPS counter in the window title (also enabled automatically in `DEBUG` builds).
- `AMBEROL_FORCE_WIN10_SHELL=1` — Forces the Windows 10 `AllowsTransparency` shell path on Windows 11 for testing.

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Space` | Play / Pause |
| `Left` / `Right` | Seek -5s / +5s |
| `Shift + Left` / `Right` | Seek -30s / +30s |
| `Ctrl + Left` / `Right` | Previous / Next track |
| `Up` / `Down` | Volume +5% / -5% |
| `M` | Mute / Unmute |
| `S` | Toggle Shuffle |
| `R` | Toggle Repeat |
| `Q` | Toggle Play Queue |
| `L` | Toggle Lyrics |
| `E` | Toggle Equalizer |
| `Ctrl + O` | Open Folder |
| `F1` / `?` | Keyboard Shortcuts dialog |
| `Esc` | Close popover, overlay, or panels |

## Configuration & Cache

User settings, playlists, track cache, cover thumbnails, and cached waveforms are stored in:

```text
%LocalAppData%\AmberolNet\
  ├── tracks.json
  ├── playlists.json
  ├── settings.json
  ├── covers\
  └── waveforms\
```

## Acknowledgements

- Upstream fork: [DChitale/amberol-windows](https://github.com/DChitale/amberol-windows)
- Design inspiration: GNOME Amberol (visual style re-created independently; no GPL code or assets copied)

## License

MIT License - See LICENSE file for details.
