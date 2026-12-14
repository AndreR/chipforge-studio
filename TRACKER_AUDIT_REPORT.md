# ChipForge Studio — Greenfield Chiptune/SID Tracker Audit Report

**Audit Date:** 2026-12-14  
**Scope:** Read-only architectural, DSP, and UX audit of `ChipForgeStudio` from the dual perspectives of a **Veteran Chiptune/SID Tracker Composer** (GoatTracker 2, SID Factory II, CheeseCutter, Furnace, FastTracker II, Renoise) and a **Principal Audio Software & UX Architect**.  
**Execution Strategy:** After mapping the repository (`193` C#/AXAML files across `ChipForge.Cli`, `ChipForge.Core`, `ChipForge.Gui`, plus `42` Rust/CUDA files in `native/`), the audit was delegated to **four specialized read-only research subagents** running in parallel across the core functional domains:
1. *Pattern Editor, Keyboard UX & Project Initialization* (Criteria A, B, G)
2. *SID Sound Design, Instruments, Tables & Effects* (Criteria D, G)
3. *Song Structure, Arrangement, Timing, Playback & Debugging* (Criteria C, E)
4. *State Management, Persistence, Export & Undo/Redo* (Criteria F, G)

All findings were synthesized, cross-checked, and deduplicated into this unified report.

---

## 1. Executive Summary & Greenfield Readiness Assessment

### Overall Verdict: **NOT READY for Greenfield Composition at Public GitHub Launch**

ChipForge Studio has an **impressive low-level foundation**: a genuine Rust `reSIDfp` audio engine (`native/chipforge_dsp/src/audio_player.rs`) with 1–3 SID support, mixed 6581/8580 chip models, multi-speed (0.5×–16×), hardware-accurate Hard-Restart timing, a 60fps Skia scope/meter HUD (`VoiceScopeStrip`, `ScopeStageView`), live GT2 RAM/raster budget estimation, and multi-subtune `.sng` plumbing.

However, the studio's **converter heritage dominates both the UI and the export pipeline**. A composer starting from a blank project today hits multiple **showstopper defects**:
1. **Exporting a scratch song discards all custom instruments:** `ConversionPipeline.ConvertStandaloneSong` (`src/ChipForge.Core/Pipeline.cs:542-560`) ignores `PreviewAudioService`'s custom Synth instruments/tables and replaces them with the 71-patch built-in GM converter bank (`SidTables.BuildTablesAndInstruments`), so `.sng`/`.sid`/`.prg` exports sound completely different from the live preview.
2. **Orderlist & Modulation Tables are read-only:** Composers cannot type pattern IDs into the Order Matrix (`TrackerOrderMatrixControl.cs`), edit per-order repeats/transposes, set custom loop points (`0xFF <pos>` is hardcoded to `0x00`), or edit multi-row **PTBL**, **FTBL**, or **STBL** tables anywhere in the UI.
3. **Broken Jam/Preview & missing core tracker ergonomics:** PC keyboard jamming is disabled when `IsEditMode == false` (`TrackerGridControl.cs:1039`), FX Assistant vibrato presets (`414`/`426`/`43A`) fail silently on scratch songs because `STBL` is empty, `0x07` Set Wave is unimplemented in Rust playback, and Undo/Redo only exists in `TrackerViewModel` (missing in `SynthViewModel`, `ArrangementViewModel`, `TracksViewModel`, `TimelineViewModel`, and `ProjectSession`).

### Category Scorecard (1 = Broken/Missing, 5 = Release-Grade)

| Cat | Domain | Score | One-Sentence Justification |
| :-: | :--- | :---: | :--- |
| **A** | **Time-to-First-Note & Project Init** | **2 / 5** | Standalone song creation works without MIDI/SF2 and produces live audio on note entry, but the app launches into a converter-only empty state with no `Ctrl+N` / global "New Song" entry point and an unused `EnsureDefaultSidInstrumentsLoaded` helper. |
| **B** | **Keyboard-First Pattern Editing** | **3 / 5** | Physical-key QWERTY/QWERTZ note entry, sub-column cursor navigation, `Alt+Up/Down` transpose, and `Ctrl+I` linear interpolation work, but Jam mode is dead on PC keyboards, `Ins`/`Shift+Back` ignore pattern boundaries, and single-column selection, Mix-Paste, Flood, and Shrink/Expand are missing. |
| **C** | **Song Structure, Arrangement & Timing** | **2 / 5** | Multi-subtune (1–2 SIDs), multispeed (0.5×–16×), and PAL/NTSC infrastructure exist, but the Order Matrix is read-only, patterns cannot be created/cloned/split manually, loop-back order index is hardcoded to `0x00`, and `STBL` groove/swing tables have no editor. |
| **D** | **SID & Chiptune Sound Design** | **2 / 5** | Interactive ADSR and a 15-step WTBL editor exist, but PTBL/FTBL/STBL table editors, inline WTBL `$Fx` FX, per-chip `$D417` voice routing, readable Hard-Restart toggles, and `0x07` Set Wave playback are missing, while standalone export drops custom instruments entirely. |
| **E** | **Playback, Live Feedback & Debugging** | **3 / 5** | 60fps Skia scopes, VFD meters, `Alt+Space` row chord audition, and live RAM/raster budget meters are strong, but fast Mute/Solo keyboard shortcuts, Panic/All-Notes-Off, Play-from-Start shortcut, full `$D400–$D418` register inspection, and Synth MIDI-In are missing. |
| **F** | **Reliability, Safety & Workflow Integrity** | **2 / 5** | `.chipforge` atomic ZIP saving and Tracker's 100-step undo stack are solid, but 5 of 6 workspaces lack Undo/Redo, New/Template/Autosave-Restore bypass dirty-state prompts, crash-recovery is never surfaced on startup, and standalone/3-SID/PRG exports have silent truncation/mismatch bugs. |
| **G** | **Converter-Bias & Discoverability** | **1 / 5** | The default workspace, HeaderBar, StatusBar CLI preview, SynthView ("Variant Routing", `Song Autotune`, SF2 spectrogram hint), Drum Sequencer (medieval German keywords), and read-only GT2 tables overwhelmingly assume an imported MIDI/SF2 workflow, with zero bundled demo songs. |

---

## 2. Simulated Greenfield Composition Walkthrough

Below is an end-to-end trace of a composer launching ChipForge Studio to write a 3-voice SID track from scratch without touching MIDI import:

1. **Launch & Start Blank Song:**
   - App opens on `Workspace.Project` (`MainViewModel.cs:197`). Pressing piano keys makes **no sound** (`HasActiveSong == false`). `HeaderBar` shows `"Open MIDI..."` and `"Convert (F5)"`, and there is no `Ctrl+N` shortcut (`MainWindow.axaml.cs:329-385`).
   - User must discover `Tracker` (`Ctrl+5`) and click `+ New Empty SID Song` (`TrackerView.axaml:360`). This creates a 256-row song with `"Init SID"` (`#01`) and enables Edit Mode (`TrackerViewModel.SubtunesAndChords.cs:285-298`).
2. **Create Lead, Bass & Drum Instruments (`SynthView`):**
   - Switching to `Synth` (`Ctrl+4`), the top of the inspector is dominated by `"Variant Routing"` (`Keyzone`, `Velocity`, `Duration`, `Articulation`, `Pro (MIDI)`) (`SynthView.axaml:400-467`).
   - User clicks `+ Freehand` (`SynthView.axaml:267`) to create Bass and Drum patches. Naming them requires clicking away (`LostFocus` only; `Enter` does not commit at `SynthView.axaml:359`).
   - User wants to clone a Lead patch to make a slightly detuned variant, but the only clone button (`CloneCurrentAsVariant`, `SynthViewModel.cs:853-860`) forces it into a MIDI routing rule instead of an independent patch.
   - User wants to disable Hard-Restart on a legato bass or verify `0x09` Test+Gate: these are hidden inside a collapsed `"Expert: GoatTracker2 Registers (Hex)"` expander as raw hex textboxes (`SynthView.axaml:652-666`) with no bitfield checkboxes.
   - User wants to build a classic C64 snare/kick using an inline wavetable pitch drop + noise-to-pulse switch, or set up a filter sweep: `WTBL` has no inline `$Fx` FX selector (`SynthViewModel.cs:68`), `PTBL` only has a single fixed-24-tick LFO slider (`SynthViewModel.cs:1602-1613`), `FTBL` only has static Cutoff/Resonance with `$D417` hardcoded to `0x07` (all 3 voices filtered—impossible to filter only Bass while keeping Lead/Drums dry! `SynthViewModel.cs:1594`), and `STBL` doesn't exist in UI.
   - Any edits made here have **no Undo/Redo** (`SynthViewModel.cs`).
3. **Enter a 4-Bar Pattern via Keyboard (`TrackerView`):**
   - User enters notes using physical QWERTY/QWERTZ keys (`TrackerGridControl.cs:1144-1182`). Each keypress immediately triggers live SID audio (`EditSetNote` → `AuditionSidInstrument`, fixed `0.24s` gate).
   - User hits `Space` to switch to Jam/Preview mode to test a melody before recording — **silence** (`TrackerGridControl.cs:1039` returns early when `!IsEditMode`).
   - User sets Edit Step to `2`, but only `[0, 1, 2, 4, 8]` are offered in a mouse ComboBox (`TrackerViewModel.Editing.cs:79`). Stepping up/down over existing notes with arrow keys does not audition them.
   - User tries to insert a row (`Ins`) inside Bar 2: `InsertRowOnCurrentVoice` (`TrackerViewModel.Editing.cs:359-382`) shifts the entire song's voice column down, ignoring pattern boundaries.
4. **Add Arpeggio, PWM & Filter Sweep in Pattern:**
   - User opens `FX ▾` (`TrackerView.axaml:716-742`) and clicks Vibrato `414` or Filter `A01`: **nothing happens during playback** because scratch songs initialize with empty `STBL`/`FTBL` tables (`PreviewAudioService.cs:2034-2050`), so `414` reads empty `STBL[0x14]` and `A01` reads empty `FTBL[0x01]`.
   - User tries `0xy` inline arpeggio: doesn't exist (GT2 uses WTBL pointers, and `0xy` isn't emulated). User tries `7xx` to swap waveform mid-note: `Gt2Formatter` recognizes it, but `audio_player.rs:2180-2225` does not implement `0x07`.
