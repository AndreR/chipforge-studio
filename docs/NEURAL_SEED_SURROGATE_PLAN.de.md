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

### Stufe 1: Neural Seed Predictor (Inverse Synthesis — höchster ROI)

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

### Stufe 2: Neural Surrogate Filter (Forward-Loss-Prädiktor für SA & Cross-SID)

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
| **B: Nativer CUDA-WMMA-Inferenzkernel in `native/chipforge_dsp/cuda/`** | **0 externe Dependencies**, nur ~2–6 MB `.bin`-Gewichtsdatei neben `resid_fp_batch.ptx`, läuft direkt im bestehenden 8-Stream-Pool auf der GPU (keine H2D/D2H-Umwege). | Einmalige Implementierung eines kleinen FP16-MLP/CNN-Kernels (oder `cublasLtMatmul`-Binding). | **Ziel-Architektur für Produktion.** |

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
| **Phase D – Nativer CUDA-WMMA-Kernel (optional nach Go)** | Export der finalen FP16-Gewichte in kompakte `.bin`-Datei + direkter Tensor-Core-Inferenzkernel in `native/chipforge_dsp/cuda/` (ohne ONNX/PyTorch-Runtime). | ~1–2 Tage |

---

## Status & Vorgemerkte Ausbaustufen (Stand Runde 3)

- **Runde-3-Benchmark (Stufe 1 / Neural Seed Predictor):**
  - `NN_Any@0` schlägt `Base@0` in **50 %** der Fälle bereits ohne eine einzige SA-Iteration.
  - `NNSA150_Any` erreicht **100 %** Win-Rate gegenüber `BaseSA300` sowohl auf **MuseScore** als auch auf **FluidR3** — bei **halbem SA-Budget**.
- **Architektur-Entscheidung (Inferenz-Runtime):**
  - Statt ONNX Runtime oder externer DLLs läuft die Inferenz direkt in **`chipforge_dsp`** als **Pure-Rust `.cfnn`-Engine** (`nn_seed.rs`, `f16`-Gewichte) — damit entstehen **null externe Runtime-Dependencies**.
- **Vorgemerkt:** Layer-2-Residual-Retraining nach weiteren SidFont-Trainingsrunden (sobald mehr `cross_sid_2v`-Paare aus produktiven Durchläufen vorliegen).
- **Vorgemerkt:** Stufe 2 (**Neural Loss Surrogate**) nach Abschluss von Schritt 1–3.
