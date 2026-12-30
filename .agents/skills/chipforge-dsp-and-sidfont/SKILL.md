---
name: chipforge-dsp-and-sidfont
description: >-
  Build, sync, and verify the native Rust+CUDA reSID-fp DSP engine and run or audit
  .sidfont v2 multi-profile SoundFont-for-SID builds in ChipForge Studio. Use when modifying native/chipforge_dsp,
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
  # Load the same vc15 PATH/INCLUDE/LIB env block from build.ps1 before cargo test (avoids link.exe not found):
  cargo +stable-x86_64-pc-windows-msvc test --release
  ```
- **Global CUDA Ref-Cache Test Isolation:** `test_vram_ref_lru_eviction_and_idle_release` can fail under parallel `cargo test --release --lib` because sibling tests share the global CUDA engine ref cache. Re-verify it isolated with `--exact` (full module path) before diagnosing a real regression.
- **CUDA Parity Test Setup (`firstwave: 0x09`):** `SidGenome::default()` sets `firstwave: 0x09`; when CPU uses `trim_test_f0 = true`, pass `trim_test_f0: vf.has_test_f0` in `GpuNoteJob` and `RESID_PATCH_FLAG_IS_REF` for `f_ref` (otherwise `sust_self` mismatches).
- **GUI File-Lock Note:** If `ChipForge.Gui` is running, it locks `src/ChipForge.Gui/bin/Debug/net10.0/ChipForge.Core.dll` (`MSB3027`). Build `ChipForge.Tools.csproj` standalone or close the GUI before rebuilding it.
- **Mandatory Sync Targets & SHA256 Check:** `build_cuda.ps1` emits `native/chipforge_dsp/cuda/build/resid_fp_batch.ptx` (not `cuda/resid_fp_batch.ptx`). Sync BOTH `chipforge_dsp.dll` and `chipforge_dsp_native.dll` to:
  1. `native/chipforge_dsp/target/native/release/chipforge_dsp.dll` (Tier-1 source for `ChipForge.Core.csproj`)
  2. `bin_dev/chipforge_dsp_native.dll` & `bin_dev/chipforge_dsp.dll`
  3. `tools/ChipForge.Tools/bin/Release/net10.0/` & `src/ChipForge.Gui/bin/Release/net10.0/` (plus `resid_fp_batch.ptx` to those dirs, `src/ChipForge.Cli/bin/Release/net10.0/`, and `tests/ChipForge.Tests/bin/Release/net10.0/` whenever CUDA changed)
  Confirm identical hashes with `Get-FileHash -Algorithm SHA256` to catch stale `chipforge_dsp.dll` copies.

## 2. `.sidfont` v2 Multi-Profile Build & Improve Recipes (RTX 4090 Sweet Spot)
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
  - **`CrossEvalMatrix` (`cross_eval_matrix` in `entries/<folder>/<profile>.json`):** Stores cell-to-cell evaluation losses across all cells of a melodic entry; populated during build and refreshed on `--reevaluate`.
  - **Multi-Profile Text Sources:** Unpack/pack/sync via `sidfont-unpack`, `sidfont-pack`, and `sidfont-sync` (`sidfonts-src/<pack>/` + external `.sdfvb` visual bundles).
  - **Explicit Multispeed & Offline Packing:** Always pass `--multispeed 4` when targeting `8580_4x` (`sidfont-build` defaults to `8580_1x`). For local rebuilds use `sidfont-pack --src <dir> --out <file.sidfont> --no-sync` (loads `.bin` visuals from `.cache/sidfont-visuals` without network sync). Ignore sequential `visual_id` shifts and `cross_eval_matrix` reformatting when reviewing `sidfonts-src/` diffs after `sidfont-unpack`.
  - **Curated `8580_1x` Check After Global Sync:** After a full `sidfont-sync` (`4x -> 2x -> 1x`), verify any previously curated `8580_1x` entries (`Imported new` can add lower-speed tiers into cells intentionally kept free of dark LP tiers).
  - **Batch `convert` Output Truncation:** `ConversionPipeline` truncates long `.sng` output basenames to `..._<4hex>.sng`; batch conversion scripts should validate `$LASTEXITCODE -eq 0` and directory `.sng` counts rather than `Test-Path $requestedLongSngPath`.
- **Keep-Better-Only Refinement:**
  `--improve --improve-above 0.35 --max-restarts 20` uses cumulative `TotalRestarts` + deterministic SplitMix64 seed offsets so retries never repeat previous random sequences.

## 3. Quick Audit & SID Physics Reference
- **Inspect Archive:** `ChipForge.Tools.exe sidfont-info "<pack>.sidfont"` or inspect `manifest.json` + `entries/<folder>/{meta,8580_1x,8580_2x,8580_4x}.json` inside the ZIP (not `bank.json`).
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
  - **Illegal `0x06` RM/Sync Audit Scope:** Only inspect oscillator writes (`0x10 <= wave < 0xF0` with `note < 0x80`; rows with `wave < 0x10` or `note >= 0x80` are tick delays) on `1V` tiers or 1-voice-per-chip tiers (`cross_sid_2v`/`cross_sid_3v`; `cross_sid_4v`/`6v` pair 2 voices per chip and allow `0x06`).
  - **Percussion Loop Tails & `FT` Wraparounds:** Check high-loss percussion for sustained tonal loop tails (`wt_loop >= 0` + `Sustain > 0`, e.g. via `audio-judge slice` in note gaps) and melodic/string filter envelopes for 8-bit `FT` modulo-256 wraparounds (`env_start + env_ticks * env_step` outside `0..255`). Because `--improve` keeps prior lower-loss tiers, problematic legacy entries may require a clean-seed rebuild without inheriting the buggy tier.

## 4. Audio2Sid Sidecar (`tools/audio2sid_proto.py` [BETA])
- Run with `.venv-audio2sid\Scripts\python.exe` and `$env:PYTHONNOUSERSITE="1"` to isolate PyTorch/ONNX-GPU from user site-packages.
- Pipeline invariants: 2-point RANSAC beat grid + exact integer-tick MIDI export, bar-salience + Viterbi/DP for Lead/Bass, separate `crash` (`49`) / `ride` (`51`) detection, YIN-F0 octave verification for `audio_refs.json`, and beat-grouped voice-led `Chords`.


## 5. Neural Seed Predictor (`.cfnn`), SF2 Combos & Multi-SID Post-Optimizer
- **Python-ML-Venv & ONNX-Export (`tools/ml/`):** Global Python 3.10 has a broken `torch` (`fbgemm.dll`); always use `py -3.11 -m venv` with `torch cu124` + `onnx onnxscript onnxruntime`. Avoid `nn.AdaptiveAvgPool2d` with dynamic batch axes during ONNX export (use fixed `nn.AvgPool2d` over the `16x24` ERB grid). Export `.cfnn` (`f16` weights) via `tools/ml/export_cfnn.py` so `chipforge_dsp` needs zero external runtime DLLs.
- **`nn_seed.rs` Safety & Parallel Tests:** Never use `OnceLock` for reloadable models (use `RwLock<Option<Arc<...>>>` + `AUTO_INIT_DONE` so `load_neural_seed_model` / `CHIPFORGE_NN_SEED_MODEL=off` work cleanly). Validate `.cfnn` bounds (`k <= 64`, `dim <= 2048`, `checked_mul`, `is_finite()`, `feat_std > 1e-8`) and keep reload tests isolated on a local `ModelSlot` so parallel `cargo test` determinism/bit-identity tests never race.
- **SF2 Combo Probes & `.sidfont` Combos:** For `chipforge_render_sf2_combo_probe`, always query exact output length first (`outBuf: null, outLen: 0`) because `write_f32_out` truncates silently (`wav.len().min(dst.len())`). Route GM percussion `bank == 128` to MIDI channel `9` rather than `CC 0 = 128` on channel `0`, and key `CrossEvalTargetsCache` + `FinalizeEntryAliasesCore` by full combo identity rather than primary `GmProgram`.
- **Multi-SID & Filter Post-Optimizer:** Keep `entry.FilterUsed` synced after Joint-Mix 2d, respect `chipModels[entry.ChipIdx]` in all post-passes (never merge across chips), guard `AppendFilterBypass` with `tables.FtL.Count <= 253`, and verify `IsActiveFilterPtr` before applying 3-point filter bridges so bypasses (`0x90 0x00`) never overwrite active section filters.
- **Full-Mix Acoustic Verification (`chipforge-audio-judge`):** Low single-note autotune loss does not guarantee mix clarity or 6581 filter stability. After building/updating `.sidfont` packs or editing filter/mix post-optimizers, load `.agents/skills/chipforge-audio-judge/SKILL.md` and run `ChipForge.Tools.exe audio-judge ab` / `corpus-diff` to check for `MASKED_IN_MIX`, `FILTER_6581_COLLAPSE`, `ROUGH_MODULATION`, and `VitalityGuardrails` (`ExitCode != 3`).

## 6. CUDA-Optimierung, Autotune-Invarianten & Repo-Hygiene
- **Kein `atomicAdd` auf `float` im Shared Memory für deterministische Reduktionen:** `atomicAdd` auf `float` (z. B. `s_chroma[12]`, `s_fine[48]`) erzeugt 1-ULP-Nichtdeterminismus über Runs/Thread-Counts hinweg. Stattdessen deterministische, aufsteigende Bin-Akkumulation verwenden.
- **CUDA Register- & SMEM-Occupancy (`__launch_bounds__`):** Zusätzliches Shared Memory oder Register-Druck (`91 -> 120` Register) kann die SM-Occupancy halbieren und die Laufzeit verdoppeln. Bei kritischen Kernels `__launch_bounds__(threads, minBlocksPerMultiprocessor)` setzen (z. B. `__launch_bounds__(128, 5)` für `<= 96` Register) und Occupancy per `ptxas`/Profiler prüfen.
- **Messen statt Schätzen (`CHIPFORGE_CUDA_PROF=1`):** Fast-Path-Trefferraten und echte Kernel-Anteile immer mit Zählern/Profilern verifizieren (z. B. traf ein `span < 8192` O(1)-Guard bei 24 kHz nur `< 12 Hz`).
- **Mixed-Batch Flag-Konsistenz in `autotune`:** Batch-weite Flags wie `batch_fast_f1` müssen **vor** `job_flags` berechnet werden, damit Feature-Extraktion (`RESID_PATCH_FLAG_FAST_F1`) und Loss-Auswertung auf gemischten Vibrato-Batches konsistent bleiben.
- **Token-effizientes Monolith-Refactoring:** Große Rust-Module (`autotune`, `drums`, `cuda_backend`, `loss`) per lokalem Python-Skript entlang exakter Top-Level-Item-Grenzen aufteilen und `mod.rs`-Re-Exports beibehalten.
- **Git-Hygiene bei parallelen Agenten:** Wenn ein weiterer Agent im selben Repo arbeitet, niemals `git add -A` verwenden; stattdessen immer explizite Dateipfade pro logischem Commit-Paket stagen.

## 7. Filter Keytracking, Multispeed Vibrato, STFT Screening & `.sidseeds` v4 Invariants
- **Filter Keytracking (`filt_res` Upper Bits `4..6`) & 6581 DAC-Kink Parity:** `kt_idx` (`0..=4` = `0%/25%/50%/75%/100%`) is packed into bits `4..6` of `FilterSpec::filt_res` (preserving the 49-byte `FilterSpec` layout). Always preserve `filt_res & 0xF0` during resonance mutations (`variants.rs`, `cross_sid.rs`, `same_chip.rs`) and mask `& 0x0F` on all hardware register writes. Never use binary search on `FilterFp::cutoff_hz_for_fc` because the 6581 Bit-10 DAC kink (`0x7F -> 0x80`) is non-monotonic; use the cached 256-entry `OnceLock` LUT linear scan (`sid_model.rs`) and delegate C# export keytracking (`GenomeTables.ApplyFilterKeytrack`) via `chipforge_apply_filter_keytrack` FFI. Pass real `midi_pitch` through all CPU/GPU/fallback filter paths and pre-clamp `ft_r` (`ft_l == 0x00`) and `filt_env_start` to `cut_floor..=0xFF` (`0x04` 8580 / `0x34` 6581) before keytracking.
- **Multispeed Vibrato, Cache Keys & STFT Screening Parity:** Scale `vib_cmp` by `ms_scale` with `& 0xFE` even-alignment (odd `vib_cmp` causes pitch drift) and shift `vib_shift` by `+log2(ms_scale)` in all generators, polishers, and `cross_sid` mutations. Clear BOTH `vibdelay = 0` and `has_vib = 0` when disabling vibrato. Include multi-stage `pt_*` and `mod_*` in `GenomeCacheKey`, and always clear `eval_cache` + re-evaluate `global_best_loss` when `coord_aa_decimation != search_aa_decimation`. Avoid single-bin `sust_fine_deficit_max^2` in loss (use `sust_fine_deficit_mean_sq` + `sust_h_deficit_max^2` + `low_h_slope_loss` so 2V/3V chorus comb-filtering isn't mis-penalized). Gate `analytic_mix_vib_penalty` on `!fast_f1_loss` in both `eval_stft_mix_losses_batch` and `eval_analytic_8580_filter_grid_losses`.
- **Dynamic `KeyRange` & `.sidseeds` v5 (`CFBK`):** Persist `key_range` alongside `register_anchors` on `SidFontEntry` so `--resume`/`--improve`/`--reevaluate`/`CrossEval` produce identical clamped probe triplets. `SidFontBucketStore` strictly requires `CFBK` v5 (444-float Discover signatures `pack_erb_sig444`, 16-bin QD buckets in `TryAddHit`, finite-score guards, `Elites` write-back); always reset `hasFiltCompact = false` whenever `winner1vG`/`winner1vF` is overwritten.
- **`.sidseeds` v5 `TrueLoss` & Real-Loss Pre-Evaluation:** Each entry carries `TrueLoss` (NaN = proxy only). Discover measures the real multi-pitch loss of a full bucket (`EvaluateBucketTrueLoss`) and keeps only the lower quartile (P25); the rest is marked consumed (hash only). `sidfont-discover --evaluate-only --effort studio ...` re-evaluates existing seeds; `GetUnconsumedSeeds` returns evaluated entries first by real loss. Migrate v4 once via `tools/migrate_sidseeds_v4_to_v5.py` (no v4 reader in code; old GUI builds see v5 as empty). The Discover proxy score barely correlates with real loss (Spearman ~0.08) - never rank seeds by it.
- **Canonical Loss Settings & Ring/Sync Strip:** Every single-genome evaluation in the builder needs AA decimation + onset align enabled (`NativeDsp.EvalGenomeLoss` does; raw `chipforge_eval_loss` does not and gives e.g. 24.8 instead of 8.8). `WithoutModBits()` changes the sound: re-measure the tier loss after every strip (`EvalMelodicTierLossEx`) and run `--reevaluate` afterwards, otherwise records are unreachable and `--improve` finds nothing. Legato refinement must start from the stripped winner.
- **PowerShell:** `[IO.File]::ReadAllText/WriteAllText` resolve relative paths against the process cwd, not `cd`; always pass absolute paths (otherwise empty files appear in the repo root).
- **SidFont Hygiene (Alias Precedence, Critical Defects, Polished Origin):** `SidFontStack.LookupCellStatic` always resolves real cells before `Aliases`; whenever an alias is written (`TryHandleSustainedAlias`, `TryHandleVelocityInvariantAlias`), prune any stale real cell for `aliasKey` only after confirming `ResolveAliasTargetCell(...) is not null` under the same `lock (ctx.Sync)` (`ApplyAliasAndPruneZombieCell`). `SidFontArchive.ParetoPruneTiers` drops tiers with a measured `SidFontQualityGate.HasCriticalDefect(qp)` whenever at least one clean (or unprofiled) tier exists in the cell (retaining defective tiers only as fallback if all are defective). In `RefineShortBucketIdentifiability`, any `inherited` tier whose `Layers` are mutated must be updated to `Origin = inherited_polished` and `SourceMultispeed = ctx.Multispeed` (`MarkMutatedInheritedTiersPolished`).
- **Rust↔C# `align(8)` Struct Parity:** When mirroring Rust `#[repr(C, align(8))]` structs in `ChipForge.Core` (e.g. `NativeAbMetrics`), use `[StructLayout(LayoutKind.Explicit, Size = N)]` with an explicit 8-byte anchor field rather than relying on `LayoutKind.Sequential` (which aligns to the largest field, e.g. 4 bytes for `float`).