# Third-party notices

Clip Manager is an independent third-party plugin.

## Inspiration

Clip Manager was inspired by [urzlab's Clipmaster desktop application](https://urzlab.com/clipmaster/). No Clipmaster code, component, or file is used by this project.

## OBS Studio

The plugin uses the OBS Studio development interfaces. OBS Studio is distributed under GPL-2.0 or later. See <https://github.com/obsproject/obs-studio>.

## .NET

The engine is built with .NET 8, distributed by Microsoft under the MIT license. See <https://github.com/dotnet/runtime>.

## FFmpeg

The 1.1.0 package includes the FFmpeg 9.1 Essentials Build from Gyan.dev. This static build is licensed under GPLv3. Its original archive has SHA-256 `b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd` and corresponds to FFmpeg commit `74e4393595`.

- binary: <https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.1-essentials_build.zip>
- corresponding source: <https://github.com/FFmpeg/FFmpeg/tree/74e4393595>
- legal information: <https://ffmpeg.org/legal.html>

Before publishing a release, the maintainer must:

- identify the exact source and version of the FFmpeg binary;
- verify its `ffmpeg -version` output and configuration;
- include the corresponding license;
- publish or link the exact corresponding source code on the same hosting service as the distributed release.

`FFMPEG-BUILD.txt`, `FFMPEG-LICENSE.txt`, and `FFMPEG-README.txt` are included in the package. This document is not legal advice.
