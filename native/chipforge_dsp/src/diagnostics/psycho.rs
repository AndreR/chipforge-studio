use realfft::RealFftPlanner;
use std::f32::consts::TAU;

pub const NUM_ERB_BANDS: usize = 32;
pub const ERB_F_MIN_HZ: f64 = 45.0;
pub const ERB_F_MAX_HZ: f64 = 13_500.0;
pub const MAX_PEAKS_PER_FRAME: usize = 16;

/// Converts frequency in Hz to Glasberg-Moore ERB-rate (Cams / approximate Bark scale).
#[inline]
pub fn hz_to_erb_rate(f_hz: f64) -> f64 {
    21.4 * (1.0 + 0.00437 * f_hz.max(0.0)).log10()
}

/// Inverse of `hz_to_erb_rate`.
#[inline]
pub fn erb_rate_to_hz(erb: f64) -> f64 {
    (10.0_f64.powf(erb / 21.4) - 1.0) / 0.00437
}

/// Approximate Bark critical band rate (Traunmüller) for DIN 45692 sharpness weighting.
#[inline]
pub fn hz_to_bark(f_hz: f64) -> f64 {
    let f = f_hz.max(1.0);
    13.0 * (0.00076 * f).atan() + 3.5 * ((f / 7500.0).powi(2)).atan()
}

/// ISO-226 / Terhardt outer & middle ear transfer function in dB.
/// Captures the ear-canal resonance peak around 2.5–4.5 kHz and bass/ultrasonic roll-offs.
#[inline]
pub fn terhardt_ear_weight_db(f_hz: f64) -> f64 {
    let f = f_hz.clamp(20.0, 18_000.0) * 0.001; // kHz
    -3.64 * f.powf(-0.8) + 6.5 * (-0.6 * (f - 3.3).powi(2)).exp() - 1e-3 * f.powi(4)
}

#[inline]
pub fn terhardt_ear_gain_linear(f_hz: f64) -> f32 {
    10.0_f64.powf(terhardt_ear_weight_db(f_hz) / 20.0) as f32
}

/// Parabolic-interpolated YIN pitch estimate for one window centered around a frame.
#[derive(Clone, Copy, Debug, Default)]
pub struct PitchEstimate {
    pub f0_hz: f32,
    pub confidence: f32,
}

#[derive(Clone, Copy, Debug, Default)]
pub struct SpectralPeak {
    pub freq_hz: f32,
    pub amp_sone: f32,
    pub bin_idx: usize,
}

/// Full multi-resolution psychoacoustic analysis grid sampled at a 10 ms hop.
pub struct PsychoGrid {
    pub sample_rate: u32,
    pub hop_frames: usize,
    pub hop_ms: f64,
    pub num_frames: usize,
    pub band_centers_hz: [f32; NUM_ERB_BANDS],
    pub band_bark: [f32; NUM_ERB_BANDS],
    pub band_dz: [f32; NUM_ERB_BANDS],
    /// Specific loudness `N'[t, b]` in Sone/Bark.
    pub specific_loudness: Vec<[f32; NUM_ERB_BANDS]>,
    /// ERB band power in dB (ear-weighted) for prominence ratio calculation.
    pub erb_db: Vec<[f32; NUM_ERB_BANDS]>,
    /// Total instantaneous loudness `N(t)` in Sone.
    pub total_loudness: Vec<f32>,
    /// DIN 45692 / Aures sharpness `S(t)` in acum.
    pub sharpness_acum: Vec<f32>,
    /// Peak ERB prominence ratio (max across bands) and offending band center Hz.
    pub max_prominence_db: Vec<f32>,
    pub max_prominence_hz: Vec<f32>,
    /// Energy-weighted HF centroid band Hz (for HARSH_SHARPNESS localization).
    pub harsh_band_hz: Vec<f32>,
    /// Wiener spectral flatness `[0..1]` per 10 ms hop.
    pub spectral_flatness: Vec<f32>,
    /// Positive half-wave rectified spectral flux per hop (for onset detection).
    pub onset_flux: Vec<f32>,
    /// Frame RMS relative to signal full scale.
    pub frame_rms: Vec<f32>,
    /// Frame YIN pitch estimate (`45..4200 Hz`) from ~21–25 ms window (catches 50 Hz arpeggios!).
    pub pitch: Vec<PitchEstimate>,
    /// Roughness (asper-calibrated 15..150 Hz envelope modulation depth) per hop.
    pub roughness_asper: Vec<f32>,
    /// Top-16 tonal spectral peaks (every 20 ms hop: `frame_idx / 2`).
    pub peaks_20ms: Vec<Vec<SpectralPeak>>,
    /// Per-hop flag indicating a quantized 12..68 Hz semitone chip arpeggio.
    pub is_valid_arpeggio: Vec<bool>,
}

fn round_pow2_clamped(target: f64, min_n: usize, max_n: usize) -> usize {
    let mut n = min_n;
    while n * 2 <= max_n && (n as f64) < target * 0.85 {
        n *= 2;
    }
    n
}

fn make_hann(n: usize) -> Vec<f32> {
    if n <= 1 {
        return vec![1.0; n];
    }
    let inv = 1.0 / ((n - 1) as f32);
    (0..n).map(|i| 0.5 * (1.0 - (TAU * (i as f32) * inv).cos())).collect()
}

