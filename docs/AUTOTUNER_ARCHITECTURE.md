# SidFont Autotuner & Forge — Developer Architecture

*German version: [`docs/AUTOTUNER_ARCHITECTURE.de.md`](AUTOTUNER_ARCHITECTURE.de.md)*

---

## Table of Contents

1. [Layer Overview & File Map](#1-layer-overview--file-map)
2. [Native DLL Resolution, ABI & FFI Entry Points](#2-native-dll-resolution-abi--ffi-entry-points)
3. [Data Model, Timing Grid & Acoustic Signal Parameters](#3-data-model-timing-grid--acoustic-signal-parameters)
4. [Modes, Effort Presets & C# Orchestration](#4-modes-effort-presets--c-orchestration)
5. [Melodic Optimization in Detail (`ProcessMelodicItem` & `autotune.rs`)](#5-melodic-optimization-in-detail-processmelodicitem--autotuners)
6. [Drum Optimization in Detail (`ProcessDrumItem` & `drums.rs`)](#6-drum-optimization-in-detail-processdrumitem--drumsrs)
7. [reSID-fp Synthesis Model (6581 vs. 8580) & Dry/Filter Separability (`resid_fp.rs`, `sid_model.rs`)](#7-resid-fp-synthesis-model-6581-vs-8580--dryfilter-separability-resid_fprs-sid_modelrs)
8. [Acoustic Feature Extraction & Loss Functions (`loss.rs`, `drums.rs`)](#8-acoustic-feature-extraction--loss-functions-lossrs-drumsrs)
9. [CUDA Backend, Kernel Architecture & Host Orchestration (`cuda_backend.rs`, `cuda/*.cu`)](#9-cuda-backend-kernel-architecture--host-orchestration-cuda_backendrs-cudacu)
10. [Deviation Metrics & Cross-Eval Matrix (`SidFontDeviationHelper`, `CrossEvalMatrix`)](#10-deviation-metrics--cross-eval-matrix-sidfontdeviationhelper-crossevalmatrix)
11. [Auto-Trainer Priority Scheduler (`SidFontBuilderService`, `AutoTrainer`)](#11-auto-trainer-priority-scheduler-sidfontbuilderservice-autotrainer)
12. [Live Subprogress, Checkpoints & Benchmark Toolchain](#12-live-subprogress-checkpoints--benchmark-toolchain)
13. [Known Architecture Bottlenecks & Observations (Current State)](#13-known-architecture-bottlenecks--observations-current-state)

---

## 1. Layer Overview & File Map

The SidFont Autotuner spans six architectural layers from the Avalonia GUI and CLI drivers down to SIMD-tuned Rust DSP and CUDA SM 8.9 batch kernels:

| Layer | Key Files | Responsibility |
| --- | --- | --- |
| **GUI / ViewModel** | `src/ChipForge.Gui/Shell/ForgeWindow.axaml`<br>`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs` | Mode selection, scope & Δ filters, Defrag cluster map, 500 ms live UI poll (`OnPollTick`), Auto-Trainer dashboard, dynamic worker scaling (CPU/GPU/temp telemetry) |
| **Orchestration (C#)** | `src/ChipForge.Core/SidFont/SidFontBuilderService.cs`<br>`src/ChipForge.Core/SidFont/SidFontDeviationHelper.cs`<br>`src/ChipForge.Core/SidFont/SidFontModels.cs`<br>`src/ChipForge.Core/AutotuneEffort.cs` | Dependency wave scheduling, alias detection, cross-eval matrix computation, Pareto tier pruning, Auto-Trainer priority pool, async checkpoint writer, effort preset definitions |
| **CLI & Benchmarks** | `tools/ChipForge.Tools/Commands/SidFontBuildCommand.cs`<br>`tools/ChipForge.Tools/Commands/SidFontSyncCommand.cs`<br>`tools/ChipForge.Tools/Commands/BenchInstrCommand.cs`<br>`tools/ChipForge.Tools/Commands/BenchP2Command.cs`<br>`tools/ChipForge.Tools/Commands/GmBankCommand.cs` | Headless `.sidfont` build/improve/reevaluate driver, multispeed cascade sync (`sidfont-sync`), determinism & ablation benchmarks, legacy per-cell GM bank generator |
| **FFI & SIMD Loader** | `src/ChipForge.Core/NativeDsp.cs`<br>`native/chipforge_dsp/src/lib.rs` | `#[repr(C)]` / `[StructLayout(Sequential)]` blittable ABI (`NativeSidGenome`, `NativeFilterSpec`, `NativeSearchOptions`, variant/drum result structs), CPUID-based SIMD DLL resolver, `catch_unwind` FFI guards |
| **Native DSP (Rust)** | `native/chipforge_dsp/src/autotune.rs`<br>`native/chipforge_dsp/src/drums.rs`<br>`native/chipforge_dsp/src/loss.rs`<br>`native/chipforge_dsp/src/sid_model.rs`<br>`native/chipforge_dsp/src/resid_fp.rs`<br>`native/chipforge_dsp/src/sf2_synth.rs` | Melodic & drum coarse sweeps, lockstep funnel SA, coordinate & compass polish, filter grid, Cross-SID & Same-Chip multi-voice optimizers, cycle-exact reSID-fp synthesis, psychoacoustic feature extraction & loss, `rustysynth` SF2 reference probing |
| **CUDA Backend** | `native/chipforge_dsp/src/cuda_backend.rs`<br>`native/chipforge_dsp/cuda/resid_fp_batch.cu`<br>`native/chipforge_dsp/cuda/resid_fp_loss.cu`<br>`native/chipforge_dsp/cuda/resid_fp_types.h`<br>`native/chipforge_dsp/cuda/resid_fp_twiddles.cuh`<br>`native/chipforge_dsp/cuda/build_cuda.ps1` | Dynamic `nvcuda.dll` Driver API loader, cross-worker GPU micro-batcher, fused reSID-fp voice+filter+AA rendering kernels, VRAM feature extraction (Bluestein STFT, ERB, Goertzel vibrato), Cross-SID mix kernel |

---

## 2. Native DLL Resolution, ABI & FFI Entry Points

### 2.1 SIMD DLL Resolution (`NativeDsp.cs`, `build.ps1`)

At static initialization, `NativeDsp` resolves `chipforge_dsp` from `AppContext.BaseDirectory` in strict priority order:

1. Environment variable `CHIPFORGE_DSP_PATH` (explicit file path override)
2. `chipforge_dsp_native.dll` (`-C target-cpu=native`, local developer build)
3. `chipforge_dsp_v4.dll` (x86-64-v4: AVX-512F/VL/BW/CD/DQ)
4. `chipforge_dsp_zen3.dll` (AMD `AuthenticAMD` CPUID Family >= `0x19` + x86-64-v3)
5. `chipforge_dsp_v3.dll` (x86-64-v3: AVX2 + FMA + BMI1/2 + LZCNT + POPCNT)
6. `chipforge_dsp_avx2.dll` (legacy AVX2 + FMA alias)
7. Fallback: `chipforge_dsp.dll` (baseline SSE2)

**Build pitfall:** Whenever `#[repr(C)]` structs change in Rust (`SidGenome` = 108 B, `FilterSpec` = 49 B, `SearchOptions` = 28 B, `Drum2SidResult` = 336 B, etc.) and only `build.ps1` without `-Native` is executed, an older `chipforge_dsp_native.dll` remains in the output directory and continues to take precedence. C# then reads shifted fields (for example `Loss1v == 0.0f` after `chipforge_optimize_drum_2sid_ex`). Always run both builds after Rust struct or FFI changes:

```pwsh
native\chipforge_dsp\build.ps1
native\chipforge_dsp\build.ps1 -Native
```

### 2.2 Autotuner FFI Entry Points (`NativeDsp.cs` ↔ `lib.rs`)

All exported `extern "C"` functions are wrapped in `ffi_guard` (`std::panic::catch_unwind`), validate pointer alignment/length via `slice_from_raw_checked`, and decode `SearchOptions` by `struct_size` prefix-copy (with a legacy 20-byte Phase-3a guard clamping `copy_len` to 19 bytes so trailing padding cannot clobber `enable_aa_decimation`).

| FFI Export (`lib.rs` / `NativeDsp.cs`) | Rust Implementation | Role & Key Outputs |
| --- | --- | --- |
| `chipforge_optimize_instrument` | `autotune::optimize_instrument_sa` | Legacy 1V melodic SA optimizer (fixed defaults, no `SearchOptions`) |
| `chipforge_optimize_instrument_ex` | `autotune::optimize_instrument_sa_top_k` + `focused_48k_coord_polish` (or `optimize_instrument_sa_ex`) | Primary 1V melodic optimizer; when `enable_48k_polish != 0 && sr >= 44100`, downsamples references 2× (`24 kHz`), searches top-6 at half-rate, rescores top-6 at `48 kHz` 4× AA, and runs 8-axis `focused_48k_coord_polish` |
| `chipforge_eval_filter_grid` | `autotune::eval_filter_grid_parallel` | Evaluates an explicit `FilterSpec` array over 1 or `N` genomes; returns per-filter loss array |
| `chipforge_refine_instrument_variants_ex` | `autotune::refine_instrument_variants_ex` | Tunes 1V filtered (`preferred_filter`), 2V RingMod/Hard-Sync, and 2V/3V detuned ensemble variants starting from `dry_winner` -> `InstrumentVariantsResult` |
| `chipforge_refine_cross_sid_variants_ex` | `autotune::refine_cross_sid_variants_ex` | Residual-based Cross-SID 2V and 3V multi-filter layering with independent `DetuneCents` and 4-bit `$D418` `LayerVol` (`1..15`) -> `CrossSidVariantsResult` |
| `chipforge_optimize_melodic_same_chip_ex` | `autotune::optimize_melodic_same_chip_ex` | Independent Single-SID `same_chip_2v` / `same_chip_3v` with per-voice `$D417` filter routing on top of a `CrossSidVariantsResult` |
| `chipforge_refine_legato_retrigger` | `autotune::refine_legato_retrigger` | Stateful 3-note sequence comparison of No-HR (`0x81`/`0x82` when LFSR-safe `D <= R <= A`) vs. HR (`0x02`) for legato retriggering |
| `chipforge_optimize_drum_ex` | `drums::optimize_drum_patch_ex` | Single-voice percussion optimizer (`enable_filter = 0` dry or `1` filtered) across Stages 1–6 |
| `chipforge_optimize_drum_2sid_ex` | `drums::optimize_drum_cross_sid_2v` | Runs filtered 1V drum optimization, then searches a 2nd independent SID layer (`Vol2`, `Detune2Cents`) -> `Drum2SidResult` (336 B) |
| `chipforge_optimize_drum_same_chip_2v_ex` | `drums::optimize_drum_same_chip_2v` | Optimizes Single-SID 2-voice drum sharing `$D417` (both routing directions + dry layer polish) -> `Drum2SidResult` |
| `chipforge_optimize_drum_3sid_ex` | `drums::optimize_drum_cross_sid_3v` | Adds a 3rd Cross-SID drum layer on top of `Drum2SidResult` -> `Drum3SidResult` |
| `chipforge_eval_drum_loss_ex` | `drums::eval_drum_cross_sid_loss` | Evaluates current dual-gate drum loss for 1–3 layers against a reference WAV (used by Reevaluate & Cascade Sync) |
| `chipforge_eval_cross_sid_loss_ex` | `autotune::eval_single_genome_ex` (1 layer) / `render_cross_sid_mix` + `compute_patch_loss` (2–3 layers) | Evaluates melodic patch loss for 1–3 layers (used by alias checks, Reevaluate, CrossEvalMatrix, and Cascade Sync) |
| `chipforge_render_sf2_probe_vel` | `sf2_synth::render_sf2_probe_with_vel` (or `render_fallback_probe`) | Renders a velocity-aware (`1..127`) `rustysynth` SF2 reference probe; calling with `out_buf = null` queries required sample count |

Additional support exports used during autotuning include `chipforge_dsp_version`, `chipforge_cuda_available`, `chipforge_set_worker_slot`, `chipforge_get_worker_subprogress`, `chipforge_synth_genome`, `chipforge_render_cross_sid_note`, and `chipforge_render_cross_sid_note_stereo`.

---

## 3. Data Model, Timing Grid & Acoustic Signal Parameters

### 3.1 Patch & Bank Data Structures

* **`SidGenome` (`NativeSidGenome`, 108 bytes):**
  * Envelope & gate: `ad` (`A << 4 | D`), `sr` (`S << 4 | R`), `gatetimer`, `firstwave`, `role_ch`
  * Vibrato: `has_vib`, `vibdelay`, `vib_cmp`, `vib_shift`
  * Wavetable (`wt_len` <= 16, optional `wt_loop` >= 0): pairs `(wt_wave[i], wt_note[i])`:
    * `0x10..0xEF`: SID waveform (`0x11` Tri, `0x21` Saw, `0x41` Pulse, `0x81` Noise, combinations, bit 0 = gate) + note (`0x00..0x7F` relative semitone offset, `0x80..0xDF` absolute MIDI note, `0x80` keep pitch)
    * `0x01..0x0F` with `0x80`: frame delay (`N` ticks)
    * `0xF1` / `0xF2`: portamento up / down (`wt_note` = speed, `0xF1/0x00` = stop)
    * `0xF5` / `0xF6`: mid-note `SETAD` / `SETSR` (sustain drop only)
  * Pulse table: parametric `pt_init`, `pt_att_ticks`, `pt_att_delta`, `pt_lfo_ticks`, `pt_lfo_speed`, plus optional 16-row GT2 pulse table (`pt_len`, `pt_loop`, `pt_l[16]`, `pt_r[16]`)
  * Ring modulation / hard sync: `ring_mod_ratio`, `mod_ratio_end`, `mod_sweep_ticks`, plus `max_gate_sec` and `dur_rows`
* **`FilterSpec` (`NativeFilterSpec`, 49 bytes):** `filt_enabled`, `filt_mode` (`LP`/`BP`/`HP` bits `0x90..0xF0`), `filt_cutoff` (8-bit GT2 cutoff mapped to 11-bit `fc`), `filt_res` (`0..15`), `filt_voice_mask`, dynamic filter envelope (`filt_env_start`, `filt_env_ticks`, `filt_env_step`, `filt_env_delta`), filter LFO (`filt_lfo_ticks`, `filt_lfo_speed`), Stage-2 transition (`filt_stage2_delay`, `filt_stage2_mode`, `filt_stage2_cutoff`, `filt_stage2_res_mask`), and optional 16-row GT2 filter table (`ft_len`, `ft_loop`, `ft_l[16]`, `ft_r[16]`).
* **`SidFontCell` & Tiers:** One cell stores Pareto-non-dominated `SidFontTier` variants across `(Loss, Voices, TableCost)` — `minimal`, `compact`, `dry_1v`, `filtered_1v`, `same_chip_2v`, `same_chip_3v`, `cross_sid_2v`, `cross_sid_3v` (and `cross_sid_4v`/`cross_sid_6v` for migrated ring-mod multi-layer tiers) — along with `LoudnessDb`, `SpecDeltaDb`, `SpecCorr2D`, `Origin` (`native` / `inherited` / `inherited_polished`), `TotalRestarts`, and optional per-tier `CrossEvalMatrix`.

### 3.2 Clock & Multispeed Timing Constants (`sid_model.rs`, `resid_fp.rs`)

| Parameter | Exact Expression / Value | Notes |
| --- | --- | --- |
| PAL C64 CPU / SID Clock | `PAL_CLOCK_HZ = 985_248.4 Hz` | Exact PAL oscillator & envelope clock |
| SID Frequency Scale | `PAL_SID_FREQ_SCALE = 985248.4 / 16777216.0` | `≈ 0.058725858 Hz/LSB` (24-bit phase accumulator) |
| Filter Half-Clock | `PAL_CLOCK_HZ * 0.5 = 492_624.2 Hz` | reSID-fp Type 3 / Type 4 SVF & ExternalFilter clock |
| PAL Base Frame Rate | `PAL_FPS = 985248.0 / 19656.0` | `≈ 50.124542 Hz` (312 lines × 63 cycles) |
| Physical Hard-Restart | `gt_hr = ceil(0.034 * fps).clamp(2, 0x3F)` | Targets ~34 ms hard-restart window across multispeeds |
| Physical No-HR | `gt_nohr = 0x80 \| gt_hr.min(0x0F)` | Used for LFSR-safe legato (`D <= R <= A`) |

**Multispeed frame rates, `samples_per_frame = round(sr / eff_fps).max(16)`, and physical gate timers:**

| Multispeed | Scale | `eff_fps` (Hz) | `22050 Hz` | `24000 Hz` | `44100 Hz` | `48000 Hz` | `gt_hr` | `gt_nohr` |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `0x` | `0.5×` | `25.062` | `880` | `958` | `1760` | `1915` | `0x02` | `0x82` |
| `1x` | `1.0×` | `50.125` | `440` | `479` | `880` | `958` | `0x02` | `0x82` |
| `2x` | `2.0×` | `100.249` | `220` | `239` | `440` | `479` | `0x04` | `0x84` |
| `4x` | `4.0×` | `200.498` | `110` | `120` | `220` | `239` | `0x07` | `0x87` |

### 3.3 Sample Rates & 4× Anti-Aliased Decimation

* **`Fast` / `Normal` presets:** `22050 Hz` (`enable_48k_polish = 0`).
* **`Thorough` / `Exhaustive` presets:** `48000 Hz` (`enable_48k_polish = 1`, `enable_aa_decimation = 1`).
  * During `chipforge_optimize_instrument_ex`, when `enable_48k_polish != 0 && sample_rate >= 44100`, references are downsampled 2× via `downsample_2x_butterworth` to `24000 Hz`. The entire 1V dry search (`optimize_instrument_sa_top_k`) runs at `24000 Hz` with `search_aa_decimation = false` (except an accidental `aa_decimation` pass-through in the Adaptive Rescue 2nd `coordinate_descent_polish`, see Section 5.4). Top-6 candidates are then rescored and 8-axis polished at `48000 Hz` with 4× oversampled Butterworth LP4 anti-aliasing (`fc = min(0.43 * sr, 18500.0) Hz`, i.e., `18500 Hz` at `48000 Hz`).
  * Subsequent melodic refinement stages (`refine_instrument_variants_ex`, `refine_cross_sid_variants_ex`) execute directly at `48000 Hz` with `aa_decimation = false`, whereas `optimize_melodic_same_chip_ex` and `refine_legato_retrigger` run at `48000 Hz` with 4× AA enabled.
  * Drum optimization (`drums.rs`) enables 4× Butterworth AA decimation whenever `sample_rate >= 44100`.

### 3.4 Matrix Axes, Durations & Bank Compaction Stats

| Axis | Values | Parameters |
| --- | --- | --- |
| **Melodic Programs** | `0..127` (128 GM instruments) | 3 probe pitches per register |
| **Percussion Notes** | `35..81` (47 GM drums) | Single pitch, `0.14 s` gate / `0.32 s` SF2 probe (SID dynamic tail up to `0.40..1.60 s` if needed) |
| **Registers** | `low`, `mid`, `high` | `low = [36, 43, 48]`, `mid = [55, 60, 67]`, `high = [72, 79, 84]` |
| **Durations** | `short`, `long`, `sustained` | `short`: `0.18 s` gate / `0.43 s` SF2 / `0.63 s` SID<br>`long`: `1.00 s` gate / `1.25 s` SF2 / `1.45 s` SID<br>`sustained`: `2.40 s` gate / `2.65 s` SF2 / `2.85 s` SID<br>*(SF2 tail = `+0.25 s`; SID render tail = `+0.45 s`)* |
| **Velocities** | `soft`, `mid`, `hard` | `soft`: MIDI `48` / `dyn 0.40`<br>`mid`: MIDI `96` / `dyn 0.80`<br>`hard`: MIDI `127` / `dyn 1.00` |
| **Articulations** | `retrigger`, optional `legato` | `legato` refines `gatetimer` on 3-note sequences or emits `legato_identical` alias |

* **Work-item totals:** Default melodic axes (`3 regs × 2 durs [short, long] × 1 vel [mid]`) yield **6 cells/program** (`128 × 6 = 768`, plus `47` drums = **815 items**). Full axes (`3 × 3 × 3`) yield **27 retrigger cells/program** (`54` with legato), i.e., `128 × 27 + 47 =` **3,503 work items**.
* **Shipped GM bank compaction (actual `.sidfont` archives):**
  * `Default_GM_8580_1x.sidfont`: `324` native cells, `714` tiers, `98` aliases
  * `Default_GM_8580_2x.sidfont`: `324` native cells, `698` tiers, `98` aliases
  * `Default_GM_8580_4x.sidfont`: `441` native cells, `1,178` tiers, `129` aliases

---

## 4. Modes, Effort Presets & C# Orchestration

### 4.1 Execution Modes

| Mode | Core (`SidFontBuildOptions`) | CLI (`ChipForge.Tools`) | GUI (`ForgeWindow`) | Behavior |
| --- | --- | --- | --- | --- |
| **Build** | `Improve=false`, `AutoTrainer=false`, `Reevaluate=false` | `sidfont-build [--resume]` | `Neu / Fortsetzen` | Builds missing cells in dependency waves; skips already built cells when `Resume=true` |
| **Improve** | `Improve=true`, `Resume=true`, optional `ImproveAbove` / `DeviationMin` | `sidfont-build --improve [--improve-above X]` | `Optimieren` | Re-optimizes existing cells/aliases using disjoint SplitMix64 seeds (`ComputeSeedForRestartPass`) while preserving best existing tiers |
| **Auto-Trainer** | `AutoTrainer=true`, `Improve=true` | *(Core/GUI only)* | `Auto-Trainer` | Continuous priority-scheduled loop over all melodic + drum cells until `CancellationToken` or `LimitMinutes` |
| **Multi-Voice Pass** | `OnlyMultiVoiceCandidates=true` | `sidfont-build --mv-only` | `Multi-Voice Pass` | Skips 1V dry search when existing 1V is present (skips cell completely if `loss < 0.22` or `SameChip2v/3v` exists) and focuses on 2V/3V variants |
| **Reevaluate** | `Reevaluate=true` | `sidfont-build --reevaluate` | `Re-Evaluieren` | Re-scores all stored tiers against current `CurrentLossVersion` (`v8.3`), regenerates visuals & 27-target `CrossEvalMatrix`; resets `TotalRestarts = 0` on worsened cells |
| **Cascade Sync / Backport** | `SidFontCascadeSync.SyncFromLowerMultispeed` | `sidfont-sync --base A --target B` | `Sync / Import` | Imports & tick-rescales tiers from lower multispeed (e.g., `1x -> 2x -> 4x`) with optional `48 kHz` re-evaluation |

### 4.2 Effort Presets (`AutotuneEffort.cs`)

| Field | `Fast` | `Normal` | `Thorough` | `Exhaustive` |
| --- | --- | --- | --- | --- |
| `Iterations` | `140` | `400` | `1200` | `4000` |
| `SampleRateHint` (Hz) | `22050` | `22050` | `48000` | `48000` |
| `Population` | `1` | `8` | `16` | `16` |
| `Restarts` (preset base) | `3` | `3` | `4` | `6` |
| `ParallelRestarts` | `0` | `0` | `1` | `1` |
| `MaxWtRows` | `5` | `5` | `8` | `16` |
| `SweepCountsInBudget` | `1` | `0` | `0` | `0` |
| `WildcardPct` | `0` | `10` | `15` | `20` |
| `AllowWtLoop` | `0` | `0` | `1` | `1` |
| `AllowNoiseChiffCrisp` | `0` | `1` | `1` | `1` |
| `EnableCmdSetadSetsr` | `0` | `0` | `1` | `1` |
| `EnableCmdPorta` | `0` | `0` | `1` | `1` |
| `EnableWaveAlternation` | `0` | `0` | `1` | `1` |
| `EnableOnsetAlign` | `0` | `1` | `1` | `1` |
| `EnableAnalyticalSeeds` | `0` | `1` | `1` | `1` |
| `EnableCoordPolish` | `0` | `1` | `1` | `1` |
| `EnableAaDecimation` | `0` | `1` | `1` | `1` |
| `Enable48kPolish` | `0` | `0` | `1` | `1` |
| `PolishPct` | `25` | `25` | `25` | `25` |

### 4.3 Default Differences Across Core, CLI & GUI

| Setting | Core (`SidFontBuildOptions`) | CLI (`SidFontBuildCommand`) | GUI (`ForgeViewModel`) | Notes |
| --- | --- | --- | --- | --- |
| `Effort` | `Thorough` | `Normal` | `Thorough` (`EffortIndex = 2`) | CLI defaults to `Normal` unless `--effort` is passed |
| `Restarts` | `12` | `1` | `12` | Clamped to `1..24` (`Math.Clamp(restarts, 1, 24)`) when copied to `searchOpts.Restarts`; forces `ParallelRestarts = 1` |
| `MaxRestarts` | `0` (unlimited) | `0` (unlimited) | `24` | Caps cumulative per-cell restarts across sessions |
| `Workers` | `4` | `1` | `2` (or `"Auto"` -> starts at `2`, max `24`) | GUI `"Auto"` activates dynamic worker scaling |
| `CrossSid` / `Compact` | `true` / `true` | `false` / `false` | `true` / `true` | CLI requires explicit `--cross-sid` and `--compact` |
| `IncludeDrums` | `false` | `true` (`--drums all` default) | UI scope filter | In `--reevaluate`, omitting both `--programs` and `--drums` includes all existing entries |
| `SeedMode` | `"best"` | `"best"` | `"best"` | Falls back silently to `"mapped"` if `CoverageCsvPath` is empty or missing (unless `RequireCoverageCsv == true`) |
| `Multispeed` | `1` (`1\|2\|4`) | `1` (`1\|2\|4`) | `MultispeedOptions = ["1×", "2×", "3×", "4×"]` | **Known GUI quirk:** `ForgeViewModel` exposes `"3×"` (`index 2`), while `SidFontBuildCommand` and standard banks only support `1×`, `2×`, `4×` (and `MultispeedIndex = manifest.Multispeed - 1` maps `4×` to index `3`) |

### 4.4 Parallel Worker Architecture & SF2 Probe Quirk

* **Explicit `Task.Run` Worker Pools:** `SidFontBuilderService` does **not** use `Parallel.ForEach`. It spawns `poolSize` dedicated long-lived `Task.Run` workers (`poolSize = DynamicWorkers ? MaxDynamicWorkers : Workers`), each bound to a fixed `workerId` (`chipforge_set_worker_slot(workerId)`) for lock-free subprogress reporting.
  * **Standard Build / Improve:** Runs melodic cells first using a shared mutex-protected dependency queue (`GetItemPriority`), waits for all melodic tasks, then spawns a second `Task.Run` pool for drums.
  * **Auto-Trainer:** Runs a single unified pool handling both melodic and drum jobs from one priority-scored `jobs` list.
  * **Reevaluate:** Sorts work items by Longest-Processing-Time-First (LPT: `sustained` > `long` > `short`, weighted by tier count) and dispatches across a `Task.Run` pool.
* **`DynamicWorkers` Scaling (`ForgeViewModel.cs`):** Evaluates a 12-second sliding telemetry window every UI tick:
  * Scales **up** (`Workers++`, up to `MaxDynamicWorkers`) if `activeBusy >= Workers`, `avgCpu < 70%`, and (when GPU present) `avgGpu < 72%` and instantaneous `GpuPercent < 85%`.
  * Scales **down** (`Workers--`, min `1`) if `avgCpu > 90%`, or (when GPU present) `avgGpu > 92%` or `GpuTempC > 84 °C`.
  * Idle excess workers park on `WaitForDynamicWorkerGate` (`Monitor.Wait` with 250 ms timeout).
* **`ResolveIntraThreads`:** Resolves `NativeSearchOptions.MaxInnerThreads`:
  * `"0"` -> `0` (global Rayon work-stealing enabled inside Rust calls).
  * `"1"` -> `1` (single-threaded inside each Rust call; prevents nested Rayon oversubscription).
  * `"auto"` -> returns `1` when `pendingCount > cpuCount && workers >= max(2, (cpuCount * 3) / 4)`, otherwise `0`.
* **`SF2_CACHE` & Double-Render Quirk (`RenderSf2Probe`):** `sf2_synth.rs` caches parsed `Arc<SoundFont>` instances by canonical path in `SF2_CACHE`, avoiding repeated `.sf2` file parsing. However, C# `SidFontBuilderService.RenderSf2Probe` first invokes `chipforge_render_sf2_probe_vel(..., null, 0)` to query the exact sample length and then calls `chipforge_render_sf2_probe_vel(..., pBuf, len)` a second time to copy samples. Because Rust `render_sf2_probe_internal` synthesizes the entire `rustysynth` waveform on **both** calls (ignoring `out_buf.is_null()` until `write_f32_out`), every SF2 reference probe is rendered twice.

---

## 5. Melodic Optimization in Detail (`ProcessMelodicItem` & `autotune.rs`)

```mermaid
flowchart TD
    A["ProcessMelodicItem (reg, dur, vel)"] --> B["Render 3 SF2 Probes (RenderSf2Probe) + Pre-roll Trim"]
    B --> C{"forceNative?"}
    C -- "No" --> D["Alias Checks: percussive_decay / velocity_invariant / cross_cell_invariant"]
    D -- "Matched" --> Z1["Emit SidFontCellAlias & Exit"]
    D -- "No Match" --> E{"MV-Only Skip? (loss < 0.22 or SameChip2v/3v)"}
    C -- "Yes" --> E
    E -- "Skip" --> Z2["Keep Existing Cell & Exit"]
    E -- "Proceed" --> F["Primary 1V Dry: OptimizeInstrumentEx (24 kHz Search -> 48 kHz Top-6 + 8-Axis Polish)"]
    F --> G["Warm-Start Competition (Dry + Filtered at full iters/Restarts) + Layer-2/3 Backflow"]
    G --> H["Dry Compact/Minimal (MaxWtRows 4/2)"]
    H --> I["RefineInstrumentVariantsEx (48 kHz: 171-pt FilterGrid, Joint SA, RingMod, 2V/3V Detune)"]
    I --> J["Filtered Compact/Minimal (MaxWtRows 4/2)"]
    J --> K["RefineCrossSidVariantsEx (48 kHz: 2V Multi-Anchor + Joint SA, 3V Greedy/3-Band + Joint SA)"]
    K --> L["OptimizeMelodicSameChipEx (48 kHz 4x AA CPU: Shared $D417 2V/3V)"]
    L --> M["Post-Pareto Pruning + Loudness/Visuals + Optional Legato Retrigger"]
```

### 5.1 Cell Dependency Waves (`GetItemPriority`)

In standard mode (`!options.AutoTrainer`), `GetItemPriority` staggers melodic cells (`reg / dur / vel`) so warm-start anchors complete before dependent cells:

* **Priority 0:** `(reg, "long", "mid")` — solved first; serves as register anchor and warm-start seed.
* **Priority 1:** remaining `"mid"`-velocity durations (`"short"`, `"sustained"`) once `(reg, "long", "mid")` has completed.
* **Priority 2:** `"soft"` and `"hard"` velocities once `(reg, dur, "mid")` (or `(reg, "long", "mid")`) has completed.
* **Priority 3:** fallback for `(reg, "short", "mid")` if workers would otherwise sit idle.
* **Blocked (`int.MaxValue`):** held back until prerequisites finish.

### 5.2 Reference Probing, Alias Shortcuts & MV-Only Skip

For each cell, `ProcessMelodicItem` renders 3 SF2 reference pitches for the register (`low`: `[36, 43, 48]`, `mid`: `[55, 60, 67]`, `high`: `[72, 79, 84]`) at `totalSec = gateSec + 0.25f`.

Unless `forceNative` is active (`ForceNative`, `DeviationMin > 0`, or Auto-Trainer `Alias-Break` / `Kaltstart`), three alias shortcuts run before optimization:

1. **`percussive_decay` (`sustained`):** Renders a 1.0 s SF2 probe and evaluates `SidFontDurationSpecs.ComputeSustainRatio` (`lateRms[0.85..1.05s] / earlyPeak[0..0.30s]`). Below `SustainedMinRatio` (`0.25`), aliases `sustained` to `long` (`EvalLoss`, `DeltaLoss = rawEval - longBestLoss`).
2. **`velocity_invariant` (`soft` / `hard`):** `AreVelocityTimbresEquivalent` compares 24-band ERB average (`meanErbDbDiff < 1.0 dB`) and 64-point RMS envelope correlation (`envCorrelation >= 0.96`) against `mid`. If equivalent, emits a velocity alias.
3. **`cross_cell_invariant` (fresh build only, `!improve && ExistingCell == null`):** Evaluates already-solved anchors of the same instrument on the target cell; if `DeltaLoss <= 0.04` and `EvalLoss <= 0.35`, aliases to that anchor.

When `forceNative` is active, these shortcuts are bypassed; however, an existing alias is only replaced at completion if `prunedBestLoss < oldAliasLoss - 1e-4f`.

In **Multi-Voice Only** mode (`OnlyMultiVoiceCandidates`), if an existing cell already has `bestLoss < 0.22` or already contains a `SameChip2v` / `SameChip3v` tier, the cell is skipped immediately.

### 5.3 Per-Cell Native Call Cascade in `ProcessMelodicItem`

A single melodic cell invokes the following native call cascade:

1. **Primary 1V Dry (`OptimizeInstrumentEx`):**
   * Branch A (reuse): In MV-only mode with an existing 1V tier, reuses existing dry/filtered 1V without re-running dry search.
   * Branch B (`neighborSeed`): If a solved neighbor cell matches with cosine similarity `>= 0.992` (and not `Kaltstart`), runs 1 call with `Restarts = 1`, `ParallelRestarts = 0`.
   * Branch C (static seeds): Runs 1–2 calls from `item.SeedCandidates` (`best` / `mapped` GM templates) at full `iters` and `Restarts` (`1..24`).
2. **Warm-Start Competition (`SelectCrossCellSeed`):** Unless `ignoreWarmSeedOverride` (`Kaltstart`) is set, runs up to 2 additional `OptimizeInstrumentEx` calls — dry warm-start and (if warm-start has filter enabled) filtered warm-start — **both at full `iters` and full `Restarts`**.
3. **Layer-2/3 -> 1V Backflow:** On existing cells with multi-voice tiers, feeds up to 1–4 secondary layer genomes back into `OptimizeInstrumentEx` (`Restarts = 1`) to test if a secondary layer makes a stronger standalone 1V base.
4. **Dry Compact / Minimal (`Compact == true`):** Runs `OptimizeInstrumentEx` with `MaxWtRows = 2` (`minimal`, `Restarts = 1`) and `MaxWtRows = 4` (`compact`, `Restarts = 1`).
5. **Filter & Same-Chip Variants (`RefineInstrumentVariantsEx`):** Runs 1V filter grid + joint polish + RingMod + 2V/3V detuned ensemble (or falls back to an LP filter check if disabled).
6. **Filtered Compact / Minimal (`Compact == true` & filtered 1V active):** Up to 2 additional `OptimizeInstrumentEx` calls (`MaxWtRows = 2` and `4`, `Restarts = 1`) with the winning `FilterSpec` locked.
7. **Cross-SID 2V/3V (`RefineCrossSidVariantsEx`):** When `CrossSid == true`, optimizes independent 2-chip and 3-chip multi-filter layers.
8. **Independent Single-SID SameChip (`chipforge_optimize_melodic_same_chip_ex`):** When `CrossSid` or `SameChipMultiVoice` is enabled, optimizes shared-`$D417` `same_chip_2v` and `same_chip_3v` tiers from the Cross-SID result.
9. **Post-Pareto Loudness, Visuals & Optional Legato:** Runs `ParetoPruneTiers`, computes `LoudnessDb`/`SpecDeltaDb`/`SpecCorr2D` visuals, and (when `Legato == true`) calls `chipforge_refine_legato_retrigger`.

**Total `OptimizeInstrumentEx` count per cell:** Up to **6 calls** on fresh anchor cells (`1–2 static + 2 dry compact/minimal + 2 filtered compact/minimal`) and up to **12 calls** on non-anchor or `--improve` cells (adding up to 2 full-budget warm-start competitions + up to 4 Layer-2/3 backflow calls).

### 5.4 1V Dry Search (`optimize_instrument_sa_top_k` in `autotune.rs`)

When `enable_48k_polish == 1 && sr >= 44100`, `optimize_instrument_sa_top_k` executes at **`24000 Hz`** with `search_aa_decimation = false`:

1. **Seed Evaluation:** Scores initial `seed_genome` on CPU.
2. **Stage `CoarseSweep` + Wildcards + Analytical Seeds:**
   * `generate_coarse_sweep_candidates_ex` spans waveforms (`0x11`, `0x21`, `0x41`, `0x51`, `0x61`, `0x81`), PW/PW-LFO archetypes, ADSR archetypes, `0xF1`/`0xF2` glides, and (with `enable_wave_alternation`) `+12`/`+7` shimmers and `0x15` ring-mod seeds.
   * `generate_analytical_seeds` derives `A`/`S` nibbles, pulse-width comb, and waveform class directly from `AudioFeatures`.
   * Combined unique pool: **~95–175 unique genomes = 285–525 note jobs**, dispatched in **1 CUDA micro-batch launch**.
3. **Lockstep CUDA SA & 3-Stage Successive-Halving Funnel (`run_sa_restarts_lockstep_cuda`):**
   * Active whenever `n_r >= 2` and CUDA is available. Dynamic batching (`cuda_sa_batch_params`) targets `CHIPFORGE_CUDA_SA_TARGET` (default **`1024` notes/launch**), scaling `cands_per_restart = base_pop * mult` (`mult in 1..=6` for `pop > 1`, `1..=8` for `pop <= 1`, `base_pop = pop.max(8)`) and advancing `step_advance` steps per GPU roundtrip. Mutations include 1-hop and 2-hop structural wavetable/pulse/ADSR edits (`sub_op 11` loop arp, `12` mid-note `0xF5`/`0xF6`, `13` `0xF1`/`0xF2` scoop/glide, `14` gate-off/retrigger).
   * **3-Stage Funnel (`n_r >= 6`):**
     * **Funnel S1** (`0 .. steps/4`): all `n_r` restarts active; prunes to `keep1 = ceil(n_r / 2)`.
     * **Funnel S2** (`steps/4 .. 3*steps/5`): `keep1` restarts active; prunes to `keep2 = max(2, ceil(n_r / 4))`.
     * **Funnel S3** (`3*steps/5 .. steps`): `keep2` restarts finish to completion.
   * Includes **convergence pruning** after `steps/5` (pruning restarts lagging far behind the top 2) and **plateau early-exit** (`plateau_patience` / `sig_patience`).
   * **Concrete full-budget SA workloads (no early exit, 3 pitches/genome):**
     * `Thorough` (`iters=1200`, `pop=16`, `n_r=4`, no funnel): ~**45 GPU roundtrips / ~43.2k notes**.
     * `Thorough` (`iters=1200`, `pop=16`, `n_r=12`, 3-stage funnel): ~**42 GPU roundtrips / ~45.5k notes**.
     * `Exhaustive` (`iters=4000`, `pop=16`, `n_r=12`, 3-stage funnel): ~**141 GPU roundtrips / ~147k notes**.
   * Single-restart fallback (`run_sa_restart`) targets **512 notes/launch** on GPU.
4. **Stage `LocalPolish`:** Evaluates **96 neighbor genomes = 288 notes/launch** over **3 to 50** (Thorough) / up to **167** (Exhaustive) roundtrips.
5. **Stage `CoordPolish` (`coordinate_descent_polish`):** Up to 2 deterministic passes:
   * ADSR and onset-alignment steps run on **CPU** (small per-axis probes).
   * Pulse (`pt_init`, `pt_att_*`, `pt_lfo_*`) and Vibrato sweeps coalesce into tiny GPU batches (~**100–190 genomes** across **10–18 small GPU launches**).
6. **Adaptive Rescue Restarts (`loss > 0.40 && restarts >= 2`):**
   * Launches **3 extra SA restarts** followed by a **2nd `coordinate_descent_polish`** if rescue improved the loss.
   * **Observed cache-mix quirk (`autotune.rs:3430`):** The 2nd `coordinate_descent_polish` call passes `aa_decimation` (`true` when `enable_aa_decimation != 0`) instead of `search_aa_decimation` (`false`), while sharing `&mut eval_cache` populated by non-AA evaluations.
7. **Coarse-to-Fine Stage-2 (`use_fine_rescore`):** Rescores top-**8** distinct genomes × 3 pitches = **24 serial CPU 4×-AA renders**, adding `eval_fine_am_ring_penalty` (1.45 ms fine AM ringing + 16×24 2D-ERB `SpecDelta` & `Corr2D`).
8. **48 kHz Top-6 Rescore & `focused_48k_coord_polish` (`lib.rs:1465-1505`):**
   * Evaluates `seed_genome` + top-6 candidates (7 genomes × 3 = **21 CPU Rayon 48 kHz 4×-AA renders**).
   * `focused_48k_coord_polish` sweeps **8 sequential coordinate axes** (up to **85 genomes / 255 notes** at `48 kHz` 4× AA).

### 5.5 Filtered 1V, RingMod & Same-Chip Ensemble (`refine_instrument_variants_ex`)

Runs at full **`48000 Hz`** (`aa_decim = false`) in `Thorough`/`Exhaustive`:

* **Phase 4a (1V Preferred Filter):**
  * **171-point Filter Grid** (`LP`/`BP`/`HP`/combos × cutoff × resonance × filter envelopes) across **6–7 base genomes** = **3,078–3,591 note jobs**. Dry pre-filter buffers are rendered once and reused via **1 CUDA `apply_filter_grid_batch_ex` launch** per batch.
  * `polish_filtered_pair`: **2–3 filter batches + genome batches** refining cutoff, resonance, envelope, and WT/PW.
  * `compass_guided_polish_1v`: up to **2 rounds** steered by 2D difference spectrogram (`DiffSpecCompass` / `BlueIsland`).
  * **Joint `(G + F)` SA:** `64 + 40 = 104` steps on **serial CPU** (mutating genome and filter jointly).
* **Phase 4b Track A (2-Voice RingMod / Hard-Sync):**
  * `rm_screen`: **2,880–5,760 genomes** evaluated **twice** (once dry, once filtered) = up to **34,560 notes** on GPU.
  * Top-**6** RM winners × **171-point filter grid** (**3,078 notes**, dry-cached on GPU).
  * `rm_refined_cands`: **~588–1,212** `(genome, filter)` pairs refined on GPU, followed by filtered polish and compass polish.
* **Phase 4b Track B (2V/3V Detuned Ensemble):**
  * `voices_mode = 2` and `3` detuned unison/chorus variants — **100% CPU**.

### 5.6 Cross-SID 2V & 3V Layering (`refine_cross_sid_variants_ex`)

Runs at full **`48000 Hz`** (`aa_decim = false`) in `Thorough`/`Exhaustive`:

* **Candidate Library Construction (`lib_2v` / `lib_3v`):**
  * Role **A1** (Harmonic/Body support): `27` groups × `10` filters × `5` vols
  * Role **A2** (Sub/Octave body): `6` groups × `8` filters × `5` vols
  * Role **B** (Attack/Transient chiff): `48` groups × `11` filters × `5` vols
  * Role **C** (Air/Detune/Shimmer): `24` groups × `7` filters × `4` vols
  * Base static library: **105 groups / 1,014 render tasks / 4,902 mixes**.
  * Dynamic **Blue-Island residual seeds**: up to **27 groups / 453 tasks / 2,244 mixes**.
  * Combined `lib_2v` / `lib_3v`: up to **132 groups / 1,467 tasks / 7,146 mixes** (**21,438 mix + feature evaluations per full sweep** at 3 pitches).
* **Stage A (Primary + Multi-Anchor 2V):**
  * Screens primary anchor plus **3–7 extra anchors** when `restarts >= 2`: **4–8 full sweeps** = **65k–124k GPU mix+feature evaluations** (`resid_fp_mix_layers_batch` + `resid_fp_extract_features_batch`), plus **18–40 serial `polish_cross_sid_layer_capped` calls**.
  * **Anatomy of `polish_cross_sid_layer_capped`:** Performs **5–6 tiny direct-mutex GPU launches** (bypassing micro-batching because batch sizes are below threshold or fixed-layer bound), interleaved with **CPU** `polish_vol` (×3), detune sweep, and Release/PW/delay sweeps (`< 16` jobs falling back to CPU).
* **Stage B (2V Alternating Polish + Analytical 2-Band + Joint 2V SA):**
  * Alternating L1/L2 coordinate polish.
  * `build_analytical_2band_seed`: splits reference spectrum into 2 frequency bands (**54 serial CPU FFTs**).
  * `joint_multi_chip_sa_lockstep_cuda::<2>`: **2 seeds**, **240 steps / 40 lockstep iterations**, ~**60 notes/launch** on GPU, with **CPU re-rendering** of accepted layers to update cached fixed-layer buffers.
  * Final `polish_joint_layers_vol_cutoff_res::<2>`.
* **Stage C (3V Greedy + Analytical 3-Band + Joint 3V SA):**
  * **1–2 `build_greedy_3v_seed` calls** (each runs a full `lib_3v` sweep + 3 layer polishes).
  * `build_analytical_3band_seed`: **162 serial CPU FFTs**.
  * `joint_multi_chip_sa_lockstep_cuda::<3>`: **3–4 seeds**, **360 steps / 60 lockstep iterations**, followed by `polish_joint_layers_vol_cutoff_res::<3>`.

### 5.7 Same-Chip Melodic Multi-Voice & Legato

* **`optimize_melodic_same_chip_ex`:** Runs on **serial CPU** at **`48000 Hz` 4× AA**. Pre-renders and caches dry per-voice buffers, tests shared `$D417` filter routing combinations, and runs **36 SA steps** each for `same_chip_2v` and `same_chip_3v`.
* **`refine_legato_retrigger`:** Runs on **serial CPU** at **`48000 Hz` 4× AA** on **1 pitch**, rendering stateful 3-note legato sequences up to **4.2 s** long to compare No-HR (`0x81`/`0x82` when `D <= R <= A`) against HR (`0x02`).

### 5.8 Melodic Multi-Fidelity, Caching & Dispatch Summary

| Phase | Sample Rate (Thorough+) | 4× AA | Dry/Layer Cache | Compute Backend |
| --- | --- | --- | --- | --- |
| 1V CoarseSweep + Funnel SA + LocalPolish | `24000 Hz` | Off | `eval_cache` (loss) | CUDA Micro-Batcher (CPU fallback) |
| 1V `coordinate_descent_polish` | `24000 Hz` | Off *(On in Rescue L3430)* | `eval_cache` | Mixed: ADSR/Onset CPU, PW/Vib tiny CUDA |
| 1V Stage-2 `use_fine_rescore` (Top-8) | `24000 Hz` | On | None | Serial CPU |
| 1V Top-6 Rescore + `focused_48k_coord_polish` | `48000 Hz` | On | None | CPU Rayon (Top-6) + CPU (8-axis polish) |
| FilterGrid 1V (171 pts × 6–7) & RM FilterGrid | `48000 Hz` | Off | Dry PCM cached | CUDA (`apply_filter_grid_batch_ex`) |
| 1V Joint `(G+F)` SA (104 steps) & 2V/3V Detune | `48000 Hz` | Off | None | Serial CPU |
| Cross-SID 2V/3V Library Sweeps | `48000 Hz` | Off | Fixed layers cached | CUDA (`mix_layers` + `extract_features`) |
| Cross-SID `polish_cross_sid_layer_capped` | `48000 Hz` | Off | Fixed layers cached | Mixed: tiny direct-mutex CUDA + CPU |
| Cross-SID Joint SA (`K=2, 3`) | `48000 Hz` | Off | Accepted layers CPU-rerendered | Lockstep CUDA (~60 notes/launch) + CPU |
| `optimize_melodic_same_chip_ex` | `48000 Hz` | On | Per-voice dry PCM cached | Serial CPU |
| `refine_legato_retrigger` | `48000 Hz` | On | None | Serial CPU |

---

## 6. Drum Optimization in Detail (`ProcessDrumItem` & `drums.rs`)

```mermaid
flowchart TD
    A["ProcessDrumItem (MIDI 35..81, 0.14 s gate / 0.32 s probe)"] --> B["Outer Pass Loop: 1..3 passes (pass 0: cold seed; pass >= 1: existing 2V/3V secondary layer seeds)"]
    B --> C["Dry 1V: chipforge_optimize_drum_ex (enable_filter=0, CPU)"]
    B --> D{"CrossSid enabled?"}
    D -- "No" --> E["Filtered 1V: chipforge_optimize_drum_ex (enable_filter=1; Stage 4 FilterGrid on CUDA)"]
    D -- "Yes" --> F["Cross-SID 2V: chipforge_optimize_drum_2sid_ex (1V + FilterGrid CUDA -> L2 Sweep & Joint SA CPU)"]
    F --> G["Same-Chip 2V: chipforge_optimize_drum_same_chip_2v_ex (Shared $D417, 100% CPU)"]
    G --> H{"After Outer Passes"}
    H --> I["Cross-SID 3V: chipforge_optimize_drum_3sid_ex (L3 Pool + Path A/B SA, 100% CPU)"]
    C --> J["Merge Existing Tiers (Best-of Preservation) + ParetoPruneTiers + Visuals"]
    E --> J
    I --> J
```

### 6.1 Outer Loop & Call Cascade (`ProcessDrumItem`)

Each percussion note (`35..81`) renders a `0.14 s` gate / `0.32 s` SF2 probe and executes:

* `outerDrumPasses = Math.Clamp((drumPasses + 3) / 4, 1, 3)` (avoids `12×` redundant deterministic screening while scaling SA depth).
* `drumIters = Math.Clamp(iters + Math.Max(0, drumPasses - 1) * 16, 60, 400)`.
* **Seeding across passes:** Pass `0` always starts cold with `CreateDrumSeedGenome()`. For `pass >= 1`, if `ExistingCell` has existing 2V/3V tiers (`drumMvSecondarySeeds`), `ProcessDrumItem` injects those secondary layer genomes as `seedP` to discover alternative single-voice bases.
* **Per-pass FFI calls:**
  1. `chipforge_optimize_drum_ex(..., enable_filter = 0)` -> `dry_1v`.
  2. When `CrossSid == true`: `chipforge_optimize_drum_2sid_ex` (produces filtered `1v` + `cross_sid_2v`) followed by `chipforge_optimize_drum_same_chip_2v_ex` (`same_chip_2v`).
  3. When `CrossSid == false`: `chipforge_optimize_drum_ex(..., enable_filter = 1)` -> `filtered_1v`.
* **Post-loop:** When `CrossSid == true` and a 2-SID result exists, runs `chipforge_optimize_drum_3sid_ex` (`cross_sid_3v`).
* **Total calls:** Up to **8–10 native FFI calls** per drum note (`3 passes × 3 calls + 1× 3-SID = 10` calls when `outerDrumPasses = 3` and `CrossSid = true`). Existing `item.ExistingCell.Tiers` are merged back into `drumCandidates` prior to `ParetoPruneTiers` for strict best-of preservation.

### 6.2 Dual-Gate Evaluation (`gate_long` + `gate_short`)

Drums are scored against two gate lengths weighted by `DRUM_GATE_LONG_W = 0.88` and `DRUM_GATE_SHORT_W = 0.12` so patches behave predictably under both normal and clipped tracker trigger gates:

* **1V shortcut (`drum_dual_gate_identical`):** In 1V drum optimization, if the genome's ADSR/wavetable makes the short and long gate outputs identical (e.g., sustain `S == 0` or mid-WT gate-off before short gate), only **1 render** is evaluated.
* **2V / Same-Chip / 3V:** Multi-layer drum evaluators (`eval_2sid_layer2_loss`, Same-Chip 2V, Cross-SID 3V) evaluate **both gates unconditionally (2× renders and 2× `compute_drum_audio_features`)** without the `drum_dual_gate_identical` shortcut.

### 6.3 1V Drum Stages 1–6 (`optimize_drum_patch_internal`)

| Stage | Workload & Candidate Count | Backend |
| --- | --- | --- |
| **Stage 1 (`CoarseSweep`)** | `3,552–3,642` static prototype genomes (Kick/Tom `0xF2` drops, Snare/Clap/Rimshot, Cymbal/Hi-Hat `0x81` shimmer & `0xE2/0xDA/0xDF` bright loops, Cowbell/Woodblock, `0xF5`/`0xF6` two-stage decay, mid-WT gate-off, **2,808 RingMod/Sync** partials, rising `0xF1` sweeps, looped ratchet/scrape patterns) + `2–36` analytical seeds (2 ms RMS knee + spectral peaks) | **100% CPU** |
| **Stage 2 (`LocalPolish` 2a–2g)** | Deterministic coordinate refinement on Top-2 Stage-1 winners (ADSR, pitch/drop, WT, noise/tonal balance, pulse, vibrato/ringmod) | **100% CPU** (`2e`/`2f` serial) |
| **Stage 3 (`Dry SA`)** | Boltzmann simulated annealing on dry patch | **Serial CPU** |
| **Stage 4 (`FilterGrid`)** | `20–28` top base genomes (Clean / RingMod / Analytical) × `196–209` `FilterSpec`s = **`3,920–5,852` pairs** -> **ONLY CUDA call in `drums.rs`** (`apply_filter_grid_batch_ex`, batch size `196–209` per base -> D2H raw PCM + CPU `compute_drum_audio_features`). Followed by `polish_drum_filtered_pair` (**without dry PCM caching**). | **CUDA** (filter render only) + **CPU** (features & polish) |
| **Stage 5 (`Adaptive Polish & Joint SA`)** | **R1:** `96` structural evals; **R2:** `4` octaves × filter grid; **R3:** `852` swell/reverse candidates on CPU + top-2 filter grid; **R4:** `4–8` restarts × `80–260` steps = up to **`2,088` serial CPU SA steps** | **CPU** (except R2/R3 filter grids) |
| **Stage 6 (`Compass Polish`)** | Up to **3 rounds** of `compass_guided_polish_drum` (`DiffSpecCompass`: 16 FFTs + BFS `BlueIsland` deficit steering) | **100% CPU** |

### 6.4 Multi-Layer Drum Pipelines (All 100% CPU)

* **Cross-SID 2V (`optimize_drum_cross_sid_2v`):**
  * Runs 1V optimization (Stage 1–6) and caches L1 PCM buffers (both gates).
  * Screens Layer-2 Groups **A–D**: **`~4,000–8,100` mixes** (`8,000–16,200` CPU drum feature extractions due to unconditional dual-gate).
  * Top-2 Layer-2 coordinate polish + **AP2.5 split-start** (`512` mixes testing staggered attack/body combinations).
  * `2×` `refine_2v_pair`: 2 alternating L1/L2 polish rounds + serial Joint 2V SA.
* **Same-Chip 2V (`optimize_drum_same_chip_2v`):**
  * Tests both `$D417` filter routing directions (V1 filtered / V2 dry and vice versa) plus both-filtered using cached dry voice buffers, followed by a **32-step serial CPU SA** (`~360–388` evals).
* **Cross-SID 3V (`optimize_drum_cross_sid_3v`):**
  * Builds `g3_pool` (up to **`540` mixes**), runs **`88` serial L3 polish evals**, then **Path A (`140` fixed serial SA steps)** + **Path B (`100` fixed serial SA steps)** (`~1,300–1,740` evals).

### 6.5 Drum Evaluation Budget Summary (Per FFI Call)

| Drum Pipeline | Scored Waveforms / Evals | CUDA Coverage |
| --- | --- | --- |
| **1V (`optimize_drum_patch_ex`)** | `~14,500–24,000` scored waveforms | Stage 4 FilterGrid filter render only (`~3,920–5,852` PCM renders; D2H PCM + CPU features) |
| **Cross-SID 2V (`optimize_drum_cross_sid_2v`)** | `~25,000–44,000` total (incl. 1V + 2V dual-gate) | Only inherited from its internal 1V Stage 4 |
| **Same-Chip 2V (`optimize_drum_same_chip_2v`)** | `~360–388` | None (100% CPU) |
| **Cross-SID 3V (`optimize_drum_cross_sid_3v`)** | `~1,300–1,740` | None (100% CPU) |

---

## 7. reSID-fp Synthesis Model (6581 vs. 8580) & Dry/Filter Separability (`resid_fp.rs`, `sid_model.rs`)

`resid_fp.rs` is a 1:1 Rust port of GoatTracker 2 HQ / reSID-fp (Dag Lem & Antti S. Lankila), mirrored identically in `cuda/resid_fp_batch.cu`.

### 7.1 Oscillator & Envelope Generator

* **Oscillator (`WaveformGeneratorFp`):** Cycle-exact 24-bit phase accumulator, 23-bit LFSR noise generator (taps `22, 20, 16, 13, 11, 7, 4, 2`), hard sync, ring modulation (XORing phase MSB `0x800` on triangle when carrier/modulator MSB is set), test-bit latch, and Dag Lem's measured hardware combined-waveform LUTs (`assets/resid_wavetables.bin` overriding `ST`, `PT`, `PS`, `PST` in `wftable[11][4096]`, matching VICE 3.9 / libsidplayfp 3.x).
* **Envelope (`EnvelopeGeneratorFp`):** 15-bit rate counter with exact `0x7FFF` wrap/delay bug, 6-stage exponential decay/release prescaler (`255 / 93 / 54 / 26 / 14 / 6 / 0`), `hold_zero` lock, and kinked 8-bit `env_dac[256]`. Supports fast bulk `clock_n` stepping when no register write occurs vs. per-cycle stepping.

### 7.2 MOS 6581 vs. MOS 8580 Hardware Model

| Characteristic | MOS 6581 (Type 3 Nonlinear) | MOS 8580 (Type 4 Linear) |
| --- | --- | --- |
| **Voice / Env DAC Nonlinearity** | Kinked R-2R DAC: `nonlinearity = 0.96131606` (12-bit wave, 8-bit env, 11-bit `fc`) | Ideal linear DAC: `nonlinearity = 1.0` |
| **Waveform Zero / Voice DC** | `wave_zero = -896.0`, `voice_dc = 0x800 * 0xFF = 522,240.0` | `wave_zero = -2048.0`, `voice_dc = 0.0` |
| **Filter Cutoff Law (`492,624.2 Hz`)** | Nonlinear FET resistance (`type3_w0` via `fastexp` per filter cycle, `SIDCAPS = 470 pF`, `type3_baseresistance = 1.147 MΩ`, `type3_minimumfetresistance = 16.125 kΩ`) | Strictly linear LTI SVF per frame: `freq = 5.5 * fc + 20.0 Hz`, `w0 = 2π * freq / 492624.2` |
| **Resonance (`inv_q`)** | `1.0 / (0.5 + res / 20.0)` | `1.0 / (0.707 + res / 15.0)` |
| **Feedback / Nonlinearity** | `attenuation = 0.50`, input gain `0.85`, `intermixing_leaks = 1e-4` into active mode integrators, `waveshaper1` soft-clipping above `3.3e6` | Pure linear state-variable integrator loop; zero distortion and zero intermixing leaks |
| **External Output Filter (`ExternalFilterFp`)** | 1st-order `15,915.6 Hz` LP (`w0lp`) + `~15.9 Hz` HP (`w0hp = 100 / 492624.2`), DC pre-charged via `settle_dc` / `reset_with_dc` | Same `ExternalFilterFp` topology (DC = `0.0`) |

### 7.3 Dry/Filter Separability & Caching Rules

* **MOS 8580 (linear):** Because `voice_dc = 0.0` and Type 4 has no amplitude-dependent FET distortion or saturation, single-voice dry pre-filter waveforms can be rendered once, cached, summed linearly for multi-voice combinations, and passed through any `FilterSpec` independently.
* **MOS 6581 (nonlinear):** Single-voice dry buffers subtract `voice_dc` for storage; filter replay must re-add `voice_dc = 522,240.0` per active voice so the Type 3 FET bias point and `waveshaper1` threshold match hardware. When multiple voices share a single 6581 `$D417` filter (`SameChip2v/3v`), their pre-filter sum drives the nonlinear FETs jointly and cannot be superimposed post-filter.
* **Unfiltered bypass detail (`sid_model.rs:apply_resid_fp_filter`):** Even when `filt_enabled == 0` (voice bypassed around the SVF), `apply_resid_fp_filter` still clocks the `FilterFp` + `ExternalFilterFp` loop at `492.6 kHz` (to preserve exact external LP/HP response and 6581 `waveshaper1` behavior).

---

## 8. Acoustic Feature Extraction & Loss Functions (`loss.rs`, `drums.rs`)

### 8.1 Melodic `FeatureMasks` (`loss.rs`)

Cached globally in `FEAT_MASK_CACHE` (capped at 2,048 entries) keyed by `(sr, win_len, midi_pitch)`:

* **24 ERB bands (`30..10800 Hz`):** `ERB_BAND_EDGES[25]` with ear-sensitivity `error_weights`, `peak_weights`, `hf_mask` (`>= 4800 Hz`), `presence_mask` (`1500..4500 Hz`), and spectral-brightness `tilt_vec`.
* **9 Short Onset bands (`80..9500 Hz`):** `SHORT_BAND_EDGES[10]` with pitch-adaptive `s_win` (`next_5_smooth_even(2.5 * sr / f0)`).
* **Harmonic ranges (`H1..H16`):** Bin spans around `h * f0` with `1 / sqrt(h)` normalized `harm_weights`.
* **Masks:** `sub_mask` (`25 Hz .. 0.65 * f0` when `f0 >= 140 Hz`), `interharm_mask` (non-harmonic bins `max(220, 0.72*f0) .. min(0.45*sr, 9922.5 Hz)`), `valid_f_mask`, and flatness range `flat_b0..flat_b1` (`50..10500 Hz`).
* **FFT plans:** Cached `RealToComplex<f32>` plans (`fft_main`, `fft_short`, `fft_tick_flux`) plus thread-local `TLS_REAL_FFT_CACHE` for variable-length AM/vibrato/ACF FFTs.

### 8.2 Melodic `AudioFeatures` Extraction Breakdown (`loss.rs`)

| Section | Extracted Fields | Complexity / Algorithm | Used in `compute_patch_loss`? |
| --- | --- | --- | --- |
| **0. Main STFT** | `rms`, `rms_db`, `raw_rms`, `raw_peak`, `env_peak`, `gate_frames`, `rise_frame` | `n_frames` Hann-windowed `realfft` (`hop ≈ 20 ms`, `win_len = 2*hop`) | Yes |
| **1. Harmonics & ERB** | `att_harm`, `early_harm`, `sust_harm_{early,late,flicker}`, `rel_harm`; `att/sust/rel_erb`, `att_erb_seq`; `erb_grid_16x24` | Bin aggregation across STFT frames + 16×24 resampled 2D ERB grid | All except `erb_grid_16x24` (Stage-2 `eval_fine_am_ring_penalty` only) |
| **2a. Fine Onset RMS** | `onset_rms_fine`, `onset_rise_ms`, `fine_am_ring` | Pitch-adaptive `e_win`/`e_hop` RMS + 1.45 ms envelope FFT (`12..42 Hz`) | `onset_rms_fine`/`onset_rise_ms`: Yes; `fine_am_ring`: Stage-2 only |
| **2b. Short MR-STFT** | `onset_spec_fine` (`n_sframes × 9`), `onset_flux_seq`, `onset_post_flux_{rms,peak}` | `n_rsframes` short Hann FFTs (`s_hop ≈ 2.9 ms`) | Yes |
| **3a. Roughness & Fast AM** | `spec_roughness`, `amp_roughness`, `am_mod_fast` | Frame-to-frame ERB/RMS diffs + linearly detrended `8..25 Hz` envelope FFT | Yes |
| **3b. Vibrato & Pitch Stability** | `sust_vib_cents`, `max_win_vib_cents`, `late_vib_cents`, `fast_vib_cents`, `vib_rate_hz`, `p95_pitch_dev_cents` | Per-frame 2–3 tick zero-padded FFT (`v_fft_len >= 2048`) + parabolic peak + `1.8..9` / `9..24 Hz` modulation FFTs | Yes |
| **4. Impurity & Flatness/Crest** | `sub_rumble`, `interharm_ratio`, `{early,sust}_flatness`, `{early,sust}_crest` | Masked power ratios & log-geometric/arithmetic mean (`50..10500 Hz`) | Yes |
| **4c. 1-Tick Spectral Alternation** | `tick_spec_flux` | Non-overlapping 20 ms Hann FFT (`50..6000 Hz`) consecutive-frame L1/L2 flux | Yes |
| **5. Time-Domain ACF** | `early_acf`, `sust_acf` | Normalized zero-mean autocorrelation at lag `T0 = sr / f0` | Yes |
| **6. Centroids & Envelope Summaries** | `att/early/sust_centroid`, `centroid_drop`, `sust_{early,late}_rms`, `rel[_late]_rms`, `early_decay_curve[15]` | Log-frequency spectral centroids + segmented RMS summaries | `att/sust_centroid`, `centroid_drop`, RMS summaries, `early_decay_curve`: Yes (`early_centroid` unused in loss) |
| **6b. Interior Smoothness / Anti-Click** | `max_interior_{spike,step,spec_jump,hf_erb_burst,full_erb_burst,up_erb_jump,hf_burst,sample_click,dc_thump,erb_notch}`, `mean_interior_step` | 20 ms frame diffs + 10 ms 2nd-difference sample click & DC thump scan | Yes |
| **7a. Chroma, Fine Spec & Comb Pitch** | `chroma_vec[12]`, `sust_fine_spec[48]`, `tonal_pitch_st`, `tonal_strength` | 12-bin chroma, 48-bin log spectrum, quarter-semitone (`-20..104`) H1–H4 comb scan | `chroma_vec`, `sust_fine_spec`: Yes; `tonal_pitch_st`/`tonal_strength`: ref-gating only |
| **7b. Early Pitch Deviation** | `early_pitch_dev_st` | Per-frame half-semitone (`-24..48`) H1–H4 comb scan across early frames (2nd-largest deviation) | Yes (gated by `ref.tonal_strength >= 0.35`) |

### 8.3 Melodic Loss Function (`compute_patch_loss`)

Per-sample loss is weighted across the 3 probe pitches by `dur_weight = sqrt(clamp(gate_frames / 25.0, 0.4, 3.0))`:

| Group | Term(s) | Exact Weight(s) in `sample_loss` |
| --- | --- | --- |
| **Headroom & Gain** | `headroom_loss` (`3.0*env_starv² + (4.5/dur_w)*att_lag_ex² + 0.5*peak_def² + 1.2*sust_scale*rms_def²`) | `1.00` |
| **Envelope & Release** | `env_loss`, `env_db_loss`, `early_decay_loss`, `onset_env_loss`, `onset_punch_loss`, `decay_drop_loss`, `rel_env_loss`, `hang_loss`, `att_timing_loss` | `0.16`, `0.24`, `0.18`, `0.16`, `0.18`, `0.07`, `0.22`, `1.00`, `0.14` |
| **Onset MR-STFT & Click** | `onset_mr_loss`, `att_seq_loss`, `onset_click_loss` | `0.11`, `0.06`, `0.10` |
| **Pitch & Chroma** | `pitch_loss` (WT sustain offset), `early_pitch_loss`, `wt_held_pitch_loss`, `chroma_loss` | `0.08`, `1.00`, `1.00`, `1.00` |
| **Harmonics H1..H16 & Fine Spec** | `early_h_loss`, `sust_h_loss`, `sust_h_invented_max²`, `sust_fine_excess_max²`, `low_h14_loss`, `rel_h_loss` | `0.05`, `0.15`, `0.45`, `0.75`, `0.12`, `0.03` |
| **24-Band ERB Spectrum** | `sust_erb_loss`, `rel_erb_loss`, `att_erb_loss`, `erb_max_dev_loss`, `sust_invented_max²`, `presence_erb_loss`, `hf_harsh_loss`, `hf_missing_loss` | `0.22`, `0.05`, `0.05`, `0.06`, `0.65`, `0.22`, `0.40`, `0.16` |
| **Modulation, Impurity & Texture** | `roughness_loss`, `am_fast_loss`, `tick_flux_loss`, `impurity_loss`, `inter_match`, `flatness_crest_loss`, `vib_loss` | `1.00`, `1.00`, `1.00`, `0.04`, `0.22`, `1.00`, `0.14` |
| **Centroids & Smoothness Guard** | `sust_c_loss`, `att_c_loss`, `c_drop_loss`, `smoothness_guard_loss` (11 interior spike/step/click/notch guards) | `0.03`, `0.02`, `0.04`, `1.00` |

**Stage-2 Rescore Penalty (`eval_fine_am_ring_penalty`, added only to Top-8 rescore):**
`fine_am_ring` deficit/excess (`1.4*def + 8.0*def² + 0.8*ex + 4.0*ex²` when `ref.fine_am_ring > 0.06`) + `0.35 * (1 - corr_2d)` + `0.60 * spec_delta²` + `0.80 * sust_band_ex_max²`.

### 8.4 Drum Features (`DrumAudioFeatures`) & Loss (`compute_drum_patch_loss`)

`compute_drum_audio_features` computes 3 time-windowed 24-band ERB spectra (`trans` `0..42 ms`, `body` `35..165 ms`, `tail` `155..380 ms`), 48-bin log spectrum (`fine_spec_db` via 4096-pt FFTs over `0..350 ms`), 3-band ratios (`<250`, `250..2000`, `>2000 Hz`), 20-frame RMS curve (`0..400 ms`) + optional 6-frame `far_tail_curve` (`0.4..1.6 s`), 10 ms chatter metrics (`am_chatter`, `hf_band_chatter`), and 8-point `centroid_curve` / `f0_curve` trajectories. Silent candidates (`peak < 1e-4`) return `10.0`.

| Term | Weight | Description |
| --- | --- | --- |
| `d_trans` / `d_body` / `d_tail` / `d_fine` | `1.25` / `1.35` / `0.55` / `0.55` | Mean L1 dB error (`/16 dB`) across 24-band ERB & 48-bin fine spectrum |
| `d_env_punch` / `d_env_tail` / `d_env_far` / `d_dec` | `2.60` / `1.00` / `2.20` / `0.45` | `0..100 ms` punch, `100..400 ms` tail, `0.4..1.6 s` far tail, decay ratio |
| `d_cent_t` / `d_cent_b` / `d_flat_t` / `d_flat_b` | `0.70` / `1.40` / `1.60` / `1.40` | Log2 centroid & spectral flatness errors (transient & body) |
| `d_crest_t` / `d_crest_b` / `d_bands` | `1.10` / `1.00` / `1.80` | Mid-high crest factor & 3-band energy balance |
| `d_am_chatter` / `d_am_missing` / `d_hf_chatter` | `2.50` / `1.80` / `2.50` | 10 ms amplitude/HF chatter excess & missing modulation |
| `d_cent_traj` / `d_cent_slope` | `0.65` / `0.85` | 8-point log2 centroid trajectory & step-slope error |
| `d_f0_traj` / `d_f0_slope` (× `tonal_f0_w`) | `0.90` / `1.25` | 8-point pitch trajectory & slope (scaled by `tonal_f0_w` when `ref_flat_b < 0.22`) |
| `max_invented_band` / `max_missing_band` / `max_band_dev²` | `1.80` / `1.40` / `0.45` | Worst-band hallucination, missing peak, and peak squared deviation |
| `d_corr_erb` / `d_corr_fine` | `1.35` / `0.75` | `1 - max(0, PearsonR)` on ERB & 48-bin fine spectrum |
| `tonal_noise_pen` | `+1.60` / `+1.00` | Penalty on noisy references (`ref_flat_b >= 0.20`) if WT lacks noise (`0x80`) or does not end on noise |

### 8.5 CPU vs. GPU Feature Parity (`GpuAudioFeatures`)

`GpuAudioFeatures` is **12,964 bytes** (`#[repr(C)]`, zero-copy D2H struct). Three CPU-only `AudioFeatures` fields are **zero-filled** in `GpuAudioFeatures::to_audio_features()`:

1. `erb_grid_16x24` (`[0.0; 384]`) — only consumed by Stage-2 CPU `eval_fine_am_ring_penalty`.
2. `fine_am_ring` (`0.0`) — only consumed by Stage-2 CPU `eval_fine_am_ring_penalty`.
3. `sust_fine_spec` (`[0.0; 48]`) — **used in `compute_patch_loss` (`0.75 * sust_fine_excess_max²`)**, meaning GPU-evaluated candidates receive `0.0` for `sust_fine_excess_max` while CPU-evaluated candidates (e.g., 48 kHz Top-6 rescore / polish) incur the full 48-bin fine excess penalty.

---

## 9. CUDA Backend, Kernel Architecture & Host Orchestration (`cuda_backend.rs`, `cuda/*.cu`)

### 9.1 Build Configuration & Driver Initialization

* **Compilation (`cuda/build_cuda.ps1`):** `nvcc -arch=sm_89 -O3 --ftz=false --prec-div=true --prec-sqrt=true` produces `cuda/build/resid_fp_batch.ptx` (runtime-loaded by Rust), `resid_fp_batch.cubin` (resource verification), and standalone `resid_fp_cuda_bench.exe`. Strict IEEE-754 flags preserve CPU/GPU numeric parity.
* **Driver API Loading:** `CudaResidEngine::try_init` dynamically loads `nvcuda.dll` (zero link-time CUDA SDK dependency), selects the highest-SM GPU with **SM >= 7.0**, creates a single primary `CUcontext`, and dispatches all work on **default stream 0**.

### 9.2 CUDA Kernel Inventory & SM 8.9 Resource Usage (`cuobjdump --dump-resource-usage`)

| Kernel (`resid_fp_batch.cu` / `resid_fp_loss.cu`) | `REG` | `STACK` | `SHARED` (B) | `CONST[0]` / `[2]` (B) | Launch Geometry | Used by Rust? |
| --- | --- | --- | --- | --- | --- | --- |
| `resid_fp_render_fused_batch` | `115` | `0` | `40` | `504` / `8` | 1 thread/note, `blockDim = optimal_fused_block_dim(B)` | Yes (fallback / non-AA) |
| `resid_fp_render_fused_8580_aa` | `90` | `0` | `40` | `504` / `8` | 1 thread/note, `optimal_fused_block_dim(B)` | Yes (8580 specialized) |
| `resid_fp_render_fused_6581_aa` | `111` | `0` | `40` | `504` / `8` | 1 thread/note, `optimal_fused_block_dim(B)` | Yes (6581 specialized) |
| `resid_fp_render_dry_batch` | `54` | `0` | `0` | `476` / `8` | 1 thread/note | **Benchmark-only** |
| `resid_fp_apply_filter_batch` | `83` | `0` | `40` | `472` / `8` | 1 thread/note, `optimal_filter_block_dim(B)` | Yes (mixed chip) |
| `resid_fp_apply_filter_8580` | `71` | `0` | `40` | `472` / `8` | 1 thread/note, `optimal_filter_block_dim(B)` | Yes (8580 FilterGrid) |
| `resid_fp_apply_filter_6581` | `83` | `0` | `40` | `472` / `8` | 1 thread/note, `optimal_filter_block_dim(B)` | Yes (6581 FilterGrid) |
| `resid_fp_transpose_f32` | `12` | `0` | `4224` | `376` / `0` | 32×32 tiled transpose | **Benchmark-only** |
| `resid_fp_extract_features_batch` | `100` | `56` | `40192` | `424` / `320` | 1 block (256 threads) / note | Yes (all GPU feature paths) |
| `resid_fp_mix_layers_batch` | `28` | `0` | `256` | `416` / `0` | 1 block (256 threads) / mix | Yes (Cross-SID 2V/3V) |

* **Adaptive Block Dimension & Warp Sorting (`cuda_backend.rs:764-812`):**
  * `optimal_fused_block_dim(B)`: returns `1` for `B < 1536`, `16` for `1536..3071`, `32` for `B >= 3072`.
  * `optimal_filter_block_dim(B)`: returns `1` (`<=256`), `4` (`<=512`), `8` (`<=1024`), `16` (`<2048`), `32` (`>=2048`).
  * Small blocks (`1..16` threads/block) trade full-warp utilization for spreading independent notes across all SMs (e.g., 128 SMs on RTX 4090) when batch sizes are small, while `warp_sort_key` sorts jobs on the host by `(has_noise, need_mod, voice_is_filtered, wf0, ad0, trim_test_f0, frame_len)` so threads sharing a warp follow identical branch paths.

### 9.3 GPU reSID-fp Synthesis Mechanics (`resid_fp_batch.cu`)

* **1 thread = 1 complete note:** Loops sequentially over frames and audio samples (~**1.18M–1.43M SID voice cycles** per `long` note).
* **Zero-FP64 Timing:** Uses exact integer rational Bresenham stepping (no `double` in inner loops) plus reciprocal LUT `c_inv_u32` and `env_const` hoisting when envelope state is flat.
* **8580 Analytic Fast Path:** Avoids `wftable` memory lookups for pure waveforms on 8580 using `fast_23` bit math.
* **4× Butterworth AA Decimation:** Precomputed biquad coefficient presets stored in constant memory (`c_bw_presets`).

### 9.4 GPU Feature Extraction (`resid_fp_extract_features_batch` in `resid_fp_loss.cu`)

* **Geometry & Occupancy:** `gridDim.x = batch_size`, `blockDim.x = 256` (1 thread-block per note). Uses **`40,192 B` shared memory** (`s_fft[4096]` = 32 KB + reductions/frame arrays) with **100% shared memory carveout** (`CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT = 100`, 100 KB on SM 8.9), allowing **2 blocks/SM = 512 threads/SM = 33.3% theoretical occupancy** (also register-bounded by `100` regs/thread -> max 2 blocks/SM).
* **Scratch & LUTs:** Requires **64 KB/note** global scratch (`RESID_FEAT_SCRATCH_FLOATS = 16,384` floats) and a 16 KB `d_fft_twiddle_4096` LUT (`resid_fp_twiddles.cuh`).
* **Dual-Frame Bluestein FFT:** Packs 2 real STFT frames into 1 complex Radix-4/2 Bluestein FFT to halve FFT launches.
* **Stages A–H:** Executes Stage A (RMS/peak/gate/rise), Stage B (Main STFT + H1..H16 + 24 ERB), Stage B2 (Chroma & Comb Pitch), Stage C (Fine Onset RMS), Stage D (Short-Window Onset STFT), Stage E (Interior Smoothness & 10 ms Click Guard), Stage F (AM-Flutter `8..25 Hz` & Goertzel Vibrato), Stage G (Time-Domain ACF), and Stage H (1-Tick Spectral Alternation).
* **Loss Evaluation Split:** The GPU computes **zero** loss values — it transfers `GpuAudioFeatures` D2H and Rust computes `compute_patch_loss` on CPU (Rayon / inline).

### 9.5 Host Orchestration, Memory Transfers & Environment Variables

* **Synchronization:** A single global `Mutex<CudaEngineInner>` serializes all CUDA driver calls on default stream 0.
* **Cross-Worker Micro-Batcher (`MicroBatchState`):** Enabled by default (`CHIPFORGE_GPU_MICROBATCH=1`). Coalesces homogeneous `MicroBatchMeta` requests across concurrent C# worker threads:
  * Leader collects for up to **`8 ms`** (`CHIPFORGE_GPU_BATCH_WAIT_MS`) with a **`2 ms`** idle-gap early flush once peer arrivals stop, or flushes immediately upon reaching **`4096` jobs** (`CHIPFORGE_GPU_TARGET_BATCH`).
  * Chunks oversized coalesced queues at `MAX_MICROBATCH_CHUNK = 8192`.
  * Requests with `< 16` jobs (`CHIPFORGE_GPU_MIN_JOBS`) fall back to CPU; requests `>= 384` jobs (`CHIPFORGE_CUDA_THRESHOLD`) bypass micro-batching and acquire `inner` directly.
* **Host Memory & Bandwidth:**
  * Only the `out_feats` host receive buffer uses pinned memory (`cuMemAllocHost`); H2D job arrays and D2H raw PCM buffers use pageable host memory.
  * **H2D:** ~**`739 B/note`** packed frame-register arrays.
  * **D2H:** **`12,964 B/note`** for feature-extraction paths vs. **`278.4 KB/note`** for raw `long` 48 kHz PCM paths (e.g., Drum Stage 4 FilterGrid).
  * Persistent VRAM buffers grow monotonically (`ensure_capacity`) for fused/feature paths, while `FeatureMasksGpu` entries are cached in VRAM by `(sr, win_len, midi_pitch)`. Some transient helper allocations occur in Cross-SID fixed-layer uploads.

| Environment Variable | Default | Purpose |
| --- | --- | --- |
| `CHIPFORGE_DISABLE_CUDA` | unset (`0`) | Set `1`/`true` to disable CUDA completely (CPU-only mode) |
| `CHIPFORGE_CUDA_PTX` | auto-discovered | Explicit path override for `resid_fp_batch.ptx` |
| `CHIPFORGE_CUDA_TRACE` | unset (`0`) | Set `1` to log per-launch CUDA timing & batch telemetry |
| `CHIPFORGE_CUDA_THRESHOLD` | `384` | Direct-offload job threshold bypassing micro-batch wait |
| `CHIPFORGE_GPU_MICROBATCH` | `1` (`true`) | Enable/disable cross-worker micro-batching (`0` disables) |
| `CHIPFORGE_GPU_MIN_JOBS` | `16` | Minimum job count eligible for micro-batching |
| `CHIPFORGE_GPU_TARGET_BATCH` | `4096` | Immediate flush threshold for coalesced micro-batch |
| `CHIPFORGE_GPU_BATCH_WAIT_MS` | `8` | Max leader accumulation window in milliseconds |
| `CHIPFORGE_CUDA_SA_TARGET` | `1024` | Target note count per lockstep SA GPU roundtrip |

---

## 10. Deviation Metrics & Cross-Eval Matrix (`SidFontDeviationHelper`, `CrossEvalMatrix`)

Used by the `Nur Δ >` (`DeviationMin`) filter (`Optimieren` / `Trainer`) and the `Auto-Trainer` priority score (`MetricMax = 0`, `MetricAliasOnly = 1`, `MetricOutlierOnly = 2`):

* **Alias Δ (`ComputeAliasDeviation`):** Returns `max(0, alias.DeltaLoss)` if stored, otherwise `max(0, alias.EvalLoss - targetBestLoss)`.
* **Outlier Δ (`ComputeOutlierDeviation`):** Returns `max(medianDelta, matrixDelta)`, where `medianDelta = max(0, cellBest - entryMedian)` and `matrixDelta = max(0, cellBest - bestCross)` from `entry.CrossEvalMatrix`.
* **Missing / Unbuilt Cells (`ComputeCrossMatrixForTarget`):** When `targetCellKey` has neither a native cell nor an alias yet, scans `entry.CrossEvalMatrix` and tier-level `CrossEvalMatrix` rows for the lowest cross-approximation loss (`bestCross`) and computes `CrossDelta = max(0, bestCross - entryMedian)`. This ensures `Nur Δ >` and `Auto-Trainer` prioritize missing cells where existing cells generalize poorly.
* **Evaluation Cost of `ComputeCrossEvalMatrixCore`:**
  * Hardcodes all **27** `(3 regs × 3 durs × 3 vels)` targets × 3 pitches = **81 SF2 probes/program** (reused for both `retrigger` and `legato` keys -> 54-cell matrix).
  * Evaluates **27 `chipforge_eval_cross_sid_loss_ex` calls** (= **81 SID renders**) **per tier**.
  * On a full-bank `--reevaluate`, this amounts to **`~26,001` FFI cross-eval calls (`78,003` SID renders)** across the bank.

---

## 11. Auto-Trainer Priority Scheduler (`SidFontBuilderService`, `AutoTrainer`)

In `Trainer` mode (`options.AutoTrainer == true`), all filtered melodic and drum cells remain permanently in the unified `jobs` pool (`InFlight` flag instead of a one-shot queue) until `CancellationToken` or `LimitMinutes` triggers.

### 11.1 Priority Score Formula

```text
excessLoss       = max(0, BestLoss - 0.65)
baseScore        = BestLoss + 0.5 * excessLoss^2 + 1.5 * (1 - SpecCorr2D)
                   + 0.05 * max(0, SpecDeltaDb - 3) + 1.2 * DeviationDelta
greenSuppression = (BestLoss < 0.70 && DeviationDelta < 0.20 && SpecCorr2D >= 0.75 && !IsAlias) ? 0.25 : 1.0
damping          = 1 + 0.35 * SessionAttempts + 0.06 * min(HistoricalRestarts, 30)
                   + (ConsecutiveNoGain >= 2 ? 1.5 * (ConsecutiveNoGain - 1) : 0)
cooldownPenalty  = (CooldownUntilSeq > seq) ? 0.50 : 1.0
score            = ((baseScore + mvBonus + aliasBonus) * greenSuppression + RippleBoost) * cooldownPenalty / damping
```

### 11.2 Feedback & Escalation Stages

* **Gain (`gain >= 0.0005` or `AnyTierImproved`):** Resets `ConsecutiveNoGain = 0` and `CooldownUntilSeq = 0`, updates live `SidFontAutoTrainerStats`, and signals an async checkpoint. When `gain >= 0.005`, all sibling cells of the same `EntryId` receive a **`RippleBoost`** (`+0.8`, capped at `2.0`) so neighbors immediately exploit the improved warm-start.
* **No gain:** Increments `ConsecutiveNoGain` and advances `EscalationStage = min(2, EscalationStage + 1)`. Cooldown (`trainerSeq + max(2, workers * 2)`) only engages once `ConsecutiveNoGain >= 2`, keeping weak low-retry cells ahead of green cells.
* **Escalation stages:**
  * **`Stage 0` / `Alias-Break`:** Normal optimization run, or `ForceNative` to break an existing alias.
  * **`Stage 1` / `Kaltstart`** (Melodic, non-alias): Sets `ignoreWarmSeedOverride: true` — skips `warmSeed` and `neighborSeed` to escape local basins while preserving `ExistingCell.Tiers` during Pareto merge.
  * **`Stage 2` / `2V-Eskal.`** (Melodic, 1V-only with `2V/3V` or `CrossSid` enabled): Sets `mvOnlyOverride: true` to focus directly on multi-voice escalation.

---

## 12. Live Subprogress, Checkpoints & Benchmark Toolchain

### 12.1 Lock-Free Subprogress & Async Checkpoints

* **Lock-free subprogress (`autotune.rs` ↔ `SidFontBuilderService`):** Rust atomically packs per-worker status by `CURRENT_WORKER_SLOT` into an `AtomicU64`:
  * Bits `0..31`: `best_loss` (`f32::to_bits`)
  * Bits `32..39`: `sub_pct` (`0..100`)
  * Bits `40..47`: `active_restarts`
  * Bits `48..55`: `total_restarts`
  * Bits `56..63`: `sub_stage` (`1=CoarseSweep`, `2..4=FunnelS1..S3`, `5=LocalPolish`, `6=CoordPolish`, `7=FilterGrid`, `8=RingMod`, `9=Cross2v`, `10=Cross3v`)
  * `ForgeViewModel.OnPollTick` polls every **500 ms** (`_pollTimer.Interval = TimeSpan.FromMilliseconds(500)`).
* **Checkpoints (`AsyncCheckpointWriter`):** Coalesces save requests on a **10 s** interval on a background task (`_signal.Release()`). On cancellation, `Task.WaitAll(trainerTasks)` / `Task.WaitAll(drumTasks)` await in-flight cells before `FlushAndStop()` and `Dispose()`.

### 12.2 Benchmark & Verification Toolchain

* **`BenchInstrCommand` (`bench-instr`):** Single-instrument optimizer benchmark across iteration budgets (`140,400,1200`) or effort presets and seed modes (`mapped`/`best`/`both`), verifying bit-identical determinism and emitting CSV/JSON/Markdown + A/B WAVs.
* **`BenchP2Command` (`bench-p2`):** Phase-2 search experiment suite (`exp-a` 16-program Normal+Exotic matrix, `ablation`, `ablation-p3`, `ablation-p3b`, `multistart` Violin/Oboe, and `scaling` CPU/worker wall-time tests).
* **`GmBankCommand` (`gm-bank`):** Legacy resumable per-cell JSON GM bank generator (`low/mid/high × short/long`).
* **CUDA Unit Tests & Standalone Benchmark:** Rust `cargo test` CUDA parity tests in `cuda_backend.rs` + standalone `cuda/resid_fp_cuda_bench.cu` (`cuda/build/resid_fp_cuda_bench.exe`) measuring raw kernel throughput and CPU/GPU IEEE-754 parity.

### 12.3 Recorded Baseline Throughput

* **RTX 4090 (CUDA enabled, `Thorough`, `12` restarts, `CrossSid=true`, `Compact=true`, `4` workers):** ~**`1.4 cells/min`** wall-clock throughput (≈ **`42.9 s/cell` wall-time** / **`171 s/worker`** per melodic cell).
* **CPU-only Reference (AMD Ryzen 9 5950X, Zen 3 build):** Single-cell `Thorough` 1V + Filter + Cross-SID runs take multiple minutes per worker (multi-factor slower on CoarseSweep, Funnel SA, FilterGrid, and Cross-SID library sweeps compared to RTX 4090).

---

## 13. Known Architecture Bottlenecks & Observations (Current State)

Strictly factual bottlenecks verified in the current implementation:

### Orchestration & SF2 Probing
* **Double SF2 synthesis per probe (`SidFontBuilderService.cs:3825-3844`, `lib.rs:1598-1659`):** `RenderSf2Probe` calls `chipforge_render_sf2_probe_vel` twice (first with `out_buf = null` to query length, then to copy), causing `rustysynth` to synthesize every SF2 probe waveform twice.
* **Redundant full-budget warm-start calls (`SidFontBuilderService.cs:1550-1740`):** On non-anchor and `--improve` cells, `ProcessMelodicItem` runs dry and filtered warm-start competitions at full `iters` and full `Restarts` (`1..24`), plus up to 4 Layer-2/3 backflow calls and 4 Compact/Minimal calls — totaling up to 12 `OptimizeInstrumentEx` calls per cell.
* **Reevaluate `CrossEvalMatrix` fan-out (`SidFontBuilderService.cs:5009-5076`):** Every tier is cross-evaluated against all 27 hardcoded `(reg × dur × vel)` targets (`81` SID renders/tier; `~26,001` FFI calls / `78,003` renders on a full bank).
* **GUI `3×` multispeed option mismatch (`ForgeViewModel.cs:239,453`):** `MultispeedOptions` includes `"3×"`, which is rejected by CLI validation (`1|2|4`) and shifts index mapping for `4×` archives.

### Melodic Search (`autotune.rs`)
* **High-rate non-cached / serial CPU islands:** `refine_instrument_variants_ex` and `refine_cross_sid_variants_ex` run at full `48 kHz` (`2×` synthesis cycles vs. `24 kHz`); 1V Joint `(G+F)` SA (`104` steps), 2V/3V detuned ensemble, analytical 2-band (`54` FFTs) / 3-band (`162` FFTs) seed builders, `optimize_melodic_same_chip_ex` (`48 kHz` 4× AA), and `refine_legato_retrigger` (`48 kHz` 4× AA, up to 4.2 s sequences) all execute on CPU (many serially).
* **Double RM screening (`refine_instrument_variants_ex`):** `rm_screen` evaluates `2,880–5,760` RingMod/Sync genomes twice (dry + filtered, up to `34,560` notes).
* **Micro-launch fragmentation in Cross-SID polish & Joint SA:** `polish_cross_sid_layer_capped` (called `18–40×` per cell) issues `5–6` small direct-mutex GPU launches plus CPU fallbacks (`< 16` jobs), and `joint_multi_chip_sa_lockstep_cuda` averages `~60` notes/launch while re-rendering accepted layers on CPU.
* **Adaptive Rescue AA cache-mix (`autotune.rs:3430`):** The 2nd `coordinate_descent_polish` passes `aa_decimation` (`true`) instead of `search_aa_decimation` (`false`) while sharing `&mut eval_cache` with non-AA entries.

### Drum Search (`drums.rs`)
* **Near-zero GPU utilization:** Only 1V Stage 4 FilterGrid (`3,920–5,852` filter renders at batch size `196–209`) uses CUDA — and it copies raw PCM D2H (`278.4 KB/note` at `48 kHz` long / proportional for drum length) for CPU `compute_drum_audio_features`. Stage 1 (`3,552+` static + `2,808` RM), Stage 2, Stage 3, Stage 5 (`852` swells + up to `2,088` serial SA steps), Stage 6, Cross-SID 2V (`4,000–8,100` mixes), Same-Chip 2V, and Cross-SID 3V run 100% on CPU.
* **Unconditional dual-gate in 2V/SameChip/3V:** Unlike 1V (`drum_dual_gate_identical`), multi-layer drum search always renders and extracts features for both `gate_long` and `gate_short` (`2×` cost).
* **Missing dry cache in `polish_drum_filtered_pair`:** Re-synthesizes dry voice waveforms during filtered drum polish instead of reusing cached dry PCM.

### Acoustics & Feature Extraction (`loss.rs`, `cuda_backend.rs`)
* **CPU/GPU `sust_fine_spec` divergence (`cuda_backend.rs:262`, `loss.rs:2441,2706`):** `GpuAudioFeatures::to_audio_features` zero-fills `sust_fine_spec[48]`, causing `0.75 * sust_fine_excess_max²` in `compute_patch_loss` to evaluate as `0.0` on GPU candidates but non-zero during CPU Top-6 / 48 kHz polish.
* **Host-side loss computation:** `compute_patch_loss` runs exclusively on CPU after D2H transfer of `12,964 B/note` `GpuAudioFeatures` structs.
* **Unfiltered bypass filter clocking (`sid_model.rs:721`):** `apply_resid_fp_filter` clocks the `492.6 kHz` filter + external-filter loop even when `filt_enabled == 0`.

### CUDA Pipeline (`cuda_backend.rs`, `cuda/*.cu`)
* **Single global mutex & default stream 0:** All worker threads serialize through `Mutex<CudaEngineInner>` on stream 0; no multi-stream H2D/compute/D2H overlap.
* **Pageable H2D & PCM D2H transfers:** Only `out_feats` uses pinned host memory (`cuMemAllocHost`); all H2D frame buffers and D2H PCM buffers use pageable memory (forcing synchronous driver staging copies).
* **Low occupancy on feature extraction:** `resid_fp_extract_features_batch` consumes `100` registers/thread, `56 B` stack spill, and `40,192 B` shared memory per 256-thread block, capping SM 8.9 occupancy at **2 blocks/SM (33.3%)**.
* **Under-populated small launches:** Small batches (`< 1536` fused / `<= 256` filter) fall back to `blockDim = 1` (1 active thread per 32-lane warp) to spread work across SMs at the expense of warp efficiency.
