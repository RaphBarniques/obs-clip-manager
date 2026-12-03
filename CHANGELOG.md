# Changelog

## 1.3.2

- filtered the gallery to files with the OBS `Replay` filename prefix;
- ignored existing untracked videos in external watched folders and detected new replay arrivals while the engine runs;
- hid missing replays and cleared their export selections on refresh;
- relinked known replays by filename when a unique match exists in the watched folders, preserving trims and clip numbers;
- hid clips outside the watched folders.

## 1.3.1

- limited Hybrid's final verification decoder to two threads to reduce the CPU spike at the end of export;
- retained full frame-timestamp verification.

## 1.3.0

- added an optional experimental Hybrid export profile for compatible H.264 replays and MKV output;
- copied compatible video between edits and re-encoded trim edges and transitions with x264;
- verified frame timestamps after joining and fell back to full encoding when validation failed;
- reported whether each export used Hybrid, Stream copy, or Full encode.

## 1.2.0 — 2026-12-01

- added Performance, Balanced, and Low Impact export-load profiles;
- paced Balanced exports at roughly 4× real time and Low Impact exports at roughly 2× real time;
- limited filter and x264 thread usage in the lower-impact profiles to preserve streaming headroom;
- added automatic English/French interface localization with a persistent manual language override;
- translated dock controls, settings, tooltips, clip badges, errors, and export progress;
- kept compact clip cards stable across languages by displaying duration values without a text prefix;
- preserved legacy Low Impact settings during migration to the new three-level control.

## 1.1.1 — 2026-12-01

- replaced the two-stage export pipeline with a faster single-pass video and audio graph;
- preserved native clip resolution and frame rate when inputs match, avoiding unnecessary scaling and FPS conversion;
- added a lighter no-transition concat mode while retaining frame-accurate trimming;
- benchmarked available encoders in Auto mode and displayed measured throughput in a compact info tooltip;
- added speed-focused x264, NVENC, Quick Sync, and AMF presets with safe software fallback;
- added a persistent purple Mute control beside Exporter and skipped the complete audio pipeline when enabled;
- added elapsed export time, reliable 100% completion reporting, and corrected tooltip hover behavior;
- improved the installer for in-place upgrades, preserved user data, removed the README prompt, and added warned OBS shutdown handling.

## 1.1.0 — 2026-11-30

- translated the public documentation to English;
- streamlined the plugin-page description;
- clarified inspiration, independence, and AI-assistance disclosures;
- added a screenshot guide for repository and plugin-page images.
- added automatic hardware H.264 encoding with Intel Quick Sync, NVIDIA NVENC, AMD AMF, and Windows Media Foundation support;
- added software fallback and below-normal FFmpeg process priority to protect OBS responsiveness during exports.
- added settings-time encoder diagnostics showing the selected encoder and hardware/driver rejection reasons;
- added combined GPU utilization for the engine and active FFmpeg process to the Tools status window.

## 1.0.1 — 2026-11-27

- prepared the first public release package and English documentation.

## 1.0.0 — 2026-11-26

- initial public Windows x64 release;
- compact OBS dock with clip library, trimming, and export queue;
- FFmpeg transitions and export progress;
- persistent numbering and markers for trimmed and last-exported clips;
- engine start/stop controls with CPU and memory statistics;
- ProgramData installer and portable OBS support;
- simplified public identity as “Clip Manager” and credited inspiration from urzlab's Clipmaster.
