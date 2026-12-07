# ChipForge Autotone – Architekturplan: Neural Seed Predictor & Tensor-Core-Surrogat

> **Ziel:** Nutzung der bislang brachliegenden **Tensor Cores (FP16/BF16, Ada `sm_89` / RTX 4090)**, um die Anzahl benötigter `resid_fp_render_fused`-Syntheseläufe im Autotuner drastisch zu reduzieren — bei **100 % unveränderter exakter End-Verifikation** über die bestehende reSID-FP-Physik und 1:1 CPU/GPU-Paritätsmetrik.

---

## 1. Motivation & Einordnung (Messgrundlage)

Unsere Hardware-Messung (`CHIPFORGE_CUDA_PROF=1`) zeigt:
- **`resid_fp_render_fused` (GPU-Synthese):** **72–77 %** der Gesamtlaufzeit (`13–17 s` pro Melodic-Zelle).
- **`resid_fp_extract_features_batch` (STFT/ERB/Vibrato):** **1,8–2,7 %** (`~0,45 s`).
- **`resid_fp_eval_loss_batch`:** **0,10–0,14 %** (`~0,025 s`).

Da die SID-Synthese aus seriellen Zustandsmaschinen besteht (24-Bit-Phasenakkumulator, ADSR-Rate-Counter, 23-Bit-LFSR-Noise, IIR-SVF), lässt sie sich selbst **nicht** direkt auf Tensor Cores abbilden. Stattdessen greift ein neuronales Netz **vor und zwischen** den Syntheseläufen an:
1. Es startet die Suche bereits nahe am globalen Optimum (**Stufe 1: Neural Seed Predictor**).
2. Es filtert große Mutations-/Screening-Batches in `< 0,3 ms` vor, sodass nur die aussichtsreichsten Kandidaten physisch durch `resid_fp_render_fused` gerendert werden (**Stufe 2: Neural Surrogate Filter**).

---

## 2. Zweistufige Architektur

### Stufe 1: Neural Seed Predictor (Inverse Synthesis — höchster ROI) `[IMPLEMENTIERT]`

- **Implementierungsstand:** Produktiv als Pure-Rust-`.cfnn`-Inferenz in `native/chipforge_dsp/src/nn_seed.rs` (`[IMPLEMENTIERT]`).

- **Aufgabe:** Direkt aus den ohnehin bereits berechneten Referenz-Features (`AudioFeatures` / `DrumAudioFeatures`) eine diverse Menge von **K = 8–16 Start-Genomen inkl. `FilterSpec`** vorhersagen.
- **Input-Vektor (~480–512 Floats, 0 zusätzliche Feature-Berechnung):**
  - `erb_grid_16x24` (`384` Werte — Zeit×Frequenz-Fingerabdruck des Instruments)
  - `sust_fine_spec[48]` (`48` Werte — feine harmonische/formantische Struktur)
  - `chroma_vec[12]` (`12` Werte)
  - Skalare: Attack-/Decay-/Release-Hüllkurvenwerte, `tonal_strength`, `spectral_flatness`, `crest`, `vib_depth`/`vib_rate`, `midi_pitch`, `gate_sec`, `velocity_dyn`, `is_6581`, `multispeed` (~`32` Werte).
- **Modellarchitektur (kompakt, ~1–3 Mio. Parameter, ~2–6 MB in FP16):**
  - Kleiner 2D-CNN-Encoder über `erb_grid_16x24` (`16×24`) + MLP-Branch für `sust_fine_spec` + Skalare.
  - Gemeinsamer Latent-Vektor (`dim = 256` oder `512`).
  - **Multi-Hypothesis / Top-K-Kopf** (z. B. `K = 8` parallele Parameter-Heads mit Winner-Takes-All-/Best-of-K-Loss, um das One-to-Many-Problem der SID-Synthese abzubilden):
    - Diskrete Logits: Wellenform-Sequenz (`wt_wave[0..3]`), Filtermodus (`Off/LP/BP/HP/Notch/Comb`), `has_vib`, `ringmod`/`sync`-Flag.
    - Kontinuierliche/gequantelte Parameter: `AD`, `SR`, `pt_init`, `pt_att_delta`, `filt_cutoff`, `filt_res`, `filt_env_step`, `ring_mod_ratio`.
