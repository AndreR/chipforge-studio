---
name: chipforge-dsp-and-sidfont
description: >-
  Build, sync, and verify the native Rust+CUDA reSID-fp DSP engine and run or audit
  .sidfont v1 SoundFont-for-SID builds in ChipForge Studio. Use when modifying native/chipforge_dsp,
  rebuilding CUDA PTX or chipforge_dsp_native.dll, running sidfont-build / sidfont-info,
  or diagnosing autotune spectrogram/audio artifacts.
---

# ChipForge Studio Rust+CUDA DSP & `.sidfont` Runbook

## 1. Local CUDA PTX + Rust Native DLL Build & Sync
- **CUDA SM 8.9 PTX (`nvcc` 12.4):**
  ```pwsh
  # Cwd: P:\GameDev\Dev\ChipForgeStudio\native\chipforge_dsp\cuda
  .\build_cuda.ps1
  ```
  Verify `0 bytes spill stores, 0 bytes spill loads` across all kernels.
- **Rust Native DLL (Windows MSVC + ScopeCppSDK `vc15`):**
  ```pwsh
  # Cwd: P:\GameDev\Dev\ChipForgeStudio\native\chipforge_dsp
  .\build.ps1          # Release + automatic ScopeCppSDK vc15 fallback & DLL copy
  .\build.ps1 -Native  # Local Zen3/AVX2 native build (chipforge_dsp_native.dll)
  cargo +stable-x86_64-pc-windows-msvc test --release
  ```
- **GUI File-Lock Note:** If `ChipForge.Gui` is running, it locks `src/ChipForge.Gui/bin/Debug/net10.0/ChipForge.Core.dll` (`MSB3027`). Build `ChipForge.Tools.csproj` standalone or close the GUI before rebuilding it.
- **Mandatory Sync Targets:** Copy `target/release/chipforge_dsp.dll` to:
  1. `native/chipforge_dsp/target/native/release/chipforge_dsp.dll` (Tier-1 source for `ChipForge.Core.csproj`)
  2. `bin_dev/chipforge_dsp_native.dll` & `bin_dev/chipforge_dsp.dll`
  3. `tools/ChipForge.Tools/bin/Release/net10.0/chipforge_dsp_native.dll` (plus `resid_fp_batch.ptx` whenever CUDA changed)

## 2. `.sidfont` v1 Build & Improve Recipes (RTX 4090 Sweet Spot)
- **Standard Thorough Build (`1.4 cells/min` on RTX 4090):**
  ```pwsh
  & "P:\GameDev\Dev\ChipForgeStudio\tools\ChipForge.Tools\bin\Release\net10.0\ChipForge.Tools.exe" sidfont-build `
    --out "<path>.sidfont" --sf2 "C:\C64\SoundFonts\MuseScore_General.sf2" `
    --programs 0-15 --drums none --regs low,mid,high --durs short,long `
    --effort thorough --restarts 12 --cross-sid --compact `
    --workers 4 --intra-threads 1
  ```
- **Full-Matrix Build (with auto-aliases & cross-cell warm-start seeding):**
  Add `--durs short,long,sustained --velocities soft,mid,hard --legato`.
  - Execution waves: `Phase 1a (long/mid)` -> `Phase 1b (short/sustained)` -> `Phase 2 (soft/hard)`.
  - Auto-emitted aliases (`SidFontEntry.Aliases`): `percussive_decay` (`sustained -> long`), `velocity_invariant` (`soft/hard -> mid`), `legato_identical` (`legato -> retrigger`), `cross_cell_invariant` (register/duration forwarding when anchor `delta <= 0.04` & `<= 0.35`), each recording `eval_loss`, `delta_loss`, and `total_restarts`.
  - **1-SID `2V/3V` Opt-In & Targeted Pass:** `SameChip2v`/`SameChip3v` are opt-in (`--same-chip-mv`) or run via the targeted `2V/3V-Pass` (`--mv-only`).
  - **`CrossEvalMatrix` (`cross_eval_matrix` in `bank.json`):** Stores cell-to-cell evaluation losses across all cells of a melodic entry; populated during build and refreshed on `--reevaluate`.