5. **Duplicate, Vary Patterns & Arrange Loop:**
   - User looks at the Order Matrix (`TrackerOrderMatrixControl.cs`) to reuse Pattern `01` on Voice 1 while changing Voice 2 to Pattern `02`. **Impossible:** the Order Matrix is read-only click-to-seek. The `+ Dupl. / ↑ / ↓ / ✕` buttons (`TrackerViewModel.Tools.cs:555-629`) copy/move entire multi-voice bar blocks in linear `ChannelRows`, overwriting/dropping tail rows instead of managing pattern IDs per voice.
   - User tries to set a loop back to Order `02` after an Intro: `EncodeOrderlistBytes` (`PatternOptimizer.cs:286-287`) hardcodes `0xFF, 0x00` (always loops to `00`).
6. **Export `.sid` & `.wav`:**
   - User exports `.sid` via `ConversionPipeline.ConvertStandaloneSong` (`Pipeline.cs:542-560`). **Disaster:** the exported `.sid` ignores every custom instrument the user designed in `SynthView` and substitutes the 71-patch medieval/GM converter bank (`SidTables.cs`).
   - User tries to save their `.chipforge-bank.json` instruments (`TrackerViewModel.Tools.cs:381`): Pulse, Filter, and Vibrato settings are silently stripped.

---

## 3. Exhaustive Findings & Deficiencies Catalog

### Domain A: Time-to-First-Note & Project Initialization

#### [x] A-01: No Default Blank Project or Audio Engine Ready at Launch
- **Severity:** High | **Category:** A (Project Initialization)
- **Current State:** `App.OnFrameworkInitializationCompleted` (`src/ChipForge.Gui/App.axaml.cs:19-58`) opens `MainWindow` on `Workspace.Project` (`MainViewModel.cs:197`) with `HasActiveSong == false` (`ProjectSession.cs:243`) and empty `LastSidInstruments`. Meanwhile, `PreviewAudioService.EnsureDefaultSidInstrumentsLoaded` (`src/ChipForge.Core/PreviewAudioService.cs:2450-2463`) exists with zero callers.
- **Composer Impact:** Opening the app and pressing a key produces silence; all composition views (`TrackerView`, `SynthView`, `TimelineView`) show empty-state placeholders.
- **Concrete Improvement Proposal:** Add a user setting (`AutoCreateBlankSongOnLaunch`, default `true` when no startup file arg is passed) in `MainViewModel` that calls `StartNewStandaloneSong()` or `EnsureDefaultSidInstrumentsLoaded()` so the Tracker/Synth are immediately playable, or land first-time users on a clean choice card (*New Blank SID Song* / *Open Project* / *Import MIDI or SNG*).

#### [x] A-02: No Global `Ctrl+N` Shortcut or Header/Project "New Song" Action
- **Severity:** High | **Category:** A (Project Initialization)
- **Current State:** `MainWindow.OnWindowKeyDown` (`src/ChipForge.Gui/Shell/MainWindow.axaml.cs:329-385`), `HeaderBar.axaml:81-101`, and `ProjectView.axaml` have no "New Song" button or `Ctrl+N` binding. Users must navigate to `TrackerView` (`Ctrl+5`) to click `+ New Empty SID Song` (`TrackerView.axaml:360`) or `Song ▾ → + New` (`TrackerView.axaml:85`).
- **Composer Impact:** Violates standard desktop DAW/tracker muscle memory (`Ctrl+N` = New Project) and hides blank-song creation behind a secondary tab.
- **Concrete Improvement Proposal:** Bind `Ctrl+N` in `MainWindow.OnWindowKeyDown` to `ShellActions.NewStandaloneSongAsync()` (with dirty-state confirmation), add a `+ New Song` button to `HeaderBar.axaml` and `ProjectView.axaml`, and switch workspace to `Workspace.Tracker` on creation.

#### [x] A-03: Empty Standalone Song Cannot Start Transport Playback
- **Severity:** Low | **Category:** A (Project Initialization)
- **Current State:** `LoadStandaloneSidPreview` (`src/ChipForge.Core/PreviewAudioService.cs:2104-2111`) receives 0 timeline events for a blank 256-row song, calls `chipforge_audio_stop()`, and returns `0` events, leaving Transport Play inactive until at least one note is entered.
- **Composer Impact:** Minor confusion if a composer presses Play to watch the playhead scroll or record live MIDI/step notes on a blank pattern.
- **Concrete Improvement Proposal:** Allow `LoadStandaloneSidPreview` to initialize a silent loop buffer of `TotalRows * SecPerRow` when `TotalRows > 0` even if note-event count is `0`, so Transport Play/Loop/Record-while-playing work on an empty pattern.

---

### Domain B: Keyboard-First Pattern Editing & Muscle Memory

#### [x] B-01: PC Keyboard Jam/Preview Mode Is Completely Disabled When `IsEditMode == false`
- **Severity:** High | **Category:** B (Navigation & Modes)
- **Current State:** `TrackerGridControl.OnKeyDown` (`src/ChipForge.Gui/Controls/TrackerGridControl.cs:1039`) executes `if (!IsEditMode) return;` before `TryMapPianoKey` (`L1144-1182`). Only USB MIDI-In auditions when `!IsEditMode` (`TrackerViewModel.Editing.cs:139-145`).
- **Composer Impact:** Composers cannot toggle Edit Mode off (`Space`) to jam/test melodies on their computer keyboard against a playing pattern without accidentally overwriting notes.
- **Concrete Improvement Proposal:** Move `TryMapPianoKey` handling *above* the `if (!IsEditMode) return;` guard. When `!IsEditMode`, route mapped piano keys to `AuditionNoteOnly(midiNote)` (and feed `_captureRing` just like `HandleMidiKeyboardNoteOn` does at `TrackerViewModel.Editing.cs:139-145`) without writing `TrackerCellOverride`s. Add `OnKeyUp` release tracking using `autoReleaseSec: 0.0f` + `ReleaseAudition()` (matching `SynthView.axaml.cs:139-145`) so jam notes sustain until key release.

#### [ ] B-02: Arrow Navigation Stepping Does Not Audition Existing Notes
- **Severity:** Medium | **Category:** B (Note Entry & Auditioning)
- **Current State:** `TrackerViewModel.SelectCell` (`src/ChipForge.Gui/ViewModels/TrackerViewModel.cs:353-374`) updates cursor position and cell summary, but never auditions the note on `(row, ch)`.
- **Composer Impact:** When scanning patterns with `Up`/`Down` to debug wrong notes or check harmony, the composer gets no audio feedback.
- **Concrete Improvement Proposal:** Add a `"Step Audition"` toggle (or `Shift+Space` / `Enter` audition-row) in `TrackerViewModel` that calls `AuditionSidInstrument` for the cell's note+instrument when stepping with `Up`/`Down` while stopped.

#### [ ] B-03: Edit Step Limited to `[0, 1, 2, 4, 8]` Without Keyboard Shortcuts
- **Severity:** Medium | **Category:** B (Note Entry)
- **Current State:** `StepChoices` (`src/ChipForge.Gui/ViewModels/TrackerViewModel.Editing.cs:79`) only contains `[0, 1, 2, 4, 8]` in a ComboBox (`TrackerView.axaml:765-767`). No keyboard shortcuts exist to change `EditStep`.
- **Composer Impact:** Triplets (`3`, `6`), dotted rhythms, or larger steps (`12`, `16`) cannot be selected, and composers must reach for the mouse to change step size.
- **Concrete Improvement Proposal:** Expand `StepChoices` to `0..16` (or `NumericUpDown`/stepper) and bind `Ctrl+Up`/`Ctrl+Down` or `[`/`]` (or `Alt+0..9`) to adjust `EditStep` directly from the keyboard.

#### [x] B-04: `Ins` / `Shift+Back` Ripple-Shift Entire Song Instead of Respecting Pattern Bounds
- **Severity:** High | **Category:** B (Row & Block Operations)
- **Current State:** `InsertRowOnCurrentVoice` and `DeleteRowOnCurrentVoice` (`src/ChipForge.Gui/ViewModels/TrackerViewModel.Editing.cs:359-407`) shift rows across `0..snap.TotalRows - 1` on a single voice, ignoring pattern boundaries even in `SinglePattern` mode, and offer no all-voice insert/delete.
- **Composer Impact:** Inserting a row in Pattern 01 shifts every downstream bar/pattern in the entire song out of phase on that voice.
- **Concrete Improvement Proposal:** Scope `Ins` / `Shift+Back` to the active pattern's `[patStart .. patStart + patLen - 1]` range (using `FocusedPatternStartRow` / `FocusedPatternLength` or `PatternAt(ch, row)`), and add `Ctrl+Ins` / `Ctrl+Shift+Back` for all-voice row insert/delete within the pattern.

#### [x] B-05: Missing Sub-Column Selection, `Ctrl+A`, Mix-Paste, Flood/Fill, Shrink/Expand & Real Find/Replace
- **Severity:** High | **Category:** B (Row & Block Operations)
- **Current State:**
  - Selection (`TrackerViewModel.Editing.cs:150-185`) always selects entire cells `(Note+Inst+Cmd+Data)`—no single sub-column selection (e.g., FX-only).
  - No `Ctrl+A` (select track/pattern) in `TrackerGridControl.cs:942-953`.
  - Paste (`PasteAtCursor`, `L230-254`) is overwrite-only—no Mix-Paste (merge non-empty fields), Flood/Fill, or Shrink/Expand (`2×`/`0.5×` pattern density).
  - `Ctrl+I` (`InterpolateFxInSelection`, `L320-357`) is linear-only on raw bytes (not nibble-aware for `6xy` SR or `Bxy` filter).
  - `Ctrl+H` (`TrackerViewModel.Tools.cs:873-967`) only swaps instrument hex IDs across the whole song/voice; cannot find/replace notes or FX commands or scope to a selection.
