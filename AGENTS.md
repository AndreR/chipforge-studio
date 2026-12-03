# Midi2Sid – Agent Guidelines & Build Conventions

## Build & Test Verification
- **Release GUI Build (parallel-safe):**
  ```pwsh
  dotnet build src\Midi2Sid.Gui\Midi2Sid.Gui.csproj -c Release -p:UseSharedCompilation=false
  ```
  Use `-p:UseSharedCompilation=false` to avoid `CS2012` (`VBCSCompiler` file lock) when multiple agents build `Midi2Sid.Core` concurrently. Always require **0 warnings, 0 errors**.
- **Targeted xUnit v3 Tests:**
  ```pwsh
  dotnet run --project tests\Midi2Sid.Tests\Midi2Sid.Tests.csproj -- -class Midi2Sid.Tests.TrackerSnapshotTests
  ```

## Architecture & Safety Boundaries
- **Safe GUI / Unsafe Core:** `Midi2Sid.Gui` does **not** allow `unsafe` code. Place all `fixed` pointer / `NativeDsp` P/Invoke wrappers in `Midi2Sid.Core` (`AllowUnsafeBlocks=true`) and expose safe managed APIs to the GUI.
- **Bilingual Localization (`Loc.cs`):** Every new user-facing string in `Midi2Sid.Gui` must be added to **both** the English and German dictionaries in `src\Midi2Sid.Gui\Loc.cs` (use `{l:T KeyName}` in XAML).

## Avalonia 12 UI & Responsive Layout Rules
- **Avalonia 12 API:** Use `PlaceholderText` (not obsolete `Watermark`) on `TextBox`, and declare `xmlns:*` only on root `<UserControl>` / `<Window>`.
- **Responsive Wrapping (`1024×680` to 4K):** Use `<FlexPanel Wrap="Wrap" ...>` for toolbars, budget strips, and bottom edit bars instead of rigid single-row `<DockPanel>` / `<StackPanel>` so controls never clip at minimal window widths.
- **No Vertical Card Stretching:** Set `VerticalAlignment="Top"` on `ItemsControl` using `<UniformGrid>` inside a `<ScrollViewer>` so card grids pack cleanly without large vertical gaps.
- **Explicit Empty States:** Whenever a workspace depends on a loaded file (e.g. `.sidfont`, `.mid`, `.sng`), hide inactive controls and show a centered welcome/drop-zone card plus a prominent error banner if loading failed.

## Multi-Agent Git Hygiene
- Multiple agents may concurrently edit `native/midi2sid_dsp/`, `tools/Midi2Sid.Tools/`, or `tests/`.
- Always check `git status -s` before committing and stage **only** the exact files modified by your task. Never stage, modify, or revert unrelated files.