- **Keep-Better-Only Refinement:**
  `--improve --improve-above 0.35 --max-restarts 20` uses cumulative `TotalRestarts` + deterministic SplitMix64 seed offsets so retries never repeat previous random sequences.

## 3. Quick Audit & SID Physics Reference
- **Inspect Archive:** `ChipForge.Tools.exe sidfont-info "<pack>.sidfont"` or inspect `manifest.json` + `bank.json` inside the ZIP.
- **Safe Single-Instrument Re-Eval (no live pack mutation):** Copy the `.sidfont` to `$env:TEMP\test.sidfont` and run:
  `ChipForge.Tools.exe sidfont-build --out $env:TEMP\test.sidfont --sf2 "C:\C64\SoundFonts\MuseScore_General.sf2" --programs <N> --drums none --reevaluate --workers 4`.
- **HVSC / GT2 Classics Extraction:** `ChipForge.Tools.exe hvsc-extract --out sidfonts/HVSC_Classics_8580_1x.sidfont [--hvsc-dir C:\C64\C64Music\MUSICIANS] [--gt2-dir C:\C64\goattracker2] [--model 8580|6581] [--max-sids 14] [--max-instruments 200]`.
- **Calibrated Loss Thresholds (4-Tier Cluster-Map & Auto-Trainer):**
  - Melodic: `<= 0.15` (Sehr nah / deep green), `<= 0.28` (Gut / lime), `<= 0.48` (Kompromiss / yellow), `> 0.48` (Schwach / red)
  - Drums: `<= 1.00` (Sehr nah / deep green), `<= 1.50` (Gut / lime), `<= 2.20` (Kompromiss / yellow), `> 2.20` (Schwach / red)
- **Loss & Matrix Invariants:**
  - Melodic (`loss.rs`): includes 48-bin narrowband `sust_fine_spec` peak excess, `sust_h_invented_max` (`H2..H16`), `sust_invented_max`, `16x24` `sust_band_ex_max`, and `corr_2d`.
  - Drums (`drums.rs`): includes `d_corr_erb`, `d_corr_fine`, `max_missing_band`, `max_band_dev²`, and symmetric `d_am_missing` (ratchets).
  - `ProcessMelodicItem` populates 54-cell `CrossEvalMatrix` automatically for newly created/updated tiers (`BuildCrossEvalTargets` + `ComputeTierCrossEvalMatrix`).
- **Wavetable & Hardware Facts:**
  - `0xF5` = `SETAD`, `0xF6` = `SETSR` (GT2 ADSR commands, not pitch slides).
  - `same_chip_2v` / `same_chip_3v` are the only tiers where hardware RingMod (`0x04`) / Hard-Sync (`0x02`) exist (`ring_mod_ratio = 1.498` is merely a struct default when those wave bits are unset).
  - `cross_sid_2v` / `cross_sid_3v` run 1 voice per independent SID chip with separate filters and `$D418` `layer_vol` (and optional signal-driven `delay_frames` `0..3` for double-strikes/swells via leading WT delay).

## 4. Audio2Sid Sidecar (`tools/audio2sid_proto.py` [BETA])
- Run with `.venv-audio2sid\Scripts\python.exe` and `$env:PYTHONNOUSERSITE="1"` to isolate PyTorch/ONNX-GPU from user site-packages.
- Pipeline invariants: 2-point RANSAC beat grid + exact integer-tick MIDI export, bar-salience + Viterbi/DP for Lead/Bass, separate `crash` (`49`) / `ride` (`51`) detection, YIN-F0 octave verification for `audio_refs.json`, and beat-grouped voice-led `Chords`.