- **Composer Impact:** Routine tracker tasks (fading a `Cxx` cutoff, mixing an FX column onto existing notes, halving/doubling tempo resolution, transposing a pattern via `Ctrl+A`) require tedious manual cell-by-cell typing.
- **Concrete Improvement Proposal:**
  1. Add `Ctrl+A` (cycle: current voice in pattern → all voices in pattern → entire voice).
  2. Add `SelectionSubColumnMask` (Note / Inst / Fx) so `Ctrl+C`/`Ctrl+X`/`Ctrl+V`/`Del`/`Ctrl+I` can operate on a single column.
  3. Add `Ctrl+Shift+V` (Mix-Paste), `Ctrl+F` (Flood selection), and `Ctrl+Shift+E` / `Ctrl+Shift+S` (Expand/Shrink ×2 / ÷2).
  4. Make `InterpolateFxInSelection` support nibble-wise interpolation for nibbled commands (`6xy`, `5xy`, `Bxy`) and optional exponential curve.

#### [x] B-06: Wide-Mode Sub-Column Hit-Testing & Highlighting Bug
- **Severity:** Medium | **Category:** B (Navigation & Modes)
- **Current State:** In `IsWideMode`, `GetSubColumnRect` and `HitTestSubColumn` (`src/ChipForge.Gui/Controls/TrackerGridControl.cs:1104-1142`) highlight the entire `INSTR`/`EFFEKT` field and only hit-test `InstHi`/`FxCmd`, even though `Left`/`Right` still step through `InstHi→InstLo` and `FxCmd→FxDataHi→FxDataLo`.
- **Composer Impact:** Clicking the second hex digit of an instrument or FX parameter places the cursor on the first digit, causing accidental overwrites.
- **Concrete Improvement Proposal:** Measure exact glyph offsets for `InstHi`/`InstLo` and `FxCmd`/`FxDataHi`/`FxDataLo` in `IsWideMode` just like compact mode.

#### [x] B-07: Quick Instrument Re-assignment Fails Unless Cursor Is on `InstHi`/`InstLo`
- **Severity:** Medium | **Category:** B (Row & Block Operations)
- **Current State:** `ApplyInstrumentFromDock` (`src/ChipForge.Gui/ViewModels/TrackerViewModel.Editing.cs:409-432`) only writes the instrument to the grid if `IsEditMode && SelectedSubColumn is InstHi or InstLo`.
- **Composer Impact:** Clicking an instrument in the dock while on the `Note` column (the default) does not update the current note or selection.
- **Concrete Improvement Proposal:** Add double-click (or `Ctrl+Click` / `"Apply to Selection"` button) in the Instrument Dock to assign `FocusedInstrumentId` to all note-bearing rows in the current selection (or cursor cell) regardless of `SelectedSubColumn`.

#### [x] B-08: Keyboard Layout Label Mismatch & No Keymap Remapping
- **Severity:** Low | **Category:** B (Note Entry)
- **Current State:** `TrackerGridControl.TryMapPianoKey` (`L1144-1182`) and `SynthView.OnGlobalKeyDown` (`SynthView.axaml.cs:114-124`) use `e.PhysicalKey` (good: works on QWERTY & QWERTZ), but `PianoKeyboard.KeyHints` (`src/ChipForge.Gui/Controls/PianoKeyboard.cs:21-24`) hardcodes German QWERTZ labels (`Y, S, X...`) while `Locales/Help/en.json:345` documents QWERTY (`Z–M / Q–P`). Base octave keys `,`/`.` (`TrackerGridControl.cs:1062-1073`) use logical `e.Key` instead of `PhysicalKey`. No remapping exists in `SettingsStore.cs`.
- **Composer Impact:** Non-German users see wrong key hints on the on-screen piano; international layouts with different `,`/`.` positions may have awkward octave keys.
- **Concrete Improvement Proposal:** Derive `PianoKeyboard.KeyHints` from `Loc.CurrentLanguage` (QWERTZ for `de`/`hu`, QWERTY for `en`/etc.), use `PhysicalKey.Comma`/`PhysicalKey.Period` for octave switching, and expose custom keybindings in `SettingsStore`.

---

### Domain C: Song Structure, Arrangement & Timing

#### [x] C-01: Read-Only Order Matrix & Missing Manual Pattern Lifecycle
- **Severity:** Blocker | **Category:** C (Orderlist & Pattern Lifecycle)
- **Current State:**
  - `TrackerOrderMatrixControl` (`src/ChipForge.Gui/Controls/TrackerOrderMatrixControl.cs:20-400`) only supports click-to-seek and double-click-to-SinglePattern. Composers **cannot** type pattern hex IDs into order cells, insert/delete an order slot on a single voice, edit per-entry `RepeatCount` or `Transpose` (`0xE0..0xFE`), create a new empty pattern, clone/make-unique a shared pattern, or split/merge patterns.
  - The Order Matrix's `+ Dupl. / ↑ / ↓ / ✕` buttons (`TrackerViewModel.Tools.cs:546-629`) mutate linear `ChannelRows` across all voices simultaneously by `snap.BarRows`, silently aborting `DuplicateCurrentOrderBlock` if `start + len >= snap.TotalRows` (`L559`) and leaving trailing rests on `DeleteCurrentOrderBlock`.
  - Meanwhile, `PatternOptimizer.OptimizePatternsAndOrderlists` (`PatternOptimizer.cs:150-1162`) automatically re-slices and re-numbers patterns on export.
- **Composer Impact:** A chiptune composer's core structural workflow—reusing bassline Pattern `01` across 8 bars on Voice 1 while varying lead Patterns `02, 03, 04` on Voice 2, or cloning Pattern `02` into `05` to add a turnaround—is impossible.
- **Concrete Improvement Proposal:** Make `StandaloneSongSpec` (and `.sng`-loaded songs) store **true mutable per-voice `OrderList` + `Pattern[]` data** as the primary source of truth when in manual/standalone mode (instead of regenerating patterns via `PatternOptimizer` on every render). In `TrackerOrderMatrixControl`:
  - Support direct hex typing (`00..CF`) into focused order cells, `Ins`/`Del` per-voice order slot, `Ctrl+D` / `"Make Unique"` to clone a shared pattern into the next free ID, and `Rxx` / `T±x` inline repeat/transpose editing.
  - Provide an explicit `"Optimize / Deduplicate Patterns"` tool action instead of running `PatternOptimizer` destructively on manual arrangements.

#### [x] C-02: Orderlist Loop-Back Position (`0xFF <pos>`) Hardcoded to `0x00`
- **Severity:** High | **Category:** C (Orderlist & Markers)
- **Current State:** `PreviewTrackerSnapshot.DecodeOrderList` (`src/ChipForge.Core/TrackerSnapshot.cs:854-855`) stops at `0xFF` and discards the trailing loop-back order index byte; `PatternOptimizer.EncodeOrderlistBytes` (`PatternOptimizer.cs:286-287`) hardcodes `0xFF, 0x00`.
- **Composer Impact:** Songs with an intro cannot loop back to the main verse (e.g., Order `02`)—they always restart from Order `00` (or cannot stop cleanly at song end).
- **Concrete Improvement Proposal:** Store `byte LoopOrderIndex` per channel in `SubtuneEntry` / `OrderList`, preserve it in `DecodeOrderList`, expose a Loop Marker toggle (`Ctrl+L` / right-click in `TrackerOrderMatrixControl`), and emit `0xFF, loopIndex` in `EncodeOrderlistBytes` / `DualSid.SerializeSng`.

#### [x] C-03: Pattern Length UI Restricted to 8 Presets, Song-Wide Only & `SongFlow` Mode Is Passive
- **Severity:** Medium | **Category:** C (Pattern Lifecycle)
- **Current State:** `TrackerViewModel.cs:174-208` (`SelectedColumnPatternLengthIndex`) only offers `[Auto, 8, 12, 16, 24, 32, 48, 64]` globally per column, despite GT2 supporting `1..128` rows per pattern (`DualSid.cs:333`). `ProjectEngineSpec.ChannelPatternLens` (`ProjectArchive.cs:62`) is also stored song-wide rather than per `SubtuneEntry`. Additionally, `TrackerViewMode.SongFlow` (`TrackerGridControl.cs:385`) only hides pattern borders (`showPatternBounds = false`) rather than providing a structural flow editor.
- **Composer Impact:** 128-row patterns, 6-row fills, odd-meter patterns (e.g., 20 or 28 rows), and subtune-specific pattern lengths cannot be authored, and `SongFlow` mode adds no arrangement utility.
- **Concrete Improvement Proposal:** Once true mutable patterns (C-01) are in place, expose a `1..128` Pattern Length stepper in Single-Pattern mode for the active pattern, store pattern lengths per subtune, and turn `SongFlow` into a compact orderlist-driven arrangement view.

#### [x] C-04: Multi-Subtune Management Incomplete (No Rename/Delete/Reorder; 3-SID Blocked)
- **Severity:** Medium | **Category:** C (Multi-Subtune)
- **Current State:** `TrackerView.axaml:97-103` allows switching and adding subtunes (`+ Sub`), but provides no UI to rename, reorder, clone, or delete subtunes (`ProjectSession.cs:179-235, 603-623`). Furthermore, `DualSid.SerializeMultiSubtuneSng` (`DualSid.cs:284-285`) and `Pipeline.cs:526, 544` forbid `numSids > 2`, silently dropping subtunes 2..N on 3-SID projects.
- **Composer Impact:** Game soundtrack composers cannot organize or clean up subtunes (Title, Level 1, Game Over) or export multi-subtune 3-SID packs.
- **Concrete Improvement Proposal:** Add subtune Rename/Duplicate/Delete/Move actions next to the subtune selector, and warn explicitly (or implement 3-SID subtune triplet packing in `DualSid.SerializeMultiSubtuneSng`) instead of silently dropping subtunes.

#### [x] C-05: NTSC (60 Hz) Hardcoded to PAL (50 Hz) in Multiple Core Paths
- **Severity:** Medium | **Category:** C (Timing)
- **Current State:** While `ProjectSession.VideoStandardIndex` (`ProjectSession.cs:116`) updates preview playback and PSID header byte `0x77` (`Pipeline.cs:473-478`), `SngReader.ReadBytes` (`SngReader.cs:161`) and `ChannelAllocator.ApplyExpressiveMidiTempos` (`ChannelAllocator.Tempo.cs:312`) hardcode `50.0` Hz, and `DualSid.WriteSngBodyAfterOrders` (`DualSid.cs:417`) hardcodes `sng.Add(0); // ntsc (0 = PAL)` in the GTUltra footer.
- **Composer Impact:** NTSC `.sng` exports lose their NTSC flag when reopened, and imported NTSC `.sng` files display wrong BPM/duration estimates.
- **Concrete Improvement Proposal:** Thread `bool isNtsc` through `SngReader` (reading the GTUltra footer byte), `DualSid.WriteSngBodyAfterOrders`, and `ChannelAllocator.Tempo`.

