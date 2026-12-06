# ChipForge Studio – Review-Checkliste (Feature-Paket über `da5024c` + Multispeed-Bug)

**Repository:** `P:\GameDev\Dev\ChipForgeStudio`  
**Kollege:** `0a444c32-1db6-4861-b9d5-8aa87cf5c8ab`  
**Prüfer-Konversation:** `8b6017f4-ec90-46a2-8573-7270678a3310`  
**Datum:** 2026-12-06

---

## Arbeitsanweisung für Kollege `0a444c32-1db6-4861-b9d5-8aa87cf5c8ab`

Bitte arbeite **alle Punkte** in dieser Checkliste ab:
- Alle **`[KRITISCH]`**-Punkte (inkl. `M1`) müssen zwingend im Code behoben werden.
- Alle **`[WARNUNG]`**-Punkte müssen entweder im Code behoben **oder** mit einer sachlich/technisch fundierten Stellungnahme direkt unter dem jeweiligen Punkt begründet werden.
- Nach Abschluss bitte mit `cargo test` und `dotnet test` (bzw. `ChipForge.Tests`) verifizieren, die Checkliste ausfüllen und an `8b6017f4-ec90-46a2-8573-7270678a3310` zurückmelden.

---

## Multispeed-Regression (aus `da5024c`)

