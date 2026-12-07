# Changelog

All notable changes across Phases 0–7 are summarized below.

## Phase 0 — Baseline & Repo Hygiene
- Extracted `icon.png` (256x256) from `icon.ico` and replaced hardcoded `file:///` path in `WelcomePanel` with `pack://application:,,,/icon.png`.
- Added `Helpers/FpsCounter.cs` (active in `DEBUG` or when `AMBEROL_FPS=1`).

## Phase 1 — Window Shell
- Added `app.manifest` (`PerMonitorV2` DPI awareness) and `Helpers/WindowShellHelper.cs`.
- Implemented dual OS window shell on a single XAML tree: native DWM rounded corners + shadow on Windows 11, and 8px rounded `AllowsTransparency` shell with cached drop shadow on Windows 10.
- Made window vertically resizable (`MinHeight=560`, `DefaultHeight=640`, fixed `400px` per column) with responsive square cover art, `SetPanelState(queueOpen, lyricsOpen)`, and multi-monitor-safe position/height persistence.

## Phase 2 — Design System & Control Restyle
- Created `Themes/AmberolTheme.xaml` merged in `App.xaml` with design tokens, semantic brushes, `Google Sans` typography (`Display` formatting), fixed/new icon geometries, and rounded styles with hover/pressed/focus/disabled states for all controls.
- Added `ColorExtractor.ExtractAccentColor` for dynamic cover-derived `AccentBrush` and unified in-code dialogs via `CreateStyledDialogWindow`.

## Phase 3 — Real Waveform Seek Bar
- Created `Services/WaveformService.cs` to compute 256-bucket RMS+peak waveforms in the background (with subsampling for long files and SHA-1 disk caching in `%LocalAppData%\AmberolNet\waveforms`).
- Created `Controls/WaveformControl.cs` with single-pass `OnRender` drawing, reveal/shimmer animations, hover marker, and drag-seeking with time popup.
- Removed procedural waveform generation and consolidated `AudioEngine.Instance.Position` reads to once per frame.

## Phase 4 — Motion & Performance
- Created `Helpers/Motion.cs` as the central timing/easing system respecting `SystemParameters.ClientAreaAnimation`.
- Removed live `BlurEffect` from the backdrop in favor of 48px decoded crossfading bitmaps + `BitmapCache`, added `ColorAnimation` on gradients/accent, cover crossfades, Play/Pause icon crossfade, popup enter animations, `SmoothScroll` on lists, animated now-playing bars, and lyrics scale/opacity emphasis.

## Phase 5 — Volume Control & Keyboard Support
- Added `VolumeAndLimiterSampleProvider` to `Services/AudioEngine.cs` with perceptual `position^2` mapping, `Muted`, 30ms gain ramping, 80ms Play/Pause anti-pop fades, non-blocking track-switch fade, and soft-knee output limiter.
- Added bottom-toolbar volume button, rounded volume popover, volume HUD, debounced persistence (`volume`, `muted`), window-level keyboard shortcuts, and Keyboard Shortcuts dialog.

## Phase 6 — Amberol-Parity Features
- Added `Services/ReplayGainService.cs` (`Off` / `Track` / `Album`, including Opus `R128_*` tags) and ReplayGain submenu.
- Added full session restore (queue, track, paused position, panels, shuffle/repeat, speed), toast/snackbar queue (`ShowToast`), drag-and-drop overlay with background recursive folder scan, queue search/filter, Clear Queue with 5s Undo, drag-to-reorder, Play Next / Add to Queue context actions, and title/artist marquee.

## Phase 7 — Final QA, Cleanup & Documentation
- Unsubscribed `CompositionTarget.Rendering` and `AudioEngine` events on close and disposed `AudioEngine` cleanly.
- Switched corrupt-file playback errors to non-blocking toasts.
- Added `AutomationProperties.Name` to all icon-only buttons and increased backdrop darkening overlay for bright cover contrast.
- Updated `README.md` and added `CHANGELOG.md`.
