# ChipForge Studio – Agent Guidelines & Build Conventions

## 0. Project Status & Change Discipline (Active `v0.x` with Early Users)
- **No Internal Backwards Compatibility:** This is an active `v0.x` project with early external users, **not** an external-API commitment for internals. When changing internal interfaces, internal data structures, or logic, **remove** old signatures, legacy paths, shims, and fallback branches completely unless explicitly requested. Leaving compatibility code for old internal states is a defect. When upgrading internal binary store formats (e.g. `.sidseeds`), migrate existing local data files once via a lossless script rather than keeping legacy version reader fallbacks in production code. Breaking changes to user-facing file formats, exports, or documented CLI/UI contracts must be deliberate, documented, and approved.
- **No Silent Simplifications:** Optimizations and refactors must functionally preserve all existing branches (`if`/`switch`/error paths) and edge cases. Existing test assertions in `tests/` may only be changed or relaxed with explicit user approval. **When an existing test blocks a cleaner or better solution** (for example due to identical dummy fixtures or an outdated expectation), do **not** silently drop the improvement or keep a suboptimal design—actively raise it to the user with a clear recommendation.
- **Stop on Conflict & Mandatory Proof:** If a requirement cannot be met without losing functionality, STOP and report the conflict. Never end code changes with vague success claims; state (1) removed legacy symbols/paths, (2) for any removed condition, which code now handles that case, and (3) exact output of the build/test commands run.
- **Honest Audit Reporting & Exact Diffs:** Never downplay open audit findings as "minor gaps" when defects remain; report findings plainly by severity and declare an audit green only after an explicit `CLEAR` / `AUDIT BESTANDEN`. Before finalizing edits to existing docs/skills, verify `git diff` didn't accidentally drop existing lines.

