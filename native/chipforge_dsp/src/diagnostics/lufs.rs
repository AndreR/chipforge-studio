use std::f64::consts::PI;

#[derive(Clone, Copy, Debug)]
struct BiquadF64 {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
    z1: f64,
    z2: f64,
}

impl BiquadF64 {
    #[inline]
    fn process(&mut self, x: f64) -> f64 {
        let y = self.b0 * x + self.z1;
        self.z1 = self.b1 * x - self.a1 * y + self.z2;
        self.z2 = self.b2 * x - self.a2 * y;
        y
    }

    fn bs1770_pre_filter(fs: f64) -> Self {
        let f0 = 1681.974450955533;
        let db_gain = 3.999843853973347;
        let q = 0.7071752369554196;
        let k = (PI * f0 / fs).tan();
        let vh = 10.0_f64.powf(db_gain / 20.0);
        let vb = vh.powf(0.4996667741545416);
        let a0 = 1.0 + k / q + k * k;
        Self {
            b0: (vh + vb * k / q + k * k) / a0,
            b1: 2.0 * (k * k - vh) / a0,
            b2: (vh - vb * k / q + k * k) / a0,
            a1: 2.0 * (k * k - 1.0) / a0,
            a2: (1.0 - k / q + k * k) / a0,
            z1: 0.0,
            z2: 0.0,
        }
    }

    fn bs1770_rlb_filter(fs: f64) -> Self {
        let f0 = 38.13547087602444;
        let q = 0.5003270373238773;
        let k = (PI * f0 / fs).tan();
        let a0 = 1.0 + k / q + k * k;
        // BS.1770-4 Annex 1 normalizes RLB numerator to (1, -2, 1) for unity passband gain.
        Self {
            b0: 1.0,
            b1: -2.0,
            b2: 1.0,
            a1: 2.0 * (k * k - 1.0) / a0,
            a2: (1.0 - k / q + k * k) / a0,
            z1: 0.0,
            z2: 0.0,
        }
    }

    fn butterworth_lowpass_2nd(fc_hz: f64, fs: f64) -> Self {
        let fc = fc_hz.clamp(1.0, fs * 0.45);
        let q = std::f64::consts::FRAC_1_SQRT_2;
        let w0 = 2.0 * PI * fc / fs;
        let cos_w0 = w0.cos();
        let sin_w0 = w0.sin();
        let alpha = sin_w0 / (2.0 * q);
        let a0 = 1.0 + alpha;
        let b0 = ((1.0 - cos_w0) * 0.5) / a0;
        let b1 = (1.0 - cos_w0) / a0;
        let b2 = b0;
        let a1 = (-2.0 * cos_w0) / a0;
        let a2 = (1.0 - alpha) / a0;
        Self {
            b0,
            b1,
            b2,
            a1,
            a2,
            z1: 0.0,
            z2: 0.0,
        }
    }
}

/// Modified Bessel function I0(x) for Kaiser window design.
fn bessel_i0(x: f64) -> f64 {
    let half_x = x * 0.5;
    let mut sum = 1.0;
    let mut term = 1.0;
    for k in 1..25 {
        term *= (half_x / (k as f64)) * (half_x / (k as f64));
        sum += term;
        if term < 1e-14 * sum {
            break;
        }
    }
    sum
}

const TP_TAPS_PER_PHASE: usize = 12;
const TP_PHASES: usize = 4;

/// Designs a normalized 4-phase (48-tap total) Kaiser-windowed sinc FIR bank for 4x True-Peak estimation.
fn build_true_peak_polyphase() -> [[f64; TP_TAPS_PER_PHASE]; TP_PHASES] {
    let total_taps = TP_TAPS_PER_PHASE * TP_PHASES;
    let center = (total_taps - 1) as f64 * 0.5;
    let beta = 6.0;
    let denom = bessel_i0(beta);
    let cutoff = 0.235; // slightly below 0.25 (fs/2 of input rate)

    let mut h = [0.0_f64; TP_TAPS_PER_PHASE * TP_PHASES];
    for (n, dst) in h.iter_mut().enumerate() {
        let m = n as f64 - center;
        let sinc = if m.abs() < 1e-12 {
            2.0 * cutoff
        } else {
            (2.0 * PI * cutoff * m).sin() / (PI * m)
        };
        let norm_pos = (n as f64 - center) / center;
        let arg = (1.0 - norm_pos * norm_pos).max(0.0).sqrt();
        let win = bessel_i0(beta * arg) / denom;
        *dst = sinc * win;
    }

    let mut phases = [[0.0_f64; TP_TAPS_PER_PHASE]; TP_PHASES];
    for p in 0..TP_PHASES {
        let mut p_sum = 0.0;
        for t in 0..TP_TAPS_PER_PHASE {
            let val = h[t * TP_PHASES + p];
            phases[p][t] = val;
            p_sum += val;
        }
        if p_sum.abs() > 1e-12 {
            let inv = 1.0 / p_sum;
            for t in 0..TP_TAPS_PER_PHASE {
                phases[p][t] *= inv;
            }
        }
    }
    phases
}