pub fn build_erb_bands() -> (
    [f32; NUM_ERB_BANDS],
    [f32; NUM_ERB_BANDS],
    [f32; NUM_ERB_BANDS],
    [f32; NUM_ERB_BANDS + 1],
) {
    let e_min = hz_to_erb_rate(ERB_F_MIN_HZ);
    let e_max = hz_to_erb_rate(ERB_F_MAX_HZ);
    let step = (e_max - e_min) / (NUM_ERB_BANDS as f64);

    let mut centers = [0.0_f32; NUM_ERB_BANDS];
    let mut barks = [0.0_f32; NUM_ERB_BANDS];
    let mut dz = [0.0_f32; NUM_ERB_BANDS];
    let mut edges = [0.0_f32; NUM_ERB_BANDS + 1];

    for (i, dst) in edges.iter_mut().enumerate() {
        *dst = erb_rate_to_hz(e_min + (i as f64) * step) as f32;
    }
    for b in 0..NUM_ERB_BANDS {
        let fc = erb_rate_to_hz(e_min + ((b as f64) + 0.5) * step);
        centers[b] = fc as f32;
        barks[b] = hz_to_bark(fc) as f32;
        let b_lo = hz_to_bark(edges[b] as f64);
        let b_hi = hz_to_bark(edges[b + 1] as f64);
        dz[b] = (b_hi - b_lo).max(0.05) as f32;
    }
    (centers, barks, dz, edges)
}

/// Fast normalized two-stage YIN pitch detector (45..4200 Hz) with full-rate fine refinement.
struct YinScratch {
    ds: Vec<f32>,
    d: Vec<f32>,
}

impl YinScratch {
    fn new() -> Self {
        Self {
            ds: Vec::with_capacity(1024),
            d: Vec::with_capacity(512),
        }
    }
}

fn yin_pitch_estimate(signal: &[f32], center: usize, sr: u32, scratch: &mut YinScratch) -> PitchEstimate {
    let sr_f = sr as f32;
    let min_lag = ((sr_f / 4200.0).floor() as usize).max(4);
    let max_lag_hi = ((sr_f / 45.0).ceil() as usize).min(2048);

    // First try a short ~24 ms analysis window so 50 Hz arpeggios (20 ms dwell) stay crisp.
    let short_half = ((0.012 * sr_f).round() as usize).max(min_lag + 16);
    let short_max_lag = ((sr_f / 110.0).ceil() as usize).min(short_half);
    let short_decim = if sr >= 32_000 { 2 } else { 1 };
    let est_hi = yin_window(signal, center, short_half, min_lag, short_max_lag, sr_f, short_decim, scratch);
    if est_hi.confidence >= 0.72 && est_hi.f0_hz >= 115.0 {
        return est_hi;
    }

    // Fall back to a longer ~50 ms window for bass pitches (45..115 Hz).
    let long_half = ((0.025 * sr_f).round() as usize).max(short_half);
    let long_decim = if sr >= 40_000 {
        4
    } else if sr >= 20_000 {
        2
    } else {
        1
    };
    let est_lo = yin_window(
        signal,
        center,
        long_half,
        min_lag,
        max_lag_hi.min(long_half),
        sr_f,
        long_decim,
        scratch,
    );
    if est_lo.confidence >= est_hi.confidence {
        est_lo
    } else {
        est_hi
    }
}

