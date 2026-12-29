use crate::diagnostics::psycho::{analyze_psycho, NUM_ERB_BANDS};

/// Time-resolved perceptual & physical quality profile comparing a candidate SID note render
/// against its SoundFont reference (`<= 0` is impossible; smaller = better on every axis).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeQualityProfile {
    /// Relative `t10 -> t90` rise-time error plus normalized envelope MAE over the pure attack span `0..min(gate_hops, max(2, t90_ref + 1))`.
    pub attack_slope_err: f32,
    /// Continuous loudness-weighted dB shortfall inside the active gated span over the reference.
    pub sustain_dropout_frac: f32,
    /// Mean normalized ERB spectral distance (12 dB = 1.0) in the attack window.
    pub erb_attack: f32,
    /// Mean normalized ERB spectral distance (12 dB = 1.0) in the early sustain window.
    pub erb_early_sustain: f32,
    /// Mean normalized ERB spectral distance (12 dB = 1.0) in the late sustain window.
    pub erb_late_sustain: f32,
    /// Mean normalized ERB spectral distance (12 dB = 1.0) in the release tail.
    pub erb_release: f32,
    /// Mean positive excess of pitch-period-smoothed roughness (asper) over the reference.
    pub roughness_excess: f32,
    /// Excess DC offset (`|mean|/rms`) plus sub-30 Hz moving-average drift over the reference.
    /// Does NOT penalize stationary narrow pulse-wave P90/P10 skewness.
    pub dc_drift_excess: f32,
}

fn compute_dc_and_sub30_drift(samples: &[f32], sample_rate: u32) -> f32 {
    if samples.is_empty() || sample_rate == 0 {
        return 0.0;
    }
    let n = samples.len();
    let mut sum = 0.0_f64;
    let mut sq_sum = 0.0_f64;
    for &x in samples {
        let xd = x as f64;
        sum += xd;
        sq_sum += xd * xd;
    }
    let mean = sum / (n as f64);
    let rms = (sq_sum / (n as f64)).sqrt();
    if rms < 1e-6 {
        return 0.0;
    }

    // Remove DC when computing sub-30 Hz drift so DC isn't double-counted.
    let dc_ratio = (mean.abs() / rms) as f32;
    let win = ((sample_rate as f64) / 30.0).round() as usize;
    let drift_ratio = if win >= 4 && n > win {
        let mut prefix = Vec::with_capacity(n + 1);
        prefix.push(0.0_f64);
        let mut acc = 0.0_f64;
        for &x in samples {
            let xd = x as f64 - mean;
            acc += xd;
            prefix.push(acc);
        }
        let inv_w = 1.0 / (win as f64);
        let count = n - win + 1;
        let mut ma_sq = 0.0_f64;
        for i in 0..count {
            let avg = (prefix[i + win] - prefix[i]) * inv_w;
            ma_sq += avg * avg;
        }
        ((ma_sq / (count as f64)).sqrt() / rms) as f32
    } else {
        0.0
    };

    dc_ratio + drift_ratio
}

fn find_threshold_crossing(env: &[f32], end: usize, thresh: f32) -> usize {
    let lim = end.min(env.len());
    for (i, &v) in env[..lim].iter().enumerate() {
        if v >= thresh {
            return i;
        }
    }
    lim.saturating_sub(1)
}

struct ErbWindowComparison<'a> {
    cand_erb: &'a [[f32; NUM_ERB_BANDS]],
    ref_erb: &'a [[f32; NUM_ERB_BANDS]],
    cand_shift: f32,
    ref_shift: f32,
    cand_env: &'a [f32],
    ref_env: &'a [f32],
}

