# ChipForge Studio

MIDI-to-SID / GoatTracker 2 (`.sng`, `.sid`, `.zx02`) converter built with .NET 10, Avalonia, and a native Rust DSP/autotuner library (`chipforge_dsp`).

## What it does

- Parses Standard MIDI Files (Format 0/1), detects grid/tempo changes, and maps tracks onto 1–3 SID chips (3–9 voices, PSID v2/v3/v4).
- Includes 71 built-in SID instruments with embedded VICE ReSID BS.1770 loudness profiles for both MOS 8580 and MOS 6581.
- Optional per-section filter and patch autotuning (`--autotune`) using a native Rust SID renderer, `realfft` ERB/MR-STFT loss, `rayon` Simulated Annealing, and direct in-memory `.sf2` playback via `rustysynth` (no external `fluidsynth` process needed).
- Modular accompaniment system (`IAccompanimentStyle`) with `none`, `bordun`, `discantus`, `estampie`, `organum`, and `arpeggio`.
- Optional C64 RAM compaction (`--max-ram-bytes`) and `0x06`/`0x0D`/`0x0E`/`0x0F` tracker FX handling.

## Build and test

Requires .NET 10 SDK and Rust (`cargo`).

```pwsh
# Native DSP library
cargo test --manifest-path native/chipforge_dsp/Cargo.toml
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release

# .NET solution & tests
dotnet build ChipForge.sln
dotnet test --project tests/ChipForge.Tests/ChipForge.Tests.csproj

# Desktop UI
dotnet run --project src/ChipForge.Gui/ChipForge.Gui.csproj
```

## CLI examples

```pwsh
# Single-SID (MOS 8580) with quality score
dotnet run --project src/ChipForge.Cli -- song.mid -o song.sng --score

# Autotune against a SoundFont
dotnet run --project src/ChipForge.Cli -- song.mid --autotune --sf2 FluidR3_GM.sf2

# Dual-SID (8580 + 6581)
dotnet run --project src/ChipForge.Cli -- song.mid --num-sids 2 --sid-models 8580,6581

# Fit within a 5120-byte C64 RAM budget
dotnet run --project src/ChipForge.Cli -- song.mid --max-ram-bytes 5120 --no-master-vol
```

Common flags:
- `--sid-model 8580|6581`, `--sid-models 8580,6581,...`
- `--num-sids 1|2|3`, `--sid2-addr 0xD420`, `--stereo-stage orchestral|spectral`
- `--accompany`, `--no-accompany`, `--accompany-style auto|none|bordun|discantus|estampie|organum|arpeggio`
- `--autotune`, `--sf2 <path>`, `--brightness <float>`, `--filter-routing auto|separate|all`
- `--max-ram-bytes <N>`, `--no-master-vol`, `--multispeed 1..16`, `--score`
- `--gt2reloc <path>`, `--zx02 <path>` (optional; searched on `PATH` by default)

## Adding accompaniment styles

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

## UI translations

Built-in UI languages are `en` and `de` (`src/ChipForge.Gui/Loc.cs`). To add another language, place a `<lang>.json` file in `Locales/` next to the GUI binary using the same keys.

## Releases

Pushing a version tag (`v*`) on `main` triggers `.github/workflows/release.yml` to build and attach `win-x64`, `linux-x64`, and `osx-arm64` packages to a GitHub Release:

```pwsh
git tag v0.1.0
git push origin v0.1.0
```

## License & Credits

- **ChipForge Studio (.NET / C# GUI, CLI, `.sidfont` format & tools):** [MIT License](LICENSE) — Copyright © 2026 André Reichelt (von Blankenburg).
- **Native SID emulation (`native/chipforge_dsp/src/resid_fp.rs` & wavetables):** Based on **reSIDfp** (Dag Lem, Antti S. Lankila) and **GoatTracker 2** (Lasse Öörni) under **GPLv2+**. Compiled binary releases that bundle `chipforge_dsp` are therefore distributed under the terms of **GPLv2+**.
- **Third-party crates & packages:** `Avalonia`, `CommunityToolkit.Mvvm`, `SkiaSharp`, `rayon`, `realfft`, `rand`, `once_cell`, `rustysynth`, `cpal` (MIT / Apache-2.0 / BSD).