---

### Domain D: SID & Chiptune Sound Design (From Scratch)

#### [x] D-01: Standalone & `.sng` Export Completely Discards Custom/Edited Synth Instruments
- **Severity:** **Blocker** | **Category:** D / F / G (Sound Design & Export)
- **Current State:** `PreviewAudioService.LoadStandaloneSidPreview` (`PreviewAudioService.cs:1984-2065`) applies user Synth/Tracker edits via `ApplyCustomizedInstruments` (`L1271`), so preview audio sounds correct. However, `ConversionPipeline.ConvertStandaloneSong` (`Pipeline.cs:542-560`) and `ConvertStandaloneMultiSubtune` (`Pipeline.cs:627-640`) **never read `PreviewAudioService` customized instruments**—they call `SidTables.BuildTablesAndInstruments` (the 71-patch GM converter bank) for scratch songs, or re-read raw `.sng` files from disk. Even for MIDI projects, `ConversionController.ConvertAsync` (`ConversionController.cs:244-246`) only passes `PreviewAudioService.TryCreateActiveMixOverlayHook()`, so manual Synth edits made without running Mix Optimization are ignored on export. Furthermore, `TablePruner.PruneUnusedInstrumentsAndTables` (`TablePruner.cs:709-748`) forcibly rewrites `GateTimer`, `FirstWave`, and `Ad` on manual instruments.
- **Composer Impact:** Everything the composer designs in `SynthView` (or packs via `PackSelectionToSingleVoiceArpeggio`) is **completely lost** upon `.sng`/`.sid`/`.prg` export.
- **Concrete Improvement Proposal:** Pass `PreviewAudioService.ExportProjectInstruments()` (plus custom `WTBL`/`PTBL`/`FTBL`/`STBL` tables) into `ConversionOptions.CustomInstruments` for both `ConvertStandaloneSong` and `ConvertStandaloneMultiSubtune`. Bypass `TablePruner`'s `GateTimer`/`FirstWave`/`Ad` rewriting when exporting manually authored/customized instruments.

#### [x] D-02: Missing Multi-Row Editors for `PTBL` (PWM), `FTBL` (Filter) & `STBL` (Speed/Vib/Swing) + Inline `WTBL` FX
- **Severity:** **Blocker** | **Category:** D (Modulation Tables)
- **Current State:**
  - `WTBL` in `SynthView` (`SynthView.axaml:575-648`) supports up to 15 steps and a loop index, **but** cannot author inline `$F0–$FE` commands (`live_synth.rs:527-539`, `audio_player.rs:1940-1996`; imported ones render read-only as `"Special ($Fx)"` at `SynthViewModel.cs:68`).
  - **No `PTBL` editor:** `ApplyPulse` (`SynthViewModel.cs:1602-1613`) only exposes initial PW + a single LFO slider with hardcoded `PtLfoTicks = 24`, plus two bugs: `PulseWidth == 0` forces `PtPtr = 0` (disabling PWM), and existing `g.PtLen > 0` silently overrides `PtLfoSpeed`.
  - **No `FTBL` editor & hardcoded `$D417`:** `ApplyFilter` (`SynthViewModel.cs:1583-1597`) only exposes static LP/BP/HP + Cutoff + Res, hardcoding `FiltVoiceMask = 0x07` (impossible to filter only 1 or 2 voices, or use `LP+BP` `0xB0` / multi-stage filter envelopes). `ApplyFilter2` also fails to set `Current.IsPerNoteFilter = true`.
  - **No `STBL` editor:** Vibrato speed (`VibCmp`) is hardcoded (`SynthViewModel.cs:1625`), and users cannot author `STBL` entries for Vibrato (`4xx`), Portamento (`3xx`), or `FunkTempo` (`Exx`) swing pairs. Moreover, `ApplyGrooveHelper` mode `2` ("Swing Funk-Tempo", `TrackerViewModel.Tools.cs:246-312`) writes `CmdFunkTempo` `E01` at cursor—which is a no-op on scratch songs (empty `STBL`) and broken on MIDI songs because `SidTables.cs:255-264` populates `StL[0]/StR[0]` with a vibrato speed (`0x84 / 0x04`) rather than a swing tick pair.
  - In `TrackerView.axaml:480-533`, `WTBL`/`PTBL`/`FTBL` are read-only text previews.
- **Composer Impact:** Classic SID sound design—multi-stage filter sweeps, pulse-width envelopes, single-voice filtering, inline wavetable pitch slides/ADSR changes, and swing grooves—is impossible from scratch.
- **Concrete Improvement Proposal:** Replace the single-slider approximations in `SynthView` with compact, keyboard-navigable multi-row table editors for **WTBL** (including `$F0–$FE` commands + raw hex entry), **PTBL** (delta/ticks/jump), **FTBL** (mode/cutoff/res/voice mask `$D417` checkboxes V1/V2/V3/Ext + sweep/jump), and **STBL** (left/right hex bytes for vib/porta/funktempo), with shared table-pointer assignment and live table-cursor highlight during audition.

#### [x] D-03: Broken / Missing Pattern FX Commands (`0x07` Set Wave, `0x0C` Cutoff, `414` Preset, `0xy` Arp, Note Delay/Cut)
- **Severity:** High | **Category:** D (Pattern Effects)
- **Current State:**
  - `0x07` (Set Wave): Displayed by `Gt2Formatter.DescribeCmd` (`TrackerSnapshot.cs:923`), **missing** from `Gt2Constants.cs`, and **unimplemented** in `native/chipforge_dsp/src/audio_player.rs:2180-2225` (silent no-op).
  - `0x0C` (Set Filter Cutoff): Implemented in Rust (`GT2_CMD_SET_FILTER_CUTOFF = 0x0C`, `audio_player.rs:1702, 2218`), **missing** from `Gt2Constants.cs`, `Gt2Formatter.cs`, and FX Assistant.
  - FX Assistant Vibrato presets (`414`, `426`, `43A` at `TrackerView.axaml:721-723`) and Filter preset (`A01` at `L733`) reference 1-based `STBL`/`FTBL` indices that are **empty** in scratch songs (`PreviewAudioService.cs:2034-2050`), making them silent no-ops.
  - **Missing bread-and-butter chiptune FX:** No Note Delay (`Gxx`/`EDx`), Note Cut (`Sxx`/`ECx`), or inline Pattern Arpeggio (`0xy` without needing a dedicated instrument).
- **Composer Impact:** Composers clicking built-in FX presets get no sound change, cannot automate filter cutoff directly (`Cxx`), and cannot use `7xx` waveform switches or sub-row micro-timing.
- **Concrete Improvement Proposal:**
  1. Implement `GT2_CMD_SET_WAVE (0x07)` in `audio_player.rs` and add `CmdSetWave` to `Gt2Constants.cs`.
  2. Add `CmdSetFilterCutoff = 0x0C` to `Gt2Constants.cs`, `Gt2Formatter.cs`, `Help/en.json`, and `FxAssistantBtn`.
  3. On scratch-song creation (or when applying `414`/`426`/`43A`/`A01`), auto-ensure the corresponding `STBL`/`FTBL` entry exists (or make FX Assistant create/bind it).

#### [x] D-04: Lossy Instrument Bank Export (`.chipforge-bank.json`) & Missing `.ins` I/O in `SynthView`
- **Severity:** High | **Category:** D (Instrument Workflow)
- **Current State:** `SavedPatchEntry` (`TrackerViewModel.Tools.cs:381`) only serializes `(Name, Ad, Sr, GateTimer, FirstWave, WtSteps)`—silently dropping `PtPtr`/PWM, `FtPtr`/Filter, and `StPtr`/`VibDelay`. Meanwhile, `SidFontInsCodec.cs` supports full GT2 `.ins` read/write, but `SynthView` has no `.ins` import/export buttons.
- **Composer Impact:** Saving and reloading an instrument bank destroys all Pulse, Filter, and Vibrato design; composers cannot exchange standard GoatTracker `.ins` patches in `SynthView`.
- **Concrete Improvement Proposal:** Extend `SavedPatchEntry` to serialize full `SidInstrument` + referenced `PTBL`/`FTBL`/`STBL` slices (or reuse `ProjectInstrumentEntry`), and add `Import .ins` / `Export .ins` buttons to `SynthView` using `SidFontInsCodec`.

#### [x] D-05: Hard-Restart, RingMod/Sync & Combined Waveforms Buried or Incomplete
- **Severity:** Medium | **Category:** D (SID Hardware Semantics)
- **Current State:**
  - `GateTimer` (`NoHR 0x80`, `NoGateOff 0x40`, HR ticks `0x00–0x3F`) and `FirstWave` (`0x09` Test+Gate, `0xFE/0xFF` Legato) are raw hex boxes inside a collapsed `"Expert"` expander (`SynthView.axaml:652-666`).
  - `WaveChoices` (`SynthViewModel.cs:1652-1680`) omits several hold ticks (`0x05`, `0x07`, `0x0A`...), Test-bit (`0x08`/`0x09`), and Ring/Sync combinations (`0x13`, `0x35`, `0x55`, `0x17`).
  - `LiveVoice::trigger` (`live_synth.rs:310`) calls `self.sid.reset()` on every keypress rather than simulating real `Gate=0` → HR → `Gate=1` transitions, and turning knobs does not modulate currently held keys.
  - No plain `"Duplicate Patch"` button exists in `SynthView` (`SynthCloneVariant` forces a MIDI `InstrumentVariantRule`, `SynthViewModel.cs:853-860`), and `InstName` (`SynthView.axaml:359`) only commits on `LostFocus` (pressing `Enter` does not commit).
