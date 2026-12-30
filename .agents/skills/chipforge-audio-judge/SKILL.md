---
name: chipforge-audio-judge
description: Run and interpret ChipForge Audio Judge (wav, sng, ab, diff, corpus-diff, slice --probe, calibrate-hvsc) for fast psychoacoustic defect triage, anti-reward-hacking vitality gating, and multimodal root-cause verification of C64 SID audio.
---

# ChipForge Audio Judge Skill

## 1. Direct Compiled Binary Rule (Fast Loop)
Always invoke the pre-compiled Release binary directly:
```pwsh
tools\ChipForge.Tools\bin\Release\net10.0\ChipForge.Tools.exe audio-judge <mode> ...
```
**NEVER** run `dotnet run --project tools\ChipForge.Tools` during iterative tuning (avoids 1–2 s MSBuild overhead on every `slice` call). Rebuild once after code changes.

## 2. 4-Stage Token Funnel (Always Zoom Outside-In)
1. **Zoom 0 (`corpus-diff`)** — Corpus overview (`< 180 tokens` for 20 songs):
   ```pwsh
   ChipForge.Tools.exe audio-judge corpus-diff <midi_dir> --sf2 <ref.sf2> [--baseline base.cfj] [--save cur.cfj] [--limit 20]
   ```
2. **Zoom 1 (`ab` / `sng` / `wav`)** — Token-dense `CCF-1` report (capped to Top-10 clusters by default; use `--all` only when explicitly needed):
   ```pwsh
   ChipForge.Tools.exe audio-judge ab <song.mid> --sf2 <ref.sf2> [--sng <song.sng>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--model 8580|6581] [--stereo 0|1|2] [--save cur.cfj] [--momentum judge_momentum.jsonl]
   ChipForge.Tools.exe audio-judge sng <song.sng> [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--no-loop-wrap]
   ChipForge.Tools.exe audio-judge wav <file.wav>
   ```
   - Always pass `--multispeed 2|4` explicitly to `audio-judge ab --sng <file.sng>` when evaluating `2x`/`4x` `.sng` files (`ab` defaults to `multispeed=1`, unlike `sng`/`slice` which auto-detect `sng.DetectedMultispeed`).
   After editing, compare snapshots and record textual momentum:
   ```pwsh
   ChipForge.Tools.exe audio-judge diff before.cfj after.cfj --momentum judge_momentum.jsonl --note "<concise mutation summary>"
   ```
3. **Zoom 2 (`slice`)** — Delta-compressed `20 ms` / tracker-tick window (`~180–300 tokens`):
   ```pwsh
   ChipForge.Tools.exe audio-judge slice <input.mid|sng|wav> --at <t0>..<t1> [--sf2 <ref.sf2>] [--sng <in.sng>] [--voice V] [--momentum judge_momentum.jsonl]
   ```
4. **Zoom 3 (`slice --probe`)** — Multimodal probe (**ONLY** for `< 10%` ambiguous timbral cases):
   ```pwsh
   ChipForge.Tools.exe audio-judge slice <input> --at <t0>..<t1> --probe <ArtifactDir>\scratch --tag <id> [--linear-harmonics]
   ```
   Outputs:
   - `strip_<id>.png` (`768×384` RGB, exact 1 Vision-Tile, 3 panels with Set-of-Mark `[1]`, `[2]` bounding boxes)
   - `ab_<id>.wav` (`24 kHz` mono 16-bit PCM, `127-tap` `10.5 kHz` Kaiser-Sinc FIR anti-aliased, `> 75 dB` stopband)
   Read both files with `read_file` to visually/aurally verify subtle timbre or RingMod issues.

## 3. Exit Codes & Anti-Reward-Hacking `VitalityGuardrails`
| Exit Code | Meaning |
|---|---|
| `0` | Pass (0 `HIGH` defect clusters, all vitality guardrails OK) |
| `2` | `HIGH` defect cluster present or regression/new cluster in `diff` |
| `3` | `VITALITY_GUARDRAIL_BREACH` (do **NOT** accept the change!) |
| `1` | Invalid arguments or missing file |

Never "fix" harshness or masking by muffling `> 1.5 kHz` energy or shortening/dropping notes:
- `BrightnessRetention` (`> 1.5 kHz` sone share): max `-25%` drop (unless song had `HARSH_SHARPNESS`).
- `VoicedDutyCycle` (active audible voice-seconds): max `-12%` drop.
- `TransientCrestRatio` (onset-to-sustain sone crest): max `-20%` drop.