### M1 `[KRITISCH]`: `SettingsStore.cs` überschreibt erkannten `MultispeedIndex` mit altem Index `3` → leere ComboBox & stiller Fallback auf `1×`
* **Fundstellen:**
  * [`src/ChipForge.Gui/State/SettingsStore.cs#L219-L231`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/State/SettingsStore.cs#L219-L231)
  * [`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs#L239-L246`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/ForgeViewModel.cs#L239-L246)
* **Befund:**
  * `MultispeedOptions` wurde von `["1×", "2×", "3×", "4×"]` (Indizes `0..3`) auf `["1×", "2×", "4×"]` (Indizes `0..2`) verkürzt (`4×` liegt jetzt auf Index `2`).
  * `SettingsStore.cs:219` setzt `vm.OutputPath` → `OnOutputPathChanged` erkennt `manifest.json` korrekt als `4×` (`MultispeedIndex = 2`, `IsTargetArchiveExisting = true`).
  * Danach überschreibt `SettingsStore.cs:231` (`if (f.MultispeedIndex is >= 0 and <= 3) vm.MultispeedIndex = f.MultispeedIndex.Value;`) diesen Wert mit dem alt-gespeicherten Index `3`! Dadurch bleibt die ComboBox leer und `IndexToMultispeed(3)` fällt auf `1×` zurück.
* **Fix:** In `SettingsStore.cs:231` `f.MultispeedIndex` nur wiederherstellen, wenn `!vm.IsTargetArchiveExisting`, und Indizes `>= 2` auf `2` mappen (`<= 2`); zusätzlich in `ForgeViewModel.cs:241-246` `IndexToMultispeed` defensiv für `>= 2 => 4` absichern.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** In `SettingsStore.ApplyTo` wird `f.MultispeedIndex` nur noch wiederhergestellt, wenn `!vm.IsTargetArchiveExisting`, und Alt-Indizes `>= 2` auf `2` geklemmt (`Math.Min(..., 2)`). `ForgeViewModel.IndexToMultispeed` ist defensiv für `>= 2 => 4` abgesichert.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

## Neural Seed (`nn_seed.rs`), Rust-FFI & Forge-Integration (`N1–N5`)

### N1 `[KRITISCH]`: `OnceLock`-Falle in `load_neural_seed_model()` — stiller Modell-Drop & permanenter Lockout
* **Fundstelle:** [`native/chipforge_dsp/src/nn_seed.rs#L18`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L18), [`L610-L656`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L610-L656)
* **Befund:** `static MODEL: OnceLock<Option<SeedPredictorV3>>` wird beim ersten `get_model()` dauerhaft fixiert. Ist `CHIPFORGE_NN_SEED_MODEL=off` gesetzt oder schlägt `auto_load_model()` fehl, bleibt `MODEL` für die gesamte Prozesslaufzeit `None` — `chipforge_load_neural_seed_model` verwirft das neu geladene Modell über `let _ = MODEL.set(...)` still und meldet fälschlich `Ok(k)` (`true`).
* **Fix:** `RwLock<Option<Arc<SeedPredictorV3>>>` (mit separatem Auto-Init-Flag) verwenden.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** In `nn_seed.rs` auf `ModelSlot` (`RwLock<Option<Arc<SeedPredictorV3>>>` + `AtomicBool auto_init_done` + `Mutex auto_init_lock`) umgestellt; `load_neural_seed_model` überschreibt `MODEL` immer, auch nach `None`/`off`. Unit-Test `test_n1_rwlock_reload_after_none` ergänzt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### N2 `[KRITISCH]`: Fehlende Bounds-, Overflow-, Finiteness- & Zero-Std-Checks beim `.cfnn`-Laden
* **Fundstelle:** [`native/chipforge_dsp/src/nn_seed.rs#L62-L82`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L62-L82), [`L137-L195`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L137-L195), [`L357`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L357), [`L510`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L510)
* **Befund:**
  1. Keine Obergrenze/Overflow-Prüfung (`checked_mul`) für `k` und `dim` → OOM/Panic bei korrupter `.cfnn`.
  2. Keine Prüfung auf `feat_std > 0` und `is_finite()` bei geladenen Gewichten/Means/Stds. Bei `feat_std == 0.0` entsteht `NaN`, das `clamp` überlebt (`f32::NAN.clamp(...) == NaN`) und als `SidGenome.ring_mod_ratio = NaN` im Autotuner landet.
* **Fix:** Obergrenzen (`k <= 64`, `dim <= 2048`), `checked_mul`, `is_finite()`-Check auf alle geladenen Tensoren, `feat_std > 1e-8`, `std.max(1e-6)` in `forward()` und `!v.is_finite()`-Fallback in `decode_target()`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** Obergrenzen (`MAX_CFNN_K = 64`, `MAX_CFNN_DIM = 2048`), `checked_mul`/`checked_sub`, `.is_finite()` auf alle Tensoren/Inputs, `feat_std > 1e-8` beim Laden sowie `std.max(1e-6)` + NaN-Sanitizing in `forward()` und `decode_target()` eingebaut (`test_n2_cfnn_validation_and_nan_safety`).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### N3 `[WARNUNG]`: Hardcodiertes `midi_pitch = 60` in `predict_seeds_for_features()`
* **Fundstellen:** [`native/chipforge_dsp/src/nn_seed.rs#L674-L681`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L674-L681), [`native/chipforge_dsp/src/autotune/search_1v.rs#L1192-L1195`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/autotune/search_1v.rs#L1192-L1195)
* **Befund:** Feature Index 499 (`(midi_pitch - 60.0) / 24.0`) ist im Produktivbetrieb immer `0.0`, obwohl `samples[mid_idx].midi_pitch` vorliegt und das Modell auf `48/60/72` trainiert wurde.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `midi_pitch: i32` als Parameter an `predict_seeds_for_features(...)` ergänzt und aus `search_1v.rs` mit `samples[mid_idx].midi_pitch` übergeben (`test_n3_n4_pitch_and_multispeed`).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### N4 `[WARNUNG]`: Multispeed-Mismatch bei `gatetimer` und WT-Delay-Ticks in `decode_target()`
* **Fundstelle:** [`native/chipforge_dsp/src/nn_seed.rs#L517-L566`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L517-L566)
* **Befund:** `gatetimer = 2` und unskalierte `att_ticks`/`mid_ticks` passen nur für 1×, nicht für 2×/4× (`compute_physical_gatetimers(multispeed)` + Tick-Skalierung mit `multispeed`).
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `multispeed: u8` an `decode_target` / `decode_neural_seeds` / `predict_seeds_for_features` übergeben, `compute_physical_gatetimers(multispeed).0` gesetzt und `att_ticks`/`mid_ticks` mit `multispeed.max(1)` (geklemmt auf `15`) skaliert (`test_n3_n4_pitch_and_multispeed`).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### N5 `[WARNUNG]`: Verworfener `FilterSpec` / toter Parameter `has_section_filter` & `CARGO_MANIFEST_DIR`-Pfad
* **Fundstelle:** [`native/chipforge_dsp/src/nn_seed.rs#L623-L626`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L623-L626), [`L674-L690`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/nn_seed.rs#L674-L690)
* **Befund:** `predict_seeds_for_features` verwirft den berechneten `FilterSpec` (Parameter `has_section_filter` wirkungslos); `env!("CARGO_MANIFEST_DIR")` bettet lokalen Build-Pfad ins Release-Binary ein.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `env!("CARGO_MANIFEST_DIR")` aus `auto_load_model()` entfernt. In `predict_seeds_for_features` werden bei `!has_section_filter` trockene Vorhersagen (`filt_enabled == 0`) priorisiert (GT2-Filter sind sektionsweit).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

## Core Autotune, ChipPartitioner, SidFontPostOptimizer & GenomeTables (`P1–P9`)

### P1 `[KRITISCH]`: Doppelzählung in `ComputeContinuityPenalty`
* **Fundstelle:** [`src/ChipForge.Core/RustAutotuneHook.cs#L1634-L1661`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L1634-L1661), [`L1827-L1836`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L1827-L1836)
* **Befund:** `ComputeContinuityPenalty` ruft `ComputeRoutingShockPenalty(prevF, candF)` auf (das selbst `+0.015f` für Mode-Switch und `+0.020f` für Cutoff-Sprünge addiert) und addiert danach erneut Mode- und Cutoff-Penalties (`0.055f` statt `0.040f`).
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** Doppelzählung in `RustAutotuneHook.ComputeContinuityPenalty` entfernt (`+0.020f` ausschließlich für `FiltEnabled`-Umschaltung).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P2 `[KRITISCH]`: Stale `entry.FilterUsed` nach Joint-Mix 2d + Mixed-Chip-Bruch (`6581`+`8580`) ab Zeile 753
* **Fundstelle:** [`src/ChipForge.Core/RustAutotuneHook.cs#L697-L714`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L697-L714), [`L753-L931`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L753-L931)
* **Befund:**
  1. Joint-Mix 2d (`L697`) aktualisiert `sectionFiltersByChip[ci][secId]`, nicht aber `entry.FilterUsed` → `ApplyCrossSectionTimbreConsistency` (`L702-714`) arbeitet auf veralteten Filtern.
  2. Ab `L753` fallen `ClusterEntriesAgglomerative`, Per-Note-Filter-Refinement, `ExportGenomeAsInstrument`, `LoudnessProfiler.MeasureGenomeProfile` (`-14.6` vs `-16.5 dB`), RingMod und Layering alle auf `primaryIs6581` zurück statt `entry.ChipIdx` zu verwenden (und `ClusterEntriesAgglomerative` kann Entries verschiedener Chips zusammenmergen).
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `entry.FilterUsed` wird nach Joint-Mix 2d aktualisiert; ab Zeile 753 nutzen `ClusterEntriesAgglomerative`, Per-Note-Filter, `ExportGenomeAsInstrument`, `LoudnessProfiler`, RingMod und Layering konsequent `chipModels[entry.ChipIdx]`, und Cluster über verschiedene Chips hinweg werden nicht mehr gemergt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P3 `[KRITISCH]`: `ApplyCrossSectionTimbreConsistency` mischt `ShortOrLong` & nutzt unvollständige `GenomeSig`
* **Fundstelle:** [`src/ChipForge.Core/RustAutotuneHook.cs#L1765-L1823`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L1765-L1823)
* **Befund:**
  1. Im Gruppierungsschlüssel (`L1774-1778`) fehlt `e.ShortOrLong` → `"short"` (Staccato) und `"long"` (Sustain) überschreiben sich gegenseitig.
  2. `GenomeSig` (`L1765-1772`) ignoriert `PtLen/PtL/PtR/PtLoop`, `PtAttTicks/Delta`, `PtLfoSpeed/Ticks`, `GateTimer`, `FirstWave`, `VibCmp/Shift` und `RingModRatio`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `e.ShortOrLong` in den Gruppierungsschlüssel aufgenommen; `GenomeSig` um `GateTimer`, `FirstWave`, `HasVib`/`VibDelay`/`VibCmp`/`VibShift`, `PtAtt*`/`PtLfo*`, `RingModRatio`/`Mod*` sowie `PtLen`/`PtLoop`/`PtL`/`PtR` erweitert.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P4 `[KRITISCH]`: `SidFontPostOptimizer` 3-Point-Bridge überschreibt aktive Filter mit Bypass & hat kein Loss-Guardrail
* **Fundstelle:** [`src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L125-L160`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L125-L160)
* **Befund:**
  1. `if (fp > 0 && fp == fn && fm != fp)` (`L156`) prüft nicht `IsActiveFilterPtr(tables, fp)`. Ein bereits eingetragener Bypass-Pointer (`0x90 0x00`, ebenfalls `> 0`) überschreibt den aktiven Filter `fm` der Mittel-Section.
  2. Kein Loss-Check gegen Überschreiben trockener oder bewusst anders gefilterter Sections; zudem fehlt beim Hochstufen zum Section-Filter (`L125-140`) die Prüfung auf `IsPerNoteFilter`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `IsPerNoteFilter && IsActiveFilterPtr(tables, ftPtr)` beim Sammeln der Filtergewichte sowie `IsActiveFilterPtr` + `AreFilterPtrsCompatible` + Dry-Section-Schutz in der 3-Point-Bridge ergänzt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P5 `[KRITISCH]`: Partieller Fallback bricht Multi-SID-Partitionierung & Section-Filter
* **Fundstellen:** [`src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L48-L81`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L48-L81), [`L113-L114`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L113-L114), [`SidFontAutotuneHook.cs#L498-L546`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontAutotuneHook.cs#L498-L546)
* **Befund:** Delegiert `SidFontAutotuneHook` nur eine Teilmenge (z. B. 1 von 10 Programmen) an `_fallbackHook`, liefert dieser eine `ChipAffinityMap` mit nur diesem 1 Programm und `SectionFtPtrsByChip` für alle Sections. `SidFontPostOptimizer` überspringt daraufhin die Chip-Partitionierung der übrigen 9 SidFont-Programme (landen alle auf Chip 0) und lässt das 1 Fallback-Programm die Section-Filter diktieren.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `SidFontAutotuneHook` übernimmt `ChipAffinityMap`/`SectionFtPtrs*` vom Fallback nur noch bei vollständigem Fallback (`matchedEventIds.Count == 0`); `SidFontPostOptimizer` berechnet die Partitionierung neu, sobald `existingChipAffinity` nicht alle `(secId, progKey)`-Paare abdeckt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P6 `[KRITISCH]`: `AppendFilterBypass` ohne GT2-255-Limit-Check & unsicherer `_ftCache`-Fallback
* **Fundstelle:** [`src/ChipForge.Core/Autotune/GenomeTables.cs#L254-L278`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/Autotune/GenomeTables.cs#L254-L278)
* **Befund:** Fehlendes `if (tables.FtL.Count > 253) return 0;` (wie in `FilterSovereignty.cs:43`) → Byte-Überlauf bei voller FTBL; zudem unsicherer `_ftCache`-Lookup nach negativem linearem Scan.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `if (tables.FtL.Count > 253) return 0;` ergänzt und unsicheren `_ftCache`-Fallback entfernt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P7 `[WARNUNG]`: Pitch-Bias beim LUFS-Profiling, `chipModels`-Guard & `ProgKey`-Kollision
* **Fundstellen:** [`src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L56, 105, 210, 219-223, 228`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontPostOptimizer.cs#L219-L228), [`RustAutotuneHook.cs#L209, 310, 405`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L209)
* **Befund:** `.OrderBy(n => n.Pitch).Take(8)` wählt nur die 8 *tiefsten* Noten statt über den Tonumfang zu sampeln; `chipModels.Length == 0` wirft in `Math.Clamp` eine `ArgumentException`; leeres `e.Progs` kollidiert unter `ProgKey = ""`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** Gleichmäßiges Quantil-Sampling über sortierte eindeutige Pitches, Guard für `chipModels.Length == 0` sowie `BuildProgKey`-Fallback (`$"p{ev.Prog}:t{ev.Trk}"` / `"empty"`) umgesetzt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P8 `[WARNUNG]`: `NaN`/`Infinity`-Guards & Edge-Cases in `LoudnessProfiler`, `ChipPartitioner` & `RustAutotuneHook`
* **Fundstellen:** [`LoudnessProfiler.cs#L130-L144`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/Autotune/LoudnessProfiler.cs#L130-L144), [`ChipPartitioner.cs#L86-L120`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/Autotune/ChipPartitioner.cs#L86-L120), [`RustAutotuneHook.cs#L343-L356, 1663-1715, 1743-1754`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/RustAutotuneHook.cs#L343-L356)
* **Befund:** Fehlende `IsFinite`-Guards in `LoudnessProfiler`/`ChipPartitioner`; leere Sections in `RustAutotuneHook:343` erben alle Song-Events auf Chip 0; `ApplyBackwardS0TopologyCheck` Fehler-Fallback / 6581-Cutoffs; `ApplyBidirectional3PointBridgeCheck` Asymmetrie & fehlender `FiltRes`-Check.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `IsFinite`-Guards ergänzt, leere Sections übersprungen, 6581-Cutoffs (`0x34, 0x40, 0x50`) + `IsFinite`-Check in S0-Check eingebaut und 3-Point-Bridge symmetrisch inkl. `FiltRes`-Toleranz gemacht.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### P9 `[WARNUNG]`: `PostOptimizerTests.cs` prüft fast nur Happy-Paths
* **Fundstelle:** [`tests/ChipForge.Tests/PostOptimizerTests.cs`](file:///P:/GameDev/Dev/ChipForgeStudio/tests/ChipForge.Tests/PostOptimizerTests.cs)
* **Befund:** Fehlende Tests für `ApplyCrossSectionTimbreConsistency`, Ablehnungsfälle (`S0`, `3-Point-Bridge`), exakte `ComputeContinuityPenalty`-Werte, `SidFontPostOptimizer` Multi-SID/Bypass-Schutz, `ChipPartitioner` ohne CC10 & `AppendFilterBypass` 255-Limit.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** 8 neue Tests in `PostOptimizerTests.cs` ergänzt; alle `ChipForge.Tests` (156/156) grün.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

## SidFont-Combos, Models, Stack, Renderer & Builder (`C1–C7`)

### C1 `[KRITISCH]`: Verfälschte `CrossEvalMatrix` für Combos (Single-GM-Referenz statt Combo-Probe)
* **Fundstellen:** [`SidFontBuilderService.Melodic.cs#L1009-L1015`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.Melodic.cs#L1009-L1015), [`SidFontBuilderService.cs#L891, 1018`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.cs#L891), [`SidFontBuilderService.CrossEval.cs#L862-L915`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.CrossEval.cs#L862-L915)
* **Befund:** `CrossEvalTargetsCache` ist nur über `int` (`item.Program`) geschlüsselt und `BuildCrossEvalTargets` nutzt `RenderSf2Probe([prog])` → alle Off-Diagonal-Cross-Eval-Losses einer Combo werden gegen das einzelne Primärprogramm gemessen und teilen sich den Cache mit `gm:XXX`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `CrossEvalTargetsCache` auf `string` (`BuildComboTargetCacheKey(ComboLayers)` bzw. `"gm:{prog}"`) umgestellt und `BuildCrossEvalTargets`/`ComputeCrossEvalMatrixCore` auf `RenderSf2ComboProbe` für Combos erweitert.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C2 `[KRITISCH]`: `FinalizeEntryAliasesCore` überspringt alle Combo-Einträge vollständig
* **Fundstelle:** [`src/ChipForge.Core/SidFont/SidFontBuilderService.CrossEval.cs#L725-L854`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.CrossEval.cs#L725-L854) (`L735-736, L789, L839`)
* **Befund:** `if (snap.GmProgram is not int prog) return null;` bricht für jede Combo (`GmProgram == null`) ab → keine Companion-Legato-Aliases, keine verzögerten Alias-Losses, kein `ComputeCrossEvalMatrixCore`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `FinalizeEntryAliasesCore` verarbeitet jetzt auch `ComboLayers is { Count: >= 2 }`, rendert verzögerte Alias-Probes via `RenderSf2ComboProbe` und berechnet `CrossEvalMatrix`.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C3 `[KRITISCH]`: Toter Buffer-Resize-Pfad mit stiller Trunkierung in `RenderSf2ComboReferenceMono` & `RenderSf2ComboProbe`
* **Fundstellen:** [`SidFontRenderer.cs#L454, 475-492`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontRenderer.cs#L475-L492), [`SidFontBuilderService.NativeHelpers.cs#L231, 251-268`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.NativeHelpers.cs#L251-L268), [`native/chipforge_dsp/src/lib.rs#L136-L143`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/lib.rs#L136-L143)
* **Befund:** `write_f32_out` gibt `wav.len().min(dst.len())` zurück (nie `> outBuf.Length`). Ist `estCap` kleiner als die nativ geklemmte Länge (z. B. `totalSec < 0.05f` oder `sampleRate < 8000`), wird das Audio still abgeschnitten.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `RenderSf2ComboReferenceMono` und `RenderSf2ComboProbe` fragen zuerst die exakte Länge per `chipforge_render_sf2_combo_probe(..., null, 0)` ab und allozieren dann exakt `new float[(int)needed]`.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C4 `[WARNUNG]`: `BuildComboProgramKey([0, 0])`-Kollision, Mutabilität & `_byComboKey`-Lookup
* **Fundstellen:** [`SidFontModels.cs#L417-L460`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontModels.cs#L417-L460), [`SidFontStack.cs#L28, 132-144, 228-241`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontStack.cs#L132-L144), [`SidFontAutotuneHook.cs#L362-L364, 425-427`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontAutotuneHook.cs#L362-L364)
* **Befund:** `BuildComboProgramKey([0, 0])` liefert `"0"` und kollidiert mit Einzelprogramm-Abfragen (und unterscheidet nicht nach `Bank`); `ComboLayers` ist mutabel im `record`; `_byComboKey` löst anschließend erneut per Full-Scan auf; `SidFontAutotuneHook` macht doppeltes Lookup über `EntryId`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `BuildComboProgramKey` behält Mehrfachprogramme (`[0, 0]` -> `"0+0"`); `SidFontComboLayer` (`init`) und `ComboLayers` (`IReadOnlyList`) unveränderlich gemacht; `_byComboKey` speichert `(Entry, Pack)` direkt; `SidFontAutotuneHook` nutzt `comboEntryIdCache` pro `ProgKey`.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C5 `[WARNUNG]`: Builder-Edge-Cases für Combos (1-Layer-Waisen, doppelte Combo-IDs, Seed-Kollision, `--resume`)
* **Fundstellen:** [`SidFontBuilderService.cs#L562-L596, 714, 721`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.cs#L562-L596), [`SidFontBuilderService.Melodic.cs#L36-L38, 1144-1199`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/SidFont/SidFontBuilderService.Melodic.cs#L1144-L1199)
* **Befund:** `Count == 1`-Combos werden gebaut, aber von `SidFontStack` (`Count >= 2`) ignoriert; doppelte Combo-IDs werden nicht dedupliziert (Scheduler-Race); `rawSeed` & `SidTables.MapProgsAndRoleToInst` nutzen nur `primaryProg`; `--resume` aktualisiert `ComboLayers` nicht; Worker-Label loggt als `GM{primaryProg}`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `Count < 2`-Combos werden übersprungen, doppelte Combo-IDs dedupliziert, `comboProgSet` + Layer-Hash in `rawSeed`/`MapProgsAndRoleToInst` verwendet, Worker-Label für Combos angepasst und `ComboLayers` bei `--resume` aktualisiert.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C6 `[WARNUNG]`: Native Combo-Synthese (Fallback-Velocity-Clipping & Percussion-Bank 128)
* **Fundstellen:** [`native/chipforge_dsp/src/lib.rs#L2702-L2716`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/lib.rs#L2702-L2716), [`native/chipforge_dsp/src/sf2_synth.rs#L238-L264`](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/src/sf2_synth.rs#L238-L264)
* **Befund:** Fallback normalisiert erst auf `0.85` und skaliert danach mit `(vel/96)^2` (clippt bei `vel=127` auf `1.0`); `sf2_synth.rs:246` sendet `bank = 128` als 7-Bit-CC0 auf Kanal 0 statt Kanal 9 zu nutzen.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** Velocity-Skalierung im Fallback vor/in `target_peak = (0.85 * vgain).min(0.99)` integriert (kein Clipping bei `vel=127`); `bank == 128` wird in `sf2_synth.rs` auf MIDI-Kanal `9` geroutet.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### C7 `[WARNUNG]`: Fehlende Tests in `SidFontComboTests.cs`
* **Fundstelle:** [`tests/ChipForge.Tests/SidFontComboTests.cs`](file:///P:/GameDev/Dev/ChipForgeStudio/tests/ChipForge.Tests/SidFontComboTests.cs)
* **Befund:** Keine Tests für `CrossEval`/`FinalizeEntryAliasesCore` mit Combos, `SidFontAutotuneHook` mit Combos, Legacy-JSON-Deserialisierung / ZIP-Roundtrip, `UserLocked`/Same-Program-Combos und kurze Buffer `< 0.05s`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `SidFontComboTests.cs` um Tests für `[0, 0]`, `UserLocked`, ZIP/Legacy-JSON-Roundtrip, `SidFontAutotuneHook`, `FinalizeEntryAliasesCore` + `CrossEvalMatrix` und `< 0.05s`/`vel=127` erweitert (7/7 grün).
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

## Avalonia-GUI (`G1–G6`)

### G1 `[KRITISCH]`: `ComboBox.SelectedIndex = -1` überschreibt vorbelegte GM-Programme auf `0`
* **Fundstellen:** [`src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L195-L211`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L195-L211), [`src/ChipForge.Gui/Views/SidFontView.axaml#L270-L272`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/SidFontView.axaml#L270-L272)
* **Befund:** Beim Template-Aufbau/Detach schreibt Avalonia `SelectedIndex = -1` zurück; mangels `if (value < 0) return;` setzt `OnProgramChanged(-1)` `Program = 0` und überschreibt vorbelegte Programme (z. B. `48` oder aus `Tracks`/`Arrangement`).
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `ComboLayerVm.Program`-Setter ignoriert negative Werte (`if (value < 0) return;`) und klemmt auf `0..127`.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### G2 `[KRITISCH]`: `ReferenceVisual` bleibt für Combo-Einträge immer `null`
* **Fundstelle:** [`src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L1629`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L1629)
* **Befund:** Zeile 1629 prüft nur `GmProgram is not null || GmPercNote is not null` statt `|| item.Entry.ComboLayers is { Count: >= 2 }`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `RefreshActiveCellAndTiers` lädt `ReferenceVisual` jetzt auch bei `item.Entry.ComboLayers is { Count: >= 2 }`.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### G3 `[KRITISCH]`: Button „Kombi aus Auswahl (N)“ klickbar ohne Wirkung bei gleichem GM-Programm
* **Fundstelle:** [`src/ChipForge.Gui/ViewModels/TracksViewModel.cs#L168-L184`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/TracksViewModel.cs#L168-L184), [`L319-L327`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Core/../ChipForge.Gui/ViewModels/TracksViewModel.cs#L319-L327)
* **Befund:** `CanCreateComboFromSelection` zählt angehakte Spuren (`>= 2`), `RequestComboFromSelection` wendet aber `.Distinct()` auf GM-Programme an und bricht bei `< 2` still ab; zudem aktualisiert `OnTrackEdited()` `OnComboSelectionChanged()` nicht.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `GetSelectedDistinctComboPrograms()` vereinheitlicht `CanCreateComboFromSelection` und `RequestComboFromSelection` (`>= 2` eindeutige Programme); `OnComboSelectionChanged()` wird in `OnTrackEdited()` aufgerufen.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### G4 `[WARNUNG]`: `ForgeViewModel.OpenForEntry` stellt bei Combo-Eintrag alle 128 Melodie- + Drum-Programme in die Queue
* **Fundstelle:** [`src/ChipForge.Gui/ViewModels/ForgeViewModel.cs#L700-L737`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/ForgeViewModel.cs#L700-L737)
* **Befund:** „In Forge optimieren“ auf einem bestehenden Combo-Eintrag fällt mangels `GmProgram`/`GmPercNote` in den `else`-Zweig und löscht `PendingComboSpec = null`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `ForgeViewModel.OpenForCombo(..., bool improve = false)` ergänzt: `OpenForEntry` übergibt `improve: true` (`IsImproveMode = true; ImproveAboveText = "0";`), während neue Combos aus `SidFont.ForgeComboRequested` weiter `IsBuildMode = true` setzen. Zusätzlich `try/catch` um `OnAuditionComboMixClick` in `SidFontView.axaml.cs` ergänzt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### G5 `[WARNUNG]`: `ComboLayers`-ScrollViewer, `CanSelectForCombo` bei Percussion, `IsCriticalInstrumentPressure`, asynchrones `AuditionComboSf2Mix`
* **Fundstellen:** [`SidFontView.axaml#L257-L297`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/SidFontView.axaml#L257-L297), [`TracksViewModel.cs#L97-L109, 166, 198`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/TracksViewModel.cs#L97-L109), [`TracksView.axaml#L25-L30`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/TracksView.axaml#L25-L30), [`SidFontViewModel.cs#L511-L529`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L511-L529)
* **Befund:** Unbegrenztes `ItemsControl` verdrängt Workspace (`ScrollViewer MaxHeight="180"` fehlt); `CanSelectForCombo` ignoriert manuelle Percussion-Rolle; `IsCriticalInstrumentPressure` ungenutzt in XAML; `AuditionComboSf2Mix` rendert synchron auf dem UI-Thread.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** `ScrollViewer MaxHeight="180"` ergänzt, `CanSelectForCombo` um `TrackRoleOverride.Percussion` erweitert, `Classes.error` an `IsCriticalInstrumentPressure` gebunden und `AuditionComboSf2Mix()` asynchron per `Task.Run` umgesetzt.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`

---

### G6 `[WARNUNG]`: `NumericUpDown` Null-Handling, `"CMB"`-Badge & Lokalisierung `{l:T ...}`
* **Fundstellen:** [`SidFontView.axaml#L218-L290`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/SidFontView.axaml#L218-L290), [`SidFontViewModel.cs#L1551-L1553`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/ViewModels/SidFontViewModel.cs#L1551-L1553), [`TracksView.axaml#L27, 38, 84`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/TracksView.axaml#L27), [`ArrangementView.axaml#L171, 173`](file:///P:/GameDev/Dev/ChipForgeStudio/src/ChipForge.Gui/Views/ArrangementView.axaml#L171)
* **Befund:** `NumericUpDown.Value` (`decimal?`) auf nicht-nullable `int`/`float`; Combo-Einträge zeigen `"C64"` statt `"CMB"`; neue UI-Texte fest auf Deutsch statt über `Loc` / `{l:T ...}`.
* **Status:** `[x] Behoben` | `[ ] Stellungnahme`
* **Änderung / Stellungnahme (Kollege):** Nullable `decimal?`-Wrapper (`BankValue`, `GainValue`, `TransposeValue`) ergänzt, Combo-Badge auf `"CMB"` geändert und alle 18 neuen UI-Strings über `{l:T ...}` / `Loc` in allen 10 Locale-Dateien lokalisiert.
* **Re-Review (Prüfer):** `[ ] Abgenommen` | `[ ] Nachbesserung erforderlich`
