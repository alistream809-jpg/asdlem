# BLACKFRAME — Windows screen recorder

WPF (.NET 8) + FFmpeg (Desktop Duplication `ddagrab`, NVENC / AMF / Quick Sync / x264) + NAudio (WASAPI).

## Get the .exe (no local tooling needed)
1. Create a GitHub repo and push this folder.
2. **Actions → Build BLACKFRAME → Run workflow** (or push a tag like `v1.0.0` for a Release).
3. Download `BLACKFRAME-Setup.exe` (installer) or `BLACKFRAME-portable-win64.zip` from the run's Artifacts / Release.

## Build locally (Windows)
```
dotnet publish src/Blackframe/Blackframe.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
Put `ffmpeg.exe` (a build with ddagrab + nvenc/amf/qsv, e.g. BtbN "win64-gpl") into `publish/`.

## How it works
- Video: FFmpeg `ddagrab` (GPU Desktop Duplication) at 30/60 FPS, scaled to 720p/1080p/1440p, encoded with the best working GPU encoder (probed at startup). Written to crash-safe MKV segments.
- Audio: WASAPI mic + system loopback written as raw PCM with wall-clock-aligned silence padding. Keyboard/mouse click sounds are generated effects mixed at the exact event time.
- Stop: video is stream-copied; audio is processed (noise suppression, gate, auto level, limiter), mixed, trimmed to the first video frame and muxed to MP4/MKV.
- Pause/Resume: new segment per resume; segments are joined losslessly on stop.
- Recovery: unfinished sessions in `%LOCALAPPDATA%\BLACKFRAME\sessions` are finalized at next launch.
- The app window uses `WDA_EXCLUDEFROMCAPTURE`, so it never appears in recordings.

## Honest limitations
- Window capture records the screen area of the window (crop); keep it in front and unobstructed.
- Multi-monitor index uses Windows' monitor order, which normally equals DXGI output order on the primary GPU.
- No echo cancellation (not reliably possible offline) — use headphones for system audio.
- Keyboard/mouse "sounds" are generated effects, not recorded input audio. Real typing sound comes via the microphone.
- Hotkeys use RegisterHotKey: they work over games in borderless/windowed and most fullscreen modes, but not over apps running as admin unless BLACKFRAME is also run as admin; anti-cheat games may block capture.
- Audio temp files are uncompressed (≈0.4 MB/s per source) until you press Stop.
