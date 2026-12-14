---
name: chipforge-ux-audit
description: >-
  Black-box end-user UX, domain-expert, and visual re-audit playbook for the
  compiled ChipForge.Gui.exe from a C64/DAW/Tracker user perspective. Use when
  auditing usability, click flows, shortcuts, tooltips, responsive layouts, or
  visually verifying the running application across resolutions without reading
  source code first.
---

# ChipForge Studio — End-User UX & Visual Audit Playbook

## 1. Core Audit Discipline (Black-Box First)
- **No Source-Code Reading During Discovery:** Launch and operate the compiled Release binary (`src\ChipForge.Gui\bin\Release\net10.0\ChipForge.Gui.exe`) purely as an experienced C64/GoatTracker2/DAW user. Only inspect source files *after* documenting UX defects, if transitioning to planning/fixes.
- **Inspect Every Screenshot Visually:** Never rely solely on UIA bounding rectangles—inspect every captured `.png` directly with `read_file` to catch clipped badges, overlapping toasts, VFD ghost glyphs, or truncated labels.
- **Keep Sample Workspaces Clean:** Copy test `.mid`/`.sng` files into a temporary scratch folder before converting so external asset repositories are never modified in place.

## 2. Windows Live UI Automation & Screenshot Harness
- **UIPI-Safe Input:** Windows UIPI blocks `SendKeys.SendWait`, `Keyboard.SendInput`, and `mouse_event`. Drive the UI with **pure UIA3 patterns** (`InvokePattern`, `TogglePattern`, `SelectionItemPattern`, `ValuePattern`, `WindowPattern.Close`). For Win32 `#32770` file dialogs, use `WM_SETTEXT` / `BM_CLICK`.
- **Reliable Screenshots:** `Graphics.CopyFromScreen` fails in headless/sandboxed sessions. Use Win32 `PrintWindow(hwnd, hdc, 2)` (`PW_RENDERFULLCONTENT = 2`) after `MoveWindow(...)` and a short settle delay (`500–900 ms`).
- **Owned Secondary Windows:** Avalonia dialogs/windows opened via `Show(owner)` / `ShowDialog(owner)` (`ForgeWindow`, `HelpWindow`, `AboutDialog`, overwrite confirmation) appear as UIA **children of `mainWindow`**, falling back to `RootElement` if unowned.

## 3. Resolution & Chrome Matrix
Test at **`1024×680`** (minimum), **`1280×800`**, **`1440×860`**, and **`2560×1440`** (when available):
- **HeaderBar:** Project chip, mode badge, hardware summary, preset dropdown, and action buttons must never clip mid-text or collide with the right `192 px` native caption buttons (`Fullscreen`, `Minimize`, `Maximize`, `Close`).
- **Left Navigation Rail:** At `680 px` height, all workspace tabs scroll cleanly while the bottom `Monitor` and `Console` toggles remain permanently visible and clickable.
- **Toasts & Overlays:** Floating toasts sit top-right without blocking the Tracker bottom edit bar. Modal overlays (`Ctrl+K`, `Ctrl+H`, `Shift+F1`) wrap cleanly and dismiss on `Esc` or outside backdrop click.
- **Scrollable Tool Sidebars:** `SidFontView` matrix/audition controls and `ForgeWindow` option chips wrap/scroll cleanly without clipped controls.

## 4. Essential C64 / Tracker User Journeys
1. **Empty State & Discoverability:**
   - Verify inactive `Timeline`/`Tracker` views show explicit empty-state actions instead of dead controls.
   - Hover key controls across all 8 tabs + `TransportBar` + `MonitorDock` + `ScopeStage` to verify self-explanatory labels or localized tooltips.
2. **MIDI Conversion & Relocator Failure Safety:**
   - Load a `.mid`, trigger `Convert (F5)`, verify `gt2reloc` missing/failure never creates/overwrites a `0 B` `.sid` and clicking the StatusBar warning jumps cleanly to `Tools`.
   - Verify existing `.sng`/`.sid` outputs trigger an overwrite confirmation dialog before overwriting.