fn mean_erb_window(cmp: &ErbWindowComparison<'_>, s0: usize, s1: usize) -> f32 {
    let ErbWindowComparison {
        cand_erb,
        ref_erb,
        cand_shift,
        ref_shift,
        cand_env,
        ref_env,
    } = *cmp;
    let lo = s0.min(cand_erb.len()).min(ref_erb.len());
    let hi = s1.min(cand_erb.len()).min(ref_erb.len());
    if hi <= lo {
        return 0.0;
    }
    let mut sum = 0.0_f64;
    let mut cnt = 0usize;
    for t in lo..hi {
        if cand_env[t] < 0.02 && ref_env[t] < 0.02 {
            continue;
        }
        let mut frame_sum = 0.0_f64;
        for b in 0..NUM_ERB_BANDS {
            let c_val = (cand_erb[t][b] - cand_shift).max(-60.0);
            let r_val = (ref_erb[t][b] - ref_shift).max(-60.0);
            frame_sum += ((c_val - r_val).abs() / 12.0) as f64;
        }
        sum += frame_sum / (NUM_ERB_BANDS as f64);
        cnt += 1;
    }
    if cnt > 0 {
        (sum / (cnt as f64)) as f32
    } else {
        0.0
    }
}

fn mean_active_erb_level(erb: &[[f32; NUM_ERB_BANDS]], env: &[f32]) -> f32 {
    let n = erb.len().min(env.len());
    let mut sum = 0.0_f64;
    let mut cnt = 0usize;
    for t in 0..n {
        if env[t] < 0.05 {
            continue;
        }
        for &val in &erb[t] {
            sum += val as f64;
        }
        cnt += NUM_ERB_BANDS;
    }
    if cnt > 0 {
        (sum / (cnt as f64)) as f32
    } else {
        0.0
    }
}

