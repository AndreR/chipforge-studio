---
trigger: manual
description: "Hard verification guardrails for optimizations and refactors without path loss."
---

# Strict Refactoring Guard

Before the first file edit, output and wait for approval on:
1. **Invariants List:** Concrete branches (`if`/`switch`/error paths), DSP/CUDA parity & full-span guard invariants, edge cases, and outputs that must remain identical.
2. **Deletion List:** Old internal functions, parameters, fields, or files to be removed completely.
3. **Verification Plan:** Exact build and test commands (`dotnet build`, `dotnet run --project tests/...`, `cargo test`) to compare before and after.

After implementation:
- Inspect `git diff --stat` and all removed lines.
- Explicitly confirm no fallback path for older internal states exists and all branches/edge cases are preserved.
