use crate::sid_model::{
    SidGenome, ERB_BAND_EDGES, PAL_FPS, RAW_ERB_EAR_WEIGHTS, RAW_SHORT_BAND_WEIGHTS,
    SHORT_BAND_EDGES, SID_ATT_MS_TBL, midi_pitch_to_hz,
};
use once_cell::sync::Lazy;
use realfft::{RealFftPlanner, RealToComplex};
use std::cell::RefCell;
use std::collections::HashMap;
use std::f32::consts::PI;
use std::sync::{Arc, Mutex};

thread_local! {
    static TLS_REAL_FFT_CACHE: RefCell<(
        RealFftPlanner<f32>,
        HashMap<usize, Arc<dyn RealToComplex<f32>>>,
        HashMap<usize, Vec<f32>>,
    )> = RefCell::new((RealFftPlanner::<f32>::new(), HashMap::new(), HashMap::new()));
}

#[inline]
fn get_tls_real_fft(len: usize) -> Arc<dyn RealToComplex<f32>> {
    TLS_REAL_FFT_CACHE.with(|cell| {
        let mut guard = cell.borrow_mut();
        let (ref mut planner, ref mut plans, _) = *guard;
        Arc::clone(plans.entry(len).or_insert_with(|| planner.plan_fft_forward(len)))
    })
}

#[inline]
fn get_tls_hanning(len: usize) -> Vec<f32> {
    TLS_REAL_FFT_CACHE.with(|cell| {
        let mut guard = cell.borrow_mut();
        let (_, _, ref mut wins) = *guard;
        wins.entry(len).or_insert_with(|| hanning_window(len)).clone()
    })
}

pub static ERB_CONSTS: Lazy<ErbConsts> = Lazy::new(ErbConsts::new);

pub struct ErbConsts {
    pub error_weights: [f32; 24],
    pub peak_weights: [f32; 24],
    pub hf_mask: [bool; 24],
    pub presence_mask: [bool; 24],
    pub tilt_vec: [f32; 24],
    pub short_weights: [f32; 9],
}

impl ErbConsts {
    fn new() -> Self {
        let sum_e: f32 = RAW_ERB_EAR_WEIGHTS.iter().sum();
        let mean_e: f32 = sum_e / 24.0;
        let mut error_weights = [0.0f32; 24];
        let mut peak_weights = [0.0f32; 24];
        let mut hf_mask = [false; 24];
        let mut presence_mask = [false; 24];
        let mut tilt_vec = [0.0f32; 24];

        for i in 0..24 {
            error_weights[i] = RAW_ERB_EAR_WEIGHTS[i] / sum_e;
            peak_weights[i] = RAW_ERB_EAR_WEIGHTS[i] / mean_e;
            let center = 0.5 * (ERB_BAND_EDGES[i] + ERB_BAND_EDGES[i + 1]);
            hf_mask[i] = center >= 4800.0;
            presence_mask[i] = (1500.0..=4500.0).contains(&center);
            let t = ((center.max(30.0) / 700.0).log2() / 3.5).clamp(-1.0, 1.0);
            tilt_vec[i] = t as f32;
        }

        let sum_s: f32 = RAW_SHORT_BAND_WEIGHTS.iter().sum();
        let mut short_weights = [0.0f32; 9];
        for i in 0..9 {
            short_weights[i] = RAW_SHORT_BAND_WEIGHTS[i] / sum_s;
        }

        Self {
            error_weights,
            peak_weights,
            hf_mask,
            presence_mask,
            tilt_vec,
            short_weights,
        }
    }
}

fn next_5_smooth_even(n: usize) -> usize {
    let mut val = n.max(2);
    if val % 2 == 1 {
        val += 1;
    }
    loop {
        let mut x = val;
        for &p in &[2usize, 3, 5] {
            while x % p == 0 {
                x /= p;
            }
        }
        if x == 1 {
            return val;
        }
        val += 2;
    }
}

fn hanning_window(n: usize) -> Vec<f32> {
    if n <= 1 {
        return vec![1.0; n];
    }
    let denom = (n - 1) as f32;
    (0..n)
        .map(|i| 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos())
        .collect()
}

pub struct FeatureMasks {
    pub window: Vec<f32>,
    pub freqs: Vec<f32>,
    pub f0: f64,
    pub harm_bin_ranges: [Option<(usize, usize)>; 16],
    pub harm_weights: [f32; 16],
    pub erb_bin_ranges: [(usize, usize); 24],
    pub sub_mask: Vec<bool>,
    pub interharm_mask: Vec<bool>,
    pub valid_f_mask: Vec<bool>,
    pub flat_b0: usize,
    pub flat_b1: usize,
    pub s_win: usize,
    pub s_window: Vec<f32>,
    pub s_band_ranges: [(usize, usize); 9],
    pub e_win: usize,
    pub vib_lo_bin: usize,
    pub vib_hi_bin: usize,
    pub fft_main: Arc<dyn RealToComplex<f32>>,
    pub fft_short: Arc<dyn RealToComplex<f32>>,
    pub t_win: Vec<f32>,
    pub t_k0: usize,
    pub t_k1: usize,
    pub fft_tick_flux: Arc<dyn RealToComplex<f32>>,
}

static FEAT_MASK_CACHE: Lazy<Mutex<HashMap<(u32, usize, i32), Arc<FeatureMasks>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

