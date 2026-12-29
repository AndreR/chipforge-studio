use crate::diagnostics::psycho::NUM_ERB_BANDS;

/// Computes the simultaneous masking excitation threshold produced by `masker_pow` across the
/// 32-band Glasberg-Moore ERB grid (`-27 dB/Bark` lower slope, level-dependent `-18..-6 dB/Bark` upper slope).
pub fn compute_masking_threshold(
    masker_pow: &[f32; NUM_ERB_BANDS],
    band_bark: &[f32; NUM_ERB_BANDS],
) -> [f32; NUM_ERB_BANDS] {
    let mut thresh = [0.0_f32; NUM_ERB_BANDS];
    for m in 0..NUM_ERB_BANDS {
        let p_m = masker_pow[m];
        if p_m <= 1e-12 {
            continue;
        }
        let level_db = 10.0 * p_m.log10() + 90.0; // approx dB SPL
        let upper_slope = (-24.0 + 0.22 * level_db.clamp(20.0, 90.0)).clamp(-18.0, -6.0);
        // Simultaneous masking offset (~ -3 dB for narrowband-on-tonal masking edge)
        let mask_base = p_m * 0.501_187_2; // 10^(-3 / 10)
        for k in 0..NUM_ERB_BANDS {
            let dz = band_bark[k] - band_bark[m];
            let atten_db = if dz == 0.0 {
                0.0
            } else if dz < 0.0 {
                27.0 * dz // lower slope: -27 dB/Bark
            } else {
                upper_slope * dz // upper slope: -18..-6 dB/Bark
            };
            if atten_db > -60.0 {
                thresh[k] += mask_base * 10.0_f32.powf(atten_db / 10.0);
            }
        }
    }
    thresh
}

/// Computes Signal-to-Mask Ratio (`SMR` in dB) for a target ERB power spectrum against a masker
/// ERB power spectrum, returning `(smr_db, masked_lo_hz, masked_hi_hz)`.
/// When the masker is silent in the target's active bands, returns `(+30.0, 0.0, 0.0)`.
pub fn compute_smr_db(
    target_pow: &[f32; NUM_ERB_BANDS],
    masker_pow: &[f32; NUM_ERB_BANDS],
    band_bark: &[f32; NUM_ERB_BANDS],
    band_centers_hz: &[f32; NUM_ERB_BANDS],
) -> (f32, f32, f32) {
    let peak_t = target_pow.iter().copied().fold(0.0_f32, f32::max);
    if peak_t <= 1e-9 {
        return (0.0, 0.0, 0.0);
    }

    let thresh = compute_masking_threshold(masker_pow, band_bark);
    let min_active = peak_t * 0.05;

    let mut w_sum = 0.0_f64;
    let mut smr_sum = 0.0_f64;
    let mut masked_lo = f32::MAX;
    let mut masked_hi = 0.0_f32;

    for b in 0..NUM_ERB_BANDS {
        let tp = target_pow[b];
        if tp < min_active || tp <= 1e-9 {
            continue;
        }
        let mk = thresh[b];
        let band_smr_db = if mk <= 1e-11 {
            30.0_f64
        } else {
            (10.0 * ((tp as f64) / (mk as f64)).log10()).clamp(-30.0, 30.0)
        };
        let w = tp as f64;
        w_sum += w;
        smr_sum += w * band_smr_db;

        if band_smr_db < 3.0 {
            masked_lo = masked_lo.min(band_centers_hz[b]);
            masked_hi = masked_hi.max(band_centers_hz[b]);
        }
    }

    if w_sum <= 1e-12 {
        return (0.0, 0.0, 0.0);
    }
    let smr = (smr_sum / w_sum) as f32;
    if masked_lo > masked_hi {
        (smr, 0.0, 0.0)
    } else {
        (smr, masked_lo * 0.85, masked_hi * 1.15)
    }
}