- **Composer Impact:** Sound designers struggle to prevent the C64 ADSR delay bug, cannot duplicate patches cleanly without MIDI side-effects, and cannot audition RingMod/Sync accurately.
- **Concrete Improvement Proposal:** Add a plain `Duplicate` button in `SynthView`, promote `GateTimer` / `FirstWave` to readable toggles (`Hard Restart`, `No Gate-Off`, `Legato/No-Reset`, `HR Ticks`), add raw hex entry to `WtStepVm`, and expose `RingModRatio` / modulator preview in `SynthView`.

---

### Domain E: Playback, Live Feedback & Debugging Tools

#### [x] E-01: No Keyboard Shortcuts for Channel Mute/Solo, Panic, or Play-from-Start
- **Severity:** High | **Category:** E (Transport & Monitoring)
- **Current State:**
  - Mute and Solo work via mouse clicks in `TrackerGridControl`, `MonitorDock`, and `ScopeStageView`, triggering a full `RenderAndLoadAsync` re-render (`TrackerViewModel.Tools.cs:143-163`), **but zero keyboard shortcuts** exist for Mute or Solo.
  - **No Panic / All-Notes-Off shortcut** (`chipforge_audio_live_all_notes_off()` exists at `PreviewAudioService.cs:2412-2414`, but is not bound to any key or TransportBar button).
  - **No "Play from Start" shortcut** (`F5` is bound to `ConvertAsync()` in `MainWindow.axaml.cs:356-359`; `F6`/`F7` play from cursor; `F8` stops playback).
  - `Loop ▶` (`TrackerViewModel.Tools.cs:493-503`) has no keyboard shortcut and is hidden outside `SinglePattern` mode.
- **Composer Impact:** Composers cannot rapidly solo a bassline or mute drums with the keyboard while editing, nor silence a stuck audition note cleanly.
- **Concrete Improvement Proposal:** Bind `F9`/`F10` or `Alt+1..9` (Mute) and `Ctrl+Alt+1..9` / `Shift+Alt+1..9` (Solo current/numbered channel), `Shift+Escape` or double-`F8` (Panic: `Stop()` + `StopAudition()`), `Ctrl+F5` or `Shift+Enter` (Play from Start), and `Ctrl+L` (Loop current pattern). Also make Mute/Solo toggle live voice gains in `audio_player.rs` without triggering a full `RenderAndLoadAsync` rebuild.

#### [x] E-02: Missing Full Real-Time `$D400–$D418` SID Register Inspector
- **Severity:** Medium | **Category:** E (Monitoring & Debugging)
- **Current State:** `TrackerView.axaml:796-805` (`UpdateLiveRegisterStrip`) only shows snapshot-derived static text for the **selected voice** (`TrackerSnapshot.cs:711-750`), omitting live `$D400/$D401` Freq Lo/Hi, `$D402/$D403` PW Lo/Hi, `$D415/$D416` 11-bit FC, and per-tick table-modulated ADSR/Waveform values across all 3 voices per chip.
- **Composer Impact:** Debugging why a wavetable/PWM/filter table behaves unexpectedly on tick N is guesswork without seeing actual per-tick `$D4xx` register writes.
- **Concrete Improvement Proposal:** Expose a `GetLiveSidRegisters(chipIndex)` FFI struct from `audio_player.rs` (`D400..D418` mirror) and render a toggleable compact `$D4xx` hex register monitor dock in `TrackerView` / `ScopeStageView`.

#### [x] E-03: Live MIDI-In Gaps (Not Wired in Synth, Note-Off & Velocity Ignored, Mid-Playback Re-render)
- **Severity:** Medium | **Category:** E (Input Ergonomics)
- **Current State:** `MidiInputService` (`src/ChipForge.Gui/Services/MidiInputService.cs`) is only wired in `TrackerViewModel` (not `SynthViewModel`), only scans devices once in the constructor, never subscribes to `_midiIn.NoteOff` (notes use fixed `0.24s`/`0.25s` gates), discards Note-On velocity, and live-recording while playing triggers `PreviewController`'s `300ms` full re-render timer (`PreviewController.cs:142-152`).
- **Composer Impact:** MIDI keyboard players cannot audition patches in `SynthView`, sustain notes while jamming, or record over a loop without audio glitches from re-rendering.
- **Concrete Improvement Proposal:** Wire `MidiInputService` into `SynthViewModel` with `NoteOff` sustain release, add a `Refresh` button for hot-plugged devices, and insert recorded notes into the live playback buffer without interrupting audio.

---

### Domain F: Reliability, Safety & Workflow Integrity

#### [x] F-01: Undo/Redo Missing in 5 of 6 Workspaces & Desynchronized by Timeline Edits
- **Severity:** **Blocker** | **Category:** F (Undo / Redo)
- **Current State:**
  - Only `TrackerViewModel` has an undo/redo stack (`_undoStack`, `_redoStack` in `TrackerViewModel.Editing.cs:28-29`).
  - `SynthViewModel`, `ArrangementViewModel`, `TracksViewModel`, `TimelineViewModel`, and `ProjectSession` have **zero Undo/Redo**. Deleting an instrument (`SynthViewModel.cs:864-888`) or resetting instruments is irreversible.
  - `TimelineViewModel` PianoRoll/Automation edits (`TimelineViewModel.cs:402-523`) mutate `_session.TrackerOverrides` directly without pushing to `TrackerViewModel._undoStack`, so a subsequent `Ctrl+Z` in Tracker silently wipes out Timeline edits.
  - Even inside `TrackerViewModel`: `SwitchSubtuneAsync` / `AddNewSubtuneAsync` (`TrackerViewModel.SubtunesAndChords.cs:118-135`) clear `_undoStack` completely; `PackSelectionToSingleVoiceArpeggio` (`TrackerViewModel.Tools.cs:353-361`) creates an instrument *before* `PushUndoState()`; `ResetSelectedCellOverride` / `ResetAllOverrides` (`TrackerViewModel.Editing.cs:623-646`) do not re-apply overrides or call `UpdateCellSummary()` synchronously; and bookmarks, chords, BPM, bars, and column pattern lengths are not undoable.
- **Composer Impact:** High risk of accidental, irreversible data loss when designing instruments or editing in Timeline/Synth, and broken `Ctrl+Z` muscle memory across tabs.
- **Concrete Improvement Proposal:** Introduce a unified `IUndoableCommand` / `UndoHistoryService` in `ProjectSession` (scoped per subtune for tracker/timeline edits, and song-wide for instruments/tables/settings), route `TimelineViewModel` and `SynthViewModel` mutations through it, and bind `Ctrl+Z`/`Ctrl+Y` globally in `MainWindow.OnWindowKeyDown`.

#### [x] F-02: Dirty-State Bypasses & Missing Startup Crash-Recovery Prompt
- **Severity:** High | **Category:** F (Persistence & Safety)
- **Current State:**
  - `OnNewStandaloneSongClick`, `OnSongTemplateClick` (`TrackerView.axaml.cs:314-342`), `OnRestoreAutoSaveClick` (`L344-363`), `OpenBatchFolderAsync` (`ShellActions.cs:107-119`), and `OnBatchRowClick` (`ProjectView.axaml.cs:113-120`) replace the active project **without** calling `ConfirmDiscardChangesAsync`.
  - Bookmarks and ChordTrack edits (`TrackerViewModel.SubtunesAndChords.cs:28-50, 151-174`) do not call `MarkDirty()`, whereas `StartNewStandaloneSong` (`ProjectSession.cs:557`) immediately marks a fresh blank song dirty.
  - `ProjectSession.HasAutoSaveRecovery` (`ProjectSession.cs:801`) is **never checked** on startup (`App.axaml.cs` / `MainWindow.axaml.cs`), and autosave (`ProjectSession.cs:45, 51, 71`) skips MIDI projects that have no `TrackerOverrides`.
  - `ShellActions.SaveProjectAsync` (`ShellActions.cs:329-359`) always opens `SaveFilePickerAsync` instead of saving in-place to the current `.chipforge` path (`Save` vs `Save As`).
- **Composer Impact:** One accidental click on `"New"` or `"Template"` wipes unsaved composition work without warning; crashes leave an invisible autosave file that users don't know exists; `Ctrl+S` always prompts for a filename.
- **Concrete Improvement Proposal:** Guard all destructive song-replacement paths with `ConfirmDiscardChangesAsync`, track `ActiveProjectPath` for instant `Ctrl+S` save-in-place (adding `Ctrl+Shift+S` for Save As), check `HasAutoSaveRecovery` on `MainWindow` load to offer recovery, and trigger autosave whenever `HasUnsavedChanges == true`.

#### [x] F-03: `.chipforge` Archive Silent Drops, Rigid Version Check & `ApplyToOptions` Omission
- **Severity:** High | **Category:** F (Persistence)
- **Current State:**
  - `ProjectArchive.Load` (`ProjectArchive.cs:414-415`) throws on `FormatVersion != 1`.
  - `ProjectManifest.ActiveWorkspace`, `LoopStartSec`, `LoopEndSec` (`L74-77`) are never saved/restored, and `CreatedUtc` is overwritten on every save (`L369`).
  - `ProjectSession.LoadProject` (`L890-891`) drops `ActiveAudioRefMapPath` and `SourceAudioPath`, and silently loads an empty song if an unembedded external `.mid`/`.sng` is missing.
  - `ProjectArchive.ApplyToOptions` (`L442-519`) omits `project.Instruments`, so CLI `--arrangement` export drops saved Synth instruments.
- **Composer Impact:** Reopening a saved project loses workspace/loop context and Audio2Sid links, and CLI project exports lose custom patches.
- **Concrete Improvement Proposal:** Populate/restore `ActiveWorkspace`, `LoopStartSec`/`LoopEndSec`, `CreatedUtc`, and `AudioRefMapPath`; show an explicit error toast if an external source file is missing; and map `project.Instruments` in `ApplyToOptions`.