#[allow(clippy::too_many_arguments)]
fn yin_window(
    signal: &[f32],
    center: usize,
    half_win: usize,
    min_lag: usize,
    max_lag: usize,
    sr_f: f32,
    decim: usize,
    scratch: &mut YinScratch,
) -> PitchEstimate {
    let start = center.saturating_sub(half_win);
    let win_len = half_win * 2;
    if start + win_len > signal.len() || max_lag <= min_lag + 2 || win_len <= max_lag + 2 {
        return PitchEstimate::default();
    }
    let x = &signal[start..start + win_len];
    let int_len_full = win_len - max_lag;
    if int_len_full < 16 {
        return PitchEstimate::default();
    }

    // Quick energy check to skip silence.
    let mut energy = 0.0_f32;
    for &v in x.iter().take(int_len_full) {
        energy += v * v;
    }
    if energy < 1e-7 * (int_len_full as f32) {
        return PitchEstimate::default();
    }

    let eff_decim = decim.max(1);
    let (sig_c, sr_c, min_lag_c, max_lag_c, int_len_c) = if eff_decim > 1 {
        let n_ds = win_len / eff_decim;
        let max_l = (max_lag / eff_decim).min(n_ds.saturating_sub(8));
        let min_l = (min_lag / eff_decim).max(2);
        let int_l = n_ds.saturating_sub(max_l);
        if int_l < 16 || max_l <= min_l + 2 {
            (x, sr_f, min_lag, max_lag, int_len_full)
        } else {
            scratch.ds.clear();
            scratch.ds.reserve(n_ds);
            let inv_d = 1.0 / (eff_decim as f32);
            for i in 0..n_ds {
                let base = i * eff_decim;
                let mut acc = 0.0_f32;
                for k in 0..eff_decim {
                    acc += x[base + k];
                }
                scratch.ds.push(acc * inv_d);
            }
            (scratch.ds.as_slice(), sr_f / (eff_decim as f32), min_l, max_l, int_l)
        }
    } else {
        (x, sr_f, min_lag, max_lag, int_len_full)
    };
    let used_decim = if sig_c.len() == x.len() { 1 } else { eff_decim };

    scratch.d.clear();
    scratch.d.resize(max_lag_c + 1, 0.0_f32);
    let d = &mut scratch.d;
    let mut running_sum = 0.0_f32;
    for tau in 1..=max_lag_c {
        let mut diff_sq = 0.0_f32;
        for j in 0..int_len_c {
            let delta = sig_c[j] - sig_c[j + tau];
            diff_sq += delta * delta;
        }
        running_sum += diff_sq;
        d[tau] = if running_sum > 1e-12 {
            diff_sq * (tau as f32) / running_sum
        } else {
            1.0
        };
    }

    // Absolute threshold search (first local minimum below 0.16).
    let thresh = 0.16_f32;
    let mut best_tau_c = 0usize;
    let mut tau = min_lag_c;
    while tau < max_lag_c {
        if d[tau] < thresh {
            while tau + 1 < max_lag_c && d[tau + 1] < d[tau] {
                tau += 1;
            }
            best_tau_c = tau;
            break;
        }
        tau += 1;
    }
    if best_tau_c == 0 {
        let mut min_v = f32::MAX;
        for (t, &dv) in d.iter().enumerate().take(max_lag_c).skip(min_lag_c) {
            if dv < min_v {
                min_v = dv;
                best_tau_c = t;
            }
        }
        if min_v > 0.35 || best_tau_c == 0 {
            return PitchEstimate::default();
        }
    }

    let conf = (1.0 - d[best_tau_c]).clamp(0.0, 1.0);

    // Stage 2: exact full-rate refinement around the coarse lag when decimated.
    if used_decim > 1 {
        let center_tau = best_tau_c * used_decim;
        let lo = center_tau.saturating_sub(used_decim).max(min_lag);
        let hi = (center_tau + used_decim).min(max_lag);
        if hi >= lo + 2 {
            let mut best_full = 0usize;
            let mut best_err = f32::MAX;
            let mut errs = [0.0_f32; 16];
            let span = (hi - lo + 1).min(errs.len());
            for (idx, lag) in (lo..lo + span).enumerate() {
                let mut diff_sq = 0.0_f32;
                for j in 0..int_len_full {
                    let delta = x[j] - x[j + lag];
                    diff_sq += delta * delta;
                }
                errs[idx] = diff_sq;
                if diff_sq < best_err {
                    best_err = diff_sq;
                    best_full = idx;
                }
            }
            let refined_tau = if best_full > 0 && best_full + 1 < span {
                let s0 = errs[best_full - 1];
                let s1 = errs[best_full];
                let s2 = errs[best_full + 1];
                let denom = s0 - 2.0 * s1 + s2;
                if denom.abs() > 1e-9 {
                    ((lo + best_full) as f32) + (0.5 * (s0 - s2) / denom).clamp(-0.5, 0.5)
                } else {
                    (lo + best_full) as f32
                }
            } else {
                (lo + best_full) as f32
            };
            return PitchEstimate {
                f0_hz: sr_f / refined_tau.max(1.0),
                confidence: conf,
            };
        }
    }

    // Parabolic interpolation around best_tau_c (non-decimated fallback).
    let refined_tau = if best_tau_c > min_lag_c && best_tau_c < max_lag_c {
        let s0 = d[best_tau_c - 1];
        let s1 = d[best_tau_c];
        let s2 = d[best_tau_c + 1];
        let denom = s0 - 2.0 * s1 + s2;
        if denom.abs() > 1e-9 {
            (best_tau_c as f32) + (0.5 * (s0 - s2) / denom).clamp(-0.5, 0.5)
        } else {
            best_tau_c as f32
        }
    } else {
        best_tau_c as f32
    };

    PitchEstimate {
        f0_hz: sr_c / refined_tau.max(1.0),
        confidence: conf,
    }
}

/// Detects quantized 12..68 Hz semitone chip arpeggios from the frame-by-frame pitch contour.
fn detect_valid_chip_arpeggio(pitch: &[PitchEstimate], hop_ms: f64) -> Vec<bool> {
    let n = pitch.len();
    let mut flags = vec![false; n];
    if n < 6 || hop_ms <= 0.0 {
        return flags;
    }

    // Mark frame-to-frame pitch jumps of >= 1.0 semitone that land close to an integer semitone.
    let mut quant_jump = vec![false; n];
    for i in 1..n {
        let p0 = pitch[i - 1];
        let p1 = pitch[i];
        if p0.confidence > 0.55 && p1.confidence > 0.55 && p0.f0_hz > 60.0 && p1.f0_hz > 60.0 {
            let delta_st = 12.0 * (p1.f0_hz / p0.f0_hz).log2();
            let abs_st = delta_st.abs();
            let frac = (abs_st - abs_st.round()).abs();
            if abs_st >= 1.0 && abs_st <= 16.0 && frac < 0.28 {
                quant_jump[i] = true;
            }
        }
    }

    // Sliding window (~220 ms): >= 3 quantized semitone jumps at ~12..68 Hz rate marks VALID_CHIP_ARPEGGIO.
    let half_w = ((110.0 / hop_ms).round() as usize).max(5);
    for (i, flag) in flags.iter_mut().enumerate() {
        let s = i.saturating_sub(half_w);
        let e = (i + half_w + 1).min(n);
        let jumps = quant_jump[s..e].iter().filter(|&&b| b).count();
        if jumps >= 3 {
            *flag = true;
        }
    }
    flags
}

