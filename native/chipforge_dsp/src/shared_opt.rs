//! Shared optimization primitives used across tonal (`autotune`) and percussion (`drums`) DSP modules.

use crate::sid_model::{gt2_cutoff_byte_to_hz, FilterSpec};

#[inline]
pub fn layer_vol_to_gain(vol: u8) -> f32 {
    (vol.clamp(1, 15) as f32) / 15.0
}

#[inline]
pub fn active_filter_opt(f: &FilterSpec) -> Option<&FilterSpec> {
    if f.filt_enabled != 0 {
        Some(f)
    } else {
        None
    }
}

/// Converts target frequency in Hz to the nearest GoatTracker-2 cutoff byte (`0x04..=0xF4` on 8580,
/// `0x34..=0xF4` on 6581) via binary search over `gt2_cutoff_byte_to_hz`.
pub fn hz_to_gt2_cutoff_byte(hz: f32, is_6581: bool) -> u8 {
    let floor: u8 = if is_6581 { 0x34 } else { 0x04 };
    let target = hz.clamp(30.0, 16000.0) as f64;
    let mut lo = floor as i32;
    let mut hi = 0xF4i32;
    while lo < hi {
        let mid = (lo + hi) / 2;
        if gt2_cutoff_byte_to_hz(mid as f64, is_6581) < target {
            lo = mid + 1;
        } else {
            hi = mid;
        }
    }
    let c1 = lo.clamp(floor as i32, 0xF4);
    let c0 = (c1 - 1).clamp(floor as i32, 0xF4);
    let d1 = (gt2_cutoff_byte_to_hz(c1 as f64, is_6581) - target).abs();
    let d0 = (gt2_cutoff_byte_to_hz(c0 as f64, is_6581) - target).abs();
    if d0 < d1 {
        c0 as u8
    } else {
        c1 as u8
    }
}

/// Converts frequency in Hz to nearest GoatTracker-2 wavetable note byte (`0x80 | note_idx`,
/// where `note_idx = 57` at 440 Hz) and residual micro-detune offset in cents (`[-50.0, +50.0]`).
#[inline]
pub fn hz_to_gt2_note_and_cents(hz: f32) -> (u8, f32) {
    let f = hz.max(20.0) as f64;
    let exact_midi = 57.0 + 12.0 * (f / 440.0).log2();
    let clamped_note = (exact_midi.round() as i32).clamp(6, 95);
    let cents = ((exact_midi - (clamped_note as f64)) * 100.0).clamp(-50.0, 50.0) as f32;
    (0x80 | (clamped_note as u8), cents)
}

/// Sanitizes an enabled `FilterSpec`: clamps resonance `0..=15`, cutoff `0x04..=0xFF`,
/// enforces C⁰ ramp-endpoint continuity without modulo-256 wraps on `filt_env_step`,
/// `filt_env_delta`, and raw `ft_l`/`ft_r` ramps.
#[inline]
pub fn sanitize_filter_spec(f: &mut FilterSpec) {
    sanitize_filter_spec_for_chip(f, false);
}

