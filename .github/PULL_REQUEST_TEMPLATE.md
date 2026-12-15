## Summary

<!-- Describe what this PR changes and why. -->

## Related Issue

<!-- Fixes #... -->

## Verification Checklist

- [ ] `cargo test --manifest-path native/chipforge_dsp/Cargo.toml --release` passes
- [ ] `dotnet build ChipForge.sln -c Release` succeeds with 0 warnings
- [ ] `dotnet run --project tests/ChipForge.Tests/ChipForge.Tests.csproj -c Release` passes
- [ ] `dotnet test tests/ChipForge.Gui.Tests/ChipForge.Gui.Tests.csproj -c Release` passes (including `LocaleParityTests` if any UI strings were added/updated across all 10 locales)
- [ ] No generated artifacts (`bin/`, `obj/`, `*.sidseeds`, temporary `.sidfont` files) included