#### [x] F-04: Silent Export Failures & Missing Pre-Export Validation (`.sid`, `.prg`, `.mid`, `TablePruner`)
- **Severity:** High | **Category:** F (Export & Validation)
- **Current State:**
  - `Pipeline.RelocateSngBytes` (`Pipeline.cs:979-1022`) returns `Ok = true` even when `binSize > maxRamBytes` prevents writing the `.sid` file.
  - `ProjectSession.TryBuildOptions` (`ProjectSession.cs:1211-1220`) allows `Sid2Address` values other than `$D420`, which then throw in `DualSid.RelocateDualSid` (`DualSid.cs:511-516`).
  - `TablePruner.cs:165-166, 701` indexes `instruments[id - 1]` by list position instead of `Id`, risking `ArgumentOutOfRangeException` when instrument deletions leave ID gaps.
  - `SidToPrgExporter` (`SidToPrgExporter.cs:10-117`) does not warn on multi-SID, multispeed > 1× (plays slow-motion in single-IRQ stub), NTSC, or >65,280-byte overflow.
  - `MidiExporter` (`MidiExporter.cs:26, 76, 102-120`) ignores `0x0F`/`0x0E` tempo changes and guesses GM programs by string matching `"pauke"`/`"bass"` instead of `BaseProg`.
  - `TrackerView.axaml:233` shows `TABLES` in static `TextPrimaryBrush` without warning color near/above `255` rows.
- **Composer Impact:** Composers get false-positive export success, unexpected crashes after deleting instruments, or broken `.prg` exports on 2×/2SID tunes.
- **Concrete Improvement Proposal:** Return a structured validation/failure error when RAM limit is exceeded, restrict `Sid2Address` UI to valid relocator addresses (`$D420`), index `TablePruner` by `Dictionary<int, SidInstrument>`, add pre-export compatibility warnings in `SidToPrgExporter` and `ConversionController`, and color-code `TABLES` at `>= 220` / `>= 255`.

---

### Domain G: Converter-Bias Anti-Patterns & Public-Release Discoverability

#### [x] G-01: Converter-First Chrome, Empty States & Read-Only Composer Views
- **Severity:** High | **Category:** G (Converter-Bias)
- **Current State:**
  - Default startup workspace is `Project & Conversion` (`MainViewModel.cs:197`), `HeaderBar` prioritizes `"Open MIDI..."` and `"Convert (F5)"`, and `StatusBar` permanently shows `chipforge <input.mid> --score` (`StatusBar.axaml:81-84`).
  - `ArrangementView.axaml:127` and `TracksView.axaml:49-56` are completely gated on `!Session.HasMidi`, making them dead tabs in standalone composition.
  - `SynthView.axaml` gates empty-state creation on `+ From SidFont…` (no `+ Freehand` in empty card), pins MIDI `Variant Routing` above ADSR, surfaces `Song Autotune` / `Optimize Mix` / SF2 ERB hints (`L573-576`), and uses `PointersText` for MixOpt loss metrics.
  - `TrackerViewModel.Tools.cs:971-1031` Drum Sequencer searches German medieval instrument names (`"pauke"`, `"tabor"`, `"kastagn"`, `"tamburin"`, `"schell"`).
  - `SuggestedExportName` (`PreviewController.cs:970-974`) and `SaveProjectAsync` (`ShellActions.cs:331-333`) default to `"preview_sid"` / `"arrangement.chipforge"` instead of `SongTitle`, and `ProjectSession.BuildCliPreview` (`L1359-1369`) cannot emit a CLI command for standalone/`.sng` projects because `ChipForge.Cli/Program.cs:76-80` rejects runs without `opts.MidiPath`.
- **Composer Impact:** First-time chiptune composers opening the GitHub release immediately feel like the tracker is a secondary "post-processing debugger" for a MIDI converter rather than a native music studio.
- **Concrete Improvement Proposal:**
  1. Add a prominent **Mode Switcher / Welcome Card** (*Compose from Scratch* vs *Convert MIDI / Audio*) that adapts `HeaderBar`, `StatusBar` (showing Tracker key/FX hints instead of CLI command in standalone mode), and `SynthView` (hiding MIDI `Variant Routing` and SF2 ERB hints when `!Session.HasMidi`).
  2. Put `+ Freehand` alongside `+ From SidFont…` in `SynthView`'s empty state.
  3. Make the Drum Sequencer map to user-tagged Kick/Snare/Hat instruments (or auto-create standard SID drum patches on scratch songs) instead of hardcoded German medieval names.

#### [x] G-02: Zero Bundled Example Songs & Incomplete Shortcut/FX Discoverability
- **Severity:** Medium | **Category:** G (Discoverability)
- **Current State:**
  - Neither `src/ChipForge.Gui`, `packaging/`, nor `.github/workflows/release.yml:108-130` bundles any example `.sng` or `.chipforge` songs.
  - `Shift+F1` cheat sheet (`TrackerView.axaml:903-956`) omits implemented keys (`F8` Stop, `+/=` Gate-On, `Tab/Shift+Tab`, `Ctrl+R`, `Enter` edit inst, `PageUp/Down`, `Home/End`), and `Help/en.json` omits `0x07` while showing QWERTY labels that contradict `PianoKeyboard.cs` QWERTZ labels.
  - `StatusBar` shows no context-sensitive FX/sub-column hint when the cursor sits on an empty `000` cell.
- **Composer Impact:** New GitHub users have no reference track to inspect/play on launch and must guess FX codes (`0x01`–`0x0F`) when typing hex.
- **Concrete Improvement Proposal:** Bundle 2–3 curated CC0/MIT example `.chipforge` / `.sng` tracks (1-SID & 2-SID) accessible from the Welcome Card / `File → Examples`, sync `Shift+F1` + `Help/*.json` + `PianoKeyboard.KeyHints`, and show live sub-column/FX command hints in `StatusBar`.

---

## 4. Prioritized Action Roadmap (AI-Agent-Scoped)

