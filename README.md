# Midi2Sid

Standalone, cross-platform **MIDI-to-SID / GoatTracker 2** converter with a modular accompaniment engine and a native **Rust** DSP & psychoacoustic MOS 8580/6581 autotuner.

## Key Features

- **Universal MIDI 1.0 → GoatTracker 2 (`.sng`) / PSID (`.sid`) / `.zx02`:** Supports Format 0/1 MIDIs, automatic grid detection, 71 built-in historical & orchestral SID instruments, expressive `0x0F`/`0x0E` tempo agogics, and hardware-safe `0x06` dynamics.
- **Multi-SID (1–3 Chips / 3–9 Voices):** Supports PSID v2 (1-SID), PSID v3 (2-SID), and PSID v4 (3-SID) with chip-local Ring Modulation.
- **Native Rust DSP & In-Memory SoundFont Autotuner (`midi2sid_dsp`):**
  - `FastGt2SidRenderer` (6-step SID ADSR, PolyBLEP, 2x oversampled reSID combined wavetables, Cytomic ZDF 2-pole SVF).
  - Direct `.sf2` probe rendering in-memory via `rustysynth` (no external `fluidsynth` subprocesses or temp files).
  - `rayon`-parallelized Simulated Annealing + `realfft` ERB/MR-STFT psychoacoustic loss.
- **Embedded Loudness Calibration:** Calibrated VICE ReSID BS.1770 LUFS profiles for both **MOS 8580** and **MOS 6581** embedded directly into `Midi2Sid.Core`.
- **Modular Accompaniment Engine (`IAccompanimentStyle`):** Easily add new accompaniment styles without touching the core allocator.
- **Cross-Platform Avalonia Desktop UI (`Midi2Sid.Gui`):** Live `EN` / `DE` localization (extensible via `Locales/<lang>.json`), presets, batch mode, and tool path persistence.

---

## Building & Testing

```pwsh
# 1. Build & test native Rust DSP library
cargo test --manifest-path native/midi2sid_dsp/Cargo.toml
cargo build --manifest-path native/midi2sid_dsp/Cargo.toml --release

# 2. Build & test .NET 10 solution
dotnet build Midi2Sid.sln
dotnet test --project tests/Midi2Sid.Tests/Midi2Sid.Tests.csproj

# 3. Launch Desktop GUI
dotnet run --project src/Midi2Sid.Gui/Midi2Sid.Gui.csproj
```

---

## CLI Usage (`Midi2Sid.Cli`)

```pwsh
# Standard 1-SID conversion (MOS 8580)
dotnet run --project src/Midi2Sid.Cli -- song.mid -o song.sng --score

# With native Rust + SoundFont autotuner
dotnet run --project src/Midi2Sid.Cli -- song.mid --autotune --sf2 path/to/FluidR3_GM.sf2

# Dual-SID (6 voices) with MOS 8580 + 6581
dotnet run --project src/Midi2Sid.Cli -- song.mid --num-sids 2 --sid-models 8580,6581

# Strict C64 RAM budget (e.g. 5120 bytes @ $E800-$FBFF)
dotnet run --project src/Midi2Sid.Cli -- song.mid --max-ram-bytes 5120 --no-master-vol
```

### Main Flags
- `--sid-model 8580|6581` / `--sid-models 8580,6581,...`
- `--num-sids 1|2|3`, `--sid2-addr 0xD420`, `--stereo-stage orchestral|spectral`
- `--accompany` / `--no-accompany`, `--accompany-style auto|none|bordun|discantus|estampie|organum|arpeggio`
- `--autotune`, `--sf2 <path>`, `--brightness <float>`, `--filter-routing auto|separate|all`
- `--max-ram-bytes <N>`, `--no-master-vol`, `--multispeed 1..16`, `--score`
- `--gt2reloc <path>`, `--zx02 <path>` (optional; auto-detected from `PATH` if omitted)

---

## Extending Accompaniment Styles (`IAccompanimentStyle`)

Implement `IAccompanimentStyle` in `Midi2Sid.Core.Accompaniment` and register it in `AccompanimentStyleRegistry`:

```csharp
public sealed class MyCustomStyle : IAccompanimentStyle
{
    public string Id => "my_style";
    public string DisplayName => "My Custom Style";
    public string Description => "Custom accompaniment generator.";
    public double ScoreSuitability(AccompanimentContext context) => 0.0;
    public AccompanimentResult Generate(AccompanimentContext context) { /* ... */ }
}
```

The Avalonia GUI dynamically populates its style dropdown directly from `AccompanimentStyleRegistry`.

---

## Adding UI Translations

Drop a `<lang>.json` file (e.g. `fr.json`) into a `Locales/` folder next to `Midi2Sid.Gui` using the keys from `src/Midi2Sid.Gui/Loc.cs`. It will automatically appear in the top-right language selector.

---

## Releases

Push a semantic version tag (`v*`) on `main` to trigger `.github/workflows/release.yml` and publish `win-x64`, `linux-x64`, and `osx-arm64` archives:

```pwsh
git tag v0.1.0
git push origin v0.1.0
```
