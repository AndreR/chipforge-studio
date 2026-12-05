# SidFont Autotuner & Forge — Entwickler-Architektur

*Englische Version: [`docs/AUTOTUNER_ARCHITECTURE.md`](AUTOTUNER_ARCHITECTURE.md)*

---

## 1. Schichten-Übersicht

| Schicht | Zentrale Dateien | Aufgabe |
| --- | --- | --- |
| **GUI / ViewModel** | `src/ChipForge.Gui/Shell/ForgeWindow.axaml`<br>`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs` | Modus-Wahl, Scope- & Δ-Filter, Cluster-Map, 200-ms-UI-Poll (`OnPollTick`), Auto-Trainer-Live-Dashboard |
| **Orchestrierung (C#)** | `src/ChipForge.Core/SidFont/SidFontBuilderService.cs`<br>`src/ChipForge.Core/SidFont/SidFontDeviationHelper.cs`<br>`src/ChipForge.Core/SidFont/SidFontModels.cs` | Abhängigkeits-Scheduling, Alias-Erkennung, Cross-Eval-Matrix, Pareto-Pruning, Async-Checkpoints |
| **FFI & SIMD-Loader** | `src/ChipForge.Core/NativeDsp.cs` | Blittable-Structs (`NativeSidGenome`, `NativeFilterSpec`, `NativeDrum2SidResult`), SIMD-DLL-Auflösung |
| **Native DSP (Rust + CUDA)** | `native/chipforge_dsp/src/autotune.rs`<br>`native/chipforge_dsp/src/drums.rs`<br>`native/chipforge_dsp/src/sid_model.rs`<br>`native/chipforge_dsp/cuda/*.cu` | Coarse-Sweep, Funnel, SA-/Coordinate-Polish, Filter-Grid (CPU/CUDA), 2V/3V-Synthese & Loss-Funktion |

---

## 2. Native DLL-Auflösung & ABI (`NativeDsp.cs`, `build.ps1`)

`NativeDsp` sucht `chipforge_dsp` beim Start in fester Reihenfolge (`AppContext.BaseDirectory`):

1. Umgebungsvariable `CHIPFORGE_DSP_PATH`
2. `chipforge_dsp_native.dll` (`-C target-cpu=native`)
3. `chipforge_dsp_v4.dll` (AVX-512)
4. `chipforge_dsp_zen3.dll` (AMD Family >= `0x19`)
5. `chipforge_dsp_v3.dll` (AVX2 + FMA + BMI1/2 + LZCNT)
6. `chipforge_dsp_avx2.dll`
7. Fallback: `chipforge_dsp.dll` (SSE2)

**Wichtige Build-Falle:** Wenn sich in Rust `#[repr(C)]`-Structs ändern (`SidGenome`, `FilterSpec`, `Drum2SidResult` = 336 Bytes) und nur `build.ps1` ohne `-Native` läuft, bleibt eine ältere `chipforge_dsp_native.dll` im Ausgabeverzeichnis und wird weiter bevorzugt geladen. C# liest dann verschobene Felder (z. B. `Loss1v == 0.0f` nach `chipforge_optimize_drum_2sid_ex`). Nach Rust-Struct- oder FFI-Änderungen immer beide Builds ausführen:

```pwsh
native\chipforge_dsp\build.ps1
native\chipforge_dsp\build.ps1 -Native
```

---

## 3. Datenmodell: `SidGenome`, `FilterSpec` und `SidFontCell`

Ein einzelner SID-Voice-Patch besteht aus:
* **`SidGenome` (`NativeSidGenome`, 108 Bytes):**
  * Hüllkurve & Gate: `ad`, `sr`, `gatetimer`, `firstwave`, `role_ch`
  * Vibrato: `has_vib`, `vib_delay`, `vib_cmp`, `vib_shift`
  * Wavetable (`wt_len` <= 16, optional `wt_loop` >= 0): Paare `(wt_wave[i], wt_note[i])`:
    * `0x10..0xEF`: SID-Wellenform (`0x11` Tri, `0x21` Saw, `0x41` Pulse, `0x81` Noise, Kombinationen, Bit 0 = Gate) + Note (`0x00..0x7F` relativer Halbton-Offset, `0x80..0xDF` absolute MIDI-Note)
    * `0x01..0x0F` mit `0x80`: Frame-Delay (`N` Ticks)
    * `0xF1` / `0xF2`: Portamento Up / Down (`wt_note` = Geschwindigkeit, `0xF1/0x00` = Stop)
    * `0xF5` / `0xF6`: Mid-Note `SETAD` / `SETSR` (nur Sustain-Absenkung)
  * Pulstabelle: `pt_init`, `pt_att_ticks`, `pt_att_delta`, `pt_lfo_ticks`, `pt_lfo_speed` sowie optional 16-zeilige GT2-Pulstabelle (`pt_len`, `pt_loop`, `pt_l`, `pt_r`)
  * Ring-Modulation / Sync: `ring_mod_ratio`, `mod_ratio_end`, `mod_sweep_ticks`
* **`FilterSpec` (`NativeFilterSpec`):** `filt_enabled`, `filt_mode` (`LP`/`BP`/`HP`-Bits `0x90..0xF0`), `filt_cutoff`, `filt_res`, `filt_voice_mask`, dynamische Filter-Hüllkurve (`filt_env_start`, `filt_env_ticks`, `filt_env_step`, `filt_env_delta`), Filter-LFO, Stage-2-Übergang (`filt_stage2_*`) und optionale 16-zeilige GT2-Filtertabelle (`ft_len`, `ft_loop`, `ft_l`, `ft_r`).
* **`SidFontCell` & Tiers:** Eine Zelle hält mehrere Pareto-nicht-dominierte `SidFontTier`-Varianten (`dry_1v`, `filtered_1v`, `same_chip_2v`, `cross_sid_2v`, `same_chip_3v`, `cross_sid_3v`) mit `Loss`, `Voices`, `TableCost`, `LoudnessDb`, `SpecDeltaDb` und `SpecCorr2D`.

---

## 4. Melodie-Optimierung Schritt für Schritt (`ProcessMelodicItem`, `autotune.rs`)

### 4.1 Zell-Abhängigkeiten im Standardlauf
Im Normalbetrieb (`!options.AutoTrainer`) staffelt `GetItemPriority` die Melodiezellen (`reg/dur/vel`):
* **Priorität 0:** `(reg, "long", "mid")` — wird zuerst gelöst und dient als Anchor/Warm-Start für sein Register.
* **Priorität 1:** übrige `"mid"`-Dauern, sobald `(reg, "long", "mid")` abgeschlossen ist.
* **Priorität 2:** `"soft"` / `"hard"`-Velocities, sobald `(reg, dur, "mid")` (bzw. `long/mid`) abgeschlossen ist.
* **Priorität 3:** Fallback für `"short/mid"`, falls Worker sonst leerlaufen würden.

### 4.2 Referenz-Probing & Alias-Abkürzungen
Pro Zelle rendert `ProcessMelodicItem` über `RenderSf2Probe` 3 SF2-Referenz-Pitches pro Register (`low`: `[36, 43, 48]`, `mid`: `[55, 60, 67]`, `high`: `[72, 79, 84]`), schneidet digitalen Vorlauf ab (`trim_preroll_silence`) und berechnet `AudioFeatures`.

Sofern `forceNative` nicht gesetzt ist (`ForceNative`, `Nur Δ >`, oder Auto-Trainer `Alias-Break` / `Kaltstart`), greifen vor der Suche drei Alias-Prüfungen:
1. **`sustained`-Check:** Eine 1-s-SF2-Probe misst `ComputeSustainRatio`. Unterhalb `SustainedMinRatio` wird `sustained` auf `long` gealiast (`EvalLoss`, `DeltaLoss = rawEval - longBestLoss`).
2. **Velocity-Check (`soft`/`hard`):** `AreVelocityTimbresEquivalent` vergleicht mit `mid`. Bei Gleichheit entsteht ein Velocity-Alias (`EvalLoss`, `DeltaLoss = rawEval - midBestLoss`).
3. **Cross-Cell-Anchor-Alias:** Bei Neubau (`!improve && ExistingCell == null`) prüft der Builder, ob ein bereits gelöster Anchor desselben Instruments die Zielzelle mit `DeltaLoss <= 0.04` und `EvalLoss <= 0.35` trifft.

Bei aktivem `forceNative` werden diese Shortcuts übersprungen. Ein bestehender Alias wird am Ende aber nur ersetzt, wenn `prunedBestLoss < oldAliasLoss - 1e-4f`.

### 4.3 Seed-Konkurrenz & Suchphasen (`OptimizeInstrumentEx` in `autotune.rs`)
1. **Statische/Analytische Seeds vs. Warm-Start:**
   * Bis zu 2 Seeds aus `item.SeedCandidates` (`best`/`mapped` GM-Vorlagen) durchlaufen `OptimizeInstrumentEx`.
   * Sofern `ignoreWarmSeedOverride` (`Kaltstart`) nicht gesetzt ist, laufen zusätzlich `warmSeed` (`SelectCrossCellSeed` aus gelösten Zellen desselben Instruments) und `neighborSeed` (Cosinus-Ähnlichkeit `>= 0.992`).
2. **Phase `CoarseSweep`:**
   * `generate_analytical_seeds` schätzt aus den `AudioFeatures` direkt Attack (`A`-Nibble), Sustain (`S`-Nibble), Pulsbreiten-Kamm und Wellenform-Profil.
   * `generate_coarse_sweep_candidates_ex` spannt ein Gitter über Wellenformen (`0x11`, `0x21`, `0x41`, `0x51`, `0x61`, `0x81`), PW-/PW-LFO-Archetypen, ADSR-Archetypen, kontinuierliche `0xF1`/`0xF2`-Glides sowie (bei `enable_wave_alternation != 0`) Oktav-/Quint-Shimmer (`+12`, `+7`) und `0x15`-RingMod-Seeds.
3. **Phase `FunnelS1..S3`:**
   * Alle Coarse-Kandidaten werden bewertet (per CUDA-Batch-Kernel falls verfügbar, sonst CPU).
   * Die besten Top-K-Kandidaten laufen durch immer tiefere Simulated-Annealing-Restarts (`run_sa_restarts_lockstep_cuda` auf GPU oder CPU-SA). Dabei werden ADSR, PW, Wavetable-Zeilen (`sub_op == 11` Loop-Arp, `12` Mid-Note `0xF5`/`0xF6`, `13` `0xF1`/`0xF2` Scoop/Glide, `14` Gate-Off/Re-Trigger) und Pulstabellen mutiert.
4. **Phase `LocalPolish` & `CoordPolish`:**
   * Deterministische Koordinaten-Verfeinerung auf dem besten SA-Gewinner: testet Einzelschritt-Änderungen an ADSR, PW, `gt_hr` und WT-Zeilen, bis kein Einzelschritt mehr verbessert.
5. **Phase `FilterGrid`:**
   * Testet ein Gitter aus Filtermodi (`LP`/`BP`/`HP`/Kombis), Cutoff, Resonanz und Filter-Hüllkurven (`FiltEnv*`, `FiltStage2*`, `FtL`/`FtR`) auf den besten Dry-Kandidaten per CUDA `apply_filter_grid_batch_ex` (oder CPU), gefolgt von gemeinsamem `(Genome, FilterSpec)`-Polish.
6. **Phase `Cross2v` / `Cross3v` & `SameChip2v` / `3v`:**
   * Residual-basierte Mehrfachstimmen-Suche: Layer 2/3 füllt genau das spektrale/zeitliche Residuum, das Layer 1 offenlässt (z. B. fehlender Attack-Transient, Orgel-Zugriegel-Obertöne oder Pitch-Sweep-Anteil).
   * `SameChip2v`/`3v` teilt sich einen `$D417`-Filter auf einem SID; `CrossSid2v`/`3v` erlaubt unabhängige Filter, `DetuneCents` und `LayerVol` (`1..15`).
7. **Legato & `ParetoPruneTiers`:**
   * `chipforge_refine_legato_retrigger` prüft, ob sich Legato vom Retrigger unterscheidet (sonst `legato_identical`-Alias).
   * `ParetoPruneTiers` behält nur die nicht-dominierten Tiers nach `(Loss, Voices, TableCost)`.

---

## 5. Drum-Optimierung Schritt für Schritt (`ProcessDrumItem`, `drums.rs`)

### 5.1 Äußere Schleife & Mehrfachstimmen
Jede Drum-Note (`35..81`, `0.14 s` Gate / `0.32 s` Probe) durchläuft `outerDrumPasses = clamp((drumPasses + 3) / 4, 1, 3)` äußere Runden:
1. **Dry 1V (`chipforge_optimize_drum_ex`, `enable_filter = 0`):** Startet immer kalt mit `CreateDrumSeedGenome()` (kein Warm-Start aus `ExistingCell`).
2. **Bei `CrossSid == true`:**
   * `chipforge_optimize_drum_2sid_ex` (`optimize_drum_cross_sid_2v`): optimiert 1V inkl. Filter-Grid und sucht danach Layer 2 (`Vol2`, `Detune2Cents`) auf dem gemischten 2-SID-Signal (`eval_2sid_layer2_loss`).
   * `chipforge_optimize_drum_same_chip_2v_ex`: optimiert 2-stimmige Single-SID-Variante mit gemeinsamem `$D417`-Filter.
   * Nach den äußeren Runden optional `chipforge_optimize_drum_3sid_ex` für `CrossSid3v`.
3. **Bei `CrossSid == false`:** `chipforge_optimize_drum_ex` mit `enable_filter = 1`.
4. **Bestandsschutz (`Improve`):** Bestehende `item.ExistingCell.Tiers` werden vor `ParetoPruneTiers` wieder in `drumCandidates` aufgenommen.

### 5.2 Drum-Phasen 1–6 (`optimize_drum_patch_internal`)
* **Stage 1 (`CoarseSweep`):** Bewertet `build_drum_candidate_genomes` + `analyze_drum_reference_seeds` (2-ms-RMS-Knie + Spektralanalyse). Prototyp-Gruppen:
  * Kick/Tom (`0xF2` Pitch-Drops & Stufen)
  * Snare/Clap/Rimshot
  * Cymbal/Hi-Hat/Tambourine (`0x81`-Shimmer & `0xE2/0xDA/0xDF` Bright-Loop)
  * Triangle/Cowbell/Woodblock
  * `0xF5`/`0xF6` Two-Stage-Decay, Mid-WT Gate-Off (`0x80`/`0x40`/`0x10`), High-Metallic RingMod (`rm_notes` bis `0xE2` inkl. `0x81`-Strike vor `0x15`/`0x55`/`0x35`)
  * Rising `0xF1` Pitch-Sweeps (`Timbale`, `Agogo`, `Cuica`, `Whistle`) und geloopte Ratchet-/Scrape-Muster (`Guiro`, `Vibraslap`, `Tambourine`).
* **Stage 2 (`LocalPolish`):** Lokale Koordinaten-Verfeinerung auf den Top-2-Gewinnern aus Stage 1.
* **Stage 3 (`LocalPolish` SA):** Stochastisches Boltzmann Simulated Annealing auf dem trockenen Patch.
* **Stage 4 (`FilterGrid`):** `screen_filter_grid_for_bases` testet Filter-Specs über Top-K-Basen (Clean/RingMod/Analytical) per CUDA `apply_filter_grid_batch_ex` oder CPU.
* **Stage 5 (`LocalPolish` Joint SA):** Gemeinsames `(SidGenome, FilterSpec)`-Polish + `4..8` SA-Restarts mit strukturellen WT-Mutationen.
* **Stage 6 (`LocalPolish` Compass):** `compass_guided_polish_drum` steuert Parameter gezielt über das 2D-Differenz-Spektrogramm (`blue_island` = fehlende vs. überschüssige Energie).

### 5.3 Drum-Loss (`compute_drum_patch_loss`)
* Dual-Gate-Bewertung (`gate_long` + `gate_short`, gewichtet mit `DRUM_GATE_LONG_W` + `DRUM_GATE_SHORT_W`; bei `drum_dual_gate_identical` reicht ein Render).
* Stille Kandidaten (`cand_feat.peak < 1e-4`) erhalten `10.0`.
* Der Loss kombiniert ERB-Bänder (`trans`, `body`, `tail`, `fine_spec_db`), Hüllkurven-Segmente (`env_curve`, `far_tail_curve`, `decay_ratio`), Centroid/Flatness/Crest, 8-Punkt-Centroid-/F0-Trajektorien sowie Penaltys für tonale Anteile in Rausch-Referenzen und erfundene Frequenzbänder.

---

## 6. Abweichungs-Metriken & Cross-Eval-Matrix (`SidFontDeviationHelper`)

Genutzt vom Filter `Nur Δ >` (`Optimieren` / `Trainer`) und vom `Auto-Trainer`-Priority-Score:
* **Alias-Δ (`ComputeAliasDeviation`):** `alias.DeltaLoss` bzw. `max(0, alias.EvalLoss - targetBestLoss)`.
* **Ausreißer-Δ (`ComputeOutlierDeviation`):** `max(0, cellBest - entryMedian)` sowie Abweichung gegenüber `entry.CrossEvalMatrix`.
* **Fehlende/ungebaute Zellen (`ComputeCrossMatrixForTarget`):** Hat eine `targetCellKey` noch weder native Zelle noch Alias, sucht der Helper in `entry.CrossEvalMatrix` (und Tier-`CrossEvalMatrix`-Zeilen) den kleinsten Cross-Loss über alle vorhandenen Zellen (`bestCross`) und berechnet `CrossDelta = max(0, bestCross - entryMedian)`. So erzeugen `Nur Δ >` und `Auto-Trainer` fehlende Einträge gezielt dort neu, wo die Matrix unter dem Instrument schwach ist.

---

## 7. Auto-Trainer Priority-Scheduler (`SidFontBuilderService`, `AutoTrainer`)

Im Modus `Trainer` (`options.AutoTrainer == true`) bleiben alle gefilterten Melodie- und Drum-Zellen dauerhaft im `jobs`-Pool (`InFlight`-Flag statt einmaliger Queue), bis `CancellationToken` oder `LimitMinutes` auslöst.

### 7.1 Priority-Score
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

### 7.2 Rückkopplung & Eskalation
* **Gewinn (`gain >= 0.0005` oder `AnyTierImproved`):** setzt `ConsecutiveNoGain = 0` und `CooldownUntilSeq = 0`, aktualisiert die Live-Statistiken (`SidFontAutoTrainerStats`) und triggert einen Checkpoint-Save. Ab `gain >= 0.005` erhalten alle Geschwisterzellen desselben `EntryId` einen `RippleBoost` (`+0.8`, max `2.0`), damit Nachbarn sofort vom besseren Warm-Start profitieren.
* **Kein Gewinn:** erhöht `ConsecutiveNoGain` und `EscalationStage = min(2, EscalationStage + 1)`. Ein Cooldown (`trainerSeq + max(2, workers * 2)`) greift erst ab `ConsecutiveNoGain >= 2`, damit schwache Zellen mit wenig Retrys vor grünen Zellen bleiben.
* **Eskalationsstufen:**
  * `Stage 0` / Alias: normaler Lauf bzw. `Alias-Break` (`ForceNative`).
  * `Stage 1` (Melodie, kein Alias): `Kaltstart` (`ignoreWarmSeedOverride: true` — überspringt `warmSeed` und `neighborSeed`, behält aber `ExistingCell.Tiers` beim Pareto-Merge).
  * `Stage 2` (Melodie, 1V-only, `2V/3V` oder `CrossSid` aktiv): `2V-Eskal.` (`mvOnlyOverride: true`).

---

## 8. Live-Subprogress & Checkpoints

* **Lockfreier Subprogress (`autotune.rs` ↔ `SidFontBuilderService`):** Rust schreibt den Worker-Status pro `CURRENT_WORKER_SLOT` in ein `AtomicU64`:
  * Bits `0..31`: `best_loss` (`f32::to_bits`)
  * Bits `32..39`: `sub_pct` (`0..100`)
  * Bits `40..47`: `active_restarts`
  * Bits `48..55`: `total_restarts`
  * Bits `56..63`: `sub_stage` (`1=CoarseSweep`, `2..4=FunnelS1..S3`, `5=LocalPolish`, `6=CoordPolish`, `7=FilterGrid`, `8=RingMod`, `9=Cross2v`, `10=Cross3v`)
  * `ForgeViewModel.OnPollTick` pollt alle 200 ms.
* **Checkpoints (`AsyncCheckpointWriter`):** Bündelt Speicherwünsche im 10-s-Intervall auf einem Hintergrund-Task (`_signal.Release()`). Beim Abbruch warten `Task.WaitAll(trainerTasks)` bzw. `Task.WaitAll(drumTasks)` erst auf laufende Zellen, bevor `FlushAndStop()` und `Dispose()` laufen.
