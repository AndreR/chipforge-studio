# ChipForge Studio

C64 Multi-SID / GoatTracker 2 (`.sng`, `.sid`, `.prg`, `.zx02`) workstation and MIDI-to-SID converter built with .NET 10, Avalonia, SkiaSharp, and a native Rust DSP/autotuner library (`chipforge_dsp`).

![ChipForge Studio — SID Oscilloscope Stage (VFD Mode)](docs/screenshots/stage_vfd.png)

## Quick Start (Prebuilt Releases)

1. Download the archive for your platform (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`) from [Releases](../../releases).
2. Extract the archive (includes `gui/`, `cli/`, `sidfonts/`, `LICENSE`, and `README.md`).
3. Run `ChipForge.Gui` (`ChipForge.Gui.exe` on Windows), drop a `.mid` or `.sng` file into the window, and press **F5** to convert or **Ctrl+Space** to audition.

### Included `.sidfont` Packs (`sidfonts/`)

- `Default_GM_8580.sidfont` — Multi-profile General MIDI + Drum bank optimized for MOS 8580 across `1×`, `2×`, and `4×` multispeeds (shared deduplicated `SDFV` v3 visuals).
- `Medieval_Classics_8580_1x.sidfont` — Classic & medieval presets including Bass+Drum `combo:` instruments.
- `HVSC_Classics_8580_1x.sidfont` — Curated C64 instruments extracted from HVSC SID register traces and GoatTracker 2 presets.

You can stack multiple `.sidfont` packs in the SidFont workspace (`+ Stack Pack`), reorder priority via Drag & Drop, compare `1×` / `2×` / `4×` variants side-by-side (`Speed A/B`), and resync tiers across speeds in Forge (`Cascade Sync` `1× → 2×/4×` and `Backport` `4×/2× → 2×/1×`).

## Features

- **MIDI & `.sng` Conversion:** Parses Standard MIDI Files (Format 0/1), detects grid/tempo changes, and maps tracks onto 1–3 SID chips (3–9 voices, PSID v2/v3/v4, PAL 50 Hz / NTSC 60 Hz, multispeed `1×`–`4×`).
- **Native SID Engine (`chipforge_dsp`):** Cycle-accurate MOS 6581 / 8580 emulation, `realfft` ERB/MR-STFT perceptual loss, `rayon` Simulated Annealing autotuner (plus optional CUDA acceleration), and direct in-memory `.sf2` playback via `rustysynth` (no external `fluidsynth` required).
- **Interactive Tracker, Timeline & Scope Stage:** 3/6/9-channel GoatTracker 2 pattern editor and bar-level Timeline + Piano Roll (`GT2-Patterns` view), live USB MIDI input in Tracker & Synth, 8-tier `.sidfont` inspector with `256×144` ERB spectrograms, fullscreen oscilloscope stage (`F11` with VFD telemetry toggle), offline `F1` manual / `Shift+F1` shortcut overlay, live 10-language & theme switching, and Ultimate 64 LAN streaming.
- **Modular Accompaniment (`IAccompanimentStyle`):** `none`, `bordun`, `discantus`, `estampie`, `organum`, and `arpeggio`.
- **C64 Export & Compaction:** Exports `.sng` (GTS5), `.sid`, `.prg` (via `gt2reloc`), stereo WAV, per-voice WAV stems, and oscilloscope MP4 videos; optional RAM budget compaction (`--max-ram-bytes`).

## Workspace Overview

| Timeline & Piano Roll | SID Tracker & Synth-Dock |
| :---: | :---: |
| ![Timeline and Piano Roll](docs/screenshots/timeline_pianoroll.png) | ![SID Tracker and Synth-Dock](docs/screenshots/tracker_editor.png) |

| SidFont Visualizer & Tester | SidFont Forge (Batch & Combo Optimizer) |
| :---: | :---: |
| ![SidFont Visualizer and Tester](docs/screenshots/sidfont_tester.png) | ![SidFont Forge Cluster Map](docs/screenshots/sidfont_forge.png) |

## Video Tutorials

Complete **7-episode tutorial series** (1440p, English narration, chapters, and English `.srt` captions — [YouTube Playlist](https://www.youtube.com/playlist?list=PLG_JnB-Sy5xo)):

1. [Quick Start: Your First C64 SID Song in 5 Minutes](https://youtu.be/8IHQE7Mj9jQ) (`2:51`)
2. [Project Setup, Hardware Targets & Track Mapping](https://youtu.be/BOnMoFXARXc) (`3:06`)
3. [Arrangement, Stanzas & Accompaniment Styles](https://youtu.be/O7fOgWtwSYU) (`1:37`)
4. [Synth Rack, ADSR, Filters, PWM & Tables](https://youtu.be/EHqr1bsd_XU) (`2:12`)
5. [SidFont Tester, Spectrograms & Forge](https://youtu.be/hdVUEk3kbRU) (`2:17`)
6. [Timeline, GoatTracker 2 Editor & Monitor Dock](https://youtu.be/UhljYZUI7K8) (`2:17`)
7. [Tools, Exports, MP4 Videos & CLI Automation](https://youtu.be/oqg5os0-FdQ) (`1:45`)

## Build and Test from Source

Requires **.NET 10 SDK** and **Rust (`cargo`)** (plus `libasound2-dev pkg-config` on Linux).

```pwsh
# Native DSP library
cargo test --manifest-path native/chipforge_dsp/Cargo.toml --release
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release

# .NET solution & tests
dotnet build ChipForge.sln -c Release
dotnet run --project tests/ChipForge.Tests/ChipForge.Tests.csproj -c Release
dotnet test tests/ChipForge.Gui.Tests/ChipForge.Gui.Tests.csproj -c Release

# Desktop UI
dotnet run --project src/ChipForge.Gui/ChipForge.Gui.csproj -c Release
```

## CLI Examples

```pwsh
# Single-SID (MOS 8580) with quality score
dotnet run --project src/ChipForge.Cli -c Release -- song.mid -o song.sng --score

# Autotune against a SoundFont
dotnet run --project src/ChipForge.Cli -c Release -- song.mid --autotune --sf2 MuseScore_General.sf2

# Dual-SID (8580 + 6581)
dotnet run --project src/ChipForge.Cli -c Release -- song.mid --num-sids 2 --sid-models 8580,6581

# Fit within a 5120-byte C64 RAM budget
dotnet run --project src/ChipForge.Cli -c Release -- song.mid --max-ram-bytes 5120 --no-master-vol

# Pack / unpack .sidfont v2 source packs (visual assets sync automatically from GitHub Releases)
dotnet tools/ChipForge.Tools/bin/Release/net10.0/ChipForge.Tools.dll sidfont-pack --src sidfonts-src/Default_GM_8580 --out sidfonts/Default_GM_8580.sidfont
```

Common flags:
- `--sid-model 8580|6581`, `--sid-models 8580,6581,...`
- `--num-sids 1|2|3`, `--sid2-addr 0xD420`, `--stereo-stage orchestral|spectral`
- `--accompany`, `--no-accompany`, `--accompany-style auto|none|bordun|discantus|estampie|organum|arpeggio`
- `--autotune`, `--sf2 <path>`, `--sidfont <pack.sidfont>`, `--brightness <float>`, `--filter-routing auto|separate|all`
- `--max-ram-bytes <N>`, `--no-master-vol`, `--multispeed 1..16`, `--score`
- `--gt2reloc <path>`, `--zx02 <path>` (optional; searched on `PATH` by default)

## Adding Accompaniment Styles

Implement `IAccompanimentStyle` in `ChipForge.Core.Accompaniment` and register it in `AccompanimentStyleRegistry`:

```csharp
public sealed class MyCustomStyle : IAccompanimentStyle
{
    public string Id => "my_style";
    public string DisplayName => "My Custom Style";
    public string Description => "Custom accompaniment generator.";
    public double ScoreSuitability(AccompanimentContext context) => 0.0;
    public AccompanimentResult Generate(AccompanimentContext context) { ... }
}
```

The GUI picks up registered styles automatically.

## UI Translations

ChipForge Studio ships with 10 UI languages in `src/ChipForge.Gui/Locales/` (`de`, `en`, `es`, `fi`, `fr`, `hu`, `it`, `nl`, `pl`, `sv`).
To add or update a translation, keep all keys aligned with `en.json` (`LocaleParityTests` enforces full key parity across all locale files). The offline `F1` manual (`src/ChipForge.Gui/Locales/Help/*.json`) also ships in all 10 languages.

## Releases

Pushing a version tag (`v*`) on `main` triggers `.github/workflows/release.yml`, which runs `ChipForge.Tests` and `ChipForge.Gui.Tests`, builds all 5 platform targets, bundles `sidfonts/`, `LICENSE`, `README.md`, and `.sha256` checksums, and publishes the GitHub Release (tags containing `-` such as `v0.2.0-beta` are marked as Pre-release automatically):

```pwsh
git tag v0.2.0-beta
git push origin v0.2.0-beta
```

## Contributing

Bug reports, `.sidfont` improvements, locale updates, and PRs are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md). For questions, beta feedback, ideas, or sharing outputs, use [Discussions](https://github.com/AndreR/chipforge-studio/discussions). Current progress is tracked on the [Roadmap](https://github.com/users/AndreR/projects/2).

## License & Credits

- **ChipForge Studio (.NET / C# GUI, CLI, `.sidfont` format & tools):** [MIT License](LICENSE) — Copyright © 2026 André Reichelt (von Blankenburg).
- **Native SID emulation (`native/chipforge_dsp/src/resid_fp.rs` & wavetables):** Based on **reSIDfp** (Dag Lem, Antti S. Lankila) and **GoatTracker 2** (Lasse Öörni) under **GPLv2+**. Compiled binary releases that bundle `chipforge_dsp` are therefore distributed under the terms of **GPLv2+**.
- **Third-party crates & packages:** `Avalonia`, `CommunityToolkit.Mvvm`, `SkiaSharp`, `rayon`, `realfft`, `rand`, `once_cell`, `rustysynth`, `cpal` (MIT / Apache-2.0 / BSD).