- **Integration in `SidFontBuilderService` / `search_1v.rs`:**
  - Erzeugt in **`< 0,5 ms`** auf Tensor Cores die Top-K-Seeds (Dry + Filtered) und speist sie direkt neben den analytischen Seeds in `optimize_instrument_sa_multi_seed_ex` ein.
  - **Effekt:** Der 500-Kandidaten-Coarse-Sweep + frühe SA-Exploration schrumpfen stark; `Filtered1v` und `Cross2v`-Anchors starten deutlich näher am Optimum.

### Stufe 2: Neural Surrogate Filter (Forward-Loss-Prädiktor für SA & Cross-SID) `[PROTOTYP]` / `[OFFEN]`

- **Aufgabe:** Bewertet `N = 1.024–4.096` mutierte Kandidaten-Genome in `< 0,3 ms` auf Tensor Cores und gibt `(pred_loss, uncertainty)` zurück.
- **Architektur (Bi-Encoder / Cross-MLP, ~0,5–1,5 Mio. Parameter):**
  - `Ref-Encoder`: berechnet `z_ref` **einmal pro Zelle** (`dim = 256`).
  - `Genome-Encoder`: kodiert `(SidGenome, FilterSpec)` (+ bei Cross-SID den Fixed-Layer-Feature-Vektor) zu `z_cand` (`dim = 256`).
  - `Score-Head`: kleines FP16-MLP auf `[z_ref, z_cand, z_ref * z_cand, |z_ref - z_cand|]` → skalarer Loss + Ensemble-/MC-Unsicherheit.
- **Einsatz im Optimierer:**
  - Pro SA-Schritt oder Cross-SID-Polish: `2.048` Mutationen erzeugen → Surrogat bewertet alle `2.048` in `< 0,3 ms` → nur die **Top-96 + 32 High-Uncertainty-Kandidaten** gehen an die echte `resid_fp_render_fused`-Pipeline.
  - **Sicherheitsgarantie (Zero-Guardrail):** Akzeptanzentscheidungen, Pareto-Pruning und finale Tier-Losses verwenden **ausschließlich** die exakte reSID-FP-Physik. Ein schlechter Surrogat-Treffer kann die Qualität niemals verschlechtern, sondern höchstens die Konvergenz verlangsamen.

---

## 3. Trainingsdaten-Pipeline (Self-Supervised + Real-World Fine-Tuning)

ChipForge besitzt den idealen Datengenerator bereits nativ auf der RTX 4090 (`> 20.000` SID-Noten/Sekunde):

1. **Datensatz A – Self-Supervised Synthetic SID (2–5 Mio. Patches, Generierungszeit ~3–5 Min.):**
   - Neuer CLI-Subcommand in `ChipForge.Tools`: `sidfont-gen-ml-dataset --count 3000000 --chip 8580 --out dataset.bin`.
   - Erzeugt strukturell valide, diverse SID-Genome (1V Dry, 1V Filtered inkl. Sweeps, 2V/3V Cross-SID, Drums) über die bestehenden Sanitizer (`sanitize_pulsetable`, `enforce_nohr_noise_invariant`, `sanitize_drum_genome`).
   - Rendert auf der RTX 4090 in großen Batches (`N = 4096`) und speichert kompakte `(AudioFeatures_fp16, SidGenome, FilterSpec)`-Records.
   - **Vorteil:** Perfekte Ground-Truth-Paare ohne manuelles Labeling; lehrt das Netz die exakte Physik von MOS 8580 / 6581.
2. **Datensatz B – Real-World SF2 Domain-Adaptation (aus echten `.sidfont`-Bänken):**
   - Extrahiert alle bereits optimierten `(SF2-Referenz-AudioFeatures → Best-Tier-Genome + exakter Loss)` sowie archivierte Zwischenkandidaten aus bestehenden `.sidfont`-Dateien und SF2-SoundFonts.
   - Schließt den Domain-Gap zwischen akustischen SF2-Instrumenten (Piano, Violine, Brass, Percussion) und synthetischem SID-Audio.
   - Für **Stufe 2 (Surrogat)** zusätzlich gezielt Negativ-/Mutations-Paare rund um echte Optimierungstrajektorien loggen, damit die Rangkorrelation im feinen Polish-Bereich (`loss 0.2..1.2`) hoch bleibt.