fn get_feature_masks(sr: u32, win_len: usize, midi_pitch: i32) -> Arc<FeatureMasks> {
    let key = (sr, win_len, midi_pitch);
    {
        let cache = FEAT_MASK_CACHE.lock().unwrap();
        if let Some(m) = cache.get(&key) {
            return Arc::clone(m);
        }
    }

    let window = hanning_window(win_len);
    let n_bins = win_len / 2 + 1;
    let df = sr as f64 / win_len as f64;
    let freqs: Vec<f32> = (0..n_bins).map(|i| (i as f64 * df) as f32).collect();
    let f0 = midi_pitch_to_hz(midi_pitch);

    let mut harm_bin_ranges = [None; 16];
    let mut in_harmonic_bins = vec![false; n_bins];
    let max_h_nyq = ((sr as f64 * 0.46) / f0.max(20.0)).floor() as usize;
    let max_h = max_h_nyq.min(64);
    let bw_floor = (f0 * 0.42).min((1.5 * df).max(38.0));

    for h in 1..=max_h {
        let fh = (h as f64) * f0;
        let bw = bw_floor.max(fh * 0.045);
        let lo = fh - bw;
        let hi = fh + bw;
        let mut first = None;
        let mut last = 0usize;
        for (b, &fr) in freqs.iter().enumerate() {
            let f64_fr = fr as f64;
            if f64_fr >= lo && f64_fr <= hi {
                in_harmonic_bins[b] = true;
                if first.is_none() {
                    first = Some(b);
                }
                last = b;
            }
        }
        if h <= 16 {
            if let Some(f_b) = first {
                harm_bin_ranges[h - 1] = Some((f_b, last));
            }
        }
    }

    let mut harm_weights = [0.0f32; 16];
    let mut sum_hw = 0.0f32;
    for i in 0..16 {
        let w = 1.0 / ((i + 1) as f32).sqrt();
        harm_weights[i] = w;
        sum_hw += w;
    }
    let mean_hw = sum_hw / 16.0;
    for w in &mut harm_weights {
        *w /= mean_hw;
    }

    let mut erb_bin_ranges = [(0usize, 0usize); 24];
    for b_i in 0..24 {
        let f_lo = ERB_BAND_EDGES[b_i];
        let f_hi = ERB_BAND_EDGES[b_i + 1];
        let mut start = n_bins;
        let mut end = 0usize;
        for (b, &fr) in freqs.iter().enumerate() {
            let f64_fr = fr as f64;
            if f64_fr >= f_lo && f64_fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        erb_bin_ranges[b_i] = if start < end { (start, end) } else { (0, 0) };
    }

    let sr_scale = (sr as f64 / 22050.0).max(0.25);
    let s_min = (128.0 * sr_scale).round() as usize;
    let s_max = next_5_smooth_even((640.0 * sr_scale).round() as usize);
    let s_win_raw = ((2.5 * sr as f64 / f0.max(65.0)).round() as usize).max(s_min);
    let s_win = next_5_smooth_even(s_win_raw).min(s_max);
    let s_window = hanning_window(s_win);
    let s_nbins = s_win / 2 + 1;
    let s_df = sr as f64 / s_win as f64;
    let mut s_band_ranges = [(0usize, 0usize); 9];
    for b_i in 0..9 {
        let f_lo = SHORT_BAND_EDGES[b_i];
        let f_hi = SHORT_BAND_EDGES[b_i + 1];
        let mut start = s_nbins;
        let mut end = 0usize;
        for b in 0..s_nbins {
            let fr = b as f64 * s_df;
            if fr >= f_lo && fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        s_band_ranges[b_i] = if start < end { (start, end) } else { (0, 0) };
    }

    let e_min = (64.0 * sr_scale).round() as usize;
    let e_max = (320.0 * sr_scale).round() as usize;
    let e_win = ((1.2 * sr as f64 / f0.max(65.0)).round() as usize).clamp(e_min, e_max);

    let (vib_lo_bin, vib_hi_bin) = if f0 >= 55.0 {
        let mut vib_h = 1usize;
        for &h_cand in &[3usize, 2, 4, 5, 6, 7, 8, 1] {
            let fh = (h_cand as f64) * f0;
            if (350.0..=4500.0).contains(&fh) {
                vib_h = h_cand;
                break;
            }
        }
        let vib_f_target = (vib_h as f64) * f0;
        let half_bw = (vib_f_target * 0.055).min(f0 * 0.42);
        let lo = (((vib_f_target - half_bw) * (win_len as f64) / (sr as f64)).floor() as usize).max(1);
        let hi = (((vib_f_target + half_bw) * (win_len as f64) / (sr as f64)).ceil() as usize)
            .min(n_bins.saturating_sub(2));
        (lo, hi)
    } else {
        (0, 0)
    };

    let sub_mask: Vec<bool> = if f0 >= 140.0 {
        freqs
            .iter()
            .map(|&fr| (fr as f64) >= 25.0 && (fr as f64) < f0 * 0.65)
            .collect()
    } else {
        vec![false; n_bins]
    };

    let hi_f_cap = ((sr as f64) * 0.45).min(22050.0 * 0.45);
    let interharm_mask: Vec<bool> = if f0 >= 3.5 * df {
        let lo_f = (f0 * 0.72).max(220.0);
        freqs
            .iter()
            .enumerate()
            .map(|(b, &fr)| (fr as f64) >= lo_f && (fr as f64) <= hi_f_cap && !in_harmonic_bins[b])
            .collect()
    } else {
        vec![false; n_bins]
    };

    let valid_f_mask: Vec<bool> = freqs
        .iter()
        .map(|&fr| (fr as f64) >= f0 * 0.75 && (fr as f64) <= hi_f_cap)
        .collect();

    let flat_hi_hz = 10500.0f64.min((sr as f64) * 0.48);
    let mut flat_b0 = n_bins;
    let mut flat_b1 = 0usize;
    for (b, &fr) in freqs.iter().enumerate() {
        let f64_fr = fr as f64;
        if f64_fr >= 50.0 && f64_fr <= flat_hi_hz {
            if b < flat_b0 {
                flat_b0 = b;
            }
            flat_b1 = b + 1;
        }
    }
    if flat_b0 >= flat_b1 {
        flat_b0 = 0;
        flat_b1 = 0;
    }

    let mut planner = RealFftPlanner::<f32>::new();
    let fft_main = planner.plan_fft_forward(win_len);
    let fft_short = planner.plan_fft_forward(s_win);

    let t_hop = (win_len / 2).max(1);
    let t_fft = if t_hop <= 2048 {
        (t_hop * 2).max(1024).next_power_of_two().min(2048)
    } else {
        t_hop.next_power_of_two()
    };
    let t_win = hanning_window(t_hop);
    let df_t = sr as f64 / t_fft as f64;
    let max_half = (t_fft / 2).saturating_sub(1);
    let t_k0 = ((50.0 / df_t).ceil() as usize).clamp(1, max_half);
    let t_k1 = ((6000.0 / df_t).floor() as usize).clamp(t_k0, max_half);
    let fft_tick_flux = planner.plan_fft_forward(t_fft);

    let val = Arc::new(FeatureMasks {
        window,
        freqs,
        f0,
        harm_bin_ranges,
        harm_weights,
        erb_bin_ranges,
        sub_mask,
        interharm_mask,
        valid_f_mask,
        flat_b0,
        flat_b1,
        s_win,
        s_window,
        s_band_ranges,
        e_win,
        vib_lo_bin,
        vib_hi_bin,
        fft_main,
        fft_short,
        t_win,
        t_k0,
        t_k1,
        fft_tick_flux,
    });

    let mut cache = FEAT_MASK_CACHE.lock().unwrap();
    if cache.len() > 2048 {
        cache.clear();
    }
    cache.insert(key, Arc::clone(&val));
    val
}

fn percentile_active(vals: &[f32], pct_num: usize, pct_den: usize, min_frac_of_max: f32) -> f32 {
    let max_v = vals.iter().copied().fold(0.0f32, f32::max);
    if max_v <= 0.0 {
        return 0.0;
    }
    let thresh = max_v * min_frac_of_max;
    let mut active: Vec<f32> = vals.iter().copied().filter(|&v| v >= thresh).collect();
    if active.len() < 2 {
        return max_v;
    }
    active.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let idx = ((active.len() - 1) * pct_num) / pct_den;
    active[idx]
}

#[derive(Clone, Debug)]
pub struct AudioFeatures {
    pub rms: Vec<f32>,
    pub rms_db: Vec<f32>,
    pub raw_rms: f32,
    pub raw_peak: f32,
    pub env_peak: f32,
    pub rise_frame: usize,
    pub onset_rms_fine: Vec<f32>,
    pub onset_rise_ms: f32,
    pub onset_spec_fine: Vec<f32>,
    pub n_sframes: usize,
    pub onset_flux_seq: Vec<f32>,
    pub onset_post_flux_rms: f32,
    pub onset_post_flux_peak: f32,
    pub sust_early_rms: f32,
    pub sust_late_rms: f32,
    pub rel_rms: f32,
    pub rel_late_rms: f32,
    pub att_erb_seq: Vec<f32>,
    pub att_slice_len: usize,
    pub att_harm: [f32; 16],
    pub early_harm: [f32; 16],
    pub sust_harm_early: [f32; 16],
    pub sust_harm_late: [f32; 16],
    pub sust_harm_flicker: [f32; 16],
    pub rel_harm: [f32; 16],
    pub att_erb: [f32; 24],
    pub sust_erb: [f32; 24],
    pub sust_erb_early: [f32; 24],
    pub sust_erb_late: [f32; 24],
    pub rel_erb: [f32; 24],
    pub erb_grid_16x24: [f32; 16 * 24],
    pub spec_roughness: f32,
    pub amp_roughness: f32,
    pub am_mod_fast: f32,
    pub fine_am_ring: f32,
    pub tick_spec_flux: f32,
    pub sust_vib_cents: f32,
    pub max_win_vib_cents: f32,
    pub late_vib_cents: f32,
    pub fast_vib_cents: f32,
    pub vib_rate_hz: f32,
    pub p95_pitch_dev_cents: f32,
    pub sub_rumble: f32,
    pub interharm_ratio: f32,
    pub early_flatness: f32,
    pub sust_flatness: f32,
    pub early_crest: f32,
    pub sust_crest: f32,
    pub early_acf: f32,
    pub sust_acf: f32,
    pub att_centroid: f32,
    pub early_centroid: f32,
    pub sust_centroid: f32,
    pub centroid_drop: f32,
    pub early_decay_curve: [f32; 15],
    pub early_decay_len: usize,
    pub max_interior_spike: f32,
    pub max_interior_step: f32,
    pub mean_interior_step: f32,
    pub max_interior_spec_jump: f32,
    pub max_interior_hf_erb_burst: f32,
    pub max_interior_full_erb_burst: f32,
    pub max_interior_up_erb_jump: f32,
    pub max_interior_hf_burst: f32,
    pub max_interior_sample_click: f32,
    pub max_interior_dc_thump: f32,
    pub max_interior_erb_notch: f32,
    pub chroma_vec: [f32; 12],
    pub sust_fine_spec: [f32; 48],
    pub tonal_pitch_st: f32,
    pub tonal_strength: f32,
    pub early_pitch_dev_st: f32,
    pub gate_frames: usize,
    pub n_frames: usize,
}

pub fn compute_audio_features(
    wav: &[f32],
    sr: u32,
    midi_pitch: i32,
    gate_sec: Option<f64>,
    env_peak: f32,
) -> AudioFeatures {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_frames = if wav.len() >= win_len {
        (wav.len() - win_len) / hop + 1
    } else {
        1
    };
    let masks = get_feature_masks(sr, win_len, midi_pitch);
    let n_bins = win_len / 2 + 1;

    let req_len = (n_frames - 1) * hop + win_len;
    let mut wav_pad;
    let w_slice: &[f32] = if wav.len() < req_len {
        wav_pad = Vec::with_capacity(req_len);
        wav_pad.extend_from_slice(wav);
        wav_pad.resize(req_len, 0.0);
        &wav_pad
    } else {
        wav
    };

    let mut rms_env = vec![0.0f32; n_frames];
    let mut spec_mat = vec![0.0f32; n_frames * n_bins];
    let mut spec_pow = vec![0.0f32; n_frames * n_bins];

    let mut in_buf = masks.fft_main.make_input_vec();
    let mut out_buf = masks.fft_main.make_output_vec();
    let mut scratch = masks.fft_main.make_scratch_vec();

    for f in 0..n_frames {
        let s0 = f * hop;
        let frame = &w_slice[s0..s0 + win_len];
        let mut sum_sq = 0.0f32;
        for i in 0..win_len {
            let v = frame[i];
            sum_sq += v * v;
            in_buf[i] = v * masks.window[i];
        }
        rms_env[f] = (sum_sq / (win_len as f32) + 1e-8).sqrt();
        let _ = masks.fft_main.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);
        let row_off = f * n_bins;
        for b in 0..n_bins {
            let c = out_buf[b];
            let p = c.re * c.re + c.im * c.im;
            spec_pow[row_off + b] = p;
            spec_mat[row_off + b] = p.sqrt();
        }
    }

    let mut gate_f = match gate_sec {
        Some(gs) => (gs * PAL_FPS).round() as usize,
        None => n_frames.saturating_sub(12).max(4),
    };
    gate_f = if n_frames > 4 {
        gate_f.clamp(2, n_frames - 2)
    } else {
        gate_f.clamp(1, n_frames)
    };

    let max_rms = rms_env.iter().copied().fold(0.0f32, f32::max);
    let p95_rms = percentile_active(&rms_env, 95, 100, 0.05)
        .max(max_rms * 0.25)
        .max(1e-6);
    let norm_rms: Vec<f32> = rms_env.iter().map(|&r| r / (p95_rms + 1e-6)).collect();
    let mut last_aud_f = 0usize;
    for f in (0..n_frames).rev() {
        if norm_rms[f] >= 0.04 {
            last_aud_f = f + 1;
            break;
        }
    }

    let rise_frame = norm_rms[..gate_f]
        .iter()
        .position(|&v| v >= 0.80)
        .or_else(|| norm_rms.iter().position(|&v| v >= 0.80))
        .unwrap_or(1);

    let att_end = (rise_frame + 1).max(3).min(gate_f).max(1);
    let early_end = (att_end + 6).min(gate_f).max(att_end);
    let sust_start = if gate_f > 1 {
        early_end.max(2).min(gate_f - 1)
    } else {
        0
    };
    let sust_mid = (sust_start + ((gate_f.saturating_sub(sust_start)) / 2).max(1)).min(gate_f);
    let rel_mid = (gate_f + 9).min(n_frames);
    let rel_end = (gate_f + 12).min(n_frames);

    // 1. Harmonic partials H1..H16 (+ raw harmonic prominence for H1..H5 pitch tracking)
    let pitch_s0 = ((0.06 * PAL_FPS).round() as usize)
        .max(2)
        .min(n_frames.saturating_sub(1));
    let mut h_raw_sum = [0.0f64; 5];
    let mut norm_harm_mat = vec![[0.0f32; 16]; n_frames];
    for f in 0..n_frames {
        let row = &spec_mat[f * n_bins..(f + 1) * n_bins];
        let mut h_row = [0.0f32; 16];
        let mut sum_sq = 0.0f32;
        let track_prom = f >= pitch_s0 && norm_rms[f] >= 0.04;
        for h_idx in 0..16 {
            if let Some((b0, b1)) = masks.harm_bin_ranges[h_idx] {
                let mut mx = 0.0f32;
                for b in b0..=b1 {
                    if row[b] > mx {
                        mx = row[b];
                    }
                }
                h_row[h_idx] = mx;
                sum_sq += mx * mx;
                if track_prom && h_idx < 5 {
                    h_raw_sum[h_idx] += mx as f64;
                }
            }
        }
        let h_ref = sum_sq.sqrt().max(1e-4);
        for h_idx in 0..16 {
            norm_harm_mat[f][h_idx] = ((h_row[h_idx] / h_ref) * 6.0).ln_1p() * masks.harm_weights[h_idx];
        }
    }

    let mean_harm = |s: usize, e: usize| -> [f32; 16] {
        let mut acc = [0.0f32; 16];
        if e <= s {
            return acc;
        }
        let cnt = (e - s) as f32;
        for f in s..e {
            for i in 0..16 {
                acc[i] += norm_harm_mat[f][i];
            }
        }
        for i in 0..16 {
            acc[i] /= cnt;
        }
        acc
    };

    let att_harm = mean_harm(0, att_end);
    let early_harm = if early_end > att_end {
        mean_harm(att_end, early_end)
    } else {
        att_harm
    };
    let (sust_s0, sust_s1) = if gate_f > sust_start {
        (sust_start, gate_f)
    } else {
        (0, gate_f)
    };
    let sust_harm_early = if sust_mid > sust_start {
        mean_harm(sust_start, sust_mid)
    } else {
        mean_harm(sust_s0, sust_s1)
    };
    let sust_harm_late = if gate_f > sust_mid {
        mean_harm(sust_mid, gate_f)
    } else {
        sust_harm_early
    };
    let mut sust_harm_flicker = [0.0f32; 16];
    if sust_s1 > sust_s0 + 1 {
        let m = mean_harm(sust_s0, sust_s1);
        let cnt = (sust_s1 - sust_s0) as f32;
        for f in sust_s0..sust_s1 {
            for i in 0..16 {
                let d = norm_harm_mat[f][i] - m[i];
                sust_harm_flicker[i] += d * d;
            }
        }
        for i in 0..16 {
            sust_harm_flicker[i] = (sust_harm_flicker[i] / cnt).sqrt();
        }
    }
    let rel_harm = if rel_end > gate_f {
        mean_harm(gate_f, rel_end)
    } else {
        norm_harm_mat[n_frames - 1]
    };

    // 2. 24-Band ERB Power Spectrum
    let mut norm_erb_mat = vec![[0.0f32; 24]; n_frames];
    for f in 0..n_frames {
        let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
        let mut erb_row = [0.0f32; 24];
        let mut max_p = 1e-8f32;
        for b_i in 0..24 {
            let (b0, b1) = masks.erb_bin_ranges[b_i];
            let mut s = 0.0f32;
            for b in b0..b1 {
                s += row[b];
            }
            erb_row[b_i] = s;
            if s > max_p {
                max_p = s;
            }
        }
        for b_i in 0..24 {
            let ratio = (erb_row[b_i] / max_p).max(1e-6);
            let db = (10.0 * ratio.log10()).clamp(-60.0, 0.0);
            norm_erb_mat[f][b_i] = db / 60.0 + 1.0;
        }
    }

    let att_slice_len = (att_end + 4).max(8).min(n_frames);
    let mut att_erb_seq = Vec::with_capacity(att_slice_len * 24);
    for f in 0..att_slice_len {
        att_erb_seq.extend_from_slice(&norm_erb_mat[f]);
    }
    let mean_erb = |s: usize, e: usize| -> [f32; 24] {
        let mut acc = [0.0f32; 24];
        if e <= s {
            return acc;
        }
        let cnt = (e - s) as f32;
        for f in s..e {
            for i in 0..24 {
                acc[i] += norm_erb_mat[f][i];
            }
        }
        for i in 0..24 {
            acc[i] /= cnt;
        }
        acc
    };
    let att_erb = mean_erb(0, att_end);
    let sust_erb_early = if sust_mid > sust_start {
        mean_erb(sust_start, sust_mid)
    } else {
        mean_erb(sust_s0, sust_s1)
    };
    let sust_erb_late = if gate_f > sust_mid {
        mean_erb(sust_mid, gate_f)
    } else {
        sust_erb_early
    };
    let sust_erb = mean_erb(sust_s0, sust_s1);
    let rel_erb = if rel_end > gate_f {
        mean_erb(gate_f, rel_end)
    } else {
        sust_erb_late
    };

    let mut erb_grid_16x24 = [0.0f32; 16 * 24];
    let grid_frames = rel_end.max(1).min(n_frames);
    for t in 0..16 {
        let f0 = (t * grid_frames) / 16;
        let f1 = (((t + 1) * grid_frames) / 16).max(f0 + 1).min(grid_frames);
        let cnt = (f1 - f0) as f32;
        let row_off = t * 24;
        for f in f0..f1 {
            for b in 0..24 {
                erb_grid_16x24[row_off + b] += norm_erb_mat[f][b];
            }
        }
        for b in 0..24 {
            erb_grid_16x24[row_off + b] /= cnt;
        }
    }

    // 2b. Pitch-Adaptive Multi-Resolution Onset Analysis
    let gs_val = gate_sec.unwrap_or(0.220);
    let onset_sec_cap = gs_val.min(0.220);
    let rise_sec_cap = gs_val.min(0.95).max(onset_sec_cap);
    let e_hop = ((32.0 * (sr as f64 / 22050.0)).round() as usize).max(8);
    let e_win = masks.e_win;
    let e_len = wav.len().min((onset_sec_cap * sr as f64).round() as usize + e_win).max(e_win + e_hop * 3);
    let n_eframes = ((e_len - e_win) / e_hop + 1).max(4);
    let r_len = wav.len().min((rise_sec_cap * sr as f64).round() as usize + e_win).max(e_len);
    let n_rframes = ((r_len - e_win) / e_hop + 1).max(n_eframes);
    let r_req = (n_rframes - 1) * e_hop + e_win;

    let mut wav_r;
    let r_slice: &[f32] = if wav.len() < r_req {
        wav_r = Vec::with_capacity(r_req);
        let take = wav.len().min(r_len);
        wav_r.extend_from_slice(&wav[..take]);
        wav_r.resize(r_req, 0.0);
        &wav_r
    } else {
        &wav[..r_req]
    };

    let mut e_rms_full = Vec::with_capacity(n_rframes);
    let mut e_rms_max = 0.0f32;
    for i in 0..n_rframes {
        let s0 = i * e_hop;
        let mut sum_sq = 0.0f32;
        for j in 0..e_win {
            let v = r_slice[s0 + j];
            sum_sq += v * v;
        }
        let r = (sum_sq / (e_win as f32) + 1e-9).sqrt();
        if r > e_rms_max {
            e_rms_max = r;
        }
        e_rms_full.push(r);
    }
    let glob_rms_peak = max_rms.max(e_rms_max).max(1e-6);
    let onset_rms_fine: Vec<f32> = e_rms_full[..n_eframes].iter().map(|&r| r / glob_rms_peak).collect();

    // Fine sub-frame AM ringing energy (12..42 Hz) on 1.45 ms RMS (avoids 40 ms window smearing)
    let mut fine_am_ring = 0.0f32;
    if e_rms_full.len() >= 32 {
        let e_fps = sr as f32 / e_hop as f32;
        let skip_att = (e_rms_full.len() / 8).min((0.04 * e_fps) as usize);
        let sl = &e_rms_full[skip_att..];
        let n_sl = sl.len();
        if n_sl >= 24 {
            let n_f = n_sl as f64;
            let mean_t = 0.5 * (n_f - 1.0);
            let mean_y = sl.iter().map(|&v| (v / glob_rms_peak) as f64).sum::<f64>() / n_f;
            let (mut num, mut den) = (0.0f64, 0.0f64);
            for (i, &v) in sl.iter().enumerate() {
                let dt = (i as f64) - mean_t;
                num += dt * (((v / glob_rms_peak) as f64) - mean_y);
                den += dt * dt;
            }
            let slope = if den > 1e-12 { num / den } else { 0.0 };
            let intercept = mean_y - slope * mean_t;
            let f_win = get_tls_hanning(n_sl);
            let fft_f = get_tls_real_fft(n_sl);
            let mut f_in = fft_f.make_input_vec();
            let mut f_out = fft_f.make_output_vec();
            let mut f_scr = fft_f.make_scratch_vec();
            for i in 0..n_sl {
                let y = (sl[i] / glob_rms_peak) as f64;
                f_in[i] = ((y - (intercept + slope * (i as f64))) as f32) * f_win[i];
            }
            let _ = fft_f.process_with_scratch(&mut f_in, &mut f_out, &mut f_scr);
            let f_df = e_fps / n_sl as f32;
            let mut sum_r2 = 0.0f32;
            for (b, c) in f_out.iter().enumerate() {
                let rf = b as f32 * f_df;
                if (12.0..=42.0).contains(&rf) {
                    sum_r2 += c.re * c.re + c.im * c.im;
                }
            }
            fine_am_ring = ((sum_r2 * 2.0).sqrt() / ((n_sl as f32) * 0.612).max(1.0)).min(1.0);
        }
    }

    let early_cap = gs_val.min(0.250);
    let early_win_n = ((early_cap * sr as f64 / e_hop as f64).round() as usize)
        .max(4)
        .min(e_rms_full.len());
    let early_peak = e_rms_full[..early_win_n].iter().copied().fold(1e-6f32, f32::max);
    let early_rms: Vec<f32> = e_rms_full[..early_win_n].iter().map(|&r| r / early_peak).collect();
    let init_energy = early_rms[..early_rms.len().min(4)].iter().copied().fold(0.0f32, f32::max);
    let hi_thresh = if init_energy >= 0.20 { 0.50f32 } else { 0.75f32 };
    let ms_per_ehop = 1000.0 * (e_hop as f32) / (sr as f32);
    let t10_ms = early_rms.iter().position(|&v| v >= 0.10).map_or(0.0, |i| i as f32 * ms_per_ehop);
    let thi_ms = early_rms
        .iter()
        .position(|&v| v >= hi_thresh)
        .map_or(early_win_n as f32 * ms_per_ehop, |i| i as f32 * ms_per_ehop);
    let mut onset_rise_ms = (thi_ms - t10_ms).max(0.0);
    if init_energy >= 0.20 && onset_rise_ms > 8.0 {
        onset_rise_ms = onset_rise_ms.min(3.0 + (1.0 - init_energy.min(1.0)) * 6.0);
    }

    let s_hop = ((64.0 * (sr as f64 / 22050.0)).round() as usize).max(16);
    let s_win = masks.s_win;
    let _s_nbins = s_win / 2 + 1;
    let onset_samp_len = wav
        .len()
        .min((onset_sec_cap * sr as f64).round() as usize + s_win)
        .max(s_win + s_hop * 3);
    let n_sframes = ((onset_samp_len - s_win) / s_hop + 1).max(4);
    let r_s_len = wav
        .len()
        .min((rise_sec_cap * sr as f64).round() as usize + s_win)
        .max(onset_samp_len);
    let n_rsframes = ((r_s_len - s_win) / s_hop + 1).max(n_sframes);
    let rs_req = (n_rsframes - 1) * s_hop + s_win;

    let mut wav_rs;
    let rs_slice: &[f32] = if wav.len() < rs_req {
        wav_rs = Vec::with_capacity(rs_req);
        let take = wav.len().min(r_s_len);
        wav_rs.extend_from_slice(&wav[..take]);
        wav_rs.resize(rs_req, 0.0);
        &wav_rs
    } else {
        &wav[..rs_req]
    };

    let mut s_in = masks.fft_short.make_input_vec();
    let mut s_out = masks.fft_short.make_output_vec();
    let mut s_scratch = masks.fft_short.make_scratch_vec();

    let mut rs_band_pow = vec![[0.0f32; 9]; n_rsframes];
    let mut s_glob_ref = 1e-8f32;
    for f in 0..n_rsframes {
        let s0 = f * s_hop;
        for i in 0..s_win {
            s_in[i] = rs_slice[s0 + i] * masks.s_window[i];
        }
        let _ = masks.fft_short.process_with_scratch(&mut s_in, &mut s_out, &mut s_scratch);
        for b_i in 0..9 {
            let (b0, b1) = masks.s_band_ranges[b_i];
            let mut sum_p = 0.0f32;
            for b in b0..b1 {
                let c = s_out[b];
                sum_p += c.re * c.re + c.im * c.im;
            }
            rs_band_pow[f][b_i] = sum_p;
            if sum_p > s_glob_ref {
                s_glob_ref = sum_p;
            }
        }
    }

    let mut onset_spec_fine = Vec::with_capacity(n_sframes * 9);
    let mut s_frame_max = Vec::with_capacity(n_sframes);
    let mut s_shape_db = Vec::with_capacity(n_sframes);
    let mut max_s_frame_max = 0.0f32;
    for f in 0..n_sframes {
        let mut f_mx = 0.0f32;
        for b_i in 0..9 {
            let v = rs_band_pow[f][b_i];
            if v > f_mx {
                f_mx = v;
            }
            let db = (10.0 * (v / s_glob_ref).max(1e-6).log10()).clamp(-50.0, 0.0);
            onset_spec_fine.push(db / 50.0 + 1.0);
        }
        if f_mx > max_s_frame_max {
            max_s_frame_max = f_mx;
        }
        s_frame_max.push(f_mx);
        let denom = f_mx.max(1e-8);
        let mut row_db = [0.0f32; 9];
        for b_i in 0..9 {
            let db = (10.0 * (rs_band_pow[f][b_i] / denom).max(1e-6).log10()).clamp(-50.0, 0.0);
            row_db[b_i] = db / 50.0 + 1.0;
        }
        s_shape_db.push(row_db);
    }

    let s_thresh = max_s_frame_max * 0.02;
    let mut onset_flux_seq = Vec::with_capacity(n_sframes.saturating_sub(1));
    let mut active_flux_sq_sum = 0.0f32;
    let mut active_flux_cnt = 0usize;
    let mut onset_post_flux_peak = 0.0f32;
    for f in 0..n_sframes.saturating_sub(1) {
        let mut sum_w = 0.0f32;
        for b_i in 0..9 {
            let d = s_shape_db[f + 1][b_i] - s_shape_db[f][b_i];
            sum_w += d * d * ERB_CONSTS.short_weights[b_i];
        }
        let flux_raw = (sum_w + 1e-9).sqrt();
        let valid = s_frame_max[f] >= s_thresh && s_frame_max[f + 1] >= s_thresh;
        if valid {
            onset_flux_seq.push(flux_raw);
            active_flux_sq_sum += flux_raw * flux_raw;
            active_flux_cnt += 1;
            if flux_raw > onset_post_flux_peak {
                onset_post_flux_peak = flux_raw;
            }
        } else {
            onset_flux_seq.push(0.0);
        }
    }
    let onset_post_flux_rms = if active_flux_cnt > 0 {
        (active_flux_sq_sum / active_flux_cnt as f32).sqrt()
    } else {
        0.0
    };

    // 3. Roughness
    let rough_s0 = 1usize.min(gate_f.saturating_sub(2));
    let (r_s0, r_s1) = if gate_f > rough_s0 + 1 {
        (rough_s0, gate_f)
    } else {
        (0, gate_f)
    };
    let mut spec_roughness = 0.0f32;
    if r_s1 > r_s0 + 2 {
        let mut sum_d = 0.0f32;
        let mut max_d = 0.0f32;
        let mut cnt_d = 0usize;
        for f in r_s0..(r_s1 - 1) {
            if norm_rms[f] >= 0.03 && norm_rms[f + 1] >= 0.03 {
                let mut s = 0.0f32;
                for b_i in 0..24 {
                    let d = norm_erb_mat[f + 1][b_i] - norm_erb_mat[f][b_i];
                    s += d * d * ERB_CONSTS.error_weights[b_i];
                }
                let sd = s.sqrt();
                sum_d += sd;
                if sd > max_d {
                    max_d = sd;
                }
                cnt_d += 1;
            }
        }
        if cnt_d > 0 {
            spec_roughness = (sum_d / cnt_d as f32) + 0.65 * max_d;
        }
    }

    let amp_roughness = if r_s1 > r_s0 + 2 {
        let diffs: Vec<f32> = (r_s0..(r_s1 - 1)).map(|f| norm_rms[f + 1] - norm_rms[f]).collect();
        let mean_d = diffs.iter().sum::<f32>() / diffs.len() as f32;
        let var = diffs.iter().map(|&d| (d - mean_d) * (d - mean_d)).sum::<f32>() / diffs.len() as f32;
        var.sqrt()
    } else {
        0.0
    };

    // Fast AM-Tremolo / PWM-Flutter (8.0..=25.0 Hz) via linearly-detrended sustain+release envelope FFT
    let mut am_mod_fast = 0.0f32;
    if last_aud_f >= sust_s0 + 8 {
        let env_sl = &norm_rms[sust_s0..last_aud_f];
        let n_am = env_sl.len();
        let n_f = n_am as f64;
        let mean_t = 0.5 * (n_f - 1.0);
        let mean_y = env_sl.iter().map(|&v| v as f64).sum::<f64>() / n_f;
        let mut num = 0.0f64;
        let mut den = 0.0f64;
        for (i, &y) in env_sl.iter().enumerate() {
            let dt = (i as f64) - mean_t;
            num += dt * ((y as f64) - mean_y);
            den += dt * dt;
        }
        let slope = if den > 1e-12 { num / den } else { 0.0 };
        let intercept = mean_y - slope * mean_t;
        let am_win = get_tls_hanning(n_am);
        let fft_am = get_tls_real_fft(n_am);
        let mut a_in = fft_am.make_input_vec();
        let mut a_out = fft_am.make_output_vec();
        let mut a_scr = fft_am.make_scratch_vec();
        for i in 0..n_am {
            let detrended = (env_sl[i] as f64 - (intercept + slope * (i as f64))) as f32;
            a_in[i] = detrended * am_win[i];
        }
        let _ = fft_am.process_with_scratch(&mut a_in, &mut a_out, &mut a_scr);
        let a_df = PAL_FPS as f32 / n_am as f32;
        let mut sum_a2 = 0.0f32;
        for (b, c) in a_out.iter().enumerate() {
            let af = b as f32 * a_df;
            if (8.0..=25.0).contains(&af) {
                sum_a2 += c.re * c.re + c.im * c.im;
            }
        }
        am_mod_fast = ((sum_a2 * 2.0).sqrt() / ((n_am as f32) * 0.612).max(1.0)).min(1.0);
    }

    // 3b. Direct Vibrato Depth (1.8..=9.0 Hz), Fast-FM Gargle (9.0..=24.0 Hz), Rate & Pitch Stability (incl. release tails & short notes)
    let vib_s0 = (att_end + 2).max(pitch_s0);
    let mut sust_vib_cents = 0.0f32;
    let mut max_win_vib_cents = 0.0f32;
    let mut late_vib_cents = 0.0f32;
    let mut fast_vib_cents = 0.0f32;
    let mut vib_rate_hz = 0.0f32;
    let mut p95_pitch_dev_cents = 0.0f32;

    let measure_vib_bands = |cents_sl: &[f32]| -> (f32, f32, f32) {
        let len = cents_sl.len();
        if len < 6 {
            return (0.0, 0.0, 0.0);
        }
        let mean_c = cents_sl.iter().sum::<f32>() / len as f32;
        let c_win = get_tls_hanning(len);
        let fft_v = get_tls_real_fft(len);
        let mut v_in = fft_v.make_input_vec();
        let mut v_out = fft_v.make_output_vec();
        let mut v_scr = fft_v.make_scratch_vec();
        for i in 0..len {
            v_in[i] = (cents_sl[i] - mean_c) * c_win[i];
        }
        let _ = fft_v.process_with_scratch(&mut v_in, &mut v_out, &mut v_scr);
        let c_df = PAL_FPS as f32 / len as f32;
        let mut sum_slow2 = 0.0f32;
        let mut sum_fast2 = 0.0f32;
        let mut weighted_f = 0.0f32;
        let mut sum_all2 = 0.0f32;
        for (b, c) in v_out.iter().enumerate() {
            let cf = b as f32 * c_df;
            let p2 = c.re * c.re + c.im * c.im;
            if (1.8..=9.0).contains(&cf) {
                sum_slow2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            } else if cf > 9.0 && cf <= 24.0 {
                sum_fast2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            }
        }
        let norm_d = ((len as f32) * 0.612).max(1.0);
        let slow_c = ((sum_slow2 * 2.0).sqrt() / norm_d).min(60.0);
        let fast_c = ((sum_fast2 * 2.0).sqrt() / norm_d).min(60.0);
        let tot_c = ((sum_all2 * 2.0).sqrt() / norm_d).min(60.0);
        let rate = if tot_c >= 4.0 && sum_all2 > 1e-12 {
            weighted_f / sum_all2
        } else {
            0.0
        };
        (slow_c, fast_c, rate)
    };

    if n_frames >= pitch_s0 + 6 && masks.vib_hi_bin > masks.vib_lo_bin + 1 {
        // Use a 2-3 tick (40-60 ms) pitch-adaptive Hann window so adjacent low-pitch harmonics
        // (e.g. C2 = 65 Hz) never smear across each other while 2-20 Hz FM/vibrato still resolves cleanly.
        let v_win = ((3.2 * sr as f64 / masks.f0.max(40.0)).round() as usize).clamp(hop * 2, hop * 3);
        let v_fft_len = next_5_smooth_even((v_win * 2).max(2048));
        let df_v = sr as f64 / v_fft_len as f64;
        // Select the lowest harmonic in 190..=3600 Hz with >= 25% of the strongest harmonic's
        // energy (so missing fundamentals skip to H2/H3/H4 cleanly, while lower partials aren't
        // abandoned for noisy/beating upper modes in bells/chimes).
        let mut best_h_raw = 0.0f64;
        for h_cand in 1usize..=5 {
            let fh = (h_cand as f64) * masks.f0;
            if (190.0..=3600.0).contains(&fh) && masks.harm_bin_ranges[h_cand - 1].is_some() {
                let v = h_raw_sum[h_cand - 1];
                if v > best_h_raw {
                    best_h_raw = v;
                }
            }
        }
        let mut v_target_h = 0usize;
        if best_h_raw > 0.0 {
            let thresh = best_h_raw * 0.25;
            for h_cand in 1usize..=5 {
                let fh = (h_cand as f64) * masks.f0;
                if (190.0..=3600.0).contains(&fh)
                    && masks.harm_bin_ranges[h_cand - 1].is_some()
                    && h_raw_sum[h_cand - 1] >= thresh
                {
                    v_target_h = h_cand;
                    break;
                }
            }
        }
        if v_target_h == 0 {
            v_target_h = 1;
            for &h_cand in &[1usize, 3, 2, 5, 4] {
                let fh = (h_cand as f64) * masks.f0;
                if (190.0..=3600.0).contains(&fh) {
                    v_target_h = h_cand;
                    break;
                }
            }
        }
        let v_center_hz = (v_target_h as f64) * masks.f0;
        let n_vbins = v_fft_len / 2 + 1;
        let v_lo_b = (((v_center_hz * 0.92) / df_v).floor() as usize).max(1);
        let v_hi_b = (((v_center_hz * 1.08) / df_v).ceil() as usize).min(n_vbins.saturating_sub(2));
        let v_hann = get_tls_hanning(v_win);
        let fft_tick = get_tls_real_fft(v_fft_len);
        let mut t_in = fft_tick.make_input_vec();
        let mut t_out = fft_tick.make_output_vec();
        let mut t_scr = fft_tick.make_scratch_vec();

        let mut f_inst: Vec<f32> = Vec::with_capacity(n_frames - pitch_s0);
        let mut frame_idxs: Vec<usize> = Vec::with_capacity(n_frames - pitch_s0);
        let min_pk_scale = 0.12f32 * 0.353553f32 * (v_win as f32);
        if v_hi_b > v_lo_b + 1 {
            for f in pitch_s0..n_frames {
                // Skip near-silent tail frames so random spectral floor noise never creates fake vibrato.
                if norm_rms[f] < 0.04 {
                    continue;
                }
                let s0 = (f * hop).saturating_sub((v_win - hop) / 2);
                if s0 + v_win > wav.len() {
                    break;
                }
                let mut lsq = 0.0f64;
                t_in.fill(0.0);
                for j in 0..v_win {
                    let v = wav[s0 + j];
                    lsq += (v as f64) * (v as f64);
                    t_in[j] = v * v_hann[j];
                }
                let lrms = (lsq / (v_win as f64)).sqrt().max(1e-9) as f32;
                let _ = fft_tick.process_with_scratch(&mut t_in, &mut t_out, &mut t_scr);

                let mut pk_abs = v_lo_b;
                let mut pk_val = -1.0f32;
                let mag_at = |b: usize| -> f32 {
                    let c = t_out[b];
                    (c.re * c.re + c.im * c.im).sqrt()
                };
                for b in v_lo_b..=v_hi_b {
                    let m = mag_at(b);
                    if m > pk_val {
                        pk_val = m;
                        pk_abs = b;
                    }
                }
                // Require an interior sinusoidal peak (>= 12% local RMS amplitude, not wall-clamped)
                // so beating nulls or unrelated boundary partials never synthesize fake pitch jumps.
                let is_interior = pk_abs > v_lo_b
                    && pk_abs < v_hi_b
                    && pk_val > mag_at(pk_abs - 1)
                    && pk_val > mag_at(pk_abs + 1);
                if !is_interior || pk_val < min_pk_scale * lrms {
                    continue;
                }
                let y_m1 = mag_at(pk_abs - 1).max(1e-7).ln();
                let y_0 = pk_val.max(1e-7).ln();
                let y_p1 = mag_at(pk_abs + 1).max(1e-7).ln();
                let denom = y_m1 - 2.0 * y_0 + y_p1;
                let delta = if denom.abs() > 1e-6 {
                    (0.5 * (y_m1 - y_p1) / denom).clamp(-0.5, 0.5)
                } else {
                    0.0
                };
                f_inst.push(((pk_abs as f64 + delta as f64) * df_v) as f32);
                frame_idxs.push(f);
            }
        }
        if f_inst.len() >= 6 {
            let mut sorted_f = f_inst.clone();
            sorted_f.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
            let n_fi = f_inst.len();
            let f_med = if n_fi % 2 == 1 {
                sorted_f[n_fi / 2]
            } else {
                0.5 * (sorted_f[n_fi / 2 - 1] + sorted_f[n_fi / 2])
            };
            if f_med > 50.0 {
                let cents: Vec<f32> = f_inst.iter().map(|&fi| 1200.0 * (fi / f_med).max(1e-3).log2()).collect();
                let mut abs_cents: Vec<f32> = cents.iter().map(|&c| c.abs()).collect();
                abs_cents.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                p95_pitch_dev_cents = abs_cents[((n_fi - 1) * 95) / 100].min(60.0);

                let vib_off = frame_idxs.partition_point(|&f| f < vib_s0);
                let vib_sl = &cents[vib_off..];
                if vib_sl.len() >= 8 {
                    let (sv, fv, rhz) = measure_vib_bands(vib_sl);
                    sust_vib_cents = sv;
                    fast_vib_cents = fv;
                    vib_rate_hz = rhz;
                    let half_off = vib_sl.len() / 2;
                    if vib_sl.len() - half_off >= 6 {
                        late_vib_cents = measure_vib_bands(&vib_sl[half_off..]).0;
                    } else {
                        late_vib_cents = sust_vib_cents;
                    }
                    let win_w = 12usize.min(vib_sl.len());
                    max_win_vib_cents = sust_vib_cents;
                    if vib_sl.len() >= win_w {
                        let mut pos = 0usize;
                        while pos + win_w <= vib_sl.len() {
                            let wv = measure_vib_bands(&vib_sl[pos..pos + win_w]).0;
                            if wv > max_win_vib_cents {
                                max_win_vib_cents = wv;
                            }
                            pos += 2;
                        }
                        if vib_sl.len() > win_w && (vib_sl.len() - win_w) % 2 != 0 {
                            let wv = measure_vib_bands(&vib_sl[vib_sl.len() - win_w..]).0;
                            if wv > max_win_vib_cents {
                                max_win_vib_cents = wv;
                            }
                        }
                    }
                }
            }
        }
    }

    // 4. Sub-Fundamental Rumble & Interharmonic Sideband Ratio (all audible post-attack frames; sustain fallback)
    let has_sub = masks.sub_mask.iter().any(|&v| v);
    let has_inter = masks.interharm_mask.iter().any(|&v| v);
    let mut sub_rumble = 0.0f32;
    let mut interharm_ratio = 0.0f32;
    if (has_sub || has_inter) && n_frames > 0 {
        let mut sum_sub = 0.0f32;
        let mut sum_inter = 0.0f32;
        let mut aud_cnt = 0usize;
        let frame_ratios = |f: usize| -> (f32, f32) {
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let mut tot = 1e-8f32;
            let mut s_sub = 0.0f32;
            let mut s_int = 0.0f32;
            for b in 0..n_bins {
                let p = row[b];
                tot += p;
                if has_sub && masks.sub_mask[b] {
                    s_sub += p;
                }
                if has_inter && masks.interharm_mask[b] {
                    s_int += p;
                }
            }
            (s_sub / tot, s_int / tot)
        };
        let aud_end = last_aud_f.min(n_frames);
        for f in att_end..aud_end {
            if norm_rms[f] >= 0.04 {
                let (sr_f, ir_f) = frame_ratios(f);
                sum_sub += sr_f;
                sum_inter += ir_f;
                aud_cnt += 1;
            }
        }
        if aud_cnt == 0 && sust_s1 > sust_s0 {
            for f in sust_s0..sust_s1 {
                let (sr_f, ir_f) = frame_ratios(f);
                sum_sub += sr_f;
                sum_inter += ir_f;
                aud_cnt += 1;
            }
        }
        if aud_cnt > 0 {
            let cnt = aud_cnt as f32;
            if has_sub {
                sub_rumble = sum_sub / cnt;
            }
            if has_inter {
                interharm_ratio = sum_inter / cnt;
            }
        }
    }

    // 4b. 50..10500 Hz Spectral Flatness & Crest Factor (Early 0..min(gate_f, 7) and Sustain)
    let mut early_flatness = 0.0f32;
    let mut early_crest = 0.0f32;
    let mut sust_flatness = 0.0f32;
    let mut sust_crest = 0.0f32;
    let flat_b0 = masks.flat_b0;
    let flat_b1 = masks.flat_b1;
    if flat_b1 > flat_b0 + 1 {
        let n_flat = (flat_b1 - flat_b0) as f32;
        let inv_nf = 1.0f32 / n_flat;
        let half_log_nf = 0.5f32 * n_flat.ln();
        let early_flat_end = gate_f.min(7);
        let mut early_f_sum = 0.0f32;
        let mut early_c_sum = 0.0f32;
        let mut early_cnt = 0usize;
        let mut sust_f_sum = 0.0f32;
        let mut sust_c_sum = 0.0f32;
        let mut sust_cnt = 0usize;
        for f in 0..gate_f {
            let in_early = f < early_flat_end;
            let in_sust = f >= sust_s0 && f < sust_s1;
            if (!in_early && !in_sust) || norm_rms[f] < 0.05 {
                continue;
            }
            let p_row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let m_row = &spec_mat[f * n_bins..(f + 1) * n_bins];
            let mut sum_m = 0.0f32;
            let mut sum_p = 0.0f32;
            let mut max_m = 0.0f32;
            for b in flat_b0..flat_b1 {
                let mag = m_row[b];
                sum_m += mag;
                sum_p += p_row[b];
                if mag > max_m {
                    max_m = mag;
                }
            }
            let mean_m = sum_m * inv_nf;
            let rms_m = (sum_p * inv_nf).sqrt();
            if mean_m > 1e-9 && rms_m > 1e-9 {
                let m_floor = mean_m * 1e-4;
                let mut sum_log = 0.0f32;
                for b in flat_b0..flat_b1 {
                    sum_log += m_row[b].max(m_floor).ln();
                }
                let flat_f = ((sum_log * inv_nf).exp() / mean_m).clamp(0.0, 1.0);
                let crest_raw = (max_m / rms_m).max(1.0);
                let crest_f = (crest_raw.ln() / half_log_nf).clamp(0.0, 1.0);
                if in_early {
                    early_f_sum += flat_f;
                    early_c_sum += crest_f;
                    early_cnt += 1;
                }
                if in_sust {
                    sust_f_sum += flat_f;
                    sust_c_sum += crest_f;
                    sust_cnt += 1;
                }
            }
        }
        if early_cnt > 0 {
            early_flatness = early_f_sum / early_cnt as f32;
            early_crest = early_c_sum / early_cnt as f32;
        }
        if sust_cnt > 0 {
            sust_flatness = sust_f_sum / sust_cnt as f32;
            sust_crest = sust_c_sum / sust_cnt as f32;
        } else {
            sust_flatness = early_flatness;
            sust_crest = early_crest;
        }
    }

    // 4b-bis. Non-overlapping 1-Tick (20 ms) Spectral Alternation (50..6000 Hz)
    let mut tick_spec_flux = 0.0f32;
    let k_cnt_t = masks.t_k1.saturating_sub(masks.t_k0) + 1;
    if hop <= 2048 && k_cnt_t >= 2 && last_aud_f > att_end + 1 && masks.t_win.len() == hop {
        let mut tf_in = masks.fft_tick_flux.make_input_vec();
        let mut tf_out = masks.fft_tick_flux.make_output_vec();
        let mut tf_scr = masks.fft_tick_flux.make_scratch_vec();
        let mut prev_mag: Vec<f32> = Vec::new();
        let mut cur_mag = vec![0.0f32; k_cnt_t];
        let mut prev_f = usize::MAX;
        let mut sum_d = 0.0f32;
        let mut sum_d2 = 0.0f32;
        let mut cnt_p = 0usize;
        let aud_end = last_aud_f.min(n_frames);
        for f in att_end..aud_end {
            if f == gate_f || norm_rms[f] < 0.12 || f * hop + hop > wav.len() {
                continue;
            }
            tf_in.fill(0.0);
            let base = f * hop;
            for i in 0..hop {
                tf_in[i] = wav[base + i] * masks.t_win[i];
            }
            let _ = masks.fft_tick_flux.process_with_scratch(&mut tf_in, &mut tf_out, &mut tf_scr);
            let mut l2_sq = 0.0f32;
            for ki in 0..k_cnt_t {
                let c = tf_out[masks.t_k0 + ki];
                let m = (c.re * c.re + c.im * c.im).sqrt();
                cur_mag[ki] = m;
                l2_sq += m * m;
            }
            let l2 = l2_sq.sqrt();
            if l2 > 1e-7 {
                let inv = 1.0f32 / l2;
                for m in cur_mag.iter_mut() {
                    *m *= inv;
                }
                if prev_f != usize::MAX && f == prev_f + 1 {
                    let mut d2 = 0.0f32;
                    for ki in 0..k_cnt_t {
                        let d = cur_mag[ki] - prev_mag[ki];
                        d2 += d * d;
                    }
                    sum_d += d2.sqrt();
                    sum_d2 += d2;
                    cnt_p += 1;
                }
                if prev_mag.is_empty() {
                    prev_mag = cur_mag.clone();
                } else {
                    prev_mag.copy_from_slice(&cur_mag);
                }
                prev_f = f;
            } else {
                prev_f = usize::MAX;
            }
        }
        if cnt_p > 0 {
            let c_f = cnt_p as f32;
            tick_spec_flux = 0.4 * (sum_d / c_f) + 0.6 * (sum_d2 / c_f).sqrt();
        }
    }

    // 4c. Time-Domain Pitch Periodicity (Normalized Zero-Mean ACF at T0 = sr / f0)
    let compute_acf_window = |w0: usize, w1: usize| -> f32 {
        if masks.f0 < 40.0 || w1 <= w0 + 64 {
            return 0.0;
        }
        let sl = &wav[w0..w1.min(wav.len())];
        let wlen = sl.len();
        if wlen < 64 {
            return 0.0;
        }
        let mean_x = sl.iter().sum::<f32>() / wlen as f32;
        let mut x = Vec::with_capacity(wlen);
        let mut tot_x2 = 0.0f32;
        for &v in sl {
            let d = v - mean_x;
            tot_x2 += d * d;
            x.push(d);
        }
        if tot_x2 <= 1e-6f32 * wlen as f32 {
            return 0.0;
        }
        let t0 = sr as f64 / masks.f0;
        let l0 = ((t0 * 0.94).round() as usize).max(4);
        let l1 = (t0 * 1.06).round() as usize;
        if l1 <= l0 || l1 + 32 > wlen {
            return 0.0;
        }
        let step = if l1 > l0 + 31 { (l1 - l0 + 30) / 31 } else { 1 };
        let mut best_acf = 0.0f32;
        let mut lag = l0;
        while lag <= l1 {
            let n_p = wlen - lag;
            let mut num = 0.0f32;
            let mut d1 = 0.0f32;
            let mut d2 = 0.0f32;
            for i in 0..n_p {
                let a = x[i];
                let b = x[i + lag];
                num += a * b;
                d1 += a * a;
                d2 += b * b;
            }
            let acf = num / (d1 * d2).sqrt().max(1e-12);
            if acf > best_acf {
                best_acf = acf;
            }
            lag += step;
        }
        best_acf.clamp(0.0, 1.0)
    };

    let acf_gate_s = gate_sec.unwrap_or((gate_f as f64) / PAL_FPS);
    let e_acf_s0 = ((0.020 * sr as f64).round() as usize).min(wav.len());
    let e_acf_s1 = (((acf_gate_s - 0.01).min(0.140).max(0.040) * sr as f64).round() as usize)
        .min(wav.len())
        .min(e_acf_s0 + 6144);
    let early_acf = compute_acf_window(e_acf_s0, e_acf_s1);

    let su_acf_s1 = ((acf_gate_s * sr as f64).round() as usize).min(wav.len());
    let min_su_len = ((0.060 * sr as f64).round() as usize)
        .max((3.0 * sr as f64 / masks.f0.max(40.0)).ceil() as usize + 64);
    let su_acf_s0 = (sust_s0 * hop)
        .min(su_acf_s1.saturating_sub(min_su_len))
        .max(e_acf_s0.min(su_acf_s1));
    let su_acf_s1_cap = su_acf_s1.min(su_acf_s0 + 6144);
    let sust_acf = compute_acf_window(su_acf_s0, su_acf_s1_cap);

    // 5. Pitch-Invariant Spectral Centroid Trajectory
    let mut centroid_oct = vec![0.0f32; n_frames];
    let f0_f32 = masks.f0 as f32;
    let f0_floor = f0_f32 * 0.8;
    for f in 0..n_frames {
        let row = &spec_mat[f * n_bins..(f + 1) * n_bins];
        let mut fe = 1e-7f32;
        let mut wf = 0.0f32;
        for b in 0..n_bins {
            if masks.valid_f_mask[b] {
                let m = row[b];
                fe += m;
                wf += m * masks.freqs[b];
            }
        }
        let chz = wf / fe;
        centroid_oct[f] = (chz.max(f0_floor) / f0_f32).log2();
    }
    let att_centroid = centroid_oct[..att_end].iter().sum::<f32>() / att_end as f32;
    let early_centroid = if early_end > att_end {
        centroid_oct[att_end..early_end].iter().sum::<f32>() / (early_end - att_end) as f32
    } else {
        att_centroid
    };
    let sust_centroid = if gate_f > sust_start {
        let mut num = 0.0f32;
        let mut den = 0.0f32;
        for f in sust_start..gate_f {
            if norm_rms[f] >= 0.03 {
                let w = (norm_rms[f] * norm_rms[f]).max(1e-8);
                num += centroid_oct[f] * w;
                den += w;
            }
        }
        if den > 0.0 {
            num / den
        } else {
            early_centroid
        }
    } else {
        early_centroid
    };
    let centroid_drop = att_centroid - sust_centroid;

    let sust_early_rms = if sust_mid > sust_start {
        norm_rms[sust_start..sust_mid].iter().sum::<f32>() / (sust_mid - sust_start) as f32
    } else {
        norm_rms[n_frames - 1]
    };
    let sust_late_rms = if gate_f > sust_mid {
        norm_rms[sust_mid..gate_f].iter().sum::<f32>() / (gate_f - sust_mid) as f32
    } else {
        sust_early_rms
    };
    let rel_rms = if rel_mid > gate_f {
        norm_rms[gate_f..rel_mid].iter().sum::<f32>() / (rel_mid - gate_f) as f32
    } else {
        0.0
    };
    let rel_late_rms = if n_frames > rel_mid {
        norm_rms[rel_mid..n_frames].iter().sum::<f32>() / (n_frames - rel_mid) as f32
    } else {
        0.0
    };

    let mut early_decay_curve = [0.0f32; 15];
    let early_decay_len = gate_f.min(16).saturating_sub(1).min(15);
    for k in 0..early_decay_len {
        early_decay_curve[k] = norm_rms[1 + k];
    }

    let (raw_rms, raw_peak) = if !wav.is_empty() {
        let mut sum_sq = 0.0f32;
        let mut pk = 0.0f32;
        for &v in wav {
            sum_sq += v * v;
            let av = v.abs();
            if av > pk {
                pk = av;
            }
        }
        ((sum_sq / wav.len() as f32).sqrt(), pk)
    } else {
        (0.0, 0.0)
    };

    // 6. Mid-note & Audible Release Smoothness / Anti-Click Guard (15ms .. last_audible: DC thump, sample peak, ERB flux)
    let hop_20 = (sr / 50).max(1) as usize;
    let gate_s = gate_sec.unwrap_or((gate_f as f64) / PAL_FPS);
    let i0_20 = ((0.015 * sr as f64).round() as usize).min(wav.len());
    let i1_20 = if last_aud_f > 0 {
        ((last_aud_f + 1) * hop).min(wav.len())
    } else {
        0
    };
    let gate_samp = (gate_s * sr as f64).round() as usize;
    let gate_knee_bin = if gate_samp >= i0_20 {
        Some((gate_samp - i0_20) / hop_20)
    } else {
        None
    };
    let mut max_interior_spike = 0.0f32;
    let mut max_interior_step = 0.0f32;
    let mut mean_interior_step = 0.0f32;
    if i1_20 > i0_20 {
        let n_20 = (i1_20 - i0_20) / hop_20;
        if n_20 >= 3 {
            let mut env20 = Vec::with_capacity(n_20);
            for k in 0..n_20 {
                let a = i0_20 + k * hop_20;
                let mut sq = 0.0f32;
                for &v in &wav[a..a + hop_20] {
                    sq += v * v;
                }
                env20.push((sq / hop_20 as f32 + 1e-10).sqrt());
            }
            let max_env20 = env20.iter().copied().fold(0.0f32, f32::max);
            let p90_20 = percentile_active(&env20, 90, 100, 0.05)
                .max(max_env20 * 0.25)
                .max(1e-6);
            for i in 1..(n_20 - 1) {
                let sp = (env20[i] - 0.5 * (env20[i - 1] + env20[i + 1])).max(0.0) / p90_20;
                if sp > max_interior_spike {
                    max_interior_spike = sp;
                }
            }
            let mut step_sum = 0.0f32;
            let mut step_cnt = 0usize;
            for i in 1..n_20 {
                // Skip transitions touching the single 20ms boundary bin straddling gate_s (natural release knee)
                if let Some(kb) = gate_knee_bin {
                    if i == kb || i == kb + 1 {
                        continue;
                    }
                }
                let st = (env20[i] - env20[i - 1]).abs() / p90_20;
                if st > max_interior_step {
                    max_interior_step = st;
                }
                step_sum += st;
                step_cnt += 1;
            }
            if step_cnt > 0 {
                mean_interior_step = step_sum / step_cnt as f32;
            }
        }
    }

    let spec_f0 = 1usize.min(gate_f);
    let spec_f1 = n_frames;
    let mut max_interior_spec_jump = 0.0f32;
    let mut max_interior_hf_erb_burst = 0.0f32;
    let mut max_interior_full_erb_burst = 0.0f32;
    let mut max_interior_erb_notch = 0.0f32;
    let mut max_interior_up_erb_jump = 0.0f32;
    let mut max_interior_dc_thump = 0.0f32;
    if spec_f1 > spec_f0 + 1 {
        let df_hz_sp = sr as f32 / win_len as f32;
        let dc_max_hz = (0.65 * (masks.f0 as f32)).min(160.0).max(df_hz_sp * 1.5);
        let mut dc_ratio = vec![0.0f32; spec_f1 + 1];
        for f in 0..=spec_f1.min(n_frames - 1) {
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let mut tot = 1e-9f32;
            let mut sub_p = 0.0f32;
            for b in 0..n_bins {
                let p = row[b];
                tot += p;
                if masks.freqs[b] <= dc_max_hz {
                    sub_p += p;
                }
            }
            dc_ratio[f] = sub_p / tot;
        }

        for f in (spec_f0 + 1)..spec_f1 {
            if norm_rms[f - 1] >= 0.05 && norm_rms[f] >= 0.05 {
                if f != gate_f {
                    let mut diffs = [0.0f32; 24];
                    let mut l1 = 0.0f32;
                    for b in 0..24 {
                        let d = (norm_erb_mat[f][b] - norm_erb_mat[f - 1][b]).abs();
                        diffs[b] = d;
                        l1 += d;
                    }
                    let avg_l1 = l1 / 24.0;
                    diffs.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                    let top6_l1 = diffs[18..24].iter().sum::<f32>() / 6.0;
                    let spec_jump = 0.4 * avg_l1 + 0.6 * top6_l1;
                    if spec_jump > max_interior_spec_jump {
                        max_interior_spec_jump = spec_jump;
                    }
                }

                // Upward mid/high ERB surge over bands 6..24 (485 Hz .. 10.8 kHz, 1- and 2-frame rise)
                let has_f2 = f >= spec_f0 + 2 && norm_rms[f - 2] >= 0.05;
                let mut up_diffs = [0.0f32; 18];
                let mut up_sum = 0.0f32;
                for bi in 0..18 {
                    let b = 6 + bi;
                    let u1 = (norm_erb_mat[f][b] - norm_erb_mat[f - 1][b]).max(0.0);
                    let u2 = if has_f2 {
                        (norm_erb_mat[f][b] - norm_erb_mat[f - 2][b]).max(0.0)
                    } else {
                        0.0
                    };
                    let u = u1.max(0.85 * u2);
                    up_diffs[bi] = u;
                    up_sum += u;
                }
                let avg_up = up_sum / 18.0;
                up_diffs.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                let top6_up = up_diffs[12..18].iter().sum::<f32>() / 6.0;
                let up_jump = 0.4 * avg_up + 0.6 * top6_up;
                if up_jump > max_interior_up_erb_jump {
                    max_interior_up_erb_jump = up_jump;
                }

                let dc_j1 = (dc_ratio[f] - dc_ratio[f - 1]).max(0.0);
                if dc_j1 > max_interior_dc_thump {
                    max_interior_dc_thump = dc_j1;
                }

                if f + 1 < spec_f1 && norm_rms[f + 1] >= 0.05 {
                    let mut hf_spike = 0.0f32;
                    let mut full_spike = 0.0f32;
                    let mut notch_sum = 0.0f32;
                    for b in 0..24 {
                        let prev_b = norm_erb_mat[f - 1][b];
                        let next_b = norm_erb_mat[f + 1][b];
                        let cur_b = norm_erb_mat[f][b];
                        let nb = 0.5 * (prev_b + next_b);
                        let diff = cur_b - nb;
                        full_spike += diff.abs() * ERB_CONSTS.error_weights[b];
                        if b >= 12 {
                            hf_spike += diff.max(0.0);
                        }
                        let bridge = prev_b.min(next_b);
                        notch_sum += (bridge - cur_b).max(0.0);
                    }
                    let avg_hf_spike = hf_spike / 12.0;
                    let avg_notch = notch_sum / 24.0;
                    if avg_hf_spike > max_interior_hf_erb_burst {
                        max_interior_hf_erb_burst = avg_hf_spike;
                    }
                    if full_spike > max_interior_full_erb_burst {
                        max_interior_full_erb_burst = full_spike;
                    }
                    if avg_notch > max_interior_erb_notch {
                        max_interior_erb_notch = avg_notch;
                    }
                    let dc_s2 = (dc_ratio[f] - 0.5 * (dc_ratio[f - 1] + dc_ratio[f + 1])).max(0.0);
                    if dc_s2 > max_interior_dc_thump {
                        max_interior_dc_thump = dc_s2;
                    }
                }
            }
        }
    }

    // 10 ms pitch/SR-invariant 2nd-difference RMS + sample-peak click detector (~0.09 ms tap spacing)
    let hop_10 = (sr / 100).max(4) as usize;
    let d2_step = ((sr as f64 / 11025.0).round() as usize).max(1);
    let mut max_interior_hf_burst = 0.0f32;
    let mut max_interior_sample_click = 0.0f32;
    if i1_20 > i0_20 + hop_10 * 3 {
        let n_10 = (i1_20 - i0_20) / hop_10;
        let mut d2_env = Vec::with_capacity(n_10);
        let mut d2_peak = Vec::with_capacity(n_10);
        for k in 0..n_10 {
            let a = (i0_20 + k * hop_10).max(2 * d2_step);
            let b_end = (a + hop_10).min(wav.len());
            if b_end <= a {
                d2_env.push(0.0);
                d2_peak.push(0.0);
                continue;
            }
            let mut sq = 0.0f32;
            let mut pk = 0.0f32;
            for i in a..b_end {
                let d2 = wav[i] - 2.0 * wav[i - d2_step] + wav[i - 2 * d2_step];
                sq += d2 * d2;
                let ad = d2.abs();
                if ad > pk {
                    pk = ad;
                }
            }
            d2_env.push((sq / (b_end - a) as f32 + 1e-11).sqrt());
            d2_peak.push(pk);
        }
        let d2_med = percentile_active(&d2_env, 50, 100, 0.05).max(1e-6);
        let d2_p95 = percentile_active(&d2_env, 95, 100, 0.05).max(d2_med);
        if d2_p95 > 1e-5 {
            for k in 1..(d2_env.len().saturating_sub(1)) {
                let nb = 0.5 * (d2_env[k - 1] + d2_env[k + 1]).max(d2_med * 0.20);
                let burst = (d2_env[k] - nb).max(0.0) / d2_med;
                if burst > max_interior_hf_burst {
                    max_interior_hf_burst = burst;
                }
            }
        }
        let d2pk_med = percentile_active(&d2_peak, 50, 100, 0.05).max(1e-6);
        let d2pk_p95 = percentile_active(&d2_peak, 95, 100, 0.05).max(d2pk_med);
        if d2pk_p95 > 1e-5 {
            for k in 1..(d2_peak.len().saturating_sub(1)) {
                let nb = 0.5 * (d2_peak[k - 1] + d2_peak[k + 1]).max(d2pk_med * 0.20);
                let cburst = (d2_peak[k] - nb).max(0.0) / d2pk_med;
                if cburst > max_interior_sample_click {
                    max_interior_sample_click = cburst;
                }
            }
        }
    }

    let rms_db: Vec<f32> = norm_rms
        .iter()
        .map(|&r| (((20.0 * r.max(1e-4).log10()).clamp(-42.0, 3.0)) + 42.0) / 45.0)
        .collect();

    // 7. Continuous 12-Bin Pitch-Class Chroma Profile + Diagnostic Comb Pitch
    let mut chroma_vec = [0.0f32; 12];
    let mut sust_fine_spec = [0.0f32; 48];
    let mut tonal_pitch_st = 0.0f32;
    let mut tonal_strength = 0.0f32;
    if sust_s1 > sust_s0 && masks.f0 >= 40.0 {
        let mut mean_pow = vec![0.0f32; n_bins];
        let mut active_cnt = 0usize;
        for f in sust_s0..sust_s1 {
            if norm_rms[f] >= 0.05 {
                let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
                for b in 0..n_bins {
                    mean_pow[b] += row[b];
                }
                active_cnt += 1;
            }
        }
        if active_cnt > 0 {
            let df_hz = sr as f64 / win_len as f64;
            let nyq_hz = sr as f64 * 0.45;
            let f0 = masks.f0;
            let f_lo_c = (f0 * 0.75).max(40.0);
            let f_hi_c = nyq_hz.min(f0 * 8.5).min(3600.0);
            let mut chroma_raw = [0.0f64; 12];
            for b in 1..n_bins {
                let fr = masks.freqs[b] as f64;
                if fr < f_lo_c || fr > f_hi_c {
                    continue;
                }
                let st = 12.0 * (fr / f0).log2();
                let nearest = st.round();
                if (st - nearest).abs() <= 0.45 {
                    let cls = (nearest as i32).rem_euclid(12) as usize;
                    let w_sal = 1.0 / (1.0 + 0.35 * (st / 12.0).max(0.0));
                    chroma_raw[cls] += (mean_pow[b].max(0.0) as f64).sqrt() * w_sal;
                }
            }
            let c_norm = chroma_raw.iter().map(|&v| v * v).sum::<f64>().sqrt();
            if c_norm > 1e-9 {
                for i in 0..12 {
                    chroma_vec[i] = (chroma_raw[i] / c_norm) as f32;
                }
            }

            let tot_p: f32 = mean_pow.iter().sum();
            if tot_p > 1e-10 {
                let fine_lo = 60.0f64;
                let fine_hi = nyq_hz.max(fine_lo * 2.0);
                let fine_log_span = (fine_hi / fine_lo).ln().max(1e-6);
                let mut fine_bins_pow = [0.0f64; 48];
                for b in 1..n_bins {
                    let fr = masks.freqs[b] as f64;
                    if fr >= fine_lo && fr <= fine_hi {
                        let bi = (((fr / fine_lo).ln() / fine_log_span) * 48.0).floor() as isize;
                        let bi = bi.clamp(0, 47) as usize;
                        fine_bins_pow[bi] += mean_pow[b].max(0.0) as f64;
                    }
                }
                let tot_p64 = (tot_p as f64).max(1e-12);
                for bi in 0..48 {
                    let db = (10.0 * (fine_bins_pow[bi] / tot_p64).max(1e-6).log10()).clamp(-50.0, 0.0);
                    sust_fine_spec[bi] = (db / 50.0 + 1.0) as f32;
                }
                let mut best_score = 0.0f32;
                let mut best_st = 0.0f32;
                let comb_band = |fc: f64| -> f32 {
                    if fc >= nyq_hz || fc < 30.0 {
                        return 0.0;
                    }
                    let bw = (fc * 0.035).max(df_hz * 0.65);
                    let b0 = (((fc - bw) / df_hz).floor() as isize).max(1) as usize;
                    let b1 = (((fc + bw) / df_hz).ceil() as isize).min((n_bins - 1) as isize) as usize;
                    let mut pk = 0.0f32;
                    for b in b0..=b1 {
                        if mean_pow[b] > pk {
                            pk = mean_pow[b];
                        }
                    }
                    pk
                };
                for q in -20i32..=104i32 {
                    let st = (q as f64) * 0.25;
                    let fc = f0 * 2.0f64.powf(st / 12.0);
                    if fc < 45.0 || fc * 2.0 >= nyq_hz {
                        continue;
                    }
                    let h1 = comb_band(fc);
                    let h2 = comb_band(2.0 * fc);
                    let h3 = comb_band(3.0 * fc);
                    let h4 = comb_band(4.0 * fc);
                    let base_w = if st.abs() <= 0.50 { 1.15 } else { 1.0 };
                    let score = base_w * (h1 + 0.70 * h2 + 0.50 * h3 + 0.35 * h4) / tot_p;
                    if score > best_score {
                        best_score = score;
                        best_st = st as f32;
                    }
                }
                tonal_pitch_st = best_st;
                tonal_strength = best_score.clamp(0.0, 1.0);
            }
        }
    }

    // 7b. Time-Resolved Attack & Early-Sustain Pitch Deviation (2nd-largest tonal frame deviation)
    let mut early_pitch_dev_st = 0.0f32;
    let early_pitch_end = (early_end + 4).max(12).min(gate_f).min(n_frames);
    if early_pitch_end > 2 && masks.f0 >= 40.0 {
        let df_hz = sr as f64 / win_len as f64;
        let nyq_hz = sr as f64 * 0.45;
        let f0 = masks.f0;
        let mut top1_dev = 0.0f32;
        let mut top2_dev = 0.0f32;
        for f in 1..early_pitch_end {
            if norm_rms[f] < 0.08 {
                continue;
            }
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let tot_p: f32 = row.iter().sum();
            if tot_p <= 1e-10 {
                continue;
            }
            let comb_band_f = |fc: f64| -> f32 {
                if fc >= nyq_hz || fc < 30.0 {
                    return 0.0;
                }
                let bw = (fc * 0.035).max(df_hz * 0.65);
                let b0 = (((fc - bw) / df_hz).floor() as isize).max(1) as usize;
                let b1 = (((fc + bw) / df_hz).ceil() as isize).min((n_bins - 1) as isize) as usize;
                let mut pk = 0.0f32;
                for b in b0..=b1 {
                    if row[b] > pk {
                        pk = row[b];
                    }
                }
                pk
            };
            let mut best_score = 0.0f32;
            let mut best_st = 0.0f32;
            for q in -24i32..=48i32 {
                let st = (q as f64) * 0.5;
                let fc = f0 * 2.0f64.powf(st / 12.0);
                if fc < 45.0 || fc * 2.0 >= nyq_hz {
                    continue;
                }
                let h1 = comb_band_f(fc);
                let h2 = comb_band_f(2.0 * fc);
                let h3 = comb_band_f(3.0 * fc);
                let h4 = comb_band_f(4.0 * fc);
                let base_w = if st.abs() <= 0.50 { 1.15 } else { 1.0 };
                let score = base_w * (h1 + 0.70 * h2 + 0.50 * h3 + 0.35 * h4) / tot_p;
                if score > best_score {
                    best_score = score;
                    best_st = st as f32;
                }
            }
            if best_score >= 0.35 {
                let d = best_st.abs();
                if d >= top1_dev {
                    top2_dev = top1_dev;
                    top1_dev = d;
                } else if d > top2_dev {
                    top2_dev = d;
                }
            }
        }
        early_pitch_dev_st = top2_dev;
    }

    AudioFeatures {
        rms: norm_rms,
        rms_db,
        raw_rms,
        raw_peak,
        env_peak,
        rise_frame,
        onset_rms_fine,
        onset_rise_ms,
        onset_spec_fine,
        n_sframes,
        onset_flux_seq,
        onset_post_flux_rms,
        onset_post_flux_peak,
        sust_early_rms,
        sust_late_rms,
        rel_rms,
        rel_late_rms,
        att_erb_seq,
        att_slice_len,
        att_harm,
        early_harm,
        sust_harm_early,
        sust_harm_late,
        sust_harm_flicker,
        rel_harm,
        att_erb,
        sust_erb,
        sust_erb_early,
        sust_erb_late,
        rel_erb,
        erb_grid_16x24,
        spec_roughness,
        amp_roughness,
        am_mod_fast,
        fine_am_ring,
        tick_spec_flux,
        sust_vib_cents,
        max_win_vib_cents,
        late_vib_cents,
        fast_vib_cents,
        vib_rate_hz,
        p95_pitch_dev_cents,
        sub_rumble,
        interharm_ratio,
        early_flatness,
        sust_flatness,
        early_crest,
        sust_crest,
        early_acf,
        sust_acf,
        att_centroid,
        early_centroid,
        sust_centroid,
        centroid_drop,
        early_decay_curve,
        early_decay_len,
        max_interior_spike,
        max_interior_step,
        mean_interior_step,
        max_interior_spec_jump,
        max_interior_hf_erb_burst,
        max_interior_full_erb_burst,
        max_interior_up_erb_jump,
        max_interior_hf_burst,
        max_interior_sample_click,
        max_interior_dc_thump,
        max_interior_erb_notch,
        chroma_vec,
        sust_fine_spec,
        tonal_pitch_st,
        tonal_strength,
        early_pitch_dev_st,
        gate_frames: gate_f,
        n_frames,
    }
}

pub fn compute_patch_loss(
    ref_feats_list: &[AudioFeatures],
    cand_feats_list: &[AudioFeatures],
    genome: &SidGenome,
    sample_dyns: &[f32],
    brightness: f32,
) -> f32 {
    let mut total_loss = 0.0f64;
    let mut total_weight = 0.0f64;
    let wt_len = (genome.wt_len as usize).min(16);

    for (idx_s, (ref_f, cand_f)) in ref_feats_list.iter().zip(cand_feats_list.iter()).enumerate() {
        let nf = ref_f.n_frames.min(cand_f.n_frames);
        if nf < 2 {
            continue;
        }
        let dur_weight = ((ref_f.gate_frames as f64 / 25.0).clamp(0.4, 3.0)).sqrt();
        let vel_dyn = if idx_s < sample_dyns.len() {
            sample_dyns[idx_s] as f64
        } else {
            1.0
        };

        let env_starv = (0.98 / (cand_f.env_peak as f64).max(1e-3)).ln().max(0.0);
        let cand_att_ms = SID_ATT_MS_TBL[((genome.ad >> 4) & 0x0F) as usize];
        let raw_gate_ms = (ref_f.gate_frames as f64 * 20.0).max(30.0);
        let gt_cut_ms = if (genome.gatetimer & 0x40) != 0 {
            0.0
        } else {
            (((genome.gatetimer & 0x3F) as f64) * 5.0).min(35.0)
        };
        let eff_gate_ms = (raw_gate_ms - gt_cut_ms).max(25.0);
        let att_lag_ex = ((cand_att_ms / eff_gate_ms) - 0.30).max(0.0);
        let att_lag_w = 4.5 / dur_weight.max(0.40);
        let peak_deficit = (0.25 / (cand_f.raw_peak as f64).max(1e-4)).ln().max(0.0);

        let sust_rms_scale = ((ref_f.sust_late_rms as f64) / 0.35).clamp(0.0, 1.0);
        let sid_mix_rms_floor = 0.24 * sust_rms_scale;
        let target_rms = (ref_f.raw_rms as f64).max(sid_mix_rms_floor) * vel_dyn.clamp(0.20, 1.0);
        let rms_deficit = (target_rms / (cand_f.raw_rms as f64).max(1e-4)).ln().max(0.0);
        let headroom_loss = 3.0 * env_starv * env_starv
            + att_lag_w * att_lag_ex * att_lag_ex
            + 0.5 * peak_deficit * peak_deficit
            + (1.2 * sust_rms_scale) * rms_deficit * rms_deficit;

        // 1. Multi-Resolution ADSR Envelope Trajectory (Linear + Full-Duration Log-dB)
        let mut env_sum = 0.0f64;
        let mut db_l1_sum = 0.0f64;
        let mut db_l2_sum = 0.0f64;
        let mut tail_cut_sum = 0.0f64;
        let mut tail_cut_cnt = 0usize;
        let tail_start = (ref_f.gate_frames / 4).max(2);
        for i in 0..nf {
            let d = (ref_f.rms[i] - cand_f.rms[i]) as f64;
            env_sum += d * d;
            let dd = (ref_f.rms_db[i] - cand_f.rms_db[i]) as f64;
            db_l1_sum += dd.abs();
            db_l2_sum += dd * dd;
            if i >= tail_start && ref_f.rms_db[i] >= 0.25 {
                let def = (ref_f.rms_db[i] - cand_f.rms_db[i]).max(0.0) as f64;
                tail_cut_sum += def * def;
                tail_cut_cnt += 1;
            }
        }
        let env_loss = env_sum / nf as f64;
        let tail_cut_loss = if tail_cut_cnt > 0 {
            tail_cut_sum / tail_cut_cnt as f64
        } else {
            0.0
        };
        let env_db_loss = 0.5 * (db_l1_sum / nf as f64) + (db_l2_sum / nf as f64) + 0.8 * tail_cut_loss;

        let ns_fine = ref_f.onset_rms_fine.len().min(cand_f.onset_rms_fine.len());
        let mut onset_sum = 0.0f64;
        let mut punch_sum = 0.0f64;
        let ns_punch = ns_fine.min(12);
        for i in 0..ns_fine {
            let d = (ref_f.onset_rms_fine[i] - cand_f.onset_rms_fine[i]) as f64;
            let d2 = d * d;
            onset_sum += d2;
            if i < ns_punch {
                punch_sum += d2;
            }
        }
        let onset_env_loss = if ns_fine > 0 { onset_sum / ns_fine as f64 } else { 0.0 };
        let onset_punch_loss = if ns_punch > 0 { punch_sum / ns_punch as f64 } else { 0.0 };

        let rise_log_diff = (((cand_f.onset_rise_ms + 4.0) / (ref_f.onset_rise_ms + 4.0)) as f64).log2();
        let att_timing_loss = (rise_log_diff / 1.2).powi(2);

        let decay_drop_loss = 0.45
            * (((ref_f.sust_early_rms - cand_f.sust_early_rms) as f64).powi(2)
                + ((ref_f.sust_late_rms - cand_f.sust_late_rms) as f64).powi(2))
            + 0.25 * ((ref_f.rel_rms - cand_f.rel_rms) as f64).powi(2)
            + 0.45 * ((ref_f.rel_late_rms - cand_f.rel_late_rms) as f64).powi(2);

        // Post-gate-off release-envelope slope & energy matching (prevents abrupt release drop-off)
        let rel_s = ref_f.gate_frames.min(nf);
        let rel_env_loss = if nf > rel_s + 1 {
            let rel_len = nf - rel_s;
            let mut rel_rms_sum = 0.0f64;
            let mut rel_db_sum = 0.0f64;
            let mut rel_drop_def_sum = 0.0f64;
            let mut rel_drop_cnt = 0usize;
            for i in rel_s..nf {
                let dr = (ref_f.rms[i] - cand_f.rms[i]) as f64;
                let dd = (ref_f.rms_db[i] - cand_f.rms_db[i]) as f64;
                rel_rms_sum += dr * dr;
                rel_db_sum += dd * dd;
                if ref_f.rms[i] >= 0.06 {
                    let def = (ref_f.rms_db[i] - cand_f.rms_db[i]).max(0.0) as f64;
                    rel_drop_def_sum += def * def;
                    rel_drop_cnt += 1;
                }
            }
            let mut rel_slope_err_sum = 0.0f64;
            for i in rel_s..(nf - 1) {
                let r_sl_db = (ref_f.rms_db[i + 1] - ref_f.rms_db[i]) as f64;
                let c_sl_db = (cand_f.rms_db[i + 1] - cand_f.rms_db[i]) as f64;
                let r_sl_lin = (ref_f.rms[i + 1] - ref_f.rms[i]) as f64;
                let c_sl_lin = (cand_f.rms[i + 1] - cand_f.rms[i]) as f64;
                rel_slope_err_sum += (r_sl_db - c_sl_db).abs() + (r_sl_lin - c_sl_lin).abs();
            }
            let rel_rms_mse = rel_rms_sum / rel_len as f64;
            let rel_db_mse = rel_db_sum / rel_len as f64;
            let rel_drop_mse = if rel_drop_cnt > 0 {
                rel_drop_def_sum / rel_drop_cnt as f64
            } else {
                0.0
            };
            let rel_slope_err = rel_slope_err_sum / (rel_len - 1) as f64;
            rel_rms_mse + 1.2 * rel_db_mse + 1.8 * rel_drop_mse + 1.5 * rel_slope_err
        } else {
            0.0
        };

        let n_ed = ref_f.early_decay_len.min(cand_f.early_decay_len);
        let early_decay_loss = if n_ed >= 2 {
            let mut l1_sum = 0.0f64;
            let mut slope_sum = 0.0f64;
            for k in 0..n_ed {
                l1_sum += (ref_f.early_decay_curve[k] - cand_f.early_decay_curve[k]).abs() as f64;
                if k + 1 < n_ed {
                    let rs = ref_f.early_decay_curve[k + 1] - ref_f.early_decay_curve[k];
                    let cs = cand_f.early_decay_curve[k + 1] - cand_f.early_decay_curve[k];
                    slope_sum += (rs - cs).abs() as f64;
                }
            }
            (l1_sum / n_ed as f64) + 1.5 * (slope_sum / (n_ed - 1) as f64)
        } else {
            0.0
        };

        // 2. MR-STFT Onset Spectrogram & Click/Flux Continuity
        let ns_spec = ref_f.n_sframes.min(cand_f.n_sframes);
        let mut onset_mr_sum = 0.0f64;
        for f in 0..ns_spec {
            let off = f * 9;
            for b in 0..9 {
                let d = (ref_f.onset_spec_fine[off + b] - cand_f.onset_spec_fine[off + b]) as f64;
                onset_mr_sum += d * d * (ERB_CONSTS.short_weights[b] as f64);
            }
        }
        let onset_mr_loss = if ns_spec > 0 { onset_mr_sum / ns_spec as f64 } else { 0.0 };

        let a_len = ref_f
            .att_slice_len
            .min(cand_f.att_slice_len)
            .min((ref_f.rise_frame + 3).max(4));
        let mut att_seq_sum = 0.0f64;
        for f in 0..a_len {
            let off = f * 24;
            for b in 0..24 {
                let d = (ref_f.att_erb_seq[off + b] - cand_f.att_erb_seq[off + b]) as f64;
                att_seq_sum += d * d * (ERB_CONSTS.error_weights[b] as f64);
            }
        }
        let att_seq_loss = if a_len > 0 { att_seq_sum / a_len as f64 } else { 0.0 };

        let nf_flux = ref_f.onset_flux_seq.len().min(cand_f.onset_flux_seq.len());
        let mut flux_ex_sum = 0.0f64;
        let mut flux_peak_aligned_ex = 0.0f64;
        for f in 0..nf_flux {
            let ex = (cand_f.onset_flux_seq[f] as f64 - ref_f.onset_flux_seq[f] as f64 * 1.15 - 0.010).max(0.0);
            flux_ex_sum += ex * ex;
            if ex > flux_peak_aligned_ex {
                flux_peak_aligned_ex = ex;
            }
        }
        let flux_ex_mean = if nf_flux > 0 { flux_ex_sum / nf_flux as f64 } else { 0.0 };
        let post_flux_rms_ex =
            (cand_f.onset_post_flux_rms as f64 - ref_f.onset_post_flux_rms as f64 * 1.15 - 0.008).max(0.0);
        let post_flux_peak_ex =
            (cand_f.onset_post_flux_peak as f64 - ref_f.onset_post_flux_peak as f64 * 1.15 - 0.018).max(0.0);
        let onset_click_loss = 10.0 * flux_ex_mean
            + 14.0 * flux_peak_aligned_ex * flux_peak_aligned_ex
            + 18.0 * post_flux_rms_ex * post_flux_rms_ex
            + 12.0 * post_flux_peak_ex * post_flux_peak_ex;

        // Sustain Fundamental Pitch Accuracy
        let mut pitch_loss = 0.0f64;
        if wt_len > 0 {
            let mut eff_rel = 0.0f64;
            let mut is_abs = false;
            let mut sust_w = 0u8;
            if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
                // Loop-aware pitch evaluation: keep command rows (>= 0xF0) ignored,
                // and for looped note-offset alternations (e.g., +0/+12 or +0/+7)
                // anchor on the minimum relative offset in the loop so +0-grounded
                // shimmer/arpeggio loops are not falsely penalized as transposed.
                let loop_start = genome.wt_loop as usize;
                for i in 0..loop_start {
                    let w_b = genome.wt_wave[i];
                    let n_b = genome.wt_note[i];
                    if (0x10..0xF0).contains(&w_b) {
                        sust_w = w_b;
                    }
                    if w_b < 0xF0 && n_b != 0x80 {
                        if n_b < 0x80 {
                            eff_rel = n_b as f64;
                            is_abs = false;
                        } else {
                            is_abs = true;
                        }
                    }
                }
                let mut loop_has_note = false;
                let mut loop_min_rel = f64::INFINITY;
                let mut loop_has_abs = false;
                for i in loop_start..wt_len {
                    let w_b = genome.wt_wave[i];
                    let n_b = genome.wt_note[i];
                    if (0x10..0xF0).contains(&w_b) {
                        sust_w = w_b;
                    }
                    if w_b < 0xF0 && n_b != 0x80 {
                        loop_has_note = true;
                        if n_b < 0x80 {
                            let v = n_b as f64;
                            if v < loop_min_rel {
                                loop_min_rel = v;
                            }
                        } else {
                            loop_has_abs = true;
                        }
                    }
                }
                if loop_has_note {
                    if loop_has_abs && loop_min_rel.is_infinite() {
                        is_abs = true;
                    } else if !loop_min_rel.is_infinite() {
                        eff_rel = loop_min_rel;
                        is_abs = loop_has_abs;
                    }
                }
            } else {
                for i in 0..wt_len {
                    let w_b = genome.wt_wave[i];
                    let n_b = genome.wt_note[i];
                    if (0x10..0xF0).contains(&w_b) {
                        sust_w = w_b;
                    }
                    if w_b < 0xF0 && n_b != 0x80 {
                        if n_b < 0x80 {
                            eff_rel = n_b as f64;
                            is_abs = false;
                        } else {
                            is_abs = true;
                        }
                    }
                }
            }
            if (0x10..0x80).contains(&sust_w) {
                pitch_loss = if is_abs { 12.0 } else { eff_rel };
            }
        }

        // Time-resolved attack/early-sustain pitch-jump penalty & held non-zero wt_note penalty
        let early_pitch_loss = if ref_f.tonal_strength >= 0.35 && ref_f.p95_pitch_dev_cents < 40.0 {
            let ex = (cand_f.early_pitch_dev_st as f64 - ref_f.early_pitch_dev_st as f64 - 0.65).max(0.0);
            1.8 * ex + 2.5 * ex * ex
        } else {
            0.0
        };

        let mut wt_held_pitch_loss = 0.0f64;
        if wt_len > 0
            && ref_f.tonal_strength >= 0.40
            && ref_f.p95_pitch_dev_cents < 35.0
            && ref_f.tonal_pitch_st.abs() < 0.75
        {
            let wt_loop = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
                Some(genome.wt_loop as usize)
            } else {
                None
            };
            let mut ptr = 1usize;
            let mut wavetime = 0u8;
            let mut cur_wave = if (0x10..0xF0).contains(&genome.wt_wave[0]) {
                genome.wt_wave[0]
            } else {
                0x41
            };
            let mut cur_rel_st: i32 = 0;
            let mut cur_is_abs = false;
            let mut held_nonzero_frames = 0usize;
            let mut max_held_st = 0.0f64;
            let sim_frames = ref_f.gate_frames.clamp(8, 64);
            for _f in 0..sim_frames {
                let mut guard = 0usize;
                while ptr >= 1 && ptr <= wt_len && guard < 16 {
                    guard += 1;
                    let wb = genome.wt_wave[ptr - 1];
                    let nb = genome.wt_note[ptr - 1];
                    if wb >= 0xF0 {
                        ptr += 1;
                        if ptr > wt_len {
                            ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                        continue;
                    }
                    if wb > 0x0F {
                        cur_wave = if wb < 0xE0 { wb } else { wb & 0x0F };
                        wavetime = 0;
                        ptr += 1;
                        if ptr > wt_len {
                            ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                        if nb != 0x80 {
                            if nb < 0x80 {
                                cur_rel_st = nb as i32;
                                cur_is_abs = false;
                            } else {
                                cur_is_abs = true;
                            }
                        }
                    } else if wavetime != wb {
                        wavetime = wavetime.wrapping_add(1);
                    } else {
                        wavetime = 0;
                        ptr += 1;
                        if ptr > wt_len {
                            ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                        if nb != 0x80 {
                            if nb < 0x80 {
                                cur_rel_st = nb as i32;
                                cur_is_abs = false;
                            } else {
                                cur_is_abs = true;
                            }
                        }
                    }
                    break;
                }
                if (0x10..0x80).contains(&cur_wave) && (cur_is_abs || (cur_rel_st % 12) != 0) {
                    held_nonzero_frames += 1;
                    let st_mag = if cur_is_abs { 12.0 } else { (cur_rel_st as f64).abs() };
                    if st_mag > max_held_st {
                        max_held_st = st_mag;
                    }
                }
            }
            if held_nonzero_frames > 2 {
                let excess_f = (held_nonzero_frames - 2) as f64;
                wt_held_pitch_loss = 0.45 * excess_f * max_held_st.max(1.0);
            }
        }

        // 3. Harmonic Partials H1..H16
        let mut early_h_sum = 0.0f64;
        let mut sust_h_sum = 0.0f64;
        let mut rel_h_sum = 0.0f64;
        let mut sust_h_invented_max = 0.0f64;
        for i in 0..16 {
            let de = (ref_f.early_harm[i] - cand_f.early_harm[i]) as f64;
            early_h_sum += de * de;
            let dse = (ref_f.sust_harm_early[i] - cand_f.sust_harm_early[i]) as f64;
            let dsl = (ref_f.sust_harm_late[i] - cand_f.sust_harm_late[i]) as f64;
            let dsf = (ref_f.sust_harm_flicker[i] - cand_f.sust_harm_flicker[i]) as f64;
            sust_h_sum += 0.45 * dse * dse + 0.55 * dsl * dsl + dsf * dsf;
            if i >= 1 {
                let ex_h = (0.45 * (cand_f.sust_harm_early[i] - ref_f.sust_harm_early[i]) as f64
                    + 0.55 * (cand_f.sust_harm_late[i] - ref_f.sust_harm_late[i]) as f64
                    - 0.08)
                    .max(0.0);
                if ex_h > sust_h_invented_max {
                    sust_h_invented_max = ex_h;
                }
            }
            let dr = (ref_f.rel_harm[i] - cand_f.rel_harm[i]) as f64;
            rel_h_sum += dr * dr;
        }
        let mut sust_fine_excess_max = 0.0f64;
        for b in 0..48 {
            let ex_f = ((cand_f.sust_fine_spec[b] - ref_f.sust_fine_spec[b]) as f64 - 0.10).max(0.0);
            if ex_f > sust_fine_excess_max {
                sust_fine_excess_max = ex_f;
            }
        }
        let early_h_loss = early_h_sum / 16.0;
        let sust_h_loss = sust_h_sum / 16.0;
        let rel_h_loss = rel_h_sum / 16.0;
        let mut low_h14_sum = 0.0f64;
        for i in 0..4 {
            let de = (ref_f.early_harm[i] - cand_f.early_harm[i]) as f64;
            let dse = (ref_f.sust_harm_early[i] - cand_f.sust_harm_early[i]) as f64;
            let dsl = (ref_f.sust_harm_late[i] - cand_f.sust_harm_late[i]) as f64;
            low_h14_sum += 0.25 * de * de + 0.35 * dse * dse + 0.40 * dsl * dsl;
        }
        let low_h14_loss = low_h14_sum / 4.0;

        // 4. Time-Evolving 24-Band ERB Spectrum (Early Sustain, Late Sustain, Attack, Release)
        let b_clamp = brightness.clamp(-1.0, 1.0) * 0.10;
        let mut sust_erb_early_loss = 0.0f64;
        let mut sust_erb_late_loss = 0.0f64;
        let mut rel_erb_loss = 0.0f64;
        let mut att_erb_loss = 0.0f64;
        let mut max_w_abs = 0.0f64;
        let mut sust_invented_max = 0.0f64;
        let mut pres_sum = 0.0f64;
        let mut pres_cnt = 0usize;
        let mut sust_hf_sum = 0.0f64;
        let mut sust_hf_max = 0.0f64;
        let mut att_hf_sum = 0.0f64;
        let mut sust_hf_miss_sum = 0.0f64;
        let mut sust_hf_miss_max = 0.0f64;
        let mut att_hf_miss_sum = 0.0f64;
        let mut hf_cnt = 0usize;

        for b in 0..24 {
            let shift = if brightness != 0.0 {
                b_clamp * ERB_CONSTS.tilt_vec[b]
            } else {
                0.0
            };
            let w_b = ERB_CONSTS.error_weights[b] as f64;
            let ref_se = (ref_f.sust_erb_early[b] + shift).clamp(0.0, 1.0) as f64;
            let ref_sl = (ref_f.sust_erb_late[b] + shift).clamp(0.0, 1.0) as f64;
            let ref_r = (ref_f.rel_erb[b] + shift).clamp(0.0, 1.0) as f64;
            let ref_a = (ref_f.att_erb[b] + shift).clamp(0.0, 1.0) as f64;

            let cand_se = cand_f.sust_erb_early[b] as f64;
            let cand_sl = cand_f.sust_erb_late[b] as f64;
            let cand_r = cand_f.rel_erb[b] as f64;
            let cand_a = cand_f.att_erb[b] as f64;

            let sd_e = cand_se - ref_se;
            let sd_l = cand_sl - ref_sl;
            let sd = 0.45 * sd_e + 0.55 * sd_l;
            let rd = cand_r - ref_r;
            let ad = cand_a - ref_a;

            sust_erb_early_loss += sd_e * sd_e * w_b;
            sust_erb_late_loss += sd_l * sd_l * w_b;
            rel_erb_loss += rd * rd * w_b;
            att_erb_loss += ad * ad * w_b;

            let w_abs = sd.abs() * (ERB_CONSTS.peak_weights[b] as f64).sqrt();
            if w_abs > max_w_abs {
                max_w_abs = w_abs;
            }
            let inv_ex = (sd - 0.04).max(0.0);
            if inv_ex > sust_invented_max {
                sust_invented_max = inv_ex;
            }
            if ERB_CONSTS.presence_mask[b] {
                pres_sum += 0.45 * sd_e * sd_e + 0.55 * sd_l * sd_l;
                pres_cnt += 1;
            }
            if ERB_CONSTS.hf_mask[b] {
                let s_ex = sd_l.max(0.0).max(sd_e.max(0.0) * 0.85);
                let a_ex = ad.max(0.0);
                sust_hf_sum += 0.45 * sd_e.max(0.0).powi(2) + 0.55 * sd_l.max(0.0).powi(2);
                if s_ex > sust_hf_max {
                    sust_hf_max = s_ex;
                }
                att_hf_sum += a_ex * a_ex;

                let miss_e = (-sd_e).max(0.0);
                let miss_l = (-sd_l).max(0.0);
                let miss_a = (-ad).max(0.0);
                let s_miss = miss_l.max(miss_e * 0.85);
                sust_hf_miss_sum += 0.45 * miss_e * miss_e + 0.55 * miss_l * miss_l;
                if s_miss > sust_hf_miss_max {
                    sust_hf_miss_max = s_miss;
                }
                att_hf_miss_sum += miss_a * miss_a;
                hf_cnt += 1;
            }
        }
        let sust_erb_loss = 0.45 * sust_erb_early_loss + 0.55 * sust_erb_late_loss;
        let erb_max_dev_loss = max_w_abs * max_w_abs;
        let presence_erb_loss = if pres_cnt > 0 { pres_sum / pres_cnt as f64 } else { 0.0 };
        let hf_harsh_loss = if hf_cnt > 0 {
            (sust_hf_sum / hf_cnt as f64) + 0.50 * sust_hf_max * sust_hf_max + 0.65 * (att_hf_sum / hf_cnt as f64)
        } else {
            0.0
        };
        let hf_missing_loss = if hf_cnt > 0 {
            (sust_hf_miss_sum / hf_cnt as f64)
                + 0.50 * sust_hf_miss_max * sust_hf_miss_max
                + 0.40 * (att_hf_miss_sum / hf_cnt as f64)
        } else {
            0.0
        };

        let rel_hang_ex = (cand_f.rel_late_rms as f64 - ref_f.rel_late_rms as f64 - 0.05).max(0.0);
        let sust_hang_ex = (cand_f.sust_late_rms as f64 - ref_f.sust_late_rms as f64 - 0.08).max(0.0);
        let hang_loss = 0.65 * rel_hang_ex * rel_hang_ex + 0.45 * sust_hang_ex * sust_hang_ex;

        // 5. Roughness, AM-Flutter, 1-Tick Spectral Alternation, Sub-rumble, Interharmonics, Vibrato, Chroma
        let spec_rough_diff = (cand_f.spec_roughness as f64 - ref_f.spec_roughness as f64 * 1.12 - 0.012).max(0.0);
        let amp_rough_diff = (cand_f.amp_roughness as f64 - ref_f.amp_roughness as f64 * 1.12 - 0.008).max(0.0);
        let amp_rough_def = if ref_f.amp_roughness > 0.03 {
            (ref_f.amp_roughness as f64 * 0.75 - cand_f.amp_roughness as f64).max(0.0)
        } else {
            0.0
        };
        let am_fast_ex = (cand_f.am_mod_fast as f64 - ref_f.am_mod_fast as f64 * 1.15 - 0.015).max(0.0);
        let am_fast_def = if ref_f.am_mod_fast > 0.04 {
            (ref_f.am_mod_fast as f64 * 0.80 - cand_f.am_mod_fast as f64).max(0.0)
        } else {
            0.0
        };
        let tick_flux_ex = (cand_f.tick_spec_flux as f64 - ref_f.tick_spec_flux as f64 * 1.15 - 0.04).max(0.0);
        let tick_flux_def = if ref_f.tick_spec_flux > 0.08 {
            (ref_f.tick_spec_flux as f64 * 0.75 - cand_f.tick_spec_flux as f64).max(0.0)
        } else {
            0.0
        };
        let roughness_loss = 1.5 * spec_rough_diff
            + 16.0 * spec_rough_diff * spec_rough_diff
            + 1.5 * amp_rough_diff
            + 16.0 * amp_rough_diff * amp_rough_diff
            + 1.5 * amp_rough_def
            + 12.0 * amp_rough_def * amp_rough_def;
        let am_fast_loss = 0.75 * am_fast_ex + 6.5 * am_fast_ex * am_fast_ex
            + 1.8 * am_fast_def + 10.0 * am_fast_def * am_fast_def;
        let tick_flux_loss = 1.8 * tick_flux_ex + 5.5 * tick_flux_ex * tick_flux_ex
            + 1.6 * tick_flux_def + 6.0 * tick_flux_def * tick_flux_def;

        let sub_excess = (cand_f.sub_rumble as f64 - ref_f.sub_rumble as f64 - 0.006).max(0.0);
        let inter_excess = (cand_f.interharm_ratio as f64 - ref_f.interharm_ratio as f64 - 0.025).max(0.0);
        let inter_match = ((ref_f.interharm_ratio - cand_f.interharm_ratio) as f64).powi(2);
        let impurity_loss = 6.0 * sub_excess
            + 40.0 * sub_excess * sub_excess
            + 2.5 * inter_excess
            + 12.0 * inter_excess * inter_excess;

        let early_flat_ex = ((cand_f.early_flatness - ref_f.early_flatness).abs() as f64 - 0.08).max(0.0);
        let sust_flat_ex = ((cand_f.sust_flatness - ref_f.sust_flatness).abs() as f64 - 0.08).max(0.0);
        let early_crest_ex = ((cand_f.early_crest - ref_f.early_crest).abs() as f64 - 0.10).max(0.0);
        let sust_crest_ex = ((cand_f.sust_crest - ref_f.sust_crest).abs() as f64 - 0.10).max(0.0);
        let early_acf_ex = ((cand_f.early_acf - ref_f.early_acf).abs() as f64 - 0.12).max(0.0);
        let sust_acf_ex = ((cand_f.sust_acf - ref_f.sust_acf).abs() as f64 - 0.12).max(0.0);
        let flatness_crest_loss = 2.8 * (early_flat_ex * early_flat_ex + sust_flat_ex * sust_flat_ex)
            + 0.25 * (early_flat_ex + sust_flat_ex)
            + 1.2 * (early_crest_ex * early_crest_ex + sust_crest_ex * sust_crest_ex)
            + 2.5 * (early_acf_ex * early_acf_ex + sust_acf_ex * sust_acf_ex)
            + 0.45 * (early_acf_ex + sust_acf_ex);

        let vib_active = ref_f.sust_vib_cents > 0.0
            || cand_f.sust_vib_cents > 0.0
            || ref_f.max_win_vib_cents > 0.0
            || cand_f.max_win_vib_cents > 0.0
            || ref_f.p95_pitch_dev_cents > 0.0
            || cand_f.p95_pitch_dev_cents > 0.0;
        let vib_loss = if vib_active {
            let base_v = (((ref_f.sust_vib_cents - cand_f.sust_vib_cents) as f64) / 18.0).powi(2);
            let base_ex = ((cand_f.sust_vib_cents - ref_f.sust_vib_cents - 3.0).max(0.0) as f64 / 8.0).powi(2) * 1.5;
            let win_ex = ((cand_f.max_win_vib_cents - ref_f.max_win_vib_cents - 3.5).max(0.0) as f64 / 8.0).powi(2) * 1.5;
            let win_diff = (((ref_f.max_win_vib_cents - cand_f.max_win_vib_cents) as f64) / 20.0).powi(2) * 0.5;
            let late_ex = ((cand_f.late_vib_cents - ref_f.late_vib_cents - 3.0).max(0.0) as f64 / 8.0).powi(2) * 1.4;
            let pdev_ex = ((cand_f.p95_pitch_dev_cents - ref_f.p95_pitch_dev_cents - 5.0).max(0.0) as f64 / 12.0).powi(2) * 1.4;
            let fast_ex = ((cand_f.fast_vib_cents - ref_f.fast_vib_cents - 2.0).max(0.0) as f64 / 6.0).powi(2) * 2.5;
            let fast_sym = (((ref_f.fast_vib_cents - cand_f.fast_vib_cents) as f64) / 15.0).powi(2) * 0.3;
            let rate_match = if ref_f.sust_vib_cents >= 6.0 && cand_f.sust_vib_cents >= 6.0 {
                (((ref_f.vib_rate_hz - cand_f.vib_rate_hz) as f64) / 2.0).powi(2) * 0.6
            } else {
                0.0
            };
            base_v + base_ex + win_ex + win_diff + late_ex + pdev_ex + fast_ex + fast_sym + rate_match
        } else {
            0.0
        };

        let ref_chroma_norm2: f64 = ref_f.chroma_vec.iter().map(|&v| (v as f64) * (v as f64)).sum();
        let chroma_loss = if ref_chroma_norm2 > 0.25 {
            let dot: f64 = ref_f
                .chroma_vec
                .iter()
                .zip(cand_f.chroma_vec.iter())
                .map(|(&r, &c)| (r as f64) * (c as f64))
                .sum();
            let chroma_dist = (1.0 - dot).clamp(0.0, 1.0);
            0.85 * chroma_dist + 1.15 * chroma_dist * chroma_dist
        } else {
            0.0
        };

        // 6. Centroid
        let sust_c_loss = (((ref_f.sust_centroid - cand_f.sust_centroid) as f64) / 1.8).powi(2);
        let att_c_loss = (((ref_f.att_centroid - cand_f.att_centroid) as f64) / 1.8).powi(2);
        let c_drop_loss = (((ref_f.centroid_drop - cand_f.centroid_drop) as f64) / 1.5).powi(2);

        // 7. Excess Mid-Note Discontinuity / Anti-Click Penalties (relative to reference)
        let spike_ex = (cand_f.max_interior_spike as f64 - ref_f.max_interior_spike as f64 - 0.05).max(0.0);
        let step_max_ex = (cand_f.max_interior_step as f64 - ref_f.max_interior_step as f64 - 0.07).max(0.0);
        let step_mean_ex = (cand_f.mean_interior_step as f64 - ref_f.mean_interior_step as f64 - 0.03).max(0.0);
        let spec_jump_ex = (cand_f.max_interior_spec_jump as f64 - ref_f.max_interior_spec_jump as f64 - 0.05).max(0.0);
        let hf_erb_burst_ex =
            (cand_f.max_interior_hf_erb_burst as f64 - ref_f.max_interior_hf_erb_burst as f64 - 0.020).max(0.0);
        let full_erb_burst_ex =
            (cand_f.max_interior_full_erb_burst as f64 - ref_f.max_interior_full_erb_burst as f64 - 0.025).max(0.0);
        let up_erb_jump_ex =
            (cand_f.max_interior_up_erb_jump as f64 - ref_f.max_interior_up_erb_jump as f64 - 0.04).max(0.0);
        let hf_burst_ex =
            (cand_f.max_interior_hf_burst as f64 - ref_f.max_interior_hf_burst as f64 - 0.12).max(0.0);
        let sample_click_ex =
            (cand_f.max_interior_sample_click as f64 - ref_f.max_interior_sample_click as f64 - 0.35).max(0.0);
        let dc_thump_ex =
            (cand_f.max_interior_dc_thump as f64 - ref_f.max_interior_dc_thump as f64 - 0.015).max(0.0);
        let erb_notch_ex =
            (cand_f.max_interior_erb_notch as f64 - ref_f.max_interior_erb_notch as f64 - 0.025).max(0.0);
        let smoothness_guard_loss = 1.2 * spike_ex
            + 0.8 * step_max_ex
            + 0.35 * step_mean_ex
            + 2.4 * spec_jump_ex
            + 3.0 * hf_erb_burst_ex
            + 3.2 * full_erb_burst_ex
            + 4.5 * up_erb_jump_ex
            + 8.0 * up_erb_jump_ex * up_erb_jump_ex
            + 4.5 * erb_notch_ex
            + 8.0 * erb_notch_ex * erb_notch_ex
            + 0.9 * hf_burst_ex
            + 0.45 * sample_click_ex
            + 8.0 * dc_thump_ex;

        let sample_loss = headroom_loss
            + 0.16 * env_loss
            + 0.24 * env_db_loss
            + 0.18 * early_decay_loss
            + 0.16 * onset_env_loss
            + 0.18 * onset_punch_loss
            + 0.07 * decay_drop_loss
            + 0.22 * rel_env_loss
            + hang_loss
            + 0.14 * att_timing_loss
            + 0.11 * onset_mr_loss
            + 0.06 * att_seq_loss
            + 0.10 * onset_click_loss
            + 0.08 * pitch_loss
            + early_pitch_loss
            + wt_held_pitch_loss
            + chroma_loss
            + 0.05 * early_h_loss
            + 0.15 * sust_h_loss
            + 0.45 * sust_h_invented_max * sust_h_invented_max
            + 0.75 * sust_fine_excess_max * sust_fine_excess_max
            + 0.12 * low_h14_loss
            + 0.03 * rel_h_loss
            + 0.22 * sust_erb_loss
            + 0.05 * rel_erb_loss
            + 0.05 * att_erb_loss
            + 0.06 * erb_max_dev_loss
            + 0.65 * sust_invented_max * sust_invented_max
            + 0.22 * presence_erb_loss
            + 0.40 * hf_harsh_loss
            + 0.16 * hf_missing_loss
            + roughness_loss
            + am_fast_loss
            + tick_flux_loss
            + 0.04 * impurity_loss
            + 0.22 * inter_match
            + flatness_crest_loss
            + 0.14 * vib_loss
            + 0.03 * sust_c_loss
            + 0.02 * att_c_loss
            + 0.04 * c_drop_loss
            + smoothness_guard_loss;

        total_loss += sample_loss * dur_weight;
        total_weight += dur_weight;
    }

    (total_loss / total_weight.max(1e-6)) as f32
}

/// Stage-2 Coarse-to-Fine Top-K rescore penalty:
/// combines fine-temporal AM ringing (12..42 Hz on 1.45 ms RMS) and 16x24 2D-ERB structural match (SpecDelta + 2D-Corr).
pub fn eval_fine_am_ring_penalty(ref_feats_list: &[AudioFeatures], cand_feats_list: &[AudioFeatures]) -> f32 {
    let mut sum = 0.0f64;
    let mut cnt = 0usize;
    for (rf, cf) in ref_feats_list.iter().zip(cand_feats_list.iter()) {
        let mut s_pen = 0.0f64;
        if rf.fine_am_ring > 0.06 {
            let def = ((rf.fine_am_ring as f64) * 0.78 - (cf.fine_am_ring as f64)).max(0.0);
            let ex = ((cf.fine_am_ring as f64) - (rf.fine_am_ring as f64) * 1.30 - 0.03).max(0.0);
            s_pen += 1.4 * def + 8.0 * def * def + 0.8 * ex + 4.0 * ex * ex;
        }

        // 16x24 2D-ERB SpecDelta + Pearson 2D-Correlation
        let n = rf.erb_grid_16x24.len();
        let (mut sum_x, mut sum_y) = (0.0f64, 0.0f64);
        let (mut act_sq, mut act_cnt) = (0.0f64, 0usize);
        for i in 0..n {
            let x = rf.erb_grid_16x24[i] as f64;
            let y = cf.erb_grid_16x24[i] as f64;
            sum_x += x;
            sum_y += y;
            if x > 0.10 || y > 0.10 {
                let d = y - x;
                act_sq += d * d;
                act_cnt += 1;
            }
        }
        let spec_delta = if act_cnt > 0 { (act_sq / act_cnt as f64).sqrt() } else { 0.0 };
        let mean_x = sum_x / n as f64;
        let mean_y = sum_y / n as f64;
        let (mut cov, mut var_x, mut var_y) = (0.0f64, 0.0f64, 0.0f64);
        for i in 0..n {
            let dx = rf.erb_grid_16x24[i] as f64 - mean_x;
            let dy = cf.erb_grid_16x24[i] as f64 - mean_y;
            cov += dx * dy;
            var_x += dx * dx;
            var_y += dy * dy;
        }
        let denom = (var_x * var_y).sqrt();
        let corr_2d = if denom > 1e-9 { (cov / denom).clamp(-1.0, 1.0) } else { 0.0 };
        let mut sust_band_ex_max = 0.0f64;
        if n == 16 * 24 {
            for b in 0..24 {
                let mut ex_sum = 0.0f64;
                for t in 4..16 {
                    let idx_2d = t * 24 + b;
                    ex_sum += (cf.erb_grid_16x24[idx_2d] as f64) - (rf.erb_grid_16x24[idx_2d] as f64);
                }
                let ex_mean = (ex_sum / 12.0 - 0.05).max(0.0);
                if ex_mean > sust_band_ex_max {
                    sust_band_ex_max = ex_mean;
                }
            }
        }
        s_pen += 0.35 * (1.0 - corr_2d).max(0.0)
            + 0.60 * spec_delta * spec_delta
            + 0.80 * sust_band_ex_max * sust_band_ex_max;

        sum += s_pen;
        cnt += 1;
    }
    if cnt > 0 { (sum / cnt as f64) as f32 } else { 0.0 }
}