/// Evaluates the time-resolved multi-criteria quality profile comparing `cand_wav` against `ref_wav`.
pub fn eval_quality_profile(
    cand_wav: &[f32],
    ref_wav: &[f32],
    sample_rate: u32,
    gate_sec: f32,
) -> Option<NativeQualityProfile> {
    let sr = sample_rate.max(8_000);
    let n = cand_wav.len().min(ref_wav.len());
    if n < 64 {
        return None;
    }

    let c_slice = &cand_wav[..n];
    let r_slice = &ref_wav[..n];
    if c_slice.iter().any(|x| !x.is_finite()) || r_slice.iter().any(|x| !x.is_finite()) {
        return None;
    }

    let c_psy = analyze_psycho(c_slice, sr);
    let r_psy = analyze_psycho(r_slice, sr);
    let hops = c_psy.num_frames.min(r_psy.num_frames);
    if hops == 0 {
        return None;
    }
    let hop_sec = (c_psy.hop_frames as f32) / (sr as f32);
    let eff_gate_sec = if gate_sec.is_finite() && gate_sec > 0.02 {
        gate_sec
    } else {
        (n as f32) / (sr as f32)
    };
    let gate_hops = ((eff_gate_sec / hop_sec).round() as usize).clamp(1, hops);

    let c_peak = c_psy.frame_rms[..hops]
        .iter()
        .copied()
        .fold(0.0_f32, f32::max);
    let r_peak = r_psy.frame_rms[..hops]
        .iter()
        .copied()
        .fold(0.0_f32, f32::max);
    if r_peak < 1e-6 {
        return None;
    }

    let inv_c_peak = if c_peak > 1e-6 { 1.0 / c_peak } else { 0.0 };
    let inv_r_peak = 1.0 / r_peak;
    let c_env: Vec<f32> = c_psy.frame_rms[..hops].iter().map(|&v| v * inv_c_peak).collect();
    let r_env: Vec<f32> = r_psy.frame_rms[..hops].iter().map(|&v| v * inv_r_peak).collect();

    // 1. Relative t10 -> t90 attack rise-time & pure-attack envelope MAE over 0..max(2, r_t90 + 1).
    // Keep the ERB attack window (>= 80 ms) separate below so fast plucks don't pollute attack_slope_err
    // with post-attack decay while leaving erb_attack / erb_early_sustain unchanged.
    let r_t10 = find_threshold_crossing(&r_env, gate_hops, 0.10);
    let r_t90 = find_threshold_crossing(&r_env, gate_hops, 0.90).max(r_t10);
    let c_t10 = find_threshold_crossing(&c_env, gate_hops, 0.10);
    let c_t90 = find_threshold_crossing(&c_env, gate_hops, 0.90).max(c_t10);

    let r_rise_sec = ((r_t90 - r_t10) as f32 * hop_sec).max(0.0);
    let c_rise_sec = ((c_t90 - c_t10) as f32 * hop_sec).max(0.0);
    let rise_err = (c_rise_sec - r_rise_sec).abs() / r_rise_sec.max(0.020);

    let pure_att_end_hops = gate_hops.min((r_t90 + 1).max(2));
    let att_mae: f32 = (0..pure_att_end_hops)
        .map(|t| (c_env[t] - r_env[t]).abs())
        .sum::<f32>()
        / (pure_att_end_hops as f32);
    let attack_slope_err = 0.5 * rise_err + att_mae;

    let att_end_sec = eff_gate_sec.min(((r_t90 as f32) * hop_sec).max(0.080));
    let att_end_hops = ((att_end_sec / hop_sec).round() as usize).clamp(1, gate_hops);

    // 2. Continuous loudness-weighted sustain dropout shortfall inside gated span (after reference t10 onset).
    // Replaces any hard RMS cliff so steep audible collapses (e.g. -20 dB or -33 -> -50 dB) register smoothly.
    let drop_start = r_t10.min(gate_hops.saturating_sub(1));
    let sustain_dropout_frac = if gate_hops > drop_start {
        let mut w_sum = 0.0_f64;
        let mut deficit_sum = 0.0_f64;
        for t in drop_start..gate_hops {
            let r_val = r_env[t].max(0.0);
            let w = r_val.sqrt() as f64;
            if w <= 1e-6 {
                continue;
            }
            let r_safe = r_val.max(1e-4);
            let c_safe = c_env[t].max(1e-4);
            let db_deficit = (20.0 * (r_safe / c_safe).log10()).max(0.0);
            // Ignore natural +/-6 dB envelope variance; ramp linearly to 1.0 by -30 dB shortfall.
            let frame_drop = ((db_deficit - 6.0) / 24.0).clamp(0.0, 1.0) as f64;
            w_sum += w;
            deficit_sum += w * frame_drop;
        }
        if w_sum > 1e-6 {
            (deficit_sum / w_sum) as f32
        } else {
            0.0
        }
    } else {
        0.0
    };

    // 3. Time-windowed normalized ERB distance across Attack / EarlySustain / LateSustain / Release.
    let c_shift = mean_active_erb_level(&c_psy.erb_db[..hops], &c_env);
    let r_shift = mean_active_erb_level(&r_psy.erb_db[..hops], &r_env);
    let sus_mid = att_end_hops + gate_hops.saturating_sub(att_end_hops) / 2;

    let erb_cmp = ErbWindowComparison {
        cand_erb: &c_psy.erb_db,
        ref_erb: &r_psy.erb_db,
        cand_shift: c_shift,
        ref_shift: r_shift,
        cand_env: &c_env,
        ref_env: &r_env,
    };
    let erb_attack = mean_erb_window(&erb_cmp, 0, att_end_hops);
    let erb_early_sustain = mean_erb_window(&erb_cmp, att_end_hops, sus_mid);
    let erb_late_sustain = mean_erb_window(&erb_cmp, sus_mid, gate_hops);
    let erb_release = mean_erb_window(&erb_cmp, gate_hops, hops);

    // 4. Pitch-period-smoothed roughness excess over active frames.
    let mut r_ex_sum = 0.0_f64;
    let mut r_ex_cnt = 0usize;
    for t in 0..hops {
        if c_env[t] < 0.05 && r_env[t] < 0.05 {
            continue;
        }
        let ex = (c_psy.roughness_asper[t] - r_psy.roughness_asper[t]).max(0.0);
        r_ex_sum += ex as f64;
        r_ex_cnt += 1;
    }
    let roughness_excess = if r_ex_cnt > 0 {
        (r_ex_sum / (r_ex_cnt as f64)) as f32
    } else {
        0.0
    };

    // 5. DC offset + sub-30 Hz drift excess (NO P90-P10 pulse skewness penalty!).
    let c_dc_drift = compute_dc_and_sub30_drift(c_slice, sr);
    let r_dc_drift = compute_dc_and_sub30_drift(r_slice, sr);
    let dc_drift_excess = (c_dc_drift - r_dc_drift).max(0.0);

    if !attack_slope_err.is_finite()
        || !sustain_dropout_frac.is_finite()
        || !erb_attack.is_finite()
        || !erb_early_sustain.is_finite()
        || !erb_late_sustain.is_finite()
        || !erb_release.is_finite()
        || !roughness_excess.is_finite()
        || !dc_drift_excess.is_finite()
    {
        return None;
    }

    Some(NativeQualityProfile {
        attack_slope_err,
        sustain_dropout_frac,
        erb_attack,
        erb_early_sustain,
        erb_late_sustain,
        erb_release,
        roughness_excess,
        dc_drift_excess,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::TAU;

    fn gen_sine_env(sr: u32, total_sec: f32, freq_hz: f32, attack_sec: f32, decay_sec: f32) -> Vec<f32> {
        let n = (sr as f32 * total_sec) as usize;
        (0..n)
            .map(|i| {
                let t = i as f32 / sr as f32;
                let env = if attack_sec > 1e-4 && t < attack_sec {
                    t / attack_sec
                } else if decay_sec > 0.0 {
                    (-((t - attack_sec).max(0.0)) / decay_sec).exp()
                } else {
                    1.0
                };
                0.5 * env * (TAU * freq_hz * t).sin()
            })
            .collect()
    }

    #[test]
    fn quality_profile_flags_slow_attack_and_early_dropout_without_penalizing_narrow_pulse() {
        let sr = 24_000_u32;

        // 1. Slow attack ref (0.5s) vs fast attack cand (0.05s) -> large attack_slope_err.
        let ref_slow = gen_sine_env(sr, 1.0, 220.0, 0.50, 0.0);
        let cand_fast = gen_sine_env(sr, 1.0, 220.0, 0.05, 0.0);
        let p_att = eval_quality_profile(&cand_fast, &ref_slow, sr, 0.85).expect("valid attack profile");
        assert!(
            p_att.attack_slope_err > 0.45,
            "Fast attack vs 0.5s slow attack must flag attack_slope_err > 0.45, got {}",
            p_att.attack_slope_err
        );

        // 2. Sustained ref vs early-dying cand -> large sustain_dropout_frac.
        let ref_sus = gen_sine_env(sr, 1.0, 440.0, 0.01, 0.0);
        let cand_drop = gen_sine_env(sr, 1.0, 440.0, 0.01, 0.06);
        let p_drop = eval_quality_profile(&cand_drop, &ref_sus, sr, 0.85).expect("valid drop profile");
        assert!(
            p_drop.sustain_dropout_frac > 0.35,
            "Early-dying note must flag sustain_dropout_frac > 0.35, got {}",
            p_drop.sustain_dropout_frac
        );

        // 2b. Steep audible decay that stays above the old hard 0.02 cliff (-24 dB relative sag) MUST register.
        let cand_mid_sag = gen_sine_env(sr, 1.0, 440.0, 0.01, 0.22);
        let p_sag = eval_quality_profile(&cand_mid_sag, &ref_sus, sr, 0.85).expect("valid sag profile");
        assert!(
            p_sag.sustain_dropout_frac > 0.15,
            "Steep mid-level sustain sag (> -20 dB without hitting 0.02 cliff) must flag sustain_dropout_frac > 0.15, got {}",
            p_sag.sustain_dropout_frac
        );

        // 2c. Mild natural level difference (-3 dB) MUST NOT trigger sustain_dropout_frac.
        let cand_mild: Vec<f32> = ref_sus.iter().map(|&v| v * 0.707).collect();
        let p_mild = eval_quality_profile(&cand_mild, &ref_sus, sr, 0.85).expect("valid mild profile");
        assert!(
            p_mild.sustain_dropout_frac < 0.01,
            "Mild -3 dB sustain difference must not flag sustain_dropout_frac, got {}",
            p_mild.sustain_dropout_frac
        );

        // 3. AC-coupled 12.5% narrow pulse wave (extreme P90/P10 skewness!) MUST NOT be penalized on dc_drift_excess.
        let n = sr as usize;
        let pulse_125: Vec<f32> = (0..n)
            .map(|i| {
                let phase = ((i as f32 * 110.0) / sr as f32).fract();
                if phase < 0.125 { 0.875 } else { -0.125 }
            })
            .collect();
        let sym_sine = gen_sine_env(sr, 1.0, 110.0, 0.0, 0.0);
        let p_pulse = eval_quality_profile(&pulse_125, &sym_sine, sr, 0.85).expect("valid pulse profile");
        assert!(
            p_pulse.dc_drift_excess < 0.05,
            "12.5% narrow AC-coupled pulse wave must NOT trigger dc_drift_excess, got {}",
            p_pulse.dc_drift_excess
        );

        // 4. Genuine DC bias + slow drift MUST trigger dc_drift_excess.
        let dc_biased: Vec<f32> = sym_sine
            .iter()
            .enumerate()
            .map(|(i, &s)| s + 0.25 + 0.15 * (TAU * 2.0 * (i as f32 / sr as f32)).sin())
            .collect();
        let p_dc = eval_quality_profile(&dc_biased, &sym_sine, sr, 0.85).expect("valid dc profile");
        assert!(
            p_dc.dc_drift_excess > 0.35,
            "DC offset + 2 Hz drift must flag dc_drift_excess > 0.35, got {}",
            p_dc.dc_drift_excess
        );
    }

    #[test]
    fn quality_profile_separates_fast_pluck_attack_from_early_decay_mae() {
        let sr = 24_000_u32;

        // Optimal fast attack (2 ms) pluck with fast decay (25 ms) vs matched 2 ms attack with slow decay (300 ms).
        // Under the old 80 ms MAE floor, post-attack decay alone pushed attack_slope_err > 0.45.
        let ref_pluck = gen_sine_env(sr, 0.5, 440.0, 0.002, 0.025);
        let cand_same_att_slow_decay = gen_sine_env(sr, 0.5, 440.0, 0.002, 0.300);
        let p_decay_only = eval_quality_profile(&cand_same_att_slow_decay, &ref_pluck, sr, 0.40)
            .expect("valid fast pluck decay mismatch profile");
        assert!(
            p_decay_only.attack_slope_err < 0.30,
            "Fast pluck with identical 2 ms attack and slow decay must not blow up attack_slope_err, got {}",
            p_decay_only.attack_slope_err
        );

        // Genuine attack mismatch (2 ms fast ref vs 80 ms slow cand) MUST still exceed 0.45.
        let cand_slow = gen_sine_env(sr, 0.5, 440.0, 0.080, 0.300);
        let p_slow = eval_quality_profile(&cand_slow, &ref_pluck, sr, 0.40)
            .expect("valid fast-vs-slow profile");
        assert!(
            p_slow.attack_slope_err > 0.45,
            "2 ms pluck vs 80 ms slow attack must still flag attack_slope_err > 0.45, got {}",
            p_slow.attack_slope_err
        );

        // Reverse genuine attack mismatch (250 ms slow ref vs 2 ms fast cand) MUST still exceed 0.45.
        let ref_slow = gen_sine_env(sr, 0.6, 440.0, 0.250, 0.0);
        let cand_fast = gen_sine_env(sr, 0.6, 440.0, 0.002, 0.0);
        let p_fast = eval_quality_profile(&cand_fast, &ref_slow, sr, 0.50)
            .expect("valid slow-vs-fast profile");
        assert!(
            p_fast.attack_slope_err > 0.45,
            "250 ms slow attack vs 2 ms fast attack must still flag attack_slope_err > 0.45, got {}",
            p_fast.attack_slope_err
        );
    }

    #[test]
    fn quality_profile_handles_single_hop_without_panic() {
        let sr = 24_000_u32;
        // 300 samples at 24 kHz is ~12.5 ms (1 hop -> gate_hops == 1), which previously panicked on clamp(2, 1).
        let ref_short = gen_sine_env(sr, 0.0125, 440.0, 0.002, 0.0);
        let cand_short = gen_sine_env(sr, 0.0125, 440.0, 0.002, 0.0);
        let p = eval_quality_profile(&cand_short, &ref_short, sr, 0.01)
            .expect("single-hop buffer must return Some without panicking");
        assert!(p.attack_slope_err.is_finite());
        assert!(
            p.attack_slope_err < 1e-4,
            "identical single-hop signals must have ~0 attack_slope_err, got {}",
            p.attack_slope_err
        );
    }
}
