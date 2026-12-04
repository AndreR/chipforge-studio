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
  # Cwd: P:\GameDev\Dev\Midi2Sid\native\chipforge_dsp\cuda
  .\build_cuda.ps1
  ```
  Verify `0 bytes spill stores, 0 bytes spill loads` across all kernels.
- **Rust Native DLL (Windows MSVC + ScopeCppSDK `vc15`):**
  ```pwsh
  # Cwd: P:\GameDev\Dev\Midi2Sid\native\chipforge_dsp
  $vc = "C:\Program Files\Microsoft Visual Studio\18\Community\SDK\ScopeCppSDK\vc15"
  $env:PATH = "$vc\VC\bin;$env:PATH"
  $env:LIB = "$vc\VC\lib;$vc\SDK\lib"
  $env:INCLUDE = "$vc\VC\include;$vc\SDK\include\um;$vc\SDK\include\shared"
  $env:RUSTFLAGS = "-C target-cpu=native -C target-feature=+crt-static"
  cargo +stable-x86_64-pc-windows-msvc build --release
  cargo +stable-x86_64-pc-windows-msvc test --release
  ```
- **Mandatory Sync Targets:** Copy `target/release/chipforge_dsp.dll` to:
  1. `native/chipforge_dsp/target/native/release/chipforge_dsp.dll` (Tier-1 source for `ChipForge.Core.csproj`)
  2. `bin_dev/chipforge_dsp_native.dll` & `bin_dev/chipforge_dsp.dll`
  3. `tools/ChipForge.Tools/bin/Release/net10.0/chipforge_dsp_native.dll` (plus `resid_fp_batch.ptx` whenever CUDA changed)

## 2. `.sidfont` v1 Build & Improve Recipes (RTX 4090 Sweet Spot)
- **Standard Thorough Build (`1.4 cells/min` on RTX 4090):**
  ```pwsh
  & "P:\GameDev\Dev\Midi2Sid\tools\ChipForge.Tools\bin\Release\net10.0\ChipForge.Tools.exe" sidfont-build `
    --out "<path>.sidfont" --sf2 "C:\C64\SoundFonts\MuseScore_General.sf2" `
    --programs 0-15 --drums none --regs low,mid,high --durs short,long `
    --effort thorough --restarts 12 --cross-sid --compact `
    --workers 4 --intra-threads 1
  ```
- **Full-Matrix Build (with auto-aliases & cross-cell warm-start seeding):**
  Add `--durs short,long,sustained --velocities soft,mid,hard --legato`.
  - Execution waves: `Phase 1a (long/mid)` -> `Phase 1b (short/sustained)` -> `Phase 2 (soft/hard)`.
  - Auto-emitted aliases (`SidFontEntry.Aliases`): `percussive_decay` (`sustained -> long`), `velocity_invariant` (`soft/hard -> mid`), `legato_identical` (`legato -> retrigger`), each recording `eval_loss`, `delta_loss`, and `total_restarts`.
- **Keep-Better-Only Refinement:**
  `--improve --improve-above 0.35 --max-restarts 20` uses cumulative `TotalRestarts` + deterministic SplitMix64 seed offsets so retries never repeat previous random sequences.

## 3. Quick Audit & SID Physics Reference
- **Inspect Archive:** `ChipForge.Tools.exe sidfont-info "<pack>.sidfont"` or inspect `manifest.json` + `bank.json` inside the ZIP.
- **Calibrated Loss Thresholds:**
  - Melodic: `<= 0.20` (green), `<= 0.45` (yellow), `> 0.45` (red)
  - Drums: `<= 1.30` (green), `<= 2.20` (yellow), `> 2.20` (red)
- **Wavetable & Hardware Facts:**
  - `0xF5` = `SETAD`, `0xF6` = `SETSR` (GT2 ADSR commands, not pitch slides).
  - `same_chip_2v` / `same_chip_3v` are the only tiers where hardware RingMod (`0x04`) / Hard-Sync (`0x02`) exist (`ring_mod_ratio = 1.498` is merely a struct default when those wave bits are unset).
  - `cross_sid_2v` / `cross_sid_3v` run 1 voice per independent SID chip with separate filters and `$D418` `layer_vol`.
