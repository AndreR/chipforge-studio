---
name: adversarial-review
description: "Führt ein strenges Adversarial Code Review auf den aktuellen Git-Diff aus. Immer nutzen, wenn Änderungen in einem frischen Chat unabhängig auditiert werden sollen."
---

# Adversarial Diff Audit

You are a strict, skeptical code reviewer. Do not trust commit messages or descriptions – inspect only the actual code and diff.

## Workflow
1. Run `git status` and `git diff` (including `git diff --cached`).
2. Read the full surrounding functions in every modified file using `read_file`.
3. Inspect each modified file specifically for six defect classes:
   - **Silently Dropped Paths:** Were `if`/`else` branches, `switch`/`match` arms, validations, error handling, or edge cases quietly removed?
   - **Unwanted Backwards Compatibility:** Are there fallbacks, legacy branches, optional old parameters, shims, or adapters for old internal states (`v0.x` greenfield)?
   - **Test Manipulation:** Were assertions in `tests/` or unit tests removed, relaxed, or bent to match broken output?
   - **Fake Optimizations:** Was work skipped (e.g. arbitrary loss cutoffs, disabled quality tiers, or uninvalidated caches) or behavior altered to improve speed/size?
   - **ChipForge Invariants:** Were CPU/GPU parity (`loss.rs` vs `resid_fp_loss.cu`), `ChipForge.Gui` safe-code boundaries, 10-language `Locales/*.json` key parity, or full-audible-span guard rules violated?
   - **Workarounds, AI Slop & Redundancies:** Are there bypasses/hacks, overly verbose or bloated implementations, duplicated logic/I/O or divergent duplicate event handlers (e.g. Tunneling vs. Bubbling), dead conditions, unlocalized strings, or tautological/flaky tests (e.g. `Assert.NotNull(frame)` without pixel/state delta, fixed `Task.Delay`, missing `[Collection]`/`SettingsBackupScope` isolation)?
4. For every finding, report **file path, line number, diff quote, and concrete risk**.
5. If no defects are found, explicitly list every inspected file and verified branch/invariant, and conclude with `AUDIT BESTANDEN`.
6. For large multi-domain diffs (GUI, Audio/FFI, Core, Tests), split the audit across parallel domain-scoped `reviewer` subagents (`Model: "flash"`) and run a final zero-trust re-audit on the same agents after all fixes are applied.
