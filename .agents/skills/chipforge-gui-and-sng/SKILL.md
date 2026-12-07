---
name: chipforge-gui-and-sng
description: >-
  Domain checklist and pitfalls for ChipForge Studio Skia visualizers (Scope Stage,
  Mastering Spectrum, SidFont 128x96 spectrograms), SidFont Tester & Forge
  hardware-accurate auditioning/UI invariants, and GoatTracker 2 (.sng)
  import/playback timing, dynamics, and multi-subtune handling. Use when
  editing VoiceScopeStrip, ScopeDrawOperation, SidFontSpectrogramControl,
  SidFontViewModel, SidFontAuditionService, ForgeViewModel, ForgeWindow,
  SngReader, or PreviewAudioService.
---

# ChipForge Studio GUI Visualizers & GoatTracker 2 (.sng) Checklist

## 1. Skia Visualizers & `.sidfont` Diagnostics
- **Zero-Alloc `Render()`:** Reuse `[ThreadStatic] SKPaint` instances inside `ICustomDrawOperation` (`ScopeDrawOperation`, `SidFontSpectrogramControl`).
- **Dense Heatmaps / Spectrograms (`128×96`):** Render via `SKBitmap` (`Bgra8888`) + `SKImage.FromBitmap` with `new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)` instead of per-cell `DrawRect` loops. Read dimensions dynamically from `SidFontVisualRecord.ErbTimeFrames` and `SidFontVisualRecord.ErbBands`.
- **1:1 SF2 ↔ Live SID Alignment:** Always render live `.sidfont` visuals and audition notes using the **resolved** `ActiveCell.Register` (`low=48`, `mid=60`, `high=79`) and `ActiveCell.Duration` (`short=0.18f`, `long=1.00f`, `sustained=2.40f`), with total render window `gateSec + 0.25f` to match `SidFontBuildCommand`'s SF2 probe window.
- **Stateful SID Sequence Auditioning:** Never mix isolated single-note renders additively (`+=`) for chords or melodies. Always route through `SidFontRenderer.RenderTierStereoSequence(...)` with explicit C64 tracker channels (`Channel: 0..2`) so persistent `resid_fp` chip(s) enforce real hard-restart voice stealing and shared chip filtering.
- **RingMod / Hard-Sync Display Guard:** `SidGenome.RingModRatio` defaults to `1.498f` on every genome. Only show `RM`/`SYNC` tags or secondary-voice modulator sub-cards on `same_chip_2v` / `same_chip_3v` tiers when a wavetable row (`0x10..0xEF`) actually sets bit `0x04` (RingMod) or `0x02` (Hard-Sync); otherwise label same-chip multi-voice tiers as Unison/Chorus.
- **4-Stage Quality Scale & Forge Cluster Colors:** Keep SidFont Tester and Forge Cluster-Map aligned on the 4-tier quality scale (`Sehr nah` `#10B981`, `Gut` `#84CC16`, `Kompromiss` `#FACC15`, `Schwach` `#F2555A`; Melodic `≤ 0.15 / 0.28 / 0.48`, Drums `≤ 1.00 / 1.50 / 2.20`). Render active Forge tiles in distinct Violet (`#C084FC`) so they never visually collide with amber/yellow quality tiers.
- **Forge ↔ Tester Pack & SF2 Sync:** Clicking a finished Forge tile must pass `(outputPath, sf2Path, entryId, cellKey)` to `SidFontViewModel.InspectFromForgeAsync(...)` so the target `.sidfont` is hot-reloaded if newer/different and the Forge `.sf2` overrides the Tester's A/B reference.
- **Stage Mode Proportions:** On 1440p/4K screens, scale hardware LEDs, filter gauges, and 24-segment VU meters proportionally (`38 px` chip headers, `9 px` HUD LEDs) and pair with readable decoded parameters (ADSR in ms/%, Pulse duty %, Filter LP/BP/HP mode, Wavetable step names).
- **Avalonia `ComboBox` `-1` Guard & `SettingsStore` Lock Precedence:** In `DataTemplate`/dynamic `ItemsSource` `ComboBox` bindings (`SelectedIndex` TwoWay), always ignore `value < 0` before clamping (`if (value < 0) return;`) so Avalonia template-detach writebacks never reset preselected values to `0`. In `SettingsStore.Apply`, never overwrite manifest-locked fields (e.g., `MultispeedIndex` when `vm.IsTargetArchiveExisting` is true) and clamp persisted indices to the current options range (`MultispeedOptions` = `["1×", "2×", "4×"]`, indices `0..2`).
- **Combo Entry Parity (`ComboLayers is { Count: >= 2 }`):** Forged multi-layer combos have `GmProgram == null && GmPercNote == null`. Any UI/Forge/Visual path checking `GmProgram is not null || GmPercNote is not null` (`ReferenceVisual`, `ForgeViewModel.OpenForEntry`, `HasGmReference`) must explicitly handle `ComboLayers is { Count: >= 2 }` (e.g., routing existing combos to `OpenForCombo(..., improve: true)`).