fn true_peak_linear_channel(samples: &[f32], phases: &[[f64; TP_TAPS_PER_PHASE]; TP_PHASES]) -> f64 {
    if samples.is_empty() {
        return 0.0;
    }
    let mut peak = 0.0_f64;
    let mut ring = [0.0_f64; TP_TAPS_PER_PHASE];
    let mut w = 0usize;

    for &s in samples {
        let x = s as f64;
        if x.abs() > peak {
            peak = x.abs();
        }
        ring[w] = x;
        for phase in phases {
            let mut acc = 0.0_f64;
            let mut r = w;
            for &coeff in phase {
                acc += coeff * ring[r];
                if r == 0 {
                    r = TP_TAPS_PER_PHASE - 1;
                } else {
                    r -= 1;
                }
            }
            let a = acc.abs();
            if a > peak {
                peak = a;
            }
        }
        w += 1;
        if w == TP_TAPS_PER_PHASE {
            w = 0;
        }
    }
    peak
}

/// Computes the 4x oversampled True-Peak level in dBTP across stereo `(left, right)`.
pub fn compute_true_peak_dbtp_stereo(left: &[f32], right: &[f32]) -> f32 {
    let phases = build_true_peak_polyphase();
    let pl = true_peak_linear_channel(left, &phases);
    let pr = true_peak_linear_channel(right, &phases);
    let p = pl.max(pr);
    if p <= 1e-12 {
        -120.0
    } else {
        (20.0 * p.log10()) as f32
    }
}

/// Computes exact ITU-R BS.1770-4 gated integrated loudness (LUFS / LKFS) for stereo audio.
/// Uses 400 ms gating blocks, 100 ms step (75% overlap), -70 LKFS absolute gate, and -10 dB relative gate.
pub fn compute_integrated_lufs_stereo(left: &[f32], right: &[f32], sample_rate: u32) -> f32 {
    let n = left.len().min(right.len());
    let sr = sample_rate.max(8000) as f64;
    if n == 0 {
        return -120.0;
    }

    let mut pre_l = BiquadF64::bs1770_pre_filter(sr);
    let mut rlb_l = BiquadF64::bs1770_rlb_filter(sr);
    let mut pre_r = BiquadF64::bs1770_pre_filter(sr);
    let mut rlb_r = BiquadF64::bs1770_rlb_filter(sr);

    // Prefix sum of weighted squared energy (G_L = 1.0, G_R = 1.0).
    let mut block_ms: Vec<f64> = Vec::new();
    let block_len = ((0.400 * sr).round() as usize).max(1);
    let hop_len = ((0.100 * sr).round() as usize).max(1);

    if n < block_len {
        let mut sum = 0.0_f64;
        for i in 0..n {
            let yl = rlb_l.process(pre_l.process(left[i] as f64));
            let yr = rlb_r.process(pre_r.process(right[i] as f64));
            sum += yl * yl + yr * yr;
        }
        let z = sum / (n as f64);
        if z <= 1e-12 {
            return -120.0;
        }
        return (-0.691 + 10.0 * z.log10()) as f32;
    }

    let mut prefix = Vec::with_capacity(n + 1);
    prefix.push(0.0_f64);
    let mut acc = 0.0_f64;
    for i in 0..n {
        let yl = rlb_l.process(pre_l.process(left[i] as f64));
        let yr = rlb_r.process(pre_r.process(right[i] as f64));
        acc += yl * yl + yr * yr;
        prefix.push(acc);
    }

    let mut start = 0usize;
    while start + block_len <= n {
        let z = (prefix[start + block_len] - prefix[start]) / (block_len as f64);
        block_ms.push(z);
        start += hop_len;
    }

    // Absolute gate: -70.0 LKFS -> z >= 10^((-70 + 0.691) / 10)
    let abs_thresh = 10.0_f64.powf((-70.0 + 0.691) / 10.0);
    let mut abs_sum = 0.0_f64;
    let mut abs_cnt = 0usize;
    for &z in &block_ms {
        if z > abs_thresh {
            abs_sum += z;
            abs_cnt += 1;
        }
    }
    if abs_cnt == 0 {
        return -120.0;
    }

    // Relative gate: 10 dB below the mean loudness of blocks passing the absolute gate.
    let abs_mean = abs_sum / (abs_cnt as f64);
    let rel_thresh = abs_mean * 10.0_f64.powf(-10.0 / 10.0);
    let mut rel_sum = 0.0_f64;
    let mut rel_cnt = 0usize;
    for &z in &block_ms {
        if z > abs_thresh && z > rel_thresh {
            rel_sum += z;
            rel_cnt += 1;
        }
    }
    if rel_cnt == 0 {
        return -120.0;
    }

    let gated_mean = rel_sum / (rel_cnt as f64);
    if gated_mean <= 1e-12 {
        -120.0
    } else {
        (-0.691 + 10.0 * gated_mean.log10()) as f32
    }
}