## 4. `fault_domain` Codebase Routing Table
| `DOM` Token | Primary Subsystem to Edit |
|---|---|
| `SIDFONT_PATCH_DESIGN` | `native/chipforge_dsp/` autotune / `.sidfont` patch parameters |
| `ACCOMPANIMENT_VOICE_LEADING` | `src/ChipForge.Core/` accompaniment generator / voicing |
| `ENGINE_TIMING_OR_FILTER` | GT2 `FTBL` / `ADSR` hard-restart / `$D416..$D418` filter handling |
| `VOICE_ALLOCATOR_PRIORITY` | Voice allocation / stealing / outer-voice salience weights |
| `HARDWARE_POLYPHONY_CEILING` | **Physical C64 limit (`[DO_NOT_FIX]`)** — report as `# CEILING_INFO`, never chase! |
| `UNKNOWN_EXTERNAL_WAV` | Standalone `.wav` input or `USER_REPORTED_DEFECT` note |

## 5. Psychophysical C64 Anchor Table
| Metric | Reference Anchors | Threshold |
|---|---|---|
| Sharpness (`acum`) | `1.3` = 8580 Flute, `2.05` = Hubbard Lead `[OK]` | `> 2.40` = `HARSH_SHARPNESS` |
| Roughness (`asper`) | Clean 50 Hz arp = suppressed `[OK]` | `> 0.48` (non-arp, `>= 150 ms`) |
| Prominence (`dB`) | Normal saw/pulse harmonics `[OK]` | `> 10.5 dB` (`>= 200 ms`, broadband context) |
| Static Detune (`ct`) | Symmetric 6 Hz vibrato = `[OK]` | `> 18.0 ct` (`>= 60 ms`) |
| 6581 Collapse (`dB`) | Unfiltered voice `0 dB` delta | `< -22.0 dB` (`>= 80 ms`) |

## 6. User Annotations Sidecar (`<song>.annotations.json`)
Auto-loaded alongside `<input>` (or pass `--annotations <path>`):
- `APPROVED_STYLE`: suppresses intentional creative defects (`start_sec`, `end_sec`, `factor_code`, optional `voice`, `note`).
- `USER_REPORTED_DEFECT`: injects a `HIGH`-severity regression cluster (`exit code 2`) at the human-flagged timestamp.

## 7. Position-Swapped Pairwise Judging
When asking a multimodal model to compare candidate A vs B using `ab_*.wav` probes, run both `(A, B)` and `(B, A)` orders and only accept a win if both orderings agree.

## 8. Canonical 5-Step Agent Remediation Loop (Copy-Paste Recipe)
Never feed full-song `.wav` files to `read_file`. Follow this exact closed loop:
1. **Capture Baseline Snapshot (`Zoom 1` or `Zoom 0`):**
   ```pwsh
   $aj = "tools\ChipForge.Tools\bin\Release\net10.0\ChipForge.Tools.exe"
   & $aj audio-judge ab <song.mid> --sf2 <ref.sf2> --save "$scratch\before.cfj" --momentum "$scratch\judge_momentum.jsonl"
   ```
2. **Route Top Cluster via `DOM` & `culprit`:**
   - Ignore `# CEILING_INFO` (`HARDWARE_POLYPHONY_CEILING` = `[DO_NOT_FIX]`).
   - Inspect `[CLU-1]` timestamp (`ex[1]`), `Pat/Row/Ins` or `ch/preset`, `DOM` (Section 4), and `∇_text`.
   - If temporal causality is unclear, inspect the `20 ms` delta slice (`Zoom 2`):
     ```pwsh
     & $aj audio-judge slice <song.mid> --sf2 <ref.sf2> --at <t0>..<t1> --voice <V> --momentum "$scratch\judge_momentum.jsonl"
     ```
3. **Escalate to Multimodal Probe (`Zoom 3`) ONLY for Ambiguous Timbre (`< 10%` of cases):**
   ```pwsh
   & $aj audio-judge slice <song.mid> --sf2 <ref.sf2> --at <t0>..<t1> --voice <V> --probe "$scratch\probes" --tag clu1
   ```
   Then call `read_file` on `$scratch\probes\strip_clu1.png` (`768×384` Set-of-Mark VFD strip) and `$scratch\probes\ab_clu1.wav` (`24 kHz` anti-aliased clip).
4. **Apply Targeted Fix & Rebuild Once:**
   Edit the subsystem indicated by `DOM` (never dampen global brightness or drop active notes to hide defects), rebuild `ChipForge.Tools` (and `chipforge_dsp` if Rust changed) once.
5. **Verify Delta & Guardrails (`diff` / `corpus-diff`):**
   ```pwsh
   & $aj audio-judge ab <song.mid> --sf2 <ref.sf2> --save "$scratch\after.cfj"
   & $aj audio-judge diff "$scratch\before.cfj" "$scratch\after.cfj" --momentum "$scratch\judge_momentum.jsonl" --note "<what changed>"
   ```
   - **Exit `3` (`VITALITY_GUARDRAIL_BREACH`):** Revert immediately—the fix muffled brightness, shortened duty cycle, or flattened attack transients.
   - **Exit `2` with `REGRESSED`/`NEW` cluster or `STALLED [PIVOT_STRATEGY]` in momentum:** Revert and switch strategy instead of repeating the same parameter tweak.
   - **Improved without regressions:** Keep `after.cfj` as the new baseline and check across songs via `audio-judge corpus-diff`.