#[inline]
fn prefix_at(prefix: &[f64], pos: f64) -> f64 {
    let max_idx = prefix.len().saturating_sub(1);
    let clamped = pos.clamp(0.0, max_idx as f64);
    let i = clamped.floor() as usize;
    if i >= max_idx {
        prefix[max_idx]
    } else {
        let frac = clamped - i as f64;
        prefix[i] + frac * (prefix[i + 1] - prefix[i])
    }
}

/// Computes 15..150 Hz envelope modulation depth across ERB bands, calibrated in `asper`.
/// For pitched frames (`confidence >= 0.60`, `f0 >= 45 Hz`), evaluates a pitch-period-smoothed
/// RMS envelope (exact fractional period `T0 = sr / f0`) using a local reusable prefix sum so
/// steady periodic waveforms (including narrow low-frequency pulse/saw bass) cancel their
/// carrier-locked ripple completely while genuine 15..150 Hz beating/AM/gate-strobe passes through.
#[allow(clippy::too_many_arguments)]
fn compute_roughness_asper(
    mono: &[f32],
    sr: u32,
    band_edges: &[f32; NUM_ERB_BANDS + 1],
    band_centers: &[f32; NUM_ERB_BANDS],
    num_frames: usize,
    hop_frames: usize,
    specific_loudness: &[[f32; NUM_ERB_BANDS]],
    pitch: &[PitchEstimate],
) -> Vec<f32> {
    // At 10 ms hop (100 Hz frame rate), the frame envelope only sees <= 50 Hz;
    // to capture full 15..150 Hz roughness cleanly, compute fast 1.25 ms (~800 Hz)
    // sub-frame RMS envelopes inside each ~160 ms window and run an FFT over 15..150 Hz.
    let mut rough = vec![0.0_f32; num_frames];
    if mono.len() < 128 || num_frames == 0 {
        return rough;
    }

    let sr_f = sr as f64;
    let sub_hop = ((0.00125 * sr_f).round() as usize).max(8);
    let env_rate = sr_f / (sub_hop as f64); // ~800 Hz
    let n_sub = mono.len() / sub_hop;
    if n_sub < 32 {
        return rough;
    }

    // Build fast sub-frame amplitude envelope for unpitched frames.
    let mut env = vec![0.0_f32; n_sub];
    for (s, dst) in env.iter_mut().enumerate() {
        let base = s * sub_hop;
        let end = (base + sub_hop).min(mono.len());
        let mut sq = 0.0_f32;
        for &v in &mono[base..end] {
            sq += v * v;
        }
        *dst = (sq / ((end - base).max(1) as f32)).sqrt();
    }

    let mod_n = 128usize;
    let mut planner = RealFftPlanner::<f32>::new();
    let r2c = planner.plan_fft_forward(mod_n);
    let mut win_env = vec![0.0_f32; mod_n];
    let mut buf = vec![0.0_f32; mod_n];
    let mut spec = r2c.make_output_vec();
    let mut local_prefix: Vec<f64> = Vec::with_capacity(mod_n * sub_hop + 2048);
    let hann = make_hann(mod_n);
    let bin_hz = env_rate / (mod_n as f64);
    let k_lo = ((15.0 / bin_hz).ceil() as usize).max(1);
    let k_hi = ((150.0 / bin_hz).floor() as usize).min(spec.len().saturating_sub(1));

    let _ = (band_edges, band_centers);

    for (t, dst) in rough.iter_mut().enumerate() {
        let center_sample = t * hop_frames + hop_frames / 2;
        let center_sub = center_sample / sub_hop;
        let start_sub = center_sub.saturating_sub(mod_n / 2);
        if start_sub + mod_n > n_sub {
            continue;
        }

        // Select pitch-period-smoothed RMS envelope on confident pitched frames to cancel
        // steady fundamental/harmonic ripple (e.g. 98 Hz pulse bass) and envelope aliasing.
        let p = pitch.get(t).copied().unwrap_or_default();
        let use_pitch_sync = p.confidence >= 0.60 && p.f0_hz >= 45.0 && p.f0_hz <= 2000.0;

        let mean = if use_pitch_sync {
            let period = (sr_f / (p.f0_hz as f64)).max(sub_hop as f64 * 0.5);
            let half_p = 0.5 * period;
            let first_center = start_sub * sub_hop + sub_hop / 2;
            let last_center = (start_sub + mod_n - 1) * sub_hop + sub_hop / 2;
            let local_start = ((first_center as f64) - half_p).floor().max(0.0) as usize;
            let local_end = (((last_center as f64) + half_p).ceil() as usize + 2).min(mono.len());
            if local_end > local_start + 1 {
                local_prefix.clear();
                local_prefix.reserve(local_end - local_start + 1);
                local_prefix.push(0.0_f64);
                let mut acc = 0.0_f64;
                for &v in &mono[local_start..local_end] {
                    let vf = v as f64;
                    acc += vf * vf;
                    local_prefix.push(acc);
                }
                let mut m_sum = 0.0_f32;
                let ls_f = local_start as f64;
                for (i, dst_e) in win_env.iter_mut().enumerate() {
                    let c_pos = ((start_sub + i) * sub_hop + sub_hop / 2) as f64 - ls_f;
                    let a0 = c_pos - half_p;
                    let a1 = c_pos + half_p;
                    let span = (a1.min((local_end - local_start) as f64) - a0.max(0.0)).max(1.0);
                    let msq = ((prefix_at(&local_prefix, a1) - prefix_at(&local_prefix, a0)) / span).max(0.0);
                    let v = msq.sqrt() as f32;
                    *dst_e = v;
                    m_sum += v;
                }
                m_sum / (mod_n as f32)
            } else {
                let mut m_sum = 0.0_f32;
                for (i, dst_e) in win_env.iter_mut().enumerate() {
                    let v = env[start_sub + i];
                    *dst_e = v;
                    m_sum += v;
                }
                m_sum / (mod_n as f32)
            }
        } else {
            let mut m_sum = 0.0_f32;
            for (i, dst_e) in win_env.iter_mut().enumerate() {
                let v = env[start_sub + i];
                *dst_e = v;
                m_sum += v;
            }
            m_sum / (mod_n as f32)
        };

        if mean < 1e-4 {
            continue;
        }
        for i in 0..mod_n {
            buf[i] = (win_env[i] - mean) * hann[i];
        }
        if r2c.process(&mut buf, &mut spec).is_err() {
            continue;
        }

        // Bandpass-weighted modulation energy peaking near 70 Hz (Zwicker/Fastl roughness curve).
        let mut mod_w_sum = 0.0_f32;
        for (k, c) in spec.iter().enumerate().take(k_hi + 1).skip(k_lo) {
            let f_mod = (k as f64) * bin_hz;
            // Smooth unimodal bandpass peaking around 40..70 Hz, rolling off below 15 Hz and above 150 Hz.
            let ratio = f_mod / 50.0;
            let w = (ratio * (1.0 - ratio).exp()).clamp(0.0, 1.0) as f32
                * (1.0 + 0.65 * (-(f_mod - 55.0).powi(2) / (2.0 * 35.0_f64.powi(2))).exp() as f32);
            let mag = c.norm() / (mod_n as f32 * 0.25);
            mod_w_sum += (mag / mean) * w;
        }
        let total_sone: f32 = specific_loudness[t].iter().sum();
        let loudness_scale = (total_sone / 12.0).clamp(0.2, 2.2);
        // Calibrated so single steady sine/saw/pulse ≈ 0.00..0.10 asper, 440+468 Hz beating ≈ 0.7..1.5 asper.
        *dst = (mod_w_sum * 0.95 * loudness_scale).clamp(0.0, 4.0);
    }

    rough
}

