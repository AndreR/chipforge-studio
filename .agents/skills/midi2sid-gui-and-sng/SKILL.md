---
name: midi2sid-gui-and-sng
description: >-
  Domain checklist and pitfalls for Midi2Sid Skia visualizers (Scope Stage,
  Mastering Spectrum, SidFont 128x96 spectrograms) and GoatTracker 2 (.sng)
  import/playback timing, dynamics, and multi-subtune handling. Use when
  editing VoiceScopeStrip, ScopeDrawOperation, SidFontSpectrogramControl,
  SngReader, or PreviewAudioService.
---

# Midi2Sid GUI Visualizers & GoatTracker 2 (.sng) Checklist

## 1. Skia Visualizers & `.sidfont` Diagnostics
- **Zero-Alloc `Render()`:** Reuse `[ThreadStatic] SKPaint` instances inside `ICustomDrawOperation` (`ScopeDrawOperation`, `SidFontSpectrogramControl`).
- **Dense Heatmaps / Spectrograms (`128×96`):** Render via `SKBitmap` (`Bgra8888`) + `SKImage.FromBitmap` with `new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)` instead of per-cell `DrawRect` loops. Read dimensions dynamically from `SidFontVisualRecord.ErbTimeFrames` and `SidFontVisualRecord.ErbBands`.
- **1:1 SF2 ↔ Live SID Alignment:** Always render live `.sidfont` visuals and audition notes using the **resolved** `ActiveCell.Register` (`low=48`, `mid=60`, `high=79`) and `ActiveCell.Duration` (`short=0.18f`, `long=1.00f`), with total render window `gateSec + 0.25f` to match `SidFontBuildCommand`'s SF2 probe window.
- **Stage Mode Proportions:** On 1440p/4K screens, scale hardware LEDs, filter gauges, and 24-segment VU meters proportionally (`38 px` chip headers, `9 px` HUD LEDs) and pair with readable decoded parameters (ADSR in ms/%, Pulse duty %, Filter LP/BP/HP mode, Wavetable step names).

## 2. GoatTracker 2 (`.sng`) Import & Playback Invariants
- **Variable-Tempo Row Timestamps:** Never assume flat `row * secPerRow` for `.sng` playback or playhead mapping. Always compute cumulative timestamps via `SngReader.ComputeRowTimestamps(...)` honoring:
  - Global `0x0F` (`F02..F7F`)
  - Channel-local `0x0F` (`F80..FFF`, masked via `Data & 0x7F`)
  - Funktempo (`0x0E` / `F00..F01` alternating SpeedTable `StL`/`StR` ticks)
  Pass `rowTimesSec` into `PreviewTrackerSnapshot.Build(...)` so `RowForTime()` / `TimeForRow()` stay locked to audio.
- **Multispeed Detection:** Read embedded multispeed from the GTUltra `0x1F` footer (`offset +10..+13`) when present; for standard 1-SID GTS5 without a footer, infer multispeed from initial tempo ticks (`>= 18` → `4×`, `>= 9` → `2×`, else `1×`). Never inject a synthetic `CmdSetTempo` on `chRows[0][0]` if any channel in rows `0..15` already specifies `CmdSetTempo` or `CmdFunkTempo`.
- **Dynamics & Master Volume:** Honor per-note `0x05` (`CmdSetAd`), `0x06` (`CmdSetSr`), and global `0x0D` (`CmdSetMasterVol`) in `PreviewAudioService.LoadStandaloneSidPreview`.
- **Multi-Subtune `.sng`:** Preserve `SubtuneCount` and `ImportedSngSubtuneIndex` across `SngReader`, `StandaloneSongSpec`, `ProjectSession.LoadSngFile`, `PreviewAudioService`, and `Pipeline`.
