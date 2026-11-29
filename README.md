<div align="center">

# AudioSplitter

### Real-time Windows surround & multi-output audio router with per-speaker latency sync, auto mono/stereo detection, tone EQ, and system-wide OSD volume control.

<br/>

[![Platform: Windows](https://img.shields.io/badge/Platform-Windows_10%2F11-0078D4?style=for-the-badge&logo=windows&logoColor=white&labelColor=0d1117)](#prerequisites)
[![Framework: .NET 8 WPF](https://img.shields.io/badge/.NET-8.0_WPF-512BD4?style=for-the-badge&logo=dotnet&logoColor=white&labelColor=0d1117)](#build--run)
[![Audio: NAudio WASAPI](https://img.shields.io/badge/Audio-NAudio_WASAPI-22C55E?style=for-the-badge&labelColor=0d1117)](#architecture)
[![Built with Antigravity](https://img.shields.io/badge/Built_with-Google_Antigravity-4285F4?style=for-the-badge&logo=google&logoColor=white&labelColor=0d1117)](https://antigravity.google)
[![License: MIT](https://img.shields.io/badge/License-MIT-a855f7?style=for-the-badge&labelColor=0d1117)](LICENSE)

</div>

---

## What This Solves

Built to turn a mixed desktop setup—such as **powered Bluetooth stereo speakers in front** (e.g., Edifier R1700BT) plus a **projector's built-in mono HDMI speaker at the back** (e.g., Lumio Arc 5)—into a synchronized multi-speaker setup on Windows without extra Bluetooth dongles or external AV receivers.

Because Bluetooth audio typically trails HDMI by 150–350 ms and runs on a separate hardware clock, playing to both normally produces echo and drift. **AudioSplitter** captures Windows audio via a virtual sink, splits Front and Rear channels, delays the faster output to match Bluetooth down to the millisecond, and keeps both clocks locked without stuttering.

---

## Architecture

```text
Windows Apps (VLC 5.1 / BitChord / Browser / FxSound)
        │
        ▼
VB-Audio Virtual Cable (CABLE Input — 2.0 or 5.1, 32-bit float)
        │
        ▼  WasapiLoopbackCapture
ChannelSplitter (5.1 Discrete or Stereo Ambient / Mirror + Auto Loudness)
        ├──▶ Front Branch (Stereo) ─▶ StereoDelayLine ─▶ ToneEqProcessor ─▶ JitterRing ─▶ WasapiOut (Bluetooth)
        └──▶ Rear Branch  (Mono)   ─▶ StereoDelayLine ─▶ ToneEqProcessor ─▶ JitterRing ─▶ WasapiOut (HDMI)
```

---

## Key Features

- **Per-Speaker Millisecond Sync (`0–600 ms`):** Live delay sliders + `±1 ms` / `±5 ms` buttons and a built-in **Sync Click (`T`)** pulse generator to align Bluetooth and HDMI by ear.
- **Zero-Stutter Jitter & Clock-Drift Engine:** Pull-driven `JitterRingSampleProvider` with startup pre-buffering, smooth fade ramps, selectable stability profiles (`60 / 90 / 130 ms`), and single-frame drift nudging.
- **Automatic Stereo / Mono Detection:** Detects 1-channel endpoints and single-speaker projectors (`Lumio`, `Arc 5`, `Projector`, `JBL Go`) to output in-phase mono mixes without phase cancellation, with manual `STEREO`/`MONO` overrides.
- **Smart Channel Splitting & Cinema Surround DSP (`Ambient Surround` / `Stereo Mirror`):**
  - **Discrete 5.1 / 7.1:** Routes Front L/R + Center/LFE to Front and Back L/R to Rear (with automatic 250 ms fallback to stereo ambience if a 6ch virtual cable receives 2.0 audio).
  - **Zero-Delay Cinema Surround DSP:** Dynamic vocal-band dialogue ducking (keeps speech anchored on the front screen) plus a 120 Hz 2nd-order Butterworth high-pass crossover on rear audio without adding timing offset.
  - **Auto Loudness Boost:** Optional upward leveler + soft limiter tailored for low-wattage rear projector speakers.
- **Unified Volume + Master OSD + Global Hotkeys:**
  - Single `0–200%` slider per speaker (`0–100%` adjusts Windows endpoint volume; `101–200%` adds clean digital boost).
  - Proportional **Master Volume (`0–150%`)** + Mute with a bottom-center **Windows-style OSD overlay** and global hotkeys (`Ctrl + Alt + PgUp / PgDn`, `Ctrl + Alt + End`).
- **Per-Output Minimal EQ & Spatial Width (Rotary Dials):** Independent 110 Hz **Bass** (`±12 dB`), 6.5 kHz **Treble** (`±12 dB`), and Mid/Side **Spatial Width** (`0–200%`) controlled via drag/scroll **rotary dials** (double-click to reset), completely bypassed when flat for bit-transparent Hi-Res FLAC playback.
- **Dual Visual Themes (`Slate` & `Amber Console`):** Switch live in the header between **Slate** (OLED `#09090B` rounded cards) and **Amber Console** (electroluminescent `#FFBF24` phosphor aesthetic with pixel typography, scanlines, themed Windows 11 titlebar, and mouse-reactive background pixel matrix).
- **Live Room Stage & Segmented Meters:** Top-down projector-to-screen diagram with audio-reactive Front/Rear sound waves alongside 32-segment vertical LED meters.
- **Aspect-Locked Scaling & Contextual Icon Presets:** Resizable `Viewbox` UI with `WM_SIZING` aspect lock, single-dropdown presets with contextual **New / Delete / Save / Revert** icon actions, close-to-tray persistence, and optional **Run at Windows Startup** in the tray menu.

---

## Prerequisites

1. **Windows 10 / 11** with **.NET 8 Desktop Runtime** (or [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build from source).
2. **[VB-Audio Virtual Cable](https://vb-audio.com/Cable/):**
   - Set **`CABLE Input (VB-Audio Virtual Cable)`** as your Windows Default Playback Device (or route **FxSound** output into `CABLE Input` if you use FxSound).
   - *(Optional for discrete 5.1)*: Open `mmsys.cpl` → **`CABLE Input`** → **Configure** → **5.1 Surround**.
   - *(Optional for Hi-Res FLAC in BitChord)*: Use **WASAPI Shared Mode** in BitChord and set `CABLE Input` → **Properties → Advanced** to **24-bit, 96000 Hz** (or 192000 Hz).
   - *(Optional for VLC 5.1)*: Set **Audio → Stereo Mode → `Original`** and disable HDMI/SPDIF passthrough in VLC Preferences.

---

## Build & Run

```powershell
git clone https://github.com/shotbyadii/audio-splitter.git
cd audio-splitter
dotnet build AudioSplitter.csproj -c Release
.\bin\Release\net8.0-windows\AudioSplitter.exe
```

### Quick Calibration
1. Select **`CABLE Input (VB-Audio Virtual Cable)`** as **Capture Source**, your Bluetooth speakers as **Front**, and your projector HDMI as **Rear**.
2. Click **Start Routing**.
3. Press **`T`** (or click **Sync Click (T)**) and slide **Rear Delay Compensation** until both speakers click as one.
4. Balance each channel's volume, adjust **Master Volume** anytime via **`Ctrl + Alt + PgUp / PgDn`**, and save a **Preset**.

---

## License

MIT License — Copyright (c) 2026 Aditya ([shotbyadii](https://github.com/shotbyadii)). See [LICENSE](LICENSE).
