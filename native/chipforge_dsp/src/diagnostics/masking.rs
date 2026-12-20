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
