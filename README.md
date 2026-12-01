# Midi2Sid

Standalone, cross-platform **MIDI-to-SID / GoatTracker 2** converter with a modular accompaniment engine and a native **Rust** DSP & psychoacoustic MOS 8580/6581 autotuner.

## Architecture

- **`src/Midi2Sid.Core`** (.NET 10): MIDI 1.0 parser, optimal grid & tempo quantization, 3-voice & Multi-SID (1–3 chips / 3–9 voices) channel allocator, Stage-2 percussion multiplexing, Stage-3 filter sovereignty, pattern & table optimizers, and modular `IAccompanimentStyle` registry (`none`, `bordun`, `discantus`, `estampie`, `organum`, `arpeggio`).
- **`native/midi2sid_dsp`** (Rust): Native `midi2sid_dsp.dll` / `.so` / `.dylib` implementing `FastGt2SidRenderer` (6-step SID ADSR, PolyBLEP, 2x oversampled reSID combined wavetables, Cytomic ZDF 2-pole SVF), `realfft`-based ERB/MR-STFT psychoacoustic loss, and `rayon`-parallelized Simulated Annealing optimization.
- **`src/Midi2Sid.Cli`** (.NET 10): Command-line interface.
- **`src/Midi2Sid.Gui`** (.NET 10 + Avalonia UI): Cross-platform desktop GUI with presets, dynamic accompaniment style selector, batch conversion, and live log output.

## Building & Testing

```pwsh
# 1. Build & test native Rust DSP library
cargo test --manifest-path native/midi2sid_dsp/Cargo.toml
cargo build --manifest-path native/midi2sid_dsp/Cargo.toml --release

# 2. Build & test .NET 10 solution
dotnet build Midi2Sid.sln
dotnet test tests/Midi2Sid.Tests/Midi2Sid.Tests.csproj
```

## External Tools (Optional)

- `gt2reloc` (GoatTracker 2 / GTUltra) for compiling `.sng` to `.sid`
- `zx02` for `.zx02` compression
- `vsid` (VICE) for playback
