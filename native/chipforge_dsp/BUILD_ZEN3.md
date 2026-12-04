# Local & SIMD-Tiered Builds (`chipforge_dsp`)

> **Warning:** Binaries built with `-C target-cpu=native` or `-C target-cpu=znver3` use CPU-specific instructions/scheduling and are intended **only for local use**. Portable CI/GitHub releases build `SSE2` (`target/release`), `x86-64-v3` (`target/release_v3`), and `x86-64-v4` (`target/release_v4`).

## Runtime Selection Priority (`NativeDsp`)

1. `CHIPFORGE_DSP_PATH` environment variable (if set and file exists)
2. `chipforge_dsp_native` (`target/native` — local `-C target-cpu=native` build)
3. `chipforge_dsp_v4` (`target/release_v4` — generic `x86-64-v4` / AVX-512)
4. `chipforge_dsp_zen3` (`target/zen3` — AMD Family `>= 0x19` + `v3` ISA)
5. `chipforge_dsp_v3` (`target/release_v3` — generic `x86-64-v3`: AVX2+FMA+BMI1/2+LZCNT)
6. `chipforge_dsp_avx2` (`target/release_avx2` — legacy `+avx2,+fma` build)
7. `chipforge_dsp` (`target/release` — portable `SSE2` baseline)

## Standard Recipe for Local Builds (`native`)

Auto-detects the host CPU (Zen 3 on Ryzen 9 5950X). `ChipForge.Core.csproj` bundles it as `chipforge_dsp_native.dll` when present:

```pwsh
$env:RUSTFLAGS = "-C target-cpu=native"
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release --target-dir native/chipforge_dsp/target/native
```

## Reproducible Zen 3 Recipe (`znver3`)

Explicitly targets AMD Zen 3 regardless of host CPU auto-detection (`chipforge_dsp_zen3.dll`):

```pwsh
$env:RUSTFLAGS = "-C target-cpu=znver3"
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release --target-dir native/chipforge_dsp/target/zen3
```

## Portable Release Tiers (`x86-64-v3` & `x86-64-v4`)

```pwsh
$env:RUSTFLAGS = "-C target-cpu=x86-64-v3"
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release --target-dir native/chipforge_dsp/target/release_v3

$env:RUSTFLAGS = "-C target-cpu=x86-64-v4"
cargo build --manifest-path native/chipforge_dsp/Cargo.toml --release --target-dir native/chipforge_dsp/target/release_v4
```

## Measured Verification on AMD Ryzen 9 5950X (Zen 3, 16C/32T)

- **Bit-identity:** `AVX2+FMA`, `x86-64-v3`, `znver3`, and `native` are **100% bit-identical** on both `bench-instr --programs 0,24,52 --iters 140 --seed-mode both` (6/6 against `baseline_guard`) and `--effort normal` (`population = 8`, 6/6 identical).
- **Speedup vs. portable `AVX2+FMA` (`+avx2,+fma`):**
  - `--effort normal` (`pop = 8`, 6 runs total): `60.63 s` (`AVX2+FMA`) -> `49.16 s` (`znver3`, **1.23x**), `49.08 s` (`native`, **1.24x**), `47.33 s` (`x86-64-v3`, **1.28x**).
  - `baseline_1200` (`pop = 1`, single call): `13.64 s` (`AVX2+FMA`) -> `12.02 s` (`v3`), `12.52 s` (`znver3`), `12.38 s` (`native`, **1.09-1.14x**).
  - `Thorough` / `Exhaustive` (21–24 active cores): `18.43–20.51 s` / `67.92–74.08 s` (all-core boost & cache bandwidth dominate at >20 active cores).