## Build & Test Verification
- **Zero-Warning Policy (C# & Rust):** Both C# (`dotnet build` / `dotnet test`) and Rust (`cargo build` / `cargo test` in `native/chipforge_dsp/`) must always finish with **0 warnings, 0 errors**. Fix all compiler warnings at the root cause rather than suppressing them (`#pragma warning disable`, `[SuppressMessage]`, `#[allow(warnings)]`).
- **Release GUI Build (parallel-safe):**
  ```pwsh
  dotnet build src\ChipForge.Gui\ChipForge.Gui.csproj -c Release -p:UseSharedCompilation=false
  ```
  Use `-p:UseSharedCompilation=false` to avoid `CS2012` (`VBCSCompiler` file lock) when multiple agents build `ChipForge.Core` concurrently.
- **Targeted xUnit v3 Tests:**
  ```pwsh
  dotnet run --project tests\ChipForge.Tests\ChipForge.Tests.csproj -- -class ChipForge.Tests.TrackerSnapshotTests
  ```
- **GUI E2E Tests (Headless xUnit v3 + optional FlaUI UIA3):**
  ```pwsh
  dotnet test tests\ChipForge.Gui.Tests\ChipForge.Gui.Tests.csproj -c Release -p:UseSharedCompilation=false
  ```
  OS-level FlaUI smoke tests are opt-in (`$env:RUN_FLAUI="1"`). Use pure UIA3 patterns (`Invoke`, `Toggle`, `SelectionItem.Select`, `Window.Close`) instead of `Keyboard.SendInput`/`Mouse.SendInput` (blocked by Windows UIPI). Owned Avalonia windows (`Show(owner)`) appear as UIA children of `mainWindow`, not `desktop`.
- **Sequential `dotnet test` / `dotnet run`:** Never launch multiple `dotnet test` / `dotnet run` commands concurrently against `ChipForge.Core` / `ChipForge.Tests` (can trigger `MSBUILD : error MSB4166` child-node crashes); run them sequentially.
- **MSBuild Dynamic Item Metadata (`MSB4120` / `NETSDK1152`):** Inside a `<Target>`, never reference `%(Filename)%(Extension)` directly on `<None Include="...">` (or `<Content>`/`<Compile>`) if items of that type already exist (e.g. `app.manifest`) — MSBuild expands metadata against the existing items and collides output paths during `dotnet publish`. Always stage the glob in a dedicated helper item (e.g. `<_PackedSidFontFiles Include="..." />`) and reference `%(_PackedSidFontFiles.Filename)%(_PackedSidFontFiles.Extension)`.
- **Token & Context Hygiene (keep tool outputs compact without hiding warnings/errors):**
  - Prefer compact CLI output that preserves every warning/error: `dotnet build ... --nologo -v minimal`, `dotnet test ... --no-build --logger "console;verbosity=minimal"` (with `-class` filter), `cargo build --message-format=short`, and `cargo test -q`.
  - Redirect huge dumps (`ptxas`, SidFont autotune logs, audio-QA outputs, large `git diff`) to `scratch\*.log` and inspect only the summary and relevant lines via `Select-String` / `Get-Content -Tail`.
  - Locate symbols with `Select-String` first and pass explicit `StartLine`/`EndLine` ranges to `read_file` instead of reading whole large files.
  - Delegate broad codebase/log scans to `research` / `flash` subagents so raw outputs stay out of the main context; run `/compact` around 50–60% context usage (or start a fresh chat between distinct phases).
- **Audio Quality Gate (`chipforge-audio-judge`):** Whenever modifying MIDI→SID conversion (`ConversionPipeline`, voice allocation, accompaniment, post-optimizers), `.sng` playback, or `.sidfont` synth/filter logic, load `.agents/skills/chipforge-audio-judge/SKILL.md` and verify before/after snapshots via `ChipForge.Tools.exe audio-judge` (`ab` / `sng` + `diff` / `corpus-diff`); never commit changes returning Exit Code `3` (`VITALITY_GUARDRAIL_BREACH`). Never call `read_file` on full-song `.wav` exports—always use the `CCF-1` Zoom 0..3 funnel (`slice --probe` for `3.2s` `24 kHz` WAV + `768×384` Set-of-Mark PNG).

## Architecture & Safety Boundaries
- **Safe GUI / Unsafe Core:** `ChipForge.Gui` does **not** allow `unsafe` code. Place all `fixed` pointer / `NativeDsp` P/Invoke wrappers in `ChipForge.Core` (`AllowUnsafeBlocks=true`) and expose safe managed APIs to the GUI.
- **10-Language Localization & Live Culture Switching (`Locales/*.json`):** Every new user-facing string (XAML `{l:T ...}`, C# `Loc.Instance[...]` / `Loc.Format(...)`, Skia `DrawText`, and keycaps such as `Strg` vs. `Ctrl`) must be present across all **10** locale files under `src\ChipForge.Gui\Locales\` (`de`, `en`, `es`, `fi`, `fr`, `hu`, `it`, `nl`, `pl`, `sv`) without foreign-language leftovers. On `LanguageChanged`, rebuild dynamic ViewModel/code-behind `ComboBox` item lists while preserving the active selection (`SelectedIndex` / ID) so dropdowns never turn blank, and format displayed UI numbers with the active UI culture rather than mixed hardcoded dots/commas.

## Avalonia 12 UI & Responsive Layout Rules
- **Avalonia 12 API:** Use `PlaceholderText` (not obsolete `Watermark`) on `TextBox`, and declare `xmlns:*` only on root `<UserControl>` / `<Window>`.
- **Responsive Wrapping (`1024×680` to 4K):** Use `<FlexPanel Wrap="Wrap" ...>` for toolbars, budget strips, and bottom edit bars instead of rigid single-row `<DockPanel>` / `<StackPanel>` so controls never clip at minimal window widths.
- **No Vertical Card Stretching:** Set `VerticalAlignment="Top"` on `ItemsControl` using `<UniformGrid>` inside a `<ScrollViewer>` so card grids pack cleanly without large vertical gaps.
- **Explicit Empty States:** Whenever a workspace depends on a loaded file (e.g. `.sidfont`, `.mid`, `.sng`), hide inactive controls and show a centered welcome/drop-zone card plus a prominent error banner if loading failed.
- **Modern Window Chrome:** Every secondary window (`ForgeWindow`, `HelpWindow`, etc.) must use `ExtendClientAreaToDecorationsHint="True"` + `ExtendClientAreaTitleBarHeightHint="38..44"`, an integrated studio titlebar with `~148 px` right padding for native caption buttons, and `BeginMoveDrag` + double-click maximize. For borderless splash screens use `WindowDecorations="None"` (not obsolete `SystemDecorations`).
- **Compact Studio Controls & StatusBar Pills:** Prefer `ToggleButton Classes="chip"`, `ComboBox Classes="dense"`, and `segGroup` switches over oversized checkboxes or `NumericUpDown` spinners in narrow sidebars. Set `ClickMode="Press"` on compact `Height="20"` StatusBar buttons so they open on a single click.
- **In-Place Updates & Bound Collections:** Update matrix/tier card collections in-place via `ObservableObject` properties instead of `Clear()` + re-add (prevents layout jumps and broken double-clicks), and keep dynamic status lists (e.g. `ForgeViewModel.ActiveWorkers`) synchronized with their configured count (`OnWorkersChanged`).
- **Two-Tone VFD Color Discipline & Flat Grouping:** Reserve saturated Amber (`#F59E0B`) strictly for primary execution/playback CTAs and the active left-rail bar. Render active toggles, state pills, hardware selectors, and reference telemetry in Phosphor-Cyan on muted graphite. Avoid "Card-in-Card-Soup" (nested 1px boxes around single KPIs/badges) and align inline keycaps (`InlineUIContainer`) cleanly to text center/baseline so they never float above prose lines.
- **Honest Background Progress:** Never display `"Ready"` / `"Bereit"` next to an active indeterminate progress bar in `StatusBar`; show a specific busy status until background preview/autotune completes.

## Multi-Agent Git Hygiene
- Multiple agents may concurrently edit `native/chipforge_dsp/`, `tools/ChipForge.Tools/`, or `tests/`.
- Always check `git status -s` before committing and stage **only** the exact files modified by your task. Never stage, modify, or revert unrelated files.
- **Token-Efficient Subagents:** Default research and implementation subagents to `Model: "flash"` unless deep architectural reasoning is explicitly required.
- **Isolated Worktrees for Concurrent Agents:** When another agent is active in the main checkout, never run `git checkout` or switch branches there. Create a sibling worktree (`git worktree add -b <branch> <sibling-dir> origin/main`) and remove it after merge (`git worktree remove --force <dir>`). Fresh worktrees lack gitignored native DLLs — copy `bin_dev/chipforge_dsp*.dll` from the main checkout (into both `<wt>/bin_dev/` and `<wt>/tests/ChipForge.Tests/bin/Release/net10.0/`) before running native xUnit tests.
- **CI Wait Without Polling:** When waiting on GitHub PR checks in the background, use `gh event listen --resource <pr-url> --event com.github.pull_request.check_suite.status.changed.v1 --timeout 20m` instead of polling loops.

## DSP, CUDA & SidFont Invariants
- **Zero-Guardrail Optimization:** Every loss metric, spectral/temporal guard, and search heuristic in `native/chipforge_dsp/` MUST be 100% universal, continuous, and physically grounded. Never add instrument-specific `if` hacks or arbitrary clamps.
- **1:1 CPU/GPU Parity:** Any change to `AudioFeatures`, `FeatureMasks`, or `compute_patch_loss` in `native/chipforge_dsp/src/loss.rs` MUST be mirrored 1:1 in `cuda/resid_fp_loss.cu`, `cuda/resid_fp_types.h`, and `src/cuda_backend.rs`, verified with **0 register spills** (`build_cuda.ps1`) and `test_stage2b_gpu_features_and_loss_parity` (`pearson_r >= 0.9999`, `max_loss_diff < 1e-3`).
- **Full-Audible-Span Guard Coverage:** Never cap perceptual guards (pitch/vibrato, spectral jumps, envelope clicks/steps, AM flutter) at `gate_f` / `gate_s` or disable them on `short` (`0.18s`) notes; always evaluate across all audible frames (`norm_rms >= 0.04`) through the release tail and up to `10.5 kHz`.
- **Local Native DLL Build & Sync:** Locally build ONLY the `native` Rust DLL (`+stable-x86_64-pc-windows-msvc` + ScopeCppSDK `vc15`, `RUSTFLAGS="-C target-cpu=native -C target-feature=+crt-static"` — portable SIMD tiers are built by CI). Sync the built DLL to `native/chipforge_dsp/target/native/release/chipforge_dsp.dll`, `bin_dev/`, and `tools/ChipForge.Tools/bin/Release/net10.0/`. Avoid `MSB3027` locks by checking no `ChipForge.Tools.exe` is running (or build check outputs to `-o <scratch>`).
- **SidFont Source Hygiene & Approval Gates:** Always check `manifest.json -> source_sf2` before merging `.sidfont` packs (never merge `FluidR3_GM.sf2` test outputs into `MuseScore_General.sf2` packs). Never launch multi-hour full-bank builds or push `main` to `origin/main` without explicit user approval.
