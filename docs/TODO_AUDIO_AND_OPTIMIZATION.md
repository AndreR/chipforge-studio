# TODO: Offene Audio-, Optimierungs- & CLI-Erweiterungen

Diese Datei dokumentiert geplante, noch offene Verbesserungen für die Konvertierungs-, Optimierungs- und Qualitätssicherungs-Pipeline in ChipForge Studio.

---

## 1. Post-Export-Audio-Audit für fertige `.sid`-Dateien (`verify-audio`)

- **Ziel:** Automatisierter Voll-Song-Qualitätscheck, der eine fertig exportierte `.sid`-Datei (über die interne reSID-fp-Engine bzw. `StatefulSidChip`) gegen das zugehörige MIDI+SF2-Referenzaudio vergleicht.
- **Prüfmetriken:**
  - Clipping / Peak-Übersteuerung und DC-Offset.
  - Unerwartete Silence-Drops / abgebrochene Stimmen.
  - Sektionsweise Lautstärke-Balance (LUFS-Ausreißer, fehlende Begleitstimmen).
  - Spektrale Drift / Filter-Fehlabstimmungen über den gesamten Songverlauf.
- **Geplanter Ort:**
  - Core-Service in `src/ChipForge.Core/` (wiederverwendbar in Tests & CLI).
  - Neues CLI-Kommando in `tools/ChipForge.Tools/Commands/` (z. B. `verify-audio`).

---

## 2. CLI-Ordner-Benchmark mit Qualitäts-Ranking (`--eval-dir`)

- **Ziel:** Batch-Auswertung ganzer MIDI-Verzeichnisse direkt über `ChipForge.Tools` analog zur Score-Übersicht in der GUI (`ConversionController`).
- **Umfang:**
  - Rekursive Konvertierung aller `.mid`/`.midi`-Dateien eines Verzeichnisses in ein temporäres Arbeitsverzeichnis.
  - Ausgabe einer sortierten Gesamttabelle mit `QualityScoreReport` (Gesamtscore, Tier `S/A/B/C`, 3V-Polyphonie, Ambitus, Rhythmik, Spieldauer, RAM/ZX02-Größe) sowie optionalem JSON/CSV-Export für Regressionsvergleiche.
- **Geplanter Ort:**
  - Erweiterung von `tools/ChipForge.Tools/Commands/ConvertCommand.cs` oder eigenes Kommando `EvaluateCommand.cs`.

---

## 3. Volle Joint-Mix-Patch-Ko-Optimierung (Step 2d) im Live-Autotuner

- **Aktueller Stand:**
  - Im nachgelagerten `SongMixPostOptimizer` (`src/ChipForge.Core/MixOptimization/SongMixPostOptimizer.cs`) ist die polyphone Joint-Mix-Patch-Ko-Optimierung (Sustain-Balance, Pulsbreiten-Separation zwischen Lead und Begleitung, Wellenform-Kontrast, Release-Tail-Kürzung) bereits umgesetzt.
  - Im direkten Live-Autotune-Pfad (`src/ChipForge.Core/RustAutotuneHook.cs`, z. B. `--autotune always` oder Konvertierung ohne `.sidfont`) optimiert Step 2d derzeit nur Cutoff/Resonanz des Sektionsfilters per RMS-Sweep.
- **Ziel:**
  - Die Joint-Mix-Patch-Ko-Optimierung aus `SongMixPostOptimizer` in eine gemeinsame Core-Komponente auslagern und auch in `RustAutotuneHook.cs` im Step 2d aktivieren.
  - Bewertung über lautstärkegewichteten polyphonen Mix-Loss (`0.55 * polyMixLoss + 0.45 * weightedVoiceLoss`).

---

## 4. Per-Note-Filter-Attack-Sweeps (Step 2e) im `SongMixPostOptimizer`

- **Aktueller Stand:**
  - `RustAutotuneHook.cs` (`RefinePerNoteFilterEnvelope`) sucht für exklusiv geroutete Einzelstimmen (`mask == 1 << voice`, harmonisch reiche Wellenformen wie Saw/Pulse, kein LFO) nach abfallenden Per-Note-Filter-Attack-Sweeps (~40/80/140 ms).
  - `SongMixPostOptimizer.cs` bewahrt bestehende Per-Note-Filter-Sweeps aus `.sidfont`-Zellen, sucht aber nach der Trellis-Filter-Hoheitsverteilung noch nicht nach neuen Attack-Sweeps für Stimmen, die durch den Trellis exklusiven Filterbesitz erhalten haben.
- **Ziel:**
  - Optionalen Step-2e-Kurzpass am Ende von `SongMixPostOptimizer.Optimize(...)` ergänzen, strikt geschützt durch exklusiven Einzelkanal-Filterbesitz und Q-Färbungs-Regularisierer, mit Übernahme nur bei messbarem Loss-Gewinn (`>= 0.004`).