/// Chip-aware `FilterSpec` sanitizer (`cut_floor = 0x34` for 6581, `0x04` for 8580).
#[inline]
pub fn sanitize_filter_spec_for_chip(f: &mut FilterSpec, is_6581: bool) {
    if f.filt_enabled == 0 {
        return;
    }
    let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
    let kt = f.filt_res & 0xF0;
    f.filt_res = kt | (f.filt_res & 0x0F).min(15);
    f.filt_cutoff = f.filt_cutoff.clamp(cut_floor, 0xFF);
    if f.ft_len > 0 {
        let len = (f.ft_len as usize).min(16);
        let mut cur_cut: Option<i32> = None;
        let loop_idx = if f.ft_loop >= 0 && (f.ft_loop as usize) < len {
            Some(f.ft_loop as usize)
        } else {
            None
        };
        let mut loop_starts_with_reset = false;
        let mut loop_any_reset = false;
        let mut loop_sweep_before_reset = false;
        let mut loop_net_delta: i32 = 0;
        for i in 0..len {
            let l = f.ft_l[i];
            let r = f.ft_r[i];
            let in_loop = loop_idx.is_some_and(|lp| i >= lp);
            if l == 0x00 {
                let c = r.clamp(cut_floor, 0xFF);
                f.ft_r[i] = c;
                cur_cut = Some(c as i32);
                if in_loop {
                    loop_any_reset = true;
                    if !loop_sweep_before_reset {
                        loop_starts_with_reset = true;
                    }
                }
            } else if (0x01..=0x7F).contains(&l) && r != 0x00 {
                if in_loop && !loop_starts_with_reset {
                    loop_sweep_before_reset = true;
                }
                if let Some(c) = cur_cut {
                    let step = r as i8;
                    let safe_ticks =
                        crate::sid_model::gt2_stepper::cap_filter_sweep_ticks(c, l, step, cut_floor);
                    if safe_ticks > 0 {
                        f.ft_l[i] = safe_ticks;
                        cur_cut = Some(c + safe_ticks as i32 * step as i32);
                        if in_loop {
                            loop_net_delta += safe_ticks as i32 * step as i32;
                        }
                    } else {
                        f.ft_l[i] = l;
                        f.ft_r[i] = 0x00;
                    }
                } else if in_loop {
                    loop_net_delta += l as i32 * (r as i8) as i32;
                }
            }
        }
        if loop_idx.is_some()
            && !(loop_starts_with_reset || (!loop_any_reset && loop_net_delta == 0))
        {
            f.ft_loop = -1;
        }
    } else if f.filt_env_ticks > 0 && f.filt_env_step != 0 {
        let start = f.filt_env_start.clamp(cut_floor, 0xFF);
        let safe_ticks = crate::sid_model::gt2_stepper::cap_filter_sweep_ticks(
            start as i32,
            f.filt_env_ticks.clamp(1, 32),
            f.filt_env_step,
            cut_floor,
        );
        f.filt_env_start = start;
        if safe_ticks == 0 {
            f.filt_env_ticks = 0;
            f.filt_env_step = 0;
            f.filt_cutoff = start;
        } else {
            f.filt_env_ticks = safe_ticks;
            f.filt_cutoff = (start as i32 + safe_ticks as i32 * f.filt_env_step as i32) as u8;
        }
    } else if f.filt_env_ticks > 0 && f.filt_env_delta != 0 {
        let safe_ticks = crate::sid_model::gt2_stepper::cap_filter_sweep_ticks(
            f.filt_cutoff as i32,
            f.filt_env_ticks.clamp(1, 32),
            f.filt_env_delta,
            cut_floor,
        );
        if safe_ticks == 0 {
            f.filt_env_ticks = 0;
            f.filt_env_delta = 0;
        } else {
            f.filt_env_ticks = safe_ticks;
        }
    } else {
        f.filt_env_ticks = 0;
        f.filt_env_step = 0;
    }
}

/// Linearly mixes a pre-summed `fixed_wav` (weighted by `fixed_vol_sum`) with an additional SID chip
/// `layer_wav` scaled by its 4-bit `$D418` chip volume (`1..=15` -> `layer_vol / 15.0`).
#[inline]
pub fn mix_fixed_and_layer_vol(
    fixed_wav: &[f32],
    fixed_vol_sum: f32,
    layer_wav: &[f32],
    layer_vol: u8,
) -> Vec<f32> {
    mix_fixed_and_layer_vol_with_peak(fixed_wav, fixed_vol_sum, layer_wav, layer_vol).0
}