/// Runs the full multi-resolution outer-ear-weighted ERB psychoacoustic frontend on mono audio.
pub fn analyze_psycho(mono: &[f32], sample_rate: u32) -> PsychoGrid {
    let sr = sample_rate.clamp(8000, 192_000);
    let sr_f = sr as f64;
    let hop_frames = ((0.010 * sr_f).round() as usize).max(16);
    let hop_ms = (hop_frames as f64 * 1000.0) / sr_f;
    let num_frames = if mono.is_empty() {
        0
    } else {
        mono.len().div_ceil(hop_frames)
    };

    let (band_centers_hz, band_bark, band_dz, band_edges) = build_erb_bands();
    if num_frames == 0 {
        return PsychoGrid {
            sample_rate: sr,
            hop_frames,
            hop_ms,
            num_frames: 0,
            band_centers_hz,
            band_bark,
            band_dz,
            specific_loudness: Vec::new(),
            erb_db: Vec::new(),
            total_loudness: Vec::new(),
            sharpness_acum: Vec::new(),
            max_prominence_db: Vec::new(),
            max_prominence_hz: Vec::new(),
            harsh_band_hz: Vec::new(),
            spectral_flatness: Vec::new(),
            onset_flux: Vec::new(),
            frame_rms: Vec::new(),
            pitch: Vec::new(),
            roughness_asper: Vec::new(),
            peaks_20ms: Vec::new(),
            is_valid_arpeggio: Vec::new(),
        };
    }

    let n_long = round_pow2_clamped(0.0853 * sr_f, 2048, 8192);
    let n_mid = round_pow2_clamped(0.0213 * sr_f, 512, 2048);
    let n_short = round_pow2_clamped(0.0107 * sr_f, 256, 1024);

    let hann_long = make_hann(n_long);
    let hann_mid = make_hann(n_mid);
    let hann_short = make_hann(n_short);

    let mut planner = RealFftPlanner::<f32>::new();
    let fft_long = planner.plan_fft_forward(n_long);
    let fft_mid = planner.plan_fft_forward(n_mid);
    let fft_short = planner.plan_fft_forward(n_short);

    let mut in_long = vec![0.0_f32; n_long];
    let mut out_long = fft_long.make_output_vec();
    let mut in_mid = vec![0.0_f32; n_mid];
    let mut out_mid = fft_mid.make_output_vec();
    let mut in_short = vec![0.0_f32; n_short];
    let mut out_short = fft_short.make_output_vec();

    let bin_hz_long = sr_f / (n_long as f64);
    let bin_hz_mid = sr_f / (n_mid as f64);

    let ear_long: Vec<f32> = (0..out_long.len())
        .map(|k| terhardt_ear_gain_linear((k as f64) * bin_hz_long))
        .collect();
    let ear_mid: Vec<f32> = (0..out_mid.len())
        .map(|k| terhardt_ear_gain_linear((k as f64) * bin_hz_mid))
        .collect();

    // Map FFT bins to ERB bands.
    let bin_band = |freq_hz: f64| -> Option<usize> {
        if freq_hz < ERB_F_MIN_HZ || freq_hz > ERB_F_MAX_HZ {
            return None;
        }
        let mut idx = 0usize;
        while idx + 1 < NUM_ERB_BANDS && (freq_hz as f32) > band_edges[idx + 1] {
            idx += 1;
        }
        Some(idx)
    };
    let long_band_map: Vec<Option<usize>> = (0..out_long.len())
        .map(|k| {
            let f = (k as f64) * bin_hz_long;
            if f < 500.0 { bin_band(f) } else { None }
        })
        .collect();
    let mid_band_map: Vec<Option<usize>> = (0..out_mid.len())
        .map(|k| {
            let f = (k as f64) * bin_hz_mid;
            if f >= 500.0 { bin_band(f) } else { None }
        })
        .collect();

    let mut specific_loudness = vec![[0.0_f32; NUM_ERB_BANDS]; num_frames];
    let mut erb_db = vec![[-120.0_f32; NUM_ERB_BANDS]; num_frames];
    let mut total_loudness = vec![0.0_f32; num_frames];
    let mut sharpness_acum = vec![0.0_f32; num_frames];
    let mut max_prominence_db = vec![0.0_f32; num_frames];
    let mut max_prominence_hz = vec![0.0_f32; num_frames];
    let mut harsh_band_hz = vec![0.0_f32; num_frames];
    let mut spectral_flatness = vec![0.0_f32; num_frames];
    let mut onset_flux = vec![0.0_f32; num_frames];
    let mut frame_rms = vec![0.0_f32; num_frames];
    let mut pitch = vec![PitchEstimate::default(); num_frames];
    let mut peaks_20ms = Vec::with_capacity(num_frames.div_ceil(2));
    let mut yin_scratch = YinScratch::new();

    let mut prev_short_mag = vec![0.0_f32; out_short.len()];
    let norm_long = 1.0 / (n_long as f32 * 0.25);
    let norm_mid = 1.0 / (n_mid as f32 * 0.25);
    let norm_short = 1.0 / (n_short as f32 * 0.25);

    let fill_centered = |dst: &mut [f32], hann: &[f32], center: usize| {
        let n = dst.len();
        let half = n / 2;
        for i in 0..n {
            let s_idx = (center as isize) + (i as isize) - (half as isize);
            let sample = if s_idx >= 0 && (s_idx as usize) < mono.len() {
                mono[s_idx as usize]
            } else {
                0.0
            };
            dst[i] = sample * hann[i];
        }
    };

    for t in 0..num_frames {
        let center = (t * hop_frames + hop_frames / 2).min(mono.len().saturating_sub(1));
        let rms_s = t * hop_frames;
        let rms_e = (rms_s + hop_frames).min(mono.len());
        let mut sq = 0.0_f32;
        for &s in &mono[rms_s..rms_e] {
            sq += s * s;
        }
        frame_rms[t] = (sq / ((rms_e - rms_s).max(1) as f32)).sqrt();

        // Short STFT for onset flux & Wiener spectral flatness.
        fill_centered(&mut in_short, &hann_short, center);
        let mut log_sum = 0.0_f64;
        let mut lin_sum = 0.0_f64;
        let mut flux = 0.0_f32;
        let mut cnt_flat = 0usize;
        if fft_short.process(&mut in_short, &mut out_short).is_ok() {
            for (k, c) in out_short.iter().enumerate().skip(1) {
                let mag = c.norm() * norm_short;
                let diff = mag - prev_short_mag[k];
                if diff > 0.0 {
                    flux += diff;
                }
                prev_short_mag[k] = mag;
                let p = (mag as f64) * (mag as f64) + 1e-12;
                log_sum += p.ln();
                lin_sum += p;
                cnt_flat += 1;
            }
        }
        onset_flux[t] = flux;
        spectral_flatness[t] = if cnt_flat > 0 && lin_sum > 1e-10 {
            let geom = (log_sum / (cnt_flat as f64)).exp();
            let arith = lin_sum / (cnt_flat as f64);
            (geom / arith).clamp(0.0, 1.0) as f32
        } else {
            0.0
        };

        // Long (< 500 Hz) & Mid (>= 500 Hz) STFTs with Terhardt outer-ear weighting.
        fill_centered(&mut in_long, &hann_long, center);
        fill_centered(&mut in_mid, &hann_mid, center);
        let ok_long = fft_long.process(&mut in_long, &mut out_long).is_ok();
        let ok_mid = fft_mid.process(&mut in_mid, &mut out_mid).is_ok();

        let mut band_pow = [0.0_f32; NUM_ERB_BANDS];
        if ok_long {
            for (k, c) in out_long.iter().enumerate() {
                if let Some(b) = long_band_map[k] {
                    let m = c.norm() * norm_long * ear_long[k];
                    band_pow[b] += m * m;
                }
            }
        }
        if ok_mid {
            for (k, c) in out_mid.iter().enumerate() {
                if let Some(b) = mid_band_map[k] {
                    let m = c.norm() * norm_mid * ear_mid[k];
                    band_pow[b] += m * m;
                }
            }
        }

        // Convert to dB and apply Bark/ERB excitation spreading (-27 dB/Bark lower, -12..-6 dB/Bark upper).
        let mut raw_db = [-120.0_f32; NUM_ERB_BANDS];
        for b in 0..NUM_ERB_BANDS {
            raw_db[b] = if band_pow[b] > 1e-12 {
                10.0 * band_pow[b].log10()
            } else {
                -120.0
            };
        }
        erb_db[t] = raw_db;

        let mut exc_pow = [0.0_f32; NUM_ERB_BANDS];
        for m in 0..NUM_ERB_BANDS {
            let p_m = band_pow[m];
            if p_m <= 1e-12 {
                continue;
            }
            let level_db = raw_db[m] + 90.0; // approx dB SPL reference
            let upper_slope = (-24.0 + 0.22 * level_db.clamp(20.0, 90.0)).clamp(-18.0, -6.0);
            for k in 0..NUM_ERB_BANDS {
                let dz = band_bark[k] - band_bark[m];
                let atten_db = if dz == 0.0 {
                    0.0
                } else if dz < 0.0 {
                    27.0 * dz // negative
                } else {
                    upper_slope * dz // negative
                };
                if atten_db > -60.0 {
                    exc_pow[k] += p_m * 10.0_f32.powf(atten_db / 10.0);
                }
            }
        }

        // Stevens power law -> specific loudness N'[b] in Sone/Bark + DIN 45692 sharpness.
        let mut tot_sone = 0.0_f32;
        let mut sharp_num = 0.0_f32;
        let mut hf_w_sum = 0.0_f32;
        let mut hf_f_sum = 0.0_f32;
        for b in 0..NUM_ERB_BANDS {
            let exc_db = if exc_pow[b] > 1e-12 {
                10.0 * exc_pow[b].log10()
            } else {
                -120.0
            };
            // Calibrate 0 dBFS reference ~90 dB SPL; quiet floor at -70 dBFS.
            let n_prime = if exc_db > -70.0 {
                let p_norm = exc_pow[b] / 1e-4; // -40 dBFS ≈ 1 Sone/Bark unit
                (p_norm.max(0.0)).powf(0.27)
            } else {
                0.0
            };
            specific_loudness[t][b] = n_prime;
            let z = band_bark[b];
            let dz = band_dz[b];
            tot_sone += n_prime * dz;

            // DIN 45692 / Aures sharpness weighting g(z)
            let g_z = if z <= 15.8 {
                1.0
            } else {
                0.066 * (0.171 * z).exp()
            };
            sharp_num += n_prime * g_z * z * dz;
            if band_centers_hz[b] >= 1500.0 && band_centers_hz[b] <= 12_000.0 {
                let w = n_prime * g_z;
                hf_w_sum += w;
                hf_f_sum += w * band_centers_hz[b];
            }
        }
        total_loudness[t] = tot_sone;
        sharpness_acum[t] = if tot_sone > 0.05 {
            0.11 * (sharp_num / tot_sone)
        } else {
            0.0
        };
        harsh_band_hz[t] = if hf_w_sum > 1e-4 {
            hf_f_sum / hf_w_sum
        } else {
            0.0
        };

        // ECMA-418-2 style ERB prominence ratio against neighbors (b-2, b-1, b+1, b+2).
        let mut best_pr = 0.0_f32;
        let mut best_hz = 0.0_f32;
        for b in 2..(NUM_ERB_BANDS - 2) {
            if raw_db[b] < -50.0 {
                continue;
            }
            let nb = [raw_db[b - 2], raw_db[b - 1], raw_db[b + 1], raw_db[b + 2]];
            let mean_nb = (nb[0] + nb[1] + nb[2] + nb[3]) * 0.25;
            let pr = raw_db[b] - mean_nb;
            if pr > best_pr {
                best_pr = pr;
                best_hz = band_centers_hz[b];
            }
        }
        max_prominence_db[t] = best_pr;
        max_prominence_hz[t] = best_hz;

        // YIN pitch estimate centered on the 10 ms hop.
        if frame_rms[t] > 0.004 {
            pitch[t] = yin_pitch_estimate(mono, center, sr, &mut yin_scratch);
        }

        // Top-16 tonal spectral peaks every 20 ms hop (from high-res long FFT).
        if t % 2 == 0 {
            let mut peaks = Vec::with_capacity(MAX_PEAKS_PER_FRAME * 2);
            if ok_long && frame_rms[t] > 0.004 {
                let max_k = ((10_500.0 / bin_hz_long).floor() as usize).min(out_long.len().saturating_sub(2));
                let min_k = ((45.0 / bin_hz_long).ceil() as usize).max(2);
                let mut prev_m = out_long[min_k - 1].norm() * norm_long * ear_long[min_k - 1];
                let mut cur_m = out_long[min_k].norm() * norm_long * ear_long[min_k];
                for k in min_k..max_k {
                    let next_m = out_long[k + 1].norm() * norm_long * ear_long[k + 1];
                    if cur_m > prev_m && cur_m >= next_m && cur_m > 0.0025 {
                        let denom = prev_m - 2.0 * cur_m + next_m;
                        let delta = if denom.abs() > 1e-9 {
                            (0.5 * (prev_m - next_m) / denom).clamp(-0.5, 0.5)
                        } else {
                            0.0
                        };
                        let freq_hz = ((k as f64) + (delta as f64)) * bin_hz_long;
                        let amp_sone = (cur_m / 0.01).powf(0.54);
                        peaks.push(SpectralPeak {
                            freq_hz: freq_hz as f32,
                            amp_sone,
                            bin_idx: k,
                        });
                    }
                    prev_m = cur_m;
                    cur_m = next_m;
                }
                peaks.sort_by(|a, b| b.amp_sone.partial_cmp(&a.amp_sone).unwrap_or(std::cmp::Ordering::Equal));
                peaks.truncate(MAX_PEAKS_PER_FRAME);
            }
            peaks_20ms.push(peaks);
        }
    }

    let is_valid_arpeggio = detect_valid_chip_arpeggio(&pitch, hop_ms);
    let roughness_asper = compute_roughness_asper(
        mono,
        sr,
        &band_edges,
        &band_centers_hz,
        num_frames,
        hop_frames,
        &specific_loudness,
        &pitch,
    );

    PsychoGrid {
        sample_rate: sr,
        hop_frames,
        hop_ms,
        num_frames,
        band_centers_hz,
        band_bark,
        band_dz,
        specific_loudness,
        erb_db,
        total_loudness,
        sharpness_acum,
        max_prominence_db,
        max_prominence_hz,
        harsh_band_hz,
        spectral_flatness,
        onset_flux,
        frame_rms,
        pitch,
        roughness_asper,
        peaks_20ms,
        is_valid_arpeggio,
    }
}