/// Raw signal hygiene metrics captured before any loudness alignment.
#[derive(Clone, Copy, Debug, Default)]
pub struct SignalHygiene {
    pub raw_peak: f32,
    pub true_peak_dbtp: f32,
    pub clipped_samples: u32,
    pub dc_offset: f32,
    pub sub_rumble_db: f32,
    pub integrated_lufs: f32,
    pub first_active_frame: usize,
    pub last_active_frame: usize,
}

/// Finds the first and last frame whose short-term 50 ms RMS exceeds `-55 dBFS`.
pub fn compute_active_span(mono: &[f32], sample_rate: u32) -> (usize, usize) {
    let n = mono.len();
    if n == 0 {
        return (0, 0);
    }
    let sr = sample_rate.max(8000) as f64;
    let win = ((0.050 * sr).round() as usize).clamp(1, n);
    let hop = ((0.010 * sr).round() as usize).clamp(1, win);
    let thresh_sq = 10.0_f64.powf(-55.0 / 10.0);

    let mut prefix = Vec::with_capacity(n + 1);
    prefix.push(0.0_f64);
    let mut acc = 0.0_f64;
    for &s in mono {
        let x = s as f64;
        acc += x * x;
        prefix.push(acc);
    }

    let mut first: Option<usize> = None;
    let mut last: usize = 0;
    let mut pos = 0usize;
    while pos < n {
        let end = (pos + win).min(n);
        let len = (end - pos).max(1) as f64;
        let ms = (prefix[end] - prefix[pos]) / len;
        if ms >= thresh_sq {
            if first.is_none() {
                first = Some(pos);
            }
            last = end;
        }
        if end == n {
            break;
        }
        pos += hop;
    }

    match first {
        Some(f0) => (f0, last),
        None => (0, 0),
    }
}

/// Measures raw hygiene, loudness, true peak, sub-rumble (`< 25 Hz`), and active span prior to normalization.
pub fn compute_signal_hygiene(
    left: &[f32],
    right: &[f32],
    mono: &[f32],
    sample_rate: u32,
) -> SignalHygiene {
    let n = left.len().min(right.len()).min(mono.len());
    if n == 0 {
        return SignalHygiene {
            true_peak_dbtp: -120.0,
            sub_rumble_db: -120.0,
            integrated_lufs: -120.0,
            ..Default::default()
        };
    }

    let mut raw_peak = 0.0_f32;
    let mut clipped = 0u32;
    let mut dc_sum = 0.0_f64;
    let mut lp25 = BiquadF64::butterworth_lowpass_2nd(25.0, sample_rate.max(8000) as f64);
    let mut sub_sq = 0.0_f64;

    for i in 0..n {
        let al = left[i].abs();
        let ar = right[i].abs();
        let p = al.max(ar);
        if p > raw_peak {
            raw_peak = p;
        }
        if al >= 0.999 || ar >= 0.999 {
            clipped = clipped.saturating_add(1);
        }
        let m = mono[i] as f64;
        dc_sum += m;
        let sub = lp25.process(m);
        sub_sq += sub * sub;
    }

    let dc_offset = (dc_sum / (n as f64)) as f32;
    let sub_rms = (sub_sq / (n as f64)).sqrt();
    let sub_rumble_db = if sub_rms <= 1e-12 {
        -120.0
    } else {
        (20.0 * sub_rms.log10()) as f32
    };
    let true_peak_dbtp = compute_true_peak_dbtp_stereo(&left[..n], &right[..n]);
    let integrated_lufs = compute_integrated_lufs_stereo(&left[..n], &right[..n], sample_rate);
    let (first_active_frame, last_active_frame) = compute_active_span(&mono[..n], sample_rate);

    SignalHygiene {
        raw_peak,
        true_peak_dbtp,
        clipped_samples: clipped,
        dc_offset,
        sub_rumble_db,
        integrated_lufs,
        first_active_frame,
        last_active_frame,
    }
}

