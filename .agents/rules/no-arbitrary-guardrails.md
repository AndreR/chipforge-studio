---
trigger: always_on
---

# Design Principle: No Arbitrary Guardrails or Loss Cutoffs

- **Prefer signal-, tempo-, and physics-proportional logic over fixed constants:**
  Derive thresholds from beat-grid subdivisions (`step_sec`), spectral energy ratios, or physical note duration rather than hardcoded millisecond gates.
- **Optimize by eliminating provably dead/redundant work, never by skipping quality tiers via arbitrary cutoffs:**
  Skip only operations with zero physical effect (e.g., `Decay` sweeps when `Sustain == 15`, `vib` sweeps when `vibdelay >= max_note_frames`, inactive filters, canonical cache keys, coarse search without AA), rather than dropping `2V/3V` or quality passes below a magic loss number.
- **Sharpen perceptual loss detection instead of banning valid synth parameters:**
  When unwanted artifacts (e.g., stray overtones, flat-noise ratchets, or digital buzz) slip through, fix the blind spot in `loss.rs` / `drums.rs` (e.g., narrowband FFT excess, 2D-ERB correlation, or symmetric AM-chatter deficit) rather than hard-banning parameter combinations.