/// Computes normalized pairwise Plomp-Levelt sensory dissonance in `[0.0 .. 1.0]` between two frequencies.
/// Divides by the analytical curve peak (`max(e^-3.5x - e^-5.75x) ≈ 0.1786`) so worst-case beating pairs reach `~1.0`.
#[inline]
pub fn plomp_levelt_pair(f1: f32, f2: f32, a1: f32, a2: f32) -> f32 {
    let f_min = f1.min(f2);
    let f_max = f1.max(f2);
    if f_min < 30.0 || f_max - f_min < 4.0 {
        return 0.0;
    }
    let s = 0.24 / (0.021 * f_min + 19.0);
    let x = s * (f_max - f_min);
    let d = ((-3.5 * x).exp() - (-5.75 * x).exp()).max(0.0) / 0.1786_f32;
    a1.min(a2) * d
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn erb_rate_roundtrip_and_bark_monotonicity() {
        for &f in &[45.0, 100.0, 440.0, 1000.0, 3300.0, 8000.0, 13_500.0] {
            let erb = hz_to_erb_rate(f);
            let back = erb_rate_to_hz(erb);
            assert!(
                (back - f).abs() < 1e-6,
                "ERB roundtrip error for {f} Hz: got {back}"
            );
        }
        assert_eq!(hz_to_erb_rate(-50.0), 0.0);

        let freqs = [50.0, 200.0, 500.0, 1000.0, 2500.0, 5000.0, 10_000.0, 15_000.0];
        let barks: Vec<f64> = freqs.iter().map(|&f| hz_to_bark(f)).collect();
        for w in barks.windows(2) {
            assert!(w[1] > w[0], "hz_to_bark must be strictly monotonic: {:?}", barks);
        }
    }

    #[test]
    fn terhardt_ear_weight_peaks_in_ear_canal_resonance_and_rolls_off_at_extremes() {
        let w_50 = terhardt_ear_weight_db(50.0);
        let w_1k = terhardt_ear_weight_db(1000.0);
        let w_3k3 = terhardt_ear_weight_db(3300.0);
        let w_16k = terhardt_ear_weight_db(16_000.0);

        assert!(w_3k3 > w_1k && w_3k3 > 2.0, "3.3 kHz ear resonance peak must exceed 1 kHz: 3.3k={w_3k3}, 1k={w_1k}");
        assert!(w_50 < w_1k - 10.0, "50 Hz bass roll-off expected: 50Hz={w_50}, 1k={w_1k}");
        assert!(w_16k < w_3k3 - 20.0, "16 kHz ultrasonic roll-off expected: 16k={w_16k}, 3.3k={w_3k3}");
    }
}