---

## 4. Inferenz-Integration (Runtime-Optionen)

| Option | Vorteile | Nachteile | Empfehlung |
|---|---|---|---|
| **A: Prototyp über `Microsoft.ML.OnnxRuntime.Gpu` (C#)** | Sofort startklar nach PyTorch-Export (`torch.onnx.export`), nutzt TensorRT/CUDA-EP automatisch mit FP16 Tensor Cores. | Große Runtime-Abhängigkeit (~200–400 MB) im Deployment. | **Ideal für Phase 1–2 (Machbarkeit & A/B-Benchmark).** |
| **B: Nativer CUDA-WMMA-Inferenzkernel in `native/chipforge_dsp/cuda/` `[OFFEN]`** | **0 externe Dependencies**, nur ~2–6 MB `.bin`-Gewichtsdatei neben `resid_fp_batch.ptx`, läuft direkt im bestehenden 8-Stream-Pool auf der GPU (keine H2D/D2H-Umwege). | Einmalige Implementierung eines kleinen FP16-MLP/CNN-Kernels (oder `cublasLtMatmul`-Binding). | **Ziel-Architektur für Produktion `[OFFEN]`.** |

---

## 5. Qualitäts- & Erfolgsmetriken (Go/No-Go-Gates)

- **Stufe 1 (Seed Predictor):**
  - *Gate 1:* Beste aus `K = 16` vorhergesagten Seeds schlägt ohne jede SA-Iteration im Median den bestehenden analytischen Seed + Coarse-Sweep auf einem ungesehenen Holdout-Set aus 32 GM-Instrumenten.
  - *Gate 2:* Mit Neural Seeds erreicht `Search1v` bei **50 % reduziertem SA-Budget** denselben oder besseren Loss auf dem 4-Zellen- & 20-Zellen-Benchmark.
- **Stufe 2 (Surrogate Filter):**
  - *Gate 3:* Spearman-Rangkorrelation $\rho \ge 0.92$ zwischen Surrogat-Score und exaktem `compute_patch_loss_ms` auf ungesehenen SF2-Referenzen.
  - *Gate 4:* Messbare End-to-End-Beschleunigung (`≥ 1,5×` zusätzlich auf Melodic) bei **0,000 Qualitätsregression**.

---

## 6. Phasenplan & Aufwandsabschätzung

| Phase | Inhalt | Geschätzter Aufwand |
|---|---|---|
| **Phase A – Dataset-Exporter** | `sidfont-gen-ml-dataset` in Rust/CLI (GPU-Batch-Render von 2–3 Mio. synthetischen SID-Patches + Export aus `.sidfont`-Dateien als kompaktes Binärformat). | ~0,5–1 Tag |
| **Phase B – Training-Pipeline (Python/PyTorch)** | Eigenes Skript unter `tools/ml/` für Seed-Predictor (Stufe 1) & Surrogat (Stufe 2) mit AMP (`bfloat16`/`float16`) auf RTX 4090 (~15–30 Min. Trainingszeit pro Modell). | ~1–2 Tage |
| **Phase C – ONNX-Prototyp & A/B-Benchmark** | Einbindung in `SidFontBuilderService` hinter einem Feature-Flag (`--neural-seeds`), harte Messung gegen die aktuelle Baseline auf Holdout-Instrumenten. | ~0,5–1 Tag |
| **Phase D – Nativer CUDA-WMMA-Kernel `[OFFEN]`** | Export der finalen FP16-Gewichte in kompakte `.bin`-Datei + direkter Tensor-Core-Inferenzkernel in `native/chipforge_dsp/cuda/` (ohne ONNX/PyTorch-Runtime). | ~1–2 Tage |

---

## Status & Vorgemerkte Ausbaustufen (Stand Runde 3+)

- **Stufe 1 – Neural Seed Predictor (`native/chipforge_dsp/src/nn_seed.rs`) `[IMPLEMENTIERT]`:**
  - `NN_Any@0` schlägt `Base@0` in **50 %** der Fälle bereits ohne eine einzige SA-Iteration.
  - `NNSA150_Any` erreicht **100 %** Win-Rate gegenüber `BaseSA300` sowohl auf **MuseScore** als auch auf **FluidR3** — bei **halbem SA-Budget**.
  - Statt ONNX Runtime oder externer DLLs läuft die Inferenz direkt in **`chipforge_dsp`** als **Pure-Rust `.cfnn`-Engine** (`nn_seed.rs`, `f16`-Gewichte) — damit entstehen **null externe Runtime-Dependencies**.
- **Stufe 2A – Grüne-Wiese-`CrossSid2v` (`native/chipforge_dsp/src/autotune/greenfield_2v.rs`) `[IMPLEMENTIERT]`**
- **Stufe 2B – Reverse-Discovery (`discover_score_batch` in `greenfield_2v.rs`) `[IMPLEMENTIERT]`**
- **Stufe 2C – `1-Tap-Markov`-Frame-Surrogat (`examples/frame_surrogate_proto.rs`, `tools/ml/train_frame_surrogate.py`) `[PROTOTYP]`**
- **`Audio2Sid`-Pipeline (`tools/audio2sid_proto.py`) `[PROTOTYP]`**
- **Nativer CUDA-WMMA-Inferenzkernel (`native/chipforge_dsp/cuda/`) `[OFFEN]`**
- **Vorgemerkt `[OFFEN]`:** Layer-2-Residual-Retraining nach weiteren SidFont-Trainingsrunden (sobald mehr `cross_sid_2v`-Paare aus produktiven Durchläufen vorliegen).

---

## 7. Konsolidierte Erweiterung (Stufe 2A–2C): Faktorisiertes `28D`-Codebook, Grüne-Wiese-Multi-SID & `1-Tap-Markov`-Frame-Surrogat

Aus einer vertieften DSP-/GPU-Analyse (inkl. `8580`-Hardware-Faktorisierung und Reverse-Discovery) ergeben sich drei komplementäre Ausbaustufen, die sowohl das **„1V-Kompromiss-Kleben“ bei Multi-SID/RingMod** als auch den **`72–77 %`-`reSID-fp`-Bottleneck im SA-Loop** gezielt angreifen — bei weiterhin **100 % finaler Verifikation über `reSID-fp` + `loss.rs`**:

### Stufe 2A: Trainingsfreies `28D`-Physik-Codebook (`8580`) & Grüne-Wiese-`CrossSid2v` `[IMPLEMENTIERT]` (`greenfield_2v.rs`)
- **Faktorisiertes `8580`-Modell ($D \odot |H_{\text{LUT}}|$):**
  - **Dry-Codebook:** `515` relative Obertonvektoren (`3` ohne PW + `4 × 128` PW-Stufen), extrahiert aus den exakten 12-Bit-DAC-Tabellen von `reSID-fp` (`wave8580_PST` usw.), ergänzt um **`256` Hard-Sync-Dry-Vektoren** ($4\text{ Wellen} \times 64\text{ Sync-Ratios } r = f_1/f_3$ bei stummem Master V3).
  - **Filter-LUT (~14 MB VRAM):** Einmalig per Impulsantwort aus `reSID-fp` gemessene Betragsfrequenzgänge über `7 Modi × 128 Cutoffs × 16 Resonanzen` (komplexe SVF-Summation wegen $180^\circ$-Gegenphase von LP/HP beim Notch).
  - **`28D`-Power-ERB-Repräsentation:** `24` ERB-Bandleistungen + `4` Subband-Rauschleistungen (unharmonische Energie zwischen $k \cdot f_0$). Ein statischer `0x81`-Noise-Block (mit fester LFSR-Taktrate unabhängig von $f_0$) konkurriert direkt im selben Matrix-Lookup.
  - **Multi-Resolution-Frontend:** Kausale/asymmetrische ERB-Bank für `0–40 ms` (scharf genug für `2x`/`4x` Multispeed-Transienten), Wechsel auf `40-ms`-Hann ab `> 40 ms`.
- **Grüne-Wiese-`CrossSid2v` ohne `1V`-Anker (`< 0,05 ms`):**
  - Lineare Leistungsaddition zweier unabhängiger 8580-Chips: $P_{\text{mix}} = w_1 P_1 + w_2 P_2$ mit $w_i = (\text{vol}_i / 15)^2$.
  - **Diversifizierte Paar-Suche:** Ziehe $K = 256$ Kandidaten über 4 Teilmasken (*Low-Body*, *High-Formant*, *Attack 0–40 ms*, *Under-Approximation*) und prüfe alle $\binom{256}{2} = 32.640$ Paare gleichzeitig im Fused-CUDA-Kernel.
  - **Vorab-gewichtete $2\times 2$-NNLS + 3-Punkt-`log1p`-Stencil:** Band-Skalierung $\gamma_b = (T_b + \epsilon)^{-0.85}$ mit $\epsilon \approx 0,02\dots 0,05 \cdot \max_b(T_b)$ außerhalb der Paarschleife ($O(K)$), geschlossene $2\times 2$-NNLS + Normierung $\text{vol}_{\max} = 15$, sowie direkter `log1p`-Loss-Check in Registern über $\{v^*-1, v^*, v^*+1\}$. Top-K diverse Paare gehen als Start-Seeds in `refine_cross_sid_variants_ex`.
- **Drum-Seeding (`drums.rs`) per Pitch-Viterbi:**
  - Grobe Pitch-Spur $\hat{n}(t)$ per Kurzzeit-Autokorrelation schätzen $\to$ dynamische Projektion auf lokales Fenster $\hat{n}(t) \pm 3$ Halbtöne + `0x81`-Noise (`< 0,3 ms`) $\to$ gerichteter Pitch-Viterbi (`0x81 → 0x41/0x11` kostenfrei in Ticks 0–2, Abwärts-Drop minimal, Aufwärtssprung hoch bestraft).

### Stufe 2B: Umgekehrte Eimer-Suche (Reverse Discovery) für `RingMod` & `SameChip2v` `[IMPLEMENTIERT]` (`discover_score_batch`)
- **Warum:** RingMod (`0x14/0x34/0x54/0x74`) erzeugt nichtlineare Seitenbänder $\vert f_1 \pm (2m+1)f_3\vert$, die nicht über $|D|\cdot |H|$ faktorisieren.
- **3 getrennte Register-Buckets (`low / mid / high`):** Alle ~800 SF2-Zielvektoren belegen in FP16 nur ~`0,7 MB` (passen komplett in den 72-MB-L2-Cache der RTX 4090). Dennoch werden Zufalls-Patches **pro Register-Anker** ($f_{\text{anchor}} \in \{\text{C3, C4, C5}\}$) mit konditionierten Parametern gesampelt ($r \le 3848\,\text{Hz}/f_{\text{anchor}}$ gegen das `$FFFF`-Limit, Cutoff log-uniform in $[0,4 f_{\text{anchor}}, \min(12\,\text{kHz}, 16 f_{\text{anchor}})]$, Ratio-Sampling 50 % um musikalische/metallische FM-Verhältnisse + 50 % log-uniform).
- **Amortisation:** Jeder gerenderte `reSID-fp`-Kandidat wird per FP16-GEMM gegen alle ~270 Ziele seines Register-Buckets gleichzeitig gescort und speist pro Ziel einen nach Ratio-Klasse diversifizierten **Top-16-Min-Heap** als Warm-Start für den SA-Loop.

### Stufe 2C: Gelerntes `1-Tap-Markov`-Frame-Forward-Surrogat (`8580` & `6581`) `[PROTOTYP]` (`frame_surrogate_proto.rs` / `train_frame_surrogate.py`) — CUDA-WMMA-Kernel `[OFFEN]`
- **Architektur (`4 × 256` FP16-MLP, ~200k Parameter):** Prädiziert aus `(Wave, PW, Cutoff, Res, Mode, Env, f0)` plus `t-1`-Übergangskontext (`delta_cutoff`, `prev_env`, `wave_or_gate_changed`, `tick_ms`) direkt den `28D`-Power-ERB-Vektor des Frames `t`.
- **Vorteile gegenüber Vollnoten-Surrogat:**
  - Kein RNN nötig $\to$ alle 16 Zeitschritte von `100.000` SA-Mutationen laufen in **einem Batch-GEMM (`< 0,5 ms`)** als Speculative-SA-Vorfilter (nur Top-3 % gehen an `reSID-fp`).
  - Funktioniert identisch für **8580 und 6581** (inkl. FET-Verzerrung und Cutoff-Drift).
- **Trainings-Invariante:** Datensatz zwingend aus kompletten **16-Tick-Zufallstrajektorien** durch das produktive `16×24`-ERB-Frontend schneiden (nicht aus isolierten Kaltstart-Frames), damit SVF-Ringing ($\tau = \frac{Q}{\pi f_c}$) und Fenster-Überlappung exakt mitgelernt werden.

---

## 8. Ergänzende Pipeline-Upgrades (Release, `Audio2Sid`, Song-Export)

Aus demselben Analyse-Dialog ergeben sich drei unmittelbar anschlussfähige Verbesserungen für die angrenzenden Pipeline-Schichten:

1. **Release-Slope-Kaschierung (`loss.rs`, `CrossSid2v`, GT2-Export):**
   - **Asymmetrischer $T_{15}$-Loudness-Loss:** Fit des 4-Bit-Release-Nibbles auf die ersten `12–15 dB` Abfall im `log1p`-Raum mit Strafe gegen zu frühes Abreißen ($\lambda_{\text{too\_short}} \approx 4 \cdot \lambda_{\text{too\_long}}$) gegen die grobe Lücke zwischen `$8` (300 ms) und `$9` (750 ms).
   - **Gestaffeltes Dual-Release (`R_1 ≠ R_2`):** Bei zweistimmigen Pads/Strings/Effekten unterschiedliche Release-Stufen für Oberton-Layer (`$8`) und Body-Layer (`$9`/`$A`) wählen $\to$ stufenlose effektive Zwischen-Abklingzeiten.
   - **Post-KeyOff `PTBL`/`FTBL`-Ausblenden:** Da `PTBL`/`FTBL` nach `KeyOff` weiterlaufen, lassen sich längere Stufen (`$9`/`$A`) per `9xx`/`Axx` auf der `KeyOff`-Zeile über schmaler werdende Pulsbreite (`→ 0x040`) und sinkenden LP-Cutoff geräuschlos ausblenden (reiner GT2-Standard).
2. **`Audio2Sid` (`tools/audio2sid_proto.py`) `[PROTOTYP]`:**
   - **Direktes Stem-Matching:** Statt über starre GM-Programme zu gehen, separierte Stems als medianen `28D`-Prototyp (bzw. $K=2..3$ K-Means bei wechselnden `other`-Parts) direkt gegen eine vorindizierte `.sidfont`-Bank matchen + 30 Surrogat-Schritte feinschleifen.
   - **Oktav-Parität im Pitch-Viterbi:** Emissionsstrafe bei `E_odd / E_total < 0,15` (fängt $-1$-Oktav-Abstürze ab) sowie Erkennung scheinbarer `4D-HNR`-Einbrüche bei $+1$-Oktav-Sprüngen + 2-Pass-Timbre-Prior.
   - **Arpeggio-Erkennung & C64-Faltung:** Zyklische Begleit-Arpeggios (Lag-Autokorrelation + starre IOIs + fehlendes Vibrato) direkt in ein **1-stimmiges SID-Wavetable-Arpeggio** falten, um einen Hardware-Kanal für die echte Lead-Melodie freizugeben.
3. **Tabellen-Kompression (< 255 Zeilen) & Filter-Souveränität (`Stage3Fx.FilterSovereignty.cs`, `TablePruner.cs`):**
   - **Lossless `0xFF`-Suffix-Sharing:** 1-Zeilen-Routing-Header (`90 F1 / 90 F2 / 90 F4`) abspalten und identische Sweep-/Loop-Rümpfe per `FF shared_body` teilen (`~35–50 %` Zeileneinsparung), gefolgt von salienz-gewichteten `28D`-Rate-Distortion-Merges bei Bedarf.
   - **`Dry-Twin`-Filter-Timeline-Viterbi (`< 2 ms`):** Jede `SidFontCell` liefert mit `dry_1v` und `filtered_1v` bereits die exakten **Filter-Entzugskosten** $\Delta E_i = \mathcal{L}(\text{dry\_1v}) - \mathcal{L}(\text{filtered\_1v})$. Ein DP/Viterbi über die Song-Ereignissegmente entscheidet pro Note zwischen Filter-Besitz und artefaktfreiem `DryTwin` (mit hoher Strafe auf Routing-Wechsel bei gehaltenem Gate und Sweep-Abbruch).