Effort estimates reflect **AI-agent implementation scope**: **S** (localized edit in 1–2 files + unit test), **M** (multi-file feature across Core + GUI + locales + tests), **L** (cross-cutting architecture / native Rust + C# + UI overhaul).

### Phase 1 — Pre-GitHub Launch Blockers (Must-Have for Credible v1.0)

| Done | ID | Task | Effort | Dependencies | Target Files |
| :-: | :-: | :--- | :---: | :--- | :--- |
| [x] | **P1-1** | **Fix Standalone & `.sng` Export Dropping Custom Instruments (D-01):** Pass `PreviewAudioService.ExportProjectInstruments()` + custom tables to `ConvertStandaloneSong` / `ConvertStandaloneMultiSubtune` and preserve manual `GateTimer`/`FirstWave`/`Ad` in `TablePruner`. | **M** | None | `Pipeline.cs`, `TablePruner.cs`, `TrackerViewModel.Tools.cs`, `ProjectArchive.cs` |
| [x] | **P1-2** | **Mutable Orderlist & Pattern Lifecycle (C-01, C-02, C-03):** Make `OrderList` + `Pattern[]` (with per-channel `LoopOrderIndex`) the primary editable model in `TrackerOrderMatrixControl` (hex entry, insert/delete slot, clone/make-unique, pattern length `1..128`), instead of linear `PatternOptimizer` re-slicing. | **L** | None | `Models.cs`, `TrackerSnapshot.cs`, `TrackerOrderMatrixControl.cs`, `TrackerViewModel.Tools.cs`, `PatternOptimizer.cs` |
| [x] | **P1-3** | **Full `PTBL`, `FTBL`, `STBL` & Inline `WTBL` Table Editors (D-02):** Add compact multi-row table editors in `SynthView` (with `$D417` voice mask checkboxes, inline `$F0–$FE` WTBL FX, and `PTBL`/`FTBL`/`STBL` pointer management) and fix `ApplyPulse` bugs. | **L** | P1-1 | `SynthView.axaml`, `SynthViewModel.cs`, `PreviewAudioService.cs` |
| [x] | **P1-4** | **Unified Studio Undo/Redo Stack (F-01):** Move undo/redo into `ProjectSession` (`UndoHistoryService`), wire `SynthViewModel`, `TimelineViewModel`, `ArrangementViewModel`, `TracksViewModel`, and `TrackerViewModel` (preserving history across subtunes), and bind global `Ctrl+Z`/`Ctrl+Y`. | **L** | None | `ProjectSession.cs`, `MainWindow.axaml.cs`, all `ViewModel`s |
| [x] | **P1-5** | **Fix `0x07` Set Wave, `0x0C` Cutoff & FX Assistant Presets (D-03):** Implement `0x07` in `audio_player.rs`, expose `0x0C` in C# (`Gt2Constants`, `Gt2Formatter`, FX Assistant), and auto-create `STBL`/`FTBL` entries when applying `414`/`426`/`43A`/`A01` on scratch songs. | **M** | P1-3 (for custom STBL/FTBL) | `audio_player.rs`, `Gt2Constants.cs`, `TrackerSnapshot.cs`, `TrackerView.axaml`, `TrackerViewModel.Tools.cs` |
| [x] | **P1-6** | **Fix Dirty-State Bypasses, Save-in-Place & Startup Crash Recovery (F-02, F-03):** Guard New/Template/RestoreAutoSave/Batch with `ConfirmDiscardChangesAsync`, track `ActiveProjectPath` for `Ctrl+S`, prompt `HasAutoSaveRecovery` on startup, and fix `TablePruner` sparse-ID crash & `RelocateSngBytes` RAM failure return. | **M** | None | `TrackerView.axaml.cs`, `ShellActions.cs`, `MainWindow.axaml.cs`, `ProjectSession.cs`, `Pipeline.cs`, `TablePruner.cs` |
| [x] | **P1-7** | **Enable PC Keyboard Jam/Preview Mode & Live Release (B-01):** Allow `TryMapPianoKey` when `!IsEditMode` (audition + capture ring without grid writes) and add `OnKeyUp` note release. | **S** | None | `TrackerGridControl.cs`, `TrackerViewModel.Editing.cs` |
| [x] | **P1-8** | **Fix Lossy `.chipforge-bank.json` & Add `.ins` I/O in `SynthView` (D-04):** Serialize full `SidInstrument` + tables in bank JSON and expose `SidFontInsCodec` `.ins` import/export in `SynthView`. | **S** | None | `TrackerViewModel.Tools.cs`, `SynthView.axaml`, `SynthViewModel.cs` |

### Phase 2 — Core Tracker Ergonomics & Composition Speed (v1.1)

| Done | ID | Task | Effort | Dependencies | Target Files |
| :-: | :-: | :--- | :---: | :--- | :--- |
| [x] | **P2-1** | **Global `Ctrl+N`, Default Playable State & De-biased Standalone UI (A-01, A-02, G-01):** Add `Ctrl+N` / Header `+ New Song`, hide MIDI `Variant Routing` & SF2 ERB hints when `!HasMidi`, add `+ Freehand` to `SynthView` empty state, and show Tracker FX hints in `StatusBar` instead of CLI command. | **M** | None | `MainWindow.axaml.cs`, `HeaderBar.axaml`, `StatusBar.axaml`, `SynthView.axaml` |
| [x] | **P2-2** | **Pattern-Scoped Row Insert/Delete, `Ctrl+A`, Sub-Column Selection & Mix-Paste/Flood (B-04, B-05, B-06, B-07):** Scope `Ins`/`Shift+Back` to pattern bounds, add `Ctrl+A`, sub-column selection mask, `Ctrl+Shift+V` Mix-Paste, `Ctrl+F` Flood, nibble-aware `Ctrl+I`, wide-mode hit-test fix, and double-click instrument assignment. | **M** | P1-2 | `TrackerGridControl.cs`, `TrackerViewModel.Editing.cs` |
| [x] | **P2-3** | **Fast Transport, Mute/Solo & Panic Shortcuts (E-01):** Bind Mute/Solo hotkeys (without full re-render), `Shift+Escape` Panic, `Ctrl+F5` Play-from-Start, and `Ctrl+L` Loop Pattern; support playing empty scratch buffers (A-03). | **M** | None | `TrackerGridControl.cs`, `MainWindow.axaml.cs`, `PreviewAudioService.cs`, `audio_player.rs` |
| [x] | **P2-4** | **Readable Hard-Restart, Plain Patch Duplicate & Synth Drum Kit (D-05, G-01):** Replace raw `GateTimer`/`FirstWave` hex boxes with labeled toggles, add plain `Duplicate` patch button, and replace hardcoded German drum keywords with generic/tagged SID drum patches. | **M** | P1-3 | `SynthView.axaml`, `SynthViewModel.cs`, `TrackerViewModel.Tools.cs` |
| [x] | **P2-5** | **NTSC Timing & Export Validation Warnings (C-05, F-04):** Thread `isNtsc` through `SngReader`/`DualSid`/`ChannelAllocator.Tempo`, restrict `Sid2Address` to `$D420`, add `.prg` multispeed/multi-SID/NTSC warnings, and color-code `TABLES` at `>= 220`/`255`. | **M** | None | `SngReader.cs`, `DualSid.cs`, `SidToPrgExporter.cs`, `TrackerView.axaml` |
| [x] | **P2-6** | **Bundled Example Tracks & Synced Docs/Hints (B-08, G-02):** Bundle 2–3 CC0 `.chipforge`/`.sng` demo songs, align `PianoKeyboard.KeyHints` with locale keyboard layout, and update `Shift+F1` + `Help/*.json`. | **S** | None | `packaging/`, `PianoKeyboard.cs`, `TrackerView.axaml`, `Locales/Help/*.json` |

### Phase 3 — Pro Chiptune / SID Power Features (Future Releases)

| Done | ID | Task | Effort | Dependencies | Target Files |
| :-: | :-: | :--- | :---: | :--- | :--- |
| [x] | **P3-1** | **Full Real-Time `$D400–$D418` SID Register Inspector (E-02):** Stream live per-chip register snapshots from `audio_player.rs` to a dedicated HUD/dock. | **M** | None | `audio_player.rs`, `NativeDsp.cs`, `ScopeStageView.axaml` |
| [x] | **P3-2** | **Sub-Row Note Delay (`Gxx`), Note Cut (`Sxx`), Inline `0xy` Arp & Shrink/Expand (B-05, D-03):** Extend `audio_player.rs` and `Gt2Constants` (or GT2-compatible table expansion on export) for sub-row FX and `×2`/`÷2` pattern density scaling. | **L** | P1-2, P1-5 | `audio_player.rs`, `TrackerViewModel.Editing.cs`, `Pipeline.cs` |
| [x] | **P3-3** | **Synth MIDI-In, Note-Off Sustain, Live Knob Modulation & Live Recording Without Re-Render (E-03, D-05):** Wire `MidiInputService` into `SynthViewModel`, handle `NoteOff`, and update active `LiveVoice` parameters in real time. | **M** | None | `MidiInputService.cs`, `SynthViewModel.cs`, `live_synth.rs` |
| [x] | **P3-4** | **Full Multi-Subtune Management & 3-SID Subtune Export (C-04):** Add subtune Rename/Clone/Delete/Reorder UI and 3-SID multi-subtune packing in `DualSid.SerializeMultiSubtuneSng`. | **M** | P1-2 | `TrackerView.axaml`, `ProjectSession.cs`, `DualSid.cs` |

### Phase 4 — Re-Audit Fixes, Live-Synth/Export Parity & Edge-Case Hardening

| Done | ID | Task | Effort | Dependencies | Target Files |
| :-: | :-: | :--- | :---: | :--- | :--- |
| [x] | **P4-1** | **Fix `live_synth.rs` `PTBL` & `$D417` Voice-Mask Parity:** In `build_ptbl_into` (`live_synth.rs:33-66`), honor `genome.pt_len > 0` (matching `sid_model.rs:589-602`) and clear legacy parametric fields in `SynthViewModel.CommitPtSteps`; in `write_sid_registers`/`step_frame` (`live_synth.rs:641-664`), apply `ft_r & 0x0F` instead of hardcoding `\| 0x01`, and stop overriding explicit `0x0` filter masks in `sid_model.rs:674-676` / `GenomeTables.cs:187-189`. | **M** | None | `live_synth.rs`, `sid_model.rs`, `GenomeTables.cs`, `SynthViewModel.cs` |
| [x] | **P4-2** | **Fix MIDI-Originated Multi-Subtune Export & Persistence:** Ensure `Subtunes[0]` materializes/persists its `StandaloneSong` & `MutableArrangement` on `+ Sub` / `Clone` (`ProjectSession.cs:247-367`, `Models.cs:883-901`), route multi-subtune MIDI projects through `ConvertStandaloneMultiSubtune` without `sub.StandaloneSong ?? fallbackSpec` overwriting Subtune 0 (`Pipeline.cs:194-198, 704-707`), and guard `NumSidsIndex -> 3-SID` when `Subtunes.Count > 16`. | **M** | None | `ProjectSession.cs`, `Pipeline.cs`, `Models.cs` |
| [x] | **P4-3** | **Fix Paused MIDI-Mode Grid & Piano Roll Desyncs:** When `EnsureMutableArrangement()` materializes from `midiSnap.Patterns` (`TrackerViewModel.Tools.cs:805-813`), replay pending `TrackerOverrides` onto the new arrangement before `TrackerOverrides.Clear()`; on paused MIDI `Undo`/`Redo`, rebuild `LastPreviewTimeline` (`TrackerViewModel.Tools.cs:1362`, `PreviewController.cs:179`) so `PianoRollControl` updates immediately. | **M** | None | `TrackerViewModel.Tools.cs`, `TrackerViewModel.Editing.cs`, `PreviewController.cs`, `TimelineViewModel.cs` |
| [x] | **P4-4** | **Fix `.sng` Filter Audition (`IsPerNoteFilter`) & `WTBL` `$F1–$F4` / `$F8–$FA` Semantics:** Set `IsPerNoteFilter = true` in `SngReader.cs:328-341` when `FtPtr > 0`; relocate `$F8`/`$F9`/`$FA` operands in `ApplyCustomInstrumentToTables` (`PreviewAudioService.cs:1232-1239`), follow `0xF8` in `TablePruner.PruneTable` (`L319-335`), align `$F1–$F4`/`$F8–$FA` in `live_synth.rs:709-752`, and exclude `manualInstrumentIds` from multispeed WTBL stretching (`TablePruner.cs:532-534`). | **L** | P4-1 | `SngReader.cs`, `PreviewAudioService.cs`, `TablePruner.cs`, `live_synth.rs` |
| [x] | **P4-5** | **Fix Standalone `Reset Auto` Guard, Autotune-Undo & Clutter:** Disable/hide `ResetAutoBtn`, `SynthAutotune`, `MixOpt` toolbar when `!HasMidi` (`SynthView.axaml:50, 65-106, 287-288`, `SynthViewModel.cs:953, 1570`); wrap `AutotuneAllAsync` (`L1843-1855`) in `UndoHistoryService`; preserve `ArrangementEdited` on `TimelineViewModel` undo. | **S** | None | `SynthView.axaml`, `SynthViewModel.cs`, `TimelineViewModel.cs` |
| [x] | **P4-6** | **Harden `Gt2EffectLowering` & `TablePruner` Ordering:** Track continuous `curTempoTicks` across patterns/voices (`Gt2EffectLowering.cs:339-346`), preserve logical instrument across pattern boundaries when `Inst == 00` follows `+Gxx`/`+Sxx`, warn on WTBL>255 / Inst>63 overflows instead of silent `CmdNone` drops, include `F00`/`F01` in `STBL` pruning (`TablePruner.cs:505`), and fix `audio_player.rs` `7xx` + tick-0 `exec_wtbl` overwrite. | **M** | None | `Gt2EffectLowering.cs`, `Pipeline.cs`, `TablePruner.cs`, `audio_player.rs` |
| [x] | **P4-7** | **Fix `ApplySongTemplateAsync` / `LoadSngFile` `NumSidsIndex` Prompt Race:** Update `NumSidsIndex` *after* replacing the active song (or inside `_loadingProject` / `SuppressSidReductionPrompt` scope) in `TrackerViewModel.SubtunesAndChords.cs:571, 581` and `ProjectSession.cs:1203` so switching from a 2/3-SID song never pops a stale reduction dialog. | **S** | None | `TrackerViewModel.SubtunesAndChords.cs`, `ProjectSession.cs`, `MainViewModel.cs` |
| [x] | **P4-8** | **Fix Table Cross-Reference Shifts, `.ins` / Bank JSON Parity & `Duplicate` Gaps:** Shift `WTBL $F1–$F4` and pattern `Cmd 1..4/14` on `DeleteStRow` (`SynthViewModel.cs:3324-3345`); decrement loop indices on row deletion (`L2797, 2965, 3220`); avoid forcing Pulse WTBL on `.ins` import (`PreviewAudioService.cs:4300-4302`); add non-vibrato `StPtr` + `BaseProg` to `SavedPatchEntry` & expose Bank JSON in `SynthView`; clone combo sub-layers & show status on 63-inst cap in `DuplicateInstrument`. | **M** | None | `SynthViewModel.cs`, `PreviewAudioService.cs`, `SidFontInsCodec.cs`, `TrackerViewModel.Tools.cs` |
| [x] | **P4-9** | **Fix Trailing Padded-Row Edits, OrderMatrix 4K Clip & `MidiExporter`:** Block or auto-extend orderlist when editing padded trailing rows (`Models.cs:756-787`, `ProjectSession.cs:649`); compute `OrderMatrix` visible row count from viewport height instead of `+ 64` (`TrackerOrderMatrixControl.cs:226`); surface `StatusNoticeRequested` on invalid pattern ID / 208-cap; use `ins.BaseProg` + `RowTimesSec` in `MidiExporter.cs`. | **M** | None | `TrackerOrderMatrixControl.cs`, `TrackerViewModel.Tools.cs`, `ProjectSession.cs`, `MidiExporter.cs` |
| [x] | **P4-10** | **Fix `SidRegisterInspector`, `0x0C` Snapshot & Live-Synth Edge Cases:** Bind Filter card header to dynamic `$D4x5–$D4x8` (`TrackerView.axaml:721`), show live rendered registers in Tracker Inspector while paused (matching `ScopeStageView`), wrap `FormatStageChipLine` at narrow widths (`L224-226`), include `0x0C` in `GetChipFilterStateAt` (`TrackerSnapshot.cs:455-517`), clear Synth `_heldKeys` on `IsVisibleChanged`/deactivate, and fix `live_synth.rs:466` `has_stbl` fallback. | **S** | None | `TrackerView.axaml`, `TrackerViewModel.Tools.cs`, `ScopeStageView.axaml`, `TrackerSnapshot.cs`, `SynthView.axaml.cs`, `live_synth.rs` |
| [x] | **P4-11** | **Fix Shortcut / Help / Locale Parity Details:** Route `F6` in `TrackerView.OnKeyDown` (matching `F7`), separate `Ctrl+L` (Pattern Loop vs Order `0xFF` Loop) or document both in `Shift+F1` + localize `Ctrl+Ins / Ctrl+Shift+Back` (`TrackerView.axaml:1214`), add `!alt` guards on `MainWindow` shortcuts, support `=` (`Shift+D0`) on QWERTZ for `+++`, and move `Ctrl+Z/Y` + `Ctrl+Shift+S/Z` into `Help/*.json` `Global Shortcuts`. | **S** | None | `TrackerView.axaml(.cs)`, `TrackerGridControl.cs`, `MainWindow.axaml.cs`, `Locales/Help/*.json` |
| [x] | **P4-12** | **Fix Failing `ChipForge.Tests` Regression Suite:** Resolve `NativeDspTests.RefineInstrumentVariantsEx_StructLayout252AndPreferredFilterSmokeTest` (`Expected: 504, Actual: 668`) and `SidFontBucketStoreTests.BucketStore_TryLoad_KeyCollision_DeduplicatesLowestScoreBeforeTruncating` so `ChipForge.Tests` passes 100%. | **S** | None | `NativeDspTests.cs`, `SidFontBucketStoreTests.cs`, `NativeDsp.cs` |

### Phase 5 — Final Parity, Multi-Subtune, Audio-Sync & Guard Hardening

| Done | ID | Task | Effort | Dependencies | Target Files |
| :-: | :-: | :--- | :---: | :--- | :--- |
| [x] | **P5-1** | **Close `sid_model.rs` & `GenomeTables.cs` Offline/Export Parity Gaps:** Honor `ft_r & 0x0F` / explicit `0x0` filter voice masks in `compute_filter_frames_raw` & `apply_resid_fp_filter` (`sid_model.rs:862-864, 977, 992`), honor `genome.pt_len > 0` in `build_voice_frames_ex` & `synthesize_channel_sequence_dry` (`L1502-1504, 1929, 1952-1953`), align `STBL`/vibrato activation (`vib_delay > 0 && vib_cmp > 0 && vib_shift > 0`) in `sid_model.rs:1487, 1937` & `GenomeTables.cs:731`, and emit `ptPtr` in `ExportGenomeAsInstrument` (`L729`) when `g.PtLen > 0` even if pulse is only selected via WTBL `$F7`/`$F9`. | **M** | None | `sid_model.rs`, `GenomeTables.cs` |
| [x] | **P5-2** | **Align `live_synth.rs` vs `audio_player.rs` Tick Phase, `$F4` & External `$F8–$FA`:** Execute `FILTEREXEC` after `WAVEEXEC` in `live_synth.rs:730` (matching `audio_player.rs:2712`), align `$F4 0x00` stop & prevent double-stepped vibrato when `st_ptr > 0 && cmd == 0` (`audio_player.rs:2224-2227, 2674`), check `out isExternal` in `BuildGenomeFromInstrumentLocked` (`PreviewAudioService.cs:4979`), and preserve/persist `externalWtSteps` for `$F8–$FA` in `ApplyCustomWavetableToGenome` (`L5006-5015`) & `MaterializeSnapshotToTables` (`L1524`). | **M** | None | `live_synth.rs`, `audio_player.rs`, `PreviewAudioService.cs`, `Models.cs` |
| [x] | **P5-3** | **Fix MIDI Multi-Subtune Move, Clone & Delete Export Edge Cases:** Allow MIDI subtunes (`StandaloneSong is null`) at any `subIdx` after `MoveCurrentSubtuneAsync` in `Pipeline.ConvertStandaloneMultiSubtune` (`Pipeline.cs:758-820, 922-923`), guard `CloneSubtune` (`ProjectSession.cs:358-400`) when `materializedArr == null`, clear `InputPath`/`HasMidi` in `DeleteSubtune` (`L425-441`) when no MIDI subtune remains, and include Subtunes `1..N` instrument references in `PrepareSidAllocation` (`Pipeline.cs:835-844`). | **M** | None | `Pipeline.cs`, `ProjectSession.cs` |
| [x] | **P5-4** | **Fix Paused MIDI Piano Roll Clobber, Render Coalescing & Undo Ordering:** Prevent `LoadMidiPreview` (`PreviewAudioService.cs:622`) from overwriting edited `LastPreviewTimeline` when `!IsSidPreview`, queue a trailing render instead of dropping edits when `CommitTrackerOverrideEdit` hits `_preview.IsRendering` (`TimelineViewModel.cs:403-409`), order `TrackerStateRestored` so `TrackerViewModel` updates `LastTrackerSnapshot` before `TimelineViewModel.Rebuild()` (`MainViewModel.cs:41-42`, `ProjectSession.cs:632, 663-664`), and remove trailing `===` (`NoteKeyOff`) in `DeleteNoteInPianoRoll` (`TimelineViewModel.cs:455-457`). | **M** | None | `TimelineViewModel.cs`, `PreviewController.cs`, `PreviewAudioService.cs`, `MainViewModel.cs`, `ProjectSession.cs` |
| [x] | **P5-5** | **Fix `Gt2EffectLowering` 3-SID Slot Reservation & Loop-Back Instrument Restore:** Reserve the 3-SID empty-pattern slot (`MaxPatterns - 1 = 207`, matching `Pipeline.cs:880`) in `Gt2EffectLowering.ResolveLoweredPattern` (`L833`), and restore overridden `+Gxx`/`+Sxx` instruments on loop-back even when `ActiveInstId` changed inside the loop (`L918-924`). | **M** | None | `Gt2EffectLowering.cs` |
| [x] | **P5-6** | **Harden Instrument Cap, `CustomSidFontExporter`, `BindStRowToCurrent` & Synth Audition:** Look up instruments by `Id` instead of `allInstruments[spec.InstId - 1]` in `CustomSidFontExporter.cs:48-50`; enforce `Gt2Constants.MaxInstruments` (63) in `CreateCustomInstrument` (`PreviewAudioService.cs:3131`) & `AddCustomInstrumentFromNativeLocked` (`L4519`) and defer `EnterManualModeLocked()` (`L4070`) until ID allocation succeeds; call `SyncInstrumentDefInServiceList(Current)` in `BindStRowToCurrent` (`SynthViewModel.cs:3760-3814`); shift `CmdSetTempo` (`Data <= 1`) in `DeleteStRow` (`L3534-3539`); avoid silently wiping custom `PtRows`/`PtLoop` in `ApplyPulse` (`L2559-2588`); and call `ReleaseAllAuditionNotes()` in `OnSelectedChanged` (`L1405-1429`). | **M** | None | `CustomSidFontExporter.cs`, `PreviewAudioService.cs`, `SynthViewModel.cs` |
| [x] | **P5-7** | **Surface Order Toolbar 208-Cap Notices & Recompute `TotalRows` on Tail Extend:** Route `StatusNoticeRequested` from `TrackerViewModel.Tools.cs:943-1041` when `New`/`Unique`/`Insert` order toolbar buttons (`TrackerView.axaml.cs:690-712`) hit the 208-pattern cap, and recompute `TotalRows` in `CommitLiveEdit` (`TrackerViewModel.Editing.cs:1211-1213`) when `TryResolveOrExtendRow` extends a channel past `snap.TotalRows`. | **S** | None | `TrackerView.axaml.cs`, `TrackerViewModel.Tools.cs`, `TrackerViewModel.Editing.cs` |
| [x] | **P5-8** | **Polish Synth `!HasMidi` Visibility, `F6` Guard, `Shift+F1` Hint & Archive Precedence:** Bind `PreferTrackOverridesToggle`, `LoadedInstsOnlyToggle` and `MixOpt` `IsVisible` to `Session.HasMidi` (`SynthView.axaml:77-89`), add `!ctrl && !alt` to `Key.F6` in `TrackerGridControl.cs:994`, update `TrackerView.axaml:1216` (`Shift+F1` `+++` hint to include `Shift+0`), and prefer `activeSub?.MutableArrangement` over top-level `project.Tracker.MutableArrangement` when `ActiveSubtuneIndex > 0` in `ProjectArchive.ApplyToOptions` (`L512-513`). | **S** | None | `SynthView.axaml`, `TrackerGridControl.cs`, `TrackerView.axaml`, `ProjectArchive.cs` |
