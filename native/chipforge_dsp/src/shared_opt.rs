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
/// and enforces C⁰ ramp-endpoint continuity when `filt_env_ticks > 0`.
#[inline]
pub fn sanitize_filter_spec(f: &mut FilterSpec) {
    if f.filt_enabled == 0 {
        return;
    }
    let kt = f.filt_res & 0xF0;
    f.filt_res = kt | (f.filt_res & 0x0F).min(15);
    f.filt_cutoff = f.filt_cutoff.clamp(0x04, 0xFF);
    if f.filt_env_ticks > 0 && f.filt_env_step != 0 {
        let start = f.filt_env_start.clamp(0x04, 0xFF) as i32;
        let step = f.filt_env_step as i32;
        let max_ticks = if step > 0 {
            (0xFF - start) / step
        } else {
            (start - 0x04) / (-step)
        };
        let ticks = (f.filt_env_ticks as i32).clamp(1, 32).min(max_ticks);
        f.filt_env_start = start as u8;
        if ticks <= 0 {
            f.filt_env_ticks = 0;
            f.filt_env_step = 0;
            f.filt_cutoff = start as u8;
        } else {
            f.filt_env_ticks = ticks as u8;
            f.filt_cutoff = (start + ticks * step) as u8;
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
}