/// Linearly mixes `fixed_wav` (weighted by `fixed_vol_sum`) with `layer_wav` scaled by its 4-bit
/// `$D418` chip volume, returning `(normalized_mix, pre_norm_peak)`.
#[inline]
pub fn mix_fixed_and_layer_vol_with_peak(
    fixed_wav: &[f32],
    fixed_vol_sum: f32,
    layer_wav: &[f32],
    layer_vol: u8,
) -> (Vec<f32>, f32) {
    let g_k = layer_vol_to_gain(layer_vol);
    let inv_gain = 1.0f32 / (fixed_vol_sum + g_k).max(1e-6);
    let n = fixed_wav.len().min(layer_wav.len());
    let mut mix = Vec::with_capacity(n);
    let mut peak = 0.0f32;
    for i in 0..n {
        let v = (fixed_wav[i] + g_k * layer_wav[i]) * inv_gain;
        let av = v.abs();
        if av > peak {
            peak = av;
        }
        mix.push(v);
    }
    if peak > 1.0 {
        let inv_p = 1.0 / peak;
        for v in &mut mix {
            *v *= inv_p;
        }
    }
    (mix, peak)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_hz_to_gt2_note_and_cents_precision() {
        let (n440, c440) = hz_to_gt2_note_and_cents(440.0);
        assert_eq!(n440, 0x80 | 57);
        assert!(c440.abs() < 0.05);

        // 452.89 Hz is ~+50c above A4 (or -50c below A#4)
        let target_hz = 440.0 * 2.0f32.powf(0.37 / 12.0); // +37 cents above A4
        let (n_mid, c_mid) = hz_to_gt2_note_and_cents(target_hz);
        assert_eq!(n_mid, 0x80 | 57);
        assert!((c_mid - 37.0).abs() < 0.1, "expected +37c, got {c_mid}");
    }

    #[test]
    fn test_hz_to_gt2_cutoff_byte_range_and_roundtrip() {
        let cut_1k = hz_to_gt2_cutoff_byte(1000.0, false);
        assert!((0x10..=0xF0).contains(&cut_1k));

        let c_2200 = hz_to_gt2_cutoff_byte(2200.0, false);
        let rt_hz = crate::sid_model::gt2_cutoff_byte_to_hz(c_2200 as f64, false);
        assert!(
            (rt_hz / 2200.0 - 1.0).abs() < 0.08,
            "hz_to_gt2_cutoff_byte roundtrip off: 2200 vs {rt_hz}"
        );
    }

    #[test]
    fn test_sanitize_filter_spec_ramp_continuity() {
        let mut f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x10,
            filt_res: 0x45, // keytracking = 4 (0x40), resonance = 5
            filt_voice_mask: 0x07,
            filt_env_start: 0xD0,
            filt_env_ticks: 10,
            filt_env_step: -8,
            ..Default::default()
        };
        sanitize_filter_spec(&mut f);
        assert_eq!(f.filt_res, 0x45);
        assert_eq!(f.filt_cutoff, (0xD0i32 + 10 * (-8)) as u8);
    }

    #[test]
    fn test_sanitize_filter_spec_prevents_mod256_wraps_and_6581_floor() {
        // Positive wrap on 8580: 189 + 10*10 = 289 -> capped to 6 ticks (249)
        let mut f_up = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0xFF,
            filt_res: 0x02,
            filt_voice_mask: 0x01,
            filt_env_start: 189,
            filt_env_ticks: 10,
            filt_env_step: 10,
            ..Default::default()
        };
        sanitize_filter_spec_for_chip(&mut f_up, false);
        assert_eq!(f_up.filt_env_ticks, 6);
        assert_eq!(f_up.filt_cutoff, 249);

        // Negative wrap on 6581 (floor=0x34=52): 72 + 10*(-10) = -28 -> capped to 2 ticks (52)
        let mut f_dn6581 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x34,
            filt_res: 0x02,
            filt_voice_mask: 0x01,
            filt_env_start: 72,
            filt_env_ticks: 10,
            filt_env_step: -10,
            ..Default::default()
        };
        sanitize_filter_spec_for_chip(&mut f_dn6581, true);
        assert_eq!(f_dn6581.filt_env_ticks, 2);
        assert_eq!(f_dn6581.filt_cutoff, 52);

        // filt_env_delta cap: 240 + 10*5 = 290 -> capped to 3 ticks
        let mut f_delta = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 240,
            filt_res: 0x02,
            filt_voice_mask: 0x01,
            filt_env_ticks: 10,
            filt_env_delta: 5,
            ..Default::default()
        };
        sanitize_filter_spec_for_chip(&mut f_delta, false);
        assert_eq!(f_delta.filt_env_ticks, 3);

        // Raw drifting loop without 0x00 reset clears ft_loop and converts zero-room sweep to hold
        let mut f_raw = FilterSpec {
            filt_enabled: 1,
            ft_len: 3,
            ft_loop: 2,
            ..Default::default()
        };
        f_raw.ft_l[..3].copy_from_slice(&[0x90, 0x00, 10]);
        f_raw.ft_r[..3].copy_from_slice(&[0x21, 0xFF, 8]);
        sanitize_filter_spec_for_chip(&mut f_raw, false);
        assert_eq!(f_raw.ft_l[2], 10);
        assert_eq!(f_raw.ft_r[2], 0x00); // zero-step hold, row preserved

        // Sweep inside loop BEFORE first 0x00 reset must disable loop (prevents iter-2 wrap)
        let mut f_sweep_before_reset = FilterSpec {
            filt_enabled: 1,
            ft_len: 4,
            ft_loop: 1,
            ..Default::default()
        };
        f_sweep_before_reset.ft_l[..4].copy_from_slice(&[0x90, 10, 0x00, 10]);
        f_sweep_before_reset.ft_r[..4].copy_from_slice(&[0x21, 20, 0xF0, 5]);
        sanitize_filter_spec_for_chip(&mut f_sweep_before_reset, false);
        assert_eq!(f_sweep_before_reset.ft_loop, -1);
    }
}
