# Contributing to ChipForge Studio

Thanks for helping improve ChipForge Studio. Bug reports, test cases, `.sidfont` refinements, translations, and pull requests are all welcome. For questions, ideas, or beta feedback, use [Discussions](https://github.com/AndreR/chipforge-studio/discussions).

## Development Setup

You need:
- **.NET 10 SDK**
- **Rust (`cargo` / `rustc` stable)**
- On Linux: `libasound2-dev` and `pkg-config` (for `cpal` audio output)

Build and run all tests locally before opening a PR:

```pwsh
# 1. Native Rust DSP tests & release library
cargo test --manifest-path native/chipforge_dsp/Cargo.toml --release
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release

# 2. .NET solution & Core tests
dotnet build ChipForge.sln -c Release
dotnet run --project tests/ChipForge.Tests/ChipForge.Tests.csproj -c Release

# 3. GUI & Locale Parity tests
dotnet test tests/ChipForge.Gui.Tests/ChipForge.Gui.Tests.csproj -c Release
```

## Pull Request Guidelines

- Target the `main` branch using a descriptive feature or fix branch.
- Keep commits focused and avoid committing generated `bin/`, `obj/`, or temporary `.sidfont` test files.
- **UI Locales:** If you add or rename any localization key in `src/ChipForge.Gui/Locales/en.json`, update all 10 locale files (`de`, `en`, `es`, `fi`, `fr`, `hu`, `it`, `nl`, `pl`, `sv`) so `LocaleParityTests` stays green. Keep dynamic `ComboBox`/code-behind lists refreshing cleanly on live language switches, use active UI culture number formatting, and localize keycaps (`Strg` vs. `Ctrl`) without foreign-language leftovers.
- **UI & Visual Checks:** Verify responsive layouts down to `1024×680` and avoid unrequested visual clutter; you can run `.agents/skills/chipforge-ux-audit/capture_audit.ps1` against the Release GUI binary to capture full black-box verification suites.
- **Licensing:** C# contributions under `src/` and `tests/` are licensed under the [MIT License](LICENSE). Changes to `native/chipforge_dsp/src/resid_fp.rs` and `sid_model.rs` remain under **GPLv2+** (reSIDfp / GoatTracker 2).