## 2. GoatTracker 2 (`.sng`) Import & Playback Invariants
- **Variable-Tempo Row Timestamps:** Never assume flat `row * secPerRow` for `.sng` playback or playhead mapping. Always compute cumulative timestamps via `SngReader.ComputeRowTimestamps(...)` honoring:
  - Global `0x0F` (`F02..F7F`)
  - Channel-local `0x0F` (`F80..FFF`, masked via `Data & 0x7F`)
  - Funktempo (`0x0E` / `F00..F01` alternating SpeedTable `StL`/`StR` ticks)
  Pass `rowTimesSec` into `PreviewTrackerSnapshot.Build(...)` so `RowForTime()` / `TimeForRow()` stay locked to audio.
- **Multispeed Detection:** Read embedded multispeed from the GTUltra `0x1F` footer (`offset +10..+13`) when present; for standard 1-SID GTS5 without a footer, infer multispeed from initial tempo ticks (`>= 18` → `4×`, `>= 9` → `2×`, else `1×`). Never inject a synthetic `CmdSetTempo` on `chRows[0][0]` if any channel in rows `0..15` already specifies `CmdSetTempo` or `CmdFunkTempo`.
- **Dynamics & Master Volume:** Honor per-note `0x05` (`CmdSetAd`), `0x06` (`CmdSetSr`), and global `0x0D` (`CmdSetMasterVol`) in `PreviewAudioService.LoadStandaloneSidPreview`.
- **Multi-Subtune `.sng`:** Preserve `SubtuneCount` and `ImportedSngSubtuneIndex` across `SngReader`, `StandaloneSongSpec`, `ProjectSession.LoadSngFile`, `PreviewAudioService`, and `Pipeline`.


## 3. Avalonia Binding, Settings & Forge Combo Invariants
- **`ComboBox.SelectedIndex = -1` Guard:** Avalonia writes `-1` back during template attach/detach. Any index/program setter bound to `ComboBox.SelectedIndex` (e.g. `ComboLayerVm.Program`) must ignore `value < 0` so pre-populated GM programs are not overwritten to `0`.
- **`NumericUpDown` Nullable Binding:** Bind `NumericUpDown.Value` (`decimal?`) to explicit nullable `decimal?` wrapper properties on ViewModels rather than directly to non-nullable `int`/`float`.
- **`SettingsStore` vs. Manifest Detection:** When restoring persisted Forge settings (`MultispeedIndex`, etc.), never overwrite values already detected from an existing archive (`!vm.IsTargetArchiveExisting`), and clamp legacy enum indices to the current option count (`<= 2` for `1x/2x/4x`).
- **Forge Combo & Async Audition:** `OpenForEntry` on an existing `ComboLayers` entry must call `OpenForCombo(..., improve: true)` (`IsImproveMode = true; ImproveAboveText = "0"`), whereas new combos use `IsBuildMode = true`. Run SF2 combo audition rendering via `Task.Run(...)` + `Dispatcher.UIThread` and wrap `async void` click handlers in `try/catch`. All new UI labels belong in all 10 `Locales/*.json` files via `{l:T ...}` / `Loc`.
