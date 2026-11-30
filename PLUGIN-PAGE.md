# Clip Manager

**Turn replay clips into a finished montage without leaving OBS Studio.**

Clip Manager watches your recording folders and adds new clips to a compact OBS dock with thumbnails, durations, and persistent numbering.

## Features

- Automatic clip discovery and thumbnail generation
- Compact library inside OBS Studio
- Non-destructive IN/OUT trimming
- Markers for trimmed, selected, and previously exported clips
- Export queue with total duration
- Montage export with optional transitions and live progress
- Automatic hardware H.264 encoding with safe software fallback
- Configurable watch folders and output path
- Engine start/stop controls with CPU and memory statistics

## How it works

Left-click a clip to add it to the export queue. Right-click it to open the trim editor, where left- and right-clicks set the IN and OUT points. Select **Export** to combine the queue into one video. A successful export marks the processed clips and clears the selection.

## Requirements

Windows 10/11 x64, OBS Studio 31.1 or later, and the standard `obs-browser` module. The installer includes the required .NET runtime and FFmpeg.

Clip Manager operates locally and listens only on `127.0.0.1`. It is an independent third-party plugin and is not developed, endorsed, or affiliated with the OBS Project.

The workflow was inspired by [urzlab's Clipmaster desktop application](https://urzlab.com/clipmaster/). This independent implementation does not use, copy, or incorporate Clipmaster code.

Generative AI tools were used substantially to assist with design, code, debugging, documentation, and visual asset creation. The maintainer reviews, tests, and takes responsibility for every release.