3. **Standalone `.sng` & CLI Launch:**
   - Open a `.sng` via file menu, `Project` input path, and CLI argument (`ChipForge.Gui.exe <file.sng>`): verify `HeaderBar` shows the `.sng` name, `GT2 .sng-Modus`, and the `MIDI` A/B toggle is disabled.
4. **New Empty SID Song & Pattern Editor:**
   - Create `+ Neuer leerer SID-Song`, enter notes (`Space` edit mode), test `=== Off` (`1` / `-` / toolbar button), block select + `Ctrl+X/C/V` (verify uncut notes and pattern lengths remain intact after the `300 ms` preview re-render), and switch per-column pattern length (`V1 Pat` … `V9 Pat`).
   - Verify `F1` opens global `HelpWindow`, `Shift+F1` toggles the Tracker Shortcuts Overlay, `F6`/`F7` play from cursor, and `F8` stops playback.
5. **Scope Stage (`⛶ Bühne`) & VFD Telemetry:**
   - Play a song with sub-instruments and pulse instruments: check `↳` / `↳#XX` redirect badge (with tinted amber background), right-aligned `PW`/`PWM` readout in wide `5×7` headers, `$D420` hex format, VFD `CLOCK`/`RASTER` spacing, and temporary Mute (Left-click) / Solo (Right-click) on both channel chips and voice scope cells.

## 5. Automated Capture Harness (`capture_audit.ps1`)
Use the bundled script `p:\GameDev\Dev\ChipForgeStudio\.agents\skills\chipforge-ux-audit\capture_audit.ps1` to reproduce black-box screenshot suites in one command without reinventing Win32/UIA3 boilerplate:
```pwsh
powershell -ExecutionPolicy Bypass -File .\.agents\skills\chipforge-ux-audit\capture_audit.ps1 `
    -OutDir <scratch_dir> `
    -SngFile <sample.sng> `
    -MidFile <sample.mid> `
    -Suite All
```
- **Suites (`-Suite`):** `All`, `Empty` (tabs + Console + Help + Forge), `SplashAboutPopups` (30 ms Win32 Splash poll, About, `Theme & Sprache` / `Hardware` HWNDs via `EnumWindows`, `Kombi`-Composer, `Shift+F1` Shortcuts overlay), `Loaded`, `Stage` (`VFD=ON` & `VFD=OFF`), `Compact` (`1024×680`), and `Lang` (live `DE ↔ EN` check on dynamically populated ComboBoxes & static labels).
- **Modal Dialog Safety:** Triggers like `About`, `+ Kombi`, and `?` execute `InvokePattern` on a background runspace (`Trigger-PopupOrWinAndCapture`) so modal `ShowDialog` calls cannot deadlock the UIA driver.
- **State Restoration:** Unless `-NoRestoreState` is passed, the script resets the persisted UI language back to `DE` (`Projekt`) and toggles Stage `VFD` back `ON` before exiting.
- **Visual Anti-Slop Rubric:** Inspect every captured `.png` against Card-in-Card-Soup, Two-Tone Semantic Discipline (**Amber** strictly for primary execute/play CTAs & active rail bar; **Phosphor-Cyan** on graphite for active states/toggles/reference metrics), `1024×680` wrapping/truncation, live culture decimal & terminology consistency, and protecting working Style Anchors (`Scope Stage` VFD ON/OFF, VFD transport clock, `Monitor` dock, Tracker hex grid & Synth ADSR knobs).
- **Stage Exit & Deterministic `ToggleState`:** Inside Scope Stage, the exit button switches its UIA Name to `Beenden` / `Exit`; always read `TogglePattern.Current.ToggleState` on the `VFD` button before capturing `VFD=ON`/`VFD=OFF` and restore `On` explicitly.
- **Full Dialog & Copywriting Coverage:** Include `SplashWindow`, `AboutDialog`, `HelpWindow`, `ForgeWindow`, and Avalonia `Popup` HWNDs (`EnumWindows`) alongside workspace tabs. Audit copywriting for mixed-language tokens (`Ctrl` vs. `Strg`), duplicated taglines, and floating `InlineUIContainer` keycaps—while preserving intentional Unicode glyphs and typographic en-dashes (`–`).