/// Scales a stereo master and all constituent stems/taps by the exact same linear gain factor
/// derived from `target_lufs - measured_lufs` so relative mix balances and superposition identities
/// remain 100% invariant. Returns the applied linear gain factor.
pub fn normalize_bundle_to_lufs(
    measured_lufs: f32,
    target_lufs: f32,
    buffers: &mut [&mut [f32]],
) -> f32 {
    if !measured_lufs.is_finite() || measured_lufs <= -100.0 || !target_lufs.is_finite() {
        return 1.0;
    }
    let gain_db = (target_lufs - measured_lufs).clamp(-48.0, 48.0);
    let gain = 10.0_f32.powf(gain_db / 20.0);
    if (gain - 1.0).abs() <= 1e-7 {
        return 1.0;
    }
    for buf in buffers.iter_mut() {
        for s in buf.iter_mut() {
            *s *= gain;
        }
    }
    gain
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::TAU;

    #[test]
    fn bs1770_lufs_and_true_peak_sine_accuracy() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;
        let amp = 0.5_f32; // -6.02 dBFS peak, -9.03 dBFS RMS per channel
        let mut l = Vec::with_capacity(len);
        let mut r = Vec::with_capacity(len);
        for i in 0..len {
            let s = amp * (TAU * 997.0 * (i as f32) / (sr as f32)).sin();
            l.push(s);
            r.push(s);
        }
        let lufs = compute_integrated_lufs_stereo(&l, &r, sr);
        // ITU-R BS.1770-4: dual-mono 997 Hz full-scale (amp 1.0) reads ~0.0 LKFS (pre-filter
        // +0.69 dB cancels -0.691 offset with G_L=G_R=1.0), so amp 0.5 (-6.02 dBFS) reads -6.02 LUFS.
        assert!(
            (lufs - (-6.02)).abs() < 0.05,
            "Expected ~-6.02 LUFS for dual-mono 997 Hz @ 0.5, got {lufs}"
        );
        let dbtp = compute_true_peak_dbtp_stereo(&l, &r);
        assert!(
            (dbtp - (-6.02)).abs() < 0.15,
            "Expected ~-6.02 dBTP for 997 Hz @ 0.5, got {dbtp}"
        );
    }

    #[test]
    fn normalize_bundle_preserves_exact_stem_ratios() {
        let sr = 48_000_u32;
        let len = sr as usize;
        let mut stem_a = vec![0.0_f32; len];
        let mut stem_b = vec![0.0_f32; len];
        let mut master_l = vec![0.0_f32; len];
        let mut master_r = vec![0.0_f32; len];
        for i in 0..len {
            let a = 0.20 * (TAU * 440.0 * (i as f32) / (sr as f32)).sin();
            let b = 0.05 * (TAU * 880.0 * (i as f32) / (sr as f32)).sin();
            stem_a[i] = a;
            stem_b[i] = b;
            master_l[i] = a + b;
            master_r[i] = a + b;
        }
        let raw_lufs = compute_integrated_lufs_stereo(&master_l, &master_r, sr);
        let gain = normalize_bundle_to_lufs(
            raw_lufs,
            -16.0,
            &mut [&mut master_l, &mut master_r, &mut stem_a, &mut stem_b],
        );
        assert!(gain > 0.0);
        let aligned_lufs = compute_integrated_lufs_stereo(&master_l, &master_r, sr);
        assert!(
            (aligned_lufs - (-16.0)).abs() < 0.05,
            "Expected -16.0 LUFS after normalization, got {aligned_lufs}"
        );
        let mut max_err = 0.0_f32;
        for i in 0..len {
            max_err = max_err.max((master_l[i] - (stem_a[i] + stem_b[i])).abs());
        }
        assert!(max_err < 1e-6, "Stem superposition broke after scaling: {max_err}");
    }
}
