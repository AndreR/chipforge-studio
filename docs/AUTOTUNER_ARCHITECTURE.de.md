# SidFont Autotuner & Forge — Entwickler-Architektur

*Englische Version: [`docs/AUTOTUNER_ARCHITECTURE.md`](AUTOTUNER_ARCHITECTURE.md)*

Dieses Dokument beschreibt die tatsächliche Ist-Architektur des **ChipForge Studio** SidFont-Autotuners und der Forge-Engine über alle Schichten hinweg: Avalonia-GUI, C#-Orchestrierung, FFI/ABI, Rust-DSP (Melodie & Percussion), reSID-fp-Synthese, psychoakustische Loss-Funktionen sowie das dynamische CUDA-Backend.

## Inhaltsverzeichnis

1. [Schichten-Übersicht & Dateikarte](#1-schichten-übersicht--dateikarte)
2. [Native DLL-Auflösung, ABI & FFI-Einstiegspunkte](#2-native-dll-auflösung-abi--ffi-einstiegspunkte)
3. [Datenmodell, Zeitraster & akustische Signal-Parameter](#3-datenmodell-zeitraster--akustische-signal-parameter)
4. [Modi, Effort-Presets & C#-Orchestrierung](#4-modi-effort-presets--c-orchestrierung)
5. [Melodie-Optimierung im Detail (`ProcessMelodicItem` & `autotune.rs`)](#5-melodie-optimierung-im-detail-processmelodicitem--autotuners)
6. [Drum-Optimierung im Detail (`ProcessDrumItem` & `drums.rs`)](#6-drum-optimierung-im-detail-processdrumitem--drumsrs)
7. [reSID-fp Synthese-Modell (6581 vs. 8580) & Dry/Filter-Separabilität (`resid_fp.rs`, `sid_model.rs`)](#7-resid-fp-synthese-modell-6581-vs-8580--dryfilter-separabilität-resid_fprs-sid_modelrs)
8. [Akustische Feature-Extraktion & Loss-Funktionen (`loss.rs`, `drums.rs`)](#8-akustische-feature-extraktion--loss-funktionen-lossrs-drumsrs)
9. [CUDA-Backend, Kernel-Architektur & Host-Orchestrierung (`cuda_backend.rs`, `cuda/*.cu`)](#9-cuda-backend-kernel-architektur--host-orchestrierung-cuda_backendrs-cudacu)
10. [Abweichungs-Metriken & Cross-Eval-Matrix (`SidFontDeviationHelper`, `CrossEvalMatrix`)](#10-abweichungs-metriken--cross-eval-matrix-sidfontdeviationhelper-crossevalmatrix)
11. [Auto-Trainer Priority-Scheduler (`SidFontBuilderService`, `AutoTrainer`)](#11-auto-trainer-priority-scheduler-sidfontbuilderservice-autotrainer)
12. [Live-Subprogress, Checkpoints & Benchmark-Toolchain](#12-live-subprogress-checkpoints--benchmark-toolchain)
13. [Bekannte Architektur-Engpässe & Beobachtungen (Ist-Zustand)](#13-bekannte-architektur-engpässe--beobachtungen-ist-zustand)

---

## 1. Schichten-Übersicht & Dateikarte

| Schicht | Zentrale Dateien | Aufgabe |
| --- | --- | --- |
| **GUI / ViewModel** | `src/ChipForge.Gui/Shell/ForgeWindow.axaml`<br>`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs` | Modus-Wahl (`Build`, `Improve`, `Reevaluate`, `Multi-Voice`, `Auto-Trainer`), Scope- & Δ-Filter, Defrag-Cluster-Map, 500-ms-UI-Poll (`OnPollTick`), dynamische Worker-Skalierung (CPU/NVML-GPU-Telemetrie), Auto-Trainer-Live-Dashboard |
| **Orchestrierung (C#)** | `src/ChipForge.Core/SidFont/SidFontBuilderService.cs`<br>`src/ChipForge.Core/SidFont/SidFontDeviationHelper.cs`<br>`src/ChipForge.Core/SidFont/SidFontModels.cs`<br>`src/ChipForge.Core/AutotuneEffort.cs` | Wellen- & Abhängigkeits-Scheduling, Alias-Erkennung, Cross-Eval-Matrix, Effort-Presets (`SearchOptionsPresets`), Pareto-Pruning, Auto-Trainer-Scheduler, `AsyncCheckpointWriter`, `SidFontCascadeSync` |
| **CLI & Benchmarks** | `tools/ChipForge.Tools/Commands/SidFontBuildCommand.cs`<br>`tools/ChipForge.Tools/Commands/SidFontSyncCommand.cs`<br>`tools/ChipForge.Tools/Commands/BenchInstrCommand.cs`<br>`tools/ChipForge.Tools/Commands/BenchP2Command.cs`<br>`tools/ChipForge.Tools/Commands/GmBankCommand.cs`<br>`src/ChipForge.Cli/Program.cs` (`sidfont-backport`) | Headless-Build/Improve/Reevaluate (`sidfont-build`), Multispeed-Cascade-Sync (`sidfont-sync` / `sidfont-backport`), Determinismus- & Ablations-Benchmarks (`bench-instr`, `bench-p2`), Legacy-GM-Bank-Generator (`gm-bank`) |
| **FFI & SIMD-Loader** | `src/ChipForge.Core/NativeDsp.cs`<br>`native/chipforge_dsp/src/lib.rs` | Blittable `#[repr(C)]`-Structs (`NativeSidGenome`, `NativeFilterSpec`, `NativeSearchOptions`, `NativeInstrumentVariantsResult`, `NativeCrossSidVariantsResult`, `NativeDrum2SidResult`, `NativeDrum3SidResult`), Laufzeit-SIMD-DLL-Auswahl, `ffi_guard` (`catch_unwind`) |
| **Native DSP (Rust)** | `native/chipforge_dsp/src/autotune.rs`<br>`native/chipforge_dsp/src/drums.rs`<br>`native/chipforge_dsp/src/loss.rs`<br>`native/chipforge_dsp/src/sid_model.rs`<br>`native/chipforge_dsp/src/resid_fp.rs`<br>`native/chipforge_dsp/src/sf2_synth.rs` | Melodische 1V/2V/3V- & Legato-Suche, Drum-1V/2V/SameChip/3V-Suche, psychoakustische Feature-Extraktion & Loss, GT2-Player- & reSID-fp-Emulation (6581/8580), `rustysynth`-SF2-Referenz-Renderer (`SF2_CACHE`) |
| **CUDA-Backend** | `native/chipforge_dsp/src/cuda_backend.rs`<br>`native/chipforge_dsp/cuda/resid_fp_batch.cu`<br>`native/chipforge_dsp/cuda/resid_fp_loss.cu`<br>`native/chipforge_dsp/cuda/resid_fp_types.h`<br>`native/chipforge_dsp/cuda/resid_fp_twiddles.cuh`<br>`native/chipforge_dsp/cuda/build_cuda.ps1` | Dynamisches `nvcuda.dll`-Driver-API-Binding, Cross-Worker-Micro-Batcher, 10 SM-8.9-CUDA-Kernels (Fused/Dry/Filter-Synthese, Layer-Mix, Full-GPU-Bluestein-STFT & Feature-Extraktion) |

---

## 2. Native DLL-Auflösung, ABI & FFI-Einstiegspunkte

### 2.1 SIMD-DLL-Auflösung (`NativeDsp.cs`, `build.ps1`)

`NativeDsp` sucht `chipforge_dsp` im statischen Konstruktor in fester Prioritätsreihenfolge (`AppContext.BaseDirectory`):

1. Umgebungsvariable `CHIPFORGE_DSP_PATH` (falls gesetzt und Datei existiert)
2. `chipforge_dsp_native.dll` (`-C target-cpu=native`, nur lokal gebaut)
3. `chipforge_dsp_v4.dll` (AVX-512: `AVX512F/VL/BW/CD/DQ`)
4. `chipforge_dsp_zen3.dll` (AMD `AuthenticAMD`, CPU-Familie `>= 0x19` + `v3`)
5. `chipforge_dsp_v3.dll` (`AVX2 + FMA + BMI1/2 + LZCNT + POPCNT`)
6. `chipforge_dsp_avx2.dll` (Legacy `+avx2,+fma`)
7. Fallback: `chipforge_dsp.dll` (portables `SSE2`)

> **Wichtige Build-Falle (`-Native`):** Ändern sich in Rust `#[repr(C)]`-Structs (`SidGenome` = 108 B, `FilterSpec` = 49 B, `SearchOptions` = 28 B, `Drum2SidResult` = 336 B) und es läuft nur `build.ps1` ohne `-Native`, bleibt eine ältere `chipforge_dsp_native.dll` im Ausgabeverzeichnis liegen und wird wegen Priorität 2 weiter geladen. C# liest dann verschobene Felder (z. B. `Loss1v == 0.0f` nach `chipforge_optimize_drum_2sid_ex`). Nach Rust-Struct- oder FFI-Änderungen immer beide Builds ausführen:
>
> ```pwsh
> native\chipforge_dsp\build.ps1
> native\chipforge_dsp\build.ps1 -Native
> ```

### 2.2 ABI-Abwärtskompatibilität (`SearchOptions`)

`decode_search_options()` in `lib.rs` liest `struct_size` am Offset 0, initialisiert eine Default-`SearchOptions`-Instanz und kopiert nur `min(caller_sz, sizeof(SearchOptions))` Bytes. Für ältere 20-Byte-Aufrufer wird `copy_len` explizit auf 19 Bytes begrenzt, damit das frühere Trailing-Padding nicht `enable_aa_decimation` überschreibt. Alle FFI-Funktionen sind in `ffi_guard` (`std::panic::catch_unwind`) gekapselt und liefern bei ungültigen Pointern/Panics Fehlercodes (`-1`, `-1.0` oder `0`).

### 2.3 Autotuner-FFI-Einstiegspunkte (`NativeDsp.cs` ↔ `lib.rs`)

| C#- / C-Export (`lib.rs`) | Rust-Kernfunktion | Einsatzbereich & Verhalten |
| --- | --- | --- |
| `chipforge_optimize_instrument` | `autotune::optimize_instrument_sa` | Basis-1V-Optimierer ohne `SearchOptions` (Legacy/Default-Pfad, `onset_align=false`). |
| `chipforge_optimize_instrument_ex` | `autotune::optimize_instrument_sa_top_k` + `focused_48k_coord_polish` (oder `optimize_instrument_sa_ex`) | Primäre melodische 1V-Suche. Bei `enable_48k_polish != 0 && sr >= 44100`: 2×-Butterworth-Downsampling der Referenzen (`half_sr = sr/2`), 1V-Top-6-Suche bei `half_sr`, 48-kHz-Rescore (Rayon) + `focused_48k_coord_polish`. |
| `chipforge_eval_filter_grid` | `autotune::eval_filter_grid_parallel` | Bewertet eine Liste von `FilterSpec`-Kandidaten parallel gegen 1 oder `num_samples` Genome. |
| `chipforge_refine_instrument_variants_ex` | `autotune::refine_instrument_variants_ex` | Co-Tuning ab `dry_winner`: Phase 4a (`Filtered1v`, 171-Pt-Filter-Grid + Polish + Compass + Joint-SA), Phase 4b Track A (2V RingMod/Hard-Sync) & Track B (2V/3V Detuned Ensemble). |
| `chipforge_refine_cross_sid_variants_ex` | `autotune::refine_cross_sid_variants_ex` | Multi-Chip-Residual-Layering ab `(base_g1, base_f1)` für `CrossSid2v` (Stages A/B) und `CrossSid3v` (Stage C) mit unabhängigen Filtern, `detune_cents` und `$D418`-`layer_vol` (`1..15`). |
| `chipforge_optimize_melodic_same_chip_ex` | `autotune::optimize_melodic_same_chip_ex` | Unabhängige Single-SID-`SameChip2v`/`SameChip3v`-Optimierung mit gemeinsamem `$D417`-Filter-Routing ausgehend von `CrossSidVariantsResult`. |
| `chipforge_refine_legato_retrigger` | `autotune::refine_legato_retrigger` | Prüft 3-Noten-Sequenzen auf Legato-Tauglichkeit (No-HR `0x81`/`0x82` mit LFSR-sicherem `D <= R <= A` vs. HR `0x02`). |
| `chipforge_optimize_drum_ex` | `drums::optimize_drum_patch_ex` | 1V-Percussion-Suche (Stages 1–6; `enable_filter = 0` für Dry-1V, `1` für Filtered-1V). |
| `chipforge_optimize_drum_2sid_ex` | `drums::optimize_drum_cross_sid_2v` | Optimiert 1V-Drum inkl. Filter-Grid und sucht danach Layer 2 (`Vol2`, `Detune2Cents`) auf dem gemischten 2-SID-Signal (`Drum2SidResult`, 336 B). |
| `chipforge_optimize_drum_same_chip_2v_ex` | `drums::optimize_drum_same_chip_2v` | Optimiert Single-SID-2V-Drum mit gemeinsamem `$D417`-Filter und beiden Routing-Richtungen auf Basis von `Drum2SidResult`. |
| `chipforge_optimize_drum_3sid_ex` | `drums::optimize_drum_cross_sid_3v` | Ergänzt einen 3. Cross-SID-Layer auf Basis von `Drum2SidResult` (`Drum3SidResult`). |
| `chipforge_eval_drum_loss_ex` | `drums::eval_drum_cross_sid_loss` | Bewertet 1- bis 3-Layer-Drum-Tiers über den Dual-Gate-Drum-Loss (`drums.rs`). |
| `chipforge_eval_cross_sid_loss_ex` | `autotune::eval_single_genome_ex` (1 Layer) / `render_cross_sid_mix` + `compute_patch_loss` (2–3 Layer) | Bewertet beliebige melodische Tiers (1V, SameChip, Cross-SID 2V/3V); genutzt u. a. für `Reevaluate`, Alias-Checks und `CrossEvalMatrix`. |
| `chipforge_render_sf2_probe_vel` | `sf2_synth::render_sf2_probe_with_vel` (Fallback: `render_fallback_probe`) | Rendert SF2-Referenz-WAVs mit expliziter MIDI-Velocity (`1..127`), Peak-Normalisierung auf `0.85` (`peak > 1e-5`); Reverb/Chorus deaktiviert. |

*Weitere Hilfs-Exporte:* `chipforge_dsp_version` (aktuell `1`), `chipforge_cuda_available`, `chipforge_set_worker_slot`, `chipforge_get_worker_subprogress`, `chipforge_synth_genome`, `chipforge_eval_loss`, `chipforge_eval_loss_ex`, `chipforge_render_cross_sid_note[_stereo]`, `chipforge_render_sf2_probe`.

---

## 3. Datenmodell, Zeitraster & akustische Signal-Parameter

### 3.1 Patch- & Bank-Strukturen (`SidGenome`, `FilterSpec`, `SidFontCell`)

* **`SidGenome` (`NativeSidGenome`, 108 Bytes):**
  * **Hüllkurve & Gate:** `ad`, `sr`, `gatetimer`, `firstwave`, `role_ch`
  * **Vibrato:** `has_vib`, `vib_delay`, `vib_cmp`, `vib_shift`
  * **Wavetable (`wt_len` <= 16, optional `wt_loop` >= 0):** Paare `(wt_wave[i], wt_note[i])`:
    * `0x10..0xEF`: SID-Wellenform (`0x11` Tri, `0x21` Saw, `0x41` Pulse, `0x81` Noise, Kombinationen; Bit 0 = Gate, Bit 1 = Sync, Bit 2 = RingMod) + Note (`0x00..0x7F` relativer Halbton-Offset, `0x80..0xDF` absolute MIDI-Note, `0x80` = unverändert)
    * `0x01..0x0F` (mit `0x80`): Frame-Delay (`N` Ticks)
    * `0xF1` / `0xF2`: Portamento Up / Down (`wt_note` = Geschwindigkeit, `0xF1/0x00` = Stop)
    * `0xF5` / `0xF6`: Mid-Note `SETAD` / `SETSR` (Sustain-Absenkung)
  * **Pulstabelle:** `pt_init`, `pt_att_ticks`, `pt_att_delta`, `pt_lfo_ticks`, `pt_lfo_speed` sowie optional 16-zeilige GT2-Pulstabelle (`pt_len`, `pt_loop`, `pt_l[16]`, `pt_r[16]`)
  * **RingMod / Sync:** `ring_mod_ratio`, `mod_ratio_end`, `mod_sweep_ticks`, `max_gate_sec`, `dur_rows`
* **`FilterSpec` (`NativeFilterSpec`, 49 Bytes):** `filt_enabled`, `filt_mode` (`LP`/`BP`/`HP`-Bits `0x90..0xF0`), `filt_cutoff`, `filt_res`, `filt_voice_mask`, dynamische Filter-Hüllkurve (`filt_env_start`, `filt_env_ticks`, `filt_env_step`, `filt_env_delta`), Filter-LFO (`filt_lfo_ticks`, `filt_lfo_speed`), Stage-2-Übergang (`filt_stage2_delay`, `filt_stage2_mode`, `filt_stage2_cutoff`, `filt_stage2_res_mask`) und optional 16-zeilige GT2-Filtertabelle (`ft_len`, `ft_loop`, `ft_l[16]`, `ft_r[16]`).
* **`SidFontCell` & Tiers:** Eine Zelle (`register/duration/velocity/articulation`) speichert Pareto-nicht-dominierte `SidFontTier`-Varianten (in aufsteigender Kostenreihenfolge: `minimal`, `compact`, `dry_1v`, `filtered_1v`, `same_chip_2v`, `same_chip_3v`, `cross_sid_2v`, `cross_sid_3v`, sowie migrierte `cross_sid_4v`/`6v`) inkl. `Loss`, `Voices`, `TableCost`, `LoudnessDb`, `SpecDeltaDb`, `SpecCorr2D`, `Origin` (`native`/`inherited`/`inherited_polished`) und optionaler `CrossEvalMatrix`. Aktuelle Loss-Version: `SidFontBuilderService.CurrentLossVersion = "v8.3"`.

### 3.2 Takt-, Frame- & Hard-Restart-Konstanten (`resid_fp.rs`, `sid_model.rs`)

| Parameter | Exakter Wert / Formel | Quelle |
| --- | --- | --- |
| PAL SID-Takt (`PAL_CLOCK_HZ`) | `985_248.4 Hz` | `resid_fp.rs:16` |
| Frequenzregister-Skalierung (`PAL_SID_FREQ_SCALE`) | `985_248.4 / 16_777_216.0 ≈ 0.058725858 Hz/LSB` | `sid_model.rs:9` |
| Filter-Halbtakt | `PAL_CLOCK_HZ * 0.5 = 492_624.2 Hz` | `resid_fp.rs:1110`, `sid_model.rs:734` |
| PAL-Frame-Rate (`PAL_FPS`) | `985_248.0 / 19_656.0 ≈ 50.124542 Hz` | `sid_model.rs:10` |
| Physischer Hard-Restart (`gt_hr`) | `ceil(0.034 * eff_fps).clamp(2, 0x3F)` (~34 ms Pre-Gate) | `sid_model.rs:240–246` |
| Physischer No-HR-Timer (`gt_nohr`) | `0x80 \| min(gt_hr, 0x0F)` | `sid_model.rs:244` |

**Multispeed-Zeitraster (`samples_per_frame = max(16, round(sr / eff_fps))`):**

| Multispeed | `eff_fps` (Hz) | `gt_hr` | `gt_nohr` | `spf @ 22050 Hz` | `spf @ 24000 Hz` | `spf @ 44100 Hz` | `spf @ 48000 Hz` |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `0x` (`0.5×`) | `25.062` | `0x02` (2) | `0x82` | `880` | `958` | `1760` | `1915` |
| `1x` | `50.125` | `0x02` (2) | `0x82` | `440` | `479` | `880` | `958` |
| `2x` | `100.249` | `0x04` (4) | `0x84` | `220` | `239` | `440` | `479` |
| `4x` | `200.498` | `0x07` (7) | `0x87` | `110` | `120` | `220` | `239` |

*(Hinweis: `FastGt2SidRenderer::new` unterstützt `multispeed` in `0..16`, während `SidFontBuilderService` und `SidFontBuildCommand` strikt auf `1 | 2 | 4` validieren.)*

### 3.3 Abtastraten & 4×-Anti-Aliasing-Dezimierung

* **`Fast` / `Normal`:** `SampleRateHint = 22050 Hz` (`Enable48kPolish = 0`).
* **`Thorough` / `Exhaustive`:** `SampleRateHint = 48000 Hz`, `EnableAaDecimation = 1`, `Enable48kPolish = 1`.
  * In `chipforge_optimize_instrument_ex` werden die 48-kHz-Referenzen per `downsample_2x_butterworth` (4.-Ordnung-Butterworth-LP bei `min(0.43 * 24000, 18500) = 10320 Hz`, `Q1 = 0.54119610`, `Q2 = 1.30656296`) auf **`24000 Hz`** dezimiert. Die eigentliche 1V-Dry-Suche (`optimize_instrument_sa_top_k`) läuft bei `24000 Hz` ohne 4×-AA (`search_aa_decimation = false`). Erst das finale Top-6-Rescore und `focused_48k_coord_polish` laufen bei `48000 Hz` mit 4×-Oversampling + Butterworth-LP4-Dezimierung (`fc = min(0.43 * sr, 18500 Hz) = 18500 Hz`, `fs = 4 * sr = 192 kHz`).
  * **Drums (`drums.rs`):** 4×-AA-Dezimierung wird automatisch aktiviert, sobald `sample_rate >= 44100`.

### 3.4 Matrix-Achsen, Dauern & Zellen-Volumina

* **Melodische Programme:** 128 GM-Programme (`0..127`)
* **Percussion:** 47 GM-Drum-Noten (`35..81`), jeweils `0.14 s` Gate / `0.32 s` Probe (`VelocityDyn = 1.0`, SF2 Default-Velocity `100`)
* **Register (je 3 Probe-Pitches):**
  * `low`: `[36, 43, 48]`
  * `mid`: `[55, 60, 67]`
  * `high`: `[72, 79, 84]`
* **Dauern (`SidFontDurationSpecs`, es gibt keine `"mid"`-Dauer — `"mid"` ist ausschließlich Register und Velocity):**

| Dauer | Gate (`GateSec`) | SF2-Probe (`Gate + 0.25 s`) | SID-Render (`Gate + 0.45 s`) | Hinweis |
| --- | --- | --- | --- | --- |
| `short` | `0.18 s` | `0.43 s` | `0.63 s` | Release-Tail auf SID ist 0,20 s länger als SF2-Probe |
| `long` | `1.00 s` | `1.25 s` | `1.45 s` | Anchor-Dauer für Register-Warm-Starts |
| `sustained` | `2.40 s` | `2.65 s` | `2.85 s` | Nur nativ, wenn `ComputeSustainRatio >= 0.25` (sonst `percussive_decay`-Alias auf `long`) |

* **Velocities:** `soft` (MIDI `48`, `VelDyn = 0.40`), `mid` (MIDI `96`, `VelDyn = 0.80`), `hard` (MIDI `127`, `VelDyn = 1.00`)
* **Artikulationen:** `retrigger` (Standard), optional `legato` (`--legato` / `IncludeLegato`)
* **Zellen-Gesamtzahlen:**
  * Pro melodischem Programm: **6** Zellen im Standard-Scope (`3 Reg × 2 Dur [short, long] × 1 Vel [mid]`), **27** Zellen im Voll-Scope (`3 × 3 × 3`), **54** Zellen mit `legato`.
  * Komplette GM-Bank (`128` Melodie + `47` Drums): **815** Work-Items im Standard-Scope (`128 × 6 + 47`), **3.503** Work-Items im Voll-Scope (`128 × 27 + 47`).
* **Reale Kompaktierungs-Statistiken der ausgelieferten Banken (`sidfonts/`):**
  * `Default_GM_8580_1x.sidfont`: 175 Entries, **324** native Zellen, **714** Tiers, **98** Aliase
  * `Default_GM_8580_2x.sidfont`: 175 Entries, **324** native Zellen, **698** Tiers, **98** Aliase
  * `Default_GM_8580_4x.sidfont`: 175 Entries, **441** native Zellen, **1.178** Tiers, **129** Aliase

---

## 4. Modi, Effort-Presets & C#-Orchestrierung

### 4.1 Betriebsmodi über Core, CLI und GUI

| Modus | Core-Optionen (`SidFontBuildOptions`) | CLI (`ChipForge.Tools` / `ChipForge.Cli`) | GUI (`ForgeViewModel`) | Verhalten |
| --- | --- | --- | --- | --- |
| **Build** | `Improve=false`, `Reevaluate=false`, `AutoTrainer=false` (`Resume=true` optional) | `sidfont-build --out ... [--resume]` | `IsBuildMode` (Standard; `Resume=File.Exists(outPath)`) | Baut fehlende Zellen neu; wendet Alias-Shortcuts an. |
| **Improve** | `Improve=true`, `Resume=true`, optional `ImproveAbove`, `DeviationMin`, `MaxRestarts` | `sidfont-build --improve [--improve-above X] [--max-restarts N]` | `IsImproveMode` (`ImproveAboveText="0.30"`, `MaxRestarts=24`) | Re-optimiert bestehende Zellen (SplitMix64-Restart-Seeds) mit Bestandsschutz per Pareto-Merge. |
| **Auto-Trainer** | `AutoTrainer=true`, `Improve=true`, `Resume=true` | *(nicht in CLI exponiert)* | `IsAutoTrainerMode` | Dauerhafter Priority-Pool über alle gefilterten Melodie- & Drum-Zellen mit Eskalationsstufen bis Stopp/Zeitlimit. |
| **Multi-Voice Pass** | `OnlyMultiVoiceCandidates=true`, `SameChipMultiVoice=true`, `Improve=true` | `sidfont-build --mv-only --same-chip-mv --improve` | `IsMultiVoiceMode` | Überspringt 1V-Suche bei bestehendem Warm-Seed; überspringt Zellen mit `exBest < 0.22` oder vorhandenem `SameChip2v`/`3v`. |
| **Reevaluate** | `Reevaluate=true`, `Resume=true` | `sidfont-build --reevaluate` | `IsReevaluateMode` | Bewertet alle vorhandenen Tiers (und Aliase + `CrossEvalMatrix`) gegen die aktuelle Loss-Version neu, ohne neue Suche. |
| **Cascade Sync / Backport** | `SidFontCascadeSync.SyncFromLowerMultispeed` / `SyncFromHigherMultispeed` | `sidfont-sync` (`1x→2x/4x`) / `ChipForge.Cli sidfont-backport` (`4x→2x/1x`) | Sync-Aktion in `ForgeViewModel` | Importiert & tick-skaliert Tiers zwischen Multispeed-Stufen mit optionaler Neubewertung (`CreateCascadeReevaluator`). |

### 4.2 Effort-Presets (`AutotuneEffort.cs` / `SearchOptionsPresets`)

| Parameter | `Fast` | `Normal` | `Thorough` | `Exhaustive` |
| --- | --- | --- | --- | --- |
| `Iterations` | `140` | `400` | `1200` | `4000` |
| `SampleRateHint` (Hz) | `22050` | `22050` | `48000` | `48000` |
| `Population` | `1` | `8` | `16` | `16` |
| `Restarts` (Preset) | `3` | `3` | `4` | `6` |
| `ParallelRestarts` | `0` | `0` | `1` | `1` |
| `MaxWtRows` | `5` | `5` | `8` | `16` |
| `SweepCountsInBudget` | `1` | `0` | `0` | `0` |
| `WildcardPct` | `0` | `10` | `15` | `20` |
| `PolishPct` | `25` | `25` | `25` | `25` |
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

### 4.3 Default-Unterschiede (Core vs. CLI vs. GUI) & Fallstricke

| Option | Core (`SidFontBuildOptions`) | CLI (`SidFontBuildCommand`) | GUI (`ForgeViewModel`) |
| --- | --- | --- | --- |
| `Effort` | `Thorough` | `Normal` | `Thorough` (`EffortIndex = 2`) |
| `Restarts` | `12` | `1` | `12` (Auswahl `1..64`, beim Bau auf `1..128` geclampt) |
| `IncludeDrums` | `false` | `true` (`--drums all`) | `true` |
| `CrossSid` / `Compact` | `true` / `true` | `false` / `false` (Opt-in-Flags) | `true` / `true` |
| `SameChipMultiVoice` | `false` | `false` | `false` (`true` im MV-Modus) |
| `Workers` | `4` | `1` | `2` (Auswahl `"1".."4"`, `"Auto"`) |
| `IntraThreads` / Mode | `IntraThreads = 1`, Mode `null` | `IntraThreadsMode = "auto"` | `IntraThreads = 1`, Mode `null` |
| `MaxRestarts` | `0` (unbegrenzt) | `0` | `24` (nur im `Improve`-Modus aktiv) |

* **`Restarts`-Clamp in `ProcessMelodicItem` (`SidFontBuilderService.cs:1485–1489`):** Ist `options.Restarts > 1`, überschreibt C# `searchOpts.Restarts = (byte)Math.Clamp(restarts, 1, 24)` und setzt `ParallelRestarts = 1`. GUI-Werte `32`, `48`, `64` werden daher für melodische Zellen effektiv auf **24** gedeckelt (für Drums skaliert `drumPasses` dagegen ungedeckelt in `drumIters`, während `outerDrumPasses` auf `1..3` begrenzt ist).
* **`SeedMode`-Fallback (`SidFontBuilderService.cs:566–580`):** Ist `SeedMode` `"best"` oder `"both"`, aber keine `coverage_matrix.csv` auffindbar (und `RequireCoverageCsv == false`), fällt `effectiveSeedMode` stillschweigend auf `"mapped"` zurück.
* **Bekannter GUI-`3×`-Multispeed-Bug (`ForgeViewModel.cs:239, 1017`):** `MultispeedOptions` listet `["1×", "2×", "3×", "4×"]` und berechnet `Multispeed = MultispeedIndex + 1`. Wählt ein Nutzer `"3×"` (`Index 2`), wird `Multispeed = 3` übergeben, woraufhin `SidFontBuilderService.RunCore` (`L535`) sofort eine `ArgumentException("Invalid Multispeed '3'. Expected 1|2|4.")` wirft.

### 4.4 Parallele Worker-Architektur & SF2-Caching

* **Explizite `Task.Run`-Worker-Pools:** `SidFontBuilderService` nutzt keine `Parallel.ForEach`-Schleifen, sondern explizite `Task.Run`-Pools mit `workerId` (`0..workerCount-1`) zur Bindung an `chipforge_set_worker_slot(workerId)`:
  1. **Melodischer Wellen-Scheduler:** Im Nicht-Auto-Trainer-Lauf holt jeder Worker unter `schedLock` das nächste verfügbare Item nach `GetItemPriority` (blockiert per `Monitor.Wait`, wenn nur abhängige Zellen übrig sind).
  2. **Drums nach Melodie:** Nach `Task.WaitAll(workerTasks)` startet der separate Drum-Worker-Pool.
  3. **Auto-Trainer:** Vereinheitlichter Pool für Melodie und Drums über `AutoTrainerJob`-Liste mit `InFlight`-Markierung.
  4. **Reevaluate:** Sortiert Items per LPT (*Longest Processing Time first*, absteigend nach Tier-/Layer-Gewicht) und arbeitet sie parallel ab.
* **Dynamische Worker (`DynamicWorkers` / `"Auto"` in `ForgeViewModel.OnTelemetrySampled`):** Startet mit `2` Workern, sammelt ein gleitendes Fenster von bis zu 10 Samples (Mindestfenster 6 Samples, Cooldown **12 s** zwischen Skalierungsschritten).
  * *Scale-Up (`+1`, bis `min(clamp(ProcessorCount, 4, hasGpu ? 8 : 16), remaining)`):* alle aktiven Worker ausgelastet (`activeBusy >= Workers`), `avgCpu < 70 %`, und (falls GPU vorhanden) `avgGpu < 72 %` sowie aktueller `GpuPercent < 85 %`.
  * *Scale-Down (`-1`, min `1`):* `avgCpu > 90 %` oder `avgGpu > 92 %` oder `GpuTempC > 84 °C`.
  * Überschüssige Worker pausieren vor dem nächsten Item in `WaitForDynamicWorkerGate`.
* **`ResolveIntraThreads` (`SidFontBuilderService.cs:3760–3775`):** Steuert `SearchOptions.max_inner_threads` (`0` = globales Rayon-Work-Stealing aktiv; `1` = seriell im Worker-Thread). Bei `IntraThreadsMode == "auto"` wird `1` gewählt, sobald `pendingCount > cpuCount && workers >= max(2, cpuCount * 3 / 4)`, sonst `0`.
* **`SF2_CACHE` & Doppel-Render-Quirk:** `sf2_synth.rs` parst jede `.sf2`-Datei nur einmal in `SF2_CACHE` (kanonischer Pfad → `Arc<SoundFont>`), erzeugt aber pro Probe einen neuen `rustysynth::Synthesizer`. In `SidFontBuilderService.RenderSf2Probe` (`L3820–3845`) wird zunächst ein `buf` der geschätzten Größe `estCap` angelegt, dann `chipforge_render_sf2_probe_vel(..., null, 0)` zur Längenabfrage aufgerufen — was in `lib.rs:1640–1658` die **gesamte SF2-Synthese komplett rendert und verwirft** — und unmittelbar danach ein **zweites Mal** mit `pBuf` gerendert, um die Samples tatsächlich zu kopieren.

---

## 5. Melodie-Optimierung im Detail (`ProcessMelodicItem` & `autotune.rs`)

```mermaid
flowchart TD
    Start["ProcessMelodicItem (reg/dur/vel)"] --> Probe["RenderSf2Probe (3 Pitches) + Alias-Pruefungen"]
    Probe -->|Alias getroffen| SaveAlias["Alias speichern & Ende"]
    Probe -->|Nativ / forceNative| MVCheck{"OnlyMultiVoiceCandidates & (loss<0.22 oder MV da)?"}
    MVCheck -->|Ja| Skip["Skip (mv_not_needed)"]
    MVCheck -->|Nein| Branch1V{"1V-Dry-Pfad"}
    Branch1V -->|onlyMv + warmSeed| Reuse1V["Bestehendes 1V uebernehmen"]
    Branch1V -->|neighborSeed cos>=0.992| NbOpt["OptimizeInstrumentEx (1 Restart, iters/4)"]
    Branch1V -->|Standard| StaticSeeds["OptimizeInstrumentEx (1..2 statische Seeds)"]
    StaticSeeds --> WarmComp["Warm-Start-Konkurrenz (Dry + ggf. Filtered @ volle iters/Restarts)"]
    NbOpt --> Backflow
    WarmComp --> Backflow["Layer-2/3 -> 1V Seed-Backflow (1..4 Calls @ 1 Restart)"]
    Reuse1V --> Variants
    Backflow --> DryComp["Optional Compact/Minimal Dry (MaxWtRows=2/4, 1 Restart)"]
    DryComp --> Variants{"SameChipMultiVoice?"}
    Variants -->|Ja| RefVar["RefineInstrumentVariantsEx (48 kHz: 171-Pt FilterGrid, RM/Sync, 2V/3V Detune)"]
    Variants -->|Nein & kein WarmFilt| FastLP["Fallback LP-Filter OptimizeInstrumentEx (1 Restart)"]
    Variants -->|Nein & WarmFilt| FiltComp
    RefVar --> FiltComp["Optional Compact/Minimal Filtered (MaxWtRows=2/4)"]
    FastLP --> FiltComp
    FiltComp --> Cross{"CrossSid aktiv?"}
    Cross -->|Ja| RefCross["RefineCrossSidVariantsEx (48 kHz: Stages A/B 2V + Stage C 3V)"]
    Cross -->|Nein| PostPareto
    RefCross --> SameChip{"SameChipMultiVoice & Cross2V/3V?"}
    SameChip -->|Ja| MelSC["chipforge_optimize_melodic_same_chip_ex (CPU 48 kHz 4x AA)"]
    SameChip -->|Nein| PostPareto
    MelSC --> PostPareto["ParetoPruneTiers + Loudness/Visuals + optional Legato"]
```

### 5.1 Zell-Abhängigkeitswellen (`GetItemPriority`)

Im Normalbetrieb (`!options.AutoTrainer`) staffelt `GetItemPriority` (`SidFontBuilderService.cs:2570–2591`) die Zellen `(EntryId, reg, dur, vel)` in Wellen:

* **Priorität `0`:** `(reg, "long", "mid")` — läuft zuerst als Register-Anchor und speist spätere Warm-Starts.
* **Priorität `1`:** übrige `"mid"`-Velocity-Dauern (`"short"`, `"sustained"`), sobald `(reg, "long", "mid")` abgeschlossen ist.
* **Priorität `2`:** `"soft"` / `"hard"`-Velocities, sobald `(reg, dur, "mid")` (und falls diese nicht im Lauf ist, `(reg, "long", "mid")`) fertig ist.
* **Priorität `3`:** Fallback für `(reg, "short", "mid")`, solange `(reg, "long", "mid")` noch läuft (verhindert Worker-Leerlauf bei wenigen Instrumenten).
* **Blockiert (`-1`):** `(reg, "sustained", "mid")` vor Abschluss von `long/mid`, sowie `"soft"`/`"hard"` vor Abschluss ihrer `"mid"`-Referenz.

### 5.2 Referenz-Probing, Alias-Shortcuts & MV-Only-Skip

Pro Zelle rendert `ProcessMelodicItem` 3 SF2-Pitches des Registers (`totalSec = GateSec + 0.25 s`). In Rust schneidet `trim_preroll_silence` digitalen Vorlauf ab (`enable_onset_align = 1`) und passt `effective_gate` an.

Sofern `forceNative` nicht aktiv ist (`ForceNative`, `Nur Δ >` oder Auto-Trainer `Alias-Break` / `Kaltstart`), prüfen drei Shortcuts vor der Suche auf Aliase:

1. **`percussive_decay` (`sustained`):** Eine 1-s-SF2-Probe am Mitten-Pitch misst `ComputeSustainRatio` (`RMS(0.85..1.05 s) / Peak(0..0.30 s)`). Unter `SustainedMinRatio = 0.25` wird `sustained` auf `long` gealiast (`EvalLoss`, `DeltaLoss = rawEval - longBestLoss`).
2. **`velocity_invariant` (`soft`/`hard`):** `AreVelocityTimbresEquivalent` vergleicht 24-Band-ERB-Mittelwerte (in dB) und 64-Punkt-RMS-Korrelation gegen `mid`. Bei `meanErbDbDiff < 1.0 dB && envCorrelation >= 0.96` entsteht ein Velocity-Alias.
3. **`cross_cell_invariant`:** Bei Neubau (`!improve && ExistingCell == null`) wird geprüft, ob ein bereits gelöster Anchor desselben Instruments die Zielzelle mit `DeltaLoss <= 0.04` und `EvalLoss <= 0.35` trifft.

Bei aktivem `forceNative` entfallen diese Shortcuts; ein bestehender Alias wird am Ende jedoch nur ersetzt, falls `prunedBestLoss < oldAliasLoss - 1e-4f`. Im Modus `OnlyMultiVoiceCandidates` werden bestehende Zellen mit `exBest < 0.22f` oder bereits vorhandenem `SameChip2v`/`SameChip3v` sofort mit `mv_not_needed` übersprungen.

### 5.3 Native Aufruf-Kaskade pro melodischer Zelle (`ProcessMelodicItem`)

| Schritt | Bedingung | Native FFI-Aufruf(e) | Budget / Parameter |
| --- | --- | --- | --- |
| **1. Primär 1V Dry** | Branch A: `onlyMv && warmSeed` | — (Reuse) | Übernimmt `existingWarm.Genome` |
| | Branch B: `neighborSeed` (`cos >= 0.992`, ohne `warmSeed`) | 1× `OptimizeInstrumentEx` | `Restarts=1`, `iters = clamp(iters/4, 150, 600)` |
| | Branch C: Standard | 1–2× `OptimizeInstrumentEx` | `item.SeedCandidates` (Top 2), **volle** `iters` & `Restarts` |
| **2. Warm-Start-Konkurrenz** | `warmSeed != null && !onlyMv && neighborSeed == null` | 1× Dry + (falls Filter aktiv) 1× Filtered `OptimizeInstrumentEx` | **Volle** `iters` & `Restarts` (`SelectCrossCellSeed`) |
| **3. Layer-2/3 → 1V Backflow** | `!onlyMv && ExistingCell` hat 2V/3V-Tier | 1–4× `OptimizeInstrumentEx` (je Layer `li >= 1`: Dry + ggf. Filtered) | `Restarts=1`, `iters = clamp(iters/2, 120, 500)` |
| **4. Dry Minimal/Compact** | `Compact && !onlyMv && dryCost.WtRows > 2` (bzw. `> 4`) | bis zu 2× `OptimizeInstrumentEx` | `MaxWtRows=2` (`iters/10`, 60–200) / `MaxWtRows=4` (`iters/8`, 80–240), `Restarts=1` |
| **5. Filter / SameChip** | `Effort != Fast && SameChipMultiVoice` | 1× `RefineInstrumentVariantsEx` | 48 kHz (Thorough/Exhaustive) |
| | `Effort != Fast && !SameChipMultiVoice && warmFilteredTier == null` | 1× Fallback-LP `OptimizeInstrumentEx` (`LP 0x10`, Cutoff `0x50`, Res `3`) | `Restarts=1`, `iters = clamp(iters/3, 120, 600)` |
| **6. Filtered Minimal/Compact** | `Compact && !onlyMv && winner1vF.FiltEnabled != 0` | bis zu 2× `OptimizeInstrumentEx` | `MaxWtRows=2/4`, `Restarts=1` |
| **7. Cross-SID 2V/3V** | `CrossSid` | 1× `RefineCrossSidVariantsEx` | 48 kHz (Thorough/Exhaustive) |
| **8. Single-SID SameChip** | `CrossSid && SameChipMultiVoice && (HasCross2v \|\| HasCross3v)` | 1× `chipforge_optimize_melodic_same_chip_ex` | CPU 48 kHz 4× AA |
| **9. Post-Pareto & Legato** | Immer / bei `options.Legato` | Loudness/Visuals-Renders + 1× `chipforge_refine_legato_retrigger` | `ParetoPruneTiers`, optional `legato_identical`-Alias |

**Summe pro Zelle:** Bis zu **6** `OptimizeInstrumentEx`-Aufrufe bei Anchor-Zellen (ohne `warmSeed`/`ExistingCell`) und bis zu **12** `OptimizeInstrumentEx`-Aufrufe bei Nicht-Anchor-/`Improve`-Zellen mit bestehendem 2V/3V-Tier und `Compact=true` — zuzüglich der Multi-Voice-Refiner.

### 5.4 `optimize_instrument_sa_top_k` (1V-Dry-Suche)

Bei `enable_48k_polish = 1` (`Thorough`/`Exhaustive`) läuft diese Funktion bei **`24000 Hz`** mit `search_aa_decimation = false`:

1. **Seed-Evaluation (CPU):** Bewertet das übergebene `seed_genome`.
2. **CoarseSweep + Wildcards + Analytische Seeds:**
   * `generate_analytical_seeds` leitet Attack-Nibble, Sustain-Nibble, PW-Kamm und Wellenform-Profil direkt aus den `AudioFeatures` ab.
   * `generate_coarse_sweep_candidates_ex` spannt ein Gitter über Wellenformen (`0x11`, `0x21`, `0x41`, `0x51`, `0x61`, `0x81`), PW-/PW-LFO-Archetypen, ADSR-Archetypen, kontinuierliche `0xF1`/`0xF2`-Glides sowie (bei `enable_wave_alternation != 0`) Oktav-/Quint-Shimmer (`+12`, `+7`) und `0x15`-RingMod-Seeds.
   * Zusammen mit zufälligen Wildcards (`WildcardPct`) entstehen **~95–175 eindeutige Genome** (= **285–525 Noten-Jobs** bei 3 Pitches), die in **1 CUDA-Microbatch-Launch** (oder CPU-Rayon) bewertet werden.
3. **Lockstep-CUDA-SA (`run_sa_restarts_lockstep_cuda`) & 3-Stufen-Successive-Halving-Funnel:**
   * Bei `n_r >= 6` Restarts halbiert der Funnel das aktive Restart-Feld in drei Stufen:
     * **FunnelS1 (`0 .. steps/4`):** alle `n_r` Restarts aktiv.
     * **FunnelS2 (`steps/4 .. 3*steps/5`):** behält `ceil(n_r / 2)` beste Restarts.
     * **FunnelS3 (`3*steps/5 .. steps`):** behält `max(2, ceil(n_r / 4))` beste Restarts.
   * Zusätzliche Abbruchkriterien: Konvergenz-Pruning (duplizierte Best-Genome) und Plateau-Early-Exit.
   * **Dynamisches Batching (`cuda_sa_batch_params`):** Wählt die Anzahl Lookahead-Schritte pro GPU-Roundtrip so, dass pro Launch **`CHIPFORGE_CUDA_SA_TARGET = 1024` Noten** anvisiert werden; erzeugt pro Step Kandidaten inklusive 2-Hop-Mutationen (`sub_op` u. a. `11` Loop-Arp, `12` Mid-Note `0xF5`/`0xF6`, `13` `0xF1`/`0xF2` Scoop/Glide, `14` Gate-Off/Re-Trigger).
   * **Konkrete Budgets (3 Pitches, `Population = 16`):**
     * *Thorough (`iters=1200`, `n_r=4`):* ~**45** GPU-Roundtrips / ~**43,2k** Noten-Auswertungen.
     * *Thorough (`iters=1200`, `n_r=12`):* ~**42** GPU-Roundtrips / ~**45,5k** Noten-Auswertungen (Funnel beschneidet früh).
     * *Exhaustive (`iters=4000`, `n_r=12`):* ~**141** GPU-Roundtrips / ~**147k** Noten-Auswertungen.
   * Bei `n_r == 1` (z. B. Compact/Backflow/Neighbor) läuft `run_sa_restart` mit **512-Noten-Zielbatch**.
4. **LocalPolish:** 96 Nachbar-Genome (= **288 Noten/Launch**) je Runde über 3 bis 50 (Exhaustive: bis 167) Roundtrips.
5. **Coordinate-Descent-Polish (`coordinate_descent_polish`):** 2 Durchläufe über ADSR + Onset (CPU), Pulse-Achsen (coalesced GPU) und Vibrato-Achsen (coalesced GPU) — gesamt ~**100–190 Genome** in **10–18 kleinen GPU-Launches**.
6. **Adaptive Rescue Restarts (`loss > 0.40 && restarts >= 2`):** Startet 3 zusätzliche SA-Restarts + einen zweiten `coordinate_descent_polish`-Lauf.
   * *Code-Beobachtung (`autotune.rs:3430`):* Während der reguläre `coordinate_descent_polish` (`L3204–3239`) bei `enable_48k_polish != 0` korrekt `coord_aa_decimation = false` übergibt, reicht der Rescue-Aufruf an `L3430` direkt `aa_decimation` (`true`) durch — dadurch mischt dieser Durchlauf 4×-AA-bewertete Kandidaten mit einem nicht-AA-gecachten Basis-Loss.
7. **Coarse-to-Fine Stage-2 (`use_fine_rescore`):** Top-8-Genome × 3 Pitches = **24 serielle CPU-4×-AA-Renders** zur Bewertung von `eval_fine_am_ring_penalty` (`fine_am_ring` + `erb_grid_16x24`).
8. **48-kHz-Abschluss in `lib.rs` (`enable_48k_polish != 0 && sr >= 44100`):**
   * Top-6-Rescore + Seed (= 7 Genome × 3 = **21 CPU-Rayon-Renders bei 48 kHz + 4× AA**).
   * `focused_48k_coord_polish`: 8 sequenzielle Achsen, bis zu **85 Genome / 255 Noten** bei `48000 Hz` + 4× AA.

### 5.5 `refine_instrument_variants_ex` (Filter, RingMod/Sync & Ensemble)

Läuft in `Thorough`/`Exhaustive` direkt bei **`48000 Hz`** (ohne 24-kHz-Vorstufe, mit `aa_decim = false` in den Screening-Schleifen):

* **Phase 4a (`Filtered1v`):**
  * 171-Punkt-Preferred-Filter-Grid × 6–7 Basis-Genome = **3.078–3.591 Noten-Jobs** (Dry-Buffer gecacht, **1 CUDA-Filter-Launch** via `apply_filter_grid_batch_ex`).
  * `polish_filtered_pair`: 2–3 Filter-Batches + Genom-Batches.
  * `compass_guided_polish_1v`: bis zu 2 Runden Differenz-Spektrogramm-Steuerung.
  * Joint-`(G+F)`-SA: `64 + 40 = 104` Schritte (**seriell auf CPU**).
* **Phase 4b Track A (RingMod / Hard-Sync `0x15`/`0x55`/`0x13`/`0x53`):**
  * `rm_screen`: **2.880–5.760 Genome**, jeweils **zweimal** bewertet (Dry + Gefiltert) = bis zu **34.560 Noten-Auswertungen**.
  * Top-6 × 171-Pt-Filter-Grid = **3.078 Noten** (Dry-gecacht).
  * `rm_refined_cands`: ~**588–1.212** `(G, F)`-Paare, gefolgt von Polish + Compass.
* **Phase 4b Track B (2V/3V Detuned Ensemble):** `voices_mode = 2/3` (feste Verstimmung `1.0028` / `0.9975`), **100 % CPU**.

### 5.6 `refine_cross_sid_variants_ex` (Multi-Chip 2V & 3V)

Läuft ebenfalls bei voller Ziel-Abtastrate (`48000 Hz` in `Thorough`/`Exhaustive`, `aa_decim = false` im Screening):

* **Kandidaten-Bibliothek:**
  * Rolle A1 (Body/Harmonics): `27 × 10 × 5`
  * Rolle A2 (Sub/Oktav): `6 × 8 × 5`
  * Rolle B (Transient/Chiff/Noise): `48 × 11 × 5`
  * Rolle C (Air/Metallic/RM): `24 × 7 × 4`
  * Basis-Summe: **105 Gruppen / 1.014 Tasks / 4.902 Mixe**.
  * Zuzüglich dynamischer *Blue-Island*-Defizit-Seeds (bis zu **27 Gruppen / 453 Tasks / 2.244 Mixe**) → `lib_2v` / `lib_3v` umfasst bis zu **132 Gruppen / 1.467 Tasks / 7.146 Mixe** (= **21.438 Mix+Feature-Auswertungen pro Sweep** bei 3 Pitches).
* **Stage A (Primary + Multi-Anchor 2V):**
  * Bei `restarts >= 2` werden zusätzlich 3–7 alternative Anchor-Basen getestet → **4–8 vollständige Sweeps** (**65k–124k GPU-Mix+Feature-Auswertungen**) plus **18–40 serielle** `polish_cross_sid_layer_capped`-Aufrufe.
  * *Anatomie von `polish_cross_sid_layer_capped`:* 5–6 sehr kleine GPU-Launches (direkt über den globalen CUDA-Mutex), CPU-`polish_vol` (3×), Detune-Sweep sowie CPU-Fallbacks für R/PW/Delay bei `< 16` Kandidaten.
* **Stage B (2V-Verfeinerung & Joint-SA):**
  * Alternierender L1/L2-Block-Koordinaten-Polish.
  * `build_analytical_2band_seed` (54 serielle CPU-FFTs zur Frequenzband-Trennung).
  * `joint_multi_chip_sa_lockstep_cuda::<2>`: 2 Seeds, 240 Schritte / 40 Lockstep-Iterationen (~**60 Noten/Launch**); akzeptierte Layer werden auf der CPU neu gerendert.
  * `polish_joint_layers_vol_cutoff_res::<2>`.
* **Stage C (3V-Ausbau):**
  * 1–2× `build_greedy_3v_seed` (jeweils voller `lib_3v`-Screen + 3 Polishes).
  * `build_analytical_3band_seed` (162 serielle CPU-FFTs).
  * `joint_multi_chip_sa_lockstep_cuda::<3>`: 3–4 Seeds, 360 Schritte / 60 Lockstep-Iterationen.
  * `polish_joint_layers_vol_cutoff_res::<3>`.

### 5.7 `optimize_melodic_same_chip_ex` & `refine_legato_retrigger`

* **`optimize_melodic_same_chip_ex`:** Läuft **seriell auf CPU** bei `48000 Hz` + 4× AA. Cacht die Dry-Buffer pro Stimme, prüft `$D417`-Filter-Routing-Kombinationen über `apply_shared_single_sid_filter_ex` und führt je **36 SA-Schritte** für 2V und 3V aus.
* **`refine_legato_retrigger`:** Läuft **seriell auf CPU** auf 1 Pitch bei `48000 Hz` + 4× AA mit zustandsbehafteten 3-Noten-Sequenzen (bis `4,2 s` Gesamtlänge) zum Vergleich von No-HR (`0x81`/`0x82`, LFSR-sicher `D <= R <= A`) gegen HR (`0x02`).

### 5.8 Übersicht: Multi-Fidelity, Dry/Layer-Caching & CPU- vs. CUDA-Dispatch (Melodie)

| Phase / Funktion | Abtastrate (`Thorough`/`Exh.`) | 4× AA | Caching | Backend |
| --- | --- | --- | --- | --- |
| `optimize_instrument_sa_top_k` (Coarse, Funnel-SA, LocalPolish) | `24000 Hz` | Nein | — | **CUDA** (Micro-Batcher / Lockstep) |
| `coordinate_descent_polish` (ADSR/Onset vs. Pulse/Vib) | `24000 Hz` | Nein *(Rescue L3430: Ja!)* | — | **Hybrid** (ADSR/Onset CPU, Pulse/Vib kleine GPU-Launches) |
| Stage-2 `use_fine_rescore` (Top 8) | `24000 Hz` | **Ja** | — | **CPU** (seriell, 24 Renders) |
| 48-kHz-Top-6-Rescore + `focused_48k_coord_polish` | `48000 Hz` | **Ja** | — | **CPU** (Rayon / seriell) |
| `refine_instrument_variants_ex` Phase 4a FilterGrid & RM-Screen | `48000 Hz` | Nein | Dry-PCM-Cache | **CUDA** (`apply_filter_grid` + `render_fused`) |
| `refine_instrument_variants_ex` Joint-(G+F)-SA & 2V/3V Detune | `48000 Hz` | Nein | — | **CPU** (seriell / Rayon) |
| `refine_cross_sid_variants_ex` Library-Sweeps & Joint-SA | `48000 Hz` | Nein | Fix-Layer-PCM in VRAM | **CUDA** (`render_fused` + `mix_layers` + `extract_features`) |
| `refine_cross_sid_variants_ex` Analytical 2/3-Band & `polish_vol` | `48000 Hz` | Nein | — | **CPU** (seriell) |
| `optimize_melodic_same_chip_ex` & `refine_legato_retrigger` | `48000 Hz` | **Ja** | Dry-Voice-Cache (SameChip) | **CPU** (seriell) |

---

## 6. Drum-Optimierung im Detail (`ProcessDrumItem` & `drums.rs`)

```mermaid
flowchart TD
    DStart["ProcessDrumItem (Note 35..81, 0.14s Gate / 0.32s Probe)"] --> Outer["Aeussere Schleife: pass = 0 .. outerDrumPasses-1 (1..3)"]
    Outer --> SeedSel["Seed: pass==0 -> CreateDrumSeedGenome; pass>=1 -> Sekundaer-Layer aus 2V/3V-Tier"]
    SeedSel --> Dry1V["chipforge_optimize_drum_ex (enable_filter=0, Stages 1..3/5/6, CPU)"]
    Dry1V --> HasCS{"CrossSid aktiv?"}
    HasCS -->|Nein| Filt1V["chipforge_optimize_drum_ex (enable_filter=1, Stage 4 CUDA FilterGrid, Rest CPU)"]
    HasCS -->|Ja| TwoSid["chipforge_optimize_drum_2sid_ex (1V+FilterGrid -> Cross-SID 2V, CPU)"]
    TwoSid --> SameChip2V["chipforge_optimize_drum_same_chip_2v_ex (2 Routings, $D417, CPU)"]
    SameChip2V --> NextPass{"Weitere Passes?"}
    Filt1V --> NextPass
    NextPass -->|Ja| Outer
    NextPass -->|Nein| ThreeSid{"CrossSid & bestDrum2Res.Has2sid?"}
    ThreeSid -->|Ja| Opt3V["chipforge_optimize_drum_3sid_ex (g3_pool + Path A/B SA, CPU)"]
    ThreeSid -->|Nein| Merge
    Opt3V --> Merge["Ghost-Hit-Check + Best-of Merge + ParetoPruneTiers + Visuals"]
```

### 6.1 Äußere Schleife & FFI-Aufruf-Kaskade (`ProcessDrumItem`)

Jede GM-Drum-Note (`35..81`, `0.14 s` Gate / `0.32 s` Probe) skaliert ihr Budget über:
* `drumPasses = ComputeDrumPassBudget(options.Restarts, maxRestarts, prevRestarts)`
* `outerDrumPasses = clamp((drumPasses + 3) / 4, 1, 3)`
* `drumIters = clamp(iters + max(0, drumPasses - 1) * 16, 60, 400)`

In jedem äußeren Durchlauf (`pass = 0 .. outerDrumPasses - 1`):
* **Seed-Auswahl:** `pass == 0` startet kalt mit `CreateDrumSeedGenome()`. Ab **`pass >= 1`** werden — sofern vorhanden — die Sekundär-Layer (`Layers.Skip(1)`) des besten bestehenden 2V/3V-Tiers aus `item.ExistingCell` als `seedP` getestet (`drumMvSecondarySeeds[pass - 1]`), andernfalls wieder `defaultDrumSeed`.
* **Dry 1V:** `chipforge_optimize_drum_ex(..., enable_filter = 0)`
* **Bei `CrossSid == true`:**
  1. `chipforge_optimize_drum_2sid_ex`: löst 1V (inkl. Filter-Grid) und sucht Layer 2 (`CrossSid2v`).
  2. `chipforge_optimize_drum_same_chip_2v_ex`: optimiert Single-SID `SameChip2v` auf dem 2-SID-Ergebnis.
  3. Nach der äußeren Schleife (einmalig auf dem besten `bestDrum2Res`): `chipforge_optimize_drum_3sid_ex` für `CrossSid3v`.
* **Bei `CrossSid == false`:** `chipforge_optimize_drum_ex(..., enable_filter = 1)`.
* **Gesamt:** bis zu **8–10 native FFI-Aufrufe** pro Drum-Note (`3 × 3 + 1 = 10` bei `outerDrumPasses = 3` und `CrossSid = true`). Vor `ParetoPruneTiers` werden Ghost-Hits (`DetectSecondaryGhostAttack`) annotiert, ungültige Mod-Bits in 1V/Cross-SID-Tiers bereinigt und im `Improve`-Modus alle `item.ExistingCell.Tiers` zum Bestandsschutz zurückgemischt.

### 6.2 Dual-Gate-Bewertung (`gate_long` + `gate_short`)

Drums werden gegen zwei Gate-Längen bewertet und mit `DRUM_GATE_LONG_W = 0.88` + `DRUM_GATE_SHORT_W = 0.12` gewichtet:
* **1V-Abkürzung (`drum_dual_gate_identical`, `drums.rs:1842`):** Wenn ein Patch (z. B. durch `S == 0` oder frühes Mid-WT-Gate-Off) bei `gate_long` und `gate_short` identische Wellenformen erzeugt, genügt ein einzelnes Rendering.
* **2V / SameChip / 3V:** Führen die Dual-Gate-Bewertung derzeit **bedingungslos doppelt** aus (ohne `drum_dual_gate_identical`-Abkürzung).

### 6.3 1V-Stages 1–6 (`optimize_drum_patch_internal`)

| Stage | Beschreibung | Kandidaten-Umfang | Backend |
| --- | --- | --- | --- |
| **Stage 1 (`CoarseSweep`)** | `build_drum_candidate_genomes` (Kick/Tom `0xF2`, Snare/Clap/Rimshot, Cymbal/Hi-Hat `0x81`-Shimmer & `0xE2/0xDA/0xDF`-Bright-Loop, Cowbell/Woodblock, `0xF5`/`0xF6` Two-Stage-Decay, Mid-WT Gate-Off, High-Metallic RingMod inkl. `0x81`-Strike vor `0x15`/`0x55`/`0x35`, Rising `0xF1`-Sweeps, Ratchet/Scrape-Loops) + `analyze_drum_reference_seeds` (2-ms-RMS-Knie + Spektralanalyse) | **3.552–3.642** statische Genome (davon **2.808** RM/Sync) + **2–36** analytische Seeds | **100 % CPU** (Rayon) |
| **Stage 2 (`LocalPolish`)** | Deterministische Verfeinerung (2a–2g) auf Top-2-Gewinnern aus Stage 1 | ~200–400 Auswertungen (**2e/2f seriell**) | **100 % CPU** |
| **Stage 3 (Dry SA)** | Stochastisches Boltzmann Simulated Annealing auf dem trockenen Patch | `drumIters` Schritte (`60..400`) | **CPU (seriell)** |
| **Stage 4 (`FilterGrid`)** | `screen_filter_grid_for_bases`: **20–28** Basen (Clean/RM/Analytical) × **196–209** Filter-Specs = **3.920–5.852** Paare; danach `polish_drum_filtered_pair` (**ohne Dry-Caching**) | 196–209 Filter/Launch (D2H vollständiges PCM + CPU-Feature-Extraktion) | **Einziger CUDA-Aufruf in `drums.rs`** (`apply_filter_grid_batch_ex`); Polish **CPU** |
| **Stage 5 (Adaptive Polish & Joint SA)** | R1: 96 lokale Evals; R2: 4 Oktaven × Filter-Grid; R3: 852 Swell-Kandidaten (CPU) + Top-2 Filter-Grid; R4: **4–8** SA-Restarts × **80–260** Schritte = bis zu **2.088** Joint-SA-Schritte | Bis ~3.500–4.500 Evals | **CPU** (R4 seriell; R2/R3-Grid optional CUDA) |
| **Stage 6 (`Compass`)** | `compass_guided_polish_drum`: bis zu 3 Runden à 16 FFTs (`compute_drum_diff_compass`, 8 Frames × Ref/Cand) + BFS-`BlueIsland`-Suche | ~60–180 Evals | **100 % CPU** |

### 6.4 Multi-Layer-Drum-Pipelines (alle 100 % CPU)

* **Cross-SID 2V (`optimize_drum_cross_sid_2v`):** Cacht Layer-1-PCM; bewertet Gruppen A–D (~**4.000–8.100** Mixe = **8.000–16.200** CPU-Feature-Extraktionen durch Dual-Gate); Top-2-Layer-2-Polish; AP2.5 Split-Start (512 Mixe); 2× `refine_2v_pair` (je 2 alternierende Runden + serielles Joint-SA).
* **Same-Chip 2V (`optimize_drum_same_chip_2v`):** Testet beide `$D417`-Filter-Routings (Voice 1 gefiltert / Voice 2 dry und umgekehrt) auf gecachten Dry-Buffern + 32-Step serielles SA.
* **Cross-SID 3V (`optimize_drum_cross_sid_3v`):** `g3_pool` (bis **540** Mixe), **88** serielle L3-Polish-Evals, Path A (**140** fixe serielle SA-Schritte) + Path B (**100** fixe serielle SA-Schritte).

### 6.5 Evaluierungs-Budget pro Drum-Pipeline (Richtwerte pro Aufruf)

| Pipeline | Bewertete Wellenformen (ca.) | CUDA-Abdeckung |
| --- | --- | --- |
| **1V (`optimize_drum_patch_internal`)** | **14.500 – 24.000** | Nur Stage-4-FilterGrid (und R2/R3-Grid) via `apply_filter_grid_batch_ex` (PCM-D2H, CPU-Features) |
| **Cross-SID 2V (`optimize_drum_cross_sid_2v`)** | **25.000 – 44.000** (inkl. 1V + 2V-Screening) | Nur interner 1V-Stage-4-Aufruf; gesamtes 2V-Screening/Polish **0 % CUDA** |
| **Same-Chip 2V (`optimize_drum_same_chip_2v`)** | **360 – 388** | **0 % CUDA** (100 % CPU) |
| **Cross-SID 3V (`optimize_drum_cross_sid_3v`)** | **1.300 – 1.740** | **0 % CUDA** (100 % CPU) |

---

## 7. reSID-fp Synthese-Modell (6581 vs. 8580) & Dry/Filter-Separabilität (`resid_fp.rs`, `sid_model.rs`)

### 7.1 Oszillator & Hüllkurve

* **Oszillator (`WaveformGeneratorFp`):** Taktgenauer 24-Bit-Phasenakkumulator bei `985_248.4 Hz`, 23-Bit-LFSR-Rauschgenerator (Taps 22, 20, 16, 13, 11, 7, 4, 2) und kombinierte Wellenformen (`ST`, `PT`, `PS`, `PST`) über Dag Lems gemessene Hardware-LUTs (`assets/resid_wavetables.bin`, `wftable[11][4096]`, 12-Bit-DAC mit Chip-spezifischer Nichtlinearität).
  * *RingMod/Sync-Rollenzuordnung (`sid_model.rs:1032–1046`):* Bei Hard-Sync (`ctrl & 0x02`) taktet `mod_wave` mit der hörbaren Grundfrequenz `freq` und setzt `wave.accumulator` bei steigender MSB-Flanke zurück, während der Carrier `wave` mit `freq * rm_ratio` die Formanten formt. Bei reiner RingMod (`0x04`) läuft `wave` auf `freq` und `mod_wave` auf `freq * rm_ratio`.
* **Hüllkurve (`EnvelopeGeneratorFp`):** 15-Bit-Rate-Counter inkl. `0x7FFF`-Wrap-Bug, 6-stufiger Exponential-Counter (Schwellen `255 / 93 / 54 / 26 / 14 / 6 / 0`), `hold_zero`-Sperre und nichtlinearer 8-Bit-DAC (`env_dac[256]`). Bietet sowohl Einzelzyklus-`clock()` als auch bit-identisches Multi-Zyklus-`clock_n(n)` (Unit-Test-verifiziert).

### 7.2 MOS 6581 (Type 3) vs. MOS 8580 (Type 4) & `ExternalFilterFp`

| Eigenschaft | MOS 6581 (`is_6581 = true`, Type 3) | MOS 8580 (`is_6581 = false`, Type 4) |
| --- | --- | --- |
| **DAC-Nichtlinearität (`kinked_dac`)** | `0.96131606` (12-Bit Wave, 11-Bit FC, 8-Bit Env) | `1.0` (ideal linear) |
| **Wave-Zero / Voice-DC** | `wave_zero = -896.0`, `voice_dc = 0x800 * 0xFF = 522_240.0` | `wave_zero = -2048.0`, `voice_dc = 0.0` |
| **Filter-Kennlinie (`fc` `0..2047`)** | Nichtlinearer FET-Widerstand (`470 pF`, `kinked_dac` 11-Bit + per-Zyklus `fastexp` in `type3_w0`) | Strikt linearer LTI-SVF pro Frame: `freq = 5.5 * fc + 20 Hz`, `w0 = 2π·freq / 492_624.2` |
| **Resonanz `inv_q`** | `1.0 / (0.5 + res / 20.0)` | `1.0 / (0.707 + res / 15.0)` |
| **Verzerrung & Leaks** | Intermixing-Leaks (`1e-4`), Eingangsdämpfung (`0.85`), `waveshaper1` Soft-Clip ab `3.3e6` | Keine Verzerrung, keine Leaks, kein Clipping |
| **Ausgangsstufe (`ExternalFilterFp`)** | 1-Pol-LP `15.9156 kHz` + 1-Pol-HP `15.9 Hz` (`w0hp = 100 / 492_624.2`), DC-vorgeladen (`settle_dc` + `reset_with_dc`) | Identische `ExternalFilterFp`-Stufe |

### 7.3 Dry/Filter-Separabilität & Caching-Regeln

* **MOS 8580:** Da Type 4 streng linear-zeitinvariant (LTI) pro Frame und `voice_dc == 0` ist, sind Dry-Oszillator-Synthese und Filterstufe exakt separierbar und linear superponierbar. Filter-Grids (`apply_filter_grid_batch_ex`) rendern den Dry-Buffer einmal und testen hunderte `FilterSpec`-Varianten darauf.
* **MOS 6581:** Durch `voice_dc = 522_240.0`, signalabhängiges `type3_w0` und `waveshaper1` muss beim nachträglichen Filtern `voice_dc` vor `FilterFp::clock` wieder aufaddiert werden (`x = dry * FULL_SCALE + voice_dc`). Bei mehreren Stimmen auf einem Chip (`apply_shared_single_sid_filter_ex`) ist keine unabhängige Superposition möglich — alle gefilterten Stimmen werden vor der nichtlinearen `FilterFp`-Stufe summiert.
* **Bypass-Hinweis (`sid_model.rs:755–803`):** Selbst wenn `voice_is_filtered == false`, durchläuft `apply_resid_fp_filter` die vollständige 492,6-kHz-Filter- & `ExternalFilterFp`-Schleife (mit `res_filt = 0x00`), um exakte C64-Ausgangsfilter-Phasenlage und Pegel zu erhalten.

---

## 8. Akustische Feature-Extraktion & Loss-Funktionen (`loss.rs`, `drums.rs`)

### 8.1 Melodische `FeatureMasks` (`loss.rs`)

Gecacht pro `(sr, win_len, midi_pitch)` in `FEAT_MASK_CACHE` (max. 2.048 Einträge; `hop = round(sr / PAL_FPS)`, `win_len = 2 * hop`):
* **24 ERB-Bänder (`30 .. 10.800 Hz`):** Gewichtet mit `RAW_ERB_EAR_WEIGHTS` (`error_weights`, `peak_weights`), `hf_mask` (`center >= 4800 Hz`), `presence_mask` (`1500..4500 Hz`) und logarithmischem `tilt_vec` (für `brightness`-Shift).
* **9 kurze Onset-Bänder (`80 .. 9.500 Hz`):** `s_win` pitch-adaptiv (`2.5 * sr / max(f0, 65)` gerundet auf 5-glatt gerade, geclampt auf `[128..640] * sr/22050`), gewichtet mit `short_weights`.
* **Harmonische H1..H16:** Bin-Bereiche um `h * f0` (`bw = max(bw_floor, 0.045 * fh)`), Gewicht `1 / sqrt(h)` normiert.
* **Masken:** `sub_mask` (`25 Hz .. 0.65·f0` ab `f0 >= 140 Hz`), `interharm_mask` (Bins zwischen Harmonischen bis `min(0.45·sr, 9922.5 Hz)`), `valid_f_mask` (`0.75·f0 .. hi_f_cap`), `flat_b0..flat_b1` (`50 .. 10.500 Hz`).

### 8.2 Vollständige `AudioFeatures`-Extraktionstabelle (`loss.rs`)

| Abschnitt | Features (`AudioFeatures`) | Komplexität / FFTs | Nutzung in `compute_patch_loss` |
| --- | --- | --- | --- |
| **0. Main STFT** | `rms`, `rms_db`, `raw_rms`, `raw_peak`, `rise_frame`, `gate_frames` | `n_frames` Real-FFTs (`win_len`, z. B. 1.916 @ 48 kHz) | Direkt (Headroom, Env, Env-dB, Release) |
| **1. Harmonische** | `early_harm`, `sust_harm_early`, `sust_harm_late`, `sust_harm_flicker`, `rel_harm`, `att_harm` | $O(n_{\text{frames}} \cdot \text{bins})$ | Alle **außer `att_harm`** (nicht im Loss) |
| **2. 24-Band ERB** | `att_erb`, `att_erb_seq`, `sust_erb_early`, `sust_erb_late`, `rel_erb`, `sust_erb`, `erb_grid_16x24` | $O(n_{\text{frames}} \cdot \text{bins})$ | `att/sust_early/sust_late/rel/att_seq` im Loss; `sust_erb` nur Seeds/Compass; `erb_grid_16x24` nur **Stage-2** (`eval_fine_am_ring_penalty`) |
| **2b. Fine Onset** | `onset_rms_fine`, `onset_rise_ms`, `fine_am_ring` (`12..42 Hz` auf 1,45-ms-RMS) | Gleitendes RMS + 1 Detrend-FFT | `onset_rms_fine`/`onset_rise_ms` im Loss; `fine_am_ring` nur **Stage-2** |
| **2b. Short MR-STFT** | `onset_spec_fine` (`n_sframes × 9`), `onset_flux_seq`, `onset_post_flux_rms`, `onset_post_flux_peak` | `n_rsframes` Real-FFTs (`s_win`) | Direkt (Onset-MR & Onset-Click) |
| **3. Roughness & AM** | `spec_roughness`, `amp_roughness`, `am_mod_fast` (`8..25 Hz` Envelope-FFT) | 1 Envelope-FFT | Direkt |
| **3b. Vibrato & Pitch** | `sust_vib_cents`, `max_win_vib_cents`, `late_vib_cents`, `fast_vib_cents`, `vib_rate_hz`, `p95_pitch_dev_cents` | Pro aktivem Frame 1 Zero-Padded-FFT (`v_fft_len >= 2048`) + Sliding-Window-FFTs (auf GPU: Goertzel) | Direkt (`vib_loss`) |
| **4. Sub & Interharm.** | `sub_rumble`, `interharm_ratio` | $O(n_{\text{frames}} \cdot n_{\text{bins}})$ | Direkt (`impurity_loss`, `inter_match`) |
| **4b. Flatness / Crest** | `early_flatness`, `sust_flatness`, `early_crest`, `sust_crest` | Log-Summe über `flat_b0..flat_b1` | Direkt (`flatness_crest_loss`) |
| **4b-bis. 1-Tick-Flux** | `tick_spec_flux` (nicht-überlappende 20-ms-Frames, `50..6000 Hz`) | `~n_frames` Real-FFTs (`1024..2048`) | Direkt (`tick_flux_loss`) |
| **4c. Zeit-ACF** | `early_acf`, `sust_acf` (Lag `0.94..1.06 · T0`, bis 6.144 Samples) | Bis 31 Lag-Korrelationen × 2 Fenster | Direkt (`flatness_crest_loss`) |
| **5. Centroids & Env** | `att_centroid`, `early_centroid`, `sust_centroid`, `centroid_drop`, `sust_early/late_rms`, `rel[_late]_rms`, `early_decay_curve[15]` | $O(n_{\text{frames}} \cdot n_{\text{bins}})$ | Alle **außer `early_centroid`** (nicht im Loss) |
| **6. Interior Smoothness** | `max_interior_spike`, `max/mean_interior_step`, `spec_jump`, `hf/full_erb_burst`, `up_erb_jump`, `erb_notch`, `hf_burst`, `sample_click`, `dc_thump` | 20-ms-RMS, ERB-Diffs, 10-ms-2.-Differenz | Direkt (`smoothness_guard_loss`) |
| **7. Chroma & Fine Spec** | `chroma_vec[12]`, `sust_fine_spec[48]`, `tonal_pitch_st`, `tonal_strength` | 125-Punkt-Comb-Scan (`-5..+26 st`, 0,25-st-Raster) | `chroma_vec` & `sust_fine_spec` direkt im Loss; `tonal_*` als Gate für `early_pitch_loss` & `wt_held_pitch_loss` (Ref-only) |
| **7b. Early Pitch Dev** | `early_pitch_dev_st` (2.-größte Abweichung in frühen tonalen Frames) | Bis ~12 Frames × 73-Punkt-Comb-Scan (`-12..+24 st`) | Direkt (`early_pitch_loss`) |

### 8.3 Gewichtete Terme in `compute_patch_loss` (`loss.rs:2047–2734`)

Alle Sample-Losses werden mit `dur_weight = sqrt(clamp(gate_frames / 25.0, 0.4, 3.0))` gewichtet und durch `sum(dur_weight)` geteilt:

| Gruppe | Terme & Gewichte |
| --- | --- |
| **1. Headroom & Pegel** | `3.0·env_starv² + (4.5/max(0.4,dur_w))·att_lag_ex² + 0.5·peak_deficit² + (1.2·sust_rms_scale)·rms_deficit²` |
| **2. Hüllkurve & Release** | `0.16·env_loss + 0.24·env_db_loss + 0.18·early_decay_loss + 0.16·onset_env_loss + 0.18·onset_punch_loss + 0.07·decay_drop_loss + 0.22·rel_env_loss + hang_loss (0.65·rel_hang² + 0.45·sust_hang²) + 0.14·att_timing_loss` |
| **3. Onset-Spektrum & Click** | `0.11·onset_mr_loss + 0.06·att_seq_loss + 0.10·onset_click_loss` (`10·flux_ex_mean + 14·peak² + 18·post_rms² + 12·post_peak²`) |
| **4. Pitch & Chroma** | `0.08·pitch_loss + early_pitch_loss (1.8·ex + 2.5·ex²) + wt_held_pitch_loss (0.45·excess_f·max_st) + chroma_loss (0.85·d + 1.15·d²)` |
| **5. Harmonische H1..H16 & Fine** | `0.05·early_h_loss + 0.15·sust_h_loss + 0.45·sust_h_invented_max² + 0.75·sust_fine_excess_max² + 0.12·low_h14_loss + 0.03·rel_h_loss` |
| **6. 24-Band ERB & HF** | `0.22·sust_erb_loss + 0.05·rel_erb_loss + 0.05·att_erb_loss + 0.06·erb_max_dev_loss + 0.65·sust_invented_max² + 0.22·presence_erb_loss + 0.40·hf_harsh_loss + 0.16·hf_missing_loss` |
| **7. Rauigkeit, Mod., Vibrato & Centroid** | `roughness_loss + am_fast_loss + tick_flux_loss + 0.04·impurity_loss + 0.22·inter_match + flatness_crest_loss + 0.14·vib_loss + 0.03·sust_c_loss + 0.02·att_c_loss + 0.04·c_drop_loss` |
| **8. Interior-Smoothness-Guard** | `1.2·spike + 0.8·step_max + 0.35·step_mean + 2.4·spec_jump + 3.0·hf_erb_burst + 3.2·full_erb_burst + 4.5·up_erb_jump + 8.0·up_erb_jump² + 4.5·erb_notch + 8.0·erb_notch² + 0.9·hf_burst + 0.45·sample_click + 8.0·dc_thump` |
| **Stage-2 Zusatz (`eval_fine_am_ring_penalty`)** | `fine_am_ring` (`1.4·def + 8.0·def² + 0.8·ex + 4.0·ex²` bei `ref > 0.06`) + 16×24 2D-ERB (`0.35·(1 - corr_2d) + 0.60·spec_delta² + 0.80·sust_band_ex_max²`) |

### 8.4 Drum-Features & `compute_drum_patch_loss` (`drums.rs:1140–1442`)

Stille Kandidaten (`cand_feat.peak < 1e-4`) erhalten pauschal `10.0`. Andernfalls:

| Term | Gewicht | Beschreibung |
| --- | --- | --- |
| `d_trans` / `d_body` / `d_tail` / `d_fine` | `1.25` / `1.35` / `0.55` / `0.55` | L1-Abstand der 24-Band-ERB-Fenster (`trans`, `body`, `tail`) und 48-Bin-Log-Spektrums (`40..12000 Hz`, `/16 dB`) |
| `d_env_punch` / `d_env_tail` / `d_env_far` / `d_dec` | `2.60` / `1.00` / `2.20` / `0.45` | 20-Punkt-Hüllkurve (0..4 Punch, 5..19 Tail), optionale 6-Punkt-Far-Tail-Kurve & `decay_ratio` |
| `d_cent_t` / `d_cent_b` | `0.70` / `1.40` | Log2-Centroid-Abweichung Transient / Body (`/ 2.5`) |
| `d_flat_t` / `d_flat_b` / `d_crest_t` / `d_crest_b` | `1.60` / `1.40` / `1.10` / `1.00` | Spektrale Flatness & Crest (Transient & Body) |
| `d_bands` | `1.80` | 3-Band-Energieverhältnis (Low/Mid/High) |
| `d_am_chatter` / `d_am_missing` / `d_hf_chatter` | `2.50` / `1.80` / `2.50` | AM- & 8-Band-HF-Chatter-Abweichungen |
| `d_cent_traj` / `d_cent_slope` | `0.65` / `0.85` | 8-Punkt-Centroid-Trajektorie & Steigung |
| `tonal_f0_w · (0.90·d_f0_traj + 1.25·d_f0_slope)` | skaliert mit `clamp((0.22 - ref_flat_b)/0.07, 0, 1)` | 8-Punkt-F0-Trajektorie & Pitch-Drop-Steigung bei tonalen Drums |
| `max_invented_band` / `max_missing_band` / `max_band_dev²` | `1.80` / `1.40` / `0.45` | Schlimmstes erfundenes/fehlendes ERB-Band + quadrierte Maximalabweichung |
| `d_corr_erb` / `d_corr_fine` | `1.35` / `0.75` | `1 - max(0, r)` der Pearson-Korrelation über 3×24 ERB bzw. 48 Fine-Bins |
| `tonal_noise_pen` | `+1.60` (+`1.00` ohne jegliches `0x80`) | Strafe bei Rausch-Referenzen (`ref_flat_b >= 0.20`), falls letzter/alle WT-Einträge kein Noise (`0x80`) sind |

### 8.5 CPU- vs. GPU-Feature-Parität (`GpuAudioFeatures`)

`GpuAudioFeatures` ist exakt **12.964 Bytes** groß (`const assert` in `cuda_backend.rs:170`). Beim Konvertieren über `GpuAudioFeatures::to_audio_features()` bleiben **3 rein CPU-seitige Felder nullgefüllt**:
1. `erb_grid_16x24` (`[0.0; 384]`): nur in Stage-2 `eval_fine_am_ring_penalty` (CPU) verwendet.
2. `fine_am_ring` (`0.0`): nur in Stage-2 `eval_fine_am_ring_penalty` (CPU) verwendet.
3. `sust_fine_spec` (`[0.0; 48]`): wird in `compute_patch_loss` für `0.75 * sust_fine_excess_max²` herangezogen (`max(0, cand - ref - 0.10)`). Auf der GPU ist `cand == 0.0`, sodass dieser Term im GPU-Screening effektiv stets `0.0` beträgt und erst beim CPU-Rescore (Stage-2 / 48 kHz) aktiv wird.

---

## 9. CUDA-Backend, Kernel-Architektur & Host-Orchestrierung (`cuda_backend.rs`, `cuda/*.cu`)

### 9.1 Build-Flags & Initialisierung (`build_cuda.ps1`, `cuda_backend.rs`)

* **Kompilierung (`nvcc` v12.4, SM 8.9 / RTX 4090):**
  ```text
  nvcc --ptx/--cubin -arch=sm_89 -O3 --ftz=false --prec-div=true --prec-sqrt=true
  ```
  Deaktiviertes Flush-to-Zero und präzise Division/Wurzel sichern IEEE-754-Parität mit der CPU-reSID-fp-Implementierung.
* **Laufzeit-Loading:** Zero-Dependency-Binding über `LoadLibraryA("nvcuda.dll")` + `GetProcAddress` (sauberer CPU-Fallback auf Nicht-Windows-Systemen, ohne NVIDIA-Treiber oder bei GPUs `< SM 7.0`).
* **Kontext & PTX:** Wählt die erste GPU mit Compute Capability `>= 7.0`, erstellt genau **einen `CUcontext`** und startet alle Kernels auf dem **Default-Stream `0`**. Sucht `resid_fp_batch.ptx` über `CHIPFORGE_CUDA_PTX` bzw. relative Pfade und fällt sonst auf das eingebettete `include_bytes!("../cuda/build/resid_fp_batch.ptx")` zurück.

### 9.2 Alle 10 CUDA-Kernels (SM 8.9 Ressourcen aus `resid_fp_batch.cubin`)

| Kernel-Name | `REG` | `STACK` | `SHARED` | `CONST` (`[0]`/`[2]`) | Launch-Geometrie | Von Rust genutzt? |
| --- | --- | --- | --- | --- | --- | --- |
| `resid_fp_render_fused_batch` | `115` | `0 B` | `40 B` | `504` / `8 B` | `optimal_fused_block_dim` (1 / 16 / 32) | Ja (generisch / ohne AA) |
| `resid_fp_render_fused_8580_aa` | `90` | `0 B` | `40 B` | `504` / `8 B` | `optimal_fused_block_dim` (1 / 16 / 32) | Ja (8580 + 4× AA) |
| `resid_fp_render_fused_6581_aa` | `111` | `0 B` | `40 B` | `504` / `8 B` | `optimal_fused_block_dim` (1 / 16 / 32) | Ja (6581 + 4× AA) |
| `resid_fp_apply_filter_batch` | `83` | `0 B` | `40 B` | `472` / `8 B` | `optimal_filter_block_dim` (1 / 4 / 8 / 16 / 32) | Ja (generisch) |
| `resid_fp_apply_filter_8580` | `71` | `0 B` | `40 B` | `472` / `8 B` | `optimal_filter_block_dim` (1 / 4 / 8 / 16 / 32) | Ja (8580-FilterGrid) |
| `resid_fp_apply_filter_6581` | `83` | `0 B` | `40 B` | `472` / `8 B` | `optimal_filter_block_dim` (1 / 4 / 8 / 16 / 32) | Ja (6581-FilterGrid) |
| `resid_fp_extract_features_batch` | `100` | `56 B` | `40.192 B` | `424` / `320 B` | `grid = batch_size`, `block = 256` (1 Block/Note) | Ja (Full-GPU-Features) |
| `resid_fp_mix_layers_batch` | `28` | `0 B` | `256 B` | `416` / `0 B` | 1 Block / Mix-Job | Ja (Cross-SID-Mix in VRAM) |
| `resid_fp_render_dry_batch` | `54` | `0 B` | `0 B` | `476` / `8 B` | 1 Thread / Note | **Nur Benchmark** |
| `resid_fp_transpose_f32` | `12` | `0 B` | `4.224 B` | `376` / `0 B` | `32×32` Tiled (`tile[32][33]`) | **Nur Benchmark** |

*(Gemeinsame Modul-Ressourcen: `GLOBAL: 16.408 B` inkl. `d_fft_twiddle_4096`-LUT, `CONSTANT[3]: 328 B`, `CONSTANT[4]: 16 B`.)*

**Block-Größenwahl & Warp-Sortierung (`cuda_backend.rs:764–812`):**
* `optimal_fused_block_dim(batch_size)` wählt `1` (`< 1536`), `16` (`1536..3071`) oder `32` (`>= 3072`), und `optimal_filter_block_dim` staffelt `1` (`<= 256`), `4` (`<= 512`), `8` (`<= 1024`), `16` (`< 2048`), `32` (`>= 2048`). Kleine Blöcke verteilen kleine Batches über möglichst viele der 128 SMs (RTX 4090) statt wenige SMs voll zu belegen.
* Vor dem Upload sortiert der Host Jobs anhand von `warp_sort_key` (Bit-Felder: `has_noise`, `need_mod`, `voice_is_filtered`, `wf0`, `ad0`, `trim_test_f0`, `n_frames`), damit Threads desselben Warps möglichst identische Wellenform-, Filter- und Zykluspfade durchlaufen (minimierte Warp-Divergenz).

### 9.3 GPU-reSID-fp-Synthese-Mechanik (`resid_fp_batch.cu`)

* **Mapping:** 1 Thread = 1 Note (durchläuft alle ~`1,18M–1,43M` SID-Voice-Zyklen pro `long`-Note sequenziell).
* **Zero-FP64-Bresenham:** Die Zyklus-Akkumulation pro Sample nutzt exakte Ganzzahl-Rational-Arithmetik (kein FP64-Durchsatzengpass auf SM 8.9).
* **Konstanten- & Pfad-Optimierungen:**
  * `c_inv_u32[32]`: Reziprok-LUT zur Vermeidung von `1.0f / n_cycles`.
  * `env_const`-Hoisting: erkennt unveränderliche Hüllkurven-Abschnitte (z. B. Sustain-Plateau oder `hold_zero`).
  * 8580-Analytik-Pfad für reine Wellenformen (`Tri`/`Saw`/`Pulse`) und `fast_23`-Spezialisierung (`CHIP_MODE == 1 && fcyc_lo == 2 && fcyc_hi == 3` bei 48 kHz + 4× AA).
  * `c_bw_presets[3][10]`: vorkompilierte 4×-Butterworth-LP4-Koeffizienten für `<= 43023 Hz`, `44100 Hz` und `48000 Hz`, beim Kernel-Start in `__shared__ float s_bw[10]` geladen.

### 9.4 GPU-Feature-Extraktion (`resid_fp_loss.cu` / `resid_fp_extract_features_batch`)

* **Konfiguration:** 1 Block à 256 Threads pro Note, **`40.192 B` Shared Memory** (`s_fft[4096]` = 32.768 B + Reduktions-/Frame-Puffer) + `CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT = 100` (100 KB SMEM auf SM 8.9 → **2 Blöcke/SM = 33,3 % Occupancy** statt 16,7 %).
* **Globaler Scratch:** `RESID_FEAT_SCRATCH_FLOATS = 16.384` Floats (**64 KB/Note**) im VRAM.
* **Dual-Frame-Bluestein-FFT:** Packt jeweils 2 reelle Frames in eine komplexe Mixed-Radix-4/Radix-2-FFT über die 16-KB-LUT `d_fft_twiddle_4096`.
* **Stages A–H:**
  * **A:** `raw_rms`, `raw_peak`, `rms_env`, `gate_f`, `rise_frame`.
  * **B / B2:** Main-STFT (Bluestein), H1..H16, 24-Band-ERB, Sub/Interharm/Flatness/Crest, Centroid, Chroma & Comb-Pitch.
  * **C / D:** Fine-Onset-RMS & Short-Window-MR-STFT (9 Bänder + Flux).
  * **E:** 20-ms-Smoothness & 10-ms-2.-Differenz-Click-Guard.
  * **F:** AM-Flutter (`8..25 Hz`) & Single-Tick-Vibrato über **Goertzel**-Filterung.
  * **G / H:** Zeitbereichs-ACF (`early_acf`/`sust_acf`) & 1-Tick-Spectral-Alternation (`tick_spec_flux`).
* **Loss-Berechnung:** Findet **nicht** auf der GPU statt; `GpuAudioFeatures` (12,96 KB/Note) werden per D2H auf den Host kopiert und per CPU-Rayon in `compute_patch_loss` ausgewertet.

### 9.5 Host-Orchestrierung, Micro-Batcher, Speicher & Umgebungsvariablen

* **Serialisierung:** Ein globaler `Mutex<CudaEngineInner>` schützt den `CUcontext` und die VRAM-Scratch-Puffer.
* **Cross-Worker-Micro-Batcher (`MicroBatchState`, Standard aktiv):**
  * Führt Jobs mehrerer C#-Worker mit identischer `MicroBatchMeta` (`sr`, `is_6581`, `aa_decimation`, `n_frames`, `spf`, `n_out_samples`, `peak_norm`) zusammen.
  * Ein Leader-Thread sammelt bis `CHIPFORGE_GPU_TARGET_BATCH = 4096` oder `CHIPFORGE_GPU_BATCH_WAIT_MS = 8 ms`, bricht aber bei einer Idle-Lücke von `idle_gap = min(wait_ms, 2 ms)` ohne neue Einreichungen sofort zum Flush ab.
  * Maximale Chunk-Größe pro Launch: `MAX_MICROBATCH_CHUNK = 8192` (Cross-SID-Mix-Chunks: `MAX_MIX_CHUNK = 2048`).
  * Mindestgröße für Micro-Batching: `16` Jobs; direkter CUDA-Schwellenwert ohne Micro-Batcher: `384` Jobs.
* **Host-/Device-Speicher & Transfervolumina:**
  * **Pinned Memory:** Ausschließlich `PinnedFeatureBuf` (`out_feats`, allokiert via `cuMemAllocHost`) ist gepinnt; alle H2D-Eingabepuffer und PCM-D2H-Puffer liegen im **pageable** Host-RAM.
  * **Typische Transfergrößen (`long` @ 48 kHz):** ~**739 B/Note** H2D (Frame-Register + Metadaten); D2H **`12,96 KB/Note`** bei Full-GPU-Features vs. **`278,4 KB/Note`** bei PCM-Rücklesung (wie im Drum-FilterGrid).
  * **VRAM-Lebensdauer:** Persistent gecacht sind `ChipTablesGpu` (je 177 KB für 8580/6581), `FeatureMasksGpu` (128.716 B pro `(sr, midi_pitch)`), `d_fft_twiddle_4096` (16 KB) sowie wiederverwendete `DevBuf`-Scratch-Puffer (`dev_scratch` wächst per High-Water-Mark); `eval_cross_sid_mixes` nutzt transiente/pro-Call-gefüllte Mix-Puffer.

| Umgebungsvariable | Default | Bedeutung |
| --- | --- | --- |
| `CHIPFORGE_DISABLE_CUDA` | *(aus)* | `1` deaktiviert CUDA komplett (erzwingt CPU-Fallback). |
| `CHIPFORGE_CUDA_PTX` | *(auto)* | Expliziter Pfad zu `resid_fp_batch.ptx`. |
| `CHIPFORGE_CUDA_TRACE` | *(aus)* | `1` aktiviert detailliertes CUDA-Launch-/Timing-Tracing. |
| `CHIPFORGE_CUDA_THRESHOLD` | `384` | Batch-Schwelle für direkten CUDA-Offload ohne Micro-Batching. |
| `CHIPFORGE_GPU_MICROBATCH` | `1` (`true`) | Aktiviert (`1`) / deaktiviert (`0`) den Cross-Worker-Micro-Batcher. |
| `CHIPFORGE_GPU_MIN_JOBS` | `16` | Minimale Job-Zahl für Routing über den Micro-Batcher. |
| `CHIPFORGE_GPU_TARGET_BATCH` | `4096` | Ziel-Batchgröße für sofortigen Micro-Batch-Flush. |
| `CHIPFORGE_GPU_BATCH_WAIT_MS` | `8` | Maximale Sammelzeit (ms) des Micro-Batch-Leaders (`idle_gap <= 2 ms`). |
| `CHIPFORGE_CUDA_SA_TARGET` | `1024` | Ziel-Notenzahl pro Lockstep-SA-GPU-Roundtrip (`cuda_sa_batch_params`). |

---

## 10. Abweichungs-Metriken & Cross-Eval-Matrix (`SidFontDeviationHelper`, `CrossEvalMatrix`)

Genutzt vom Filter `Nur Δ >` (`Improve` / `Trainer`) sowie vom `Auto-Trainer`-Priority-Score (`SidFontDeviationHelper.cs`):

* **Alias-Δ (`ComputeAliasDeviation`):** `max(0, alias.DeltaLoss)` bzw. (falls `DeltaLoss` fehlt) `max(0, alias.EvalLoss - targetBestLoss)`.
* **Ausreißer-Δ (`ComputeOutlierDeviation`):** `max(medianDelta, matrixDelta)` mit `medianDelta = max(0, cellBest - entryMedian)` und `matrixDelta = max(0, cellBest - bestCrossFromSibling)` aus `entry.CrossEvalMatrix`.
* **Fehlende/ungebaute Zellen (`ComputeCrossMatrixForTarget`):** Existiert für `targetCellKey` weder native Zelle noch Alias, sucht der Helper in `entry.CrossEvalMatrix` und in allen Tier-`CrossEvalMatrix`-Zeilen den kleinsten Cross-Loss (`bestCross`) und berechnet `CrossDelta = max(0, bestCross - entryMedian)`. So erzeugen `Nur Δ >` und `Auto-Trainer` fehlende Zellen gezielt dort neu, wo bestehende Zellen sie schlecht approximieren.
* **Evaluierungskosten von `CrossEvalMatrix` & `--reevaluate`:**
  * `BuildCrossEvalTargets` erzeugt für jedes melodische Programm fest **27 Ziele** (`3 Reg × 3 Dur × 3 Vel`) × 3 Pitches = **81 SF2-Probes pro Programm** (über `RenderSf2Probe`, inkl. Doppel-Render-Quirk).
  * Jedes native Tier einer Zelle wird gegen alle 27 Ziele per `chipforge_eval_cross_sid_loss_ex` bewertet = **27 FFI-Aufrufe (81 SID-Renders) pro Tier**.
  * Bei einem vollständigen Bank-`--reevaluate` summiert sich dies auf rund **26.001** `chipforge_eval_cross_sid_loss_ex`-Aufrufe (**78.003** SID-Renders).

---

## 11. Auto-Trainer Priority-Scheduler (`SidFontBuilderService`, `AutoTrainer`)

Im Modus `Trainer` (`options.AutoTrainer == true`) bleiben alle gefilterten Melodie- und Drum-Zellen dauerhaft im `jobs`-Pool (`InFlight`-Flag statt einmaliger Queue), bis `CancellationToken` oder `LimitMinutes` greift.

### 11.1 Priority-Score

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

### 11.2 Rückkopplung & Eskalation

* **Gewinn (`gain >= 0.0005` oder `AnyTierImproved`):** setzt `ConsecutiveNoGain = 0` und `CooldownUntilSeq = 0`, aktualisiert `SidFontAutoTrainerStats` und löst einen Checkpoint-Save aus. Ab `gain >= 0.005` erhalten alle Geschwisterzellen desselben `EntryId` einen `RippleBoost` (`+0.8`, gedeckelt bei `2.0`), damit Nachbarn sofort vom verbesserten Warm-Start profitieren.
* **Kein Gewinn:** erhöht `ConsecutiveNoGain` und `EscalationStage = min(2, EscalationStage + 1)`. Ein Cooldown (`trainerSeq + max(2, workers * 2)`) greift erst ab `ConsecutiveNoGain >= 2`, sodass schwache Zellen mit wenigen Versuchen vor grünen Zellen bleiben.
* **Eskalationsstufen:**
  * `Stage 0` / Alias: normaler Lauf bzw. `Alias-Break` (`ForceNative`).
  * `Stage 1` (Melodie, kein Alias): `Kaltstart` (`ignoreWarmSeedOverride: true` — überspringt `warmSeed` und `neighborSeed`, behält aber `ExistingCell.Tiers` beim Pareto-Merge).
  * `Stage 2` (Melodie, 1V-only bei aktivem `2V/3V` oder `CrossSid`): `2V-Eskal.` (`mvOnlyOverride: true`).

---

## 12. Live-Subprogress, Checkpoints & Benchmark-Toolchain

### 12.1 Lockfreier Subprogress & Checkpoints

* **Lockfreier Subprogress (`autotune.rs` ↔ `SidFontBuilderService` ↔ `ForgeViewModel`):** Rust schreibt den Status pro `CURRENT_WORKER_SLOT` (bis 64 Slots) in `WORKER_SUBPROGRESS: [AtomicU64; 64]`:
  * Bits `0..31`: `best_loss` (`f32::to_bits`)
  * Bits `32..39`: `sub_pct` (`0..100`)
  * Bits `40..47`: `active_restarts`
  * Bits `48..55`: `total_restarts`
  * Bits `56..63`: `sub_stage` (`0=Idle`, `1=CoarseSweep`, `2..4=FunnelS1..S3`, `5=LocalPolish`, `6=CoordPolish`, `7=FilterGrid`, `8=RingMod`, `9=Cross2v`, `10=Cross3v`)
  * `ForgeViewModel.OnPollTick` pollt alle **500 ms** (`_pollTimer.Interval = TimeSpan.FromMilliseconds(500)`).
* **Checkpoints (`AsyncCheckpointWriter`):** Bündelt Speicherwünsche im **10-s-Intervall** auf einem Hintergrund-Task (`_signal.Release()`). Bei Abbruch warten `Task.WaitAll(trainerTasks)` bzw. `Task.WaitAll(drumTasks)` zuerst auf laufende Zellen, bevor `FlushAndStop()` und `Dispose()` ausgeführt werden.

### 12.2 Benchmark-Toolchain & Referenz-Durchsatzwerte

| Werkzeug / Suite | Zweck |
| --- | --- |
| `BenchInstrCommand` (`bench-instr`) | Einzelinstrument-Benchmark über Iterationsbudgets, Effort-Presets & Seed-Modi; prüft bit-identischen Determinismus und schreibt CSV/JSON/Markdown + A/B-WAVs. |
| `BenchP2Command` (`bench-p2`) | Phase-2/3-Experimente: `exp-a` (16 Programme: 8 Normal + 8 Exotisch), `ablation`, `ablation-p3`, `ablation-p3b`, `multistart` (Violin/Oboe), `scaling`. |
| `GmBankCommand` (`gm-bank`) | Resumierbarer Legacy-GM-Bank-Generator (`program × reg × dur`) mit atomarer JSON-Persistenz. |
| CUDA Unit-Tests & `resid_fp_cuda_bench.cu` | Standalone-Paritäts- & Durchsatz-Benchmark (`native/chipforge_dsp/cuda/build/resid_fp_cuda_bench.exe`) plus Rust-Tests (`cargo test` in `native/chipforge_dsp`). |

* **Gemessener Basis-Durchsatz (Ist-Zustand):**
  * **RTX 4090 (Thorough, 12 Restarts, `CrossSid=true`, `Compact=true`, 4 Worker):** **`~1,4 Zellen/min`** Wall-Clock (≈ **42,9 s/Zelle** Wall / **~171 s/Worker**).
  * **CPU-Referenz (AMD Ryzen 9 5950X, Zen 3 16C/32T, `BUILD_ZEN3.md`):**
    * `--effort normal` (`pop=8`, 6 Läufe): `60,63 s` (`AVX2+FMA`) → `49,08 s` (`native`, **1,24×**) / `47,33 s` (`x86-64-v3`, **1,28×**).
    * Einzelaufruf `iters=1200` (`pop=1`): `12,02–12,52 s` (`v3`/`native`/`znver3`).
    * `Thorough` / `Exhaustive` (21–24 aktive Kerne): `18,43–20,51 s` bzw. `67,92–74,08 s`.

---

## 13. Bekannte Architektur-Engpässe & Beobachtungen (Ist-Zustand)

Die folgende Liste dokumentiert rein faktisch verifizierte strukturelle Engpässe und Auffälligkeiten im aktuellen Codebestand:

* **Orchestrierung & SF2-Probing (`SidFontBuilderService.cs`, `sf2_synth.rs`):**
  * `RenderSf2Probe` (`SidFontBuilderService.cs:3825–3835`) ruft `chipforge_render_sf2_probe_vel` stets zweimal auf (zuerst mit `null, 0` zur Längenbestimmung, was in `lib.rs:1640–1658` bereits die vollständige `rustysynth`-Synthese ausführt und verwirft).
  * Nicht-Anchor- und `Improve`-Zellen lösen in `ProcessMelodicItem` bis zu **12** separate `OptimizeInstrumentEx`-Aufrufe aus (insbesondere laufen Warm-Start-Dry und Warm-Start-Filtered mit vollen `iters` & `Restarts`, und `Compact` startet bis zu 4 weitere Suchen).
  * `CrossEvalMatrix` rendert pro melodischem Programm 81 SF2-Probes und führt 27 `chipforge_eval_cross_sid_loss_ex`-Aufrufe pro Tier aus (~26.001 Aufrufe / 78.003 Renders bei vollem `--reevaluate`).
  * `ForgeViewModel.MultispeedOptions` bietet `"3×"` an, was bei `SidFontBuilderService.RunCore` (`L535`) sofort eine `ArgumentException` auslöst; zudem deckelt `ProcessMelodicItem` (`L1487`) GUI-`Restarts` oberhalb `24` stillschweigend auf `24`.
* **Melodische Suche (`autotune.rs`):**
  * `refine_instrument_variants_ex` und `refine_cross_sid_variants_ex` laufen bei `Thorough`/`Exhaustive` durchgehend bei vollen `48000 Hz` (ohne 24-kHz-Grobstufe), inklusive bis zu `34.560` RM/Sync-Noten und `65k–124k` Cross-SID-Mix-Auswertungen (4–8 Multi-Anchor-Sweeps).
  * Mehrere Teilphasen bleiben rein seriell auf der CPU: Stage-2 `use_fine_rescore` (24 4×-AA-Renders), Phase-4a Joint-`(G+F)`-SA (104 Schritte), 2V/3V Detuned Ensemble, `build_analytical_2band_seed` (54 FFTs) / `3band_seed` (162 FFTs), `optimize_melodic_same_chip_ex` (48 kHz 4× AA), `refine_legato_retrigger` sowie CPU-Re-Renders akzeptierter Layer innerhalb von `joint_multi_chip_sa_lockstep_cuda`.
  * `coordinate_descent_polish` (10–18 kleine GPU-Launches) und `polish_cross_sid_layer_capped` (5–6 kleine GPU-Launches pro Aufruf, 18–40× pro Zelle) erzeugen hohe Host↔GPU-Synchronisationslast bei geringer Batch-Auslastung.
  * Im Rescue-Restart-Pfad (`autotune.rs:3430`) wird `aa_decimation` (`true`) statt `coord_aa_decimation` (`false`) übergeben, wodurch 4×-AA- und Nicht-AA-Losses im zweiten Coordinate-Polish gemischt werden.
* **Drum-Suche (`drums.rs`, `SidFontBuilderService.cs`):**
  * Von der gesamten Drum-Pipeline (bis ~44k Wellenformen pro `2sid`-Aufruf) nutzt ausschließlich Stage 4 (`screen_filter_grid_for_bases`, Batch 196–209) CUDA — zudem mit vollständigem PCM-D2H und anschließender CPU-Feature-Extraktion. Stage 1 (3.552–3.642 Genome), Stage 2/3/5/6, `polish_drum_filtered_pair` (ohne Dry-Cache) sowie alle 2V-, SameChip- und 3V-Pipelines laufen zu **100 % auf der CPU**.
  * `drum_dual_gate_identical` greift nur in 1V; 2V, SameChip und 3V rendern und analysieren beide Gates stets doppelt.
  * Bei `outerDrumPasses = 2..3` wiederholen sich deterministische Screening-Stufen (Stage 1/4) je äußerem Pass.
* **Akustik & FFT (`loss.rs`, `sid_model.rs`):**
  * `compute_audio_features` berechnet Features, die in `compute_patch_loss` ungenutzt bleiben (`att_harm`, `early_centroid`, `sust_erb`) bzw. erst in Stage 2 verwendet werden (`erb_grid_16x24`, `fine_am_ring`).
  * `GpuAudioFeatures` lässt `sust_fine_spec` nullgefüllt, sodass der Term `0.75 * sust_fine_excess_max²` erst auf der CPU (Stage-2 / 48-kHz-Rescore) greift.
  * `apply_resid_fp_filter` taktet auch im ungefilterten Bypass (`voice_is_filtered == false`) die komplette 492,6-kHz-Filter-Schleife durch.
* **CUDA-Pipeline (`cuda_backend.rs`, `cuda/*.cu`):**
  * Ein einziger globaler `Mutex<CudaEngineInner>` und der Default-Stream `0` serialisieren sämtliche H2D-Kopien, Kernel-Launches und D2H-Transfers über alle Worker hinweg (keine Stream-Überlappung).
  * Außer `PinnedFeatureBuf` (`out_feats`) sind alle Host-Puffer (H2D-Jobs und PCM-D2H) pageable.
  * `resid_fp_extract_features_batch` ist durch `40.192 B` Shared Memory + `100` Register (`56 B` Stack-Spill) auf 2 Blöcke/SM (33,3 % Occupancy) begrenzt; die Loss-Berechnung selbst verbleibt vollständig auf der CPU.
  * Die Fused-Synthese-Kernels rendern 1 Note/Thread sequenziell über ~1,18M–1,43M Zyklen (`long`-Note), wodurch kleine Batches (< 1.536 Noten) mit `block_dim = 1` gestartet werden müssen.