/// Computes the weighted masking energy exerted by one candidate masker voice onto a target band vector.
pub fn masker_overlap_energy(
    target_pow: &[f32; NUM_ERB_BANDS],
    candidate_masker_pow: &[f32; NUM_ERB_BANDS],
    band_bark: &[f32; NUM_ERB_BANDS],
) -> f32 {
    let peak_t = target_pow.iter().copied().fold(0.0_f32, f32::max);
    if peak_t <= 1e-9 {
        return 0.0;
    }
    let thresh = compute_masking_threshold(candidate_masker_pow, band_bark);
    let mut sum = 0.0_f32;
    for b in 0..NUM_ERB_BANDS {
        if target_pow[b] >= peak_t * 0.05 {
            sum += thresh[b];
        }
    }
    sum
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::diagnostics::psycho::build_erb_bands;

    #[test]
    fn masking_threshold_silent_masker_is_zero_and_slopes_match_bark_model() {
        let (_centers, _barks, _dz, _) = build_erb_bands();
        // Uniform 1 Bark spacing makes exact slope verification straightforward.
        let mut band_bark = [0.0_f32; NUM_ERB_BANDS];
        for (i, b) in band_bark.iter_mut().enumerate() {
            *b = i as f32;
        }
        let silent = [0.0_f32; NUM_ERB_BANDS];
        assert_eq!(compute_masking_threshold(&silent, &band_bark), [0.0_f32; NUM_ERB_BANDS]);

        // Moderate masker at band 12: level_db = 10*log10(1e-3) + 90 = 60 dB -> upper_slope = -24 + 0.22*60 = -10.8 dB/Bark
        let mut masker = [0.0_f32; NUM_ERB_BANDS];
        masker[12] = 1e-3;
        let thresh = compute_masking_threshold(&masker, &band_bark);

        let base = masker[12] * 0.501_187_2;
        assert!((thresh[12] - base).abs() < 1e-7);

        let lower_ratio_db = 10.0 * (thresh[11] / thresh[12]).log10();
        let upper_ratio_db = 10.0 * (thresh[13] / thresh[12]).log10();
        assert!((lower_ratio_db - (-27.0)).abs() < 0.05, "expected -27 dB/Bark lower slope, got {lower_ratio_db}");
        assert!((upper_ratio_db - (-10.8)).abs() < 0.05, "expected -10.8 dB/Bark upper slope, got {upper_ratio_db}");

        // Higher masker level (0.1 -> 80 dB SPL -> upper_slope = -6.4 dB/Bark, clamped to [-18, -6]) spreads further upward.
        let mut loud_masker = [0.0_f32; NUM_ERB_BANDS];
        loud_masker[12] = 0.1;
        let loud_thresh = compute_masking_threshold(&loud_masker, &band_bark);
        let loud_upper_db = 10.0 * (loud_thresh[13] / loud_thresh[12]).log10();
        assert!(loud_upper_db > upper_ratio_db, "loud masker upper slope must be shallower than moderate masker");
        assert!((loud_upper_db - (-6.4)).abs() < 0.05, "expected -6.4 dB/Bark, got {loud_upper_db}");
    }

    #[test]
    fn compute_smr_db_handles_silent_masker_silent_target_and_active_masking() {
        let (centers, barks, _dz, _) = build_erb_bands();
        let zero = [0.0_f32; NUM_ERB_BANDS];
        assert_eq!(compute_smr_db(&zero, &zero, &barks, &centers), (0.0, 0.0, 0.0));

        let mut target = [0.0_f32; NUM_ERB_BANDS];
        target[15] = 0.05;
        assert_eq!(
            compute_smr_db(&target, &zero, &barks, &centers),
            (30.0, 0.0, 0.0),
            "silent masker must yield (+30.0, 0.0, 0.0)"
        );

        let mut masker = [0.0_f32; NUM_ERB_BANDS];
        masker[15] = 1.0; // 20x stronger than target in the same band -> heavily masked
        let (smr, lo_hz, hi_hz) = compute_smr_db(&target, &masker, &barks, &centers);
        assert!(smr < 0.0, "heavily masked target must have negative SMR, got {smr}");
        assert!(lo_hz > 0.0 && hi_hz > lo_hz);
        assert!(lo_hz <= centers[15] && centers[15] <= hi_hz);
    }

    #[test]
    fn masker_overlap_energy_scales_with_masker_and_respects_silent_target() {
        let (_centers, barks, _dz, _) = build_erb_bands();
        let zero = [0.0_f32; NUM_ERB_BANDS];
        let mut masker = [0.0_f32; NUM_ERB_BANDS];
        masker[10] = 0.2;
        assert_eq!(masker_overlap_energy(&zero, &masker, &barks), 0.0);

        let mut target = [0.0_f32; NUM_ERB_BANDS];
        target[10] = 0.1;
        assert_eq!(masker_overlap_energy(&target, &zero, &barks), 0.0);
        let overlap = masker_overlap_energy(&target, &masker, &barks);
        assert!(overlap > 0.05, "expected substantial overlap energy in active band, got {overlap}");
    }
}
