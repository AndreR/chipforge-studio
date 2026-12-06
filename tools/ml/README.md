# ChipForge Autotone – ML Prototype (Stufe 1: Neural Seed Predictor & Layer-2 Residual)

Non-destruktiver Proof-of-Concept für [NEURAL_SEED_SURROGATE_PLAN.de.md](file:///P:/GameDev/Dev/ChipForgeStudio/docs/NEURAL_SEED_SURROGATE_PLAN.de.md) — **ohne Änderungen** an der bestehenden ChipForge-Codebase.

## Enthaltene Dateien
- [ml_seed_proto.rs](file:///P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/examples/ml_seed_proto.rs): Standalone Rust/CUDA-Example (`gen`, `gen-layer2`, `dump-sf2`, `dump-sf2-specs`, `dump-layer2-specs`, `dump-sf2-l2-probes`, `eval`).
- [extract_sidfont_targets.py](file:///P:/GameDev/Dev/ChipForgeStudio/tools/ml/extract_sidfont_targets.py): Extrahiert `1.141` HVSC/GM-Priors (`hvsc_priors.bin`), `5.220` loss-gewichtete Dual-SF2-Paare (`MuseScore_General.sf2` + `FluidR3_GM.sf2`) sowie `147` Layer-2-Residuum-Paare (`cross_sid_2v`) unter **striktem Ausschluss** aller 16 Holdout-Testprogramme (`0 %` Leakage).
- [train_seed_predictor.py](file:///P:/GameDev/Dev/ChipForgeStudio/tools/ml/train_seed_predictor.py): PyTorch BF16 Tensor-Core-Trainer (`SeedPredictorV3Net`: 2D-CNN über `16×24` ERB-Grid + ResMLP, `2,893,840` Parameter, `K=24` parallele Heads, `N_TGT=22` inkl. Multi-Row-Wavetable, Best-of-K Winner-Takes-All Loss) + loss-gewichtete Stage-2-Domain-Adaptation + ONNX-Export.
- [train_layer2_residual.py](file:///P:/GameDev/Dev/ChipForgeStudio/tools/ml/train_layer2_residual.py): PyTorch BF16 Trainer (`Layer2ResidualNet`: 2-Kanal 2D-CNN über `[ref_erb, diff_erb]` + ResMLP, `1,954,256` Parameter, `K=8` Heads) für 2-Voice-Residual-Vorhersage.
- [seed_predictor.onnx](file:///P:/GameDev/Dev/ChipForgeStudio/tools/ml/seed_predictor.onnx): Exportiertes Runde-3-1V-Modell (`11.06 MB`, `K=24`, `0,285 ms` CPU-Latenz bei `batch=1`).
- [layer2_predictor.onnx](file:///P:/GameDev/Dev/ChipForgeStudio/tools/ml/layer2_predictor.onnx): Exportiertes Runde-3-Layer-2-Modell (`7.48 MB`, `K=8`).

---

## Vergleich Runde 1 vs. Runde 2 vs. Runde 3 (RTX 4090, `sr = 24000 Hz`, 16 ungesehene Holdout-GM-Programme)

| Metrik | Runde 1 (`150k` Synth, `K=8`) | Runde 2 (`400k` Synth + `1.908` SF2, `K=8`) | Runde 3 (`400k` HVSC-Prior + `5.220` Dual-SF2, 2D-CNN, `K=24`) |
|---|---:|---:|---:|
| **Modell & Parameter** | ResMLP (`~2,0M`, `K=8`) | ResMLP (`1,998M`, `K=8`) | **2D-CNN + ResMLP (`2,894M`, `K=24`, `N_TGT=22`)** |
| **BF16 Training** | `51,64 s` | `136,22 s` + `4,52 s` FT | `191,91 s` Stage 1 + `17,80 s` Stage 2 (`45` FT-Epochen) |
| **SF2 Val Accuracy (`112`-GM)** | — | `wave = 98,7 %`, `filt = 90,8 %` | **`wave = 98,8 %`, `filt = 95,7 %`, `bestK = 0.5267`** |
| **ONNX CPU-Inferenz (`batch=1`)** | `0,187 ms` | `0,182 ms` | **`0,285 ms`** (`0,990 ms` bei `batch=16` für alle `24` Seeds) |
| **`NN_Dry@0` (0 Iters, Dry)** | Mean `2.1172` / Med `1.5104` | Mean `1.7551` / Med `0.9375` | **Mean `1.3649` / Med `0.9362`** (`-35,5 %` Mean vs. R1) |
| **`NN_Any@0` vs. `Base@0` (`500+` Sweep)** | Mean `1.8208` / Med `1.1704` (`4/16`) | Mean `1.3613` / Med `0.8817` (`5/16` = `31,2 %`) | **Mean `1.2171` / Med `0.7137` (`8/16` = `50,0 %`)** |
| **`NNSA150_Dry` vs. `BaseSA300` (Dry)** | — | Mean `0.9250` / Med `0.5535` (`16/16`) | **Mean `0.9248` / Med `0.5570` (`16/16` = `100 %`)** |
| **`NNSA150_Any` vs. `BaseSA300`** | Mean `0.7993` / Med `0.4574` (`16/16`) | Mean `0.8349` / Med `0.5168` (`14/16`) | **Mean `0.7889` / Med `0.5159` (`16/16` = `100 %`, `-30,6 %` Mean)** |

### Cross-SoundFont-Generalisierung (`FluidR3_GM.sf2`, 16 Holdout-Programme)
- **`NN_Any@0` vs. `Base@0`**: `6/16 (37,5 %)`, Median `0.7174` vs. `0.6711`
- **`NNSA150_Dry` vs. `BaseSA300`**: **`15/16 (93,8 %)`**, Mean `0.9334` vs. `1.1101`, Median `0.5882` vs. `0.7076`
- **`NNSA150_Any` vs. `BaseSA300`**: **`16/16 (100,0 %)`**, Mean **`0.8205`** vs. `1.1101`, Median **`0.4590`** vs. `0.7076` (**`-35,1 %` Median** bei halbem SA-Budget)

### Layer-2 Residual (`layer2_predictor.onnx`, `K=8`) auf `MuseScore_General.sf2`
- **`NN_2V@0` vs. `1V_Best`**: `2/16 (12,5 %)` Zero-Shot-Siege (komplexe/dichte Sounds: **GM 16 Drawbar Organ** `6.2531 → 5.9909`, **GM 88 New Age Pad** `1.1910 → 1.0878`), Mean `1.6457` vs. `0.9973`, Median `1.1541` vs. `0.6186` (limitiert durch nur `147` echte `cross_sid_2v`-Trainingspaare und fehlenden SA-Mix-Abgleich im Zero-Shot).

---

## Detailtabelle Runde 3 (`MuseScore_General.sf2`, 16 ungesehene Holdout-GM-Programme)

| GM Prog | `Base@0` | `NN_Dry@0` | `NN_Any@0` | `BaseSA300` | `NNSA150_Dry` | `NNSA150_Any` | `1V_Best` | `NN_2V@0` |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `0` (Piano) | `0.5955` | `1.5025` | `1.2737` | `0.8383` | **`0.5783`** | **`0.5423`** | `0.5955` | `4.7285` |
| `4` (E-Piano) | `0.4568` | **`0.4001`** | **`0.2870`** | `0.5819` | **`0.3871`** | **`0.2870`** | `0.2870` | `0.6001` |
| `6` (Harpsichord) | `0.6829` | **`0.5515`** | **`0.5515`** | `0.6799` | **`0.4379`** | **`0.4375`** | `0.5515` | `1.3523` |
| `11` (Vibraphone) | `0.7688` | **`0.6415`** | **`0.6415`** | `1.0058` | **`0.6092`** | **`0.6092`** | `0.6415` | `1.2023` |
| `16` (Drawbar Organ) | `6.2531` | `7.0238` | `6.8542` | `6.7803` | **`6.1937`** | **`5.9981`** | `6.2531` | **`5.9909`** |
| `19` (Church Organ) | `0.8050` | `0.9612` | `0.9612` | `0.7932` | **`0.6588`** | **`0.6665`** | `0.8050` | `1.2024` |
| `24` (Nylon Guitar) | `0.6254` | `0.6953` | **`0.3669`** | `0.6501` | **`0.4400`** | **`0.2568`** | `0.3669` | `0.8713` |
| `33` (Finger Bass) | `0.6595` | `1.1259` | `1.1259` | `0.7251` | **`0.5032`** | **`0.5032`** | `0.6595` | `2.4902` |
| `40` (Violin) | `1.1437` | `1.7244` | `1.7244` | `0.6034` | **`0.6028`** | **`0.5602`** | `1.1437` | `1.2325` |
| `48` (Strings) | `0.8231` | **`0.7485`** | **`0.5799`** | `0.7554` | **`0.5902`** | **`0.3462`** | `0.5799` | `1.4922` |
| `56` (Trumpet) | `0.5386` | `1.0666` | `0.5502` | `0.5335` | **`0.5124`** | **`0.0972`** | `0.5386` | `0.6668` |
| `65` (Alto Sax) | `0.6756` | `0.8346` | **`0.5958`** | `0.6581` | **`0.5358`** | **`0.3486`** | `0.5958` | `0.6448` |
| `73` (Flute) | `0.4280` | `0.4743` | **`0.2306`** | `0.5594` | **`0.4061`** | **`0.1336`** | `0.2306` | `0.6959` |
| `80` (Square Lead) | `0.7310` | `0.9112` | `0.9112` | `0.6407` | **`0.5277`** | **`0.5287`** | `0.7310` | `1.1058` |
| `81` (Saw Lead) | `0.9776` | `1.0088` | **`0.7860`** | `1.1285` | **`0.9051`** | **`0.6541`** | `0.7860` | `0.9679` |
| `88` (New Age Pad) | `1.1910` | `2.1684` | `2.0339` | `1.2461` | **`0.9092`** | **`0.6525`** | `1.1910` | **`1.0878`** |
| **Mean** | `1.0847` | `1.3649` | `1.2171` | `1.1362` | **`0.9248`** | **`0.7889`** | `0.9973` | `1.6457` |
| **Median** | `0.7069` | `0.9362` | `0.7137` | `0.7025` | **`0.5570`** | **`0.5159`** | `0.6186` | `1.1541` |

## Fazit
1. **Runde 3 setzt sich klar an die Spitze:** Mit `2D-CNN + ResMLP`, `K=24`, HVSC-Priors und loss-gewichteter Dual-SF2-Domain-Adaptation gewinnt `NN_Any@0` jetzt **50 % (8/16)** aller Zero-Shot-Vergleiche gegen den `500+`-Coarse-Sweep (Median `0.7137` vs. `0.7069`), und `NNSA150_Dry` sowie `NNSA150_Any` schlagen `BaseSA300` **16/16 (100 %)** bei halbiertem SA-Budget (`-30,6 %` Mean Loss).
2. **Starke SoundFont-Generalisierung:** Auf `FluidR3_GM.sf2` erreicht `NNSA150_Any` ebenfalls **16/16 (100 %)** Siege bei `-35,1 %` Median-Loss.
3. **Nächster logischer Schritt:** Integration des `K=24` 1V-Seed-Predictors (`0,285 ms` CPU-Latenz) als Ergänzung zum analytischen Seed-Pool in `Search1v` / `Filtered1v`. Für Layer-2 (`layer2_predictor.onnx`) sollte der Vorschlag entweder erst nach kurzer SA-Mix-Optimierung (`layer_vol`/`detune`) bewertet oder mit mehr als `147` echten `cross_sid_2v`-Paaren trainiert werden.
