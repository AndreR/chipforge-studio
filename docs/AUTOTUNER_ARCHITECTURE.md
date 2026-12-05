# SidFont Autotuner & Forge — Developer Architecture

*German version: [`docs/AUTOTUNER_ARCHITECTURE.de.md`](AUTOTUNER_ARCHITECTURE.de.md)*

---

## 1. Layer Overview

| Layer | Key Files | Responsibility |
| --- | --- | --- |
| **GUI / ViewModel** | `src/ChipForge.Gui/Shell/ForgeWindow.axaml`<br>`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs` | Mode selection, scope & Δ filters, cluster map, 200 ms UI poll (`OnPollTick`), Auto-Trainer live dashboard |
| **Orchestration (C#)** | `src/ChipForge.Core/SidFont/SidFontBuilderService.cs`<br>`src/ChipForge.Core/SidFont/SidFontDeviationHelper.cs`<br>`src/ChipForge.Core/SidFont/SidFontModels.cs` | Dependency scheduling, alias detection, cross-eval matrix, Pareto pruning, async checkpoints |
| **FFI & SIMD Loader** | `src/ChipForge.Core/NativeDsp.cs` | Blittable structs (`NativeSidGenome`, `NativeFilterSpec`, `NativeDrum2SidResult`), SIMD DLL resolution |
| **Native DSP (Rust + CUDA)** | `native/chipforge_dsp/src/autotune.rs`<br>`native/chipforge_dsp/src/drums.rs`<br>`native/chipforge_dsp/src/sid_model.rs`<br>`native/chipforge_dsp/cuda/*.cu` | Coarse sweep, funnel, SA / coordinate polish, filter grid (CPU/CUDA), 2V/3V synthesis & loss function |

---

## 2. Native DLL Resolution & ABI (`NativeDsp.cs`, `build.ps1`)

At startup, `NativeDsp` searches for `chipforge_dsp` in `AppContext.BaseDirectory` in fixed priority order:

1. Environment variable `CHIPFORGE_DSP_PATH`
2. `chipforge_dsp_native.dll` (`-C target-cpu=native`)
3. `chipforge_dsp_v4.dll` (AVX-512)
4. `chipforge_dsp_zen3.dll` (AMD Family >= `0x19`)
5. `chipforge_dsp_v3.dll` (AVX2 + FMA + BMI1/2 + LZCNT)
6. `chipforge_dsp_avx2.dll`
7. Fallback: `chipforge_dsp.dll` (SSE2)

**Build pitfall:** Whenever `#[repr(C)]` structs change in Rust (`SidGenome`, `FilterSpec`, `Drum2SidResult` = 336 bytes) and only `build.ps1` without `-Native` is executed, an older `chipforge_dsp_native.dll` remains in the output directory and continues to take precedence. C# then reads shifted fields (for example `Loss1v == 0.0f` after `chipforge_optimize_drum_2sid_ex`). Always run both builds after Rust struct or FFI changes:

```pwsh
native\chipforge_dsp\build.ps1
native\chipforge_dsp\build.ps1 -Native
```

---

## 3. Data Model: `SidGenome`, `FilterSpec`, and `SidFontCell`

A single SID voice patch consists of:
* **`SidGenome` (`NativeSidGenome`, 108 bytes):**
  * Envelope & gate: `ad`, `sr`, `gatetimer`, `firstwave`, `role_ch`
  * Vibrato: `has_vib`, `vib_delay`, `vib_cmp`, `vib_shift`
  * Wavetable (`wt_len` <= 16, optional `wt_loop` >= 0): pairs `(wt_wave[i], wt_note[i])`:
    * `0x10..0xEF`: SID waveform (`0x11` Tri, `0x21` Saw, `0x41` Pulse, `0x81` Noise, combinations, bit 0 = gate) + note (`0x00..0x7F` relative semitone offset, `0x80..0xDF` absolute MIDI note)
    * `0x01..0x0F` with `0x80`: frame delay (`N` ticks)
    * `0xF1` / `0xF2`: portamento up / down (`wt_note` = speed, `0xF1/0x00` = stop)
    * `0xF5` / `0xF6`: mid-note `SETAD` / `SETSR` (sustain drop only)
  * Pulse table: `pt_init`, `pt_att_ticks`, `pt_att_delta`, `pt_lfo_ticks`, `pt_lfo_speed`, plus optional 16-row GT2 pulse table (`pt_len`, `pt_loop`, `pt_l`, `pt_r`)
  * Ring modulation / sync: `ring_mod_ratio`, `mod_ratio_end`, `mod_sweep_ticks`
* **`FilterSpec` (`NativeFilterSpec`):** `filt_enabled`, `filt_mode` (`LP`/`BP`/`HP` bits `0x90..0xF0`), `filt_cutoff`, `filt_res`, `filt_voice_mask`, dynamic filter envelope (`filt_env_start`, `filt_env_ticks`, `filt_env_step`, `filt_env_delta`), filter LFO, Stage-2 transition (`filt_stage2_*`), and optional 16-row GT2 filter table (`ft_len`, `ft_loop`, `ft_l`, `ft_r`).
* **`SidFontCell` & Tiers:** One cell holds multiple Pareto-non-dominated `SidFontTier` variants (`dry_1v`, `filtered_1v`, `same_chip_2v`, `cross_sid_2v`, `same_chip_3v`, `cross_sid_3v`) with `Loss`, `Voices`, `TableCost`, `LoudnessDb`, `SpecDeltaDb`, and `SpecCorr2D`.

---

## 4. Melodic Optimization Step by Step (`ProcessMelodicItem`, `autotune.rs`)

### 4.1 Cell Dependencies in Standard Mode
In standard mode (`!options.AutoTrainer`), `GetItemPriority` staggers melodic cells (`reg/dur/vel`):
* **Priority 0:** `(reg, "long", "mid")` — solved first and acts as the anchor / warm-start for its register.
* **Priority 1:** remaining `"mid"` durations once `(reg, "long", "mid")` has completed.
* **Priority 2:** `"soft"` / `"hard"` velocities once `(reg, dur, "mid")` (or `long/mid`) has completed.
* **Priority 3:** fallback for `"short/mid"` if workers would otherwise sit idle.

### 4.2 Reference Probing & Alias Shortcuts
For each cell, `ProcessMelodicItem` renders 3 SF2 reference pitches per register via `RenderSf2Probe` (`low`: `[36, 43, 48]`, `mid`: `[55, 60, 67]`, `high`: `[72, 79, 84]`), trims digital pre-roll (`trim_preroll_silence`), and computes `AudioFeatures`.

Unless `forceNative` is set (`ForceNative`, `Nur Δ >`, or Auto-Trainer `Alias-Break` / `Kaltstart`), three alias checks run before the search:
1. **`sustained` check:** A 1 s SF2 probe measures `ComputeSustainRatio`. Below `SustainedMinRatio`, `sustained` is aliased to `long` (`EvalLoss`, `DeltaLoss = rawEval - longBestLoss`).
2. **Velocity check (`soft`/`hard`):** `AreVelocityTimbresEquivalent` compares against `mid`. If equivalent, a velocity alias is created (`EvalLoss`, `DeltaLoss = rawEval - midBestLoss`).
3. **Cross-cell anchor alias:** On a fresh build (`!improve && ExistingCell == null`), the builder checks whether an already solved anchor of the same instrument hits the target cell within `DeltaLoss <= 0.04` and `EvalLoss <= 0.35`.

When `forceNative` is active, these shortcuts are skipped. However, an existing alias is only replaced at the end if `prunedBestLoss < oldAliasLoss - 1e-4f`.

### 4.3 Seed Competition & Search Phases (`OptimizeInstrumentEx` in `autotune.rs`)
1. **Static/Analytical Seeds vs. Warm-Start:**
   * Up to 2 seeds from `item.SeedCandidates` (`best`/`mapped` GM templates) run through `OptimizeInstrumentEx`.
   * Unless `ignoreWarmSeedOverride` (`Kaltstart`) is set, `warmSeed` (`SelectCrossCellSeed` from solved cells of the same instrument) and `neighborSeed` (cosine similarity `>= 0.992`) also compete.
2. **Phase `CoarseSweep`:**
   * `generate_analytical_seeds` estimates attack (`A` nibble), sustain (`S` nibble), pulse-width comb, and waveform profile directly from `AudioFeatures`.
   * `generate_coarse_sweep_candidates_ex` spans a grid over waveforms (`0x11`, `0x21`, `0x41`, `0x51`, `0x61`, `0x81`), PW/PW-LFO archetypes, ADSR archetypes, continuous `0xF1`/`0xF2` glides, and (when `enable_wave_alternation != 0`) octave/fifth shimmers (`+12`, `+7`) and `0x15` ring-mod seeds.
3. **Phase `FunnelS1..S3`:**
   * All coarse candidates are scored (via CUDA batch kernel if available, otherwise CPU).
   * The top-K candidates advance through progressively deeper simulated annealing restarts (`run_sa_restarts_lockstep_cuda` on GPU or CPU SA), mutating ADSR, PW, wavetable rows (`sub_op == 11` loop arp, `12` mid-note `0xF5`/`0xF6`, `13` `0xF1`/`0xF2` scoop/glide, `14` gate-off/re-trigger), and pulse tables.
4. **Phase `LocalPolish` & `CoordPolish`:**
   * Deterministic coordinate refinement on the best SA winner: tests single-step changes to ADSR, PW, `gt_hr`, and WT rows until no single step improves the loss.
5. **Phase `FilterGrid`:**
   * Evaluates a grid of filter modes (`LP`/`BP`/`HP`/combinations), cutoff, resonance, and filter envelopes (`FiltEnv*`, `FiltStage2*`, `FtL`/`FtR`) on the best dry candidates via CUDA `apply_filter_grid_batch_ex` (or CPU), followed by joint `(Genome, FilterSpec)` polish.
6. **Phase `Cross2v` / `Cross3v` & `SameChip2v` / `3v`:**
   * Residual-based multi-voice search: Layer 2/3 targets the spectral/temporal residual left open by Layer 1 (e.g. missing attack transient, organ drawbar harmonics, or pitch-sweep component).
   * `SameChip2v`/`3v` share one `$D417` filter on a single SID; `CrossSid2v`/`3v` allow independent filters, `DetuneCents`, and `LayerVol` (`1..15`).
7. **Legato & `ParetoPruneTiers`:**
   * `chipforge_refine_legato_retrigger` checks whether legato differs from retrigger (otherwise emits a `legato_identical` alias).
   * `ParetoPruneTiers` retains only non-dominated tiers across `(Loss, Voices, TableCost)`.

---

## 5. Drum Optimization Step by Step (`ProcessDrumItem`, `drums.rs`)

### 5.1 Outer Loop & Multi-Voice Tiers
Each drum note (`35..81`, `0.14 s` gate / `0.32 s` probe) runs `outerDrumPasses = clamp((drumPasses + 3) / 4, 1, 3)` outer passes:
1. **Dry 1V (`chipforge_optimize_drum_ex`, `enable_filter = 0`):** Always starts cold with `CreateDrumSeedGenome()` (no warm-start from `ExistingCell`).
2. **When `CrossSid == true`:**
   * `chipforge_optimize_drum_2sid_ex` (`optimize_drum_cross_sid_2v`): optimizes 1V including the filter grid, then searches Layer 2 (`Vol2`, `Detune2Cents`) on the mixed 2-SID signal (`eval_2sid_layer2_loss`).
   * `chipforge_optimize_drum_same_chip_2v_ex`: optimizes the 2-voice single-SID variant sharing `$D417`.
   * After the outer passes, optionally runs `chipforge_optimize_drum_3sid_ex` for `CrossSid3v`.
3. **When `CrossSid == false`:** `chipforge_optimize_drum_ex` with `enable_filter = 1`.
4. **Best-of Preservation (`Improve`):** Existing `item.ExistingCell.Tiers` are merged back into `drumCandidates` before `ParetoPruneTiers`.

### 5.2 Drum Stages 1–6 (`optimize_drum_patch_internal`)
* **Stage 1 (`CoarseSweep`):** Evaluates `build_drum_candidate_genomes` + `analyze_drum_reference_seeds` (2 ms RMS knee + spectral analysis). Prototype groups:
  * Kick/Tom (`0xF2` pitch drops & steps)
  * Snare/Clap/Rimshot
  * Cymbal/Hi-Hat/Tambourine (`0x81` shimmer & `0xE2/0xDA/0xDF` bright loop)
  * Triangle/Cowbell/Woodblock
  * `0xF5`/`0xF6` two-stage decay, mid-WT gate-off (`0x80`/`0x40`/`0x10`), high-metallic ring-mod (`rm_notes` up to `0xE2` including `0x81` strike before `0x15`/`0x55`/`0x35`)
  * Rising `0xF1` pitch sweeps (`Timbale`, `Agogo`, `Cuica`, `Whistle`) and looped ratchet/scrape patterns (`Guiro`, `Vibraslap`, `Tambourine`).
* **Stage 2 (`LocalPolish`):** Local coordinate refinement on the top-2 winners from Stage 1.
* **Stage 3 (`LocalPolish` SA):** Stochastic Boltzmann simulated annealing on the dry patch.
* **Stage 4 (`FilterGrid`):** `screen_filter_grid_for_bases` screens filter specs across top-K bases (Clean/RingMod/Analytical) via CUDA `apply_filter_grid_batch_ex` or CPU.
* **Stage 5 (`LocalPolish` Joint SA):** Joint `(SidGenome, FilterSpec)` polish + `4..8` SA restarts with structural WT mutations.
* **Stage 6 (`LocalPolish` Compass):** `compass_guided_polish_drum` steers parameters directly from the 2D difference spectrogram (`blue_island` = missing vs. excess energy).

### 5.3 Drum Loss (`compute_drum_patch_loss`)
* Dual-gate evaluation (`gate_long` + `gate_short`, weighted by `DRUM_GATE_LONG_W` + `DRUM_GATE_SHORT_W`; when `drum_dual_gate_identical` holds, a single render suffices).
* Silent candidates (`cand_feat.peak < 1e-4`) receive `10.0`.
* The loss combines ERB bands (`trans`, `body`, `tail`, `fine_spec_db`), envelope segments (`env_curve`, `far_tail_curve`, `decay_ratio`), centroid/flatness/crest, 8-point centroid/F0 trajectories, plus penalties for tonal energy in noisy references and hallucinated frequency bands.

---

## 6. Deviation Metrics & Cross-Eval Matrix (`SidFontDeviationHelper`)

Used by the `Nur Δ >` filter (`Optimieren` / `Trainer`) and the `Auto-Trainer` priority score:
* **Alias Δ (`ComputeAliasDeviation`):** `alias.DeltaLoss` or `max(0, alias.EvalLoss - targetBestLoss)`.
* **Outlier Δ (`ComputeOutlierDeviation`):** `max(0, cellBest - entryMedian)` as well as deviation against `entry.CrossEvalMatrix`.
* **Missing/unbuilt cells (`ComputeCrossMatrixForTarget`):** If `targetCellKey` has neither a native cell nor an alias yet, the helper scans `entry.CrossEvalMatrix` (and tier `CrossEvalMatrix` rows) for the lowest cross-loss across existing cells (`bestCross`) and computes `CrossDelta = max(0, bestCross - entryMedian)`. This ensures `Nur Δ >` and `Auto-Trainer` generate missing entries first where the matrix performs poorly for that instrument.

---

## 7. Auto-Trainer Priority Scheduler (`SidFontBuilderService`, `AutoTrainer`)

In `Trainer` mode (`options.AutoTrainer == true`), all filtered melodic and drum cells remain in the `jobs` pool permanently (`InFlight` flag instead of a one-shot queue) until `CancellationToken` or `LimitMinutes` triggers.

### 7.1 Priority Score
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

### 7.2 Feedback & Escalation
* **Gain (`gain >= 0.0005` or `AnyTierImproved`):** resets `ConsecutiveNoGain = 0` and `CooldownUntilSeq = 0`, updates live statistics (`SidFontAutoTrainerStats`), and triggers a checkpoint save. For `gain >= 0.005`, all sibling cells of the same `EntryId` receive a `RippleBoost` (`+0.8`, max `2.0`) so neighbors immediately benefit from the improved warm-start.
* **No gain:** increments `ConsecutiveNoGain` and `EscalationStage = min(2, EscalationStage + 1)`. Cooldown (`trainerSeq + max(2, workers * 2)`) only engages once `ConsecutiveNoGain >= 2`, keeping weak low-retry cells ahead of green cells.
* **Escalation stages:**
  * `Stage 0` / Alias: normal run or `Alias-Break` (`ForceNative`).
  * `Stage 1` (Melodic, non-alias): `Kaltstart` (`ignoreWarmSeedOverride: true` — skips `warmSeed` and `neighborSeed`, while retaining `ExistingCell.Tiers` during Pareto merge).
  * `Stage 2` (Melodic, 1V-only with `2V/3V` or `CrossSid` enabled): `2V-Eskal.` (`mvOnlyOverride: true`).

---

## 8. Live Subprogress & Checkpoints

* **Lock-free subprogress (`autotune.rs` ↔ `SidFontBuilderService`):** Rust writes worker status per `CURRENT_WORKER_SLOT` into an `AtomicU64`:
  * Bits `0..31`: `best_loss` (`f32::to_bits`)
  * Bits `32..39`: `sub_pct` (`0..100`)
  * Bits `40..47`: `active_restarts`
  * Bits `48..55`: `total_restarts`
  * Bits `56..63`: `sub_stage` (`1=CoarseSweep`, `2..4=FunnelS1..S3`, `5=LocalPolish`, `6=CoordPolish`, `7=FilterGrid`, `8=RingMod`, `9=Cross2v`, `10=Cross3v`)
  * `ForgeViewModel.OnPollTick` polls every 200 ms.
* **Checkpoints (`AsyncCheckpointWriter`):** Coalesces save requests on a 10 s interval on a background task (`_signal.Release()`). On cancellation, `Task.WaitAll(trainerTasks)` / `Task.WaitAll(drumTasks)` wait for in-flight cells to finish before `FlushAndStop()` and `Dispose()` run.
