# Audio2Sid (BETA) – Architektur-Erkenntnisse & Roadmap

**Status:** `BETA` (Stand: Commit `64a3b4f` + Doku-Update auf `main`, verifiziert auf *Arcade Future – Robot Dance* (`110.03 BPM`)).
Das Tool (`tools/audio2sid_proto.py`) ist sauber auf `main` committed und jederzeit pausier- bzw. fortsetzbar.

---

## 1. Zentrale Erkenntnisse aus Analyse & Verifikation

1. **Tempo- & Beat-Grid (`beat_this` vs. RANSAC):**
   - `beat_this` (`dbn=False`, ohne `madmom`) quantisiert Schläge auf ein 20-ms-Frame-Raster (`50 Hz`) und produziert vereinzelt Sub-Beat-Doppeltrigger sowie Aussetzer.
   - Einzelne 1-Beat-IBIs verfehlen gebrochene Tempi (z. B. `110.00 BPM` = `0.54545 s` fällt ins `0.540 s` / `111.11 BPM`-Bin). Erst **2-Punkt-RANSAC über längere Beat-Spannen** (`16..128` Beats) mit `resid_rms < 0.08 * beat_sec` trifft das reale Tempo (`110.03 BPM`, `428/437` Inlier).
   - Der MIDI-Export muss direkt auf **ganzzahlige Grid-Tick-Vielfache** (`k * tick_step`, z. B. `120` Ticks bei `tpb=480, quantize=16`) schreiben statt wackelige Sekundenwerte zurückzurechnen (`exact16`: `~4 %` -> `100,0 %`).

2. **Lead-Quellenwahl & Monophonie (`Viterbi/DP` vs. Greedy `Skyline`):**
   - Eine globale `len(vocals) >= 8`-Regel sperrt `other`/`piano` für den gesamten Song aus, sobald im `vocals`-Stem ein Vocoder oder Synth-Bleed liegt — was bei instrumentalen Parts (Intro, Bridge, Break) zu langen `Lead`-Ausfällen führt.
   - **Takt-/Phrasen-basierte Salience** (RMS-Anteil + Vocal-Prior pro 4-Beat-Takt) löst das sauber auf.
   - Greedy-Scorer mit `+pitch`-Bias belohnen `+12`/`+24`-Oktavsprünge nach oben; **globales Viterbi/DP-Decoding** mit datengetriebenem Register-Zentrum und Sprung-/Oktavstrafe senkt Oktavsprünge deutlich (`Lead`: `33,3 % -> ~19 %`, `Bass`: `38,7 % -> ~31 %`).

3. **Drums, `basic-pitch` & `audio_refs.json`:**
   - `crash` (`49`) und `ride` (`51`) dürfen **nicht** vor dem Peak-Picking summiert werden (ein lauter Ride drückt alle Crashes unter `delta`); mit getrennter Detektion, HF-Bandpass (`fmin=3000 Hz`), `p98`-Normierung und längerem Attack-Fenster (`120 ms`) steigen die erkannten Becken-Hits auf *Robot Dance* von `1` auf `21` (`14` Crash + `7` Ride).
   - `p95`-Normierung darf **nicht** auf Hi-Hats/Kick/Snare angewendet werden, da sonst alle leisen Hi-Hats auf volle Lautstärke hochgezogen werden (`vel_med 69 -> 99`).
   - `basic-pitch` ignoriert ohne explizite Auswertung von `ev[4]` (Pitch-Bend-Bins à `1/3` Halbton) gebendete Synth-Noten, und in `_deglue_and_prune_track` verhinderte `lo.pitch >= 45` fälschlicherweise das Oberton-Pruning im Bassbereich.
   - `audio_refs.json`: Extrahierte Solo-Snippets können spektral um `1–2` Oktaven unter ihrem `basic-pitch`-Label liegen (Missing-Fundamental-Vocoder / Bass-Obertöne). Eine **YIN-F0-Gegenprüfung** korrigiert diese Oktavfehler automatisch vor dem Rust-Autotuning.

4. **Chords:**
   - Beat-Unterteilungs-Gruppierung, Krumhansl-Schmuckler-Tonart-Filter, `m2/M7`-Clash-Vermeidung gegen den `Lead` und Common-Tone-Halten (mit `1`-Takt-Obergrenze gegen Endlos-Kleben) halten `max_polyphony=3` sauber ein und vermeiden Akkord-„Klimpern“ ohne starre ms-Guardrails.

---

## 2. Offene Verbesserungsmöglichkeiten für künftige Sessions

### A. Audio2Sid-Transkription (`tools/audio2sid_proto.py`)
1. **Spektrale F0-/Oktav-Verifikation für Lead & Bass direkt vor/im Viterbi:** Aktuell prüft YIN nur die `audio_refs.json`-Snippets. Wenn die Oktav-Hypothesen (`p`, `p±12`) im Viterbi direkt gegen das CQT/Harmonic-Product-Spectrum des Stems gewichtet werden, lassen sich die verbleibenden ~19–30 % Oktavsprünge in Lead und Bass weiter reduzieren.
2. **Echte Rubato-/Multi-Tempo-Maps:** Wenn ein Live-Track nicht unter `resid_rms < 0.08 * beat_sec` fällt, im MIDI-Export `set_tempo`-Events je Takt schreiben, statt auf ein einzelnes Durchschnittstempo zurückzufallen.
3. **Adaptive `Lead`-Unterscheidung „echte Melodie vs. Begleit-Arpeggio“:** In rein instrumentalen Takten (`vocals`-Pausen) prüfen, ob der gewählte `other`/`piano`-Stem eine echte Lead-Kontur spielt oder nur dichte 16tel-Begleit-Arpeggios (damit ein `GM 54`-Synth-Voice-Lead nicht plötzlich als Arpeggio dudelt).
4. **UI-Kennzeichnung `BETA`:** Beim späteren GUI-Polishing den Audio2Sid-Import-Tab/Button in `ChipForge.Gui` explizit als `BETA` kennzeichnen (in dieser Session bewusst nicht angefasst, da `.sidfont`-Optimierung parallel lief).

### B. `.sidfont` / Cross-SID-Autotuning (`native/chipforge_dsp/`)
1. **Signalgetriebenes Layer-Start-Delay (`delay_frames` für Layer 2/3):**
   - Aktuell starten in `render_cross_sid_mix` (`CrossSidLayerSpec`) alle Layer synchron bei `t = 0`.
   - Für Instrumente mit echtem Doppelanschlag, Flam oder verzögertem Ensemble-Swell wäre ein kleines, **signalgetriebenes** `delay_frames` (`0..3` Frames, nur aktiv wenn die Referenz-Hüllkurve nach dem ersten Transient einen zweiten Anstieg/späten Peak zeigt) sinnvoll — exportierbar über eine führende stille Delay-Zeile in der GT2-Wavetable des Layers, ohne das GT2-Format zu ändern.
2. **Release-Slope-Gewichtung bei `compute_patch_loss` (`native/chipforge_dsp/src/loss.rs`):**
   - Bei Effekten/Pads mit weichem Ausklang (z. B. *Seashore*) kann ein kurzes Release (`$4 = 114 ms`) auf den Hauptlayern gegenüber einem langsamen SF2-Ausklang zu abrupt abreißen, weil `env_loss` über das gesamte `0..nf`-Fenster mittelt und das 4-Bit-ADSR-Raster zwischen `$4` und `$9/$A` grobe Sprünge hat. Eine gezieltere Gewichtung der Post-Gate-Off-Abklingsteigung könnte das verbessern.
