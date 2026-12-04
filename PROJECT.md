# AudioSplitter — Architecture & Codebase Index

> **Purpose:** Fast-lookup index for AI agents and developers. Read this instead of scanning source files.

## Overview & Stack
- **Type:** Windows desktop audio router, delay-compensation, and surround/EQ DSP app.
- **Framework:** WPF on `.NET 8` (`net8.0-windows`, `AudioSplitter.csproj`), using `NAudio` / WASAPI.
- **Repo:** `https://github.com/shotbyadii/audio-splitter` (branch `main`, latest tag `v0.5`).

## Build, Run & Release Commands
- **SDK path:** `$env:LocalAppData\Microsoft\dotnet\dotnet.exe`
- **Build Release:**
  ```powershell
  & "$env:LocalAppData\Microsoft\dotnet\dotnet.exe" build "AudioSplitter\AudioSplitter.csproj" -c Release
  ```
- **Launch built app:**
  `AudioSplitter\bin\Release\net8.0-windows\AudioSplitter.exe`
- **GitHub CLI (`gh`):** Refresh PATH first if needed:
  ```powershell
  $env:Path = [Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [Environment]::GetEnvironmentVariable("Path","User")
  ```
- **Clean Release packaging:** Always build from a detached `git worktree` of the target tag so local `router-config.json` is never bundled into the release `.zip`.

## Codebase Map

### Entry & Configuration
| File | Responsibility |
| --- | --- |
| `App.xaml` / `App.xaml.cs` | Application startup, global resources, theme resource dictionaries, single-instance / tray lifecycle. |
| `AudioSplitter.csproj` | `.NET 8` WPF project config, `NAudio` package reference, `app.ico` icon. |
| `RouterConfig.cs` | Serializable user config (`router-config.json`, gitignored): devices, delays, volumes, EQ/spatial, presets, theme, hotkeys. |
| `StartupHelper.cs` | Windows startup registry helper. |

### Main UI & Custom Controls
| File | Responsibility |
| --- | --- |
| `MainWindow.xaml` / `MainWindow.xaml.cs` | Main console UI: `Viewbox` aspect-locked scaling (1.2x launch size), device selectors, delay/volume sliders, preset Save/Load, live Rear/Listener/Front room diagram, `Amber Console` pixel-grid cursor glow, DWM title bar theming, and global hotkeys. |
| `ThemeManager.cs` | Switches between `Slate` and `Amber Console` themes and updates DWM window title bar colors. |
| `RotaryDial.xaml` / `RotaryDial.xaml.cs` | Custom rotary dial control for Bass, Treble, Width, and Spatial depth (drag, scroll-wheel, double-click reset, pixel-stepped styling in `Amber Console`). |
| `SegmentedMeter.xaml` / `SegmentedMeter.xaml.cs` | 32-segment peak/buffer level meter per output branch. |
| `SurroundDomeView.cs` | Interactive 3D perspective transparent acoustic dome visualizer with directional energy lobes and dynamic listener positioning. |
| `VolumeOsdWindow.xaml` / `VolumeOsdWindow.xaml.cs` | Floating on-screen display (OSD) for global volume hotkey adjustments. |

### Audio Engine & DSP
| File | Responsibility |
| --- | --- |
| `AudioRouterEngine.cs` | Core WASAPI loopback/capture-to-2ch/3ch-output routing engine, buffer management, calibration solo mode, and sync click generator. |
| `ChannelSplitter.cs` | Splits/routes incoming audio into Front, optional Center (Dialogue/Fill), and Rear output branches. |
| `DelayedOutputBranch.cs` | Per-branch output pipeline: delay compensation, channel volume/boost, auto-loudness, and meter reporting. |
| `DeviceClassifier.cs` | Inspects WASAPI device properties and model heuristics to classify speaker type (Laptop, BT, HDMI) and Stereo/Mono capability. |
| `MicSyncCalibrator.cs` | Sequential chirp cross-correlation calibrator using a selected microphone to auto-align per-speaker latencies. |
| `StereoDelayLine.cs` | Ring-buffer stereo delay line for ms-accurate lip-sync/room alignment. |
| `ToneEqProcessor.cs` | Real-time Bass/Treble shelf EQ DSP. |
| `SurroundAmbientProcessor.cs` | Zero-delay Cinema Surround / Ambient / Width spatial DSP. |
