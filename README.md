# Clip Manager

Clip Manager is a third-party OBS Studio plugin that watches video folders, displays clips in a compact dock, provides non-destructive IN/OUT trimming, and exports selected clips as a montage with optional transitions.

> Clip Manager is an independent project and is not developed, endorsed, or affiliated with the OBS Project.

## Inspiration and attribution

Clip Manager was inspired by [urzlab's Clipmaster desktop application](https://urzlab.com/clipmaster/) and its clip library, trimming, and montage workflow. Clip Manager is an independent implementation and does not use, copy, or incorporate any Clipmaster code.

## Features

- automatic discovery of new clips and thumbnail generation;
- compact clip selection directly in an OBS dock;
- non-destructive trimming with IN and OUT points;
- persistent numbering and indicators for trimmed or previously exported clips;
- multi-clip export with transitions and progress reporting;
- automatic hardware H.264 encoding through Intel Quick Sync, NVIDIA NVENC, AMD AMF, or Windows Media Foundation, with software fallback;
- atomic replacement of the previous output file;
- **Tools → Clip Manager…** panel for starting or stopping the engine and viewing combined CPU, memory, and GPU usage for the engine and its FFmpeg child process.

## How it works

1. Clip Manager watches the folders configured in Settings.
2. New replay files appear in the dock with a thumbnail, duration, and persistent number.
3. Left-click a clip to add or remove it from the export queue.
4. Right-click a clip to open the trim editor. Left-clicking the timeline moves the IN point; right-clicking moves the OUT point.
5. The export area shows the selected clips and their total duration.
6. Select **Export** to assemble the montage. After a successful export, the clips are marked as processed and the selection is cleared.

Watch folders, the output file, transitions, and the video encoder are configured with the dock's gear button. Selecting an encoder immediately runs a real 1080p60 one-frame test. **Automatic** displays the chosen encoder along with the rejection reason for every candidate tested before it, then falls back to x264 if no compatible hardware encoder can start. FFmpeg runs at below-normal process priority so OBS Studio remains favored while streaming.

In **Settings → Export load**, choose **Hybrid (experimental)** to reduce CPU and GPU load on compatible H.264 replays exported to MKV. Hybrid copies compatible video between edits and uses software encoding for cut edges and transitions. It verifies the finished video timeline and falls back to a full encode if necessary. The export status reports the path used.

In OBS, keep **Replay Buffer Filename Prefix** set to `Replay` under **Settings → Advanced → Recording**. Clip Manager looks for names such as `Replay 2026-12-03 20-15-00.mkv` so full stream recordings stay out of the gallery. Replays with a custom or blank prefix will be skipped. See the [OBS recording guide](https://obsproject.com/kb/standard-recording-output-guide).

## Screenshots

Screenshots are stored in [`docs/images`](docs/images). See its [image guide](docs/images/README.md) for the required filenames and suggested content.

<!-- Add these lines after the corresponding images are captured:
![Clip Manager dock](docs/images/dock-overview.png)
![Trim editor](docs/images/trim-editor.png)
![Export progress](docs/images/export-progress.png)
![Engine status](docs/images/engine-status.png)
-->

## Compatibility

- Windows 10 or Windows 11, x64;
- OBS Studio 31.1 or later;
- `obs-browser` enabled, as provided by the standard OBS Studio installation.

The distributed package is self-contained and includes the .NET engine and FFmpeg. Users do not need to install .NET or FFmpeg separately.

## Installation

1. Download `Clip-Manager-1.3.2-Setup.exe` from the Releases page.
2. Close OBS Studio completely, including its system-tray icon.
3. Run the installer and accept the administrator prompt.
4. Keep the proposed folder for a standard OBS installation. For portable OBS, choose `<OBS folder>\plugins\clip-manager`.
5. Restart OBS Studio, then open **Docks → Clip Manager**.

For a standard installation, files are installed under `C:\ProgramData\obs-studio\plugins\clip-manager`. Settings and library data are stored under `%APPDATA%\obs-studio\plugin_config\clip-manager`.

An installer-free ZIP is also available. Extract its `clip-manager` folder into:

```text
C:\ProgramData\obs-studio\plugins
```

## Uninstallation

Close OBS Studio, then open **Windows Settings → Apps → Installed apps → Clip Manager → Uninstall**. User settings and library data are preserved.

## Building on Windows

Requirements: Visual Studio 2022 with C++, CMake 3.30, Windows SDK, .NET SDK 8, Inno Setup 7, and a redistributable copy of `ffmpeg.exe`.

```powershell
dotnet publish .\engine\ClipManager.Engine.csproj -c Release -r win-x64 --self-contained true -o .\data\engine
cmake --preset windows-x64
cmake --build --preset windows-x64 --config Release
powershell -File .\scripts\Build-Release.ps1 -FfmpegPath C:\tools\ffmpeg.exe
```

## Privacy

Clip Manager operates locally. Its helper server listens only on `127.0.0.1:17394`; no clips or usage information are sent to an external service.

## License and third-party components

Clip Manager is released under GPL-2.0. Review [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) before redistributing a package, particularly the obligations associated with the selected FFmpeg binary.

## AI assistance disclosure

Generative AI tools were used substantially to assist with design, code, debugging, documentation, and visual asset creation. The maintainer reviews, tests, and takes responsibility for every published release. This disclosure must remain present in community resource submissions.
