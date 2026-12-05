use crate::autotune::{
    report_subprogress, should_use_rayon, NoteSample, SUBSTAGE_COARSE_SWEEP, SUBSTAGE_CROSS_2V,
    SUBSTAGE_FILTER_GRID, SUBSTAGE_LOCAL_POLISH,
};
use crate::shared_opt::{
    active_filter_opt, hz_to_gt2_cutoff_byte, hz_to_gt2_note_and_cents, layer_vol_to_gain,
    mix_fixed_and_layer_vol, sanitize_filter_spec as sanitize_drum_filter,
};
use crate::sid_model::{
    compute_physical_gatetimers, genome_uses_mod_flag, genome_uses_pulse, sanitize_pulsetable,
    FastGt2SidRenderer, FilterSpec, SidGenome, ERB_BAND_EDGES,
};
use once_cell::sync::Lazy;
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use realfft::{RealFftPlanner, RealToComplex};
use std::collections::{HashMap, HashSet, VecDeque};
use std::f32::consts::PI;
use std::sync::{Arc, Mutex};

static DRUM_FFT_CACHE: Lazy<Mutex<HashMap<usize, Arc<dyn RealToComplex<f32>>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

const CHATTER_BAND_EDGES: [f64; 9] = [
    30.0, 150.0, 350.0, 750.0, 1500.0, 3000.0, 6000.0, 12000.0, 22000.0,
];
const DRUM_GATE_LONG_W: f32 = 0.88;
const DRUM_GATE_SHORT_W: f32 = 0.12;
const FINE_SPEC_BINS: usize = 48;
const FINE_F_MIN: f64 = 40.0;
const FINE_F_MAX: f64 = 12000.0;

fn get_drum_fft(len: usize) -> Arc<dyn RealToComplex<f32>> {
    {
        let cache = DRUM_FFT_CACHE.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(fft) = cache.get(&len) {
            return Arc::clone(fft);
        }
    }
    let mut planner = RealFftPlanner::<f32>::new();
    let fft = planner.plan_fft_forward(len);
    let mut cache = DRUM_FFT_CACHE.lock().unwrap_or_else(|e| e.into_inner());
    if cache.len() > 128 {
        cache.clear();
    }
    cache.insert(len, Arc::clone(&fft));
    fft
}

#[derive(Clone, Debug)]
pub struct DrumAudioFeatures {
    pub peak: f32,
    pub erb_trans: [f32; 24],
    pub erb_body: [f32; 24],
    pub erb_tail: [f32; 24],
    pub fine_spec_db: [f32; 48],
    pub env_curve: [f32; 20],
    pub far_tail_curve: Option<[f32; 6]>,
    pub centroid_trans: f32,
    pub centroid_body: f32,
    pub flatness_trans: f32,
    pub flatness_body: f32,
    pub crest_trans: f32,
    pub crest_body: f32,
    pub band_ratios: [f32; 3],
    pub decay_ratio: f32,
    pub am_chatter: f32,
    pub hf_band_chatter: f32,
    pub f0_curve: [f32; 8],
    pub centroid_curve: [f32; 8],
}

#[derive(Clone, Debug)]
pub struct BlueIsland {
    pub f_hz: f32,
    pub t_start_frac: f32,
    pub t_end_frac: f32,
    pub deficit_db: f32,
}

#[derive(Clone, Debug)]
pub struct DiffSpecCompass {
    pub pitch_shift_st: f32,
    pub pitch_slope_err_st: f32,
    pub hf_bias_db: f32,
    pub lf_bias_db: f32,
    pub early_bias_db: f32,
    pub tail_bias_db: f32,
    pub blue_island: BlueIsland,
}

#[inline]
fn log48_bin_bounds(bi: usize) -> (f64, f64, f64) {
    let ratio = FINE_F_MAX / FINE_F_MIN;
    let f_lo = FINE_F_MIN * ratio.powf((bi as f64) / (FINE_SPEC_BINS as f64));
    let f_hi = FINE_F_MIN * ratio.powf(((bi + 1) as f64) / (FINE_SPEC_BINS as f64));
    let f_mid = (f_lo * f_hi).sqrt();
    (f_lo, f_mid, f_hi)
}

fn extract_log48_frame_pow_and_peak(seg: &[f32], sr: u32, fft_len: usize) -> ([f32; 48], f32) {
    let fft = get_drum_fft(fft_len);
    let mut in_buf = fft.make_input_vec();
    let mut out_buf = fft.make_output_vec();
    let mut scratch = fft.make_scratch_vec();

    let copy_len = seg.len().min(fft_len);
    if copy_len <= 1 {
        in_buf[0] = seg.first().copied().unwrap_or(0.0);
    } else {
        let denom = (copy_len - 1) as f32;
        for i in 0..copy_len {
            let win = 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos();
            in_buf[i] = seg[i] * win;
        }
    }
    for v in &mut in_buf[copy_len..] {
        *v = 0.0;
    }
    let _ = fft.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);

    let n_bins = out_buf.len();
    let df = sr as f64 / fft_len as f64;
    let max_freq = sr as f64 * 0.46;
    let mut spec_pow = vec![0.0f32; n_bins];
    let mut tot_p = 0.0f64;
    let mut p_max = 0.0f32;
    let mut b_peak = 0usize;
    let mut valid_bins = 0usize;
    for (b, c) in out_buf.iter().enumerate() {
        let f = (b as f64) * df;
        let p = c.re * c.re + c.im * c.im;
        spec_pow[b] = p;
        if f >= 30.0 && f <= max_freq {
            tot_p += (p + 1e-12) as f64;
            valid_bins += 1;
            if p > p_max {
                p_max = p;
                b_peak = b;
            }
        }
    }

    let mut bins = [0.0f32; FINE_SPEC_BINS];
    for bi in 0..FINE_SPEC_BINS {
        let (f_lo, f_mid, f_hi) = log48_bin_bounds(bi);
        if f_lo > max_freq {
            continue;
        }
        let b0 = ((f_lo / df).ceil() as usize).clamp(1, n_bins.saturating_sub(1));
        let b1 = ((f_hi / df).floor() as usize).clamp(0, n_bins.saturating_sub(1));
        if b1 >= b0 {
            let mut sum_p = 0.0f32;
            let mut cnt = 0usize;
            for b in b0..=b1 {
                if (b as f64) * df <= max_freq {
                    sum_p += spec_pow[b];
                    cnt += 1;
                }
            }
            if cnt > 0 {
                bins[bi] = sum_p / (cnt as f32);
            }
        } else {
            let b_f = (f_mid / df).clamp(0.0, (n_bins.saturating_sub(1)) as f64);
            let lo_idx = (b_f.floor() as usize).min(n_bins.saturating_sub(1));
            let hi_idx = (lo_idx + 1).min(n_bins.saturating_sub(1));
            let frac = (b_f - lo_idx as f64) as f32;
            bins[bi] = spec_pow[lo_idx] * (1.0 - frac) + spec_pow[hi_idx] * frac;
        }
    }

    let thresh = (p_max * 1e-3).max(1e-12);
    let mut log_sum = 0.0f64;
    let mut lin_sum = 0.0f64;
    let mut act_cnt = 0usize;
    for b in 0..n_bins {
        let f = (b as f64) * df;
        if f >= 30.0 && f <= max_freq {
            let pv = spec_pow[b] + 1e-12;
            if pv >= thresh {
                log_sum += (pv as f64).ln();
                lin_sum += pv as f64;
                act_cnt += 1;
            }
        }
    }
    let flatness = if act_cnt >= 4 {
        let gmean = (log_sum / act_cnt as f64).exp();
        let amean = (lin_sum / act_cnt as f64).max(1e-12);
        (gmean / amean).clamp(0.0, 1.0) as f32
    } else {
        1.0
    };
    let mean_p = (tot_p / (valid_bins.max(1) as f64)) as f32;
    let crest_ratio = p_max / mean_p.max(1e-12);

    let peak_hz = if flatness < 0.28 && crest_ratio > 15.0 && b_peak >= 1 && p_max > 1e-9 {
        let b_interp = if b_peak + 1 < n_bins {
            let y0 = (spec_pow[b_peak - 1] + 1e-12).ln() as f64;
            let y1 = (spec_pow[b_peak] + 1e-12).ln() as f64;
            let y2 = (spec_pow[b_peak + 1] + 1e-12).ln() as f64;
            let denom_p = y0 - 2.0 * y1 + y2;
            if denom_p.abs() > 1e-9 {
                let delta = (0.5 * (y0 - y2) / denom_p).clamp(-0.5, 0.5);
                (b_peak as f64) + delta
            } else {
                b_peak as f64
            }
        } else {
            b_peak as f64
        };
        (b_interp * df).clamp(30.0, max_freq) as f32
    } else {
        0.0
    };

    (bins, peak_hz)
}

pub fn compute_drum_diff_compass(ref_wav: &[f32], cand_wav: &[f32], sr: u32) -> DiffSpecCompass {
    let n = ref_wav
        .len()
        .min(cand_wav.len())
        .min(((1.0 * sr as f64).round() as usize).max(256));
    let neutral = DiffSpecCompass {
        pitch_shift_st: 0.0,
        pitch_slope_err_st: 0.0,
        hf_bias_db: 0.0,
        lf_bias_db: 0.0,
        early_bias_db: 0.0,
        tail_bias_db: 0.0,
        blue_island: BlueIsland {
            f_hz: 1000.0,
            t_start_frac: 0.0,
            t_end_frac: 0.25,
            deficit_db: 0.0,
        },
    };
    if n < 128 || sr < 8000 {
        return neutral;
    }

    let r_peak = ref_wav[..n].iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    let c_peak = cand_wav[..n].iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if r_peak < 1e-6 {
        return neutral;
    }

    let inv_r = 1.0 / r_peak;
    let inv_c = if c_peak > 1e-6 { 1.0 / c_peak } else { 0.0 };
    let r_norm: Vec<f32> = ref_wav[..n].iter().map(|&v| v * inv_r).collect();
    let c_norm: Vec<f32> = cand_wav[..n].iter().map(|&v| v * inv_c).collect();

    let win_len = (n / 4).clamp(512, 4096);
    let fft_len = win_len.next_power_of_two().clamp(1024, 4096);
    let half_w = win_len / 2;

    let mut r_pow = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut c_pow = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut r_f_peak = [0.0f32; 8];
    let mut c_f_peak = [0.0f32; 8];
    let mut r_frame_rms = [0.0f32; 8];
    let mut r_max_p = 1e-12f32;
    let mut c_max_p = 1e-12f32;
    let mut r_max_rms = 0.0f32;
    let mut frame_center_sec = [0.0f32; 8];

    for t in 0..8 {
        let center = (((t as f64) + 0.5) * (n as f64) / 8.0).round() as usize;
        frame_center_sec[t] = center as f32 / (sr as f32);
        let s0 = center.saturating_sub(half_w).min(n.saturating_sub(1));
        let s1 = (s0 + win_len).min(n);
        if s1 <= s0 + 16 {
            continue;
        }
        let mut sum_sq = 0.0f32;
        for &v in &r_norm[s0..s1] {
            sum_sq += v * v;
        }
        let r = (sum_sq / ((s1 - s0) as f32) + 1e-12).sqrt();
        r_frame_rms[t] = r;
        if r > r_max_rms {
            r_max_rms = r;
        }
        let (rp, rf) = extract_log48_frame_pow_and_peak(&r_norm[s0..s1], sr, fft_len);
        let (cp, cf) = extract_log48_frame_pow_and_peak(&c_norm[s0..s1], sr, fft_len);
        r_pow[t] = rp;
        c_pow[t] = cp;
        r_f_peak[t] = rf;
        c_f_peak[t] = cf;
        for bi in 0..FINE_SPEC_BINS {
            if rp[bi] > r_max_p {
                r_max_p = rp[bi];
            }
            if cp[bi] > c_max_p {
                c_max_p = cp[bi];
            }
        }
    }

    let r_max_db = 10.0 * (r_max_p + 1e-10).log10();
    let c_max_db = if c_peak > 1e-6 {
        10.0 * (c_max_p + 1e-10).log10()
    } else {
        0.0
    };

    let mut r_db = [[-60.0f32; FINE_SPEC_BINS]; 8];
    let mut c_db = [[-60.0f32; FINE_SPEC_BINS]; 8];
    let mut diff = [[0.0f32; FINE_SPEC_BINS]; 8];

    let mut hf_sum = 0.0f32;
    let mut hf_cnt = 0usize;
    let mut lf_sum = 0.0f32;
    let mut lf_cnt = 0usize;
    let mut early_sum = 0.0f32;
    let mut early_cnt = 0usize;
    let mut tail_sum = 0.0f32;
    let mut tail_cnt = 0usize;

    let mut f_mids = [0.0f32; FINE_SPEC_BINS];
    for bi in 0..FINE_SPEC_BINS {
        f_mids[bi] = log48_bin_bounds(bi).1 as f32;
    }

    for t in 0..8 {
        let tc = frame_center_sec[t];
        let is_early = tc <= 0.080 || t == 0;
        let is_tail = tc >= 0.200 || (frame_center_sec[7] < 0.220 && t >= 5);
        for bi in 0..FINE_SPEC_BINS {
            let rd = (10.0 * (r_pow[t][bi] + 1e-10).log10() - r_max_db).clamp(-60.0, 0.0);
            let cd = if c_peak > 1e-6 {
                (10.0 * (c_pow[t][bi] + 1e-10).log10() - c_max_db).clamp(-60.0, 0.0)
            } else {
                -60.0
            };
            r_db[t][bi] = rd;
            c_db[t][bi] = cd;
            if rd < -50.0 && cd < -50.0 {
                diff[t][bi] = 0.0;
                continue;
            }
            let d = (cd - rd).clamp(-30.0, 30.0);
            diff[t][bi] = d;
            let fm = f_mids[bi];
            if fm > 2000.0 {
                hf_sum += d;
                hf_cnt += 1;
            } else if fm < 300.0 {
                lf_sum += d;
                lf_cnt += 1;
            }
            if is_early {
                early_sum += d;
                early_cnt += 1;
            }
            if is_tail {
                tail_sum += d;
                tail_cnt += 1;
            }
        }
    }

    let r_act_thresh = (0.06 * r_max_rms).max(0.015);
    let mut st_diffs: Vec<f32> = Vec::with_capacity(8);
    let mut ref_tonal: Vec<(usize, f32)> = Vec::with_capacity(8);
    let mut cand_tonal: Vec<(usize, f32)> = Vec::with_capacity(8);
    for t in 0..8 {
        if r_frame_rms[t] > r_act_thresh && r_f_peak[t] > 0.0 {
            ref_tonal.push((t, 12.0 * (r_f_peak[t] / 440.0).log2()));
            if c_f_peak[t] > 0.0 {
                st_diffs.push(12.0 * (r_f_peak[t] / c_f_peak[t]).log2());
            }
        }
        if c_f_peak[t] > 0.0 {
            cand_tonal.push((t, 12.0 * (c_f_peak[t] / 440.0).log2()));
        }
    }
    let pitch_shift_st = if !st_diffs.is_empty() {
        st_diffs.sort_by(|a, b| a.total_cmp(b));
        st_diffs[st_diffs.len() / 2]
    } else {
        0.0
    };
    let pitch_slope_err_st = if ref_tonal.len() >= 2 && cand_tonal.len() >= 2 {
        let trend = |pts: &[(usize, f32)]| -> f32 {
            let n_p = pts.len();
            let k = (n_p / 2).max(1);
            let early = pts[..k].iter().map(|&(_, s)| s).sum::<f32>() / (k as f32);
            let late_slice = &pts[n_p - k..];
            let late = late_slice.iter().map(|&(_, s)| s).sum::<f32>() / (late_slice.len() as f32);
            late - early
        };
        trend(&ref_tonal) - trend(&cand_tonal)
    } else {
        0.0
    };

    // Contiguous Blue Island (SF2 >> SID deficit) detection
    let mut deficit = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut best_box = 0.0f32;
    let mut seed_t = 0usize;
    let mut seed_b = 18usize;
    for t in 0..8 {
        for bi in 0..FINE_SPEC_BINS {
            if r_db[t][bi] > -42.0 && diff[t][bi] < -3.0 {
                deficit[t][bi] = -diff[t][bi];
            }
        }
    }
    for t in 0..8 {
        for bi in 0..FINE_SPEC_BINS {
            if deficit[t][bi] <= 0.0 {
                continue;
            }
            let mut box_sum = 0.0f32;
            let t1 = (t + 1).min(7);
            let b0 = bi.saturating_sub(1);
            let b1 = (bi + 1).min(FINE_SPEC_BINS - 1);
            for tt in t..=t1 {
                for bb in b0..=b1 {
                    box_sum += deficit[tt][bb];
                }
            }
            if box_sum > best_box {
                best_box = box_sum;
                seed_t = t;
                seed_b = bi;
            }
        }
    }

    let blue_island = if best_box > 0.0 {
        let min_cell = (0.35 * deficit[seed_t][seed_b]).max(3.5);
        let mut vis = [[false; FINE_SPEC_BINS]; 8];
        let mut q = VecDeque::new();
        vis[seed_t][seed_b] = true;
        q.push_back((seed_t, seed_b));
        let mut w_sum = 0.0f64;
        let mut logf_sum = 0.0f64;
        let mut max_def = 0.0f32;
        let mut min_t = seed_t;
        let mut max_t = seed_t;
        while let Some((ct, cb)) = q.pop_front() {
            let w = deficit[ct][cb];
            if w > max_def {
                max_def = w;
            }
            w_sum += w as f64;
            logf_sum += (w as f64) * (f_mids[cb] as f64).ln();
            if ct < min_t {
                min_t = ct;
            }
            if ct > max_t {
                max_t = ct;
            }
            let nbrs = [
                (ct.wrapping_sub(1), cb, ct > 0),
                (ct + 1, cb, ct + 1 < 8),
                (ct, cb.wrapping_sub(1), cb > 0),
                (ct, cb + 1, cb + 1 < FINE_SPEC_BINS),
            ];
            for (nt, nb, ok) in nbrs {
                if ok && !vis[nt][nb] && deficit[nt][nb] >= min_cell {
                    vis[nt][nb] = true;
                    q.push_back((nt, nb));
                }
            }
        }
        let f_hz = if w_sum > 0.0 {
            (logf_sum / w_sum).exp().clamp(40.0, 12000.0) as f32
        } else {
            f_mids[seed_b]
        };
        BlueIsland {
            f_hz,
            t_start_frac: (min_t as f32) / 8.0,
            t_end_frac: ((max_t + 1) as f32) / 8.0,
            deficit_db: max_def,
        }
    } else {
        neutral.blue_island
    };

    DiffSpecCompass {
        pitch_shift_st,
        pitch_slope_err_st,
        hf_bias_db: if hf_cnt > 0 { hf_sum / hf_cnt as f32 } else { 0.0 },
        lf_bias_db: if lf_cnt > 0 { lf_sum / lf_cnt as f32 } else { 0.0 },
        early_bias_db: if early_cnt > 0 { early_sum / early_cnt as f32 } else { 0.0 },
        tail_bias_db: if tail_cnt > 0 { tail_sum / tail_cnt as f32 } else { 0.0 },
        blue_island,
    }
}

fn window_spec_stats(w_norm: &[f32], sr: u32, s0_ms: f64, s1_ms: f64) -> ([f32; 24], f32, f32, f32) {
    let n = w_norm.len();
    let i0 = ((s0_ms * 1e-3 * sr as f64).round() as usize).min(n);
    let i1 = ((s1_ms * 1e-3 * sr as f64).round() as usize).min(n);
    let mut seg = if i1 > i0 {
        w_norm[i0..i1].to_vec()
    } else {
        Vec::new()
    };
    if seg.len() < 64 {
        seg.resize(256, 0.0);
    }
    let seg_len = seg.len();
    let fft = get_drum_fft(seg_len);
    let mut in_buf = fft.make_input_vec();
    let mut out_buf = fft.make_output_vec();
    let mut scratch = fft.make_scratch_vec();

    if seg_len <= 1 {
        in_buf[0] = seg.first().copied().unwrap_or(0.0);
    } else {
        let denom = (seg_len - 1) as f32;
        for i in 0..seg_len {
            let win = 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos();
            in_buf[i] = seg[i] * win;
        }
    }
    let _ = fft.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);

    let n_bins = out_buf.len();
    let df = sr as f64 / seg_len as f64;
    let mut spec_pow = Vec::with_capacity(n_bins);
    for c in &out_buf {
        spec_pow.push(c.re * c.re + c.im * c.im);
    }

    let mut erb_e = [0.0f32; 24];
    for bi in 0..24 {
        let lo = ERB_BAND_EDGES[bi];
        let hi = ERB_BAND_EDGES[bi + 1];
        let mut sum_p = 0.0f32;
        let mut cnt = 0usize;
        for b in 0..n_bins {
            let f = (b as f64) * df;
            if f >= lo && f < hi {
                sum_p += spec_pow[b];
                cnt += 1;
            }
        }
        if cnt > 0 {
            erb_e[bi] = sum_p / cnt as f32;
        }
    }

    let mut erb_db = [0.0f32; 24];
    let mut max_db = f32::NEG_INFINITY;
    for bi in 0..24 {
        let db = 10.0 * (erb_e[bi] + 1e-10).log10();
        erb_db[bi] = db;
        if db > max_db {
            max_db = db;
        }
    }
    for bi in 0..24 {
        erb_db[bi] = (erb_db[bi] - max_db).clamp(-48.0, 0.0);
    }

    let max_freq = sr as f64 * 0.46;
    let mh_max_freq = max_freq.min(8000.0);
    let mut tot_p = 0.0f64;
    let mut sum_fp = 0.0f64;
    let mut p_max = 0.0f32;
    let mut mh_sum = 0.0f64;
    let mut mh_max = 0.0f32;
    let mut mh_cnt = 0usize;
    let mut valid_p: Vec<f32> = Vec::with_capacity(n_bins);
    for b in 0..n_bins {
        let f = (b as f64) * df;
        if f >= 30.0 && f <= max_freq {
            let pv = spec_pow[b] + 1e-12;
            valid_p.push(pv);
            if pv > p_max {
                p_max = pv;
            }
            tot_p += pv as f64;
            sum_fp += f * (pv as f64);
            if f >= 400.0 && f <= mh_max_freq {
                let raw_p = spec_pow[b];
                if raw_p > mh_max {
                    mh_max = raw_p;
                }
                mh_sum += raw_p as f64;
                mh_cnt += 1;
            }
        }
    }
    let centroid = (sum_fp / tot_p.max(1e-12)) as f32;
    let crest = if mh_cnt >= 4 && mh_sum > 1e-12 {
        let mh_mean = (mh_sum / mh_cnt as f64) as f32;
        ((mh_max / mh_mean.max(1e-12)).max(1.0)).log10()
    } else {
        0.0
    };

    let thresh = (p_max * 1e-3).max(1e-12);
    let mut log_sum = 0.0f64;
    let mut lin_sum = 0.0f64;
    let mut act_cnt = 0usize;
    for &pv in &valid_p {
        if pv >= thresh {
            log_sum += (pv as f64).ln();
            lin_sum += pv as f64;
            act_cnt += 1;
        }
    }
    let flatness = if act_cnt >= 4 {
        let gmean = (log_sum / act_cnt as f64).exp();
        let amean = (lin_sum / act_cnt as f64).max(1e-12);
        (gmean / amean).clamp(0.0, 1.0) as f32
    } else {
        0.0
    };

    (erb_db, centroid, flatness, crest)
}

fn compute_chatter_metrics(w_norm: &[f32], sr: u32) -> (f32, f32) {
    let n = w_norm.len();
    let hop10 = ((0.010 * sr as f64).round() as usize).max(1);
    let n_frames = n / hop10;
    if n_frames < 5 {
        return (0.0, 0.0);
    }

    let mut rms = vec![0.0f32; n_frames];
    let mut max_rms = 0.0f32;
    for fi in 0..n_frames {
        let s0 = fi * hop10;
        let s1 = s0 + hop10;
        let mut sum_sq = 0.0f32;
        for &v in &w_norm[s0..s1] {
            sum_sq += v * v;
        }
        let r = (sum_sq / (hop10 as f32) + 1e-12).sqrt();
        rms[fi] = r;
        if r > max_rms {
            max_rms = r;
        }
    }
    if max_rms <= 1e-6 {
        return (0.0, 0.0);
    }

    let active_thresh = 0.08 * max_rms;
    let win_len = hop10.next_power_of_two().clamp(256, 1024);
    let fft = get_drum_fft(win_len);
    let mut in_buf = fft.make_input_vec();
    let mut out_buf = fft.make_output_vec();
    let mut scratch = fft.make_scratch_vec();

    let mut hann = Vec::with_capacity(hop10);
    if hop10 <= 1 {
        hann.push(1.0f32);
    } else {
        let denom = (hop10 - 1) as f32;
        for i in 0..hop10 {
            hann.push(0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos());
        }
    }

    let n_bins = out_buf.len();
    let df = sr as f64 / win_len as f64;
    let max_freq = sr as f64 * 0.46;
    let mut bin_band = vec![255u8; n_bins];
    let mut bin_is_hf = vec![false; n_bins];
    let mut bin_is_flat = vec![false; n_bins];
    for b in 0..n_bins {
        let f = (b as f64) * df;
        if f <= max_freq {
            for bi in 0..8 {
                if f >= CHATTER_BAND_EDGES[bi] && f < CHATTER_BAND_EDGES[bi + 1] {
                    bin_band[b] = bi as u8;
                    break;
                }
            }
            if f >= 1500.0 {
                bin_is_hf[b] = true;
            }
            if f >= 400.0 {
                bin_is_flat[b] = true;
            }
        }
    }

    let mut active = vec![false; n_frames];
    let mut band_fracs = vec![[0.0f32; 8]; n_frames];
    let mut hf_sqrt = vec![0.0f32; n_frames];
    let mut flat_vals = vec![0.0f32; n_frames];
    let mut max_hf_sqrt = 0.0f32;

    for fi in 3..n_frames {
        if rms[fi] <= active_thresh {
            continue;
        }
        active[fi] = true;
        let s0 = fi * hop10;
        for i in 0..hop10 {
            in_buf[i] = w_norm[s0 + i] * hann[i];
        }
        for v in &mut in_buf[hop10..] {
            *v = 0.0;
        }
        let _ = fft.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);

        let mut band_e = [0.0f32; 8];
        let mut tot_e = 0.0f32;
        let mut hf_e = 0.0f32;
        let mut flat_max_p = 0.0f32;
        for (b, c) in out_buf.iter().enumerate() {
            let p = c.re * c.re + c.im * c.im;
            let bi = bin_band[b];
            if bi < 8 {
                band_e[bi as usize] += p;
                tot_e += p;
            }
            if bin_is_hf[b] {
                hf_e += p;
            }
            if bin_is_flat[b] && p > flat_max_p {
                flat_max_p = p;
            }
        }
        let inv_tot = 1.0 / tot_e.max(1e-12);
        for bi in 0..8 {
            band_fracs[fi][bi] = band_e[bi] * inv_tot;
        }
        let hs = hf_e.sqrt();
        hf_sqrt[fi] = hs;
        if hs > max_hf_sqrt {
            max_hf_sqrt = hs;
        }

        let flat_thresh = (flat_max_p * 1e-3).max(1e-12);
        let mut log_sum = 0.0f64;
        let mut lin_sum = 0.0f64;
        let mut flat_cnt = 0usize;
        for (b, c) in out_buf.iter().enumerate() {
            if bin_is_flat[b] {
                let p = c.re * c.re + c.im * c.im + 1e-12;
                if p >= flat_thresh {
                    log_sum += (p as f64).ln();
                    lin_sum += p as f64;
                    flat_cnt += 1;
                }
            }
        }
        flat_vals[fi] = if flat_cnt >= 4 {
            let gmean = (log_sum / flat_cnt as f64).exp();
            let amean = (lin_sum / flat_cnt as f64).max(1e-12);
            (gmean / amean).clamp(0.0, 1.0) as f32
        } else {
            0.0
        };
    }

    let mut am_sum = 0.0f32;
    let mut am_max = 0.0f32;
    let mut am_cnt = 0usize;
    let mut hf_sum = 0.0f32;
    let mut hf_max = 0.0f32;
    let mut pair_cnt = 0usize;

    for fi in 4..n_frames {
        if active[fi] || active[fi - 1] {
            let am_jump = (rms[fi] - rms[fi - 1]).abs() / max_rms;
            am_sum += am_jump;
            if am_jump > am_max {
                am_max = am_jump;
            }
            am_cnt += 1;
        }
        if !(active[fi] && active[fi - 1]) {
            continue;
        }

        let mut flux = 0.0f32;
        for bi in 0..8 {
            flux += (band_fracs[fi][bi] - band_fracs[fi - 1][bi]).abs();
        }
        flux *= 0.5;
        let hf_jump = if max_hf_sqrt > 1e-6 {
            (hf_sqrt[fi] - hf_sqrt[fi - 1]).abs() / max_hf_sqrt
        } else {
            0.0
        };
        let flat_jump = (flat_vals[fi] - flat_vals[fi - 1]).abs();
        let hf_step = 0.50 * flux + 0.35 * hf_jump + 0.35 * flat_jump;

        hf_sum += hf_step;
        if hf_step > hf_max {
            hf_max = hf_step;
        }
        pair_cnt += 1;
    }

    let am_chatter = if am_cnt == 0 {
        0.0
    } else {
        am_sum / (am_cnt as f32) + am_max
    };
    let hf_chatter = if pair_cnt == 0 {
        0.0
    } else {
        hf_sum / (pair_cnt as f32) + hf_max
    };
    (am_chatter, hf_chatter)
}

pub fn compute_drum_audio_features(wav: &[f32], sr: u32) -> DrumAudioFeatures {
    let n = wav.len();
    let peak = wav.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if peak < 1e-6 || n < 64 {
        return DrumAudioFeatures {
            peak: 0.0,
            erb_trans: [0.0; 24],
            erb_body: [0.0; 24],
            erb_tail: [0.0; 24],
            fine_spec_db: [0.0; FINE_SPEC_BINS],
            env_curve: [0.0; 20],
            far_tail_curve: None,
            centroid_trans: 1000.0,
            centroid_body: 500.0,
            flatness_trans: 0.5,
            flatness_body: 0.5,
            crest_trans: 1.0,
            crest_body: 1.0,
            band_ratios: [0.33, 0.34, 0.33],
            decay_ratio: 0.0,
            am_chatter: 0.0,
            hf_band_chatter: 0.0,
            f0_curve: [0.0; 8],
            centroid_curve: [0.0; 8],
        };
    }

    let inv_peak = 1.0 / peak;
    let w_norm: Vec<f32> = wav.iter().map(|&v| v * inv_peak).collect();

    let (erb_trans, centroid_trans, flatness_trans, crest_trans) =
        window_spec_stats(&w_norm, sr, 0.0, 42.0);
    let (erb_body, centroid_body, flatness_body, crest_body) =
        window_spec_stats(&w_norm, sr, 35.0, 165.0);
    let (erb_tail, _, _, _) = window_spec_stats(&w_norm, sr, 155.0, 380.0);

    // 3-band energy ratios (low < 250 Hz, mid 250..2000 Hz, high > 2000 Hz) over 0..165 ms
    let i_end_165 = ((0.165 * sr as f64).round() as usize).min(n);
    let seg_take = i_end_165.max(128).min(n);
    let mut seg_all = w_norm[..seg_take].to_vec();
    if seg_all.len() < 128 {
        seg_all.resize(128, 0.0);
    }
    let all_len = seg_all.len();
    let fft_all = get_drum_fft(all_len);
    let mut in_all = fft_all.make_input_vec();
    let mut out_all = fft_all.make_output_vec();
    let mut scr_all = fft_all.make_scratch_vec();
    let denom_all = (all_len - 1).max(1) as f32;
    for i in 0..all_len {
        let win = 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom_all).cos();
        in_all[i] = seg_all[i] * win;
    }
    let _ = fft_all.process_with_scratch(&mut in_all, &mut out_all, &mut scr_all);
    let df_all = sr as f64 / all_len as f64;
    let max_f_all = sr as f64 * 0.46;
    let mut e_lo = 0.0f64;
    let mut e_mid = 0.0f64;
    let mut e_hi = 0.0f64;
    for (b, c) in out_all.iter().enumerate() {
        let f = (b as f64) * df_all;
        let p = (c.re * c.re + c.im * c.im) as f64;
        if f >= 25.0 && f < 250.0 {
            e_lo += p;
        } else if f >= 250.0 && f < 2000.0 {
            e_mid += p;
        } else if f >= 2000.0 && f <= max_f_all {
            e_hi += p;
        }
    }
    let e_tot = (e_lo + e_mid + e_hi).max(1e-12);
    let band_ratios = [
        (e_lo / e_tot) as f32,
        (e_mid / e_tot) as f32,
        (e_hi / e_tot) as f32,
    ];

    // 20-frame temporal RMS envelope across 0..400 ms (20 ms per frame)
    let hop = ((0.020 * sr as f64).round() as usize).max(1);
    let mut env_curve = [0.0f32; 20];
    let mut env_max = 0.0f32;
    for fi in 0..20 {
        let s0 = fi * hop;
        let s1 = (s0 + hop).min(n);
        if s1 > s0 {
            let mut sum_sq = 0.0f32;
            for &v in &w_norm[s0..s1] {
                sum_sq += v * v;
            }
            let r = (sum_sq / ((s1 - s0) as f32) + 1e-10).sqrt();
            env_curve[fi] = r;
            if r > env_max {
                env_max = r;
            }
        }
    }
    if env_max > 1e-6 {
        for v in &mut env_curve {
            *v /= env_max;
        }
    }

    let early_rms = (env_curve[0] + env_curve[1] + env_curve[2]) / 3.0;
    let late_rms = env_curve[6..14].iter().sum::<f32>() / 8.0;
    let decay_ratio = late_rms / early_rms.max(1e-6);

    let far_tail_curve = if n >= (0.80 * sr as f64).round() as usize {
        let hop_far = ((0.200 * sr as f64).round() as usize).max(1);
        let start_far = (0.400 * sr as f64).round() as usize;
        let mut ft = [0.0f32; 6];
        for fi in 0..6 {
            let s0 = start_far + fi * hop_far;
            let s1 = (s0 + hop_far).min(n);
            if s1 > s0 {
                let mut sum_sq = 0.0f32;
                for &v in &w_norm[s0..s1] {
                    sum_sq += v * v;
                }
                let r = (sum_sq / ((s1 - s0) as f32) + 1e-10).sqrt();
                ft[fi] = if env_max > 1e-6 { r / env_max } else { r };
            }
        }
        Some(ft)
    } else {
        None
    };

    let (am_chatter, hf_band_chatter) = compute_chatter_metrics(&w_norm, sr);
    let (f0_curve, centroid_curve) = compute_trajectory_curves(&w_norm, sr);

    let fine_max_n = ((0.35 * sr as f64).round() as usize).min(n);
    let fine_fft = 4096usize;
    let mut fine_pow_sum = [0.0f32; FINE_SPEC_BINS];
    let fine_step = ((fine_max_n.saturating_sub(fine_fft)) / 3).max(fine_fft / 2).max(1);
    let mut s0_f = 0usize;
    let mut f_cnt = 0usize;
    while s0_f < fine_max_n && f_cnt < 4 {
        let s1_f = (s0_f + fine_fft).min(fine_max_n);
        if s1_f > s0_f + 32 {
            let (p_bins, _) = extract_log48_frame_pow_and_peak(&w_norm[s0_f..s1_f], sr, fine_fft);
            for bi in 0..FINE_SPEC_BINS {
                fine_pow_sum[bi] += p_bins[bi];
            }
            f_cnt += 1;
        }
        s0_f += fine_step;
    }
    let mut fine_spec_db = [0.0f32; FINE_SPEC_BINS];
    let mut fine_max_db = f32::NEG_INFINITY;
    let inv_fc = 1.0 / (f_cnt.max(1) as f32);
    for bi in 0..FINE_SPEC_BINS {
        let db = 10.0 * (fine_pow_sum[bi] * inv_fc + 1e-10).log10();
        fine_spec_db[bi] = db;
        if db > fine_max_db {
            fine_max_db = db;
        }
    }
    for bi in 0..FINE_SPEC_BINS {
        fine_spec_db[bi] = (fine_spec_db[bi] - fine_max_db).clamp(-48.0, 0.0);
    }

    DrumAudioFeatures {
        peak,
        erb_trans,
        erb_body,
        erb_tail,
        fine_spec_db,
        env_curve,
        far_tail_curve,
        centroid_trans,
        centroid_body,
        flatness_trans,
        flatness_body,
        crest_trans,
        crest_body,
        band_ratios,
        decay_ratio,
        am_chatter,
        hf_band_chatter,
        f0_curve,
        centroid_curve,
    }
}

fn compute_trajectory_curves(w_norm: &[f32], sr: u32) -> ([f32; 8], [f32; 8]) {
    let n = w_norm.len();
    let max_n = ((0.70 * sr as f64).round() as usize).min(n);
    if max_n < 128 {
        return ([0.0; 8], [0.0; 8]);
    }
    let fft_len = (max_n / 5)
        .clamp(512, 2048)
        .next_power_of_two()
        .clamp(512, 2048);
    let half = fft_len / 2;

    let mut frame_rms = [0.0f32; 8];
    let mut frame_bounds = [(0usize, 0usize); 8];
    let mut max_rms = 0.0f32;
    for k in 0..8 {
        let center = (((k as f64) + 0.5) * (max_n as f64) / 8.0).round() as usize;
        let s0 = center.saturating_sub(half).min(max_n.saturating_sub(1));
        let s1 = (s0 + fft_len).min(max_n);
        frame_bounds[k] = (s0, s1);
        if s1 > s0 {
            let mut sum_sq = 0.0f32;
            for &v in &w_norm[s0..s1] {
                sum_sq += v * v;
            }
            let r = (sum_sq / ((s1 - s0) as f32) + 1e-12).sqrt();
            frame_rms[k] = r;
            if r > max_rms {
                max_rms = r;
            }
        }
    }
    if max_rms <= 1e-6 {
        return ([0.0; 8], [0.0; 8]);
    }

    // Active frames: rms > 5% peak (on w_norm, peak == 1.0; guard with 0.05 * max_rms floor for spiky hits)
    let active_thresh = (0.05 * max_rms).max(0.015);
    let fft = get_drum_fft(fft_len);
    let mut in_buf = fft.make_input_vec();
    let mut out_buf = fft.make_output_vec();
    let mut scratch = fft.make_scratch_vec();
    let df = sr as f64 / fft_len as f64;
    let max_freq = sr as f64 * 0.46;

    let mut f0_curve = [0.0f32; 8];
    let mut centroid_curve = [0.0f32; 8];

    for k in 0..8 {
        if frame_rms[k] <= active_thresh {
            continue;
        }
        let (s0, s1) = frame_bounds[k];
        let seg_len = s1.saturating_sub(s0);
        if seg_len < 16 {
            continue;
        }
        let denom = (seg_len - 1) as f32;
        for i in 0..seg_len {
            let win = 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos();
            in_buf[i] = w_norm[s0 + i] * win;
        }
        for v in &mut in_buf[seg_len..] {
            *v = 0.0;
        }
        let _ = fft.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);

        let n_bins = out_buf.len();
        let mut tot_p = 0.0f64;
        let mut sum_fp = 0.0f64;
        let mut p_max = 0.0f32;
        let mut b_peak = 0usize;
        let mut valid_bins = 0usize;
        let mut spec_pow = vec![0.0f32; n_bins];
        for (b, c) in out_buf.iter().enumerate() {
            let f = (b as f64) * df;
            let p = c.re * c.re + c.im * c.im;
            spec_pow[b] = p;
            if f >= 30.0 && f <= max_freq {
                let pv = p + 1e-12;
                tot_p += pv as f64;
                sum_fp += f * (pv as f64);
                valid_bins += 1;
                if p > p_max {
                    p_max = p;
                    b_peak = b;
                }
            }
        }
        let cent_hz = (sum_fp / tot_p.max(1e-12)) as f32;
        centroid_curve[k] = cent_hz.max(30.0).log2();

        let thresh = (p_max * 1e-3).max(1e-12);
        let mut log_sum = 0.0f64;
        let mut lin_sum = 0.0f64;
        let mut act_cnt = 0usize;
        for b in 0..n_bins {
            let f = (b as f64) * df;
            if f >= 30.0 && f <= max_freq {
                let pv = spec_pow[b] + 1e-12;
                if pv >= thresh {
                    log_sum += (pv as f64).ln();
                    lin_sum += pv as f64;
                    act_cnt += 1;
                }
            }
        }
        let flatness = if act_cnt >= 4 {
            let gmean = (log_sum / act_cnt as f64).exp();
            let amean = (lin_sum / act_cnt as f64).max(1e-12);
            (gmean / amean).clamp(0.0, 1.0) as f32
        } else {
            1.0
        };
        let mean_p = (tot_p / (valid_bins.max(1) as f64)) as f32;
        let crest_ratio = p_max / mean_p.max(1e-12);

        if flatness < 0.30 && crest_ratio > 15.0 && b_peak >= 1 && p_max > 1e-9 {
            let b_interp = if b_peak + 1 < n_bins {
                let y0 = (spec_pow[b_peak - 1] + 1e-12).ln() as f64;
                let y1 = (spec_pow[b_peak] + 1e-12).ln() as f64;
                let y2 = (spec_pow[b_peak + 1] + 1e-12).ln() as f64;
                let denom_p = y0 - 2.0 * y1 + y2;
                if denom_p.abs() > 1e-9 {
                    let delta = (0.5 * (y0 - y2) / denom_p).clamp(-0.5, 0.5);
                    (b_peak as f64) + delta
                } else {
                    b_peak as f64
                }
            } else {
                b_peak as f64
            };
            let f_peak = (b_interp * df).clamp(30.0, max_freq) as f32;
            f0_curve[k] = f_peak.log2();
        }
    }

    (f0_curve, centroid_curve)
}

pub fn compute_drum_patch_loss(
    ref_feat: &DrumAudioFeatures,
    cand_feat: &DrumAudioFeatures,
    cand_genome: Option<&SidGenome>,
) -> f32 {
    if cand_feat.peak < 1e-4 {
        return 10.0;
    }

    let d_trans = ref_feat
        .erb_trans
        .iter()
        .zip(cand_feat.erb_trans.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_body = ref_feat
        .erb_body
        .iter()
        .zip(cand_feat.erb_body.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_tail = ref_feat
        .erb_tail
        .iter()
        .zip(cand_feat.erb_tail.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_fine = ref_feat
        .fine_spec_db
        .iter()
        .zip(cand_feat.fine_spec_db.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / ((FINE_SPEC_BINS as f32) * 16.0);

    let d_env_punch = (0..5)
        .map(|i| (ref_feat.env_curve[i] - cand_feat.env_curve[i]).abs())
        .sum::<f32>()
        / 5.0;
    let d_env_tail = (5..20)
        .map(|i| (ref_feat.env_curve[i] - cand_feat.env_curve[i]).abs())
        .sum::<f32>()
        / 15.0;
    let d_env_far = match (&ref_feat.far_tail_curve, &cand_feat.far_tail_curve) {
        (Some(rf), Some(cf)) => (0..6).map(|i| (rf[i] - cf[i]).abs()).sum::<f32>() / 6.0,
        _ => 0.0,
    };
    let d_dec = (ref_feat.decay_ratio - cand_feat.decay_ratio).abs();

    let c_ref_t = ref_feat.centroid_trans.max(40.0);
    let c_cnd_t = cand_feat.centroid_trans.max(40.0);
    let c_ref_b = ref_feat.centroid_body.max(40.0);
    let c_cnd_b = cand_feat.centroid_body.max(40.0);
    let d_cent_t = (c_cnd_t / c_ref_t).log2().abs() / 2.5;
    let d_cent_b = (c_cnd_b / c_ref_b).log2().abs() / 2.5;

    let ref_flat_b = ref_feat.flatness_body;
    let d_flat_t = (ref_feat.flatness_trans - cand_feat.flatness_trans).abs();
    let d_flat_b = (ref_flat_b - cand_feat.flatness_body).abs();
    let d_crest_t = (ref_feat.crest_trans - cand_feat.crest_trans).abs();
    let d_crest_b = (ref_feat.crest_body - cand_feat.crest_body).abs();

    let d_bands = (0..3)
        .map(|i| (ref_feat.band_ratios[i] - cand_feat.band_ratios[i]).abs())
        .sum::<f32>()
        / 3.0;

    let d_am_chatter = (cand_feat.am_chatter - ref_feat.am_chatter - 0.03).max(0.0);
    let d_am_missing = if ref_feat.am_chatter > 0.12 {
        (ref_feat.am_chatter * 0.70 - cand_feat.am_chatter).max(0.0)
    } else {
        0.0
    };
    let d_hf_chatter = (cand_feat.hf_band_chatter - ref_feat.hf_band_chatter - 0.05).max(0.0);

    // 8-point time-resolved centroid & tonal f0 trajectory + slope/delta matching
    let mut cent_lvl_sum = 0.0f32;
    let mut cent_lvl_cnt = 0usize;
    let mut f0_lvl_sum = 0.0f32;
    let mut f0_lvl_cnt = 0usize;
    for k in 0..8 {
        let rc = ref_feat.centroid_curve[k];
        if rc > 0.0 {
            let cc = cand_feat.centroid_curve[k];
            cent_lvl_sum += if cc > 0.0 {
                (cc - rc).abs() / 2.5
            } else {
                1.0
            };
            cent_lvl_cnt += 1;
        }
        let rf = ref_feat.f0_curve[k];
        if rf > 0.0 {
            let cf = cand_feat.f0_curve[k];
            f0_lvl_sum += if cf > 0.0 {
                (cf - rf).abs() / 2.0
            } else {
                1.0
            };
            f0_lvl_cnt += 1;
        }
    }
    let d_cent_traj = if cent_lvl_cnt > 0 {
        cent_lvl_sum / (cent_lvl_cnt as f32)
    } else {
        0.0
    };
    let d_f0_traj = if f0_lvl_cnt > 0 {
        f0_lvl_sum / (f0_lvl_cnt as f32)
    } else {
        0.0
    };

    let mut cent_slp_sum = 0.0f32;
    let mut cent_slp_cnt = 0usize;
    let mut f0_slp_sum = 0.0f32;
    let mut f0_slp_cnt = 0usize;
    for k in 0..7 {
        let rc0 = ref_feat.centroid_curve[k];
        let rc1 = ref_feat.centroid_curve[k + 1];
        if rc0 > 0.0 && rc1 > 0.0 {
            let ref_d = rc1 - rc0;
            let cc0 = cand_feat.centroid_curve[k];
            let cc1 = cand_feat.centroid_curve[k + 1];
            let cand_d = if cc0 > 0.0 && cc1 > 0.0 {
                cc1 - cc0
            } else {
                0.0
            };
            cent_slp_sum += (cand_d - ref_d).abs() / 1.5;
            cent_slp_cnt += 1;
        }
        let rf0 = ref_feat.f0_curve[k];
        let rf1 = ref_feat.f0_curve[k + 1];
        if rf0 > 0.0 && rf1 > 0.0 {
            let ref_d = rf1 - rf0;
            let cf0 = cand_feat.f0_curve[k];
            let cf1 = cand_feat.f0_curve[k + 1];
            let cand_d = if cf0 > 0.0 && cf1 > 0.0 {
                cf1 - cf0
            } else {
                0.0
            };
            f0_slp_sum += (cand_d - ref_d).abs() / 1.0;
            f0_slp_cnt += 1;
        }
    }
    let d_cent_slope = if cent_slp_cnt > 0 {
        cent_slp_sum / (cent_slp_cnt as f32)
    } else {
        0.0
    };
    let d_f0_slope = if f0_slp_cnt > 0 {
        f0_slp_sum / (f0_slp_cnt as f32)
    } else {
        0.0
    };

    let mut tonal_noise_pen = 0.0f32;
    if let Some(g) = cand_genome {
        if ref_flat_b >= 0.20 {
            let n = (g.wt_len as usize).min(16);
            let non_delay_waves: Vec<u8> = (0..n)
                .filter(|&i| (0x10..0xF0).contains(&g.wt_wave[i]))
                .map(|i| g.wt_wave[i] & 0xF0)
                .collect();
            if non_delay_waves.last().copied() != Some(0x80) {
                tonal_noise_pen += 1.60;
            }
            if !non_delay_waves.iter().any(|&w| w == 0x80) {
                tonal_noise_pen += 1.00;
            }
        }
    }

    let ref_body_peak = ref_feat
        .erb_body
        .iter()
        .copied()
        .fold(0.0f32, f32::max);
    let ref_trans_peak = ref_feat
        .erb_trans
        .iter()
        .copied()
        .fold(0.0f32, f32::max);
    let mut max_invented_band = 0.0f32;
    let mut max_missing_band = 0.0f32;
    let mut max_band_dev = 0.0f32;
    for b in 0..24 {
        let rl = ref_feat.erb_body[b];
        let cl = cand_feat.erb_body[b];
        if cl > rl {
            let quiet_w = ((ref_body_peak - rl) / 6.0).clamp(0.0, 1.0);
            let ex = ((cl - rl) / 16.0) * quiet_w;
            if ex > max_invented_band {
                max_invented_band = ex;
            }
        } else if rl > cl && ref_body_peak > 1e-3 {
            let prom_w = (1.0 - (ref_body_peak - rl) / 14.0).clamp(0.0, 1.0);
            let miss = ((rl - cl) / 16.0) * prom_w;
            if miss > max_missing_band {
                max_missing_band = miss;
            }
        }
        let body_dev = (rl - cl).abs() / 16.0;
        if body_dev > max_band_dev {
            max_band_dev = body_dev;
        }

        let rlt = ref_feat.erb_trans[b];
        let clt = cand_feat.erb_trans[b];
        if rlt > clt && ref_trans_peak > 1e-3 {
            let prom_wt = (1.0 - (ref_trans_peak - rlt) / 14.0).clamp(0.0, 1.0);
            let miss_t = ((rlt - clt) / 16.0) * prom_wt;
            if miss_t > max_missing_band {
                max_missing_band = miss_t;
            }
        }
        let trans_dev = (rlt - clt).abs() / 16.0;
        if trans_dev > max_band_dev {
            max_band_dev = trans_dev;
        }
    }

    let tonal_f0_w = ((0.22 - ref_flat_b) / 0.07).clamp(0.0, 1.0);

    #[inline]
    fn pearson_corr_slices(a_slices: &[&[f32]], b_slices: &[&[f32]]) -> f32 {
        let mut sum_a = 0.0f32;
        let mut sum_b = 0.0f32;
        let mut n = 0usize;
        for (sa, sb) in a_slices.iter().zip(b_slices.iter()) {
            for (&va, &vb) in sa.iter().zip(sb.iter()) {
                sum_a += va;
                sum_b += vb;
                n += 1;
            }
        }
        if n == 0 {
            return 1.0;
        }
        let inv_n = 1.0 / (n as f32);
        let mean_a = sum_a * inv_n;
        let mean_b = sum_b * inv_n;
        let mut cov = 0.0f32;
        let mut var_a = 0.0f32;
        let mut var_b = 0.0f32;
        for (sa, sb) in a_slices.iter().zip(b_slices.iter()) {
            for (&va, &vb) in sa.iter().zip(sb.iter()) {
                let da = va - mean_a;
                let db = vb - mean_b;
                cov += da * db;
                var_a += da * da;
                var_b += db * db;
            }
        }
        let denom = (var_a * var_b).sqrt();
        if denom > 1e-6 {
            (cov / denom).clamp(-1.0, 1.0)
        } else {
            0.0
        }
    }

    let r_erb = pearson_corr_slices(
        &[&ref_feat.erb_trans, &ref_feat.erb_body, &ref_feat.erb_tail],
        &[&cand_feat.erb_trans, &cand_feat.erb_body, &cand_feat.erb_tail],
    );
    let r_fine = pearson_corr_slices(&[&ref_feat.fine_spec_db], &[&cand_feat.fine_spec_db]);
    let d_corr_erb = 1.0 - r_erb.max(0.0);
    let d_corr_fine = 1.0 - r_fine.max(0.0);

    1.25 * d_trans
        + 1.35 * d_body
        + 0.55 * d_tail
        + 0.55 * d_fine
        + 2.60 * d_env_punch
        + 1.00 * d_env_tail
        + 2.20 * d_env_far
        + 0.45 * d_dec
        + 0.70 * d_cent_t
        + 1.40 * d_cent_b
        + 1.60 * d_flat_t
        + 1.40 * d_flat_b
        + 1.10 * d_crest_t
        + 1.00 * d_crest_b
        + 1.80 * d_bands
        + 2.50 * d_am_chatter
        + 1.80 * d_am_missing
        + 2.50 * d_hf_chatter
        + 0.65 * d_cent_traj
        + 0.85 * d_cent_slope
        + tonal_f0_w * (0.90 * d_f0_traj + 1.25 * d_f0_slope)
        + 1.80 * max_invented_band
        + 1.40 * max_missing_band
        + 0.45 * max_band_dev * max_band_dev
        + 1.35 * d_corr_erb
        + 0.75 * d_corr_fine
        + tonal_noise_pen
}

pub fn sanitize_drum_genome(g: &mut SidGenome, eff_pitch: i32, multispeed: i32) {
    let ms = multispeed.max(0);
    let (gt_hr, _) = compute_physical_gatetimers(ms);

    let a_nib = ((g.ad >> 4) & 0x0F).min(8);
    let d_nib = g.ad & 0x0F;
    let s_nib = (g.sr >> 4) & 0x0F;
    let r_nib = g.sr & 0x0F;
    g.ad = (a_nib << 4) | d_nib;
    g.sr = (s_nib << 4) | r_nib;
    g.gatetimer = gt_hr;
    g.firstwave = if g.firstwave == 0xFF { 0xFF } else { 0x09 };
    if g.vibdelay > 0 {
        g.vibdelay = g.vibdelay.clamp(1, 20);
        g.vib_cmp = g.vib_cmp.clamp(2, 12);
        g.vib_shift = g.vib_shift.clamp(1, 7);
    } else {
        g.vibdelay = 0;
    }
    g.ring_mod_ratio = if g.ring_mod_ratio.is_finite() {
        g.ring_mod_ratio.clamp(0.35, 14.0)
    } else {
        1.498
    };

    let c_note = (eff_pitch - 12).clamp(0, 95);
    let max_safe_rel = (95 - c_note).clamp(0, 36) as u8;
    let raw_len = (g.wt_len as usize).min(16);
    let mut clean_wt: Vec<(u8, u8)> = Vec::with_capacity(16);

    if raw_len == 0 {
        clean_wt.push((0x81, 0xCA));
        clean_wt.push((0x11, 0x00));
    } else {
        for i in 0..raw_len {
            let mut wb = g.wt_wave[i];
            let mut nb = g.wt_note[i];
            if wb <= 0x0F {
                wb = wb.clamp(1, 15);
                nb = 0x80;
            } else if wb >= 0xF0 {
                // GT2 commands (0xF1/0xF2 porta, 0xF5/0xF6 ADSR, 0xF7 wave): keep wb and nb intact
                if (wb & 0x0F) == 0x05 {
                    nb &= 0x0F;
                }
            } else {
                // Waveform byte (0x10..0xEF): preserve RingMod (0x04) & Hard-Sync (0x02) bits
                if nb == 0x80 {
                    // keep unchanged
                } else if nb < 0x80 {
                    nb = nb.min(max_safe_rel);
                } else {
                    let abs_n = (nb & 0x7F).clamp(6, 95);
                    nb = 0x80 | abs_n;
                }
            }
            clean_wt.push((wb, nb));
        }
    }

    if clean_wt.is_empty() || !clean_wt.iter().any(|&(w, _)| (0x10..0xF0).contains(&w)) {
        clean_wt.clear();
        clean_wt.push((0x81, 0xCA));
        clean_wt.push((0x11, 0x00));
    }

    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    g.wt_len = clean_wt.len() as u8;
    for (i, &(w, n)) in clean_wt.iter().enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = n;
    }

    if g.wt_loop >= 0 {
        let lp_i = g.wt_loop as usize;
        if lp_i < clean_wt.len()
            && clean_wt[lp_i..]
                .iter()
                .any(|&(w, _)| (0x10..0xF0).contains(&w))
        {
            g.wt_loop = lp_i as i8;
        } else {
            g.wt_loop = -1;
        }
    } else {
        g.wt_loop = -1;
    }

    sanitize_pulsetable(g);
}

#[allow(clippy::too_many_arguments)]
fn make_drum_genome(
    wt_rows: &[(u8, u8)],
    pw_val: u16,
    wt_loop: i8,
    ad_v: u8,
    sr_v: u8,
    gt_hr: u8,
    ring_mod_ratio: f32,
    eff_pitch: i32,
    ms: i32,
) -> SidGenome {
    let mut g = SidGenome::default();
    g.role_ch = 2;
    g.ad = ad_v;
    g.sr = sr_v;
    g.wt_len = wt_rows.len().min(16) as u8;
    g.wt_loop = wt_loop;
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, n)) in wt_rows.iter().take(16).enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = n;
    }
    g.pt_init = pw_val;
    g.pt_att_ticks = 0;
    g.pt_att_delta = 0;
    g.pt_lfo_ticks = 0;
    g.pt_lfo_speed = 0;
    g.vibdelay = 0;
    g.vib_cmp = 4;
    g.vib_shift = 4;
    g.gatetimer = gt_hr;
    g.firstwave = 0x09;
    g.ring_mod_ratio = ring_mod_ratio;
    sanitize_drum_genome(&mut g, eff_pitch, ms);
    g
}

pub fn build_drum_candidate_genomes(eff_pitch: i32, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let d1 = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d2 = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d_shim = ((0.75 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;

    let mut archetypes: Vec<(Vec<(u8, u8)>, u16, i8)> = vec![
        // 1. Bass Drum / Kick (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xB8), (0x11, 0x98), (0x11, 0x90), (0x11, 0x8A)], 0x0400, -1),
        (vec![(0x81, 0xC2), (0x41, 0x9E), (0x11, 0x96), (0x11, 0x8F), (0x11, 0x8A), (0x11, 0x86)], 0x0600, -1),
        (vec![(0x81, 0xBC), (0x21, 0x96), (0x11, 0x8E), (0x11, 0x88)], 0x0400, -1),
        (vec![(0x11, 0xA0), (0x11, 0x96), (0x11, 0x8E), (0x11, 0x89), (0x11, 0x86)], 0x0400, -1),
        (vec![(0x81, 0xBC), (0x11, 0x9C), (0xF2, p_spd(0x48))], 0x0400, -1),
        (vec![(0x81, 0xC0), (0x11, 0xA0), (0xF2, p_spd(0x64)), (d4, 0x80), (0xF2, p_spd(0x12))], 0x0400, -1),
        (vec![(0x11, 0xA2), (0xF2, p_spd(0x58)), (d4, 0x80), (0xF2, p_spd(0x10))], 0x0400, -1),
        (vec![(0x81, 0xC4), (0x41, 0xA2), (0x11, 0x96), (0xF2, p_spd(0x40))], 0x0600, -1),
        // 2. Toms / Floor Tom / Conga / Bongo (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xC0), (0x11, 0xA4), (0x11, 0x9C), (0x11, 0x95), (0x11, 0x90), (0x11, 0x8C)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0xAC), (0x11, 0xA4), (0x11, 0x9D), (0x11, 0x98)], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB4), (0x11, 0xAC), (0x11, 0xA5), (0x11, 0xA0)], 0x0500, -1),
        (vec![(0x81, 0xD2), (0x11, 0xB8), (0x11, 0xB1), (0x11, 0xAD)], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x41, 0xA8), (0x11, 0xA0), (0x11, 0x98), (0x11, 0x92)], 0x0680, -1),
        (vec![(0x81, 0xCE), (0x41, 0xB2), (0x11, 0xAA), (0x11, 0xA3)], 0x0680, -1),
        (vec![(0x11, 0xAC), (0x11, 0xA3), (0x11, 0x9E)], 0x0500, -1),
        (vec![(0x11, 0xB6), (0x11, 0xAE), (0x11, 0xA9)], 0x0500, -1),
        (vec![(0x51, 0xB0), (0x11, 0xA6), (0x11, 0xA2)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0x0C), (0x11, 0x05), (0x11, 0x00)], 0x0500, -1),
        (vec![(0x81, 0xC4), (0x11, 0xA6), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x08))], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x11, 0xAE), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x06))], 0x0500, -1),
        (vec![(0x81, 0xCE), (0x11, 0xB4), (0xF2, p_spd(0x44)), (d4, 0x80), (0xF2, p_spd(0x04))], 0x0500, -1),
        // 3. Snare / Clap / Rimshot
        (vec![(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1),
        (vec![(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE), (0x11, 0xA4), (0x81, 0xC8)], 0x0540, -1),
        (vec![(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 4),
        (vec![(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0), (0x11, 0x9E), (0x81, 0xCC)], 0x0500, -1),
        (vec![(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1),
        (vec![(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x41, 0xA6), (0x81, 0xB4)], 0x0500, -1),
        // 4. Cymbal / Hi-Hat / Tambourine / Shaker (clean noise + noise-shimmer)
        (vec![(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1),
        (vec![(0x81, 0xE2), (0x81, 0xDA), (0x81, 0xDF)], 0x0400, 0),
        (vec![(0x81, 0xDF), (0x81, 0xD6), (0x81, 0xDC), (0x81, 0xD2)], 0x0400, 1),
        (vec![(0x81, 0xDC), (0x81, 0xD2), (0x81, 0xD8), (0x81, 0xCE)], 0x0400, 1),
        (vec![(0x81, 0xDE), (0x51, 0xD4), (0x81, 0xDA), (0x81, 0xD4)], 0x0380, 2),
        (vec![(0x81, 0xDF), (0x81, 0xD8), (0x81, 0xDD)], 0x0400, 1),
        (vec![(0x81, 0xD6), (0x51, 0xCA), (0x81, 0xD0)], 0x0480, -1),
        (vec![(0x81, 0xDD)], 0x0400, -1),
        // 5. Triangle / Cowbell / Woodblock / Claves
        (vec![(0x51, 0xDA), (0x11, 0xD4)], 0x0380, -1),
        (vec![(0x51, 0xCE), (0x11, 0xC8)], 0x0400, -1),
        (vec![(0x41, 0xC6), (0x11, 0xBE)], 0x0300, -1),
        (vec![(0x11, 0xD8), (0x11, 0xD2)], 0x0400, -1),
        (vec![(0x81, 0xD8), (0x51, 0xCE), (0x11, 0xC8)], 0x0380, -1),
        (vec![(0x51, 0xBC), (0x11, 0xB4)], 0x0480, -1),
        // 6. Rising Pitch-Sweep (0xF1 Portamento Up: Cuica / Timbale / Agogo / Whistle / Rising Tom)
        (vec![(0x11, 0xB0), (0xF1, p_spd(0x38))], 0x0500, -1),
        (vec![(0x11, 0xB8), (0xF1, p_spd(0x48)), (d4, 0x80), (0xF1, p_spd(0x10))], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB6), (0xF1, p_spd(0x30))], 0x0500, -1),
        (vec![(0x21, 0xB4), (0xF1, p_spd(0x28))], 0x0500, -1),
        (vec![(0x51, 0xBC), (0xF1, p_spd(0x24))], 0x0400, -1),
        (vec![(0x11, 0xC4), (d2, 0x80), (0xF1, p_spd(0x34))], 0x0400, -1),
        // 7. Ratchet / Scrape / Rattle (Guiro / Vibraslap / Tambourine)
        (vec![(0x81, 0xD8), (d1, 0x80), (0x80, 0x00), (d1, 0x80), (0x81, 0xDE), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
        (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xC8), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0500, 0),
        (vec![(0x81, 0xDC), (0xF1, p_spd(0x20)), (d2, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
    ];

    if ms >= 2 {
        let d_kick = ((0.5 * ms_scale).round() as i32).clamp(1, 15) as u8;
        archetypes.extend([
            (vec![(0x81, 0xC8), (d_kick, 0x80), (0x41, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0600, -1),
            (vec![(0x81, 0xC6), (d_kick, 0x80), (0x21, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x41, 0x9E), (d1, 0x80), (0x11, 0x94), (d1, 0x80), (0x11, 0x8C)], 0x0600, -1),
            (vec![(0x81, 0xC0), (d1, 0x80), (0x21, 0x98), (d1, 0x80), (0x11, 0x90), (d1, 0x80), (0x11, 0x88)], 0x0500, -1),
            (vec![(0x81, 0xBC), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x92), (d1, 0x80), (0x11, 0x8A), (0x11, 0x86)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x11, 0xA6), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x93), (0x11, 0x8E)], 0x0500, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x41, 0xAC), (d1, 0x80), (0x11, 0xA2), (d1, 0x80), (0x11, 0x98)], 0x0680, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x11, 0xB2), (d1, 0x80), (0x11, 0xA8), (d1, 0x80), (0x11, 0xA0)], 0x0500, -1),
            (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xAA), (d1, 0x80), (0x81, 0xCE), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 6),
            (vec![(0x81, 0xD2), (0x41, 0xA8), (d1, 0x80), (0x81, 0xD0), (0x11, 0xA2), (d1, 0x80), (0x81, 0xC8)], 0x0540, -1),
            (vec![(0x81, 0xD8), (d1, 0x80), (0x41, 0xAE), (d1, 0x80), (0x81, 0xD4)], 0x0380, -1),
            (vec![(0x81, 0xDF), (d_shim, 0x80), (0x81, 0xD6), (d_shim, 0x80), (0x81, 0xDC), (d_shim, 0x80)], 0x0400, 2),
            (vec![(0x81, 0xDC), (d2, 0x80), (0x51, 0xD2), (0x81, 0xDA), (d_shim, 0x80), (0x81, 0xD2), (d_shim, 0x80)], 0x0380, 3),
            (vec![(0x51, 0xD8), (d1, 0x80), (0x11, 0xD2)], 0x0380, -1),
            (vec![(0x51, 0xCE), (d1, 0x80), (0x11, 0xC8)], 0x0400, -1),
        ]);
    }

    let env_triplets: [(u8, u8); 6] = [
        (0x02, 0x02),
        (0x04, 0x04),
        (0x07, 0x26),
        (0x08, 0x27),
        (0x09, 0x19),
        (0x0A, 0x0A),
    ];

    let rm_waves: [u8; 9] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57, 0x35, 0x65, 0x75];
    let rm_notes: [u8; 8] = [0xB4, 0xBA, 0xC0, 0xC6, 0xCE, 0xD6, 0xDC, 0xE2];
    let rm_ratios: [f32; 13] = [0.55, 0.667, 0.707, 0.85, 1.26, 1.414, 1.587, 1.85, 2.24, 2.756, 3.45, 4.30, 5.12];
    let rm_envs: [(u8, u8); 3] = [(0x06, 0x06), (0x08, 0x08), (0x0A, 0x2A)];

    let mut cands = Vec::with_capacity(
        archetypes.len() * env_triplets.len()
            + rm_waves.len() * rm_notes.len() * rm_ratios.len() * rm_envs.len()
            + 4 * 3 * rm_ratios.len() * 2
            + 64,
    );
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms,
            ));
        }
    }

    // 5c. Mid-WT Gate-Off (Bit 0 = 0) & Re-Gating (1 -> 0 -> 1) archetypes for transient shaping & Guiro/Vibraslap/Clap
    // 5d. High-Metallic 0x81-Strike + RingMod Sustain (Open Triangle / Ride Bell / Ride Cymbal)
    for &w_rm in &[0x15u8, 0x55u8, 0x35u8] {
        for &n_rm in &[0xCEu8, 0xD6u8, 0xDCu8, 0xE2u8] {
            for &ratio in &[1.414f32, 2.24f32, 2.756f32, 3.45f32] {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x0Au8, 0x0Au8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xDF), (d1, 0x80), (w_rm, n_rm)],
                        0x0400, -1, ad_v, sr_v, gt_hr, ratio, eff_pitch, ms,
                    ));
                }
            }
        }
    }

    for &(w_on, w_off, n_g) in &[
        (0x81u8, 0x80u8, 0xD2u8),
        (0x41, 0x40, 0xBC),
        (0x11, 0x10, 0xBA),
    ] {
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g)],
            0x0400, -1, 0x03, 0xC4, gt_hr, 1.498, eff_pitch, ms,
        ));
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g), (d1, 0x80), (w_on, n_g)],
            0x0400, 0, 0x02, 0x84, gt_hr, 1.498, eff_pitch, ms,
        ));
    }

    // 5b. Two-stage decay-knee archetypes using 0xF5 (SETAD) & 0xF6 (SETSR)
    for &(w_k, n_k) in &[(0x11u8, 0xB0u8), (0x21, 0xB8), (0x81, 0xD8), (0x51, 0xC2)] {
        for &(ad_init, sr_init, f6_sr) in &[
            (0x03u8, 0xC4u8, 0x24u8),
            (0x02, 0xF3, 0x16),
            (0x04, 0xA6, 0x07),
        ] {
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d2, 0x80), (0xF6, f6_sr)],
                0x0400,
                -1,
                ad_init,
                sr_init,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d1, 0x80), (0xF5, 0x06), (0xF6, f6_sr)],
                0x0400,
                -1,
                0x01,
                0xE5,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 6. Clean metallic RingMod / Hard-Sync sweep (dual inharmonic partials for Cowbell/Bell/Metal)
    for &w in &rm_waves {
        for &note_b in &rm_notes {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &rm_envs {
                    cands.push(make_drum_genome(
                        &[(w, note_b)],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }
    for &w in &[0x15u8, 0x55, 0x13, 0x53] {
        for &note_b in &[0xB8u8, 0xC0, 0xC8] {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x09u8, 0x19u8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xCE), (w, note_b)],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }

    cands
}

#[allow(clippy::too_many_arguments)]
fn eval_drum_at_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let aa_decim = renderer.sr >= 44100;
    let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_ex(
        g,
        eff_pitch,
        gate_sec,
        1.0,
        1,
        true,
        aa_decim,
        Some(target_sec + 0.025),
    );
    let mut wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        filter,
        g.role_ch,
        true,
        aa_decim,
    );
    if wav.len() > n_target {
        wav.truncate(n_target);
    } else if wav.len() < n_target {
        wav.resize(n_target, 0.0);
    }
    let cand_feat = compute_drum_audio_features(&wav, renderer.sr);
    compute_drum_patch_loss(ref_feat, &cand_feat, Some(g))
}

#[inline]
fn drum_dual_gate_identical(g: &SidGenome, gate_long: f64, gate_short: f64) -> bool {
    if (gate_long - gate_short).abs() < 1e-4 {
        return true;
    }
    // When S == 0, D == R, fast attack (A <= 2 -> <= 16 ms < 80 ms), and no mid-WT 0xF5/0xF6 or Gate=0
    // transitions, releasing the gate at 80 ms vs 140 ms clocks the exact same decay/release rate!
    let a = (g.ad >> 4) & 0x0F;
    let d = g.ad & 0x0F;
    let s = (g.sr >> 4) & 0x0F;
    let r = g.sr & 0x0F;
    if s != 0 || d != r || a > 2 {
        return false;
    }
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if w == 0xF5 || w == 0xF6 {
            return false;
        }
        if (0x10..0xF0).contains(&w) && (w & 0x01) == 0 {
            return false;
        }
    }
    true
}

#[allow(clippy::too_many_arguments)]
fn eval_drum_dual_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    if drum_dual_gate_identical(g, gate_long, gate_short) {
        return eval_drum_at_gate(g, filter, eff_pitch, gate_long, n_target, ref_feat, renderer);
    }
    DRUM_GATE_LONG_W * eval_drum_at_gate(g, filter, eff_pitch, gate_long, n_target, ref_feat, renderer)
        + DRUM_GATE_SHORT_W * eval_drum_at_gate(g, filter, eff_pitch, gate_short, n_target, ref_feat, renderer)
}

#[allow(clippy::too_many_arguments)]
fn eval_drum_cands(
    cands: &[SidGenome],
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) -> Vec<f32> {
    let eval_one = |g: &SidGenome| {
        eval_drum_dual_gate(
            g,
            filter,
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            ref_feat,
            renderer,
        )
    };
    if use_par {
        cands.par_iter().map(eval_one).collect()
    } else {
        cands.iter().map(eval_one).collect()
    }
}

fn build_drum_filter_grid() -> Vec<FilterSpec> {
    let mut grid = Vec::with_capacity(64);
    // 1. Highpass (0xC0): crucial for Hi-Hats, Crash, Shaker, Clap crispness (incl. high-cut/high-res)
    for &cut in &[0x18u8, 0x30, 0x48, 0x64, 0x80, 0xA0, 0xC0, 0xDC, 0xF0] {
        for &res in &[0u8, 3, 6, 11, 14] {
            if cut < 0xA0 && res > 8 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 2. Bandpass (0xA0): crucial for Snare body, Clap slap, Cowbell/Woodblock formants, high metal peaks
    for &cut in &[0x24u8, 0x40, 0x5C, 0x78, 0x98, 0xB8, 0xD4, 0xEC] {
        for &res in &[1u8, 4, 7, 11, 14] {
            if cut < 0x98 && res > 8 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 3. Lowpass (0x90): crucial for warm Kick, Tom, muted Cowbell
    for &cut in &[0x18u8, 0x30, 0x4C, 0x6C, 0x90, 0xB8] {
        for &res in &[0u8, 3, 6] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4. HP+BP combo (0xE0): crisp focused metallic shimmer (incl. high-cut/high-res)
    for &cut in &[0x30u8, 0x50, 0x70, 0x94, 0xBC, 0xE0, 0xF2] {
        for &res in &[1u8, 4, 10, 14] {
            if cut < 0x94 && res > 6 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xE0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4b. LP+HP Notch (0xD0): simultaneous low shell + high sizzle (Snare, Pedal HH)
    for &cut in &[0x28u8, 0x48, 0x68, 0x8C, 0xB4, 0xD8] {
        for &res in &[1u8, 5, 11] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xD0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4c. LP+BP (0xB0) & LP+BP+HP All-Sum (0xF0): resonant body formants
    for &(mode, cut, res) in &[
        (0xB0u8, 0x2Cu8, 4u8),
        (0xB0, 0x4C, 7),
        (0xB0, 0x74, 10),
        (0xB0, 0xA0, 12),
        (0xF0, 0x40, 6),
        (0xF0, 0x78, 10),
        (0xF0, 0xB0, 13),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut,
            filt_res: res,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        });
    }
    // 5. Dynamic Filter-Envelope Sweeps across LP, BP, HP, HP+BP, LP+BP, Notch
    let mode_sweeps: [(u8, u8, u8, i8); 18] = [
        // Closing / Opening LP (0x90)
        (0x90, 0x88, 7, -14),
        (0x90, 0xB8, 10, -13),
        (0x90, 0xD8, 8, -18),
        (0x90, 0x16, 8, 10),
        (0x90, 0x20, 12, 9),
        (0x90, 0x2C, 8, 16),
        // Closing / Opening BP (0xA0)
        (0xA0, 0xA0, 8, -13),
        (0xA0, 0xC8, 8, -14),
        (0xA0, 0x20, 8, 11),
        (0xA0, 0x30, 8, 14),
        // HP (0xC0) & HP+BP (0xE0) transient sweeps
        (0xC0, 0xC0, 7, -12),
        (0xC0, 0x40, 8, 14),
        (0xE0, 0xD8, 7, -12),
        (0xE0, 0x58, 8, 12),
        // LP+BP (0xB0) & Notch (0xD0) sweeps
        (0xB0, 0xA8, 8, -12),
        (0xB0, 0x24, 8, 12),
        (0xD0, 0xB8, 8, -11),
        (0xD0, 0x38, 8, 11),
    ];
    for &(mode, start_c, ticks, step) in &mode_sweeps {
        for &res in &[3u8, 8, 12] {
            let mut fs = FilterSpec {
                filt_enabled: 1,
                filt_mode: mode,
                filt_res: res,
                filt_voice_mask: 0x07,
                filt_env_start: start_c,
                filt_env_ticks: ticks,
                filt_env_step: step,
                ..FilterSpec::default()
            };
            sanitize_drum_filter(&mut fs);
            grid.push(fs);
        }
    }
    // 6. Filter-LFO shimmer presets (Vibraslap, Guiro, Tambourine, Ride)
    for &(mode, cut, res, lfo_t, lfo_s) in &[
        (0xA0u8, 0x70u8, 9u8, 8u8, 4u8),
        (0xC0, 0x88, 8, 6, 5),
        (0xE0, 0x98, 10, 8, 4),
        (0xD0, 0x60, 7, 10, 3),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut,
            filt_res: res,
            filt_voice_mask: 0x07,
            filt_lfo_ticks: lfo_t,
            filt_lfo_speed: lfo_s,
            ..FilterSpec::default()
        });
    }
    // 7. 2-Stage GT2 Filter Tables (Mid-Note Filter-Bypass / Mode- & Resonance-Switch)
    for &(s1_mode, s1_cut, s1_res, delay, s2_mode, s2_cut, s2_res) in &[
        // Frame 0..1 DRY Bypass (sharp transient) -> LP/BP body
        (0x00u8, 0x80u8, 0u8, 1u8, 0x90u8, 0x3Cu8, 5u8),
        (0x00, 0x80, 0, 2, 0x90, 0x48, 6),
        (0x00, 0x80, 0, 1, 0xA0, 0x64, 8),
        // Frame 0..1 HP/BP (crisp transient) -> LP / Notch body
        (0xC0, 0x90, 6, 1, 0x90, 0x40, 4),
        (0xE0, 0xA8, 9, 2, 0xD0, 0x58, 6),
        (0xA0, 0x88, 8, 2, 0x90, 0x34, 5),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: s1_mode,
            filt_cutoff: s1_cut,
            filt_res: s1_res,
            filt_voice_mask: 0x07,
            filt_stage2_delay: delay,
            filt_stage2_mode: s2_mode,
            filt_stage2_cutoff: s2_cut,
            filt_stage2_res_mask: (s2_res << 4) | 0x07,
            ..FilterSpec::default()
        });
    }
    grid
}

#[derive(Hash, Eq, PartialEq)]
struct DrumBaseKey {
    ad: u8,
    sr: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 16],
    wt_note: [u8; 16],
    pt_init: u16,
    pt_att_ticks: u8,
    pt_att_delta: i8,
    pt_lfo_ticks: u8,
    pt_lfo_speed: u8,
    rm_bits: u32,
}

fn drum_base_key(g: &SidGenome) -> DrumBaseKey {
    let mut w = [0u8; 16];
    let mut n = [0u8; 16];
    let k = (g.wt_len as usize).min(16);
    w[..k].copy_from_slice(&g.wt_wave[..k]);
    n[..k].copy_from_slice(&g.wt_note[..k]);
    DrumBaseKey {
        ad: g.ad,
        sr: g.sr,
        wt_len: g.wt_len,
        wt_loop: g.wt_loop,
        wt_wave: w,
        wt_note: n,
        pt_init: g.pt_init,
        pt_att_ticks: g.pt_att_ticks,
        pt_att_delta: g.pt_att_delta,
        pt_lfo_ticks: g.pt_lfo_ticks,
        pt_lfo_speed: g.pt_lfo_speed,
        rm_bits: g.ring_mod_ratio.to_bits(),
    }
}

/// Structural WT mutation operator for Joint SA: mutates `wt_wave` (incl. 8580 combo & RM/Sync),
/// inserts/deletes/duplicates rows, inserts/edits `0xF1`/`0xF2` portamento, `0xF5`/`0xF6` ADSR knees,
/// `0x01..0x0F` delays, and `wt_loop`.
fn mutate_drum_wt_structural(g: &mut SidGenome, rng: &mut SmallRng, eff_pitch: i32, ms: i32) {
    const WAVE_POOL: [u8; 22] = [
        0x11, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81,
        0x15, 0x35, 0x55, 0x75, 0x13, 0x53, 0x17, 0x57,
        0x43, 0x83, 0x23, 0x45, 0x47, 0x65,
    ];
    let n = (g.wt_len as usize).clamp(1, 16);
    let choice = rng.random_range(0..8);
    match choice {
        // 0: Mutate waveform byte on an existing waveform row
        0 => {
            let row = rng.random_range(0..n);
            if (0x10..0xF0).contains(&g.wt_wave[row]) {
                g.wt_wave[row] = WAVE_POOL[rng.random_range(0..WAVE_POOL.len())];
            }
        }
        // 1: Insert a delay (0x01..0x06) or duplicate/insert a wave row
        1 if n < 15 => {
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            if rng.random_range(0..2) == 0 {
                g.wt_wave[pos] = rng.random_range(1u8..=5u8);
                g.wt_note[pos] = 0x80;
            } else {
                g.wt_wave[pos] = WAVE_POOL[rng.random_range(0..WAVE_POOL.len())];
                g.wt_note[pos] = 0x80 | rng.random_range(24u8..=88u8);
            }
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 2: Delete a non-essential row (keep at least 1 waveform row)
        2 if n > 2 => {
            let pos = rng.random_range(1..n);
            for j in pos..(n - 1) {
                g.wt_wave[j] = g.wt_wave[j + 1];
                g.wt_note[j] = g.wt_note[j + 1];
            }
            g.wt_wave[n - 1] = 0;
            g.wt_note[n - 1] = 0;
            g.wt_len = (n - 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop = if g.wt_loop as usize >= n - 1 { -1 } else { g.wt_loop - 1 };
            }
        }
        // 3: Insert or tweak 0xF1 / 0xF2 portamento
        3 if n < 15 => {
            let cmd = if rng.random_range(0..2) == 0 { 0xF2u8 } else { 0xF1u8 };
            let spd = rng.random_range(6u8..=160u8);
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            g.wt_wave[pos] = cmd;
            g.wt_note[pos] = spd;
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 4: Insert or tweak 0xF5 / 0xF6 mid-note ADSR knee
        4 if n < 15 => {
            let is_f5 = rng.random_range(0..3) == 0;
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            if is_f5 {
                g.wt_wave[pos] = 0xF5;
                g.wt_note[pos] = rng.random_range(1u8..=12u8);
            } else {
                g.wt_wave[pos] = 0xF6;
                let s = rng.random_range(0u8..=8u8);
                let r = rng.random_range(1u8..=12u8);
                g.wt_note[pos] = (s << 4) | r;
            }
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 5: Toggle or shift wt_loop
        5 => {
            if g.wt_loop >= 0 {
                g.wt_loop = -1;
            } else if n >= 2 {
                g.wt_loop = rng.random_range(0..(n as i8 - 1).max(1));
            }
        }
        // 6: Toggle Gate-Bit (Bit 0) on a non-initial WT row for Mid-WT Gate-Off / Re-gating
        6 if n >= 2 => {
            let row = rng.random_range(1..n);
            if (0x10..0xF0).contains(&g.wt_wave[row]) {
                g.wt_wave[row] ^= 0x01;
            }
        }
        // 7: Toggle/tune Vibrato (Whistle, Vibraslap, Cuica), Test-bit attack reset, or firstwave (0x09 vs 0xFF)
        _ => {
            let pick = rng.random_range(0..4);
            if pick == 0 {
                g.firstwave = if g.firstwave == 0xFF { 0x09 } else { 0xFF };
            } else if pick == 1 && (0x10..0xF0).contains(&g.wt_wave[0]) {
                g.wt_wave[0] ^= 0x08;
            } else if g.vibdelay > 0 {
                g.vibdelay = 0;
            } else {
                g.vibdelay = rng.random_range(1..=6);
                g.vib_cmp = rng.random_range(2..=6);
                g.vib_shift = rng.random_range(3..=6);
            }
        }
    }
    sanitize_drum_genome(g, eff_pitch, ms);
}

/// Computes analytical drum seeds (`SidGenome` + `FilterSpec`) directly from `ref_wav`:
/// - Multi-peak modal analysis (transient 0..45ms & body 35..165ms) -> tonal + RingMod/Sync + 1-tick portamento microtuning
/// - Early->late pitch trajectory -> `0xF2`/`0xF1` portamento speed + stop
/// - Envelope knee `(t_peak, t_half, t_10pct)` -> Attack nibble `A=0..6` + `0xF5`/`0xF6` 2-stage decay knees
/// - Spectral band edges `(f_lo, f_hi)` -> analytical `LP`/`HP`/`BP`/`Notch` filter candidates
fn analyze_drum_reference_seeds(
    ref_wav: &[f32],
    sr: u32,
    eff_pitch: i32,
    is_6581: bool,
    ms: i32,
    gt_hr: u8,
) -> (Vec<SidGenome>, Vec<FilterSpec>) {
    let mut seeds = Vec::with_capacity(32);
    let mut filters = Vec::with_capacity(12);
    if ref_wav.len() < 128 || sr < 8000 {
        return (seeds, filters);
    }

    let sr_f = sr as f64;
    let d1 = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };

    // 1. Envelope knee estimation in 2ms RMS hops
    let hop = ((0.002 * sr_f).round() as usize).max(16);
    let n_hops = (ref_wav.len() / hop).clamp(1, 250);
    let mut env_rms = Vec::with_capacity(n_hops);
    let mut peak_rms = 0.0f32;
    let mut peak_hop = 0usize;
    for h in 0..n_hops {
        let s0 = h * hop;
        let s1 = (s0 + hop).min(ref_wav.len());
        let sum_sq: f32 = ref_wav[s0..s1].iter().map(|&x| x * x).sum();
        let rms = (sum_sq / (s1 - s0).max(1) as f32).sqrt();
        if rms > peak_rms {
            peak_rms = rms;
            peak_hop = h;
        }
        env_rms.push(rms);
    }
    if peak_rms <= 1e-6 {
        return (seeds, filters);
    }
    let t_peak_ms = (peak_hop as f32) * 2.0;
    let half_hop = env_rms[peak_hop..]
        .iter()
        .position(|&v| v <= peak_rms * 0.5)
        .map_or(n_hops - peak_hop, |p| p);
    let tenth_hop = env_rms[peak_hop..]
        .iter()
        .position(|&v| v <= peak_rms * 0.1)
        .map_or(n_hops - peak_hop, |p| p);
    let t_half_ms = (half_hop as f32) * 2.0;
    let t_10_ms = (tenth_hop as f32) * 2.0;

    let a_nib: u8 = if t_peak_ms <= 3.0 {
        0
    } else if t_peak_ms <= 8.0 {
        1
    } else if t_peak_ms <= 16.0 {
        2
    } else if t_peak_ms <= 28.0 {
        3
    } else if t_peak_ms <= 48.0 {
        4
    } else {
        5
    };
    let d_nib: u8 = if t_half_ms <= 18.0 {
        2
    } else if t_half_ms <= 40.0 {
        4
    } else if t_half_ms <= 85.0 {
        6
    } else if t_half_ms <= 160.0 {
        8
    } else {
        10
    };
    let r_nib: u8 = if t_10_ms <= 50.0 {
        2
    } else if t_10_ms <= 110.0 {
        5
    } else if t_10_ms <= 220.0 {
        7
    } else {
        9
    };
    let ad_est = (a_nib << 4) | d_nib;
    let sr_est = (4 << 4) | r_nib;

    // 2. Spectral peak helper using 2048-pt Hann-windowed FFT
    let find_peaks_in_window = |start_s: usize, len_s: usize| -> (Vec<(f64, f32)>, f64, f64, bool) {
        let fft_n = 2048usize;
        let fft = get_drum_fft(fft_n);
        let mut buf = vec![0.0f32; fft_n];
        let avail = len_s.min(ref_wav.len().saturating_sub(start_s));
        if avail < 64 {
            return (Vec::new(), 100.0, 8000.0, false);
        }
        let copy_n = avail.min(fft_n);
        for i in 0..copy_n {
            let win = 0.5 * (1.0 - (2.0 * PI * (i as f32) / ((copy_n - 1).max(1) as f32)).cos());
            buf[i] = ref_wav[start_s + i] * win;
        }
        let mut spec = fft.make_output_vec();
        let _ = fft.process(&mut buf, &mut spec);
        let df = sr_f / (fft_n as f64);
        let mag: Vec<f32> = spec.iter().map(|c| c.norm()).collect();
        let tot_e: f32 = mag.iter().skip(2).map(|&m| m * m).sum();
        if tot_e <= 1e-12 {
            return (Vec::new(), 100.0, 8000.0, false);
        }

        let mut peaks: Vec<(f64, f32)> = Vec::new();
        let max_bin = ((16000.0 / df).ceil() as usize).min(mag.len().saturating_sub(2));
        let min_bin = ((42.0 / df).floor() as usize).max(2);
        for b in min_bin..=max_bin {
            if mag[b] > mag[b - 1] && mag[b] >= mag[b + 1] {
                let hz = (b as f64) * df;
                if peaks.iter().all(|&(phz, _)| (hz / phz).max(phz / hz) > 1.15) {
                    peaks.push((hz, mag[b]));
                }
            }
        }
        peaks.sort_by(|a, b| b.1.total_cmp(&a.1));
        peaks.truncate(4);

        // Spectral roll-on / roll-off (-12 dB power threshold)
        let mut f_lo = 120.0;
        let mut f_hi = 8000.0;
        let mut cum = 0.0f32;
        for (b, &m) in mag.iter().enumerate().skip(2) {
            cum += m * m;
            if cum >= tot_e * 0.06 {
                f_lo = (b as f64) * df;
                break;
            }
        }
        let mut cum_hi = 0.0f32;
        for (b, &m) in mag.iter().enumerate().skip(2) {
            cum_hi += m * m;
            if cum_hi >= tot_e * 0.92 {
                f_hi = (b as f64) * df;
                break;
            }
        }
        // Check bimodal low + high with mid dip (Snare / Pedal HH)
        let low_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (50.0..=350.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let mid_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (450.0..=1400.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let high_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (2200.0..=12000.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let is_bimodal = low_e > mid_e * 1.4 && high_e > mid_e * 1.2;

        (peaks, f_lo, f_hi, is_bimodal)
    };

    let win_trans = (0.045 * sr_f).round() as usize;
    let off_body = (0.035 * sr_f).round() as usize;
    let win_body = (0.130 * sr_f).round() as usize;
    let (peaks_t, f_lo_t, f_hi_t, bimodal_t) = find_peaks_in_window(0, win_trans);
    let (peaks_b, _f_lo_b, _f_hi_b, _) =
        find_peaks_in_window(off_body.min(ref_wav.len().saturating_sub(64)), win_body);

    // 3. Multi-peak modal + RingMod/Sync + 1-tick microtuning seeds
    if let Some(&(f1, _)) = peaks_t.first().or_else(|| peaks_b.first()) {
        let (n1, cents1) = hz_to_gt2_note_and_cents(f1 as f32);
        let note1 = 0x80 | (n1.clamp(6, 95) as u8);

        for &w in &[0x11u8, 0x51, 0x31, 0x71, 0x41] {
            seeds.push(make_drum_genome(
                &[(w, note1)],
                0x0380,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            // 16-bit microtuning 1-tick portamento nudge if peak is off-semitone (> 12 cents)
            if cents1.abs() > 12.0 {
                let cmd = if cents1 > 0.0 { 0xF1u8 } else { 0xF2u8 };
                let nudge = ((cents1.abs() * 0.45).round() as i32).clamp(2, 40) as u8;
                seeds.push(make_drum_genome(
                    &[(w, note1), (cmd, nudge), (0xF1, 0x00)],
                    0x0380,
                    -1,
                    ad_est,
                    sr_est,
                    gt_hr,
                    1.498,
                    eff_pitch,
                    ms,
                ));
            }
        }

        // Exact modal RingMod/Sync ratios from (f2/f1, f3/f1)
        let f_body_ref = peaks_b.first().map_or(f1, |p| p.0);
        for &(f_sec, _) in peaks_t.iter().skip(1).chain(peaks_b.iter().skip(1)).take(3) {
            let ratio = (f_sec / f_body_ref.max(40.0)) as f32;
            if (0.35..=6.0).contains(&ratio) {
                let (nb, _) = hz_to_gt2_note_and_cents(f_body_ref as f32);
                let note_b = 0x80 | (nb.clamp(6, 95) as u8);
                for &w_rm in &[0x15u8, 0x55, 0x35, 0x17, 0x57] {
                    seeds.push(make_drum_genome(
                        &[(w_rm, note_b)],
                        0x0480,
                        -1,
                        ad_est,
                        sr_est,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }

    // 4. Early -> Late Pitch Trajectory (0xF2 / 0xF1 sweep + stop)
    if let (Some(&(f_e, _)), Some(&(f_l, _))) = (peaks_t.first(), peaks_b.first()) {
        if f_e > f_l * 1.15 && f_l >= 40.0 {
            let (n_e, _) = hz_to_gt2_note_and_cents(f_e as f32);
            let semis = (12.0 * (f_e / f_l).log2()).clamp(1.0, 24.0);
            let spd = ((semis * 7.5).round() as i32).clamp(8, 180) as u8;
            let n_byte = 0x80 | (n_e.clamp(12, 95) as u8);
            seeds.push(make_drum_genome(
                &[(0x11, n_byte), (0xF2, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            seeds.push(make_drum_genome(
                &[(0x81, 0xCE), (0x11, n_byte), (0xF2, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        } else if f_e * 1.12 < f_l && f_e >= 40.0 {
            let (n_e, _) = hz_to_gt2_note_and_cents(f_e as f32);
            let semis = (12.0 * (f_l / f_e).log2()).clamp(1.0, 18.0);
            let spd = ((semis * 6.5).round() as i32).clamp(6, 140) as u8;
            let n_byte = 0x80 | (n_e.clamp(6, 90) as u8);
            seeds.push(make_drum_genome(
                &[(0x11, n_byte), (0xF1, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 5. Two-segment 0xF5/0xF6 decay-knee seed when tail >> half-life
    if t_10_ms > t_half_ms * 2.2 {
        let base_n = peaks_b
            .first()
            .or_else(|| peaks_t.first())
            .map_or(0xBAu8, |&(hz, _)| 0x80 | (hz_to_gt2_note_and_cents(hz as f32).0.clamp(6, 95) as u8));
        let slow_r = (r_nib + 2).min(12);
        seeds.push(make_drum_genome(
            &[(0x11, base_n), (d1, 0x80), (0xF6, (2 << 4) | slow_r)],
            0x0400,
            -1,
            (a_nib << 4) | d_nib.min(5),
            (13 << 4) | 3,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // 5b. High-ratio Hard-Sync (rm_ratio 7.5..12.8) & ultra-narrow Needle-Pulse (PW 0x0024..0x0048)
    // for bright metallic Cymbals / Hi-Hats / Triangles / Tambourines (4-14 kHz energy on MOS 8580)
    if f_hi_t > 2400.0 {
        for &(base_n, rm_hi) in &[(0x9Eu8, 7.6f32), (0x98, 10.4), (0x92, 12.8)] {
            seeds.push(make_drum_genome(
                &[(0x57, base_n)],
                0x0048,
                -1,
                (a_nib << 4) | d_nib,
                r_nib,
                gt_hr,
                rm_hi,
                eff_pitch,
                ms,
            ));
        }
        let hi_pn = peaks_t
            .first()
            .map_or(0xD2u8, |&(hz, _)| 0x80 | (hz_to_gt2_note_and_cents(hz as f32).0.clamp(36, 95) as u8));
        for &pw_needle in &[0x0024u16, 0x0048] {
            seeds.push(make_drum_genome(
                &[(0x41, hi_pn)],
                pw_needle,
                -1,
                (a_nib << 4) | d_nib,
                r_nib,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 5c. Multi-Hit / Rattle Re-Gate WT seeds (Vibraslap, Tambourine, Cabasa, Guiro, Pedal HH)
    let r_d = (d1 + 1).clamp(1, 6);
    for &(w_r, n_r) in &[(0x81u8, 0xD6u8), (0x41, 0xCE)] {
        let w_off = w_r & 0xFE;
        seeds.push(make_drum_genome(
            &[
                (w_r, n_r),
                (r_d, 0x80),
                (w_off, 0x80),
                (1, 0x80),
                (0xF6, 0x55),
                (w_r, n_r),
                (r_d, 0x80),
                (w_off, 0x80),
            ],
            0x0040,
            -1,
            0x04,
            0x85,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // 6. Analytical FilterSpec seeds from spectral band edges (f_lo_t, f_hi_t, bimodal_t)
    let cut_lo = hz_to_gt2_cutoff_byte(f_lo_t as f32, is_6581);
    let cut_hi = hz_to_gt2_cutoff_byte(f_hi_t as f32, is_6581);
    let cut_mid = hz_to_gt2_cutoff_byte((f_lo_t * f_hi_t).sqrt() as f32, is_6581);
    if f_hi_t < 3200.0 {
        for &res in &[2u8, 6, 10] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: cut_hi,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if f_lo_t > 900.0 {
        for &res in &[2u8, 6, 11] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: cut_lo,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if f_lo_t > 180.0 && f_hi_t < 8500.0 {
        for &res in &[3u8, 8, 12] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: cut_mid,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if bimodal_t {
        for &res in &[3u8, 8] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xD0,
                filt_cutoff: hz_to_gt2_cutoff_byte(900.0, is_6581),
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
        // 1V Dual-Band Transient: Frame 0-1 low body thump (LP+BP) -> Frame 2+ Notch/HP jingle shimmer
        filters.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x2C,
            filt_res: 5,
            filt_voice_mask: 0x07,
            filt_stage2_delay: 2,
            filt_stage2_mode: 0xD0,
            filt_stage2_cutoff: 0x70,
            ..FilterSpec::default()
        });
        filters.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x28,
            filt_res: 4,
            filt_voice_mask: 0x07,
            filt_stage2_delay: 2,
            filt_stage2_mode: 0xC0,
            filt_stage2_cutoff: 0xA8,
            ..FilterSpec::default()
        });
        seeds.push(make_drum_genome(
            &[(0x81, 0xA0), (0x81, 0xDC), (0x41, 0xB8), (0x81, 0xD8)],
            0x0200,
            2,
            (a_nib << 4) | d_nib,
            r_nib,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    (seeds, filters)
}

#[allow(clippy::too_many_arguments)]
fn optimize_drum_patch_internal(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_filter_cotune: bool,
) -> (SidGenome, FilterSpec, f32, f32) {
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);

    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);

    let init_loss = eval_drum_dual_gate(
        seed_genome,
        None,
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
    );

    let (gt_hr_init, _) = compute_physical_gatetimers(ms);
    let (analytical_seeds, analytical_filters) =
        analyze_drum_reference_seeds(ref_wav, sr, eff_pitch, is_6581, ms, gt_hr_init);
    let mut coarse_cands = build_drum_candidate_genomes(eff_pitch, ms);
    coarse_cands.extend(analytical_seeds.iter().copied());
    let mut sanitized_seed = *seed_genome;
    sanitized_seed.ad &= 0x0F;
    sanitize_drum_genome(&mut sanitized_seed, eff_pitch, ms);
    coarse_cands.push(sanitized_seed);

    report_subprogress(SUBSTAGE_COARSE_SWEEP, 10, 1, 1, init_loss);
    let coarse_losses = eval_drum_cands(
        &coarse_cands,
        None,
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );

    let mut scored: Vec<(f32, usize, SidGenome)> = coarse_losses
        .into_iter()
        .zip(coarse_cands.into_iter())
        .enumerate()
        .map(|(idx, (lv, g))| (lv, idx, g))
        .collect();

    scored.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });

    let best_rm_stage1 = scored.iter().find(|(_, _, g)| genome_uses_mod_flag(g)).map(|x| x.2);
    let mut best_loss = scored[0].0;
    let mut best_g = scored[0].2;
    let is_broadband_noise_ref = ref_feat.flatness_body >= 0.20;
    report_subprogress(SUBSTAGE_COARSE_SWEEP, 95, 1, 1, best_loss);

    // Stage 2: Local coordinate refinement on top-2 coarse winners
    for (seed_idx, &(seed_loss, _, seed_g)) in scored.iter().take(2).enumerate() {
        report_subprogress(SUBSTAGE_LOCAL_POLISH, (10 + seed_idx * 25) as u8, 1, 1, best_loss);
        let mut cur_loss = seed_loss;
        let mut cur_g = seed_g;

        // 2a. Refine D (0..15), S (0..15), R (0..15)
        let base_a = cur_g.ad & 0xF0;
        let d_cands: Vec<SidGenome> = (0..=15u8)
            .map(|d_try| {
                let mut tg = cur_g;
                tg.ad = base_a | d_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &d_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(d_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let base_r = cur_g.sr & 0x0F;
        let s_cands: Vec<SidGenome> = (0..=15u8)
            .map(|s_try| {
                let mut tg = cur_g;
                tg.sr = (s_try << 4) | base_r;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &s_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(s_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let base_s = (cur_g.sr >> 4) & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        // 2b. Refine wavetable pitch bytes & 0xF1/0xF2 portamento speeds
        let wt_len = (cur_g.wt_len as usize).min(8);
        for row_i in 0..wt_len {
            let w_b = cur_g.wt_wave[row_i];
            let n_b = cur_g.wt_note[row_i];
            if w_b >= 0xF0 {
                let cmd = w_b & 0x0F;
                if cmd == 0x01 || cmd == 0x02 {
                    let mut p_cands = Vec::new();
                    for &delta in &[-32i32, -16, -8, -4, 4, 8, 16, 32] {
                        let new_spd = (n_b as i32 + delta).clamp(0, 240) as u8;
                        if new_spd != n_b {
                            let mut tg = cur_g;
                            tg.wt_note[row_i] = new_spd;
                            sanitize_drum_genome(&mut tg, eff_pitch, ms);
                            p_cands.push(tg);
                        }
                    }
                    for (lv, tg) in eval_drum_cands(
                        &p_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
                    )
                    .into_iter()
                    .zip(p_cands.into_iter())
                    {
                        if lv < cur_loss {
                            cur_loss = lv;
                            cur_g = tg;
                        }
                    }
                }
                continue;
            }
            if w_b <= 0x0F || n_b == 0x80 {
                continue;
            }
            let mut n_cands = Vec::new();
            for &delta in &[-12i32, -7, -4, -2, 2, 4, 7, 12] {
                let mut tg = cur_g;
                if n_b > 0x80 {
                    let new_abs = ((n_b & 0x7F) as i32 + delta).clamp(6, 95) as u8;
                    tg.wt_note[row_i] = 0x80 | new_abs;
                } else {
                    let new_rel = (n_b as i32 + delta).clamp(0, 36) as u8;
                    tg.wt_note[row_i] = new_rel;
                }
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                n_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &n_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(n_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2c. Refine waveform choices on each waveform row (0x10..0xEF), incl. 8580 combo waves
        let cur_len = (cur_g.wt_len as usize).min(16);
        let last_wave_idx = (0..cur_len).rfind(|&i| (0x10..0xF0).contains(&cur_g.wt_wave[i]));
        for row_i in 0..cur_len {
            let w_b = cur_g.wt_wave[row_i];
            if !(0x10..0xF0).contains(&w_b) {
                continue;
            }
            if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_b & 0xF0) == 0x80 {
                continue;
            }
            let mut w_cands = Vec::new();
            for &w_try in &[
                0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81,
                0x15, 0x35, 0x55, 0x65, 0x75,
                0x13, 0x33, 0x53, 0x63, 0x73,
                0x17, 0x37, 0x57, 0x77,
            ] {
                if w_try == w_b {
                    continue;
                }
                if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_try & 0xF0) != 0x80 {
                    continue;
                }
                let mut tg = cur_g;
                tg.wt_wave[row_i] = w_try;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                w_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &w_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(w_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2d. Refine pulse width (incl. narrow pure-pulse) + PulseTable attack ramp & LFO
        if genome_uses_pulse(&cur_g) {
            let mut pw_cands: Vec<SidGenome> = [0x0080u16, 0x0140, 0x0200, 0x0340, 0x0480, 0x0600, 0x0740]
                .iter()
                .map(|&pw_try| {
                    let mut tg = cur_g;
                    tg.pt_init = pw_try;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for &(att_t, att_d) in &[(3u8, 24i8), (6, 28), (10, 20), (4, -24), (8, -28)] {
                let mut tg = cur_g;
                tg.pt_att_ticks = att_t;
                tg.pt_att_delta = att_d;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                pw_cands.push(tg);
            }
            for &(lfo_t, lfo_s) in &[(3u8, 20u8), (5, 24), (4, 16)] {
                let mut tg = cur_g;
                tg.pt_lfo_ticks = lfo_t;
                tg.pt_lfo_speed = lfo_s;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                pw_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &pw_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(pw_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2e. Refine or insert delay ticks (enabled for 1x speed as well)
        for ins_pos in [1usize, 2, 3] {
            let cur_n = (cur_g.wt_len as usize).min(16);
            if cur_n <= 15
                && ins_pos < cur_n
                && (0x10..0xF0).contains(&cur_g.wt_wave[ins_pos])
                && (0x10..0xF0).contains(&cur_g.wt_wave[ins_pos - 1])
            {
                for d_try in [1u8, 2, 3, 4] {
                    let mut tg = cur_g;
                    for j in (ins_pos..cur_n).rev() {
                        tg.wt_wave[j + 1] = tg.wt_wave[j];
                        tg.wt_note[j + 1] = tg.wt_note[j];
                    }
                    tg.wt_wave[ins_pos] = d_try;
                    tg.wt_note[ins_pos] = 0x80;
                    tg.wt_len = (cur_n + 1) as u8;
                    if tg.wt_loop >= ins_pos as i8 {
                        tg.wt_loop += 1;
                    }
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    let lv = eval_drum_dual_gate(
                        &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                    );
                    if lv < cur_loss {
                        cur_loss = lv;
                        cur_g = tg;
                    }
                }
            }
        }
        let cur_n = (cur_g.wt_len as usize).min(16);
        for row_i in 0..cur_n {
            let w_b = cur_g.wt_wave[row_i];
            if (1..=0x0F).contains(&w_b) {
                for d_try in [1u8, 2, 3, 4, 6] {
                    if d_try == w_b {
                        continue;
                    }
                    let mut tg = cur_g;
                    tg.wt_wave[row_i] = d_try;
                    tg.wt_note[row_i] = 0x80;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    let lv = eval_drum_dual_gate(
                        &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                    );
                    if lv < cur_loss {
                        cur_loss = lv;
                        cur_g = tg;
                    }
                }
            }
        }

        // 2f. Noise-shimmer WT loop refinement for broadband percussion
        let cur_n = (cur_g.wt_len as usize).min(16);
        if is_broadband_noise_ref && cur_g.wt_loop < 0 && cur_n > 0 && cur_n <= 14 {
            let last_w = cur_g.wt_wave[cur_n - 1];
            let last_n = cur_g.wt_note[cur_n - 1];
            if (last_w & 0xF0) == 0x80 && (0x10..0xF0).contains(&last_w) && last_n > 0x80 {
                let base_n = (last_n & 0x7F) as i32;
                for delta_sh in [-8i32, -5, 5, 8] {
                    let alt_n = (base_n + delta_sh).clamp(6, 95);
                    if alt_n == base_n {
                        continue;
                    }
                    let mut tg = cur_g;
                    let loop_start = (cur_n - 1) as i8;
                    tg.wt_wave[cur_n] = 0x81;
                    tg.wt_note[cur_n] = 0x80 | (alt_n as u8);
                    tg.wt_len = (cur_n + 1) as u8;
                    tg.wt_loop = loop_start;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    let lv = eval_drum_dual_gate(
                        &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                    );
                    if lv < cur_loss {
                        cur_loss = lv;
                        cur_g = tg;
                    }
                }
            }
        }

        // 2g. RingMod / Hard-Sync ratio coordinate refinement
        if genome_uses_mod_flag(&cur_g) {
            let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
                .iter()
                .map(|&cstep| {
                    let mut tg = cur_g;
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 14.0);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &rm_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(rm_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2g. 16-bit microtuning per 1-tick portamento nudge + 0xF5/0xF6 mid-note ADSR polish
        let cur_n = (cur_g.wt_len as usize).min(16);
        if cur_n == 1 && (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
            let mut nudge_cands = Vec::with_capacity(10);
            for &cmd in &[0xF1u8, 0xF2u8] {
                for &step in &[4u8, 10, 18, 28, 40] {
                    let mut tg = cur_g;
                    tg.wt_wave[1] = cmd;
                    tg.wt_note[1] = step;
                    tg.wt_wave[2] = 0xF1;
                    tg.wt_note[2] = 0x00;
                    tg.wt_len = 3;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    nudge_cands.push(tg);
                }
            }
            for (lv, tg) in eval_drum_cands(
                &nudge_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(nudge_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }
        // Try appending a 0xF6 (SETSR) decay-knee (both on cur_g and coupled high-S initial + steep drop for Kicks)
        let cur_n = (cur_g.wt_len as usize).min(16);
        let has_f6 = (0..cur_n).any(|i| cur_g.wt_wave[i] == 0xF6);
        if !has_f6 && cur_n <= 14 && cur_g.wt_loop < 0 {
            let d1_row = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
            let mut f6_cands = Vec::with_capacity(14);
            for &sr_knee in &[0x14u8, 0x25, 0x36, 0x06, 0x48] {
                let mut tg = cur_g;
                tg.wt_wave[cur_n] = d1_row;
                tg.wt_note[cur_n] = 0x80;
                tg.wt_wave[cur_n + 1] = 0xF6;
                tg.wt_note[cur_n + 1] = sr_knee;
                tg.wt_len = (cur_n + 2) as u8;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                f6_cands.push(tg);
            }
            // Coupled 2-segment Kick-Knee: high initial Sustain (S=14..15) for Frame 0-1 + steep 0xF6 drop
            for &(ad_init, sr_init, f6_sr) in &[
                (0x03u8, 0xE6u8, 0x04u8),
                (0x04, 0xF6, 0x05),
                (0x14, 0xF5, 0x06),
                (0x02, 0xE4, 0x15),
            ] {
                let mut tg = cur_g;
                tg.ad = ad_init;
                tg.sr = sr_init;
                tg.wt_wave[cur_n] = d1_row;
                tg.wt_note[cur_n] = 0x80;
                tg.wt_wave[cur_n + 1] = 0xF6;
                tg.wt_note[cur_n + 1] = f6_sr;
                tg.wt_len = (cur_n + 2) as u8;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                f6_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &f6_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(f6_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        if cur_loss < best_loss {
            best_loss = cur_loss;
            best_g = cur_g;
        }
        report_subprogress(SUBSTAGE_LOCAL_POLISH, (35 + seed_idx * 25) as u8, 1, 1, best_loss);
    }

    // Stage 3: Stochastic Boltzmann SA polish if iterations > 0 (no artificial 120-step cap or early greedy bailout)
    if iterations > 0 {
        let mut rng = SmallRng::seed_from_u64(task_seed);
        let mut no_improve = 0usize;
        let max_steps = iterations as usize;
        let has_mod = genome_uses_mod_flag(&best_g);
        let mut cur_sa_g = best_g;
        let mut cur_sa_l = best_loss;
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 60, 1, 1, best_loss);
        for step in 0..max_steps {
            let mut tg = cur_sa_g;
            let op = rng.random_range(0..if has_mod { 5 } else { 4 });
            if op == 0 {
                let a = tg.ad & 0xF0;
                let d = ((tg.ad & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let s = (((tg.sr >> 4) & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let r = ((tg.sr & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                tg.ad = a | d;
                tg.sr = (s << 4) | r;
            } else if op == 1 {
                let n = (tg.wt_len as usize).min(16);
                if n > 0 {
                    let row_i = rng.random_range(0..n);
                    let wb = tg.wt_wave[row_i];
                    let nb = tg.wt_note[row_i];
                    if (0x10..0xF0).contains(&wb) && nb != 0x80 {
                        let delta = rng.random_range(-4..=4);
                        if nb > 0x80 {
                            tg.wt_note[row_i] =
                                0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                        } else {
                            tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 36) as u8;
                        }
                    } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                        let delta = rng.random_range(-16..=16);
                        tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 240) as u8;
                    }
                }
            } else if op == 2 && genome_uses_pulse(&tg) {
                if rng.random_range(0..3) == 0 {
                    tg.pt_att_ticks = rng.random_range(0..=10);
                    tg.pt_att_delta = rng.random_range(-28..=28);
                } else {
                    let pw_delta = rng.random_range(-128..=128);
                    tg.pt_init = (tg.pt_init as i32 + pw_delta).clamp(0x0018, 0x0FC0) as u16;
                }
            } else if op == 3 {
                mutate_drum_wt_structural(&mut tg, &mut rng, eff_pitch, ms);
            } else if genome_uses_mod_flag(&tg) {
                let step = rng.random_range(-5i32..=5);
                tg.ring_mod_ratio =
                    (tg.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 14.0);
            }
            sanitize_drum_genome(&mut tg, eff_pitch, ms);
            if tg == cur_sa_g {
                no_improve += 1;
                if no_improve >= 60 {
                    break;
                }
                continue;
            }
            let lv = eval_drum_dual_gate(
                &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            let temp = (0.12 * (1.0 - (step as f32) / (max_steps.max(1) as f32))).max(0.01);
            let delta = lv - cur_sa_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_sa_l = lv;
                cur_sa_g = tg;
                if lv < best_loss - 1e-4 {
                    best_loss = lv;
                    best_g = tg;
                    no_improve = 0;
                } else {
                    no_improve += 1;
                }
            } else {
                no_improve += 1;
            }
            if no_improve >= 60 {
                break;
            }
            if (step & 7) == 7 || step + 1 == max_steps {
                let pct = (60 + ((step + 1) * 35) / max_steps.max(1)).min(95) as u8;
                report_subprogress(SUBSTAGE_LOCAL_POLISH, pct, 1, 1, best_loss);
            }
        }
    }

    sanitize_drum_genome(&mut best_g, eff_pitch, ms);
    let dry_best_loss = best_loss;
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 95, 1, 1, dry_best_loss);

    if !enable_filter_cotune {
        return (best_g, FilterSpec::default(), init_loss, dry_best_loss);
    }

    // Stage 4: Filter-aware Top-K diverse Stage-1 screening + Clean/RingMod/Analytical bases
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let mut filter_bases: Vec<SidGenome> = Vec::with_capacity(28);
    let mut seen_bases: HashSet<DrumBaseKey> = HashSet::new();
    let mut push_base = |mut cand: SidGenome| {
        sanitize_drum_genome(&mut cand, eff_pitch, ms);
        if seen_bases.insert(drum_base_key(&cand)) {
            filter_bases.push(cand);
        }
    };

    push_base(best_g);
    if let Some(rm_g) = best_rm_stage1 {
        push_base(rm_g);
    }
    // Diverse Stage-1 winners across structural families (multi-row snares, pitch-drops, combo, RM)
    let mut seen_families: HashSet<(u8, u8)> = HashSet::new();
    let mut diverse_added = 0usize;
    for &(_, _, cand) in &scored {
        let len_bucket = (cand.wt_len.min(16) > 1) as u8;
        let lead_fam = cand.wt_wave[0] & 0xF0;
        if seen_families.insert((lead_fam, len_bucket)) || diverse_added < 8 {
            push_base(cand);
            diverse_added += 1;
            if diverse_added >= 12 {
                break;
            }
        }
    }
    for &a_seed in analytical_seeds.iter().take(4) {
        push_base(a_seed);
    }

    // Clean 0x81 Noise bases (crucial when HP/BP removes need for sawtooth/chirp workarounds)
    let best_env = (best_g.ad, best_g.sr);
    for &(n_note, env_pair) in &[
        (0xDFu8, best_env),
        (0xD8u8, best_env),
        (0xCFu8, best_env),
        (0xDFu8, (0x0A, 0x3A)),
        (0xD8u8, (0x07, 0x07)),
    ] {
        push_base(make_drum_genome(
            &[(0x81, n_note)],
            0x0400,
            -1,
            env_pair.0,
            env_pair.1,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // Clean 0x11 Tri and 0x51 Tri+Pulse bases
    for &w in &[0x11u8, 0x51u8] {
        let mut cg = best_g;
        let first_n = (0..(cg.wt_len as usize).min(8))
            .find(|&i| (0x10..0xF0).contains(&cg.wt_wave[i]))
            .map_or(0xBAu8, |i| cg.wt_note[i]);
        let clean_n = if first_n == 0x80 { 0xBA } else { first_n };
        cg.wt_len = 1;
        cg.wt_loop = -1;
        cg.wt_wave = [0; 16];
        cg.wt_note = [0; 16];
        cg.wt_wave[0] = w;
        cg.wt_note[0] = clean_n;
        push_base(cg);
    }

    // Clean RingMod / Sync bases (0x15 / 0x55 / 0x57) seeded from best_rm_stage1 or tonal pitch
    let rm_ref_g = best_rm_stage1.unwrap_or(best_g);
    let rm_pitch = (0..(rm_ref_g.wt_len as usize).min(8))
        .find(|&i| (0x10..0xF0).contains(&rm_ref_g.wt_wave[i]) && rm_ref_g.wt_note[i] != 0x80)
        .map_or(0xBCu8, |i| rm_ref_g.wt_note[i]);
    let rm_ratio = if genome_uses_mod_flag(&rm_ref_g) {
        rm_ref_g.ring_mod_ratio
    } else {
        1.587
    };
    for &w in &[0x15u8, 0x55u8, 0x57u8] {
        push_base(make_drum_genome(
            &[(w, rm_pitch)],
            0x0500,
            -1,
            rm_ref_g.ad,
            rm_ref_g.sr,
            gt_hr,
            rm_ratio,
            eff_pitch,
            ms,
        ));
    }

    let mut filter_grid = build_drum_filter_grid();
    filter_grid.extend(analytical_filters);
    report_subprogress(SUBSTAGE_FILTER_GRID, 10, 1, 1, dry_best_loss);
    let (mut best_fl, mut best_fg, mut best_ff) = screen_filter_grid_for_bases(
        &filter_bases,
        &filter_grid,
        dry_best_loss,
        best_g,
        FilterSpec::default(),
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );
    report_subprogress(SUBSTAGE_FILTER_GRID, 65, 1, 1, best_fl.min(dry_best_loss));

    if best_ff.filt_enabled != 0 {
        polish_drum_filtered_pair(
            &mut best_fg,
            &mut best_ff,
            &mut best_fl,
            eff_pitch,
            ms,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
            false,
        );
    }

    let (mut cur_g, mut cur_f, mut cur_loss) =
        if best_ff.filt_enabled != 0 && best_fl <= dry_best_loss - 0.02 {
            (best_fg, best_ff, best_fl)
        } else {
            (best_g, FilterSpec::default(), dry_best_loss)
        };
    report_subprogress(SUBSTAGE_FILTER_GRID, 95, 1, 1, cur_loss);

    // Stage 5: Full Adaptive Polish & Joint Simulated Annealing (always runs, no >1.8 cutoff)
    {
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 10, 1, 1, cur_loss);
        let f_snap = (cur_f.filt_enabled != 0).then_some(cur_f);

        // R1. Full Release R=0..=15 sweep + (S, R) gated-sustain sweep
        let base_s = (cur_g.sr >> 4) & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let mut sr_cands = Vec::new();
        for &s_try in &[15u8, 12, 8, 4, 0] {
            for &r_try in &[0u8, 1, 2, 3, 5, 8, 10, 13] {
                let mut tg = cur_g;
                tg.sr = (s_try << 4) | r_try;
                sr_cands.push(tg);
                if s_try >= 8 {
                    let mut tg_d = tg;
                    tg_d.ad = cur_g.ad & 0xF0;
                    sr_cands.push(tg_d);
                }
            }
        }
        for (lv, tg) in eval_drum_cands(
            &sr_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(sr_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let base_s2 = (cur_g.sr >> 4) & 0x0F;
        let r_cands2: Vec<SidGenome> = (0..=15u8)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s2 << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands2, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands2.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        // R2. Simultaneous octave shift (±12, ±24 semitones) on all tonal WT rows + filter re-screen
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 25, 1, 1, cur_loss);
        let c_note = (eff_pitch - 12).clamp(0, 95);
        let mut oct_cands: Vec<SidGenome> = Vec::new();
        for &shift in &[-24i32, -12, 12, 24] {
            let mut tg = cur_g;
            let mut changed = false;
            let wn = (tg.wt_len as usize).min(8);
            for i in 0..wn {
                let wb = tg.wt_wave[i];
                let nb = tg.wt_note[i];
                if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                    let abs_base = if nb > 0x80 {
                        (nb & 0x7F) as i32
                    } else {
                        c_note + nb as i32
                    };
                    let shifted = (abs_base + shift).clamp(6, 95) as u8;
                    tg.wt_note[i] = 0x80 | shifted;
                    changed = true;
                }
            }
            if changed {
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                oct_cands.push(tg);
            }
        }
        if !oct_cands.is_empty() {
            for (lv, tg) in eval_drum_cands(
                &oct_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(oct_cands.iter().copied())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
            let (ofl, ofg, off) = screen_filter_grid_for_bases(
                &oct_cands,
                &filter_grid,
                cur_loss,
                cur_g,
                cur_f,
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
                use_par,
            );
            if ofl < cur_loss {
                cur_loss = ofl;
                cur_g = ofg;
                cur_f = off;
                polish_drum_filtered_pair(
                    &mut cur_g,
                    &mut cur_f,
                    &mut cur_loss,
                    eff_pitch,
                    ms,
                    gate_long,
                    gate_short,
                    n_target,
                    &ref_feat,
                    &renderer,
                    use_par,
                    true,
                );
            }
        }

        // R3. Soft Attack (A=1..=8, 8..100 ms) + Upward & Bidirectional Pitch-Arc (0xF1/0xF2) seeds
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 40, 1, 1, cur_loss);
        let f_snap_r3 = (cur_f.filt_enabled != 0).then_some(cur_f);
        let a_cands: Vec<SidGenome> = (1..=8u8)
            .map(|a_try| {
                let mut tg = cur_g;
                tg.ad = (a_try << 4) | (tg.ad & 0x0F);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &a_cands, f_snap_r3.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(a_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let p_up = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;
        let d_hold = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let d_arc1 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let d_arc2 = ((6.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let mut swell_cands: Vec<SidGenome> = Vec::with_capacity(560);
        for &w in &[0x11u8, 0x51, 0x15] {
            for &note_b in &[0x9Eu8, 0xA8, 0xB2, 0xBC, 0xC6] {
                for &spd in &[p_up(0x18), p_up(0x40), p_up(0x88)] {
                    for &(ad_v, sr_v) in &[
                        (0x28u8, 0x08u8),
                        (0x49u8, 0x09u8),
                        (0x69u8, 0x09u8),
                        (0x7Au8, 0xC5u8),
                        (0x88u8, 0x07u8),
                        (0x8Au8, 0x86u8),
                    ] {
                        swell_cands.push(make_drum_genome(
                            &[(w, note_b), (0xF1, spd)],
                            0x0500,
                            -1,
                            ad_v,
                            sr_v,
                            gt_hr,
                            1.498,
                            eff_pitch,
                            ms,
                        ));
                        swell_cands.push(make_drum_genome(
                            &[(w, note_b), (0xF1, spd), (d_hold, 0x80), (0xF1, 0x00)],
                            0x0500,
                            -1,
                            ad_v,
                            sr_v,
                            gt_hr,
                            1.498,
                            eff_pitch,
                            ms,
                        ));
                    }
                }
            }
        }
        // 1-tick breath puff + upward bend + hold (struck/rubbed tonal drums with transient)
        for &note_b in &[0xAEu8, 0xB4, 0xBA, 0xC0] {
            for &spd in &[p_up(0x10), p_up(0x30)] {
                for &(ad_v, sr_v) in &[(0x29u8, 0x09u8), (0x49u8, 0x09u8), (0x5Au8, 0x09u8)] {
                    swell_cands.push(make_drum_genome(
                        &[
                            (0x81, 0xC0),
                            (0x11, note_b),
                            (0xF1, spd),
                            (d_hold, 0x80),
                            (0xF1, 0x00),
                        ],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        1.498,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
        // Bidirectional pitch-arc seeds: 0xF1 -> delay -> 0xF2 and 0xF2 -> delay -> 0xF1
        for &w in &[0x11u8, 0x51] {
            for &note_b in &[0xA4u8, 0xAE, 0xB6, 0xBE] {
                for &(s1, s2) in &[(0x28i32, 0x24i32), (0x50, 0x40), (0x90, 0x70)] {
                    let sp1 = p_up(s1);
                    let sp2 = p_up(s2);
                    for &d_arc in &[d_arc1, d_arc2] {
                        for &(ad_v, sr_v) in &[(0x39u8, 0x09u8), (0x6Au8, 0x0Au8), (0x8Au8, 0x87u8)] {
                            // Up -> Down arc
                            swell_cands.push(make_drum_genome(
                                &[(w, note_b), (0xF1, sp1), (d_arc, 0x80), (0xF2, sp2)],
                                0x0500,
                                -1,
                                ad_v,
                                sr_v,
                                gt_hr,
                                1.498,
                                eff_pitch,
                                ms,
                            ));
                            // Down -> Up arc
                            swell_cands.push(make_drum_genome(
                                &[(w, note_b), (0xF2, sp1), (d_arc, 0x80), (0xF1, sp2)],
                                0x0500,
                                -1,
                                ad_v,
                                sr_v,
                                gt_hr,
                                1.498,
                                eff_pitch,
                                ms,
                            ));
                        }
                    }
                }
            }
        }
        let swell_losses = eval_drum_cands(
            &swell_cands, f_snap_r3.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        );
        let mut swell_ranked: Vec<(f32, usize, SidGenome)> = swell_losses
            .into_iter()
            .zip(swell_cands.into_iter())
            .enumerate()
            .map(|(i, (l, g))| (l, i, g))
            .collect();
        swell_ranked.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
        if let Some(&(best_sw_l, _, best_sw_g)) = swell_ranked.first() {
            if best_sw_l < cur_loss {
                cur_loss = best_sw_l;
                cur_g = best_sw_g;
            }
        }
        let top_swell: Vec<SidGenome> = swell_ranked.into_iter().take(2).map(|x| x.2).collect();
        let (sfl, sfg, sff) = screen_filter_grid_for_bases(
            &top_swell,
            &filter_grid,
            cur_loss,
            cur_g,
            cur_f,
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        );
        if sfl < cur_loss {
            cur_loss = sfl;
            cur_g = sfg;
            cur_f = sff;
            polish_drum_filtered_pair(
                &mut cur_g,
                &mut cur_f,
                &mut cur_loss,
                eff_pitch,
                ms,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
                use_par,
                true,
            );
        }

        // R4. Joint (Genome, FilterSpec) Simulated Annealing with structural WT mutations
        let filt_modes: [u8; 7] = [0x90, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        let sa_restarts: u64 = if iterations >= 240 { 8 } else if iterations >= 120 { 6 } else { 4 };
        let sa_steps: usize = (iterations as usize).clamp(80, 260);
        for restart_k in 1..=sa_restarts {
            let r_pct = (50 + (restart_k * 5).min(38)) as u8;
            report_subprogress(
                SUBSTAGE_LOCAL_POLISH,
                r_pct,
                (sa_restarts + 1 - restart_k) as u8,
                sa_restarts as u8,
                cur_loss,
            );
            let mut rng =
                SmallRng::seed_from_u64(task_seed.wrapping_add(restart_k.wrapping_mul(0x9E37_79B9)));
            // Diversify restarts across top filter_bases instead of all starting from cur_g
            let mut rg = if restart_k >= 2 && (restart_k as usize) < filter_bases.len() {
                filter_bases[restart_k as usize]
            } else {
                cur_g
            };
            let mut rf = cur_f;

            if restart_k > 1 {
                let a_n = ((rg.ad >> 4) as i32 + rng.random_range(-2..=3)).clamp(0, 8) as u8;
                let d_n = ((rg.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s_n = (((rg.sr >> 4) & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                let r_n = ((rg.sr & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                rg.ad = (a_n << 4) | d_n;
                rg.sr = (s_n << 4) | r_n;
                let wn = (rg.wt_len as usize).min(16);
                for i in 0..wn {
                    let wb = rg.wt_wave[i];
                    let nb = rg.wt_note[i];
                    if (0x10..0xF0).contains(&wb) && nb != 0x80 && rng.random_range(0..2) == 0 {
                        let delta = rng.random_range(-8..=8);
                        if nb > 0x80 {
                            rg.wt_note[i] = 0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                        } else {
                            rg.wt_note[i] = (nb as i32 + delta).clamp(0, 36) as u8;
                        }
                    } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                        rg.wt_note[i] = (nb as i32 + rng.random_range(-24..=24)).clamp(0, 240) as u8;
                    }
                }
                if rng.random_range(0..2) == 0 {
                    mutate_drum_wt_structural(&mut rg, &mut rng, eff_pitch, ms);
                }
                sanitize_drum_genome(&mut rg, eff_pitch, ms);
                if rf.filt_enabled != 0 {
                    if rng.random_range(0..3) == 0 {
                        rf.filt_mode = filt_modes[rng.random_range(0..filt_modes.len())];
                    }
                    if rf.filt_env_ticks > 0 {
                        rf.filt_env_start =
                            ((rf.filt_env_start as i32) + rng.random_range(-24..=24)).clamp(0x04, 0xFF) as u8;
                        rf.filt_env_step =
                            ((rf.filt_env_step as i32) + rng.random_range(-4..=4)).clamp(-16, 16) as i8;
                        if rf.filt_env_step == 0 {
                            rf.filt_env_step = -2;
                        }
                    } else {
                        rf.filt_cutoff =
                            ((rf.filt_cutoff as i32) + rng.random_range(-28..=28)).clamp(0x04, 0xFF) as u8;
                    }
                    rf.filt_res = ((rf.filt_res as i32) + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                    sanitize_drum_filter(&mut rf);
                }
            }
            let rf_opt = if rf.filt_enabled != 0 { Some(&rf) } else { None };
            let mut r_loss = eval_drum_dual_gate(
                &rg, rf_opt, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            if r_loss < cur_loss {
                cur_loss = r_loss;
                cur_g = rg;
                cur_f = rf;
            }

            let mut no_imp = 0usize;
            for step_idx in 0..sa_steps {
                let mut tg = rg;
                let mut tf = rf;
                let op = rng.random_range(0..7);
                if op == 0 {
                    let a = ((tg.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 8) as u8;
                    let d = ((tg.ad & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                    let s = (((tg.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                    let r = ((tg.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                    tg.ad = (a << 4) | d;
                    tg.sr = (s << 4) | r;
                } else if op == 1 {
                    let n = (tg.wt_len as usize).min(16);
                    if n > 0 {
                        let row_i = rng.random_range(0..n);
                        let wb = tg.wt_wave[row_i];
                        let nb = tg.wt_note[row_i];
                        if (0x10..0xF0).contains(&wb) && nb != 0x80 {
                            let delta = rng.random_range(-6..=6);
                            if nb > 0x80 {
                                tg.wt_note[row_i] =
                                    0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                            } else {
                                tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 36) as u8;
                            }
                        } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                            tg.wt_note[row_i] =
                                (nb as i32 + rng.random_range(-20..=20)).clamp(0, 240) as u8;
                        }
                    }
                } else if op == 2 {
                    if tf.filt_enabled == 0 {
                        tf = FilterSpec {
                            filt_enabled: 1,
                            filt_mode: filt_modes[rng.random_range(0..filt_modes.len())],
                            filt_cutoff: rng.random_range(0x18u8..=0xE0u8),
                            filt_res: rng.random_range(0u8..=14u8),
                            filt_voice_mask: 0x07,
                            ..FilterSpec::default()
                        };
                    } else {
                        if rng.random_range(0..4) == 0 {
                            tf.filt_mode = filt_modes[rng.random_range(0..filt_modes.len())];
                        }
                        if rng.random_range(0..5) == 0 {
                            if tf.filt_lfo_speed > 0 {
                                tf.filt_lfo_ticks = 0;
                                tf.filt_lfo_speed = 0;
                            } else {
                                tf.filt_lfo_ticks = rng.random_range(4..=10);
                                tf.filt_lfo_speed = rng.random_range(2..=6);
                            }
                        }
                        if rng.random_range(0..5) == 0 {
                            // Transition between static, filt_env, and filt_stage2
                            let mode_t = rng.random_range(0..3);
                            if mode_t == 0 {
                                tf.filt_env_ticks = 0;
                                tf.filt_env_step = 0;
                                tf.filt_stage2_delay = 0;
                            } else if mode_t == 1 {
                                tf.filt_stage2_delay = 0;
                                tf.filt_env_ticks = rng.random_range(4..=12);
                                tf.filt_env_start = rng.random_range(0x20u8..=0xD8u8);
                                tf.filt_env_step = rng.random_range(-16i8..=16i8);
                                if tf.filt_env_step == 0 { tf.filt_env_step = -10; }
                            } else {
                                tf.filt_env_ticks = 0;
                                tf.filt_env_step = 0;
                                tf.filt_stage2_delay = rng.random_range(1u8..=3u8);
                                tf.filt_stage2_mode = filt_modes[rng.random_range(0..filt_modes.len())];
                                tf.filt_stage2_cutoff = rng.random_range(0x24u8..=0xD0u8);
                                tf.filt_stage2_res_mask = (rng.random_range(1u8..=12u8) << 4) | 0x07;
                                if rng.random_range(0..3) == 0 { tf.filt_mode = 0x00; }
                            }
                        }
                        if tf.filt_stage2_delay > 0 {
                            tf.filt_stage2_cutoff =
                                ((tf.filt_stage2_cutoff as i32) + rng.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                        } else if tf.filt_env_ticks > 0 {
                            tf.filt_env_start =
                                ((tf.filt_env_start as i32) + rng.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                            tf.filt_env_step =
                                ((tf.filt_env_step as i32) + rng.random_range(-3..=3)).clamp(-16, 16) as i8;
                            if tf.filt_env_step == 0 {
                                tf.filt_env_step = -2;
                            }
                        } else {
                            tf.filt_cutoff =
                                ((tf.filt_cutoff as i32) + rng.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                        }
                        tf.filt_res =
                            ((tf.filt_res as i32) + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                    }
                    sanitize_drum_filter(&mut tf);
                } else if op == 3 {
                    mutate_drum_wt_structural(&mut tg, &mut rng, eff_pitch, ms);
                } else if op == 4 && genome_uses_pulse(&tg) {
                    if rng.random_range(0..3) == 0 {
                        tg.pt_att_ticks = rng.random_range(0..=12);
                        tg.pt_att_delta = rng.random_range(-30..=30);
                    } else {
                        tg.pt_init =
                            (tg.pt_init as i32 + rng.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                    }
                } else if op == 5 && genome_uses_mod_flag(&tg) {
                    let step = rng.random_range(-6i32..=6);
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 14.0);
                } else {
                    mutate_drum_wt_structural(&mut tg, &mut rng, eff_pitch, ms);
                }
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                if tg == rg && tf == rf {
                    no_imp += 1;
                    if no_imp >= 48 {
                        break;
                    }
                    continue;
                }
                let tf_opt = if tf.filt_enabled != 0 { Some(&tf) } else { None };
                let lv = eval_drum_dual_gate(
                    &tg, tf_opt, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                );
                let frac = (step_idx as f32) / (sa_steps.max(1) as f32);
                let temp_start = (cur_loss * 0.08).clamp(0.14, 0.28);
                let temp = (temp_start * (1.0 - frac)).max(0.015);
                let delta = lv - r_loss;
                let accept = delta < -1e-4
                    || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp());
                if accept {
                    r_loss = lv;
                    rg = tg;
                    rf = tf;
                    if lv < cur_loss - 1e-4 {
                        cur_loss = lv;
                        cur_g = tg;
                        cur_f = tf;
                        no_imp = 0;
                    } else {
                        no_imp += 1;
                    }
                } else {
                    no_imp += 1;
                }
                if no_imp >= 48 {
                    break;
                }
            }
        }

        // Verify filter still improves over dry on final rescued winner by >= 0.02
        if cur_f.filt_enabled != 0 {
            let dry_check = eval_drum_dual_gate(
                &cur_g, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            if cur_loss > dry_check - 0.02 {
                cur_f = FilterSpec::default();
                cur_loss = dry_check;
            }
        }
        sanitize_drum_genome(&mut cur_g, eff_pitch, ms);
    }

    // Stage 6 (v2.3): Error-Driven 2D Difference-Spectrogram Compass Polish
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 90, 1, 1, cur_loss);
    compass_guided_polish_drum(
        ref_wav,
        &mut cur_g,
        &mut cur_f,
        &mut cur_loss,
        eff_pitch,
        ms,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 95, 1, 1, cur_loss);

    (cur_g, cur_f, init_loss, cur_loss)
}

#[allow(clippy::too_many_arguments)]
fn compass_guided_polish_drum(
    ref_wav: &[f32],
    cur_g: &mut SidGenome,
    cur_f: &mut FilterSpec,
    cur_loss: &mut f32,
    eff_pitch: i32,
    ms: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) {
    let c_note = (eff_pitch - 12).clamp(0, 95);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;
    let d_hold = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let cut_floor: i32 = if renderer.is_6581 { 0x34 } else { 0x04 };
    let mut any_improved = false;

    for _iter in 0..3 {
        let f_opt = (cur_f.filt_enabled != 0).then_some(cur_f as &FilterSpec);
        let cand_wav = render_drum_wav_for_gate(cur_g, f_opt, eff_pitch, gate_long, n_target, renderer);
        let compass = compute_drum_diff_compass(ref_wav, &cand_wav, renderer.sr);

        let mut cands: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(64);
        let mut push_pair = |mut g: SidGenome, mut f: FilterSpec| {
            sanitize_drum_genome(&mut g, eff_pitch, ms);
            sanitize_drum_filter(&mut f);
            cands.push((g, f));
        };

        // 1. Narrowband pitch dipole correction (|pitch_shift_st| >= 0.6)
        if compass.pitch_shift_st.abs() >= 0.6 {
            let base_shift = (compass.pitch_shift_st.round() as i32).clamp(-24, 24);
            for d in [base_shift - 1, base_shift, base_shift + 1] {
                if d == 0 {
                    continue;
                }
                let mut tg = *cur_g;
                let mut changed = false;
                let wn = (tg.wt_len as usize).min(8);
                for i in 0..wn {
                    let wb = tg.wt_wave[i];
                    let nb = tg.wt_note[i];
                    if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                        let abs_n = if nb > 0x80 {
                            (nb & 0x7F) as i32
                        } else {
                            c_note + nb as i32
                        };
                        tg.wt_note[i] = 0x80 | ((abs_n + d).clamp(6, 95) as u8);
                        changed = true;
                    }
                }
                if changed {
                    push_pair(tg, *cur_f);
                    if cur_f.filt_enabled != 0 && cur_f.filt_env_ticks == 0 {
                        let mut sf = *cur_f;
                        sf.filt_cutoff = ((sf.filt_cutoff as i32) + d * 3).clamp(cut_floor, 0xFF) as u8;
                        push_pair(tg, sf);
                    }
                }
            }
            if genome_uses_mod_flag(cur_g) {
                for &extra in &[-1.0f32, 0.0, 1.0] {
                    let st = compass.pitch_shift_st + extra;
                    if st.abs() >= 0.3 {
                        let mut tg = *cur_g;
                        tg.ring_mod_ratio =
                            (tg.ring_mod_ratio * 2.0f32.powf(st / 12.0)).clamp(0.35, 14.0);
                        push_pair(tg, *cur_f);
                    }
                }
            }
        }

        // 2. Pitch slope / slide direction steering (|pitch_slope_err_st| >= 0.8)
        if compass.pitch_slope_err_st.abs() >= 0.8 {
            let want_up = compass.pitch_slope_err_st > 0.0;
            let tgt_cmd: u8 = if want_up { 0xF1 } else { 0xF2 };
            let opp_cmd: u8 = if want_up { 0xF2 } else { 0xF1 };
            let wn = (cur_g.wt_len as usize).min(8);
            let has_slide = (0..wn).any(|i| cur_g.wt_wave[i] == 0xF1 || cur_g.wt_wave[i] == 0xF2);

            if has_slide {
                for &base_spd in &[0x18i32, 0x38, 0x70] {
                    let spd = p_spd(base_spd);
                    let mut tg = *cur_g;
                    for i in 0..wn {
                        if tg.wt_wave[i] == opp_cmd || tg.wt_wave[i] == tgt_cmd {
                            tg.wt_wave[i] = tgt_cmd;
                            if tg.wt_note[i] > 0 {
                                tg.wt_note[i] = spd;
                            }
                        }
                    }
                    push_pair(tg, *cur_f);

                    // Also try centered base note when flipping slide direction
                    let comp_shift = (-compass.pitch_slope_err_st * 0.45).round() as i32;
                    if comp_shift != 0 {
                        let mut tg2 = tg;
                        for i in 0..wn {
                            let wb = tg2.wt_wave[i];
                            let nb = tg2.wt_note[i];
                            if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                                let abs_n = if nb > 0x80 {
                                    (nb & 0x7F) as i32
                                } else {
                                    c_note + nb as i32
                                };
                                tg2.wt_note[i] = 0x80 | ((abs_n + comp_shift).clamp(6, 95) as u8);
                            }
                        }
                        push_pair(tg2, *cur_f);
                    }
                }
            }
            if let Some(t_idx) = (0..wn)
                .find(|&i| (0x10..0xF0).contains(&cur_g.wt_wave[i]) && (cur_g.wt_wave[i] & 0xF0) != 0x80)
            {
                let w0 = cur_g.wt_wave[t_idx];
                let n0_raw = cur_g.wt_note[t_idx];
                let n0_abs = if n0_raw == 0x80 {
                    c_note
                } else if n0_raw > 0x80 {
                    (n0_raw & 0x7F) as i32
                } else {
                    c_note + n0_raw as i32
                };
                for &base_spd in &[0x14i32, 0x30, 0x60] {
                    let spd = p_spd(base_spd);
                    for &off in &[0i32, if want_up { -3 } else { 3 }] {
                        let nb = 0x80 | ((n0_abs + off).clamp(6, 95) as u8);
                        push_pair(
                            make_drum_genome(
                                &[(w0, nb), (tgt_cmd, spd)],
                                cur_g.pt_init,
                                -1,
                                cur_g.ad,
                                cur_g.sr,
                                gt_hr,
                                cur_g.ring_mod_ratio,
                                eff_pitch,
                                ms,
                            ),
                            *cur_f,
                        );
                        push_pair(
                            make_drum_genome(
                                &[(w0, nb), (tgt_cmd, spd), (d_hold, 0x80), (tgt_cmd, 0x00)],
                                cur_g.pt_init,
                                -1,
                                cur_g.ad,
                                cur_g.sr,
                                gt_hr,
                                cur_g.ring_mod_ratio,
                                eff_pitch,
                                ms,
                            ),
                            *cur_f,
                        );
                    }
                }
            }
        }

        // 3. Spectral HF (> 2 kHz) and LF (< 300 Hz) bias filter steering
        if compass.hf_bias_db > 3.5 {
            if cur_f.filt_enabled != 0 && (cur_f.filt_mode & 0x10) != 0 {
                for &delta in &[-16i32, -32, -52] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
            } else {
                for &cut in &[0x38u8, 0x58, 0x80] {
                    for &res in &[1u8, 5] {
                        push_pair(
                            *cur_g,
                            FilterSpec {
                                filt_enabled: 1,
                                filt_mode: 0x90,
                                filt_cutoff: cut,
                                filt_res: res,
                                filt_voice_mask: 0x07,
                                ..FilterSpec::default()
                            },
                        );
                    }
                }
            }
            if (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
                let mut tg = *cur_g;
                tg.wt_wave[0] = (tg.wt_wave[0] & 0x0F) | 0x10;
                push_pair(tg, *cur_f);
            }
        } else if compass.hf_bias_db < -3.5 {
            if cur_f.filt_enabled != 0 {
                for &delta in &[16i32, 32, 56] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
                push_pair(*cur_g, FilterSpec::default());
            }
            if (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
                for &w_hi in &[0x50u8, 0x20u8] {
                    let mut tg = *cur_g;
                    tg.wt_wave[0] = (tg.wt_wave[0] & 0x0F) | w_hi;
                    push_pair(tg, *cur_f);
                }
            }
        }

        if compass.lf_bias_db > 3.5 {
            if cur_f.filt_enabled != 0 && (cur_f.filt_mode & 0x60) != 0 {
                for &delta in &[16i32, 32] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
            } else {
                for &cut in &[0x28u8, 0x44, 0x64] {
                    push_pair(
                        *cur_g,
                        FilterSpec {
                            filt_enabled: 1,
                            filt_mode: 0xC0,
                            filt_cutoff: cut,
                            filt_res: 2,
                            filt_voice_mask: 0x07,
                            ..FilterSpec::default()
                        },
                    );
                }
            }
        }

        // 4. Temporal early / tail envelope bias steering
        let a_cur = (cur_g.ad >> 4) as i32;
        let d_cur = (cur_g.ad & 0x0F) as i32;
        let s_cur = ((cur_g.sr >> 4) & 0x0F) as i32;
        let r_cur = (cur_g.sr & 0x0F) as i32;
        if compass.early_bias_db > 4.0 {
            for &da in &[1i32, 2, 3] {
                let mut tg = *cur_g;
                tg.ad = (((a_cur + da).clamp(0, 8) as u8) << 4) | (d_cur as u8);
                push_pair(tg, *cur_f);
            }
            for &dd in &[-1i32, -2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        } else if compass.early_bias_db < -4.0 && a_cur > 0 {
            for a_new in [0i32, (a_cur - 1).max(0), (a_cur - 2).max(0)] {
                let mut tg = *cur_g;
                tg.ad = ((a_new as u8) << 4) | (d_cur as u8);
                push_pair(tg, *cur_f);
            }
        }
        if compass.tail_bias_db > 4.0 {
            for s_new in [0i32, (s_cur - 3).max(0)] {
                for &dr in &[0i32, -1, -2] {
                    let mut tg = *cur_g;
                    tg.sr = ((s_new as u8) << 4) | ((r_cur + dr).clamp(0, 15) as u8);
                    push_pair(tg, *cur_f);
                }
            }
            for &dd in &[-1i32, -2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        } else if compass.tail_bias_db < -4.0 {
            for &dd in &[1i32, 2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
            for &dr in &[1i32, 2] {
                let mut tg = *cur_g;
                tg.sr = ((s_cur as u8) << 4) | ((r_cur + dr).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        }

        if cands.is_empty() {
            break;
        }
        let eval_pair = |&(ref tg, ref tf): &(SidGenome, FilterSpec)| {
            let tf_opt = (tf.filt_enabled != 0).then_some(tf);
            eval_drum_dual_gate(
                tg, tf_opt, eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
            )
        };
        let losses: Vec<f32> = if use_par {
            cands.par_iter().map(eval_pair).collect()
        } else {
            cands.iter().map(eval_pair).collect()
        };
        let mut iter_best = *cur_loss;
        let mut best_pair: Option<(SidGenome, FilterSpec)> = None;
        for (lv, pair) in losses.into_iter().zip(cands.into_iter()) {
            if lv < iter_best - 1e-4 {
                iter_best = lv;
                best_pair = Some(pair);
            }
        }
        if let Some((bg, bf)) = best_pair {
            *cur_g = bg;
            *cur_f = bf;
            *cur_loss = iter_best;
            any_improved = true;
        } else {
            break;
        }
    }

    if any_improved {
        polish_drum_filtered_pair(
            cur_g,
            cur_f,
            cur_loss,
            eff_pitch,
            ms,
            gate_long,
            gate_short,
            n_target,
            ref_feat,
            renderer,
            use_par,
            true,
        );
        if cur_f.filt_enabled != 0 {
            let dry_check = eval_drum_dual_gate(
                cur_g, None, eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
            );
            if *cur_loss > dry_check - 0.02 {
                *cur_f = FilterSpec::default();
                *cur_loss = dry_check;
            }
        }
        sanitize_drum_genome(cur_g, eff_pitch, ms);
    }
}

#[allow(clippy::too_many_arguments)]
fn screen_filter_grid_for_bases(
    bases: &[SidGenome],
    filter_grid: &[FilterSpec],
    init_best_loss: f32,
    init_best_g: SidGenome,
    init_best_f: FilterSpec,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) -> (f32, SidGenome, FilterSpec) {
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let mut best_fl = init_best_loss;
    let mut best_fg = init_best_g;
    let mut best_ff = init_best_f;

    let os = if aa_decim { 4usize } else { 1usize };
    let cuda_eng = if filter_grid.len() >= 16 {
        crate::cuda_backend::global_cuda_engine()
    } else {
        None
    };

    for bg in bases {
        let same_gate = drum_dual_gate_identical(bg, gate_long, gate_short);
        let (dry_long, nf_long, t0_long, _) = renderer.synthesize_prefilter_dry_with_len_ex(
            bg,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_short, nf_short, t0_short, _) = if same_gate {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_ex(
                bg,
                eff_pitch,
                gate_short,
                1.0,
                1,
                true,
                aa_decim,
                Some(target_sec + 0.025),
            )
        };

        // Fast GPU batch path (A7): offload all filter_grid specs to RTX CUDA reSID-fp kernel
        let mut cuda_losses: Option<Vec<f32>> = None;
        if let Some(cuda) = cuda_eng {
            let voice_bit = 1u8 << (bg.role_ch & 0x07);
            let build_ff = |nf: usize| -> Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> {
                filter_grid
                    .iter()
                    .map(|fspec| {
                        let vf = fspec.filt_enabled != 0 && (fspec.filt_voice_mask & voice_bit) != 0;
                        if vf {
                            let (c, r, m) = renderer.compute_filter_frames_raw(Some(fspec), nf);
                            (c, r, m, true)
                        } else {
                            (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                        }
                    })
                    .collect()
            };
            let ff_long = build_ff(nf_long);
            let n_out_l = dry_long.len() / os;
            if let Ok(wavs_l) = cuda.apply_filter_grid_batch_ex(
                &dry_long,
                nf_long,
                renderer.samples_per_frame,
                &ff_long,
                n_out_l,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                t0_long,
                true,
            ) {
                let wavs_s_opt = if same_gate {
                    Some(Vec::new())
                } else {
                    let ff_short = build_ff(nf_short);
                    let n_out_s = dry_short.len() / os;
                    cuda.apply_filter_grid_batch_ex(
                        &dry_short,
                        nf_short,
                        renderer.samples_per_frame,
                        &ff_short,
                        n_out_s,
                        renderer.sr,
                        renderer.is_6581,
                        aa_decim,
                        t0_short,
                        true,
                    )
                    .ok()
                };
                if let Some(wavs_s) = wavs_s_opt {
                    let score_one = |mut w: Vec<f32>| -> f32 {
                        if w.len() > n_target { w.truncate(n_target); } else if w.len() < n_target { w.resize(n_target, 0.0); }
                        compute_drum_patch_loss(
                            ref_feat,
                            &compute_drum_audio_features(&w, renderer.sr),
                            Some(bg),
                        )
                    };
                    let scored: Vec<f32> = if same_gate {
                        if use_par {
                            wavs_l.into_par_iter().map(score_one).collect()
                        } else {
                            wavs_l.into_iter().map(score_one).collect()
                        }
                    } else {
                        let score_pair = |(wl, ws): (Vec<f32>, Vec<f32>)| -> f32 {
                            let fl_long = score_one(wl);
                            let fl_short = score_one(ws);
                            DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
                        };
                        if use_par {
                            wavs_l.into_par_iter().zip(wavs_s.into_par_iter()).map(score_pair).collect()
                        } else {
                            wavs_l.into_iter().zip(wavs_s.into_iter()).map(score_pair).collect()
                        }
                    };
                    cuda_losses = Some(scored);
                }
            }
        }

        let f_losses: Vec<f32> = if let Some(cl) = cuda_losses {
            cl
        } else {
            let eval_filter_on_base = |fspec: &FilterSpec| {
                let mut wl = renderer.apply_filter_to_dry_ex(
                    &dry_long,
                    nf_long,
                    t0_long,
                    Some(fspec),
                    bg.role_ch,
                    true,
                    aa_decim,
                );
                if wl.len() > n_target {
                    wl.truncate(n_target);
                } else if wl.len() < n_target {
                    wl.resize(n_target, 0.0);
                }
                let fl_long = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&wl, renderer.sr),
                    Some(bg),
                );
                if same_gate {
                    return fl_long;
                }

                let mut ws = renderer.apply_filter_to_dry_ex(
                    &dry_short,
                    nf_short,
                    t0_short,
                    Some(fspec),
                    bg.role_ch,
                    true,
                    aa_decim,
                );
                if ws.len() > n_target {
                    ws.truncate(n_target);
                } else if ws.len() < n_target {
                    ws.resize(n_target, 0.0);
                }
                let fl_short = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&ws, renderer.sr),
                    Some(bg),
                );
                DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
            };

            if use_par {
                filter_grid.par_iter().map(eval_filter_on_base).collect()
            } else {
                filter_grid.iter().map(eval_filter_on_base).collect()
            }
        };

        for (lv, &fspec) in f_losses.into_iter().zip(filter_grid.iter()) {
            if lv < best_fl {
                best_fl = lv;
                best_fg = *bg;
                best_ff = fspec;
            }
        }
    }

    (best_fl, best_fg, best_ff)
}

#[allow(clippy::too_many_arguments)]
fn polish_drum_filtered_pair(
    best_fg: &mut SidGenome,
    best_ff: &mut FilterSpec,
    best_fl: &mut f32,
    eff_pitch: i32,
    ms: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
    allow_attack: bool,
) {
    if best_ff.filt_enabled != 0 {
        sanitize_drum_filter(best_ff);
        for step in [16i32, 8, 4, 2] {
            let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut f = *best_ff;
                    if f.filt_env_ticks > 0 {
                        f.filt_env_start =
                            ((f.filt_env_start as i32) + k * step).clamp(0x04, 0xFF) as u8;
                    } else {
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                    }
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            let losses: Vec<f32> = if use_par {
                cut_cands
                    .par_iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            } else {
                cut_cands
                    .iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            };
            for (lv, fspec) in losses.into_iter().zip(cut_cands.into_iter()) {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_ff = fspec;
                }
            }
        }

        let res_cands: Vec<FilterSpec> = (0u8..=15u8)
            .map(|r| {
                let mut f = *best_ff;
                f.filt_res = r;
                sanitize_drum_filter(&mut f);
                f
            })
            .collect();
        let res_losses: Vec<f32> = if use_par {
            res_cands
                .par_iter()
                .map(|f| {
                    eval_drum_dual_gate(
                        best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                    )
                })
                .collect()
        } else {
            res_cands
                .iter()
                .map(|f| {
                    eval_drum_dual_gate(
                        best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                    )
                })
                .collect()
        };
        for (lv, fspec) in res_losses.into_iter().zip(res_cands.into_iter()) {
            if lv < *best_fl {
                *best_fl = lv;
                *best_ff = fspec;
            }
        }

        if best_ff.filt_env_ticks > 0 {
            for step in [24i32, 12, 6] {
                let env_start_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&k| {
                        let mut f = *best_ff;
                        f.filt_env_start =
                            ((f.filt_env_start as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        sanitize_drum_filter(&mut f);
                        f
                    })
                    .collect();
                let el: Vec<f32> = if use_par {
                    env_start_cands
                        .par_iter()
                        .map(|f| {
                            eval_drum_dual_gate(
                                best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                            )
                        })
                        .collect()
                } else {
                    env_start_cands
                        .iter()
                        .map(|f| {
                            eval_drum_dual_gate(
                                best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                            )
                        })
                        .collect()
                };
                for (lv, fspec) in el.into_iter().zip(env_start_cands.into_iter()) {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_ff = fspec;
                    }
                }
            }

            let step_cands: Vec<FilterSpec> = [-16i8, -14, -12, -10, -8, -6, -4, -2, 2, 4, 6, 8, 10, 12, 14, 16]
                .iter()
                .map(|&st| {
                    let mut f = *best_ff;
                    f.filt_env_step = st;
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            let sl: Vec<f32> = if use_par {
                step_cands
                    .par_iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            } else {
                step_cands
                    .iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            };
            for (lv, fspec) in sl.into_iter().zip(step_cands.into_iter()) {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_ff = fspec;
                }
            }

            let tick_cands: Vec<FilterSpec> = [3u8, 5, 7, 9, 12, 16]
                .iter()
                .map(|&tk| {
                    let mut f = *best_ff;
                    f.filt_env_ticks = tk;
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            let tl: Vec<f32> = if use_par {
                tick_cands
                    .par_iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            } else {
                tick_cands
                    .iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            best_fg, Some(f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
                        )
                    })
                    .collect()
            };
            for (lv, fspec) in tl.into_iter().zip(tick_cands.into_iter()) {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_ff = fspec;
                }
            }
        }
    }

    let f_opt = if best_ff.filt_enabled != 0 {
        Some(*best_ff)
    } else {
        None
    };

    if allow_attack {
        let base_d = best_fg.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8)
            .map(|a_try| {
                let mut tg = *best_fg;
                tg.ad = (a_try << 4) | base_d;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &a_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(a_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    let base_a = best_fg.ad & 0xF0;
    let d_cands: Vec<SidGenome> = (0..=15u8)
        .map(|d_try| {
            let mut tg = *best_fg;
            tg.ad = base_a | d_try;
            tg
        })
        .collect();
    for (lv, tg) in eval_drum_cands(
        &d_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
    )
    .into_iter()
    .zip(d_cands.into_iter())
    {
        if lv < *best_fl {
            *best_fl = lv;
            *best_fg = tg;
        }
    }

    let base_r = best_fg.sr & 0x0F;
    let s_cands: Vec<SidGenome> = (0..=15u8)
        .map(|s_try| {
            let mut tg = *best_fg;
            tg.sr = (s_try << 4) | base_r;
            tg
        })
        .collect();
    for (lv, tg) in eval_drum_cands(
        &s_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
    )
    .into_iter()
    .zip(s_cands.into_iter())
    {
        if lv < *best_fl {
            *best_fl = lv;
            *best_fg = tg;
        }
    }

    let base_s = (best_fg.sr >> 4) & 0x0F;
    let r_cands: Vec<SidGenome> = (0..=15u8)
        .map(|r_try| {
            let mut tg = *best_fg;
            tg.sr = (base_s << 4) | r_try;
            tg
        })
        .collect();
    for (lv, tg) in eval_drum_cands(
        &r_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
    )
    .into_iter()
    .zip(r_cands.into_iter())
    {
        if lv < *best_fl {
            *best_fl = lv;
            *best_fg = tg;
        }
    }

    if genome_uses_pulse(best_fg) {
        for step in [96i32, 32] {
            let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut tg = *best_fg;
                    tg.pt_init = ((tg.pt_init as i32) + k * step).clamp(0x0018, 0x0FC0) as u16;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &pw_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
            )
            .into_iter()
            .zip(pw_cands.into_iter())
            {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_fg = tg;
                }
            }
        }
    }

    // Also polish WT notes, waveforms (incl. 8580 combo waves), and filter mode
    let wn = (best_fg.wt_len as usize).min(16);
    for row_i in 0..wn {
        let wb = best_fg.wt_wave[row_i];
        let nb = best_fg.wt_note[row_i];
        if (0x10..0xF0).contains(&wb) {
            if nb != 0x80 {
                let note_cands: Vec<SidGenome> = [-4i32, -2, -1, 1, 2, 4]
                    .iter()
                    .map(|&dn| {
                        let mut tg = *best_fg;
                        if nb > 0x80 {
                            tg.wt_note[row_i] = 0x80 | (((nb & 0x7F) as i32 + dn).clamp(6, 95) as u8);
                        } else {
                            tg.wt_note[row_i] = (nb as i32 + dn).clamp(0, 36) as u8;
                        }
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        tg
                    })
                    .collect();
                for (lv, tg) in eval_drum_cands(
                    &note_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
                )
                .into_iter()
                .zip(note_cands.into_iter())
                {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_fg = tg;
                    }
                }
            }
            let wave_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81, 0x15, 0x55, 0x35, 0x17, 0x57]
                .iter()
                .filter(|&&w| w != wb)
                .map(|&w| {
                    let mut tg = *best_fg;
                    tg.wt_wave[row_i] = w;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &wave_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
            )
            .into_iter()
            .zip(wave_cands.into_iter())
            {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_fg = tg;
                }
            }
        }
    }
    if best_ff.filt_enabled != 0 {
        let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0]
            .iter()
            .filter(|&&m| m != best_ff.filt_mode)
            .map(|&m| {
                let mut f = *best_ff;
                f.filt_mode = m;
                sanitize_drum_filter(&mut f);
                f
            })
            .collect();
        for f in mode_cands {
            let lv = eval_drum_dual_gate(
                best_fg, Some(&f), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
            );
            if lv < *best_fl {
                *best_fl = lv;
                *best_ff = f;
            }
        }
    }

    if genome_uses_mod_flag(best_fg) {
        let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
            .iter()
            .map(|&cstep| {
                let mut tg = *best_fg;
                tg.ring_mod_ratio =
                    (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 14.0);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &rm_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(rm_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    sanitize_drum_genome(best_fg, eff_pitch, ms);
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Drum2SidResult {
    pub g1: SidGenome,
    pub f1: FilterSpec,
    pub loss_1v: f32,
    pub has_2sid: u8,
    pub vol2: u8,
    pub _pad0: u16,
    pub g2: SidGenome,
    pub f2: FilterSpec,
    pub loss_2sid: f32,
    pub detune2_cents: f32,
}

const _: () = assert!(std::mem::size_of::<Drum2SidResult>() == 336);

fn render_drum_wav_for_gate_detuned(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    detune_cents: f32,
    n_target: usize,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let aa_decim = renderer.sr >= 44100;
    let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
        g,
        eff_pitch,
        gate_sec,
        1.0,
        1,
        true,
        detune_cents,
        aa_decim,
        Some(target_sec + 0.025),
    );
    let mut wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        filter,
        g.role_ch,
        true,
        aa_decim,
    );
    if wav.len() > n_target {
        wav.truncate(n_target);
    } else if wav.len() < n_target {
        wav.resize(n_target, 0.0);
    }
    wav
}

#[inline]
fn render_drum_wav_for_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    n_target: usize,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    render_drum_wav_for_gate_detuned(g, filter, eff_pitch, gate_sec, 0.0, n_target, renderer)
}

#[allow(clippy::too_many_arguments)]
fn eval_2sid_layer2_loss(
    y1_long: &[f32],
    y1_short: &[f32],
    y2_long: &[f32],
    y2_short: &[f32],
    vol2: u8,
    _g1: &SidGenome,
    _g2: &SidGenome,
    ref_feat: &DrumAudioFeatures,
    sr: u32,
) -> f32 {
    let m_long = mix_fixed_and_layer_vol(y1_long, 1.0, y2_long, vol2);
    let m_short = mix_fixed_and_layer_vol(y1_short, 1.0, y2_short, vol2);
    let f_long = compute_drum_audio_features(&m_long, sr);
    let f_short = compute_drum_audio_features(&m_short, sr);
    DRUM_GATE_LONG_W * compute_drum_patch_loss(ref_feat, &f_long, None)
        + DRUM_GATE_SHORT_W * compute_drum_patch_loss(ref_feat, &f_short, None)
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_cross_sid_2v(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum2SidResult {
    let (g1, f1, _init_l, _loss_1v) = optimize_drum_patch_internal(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
        true,
    );

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);

    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let f1_opt = active_filter_opt(&f1);
    let y1_long = render_drum_wav_for_gate_detuned(&g1, f1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
    let y1_short = render_drum_wav_for_gate_detuned(&g1, f1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer);
    let loss_1v_audio = DRUM_GATE_LONG_W
        * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y1_long, sr), None)
        + DRUM_GATE_SHORT_W
            * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y1_short, sr), None);
    report_subprogress(SUBSTAGE_CROSS_2V, 5, 1, 1, loss_1v_audio);

    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let mut g2_pool: Vec<(SidGenome, f32, Vec<FilterSpec>)> = Vec::new();
    let mut seen_g2: HashSet<(DrumBaseKey, i32)> = HashSet::new();

    let mut add_g2_group_detuned = |mut g: SidGenome, det_cents: f32, filters: Vec<FilterSpec>| {
        sanitize_drum_genome(&mut g, eff_pitch, ms);
        let det_q = (det_cents.clamp(-50.0, 50.0) * 10.0).round() as i32;
        if seen_g2.insert((drum_base_key(&g), det_q)) {
            g2_pool.push((g, det_cents.clamp(-50.0, 50.0), filters));
        }
    };
    let mut add_g2_group = |g: SidGenome, filters: Vec<FilterSpec>| {
        add_g2_group_detuned(g, 0.0, filters);
    };

    let noise_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x1E, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x2E, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x30, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x68, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0xB8, filt_res: 10, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x38, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x64, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x90, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x88, filt_res: 8, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xD0, filt_cutoff: 0x60, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x40, filt_res: 6, filt_voice_mask: 0x07, filt_env_start: 0xB0, filt_env_ticks: 8, filt_env_step: -14, ..Default::default() },
    ];
    let click_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x30, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x58, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x88, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
    ];
    let tonal_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x1C, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x40, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x78, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x30, filt_res: 5, filt_voice_mask: 0x07, filt_env_start: 0x98, filt_env_ticks: 8, filt_env_step: -12, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x38, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x64, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xB0, filt_cutoff: 0x4C, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
    ];

    // Seed Group A: Broadband Noise (snare wires, hi-hat/clap sizzle)
    for &n_note in &[0xD0u8, 0xD8, 0xDF] {
        for &(ad_v, sr_v) in &[(0x04u8, 0x04u8), (0x07, 0x07), (0x0A, 0x3A)] {
            add_g2_group(
                make_drum_genome(&[(0x81, n_note)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                noise_filters.clone(),
            );
        }
    }

    // Seed Group B: Short transient click (kick beater click, woodblock attack)
    for &(w_c, n_c) in &[(0x81u8, 0xD2u8), (0x41, 0xB8), (0x81, 0xC4)] {
        for &(ad_v, sr_v) in &[(0x02u8, 0x02u8), (0x04, 0x04)] {
            add_g2_group(
                make_drum_genome(&[(w_c, n_c)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                click_filters.clone(),
            );
        }
    }

    // Seed Group C: Tonal / Metallic body at eff_pitch offsets and g1 tonal pitch offsets
    let mut tonal_notes: Vec<u8> = Vec::new();
    let c_note = (eff_pitch - 12).clamp(0, 95);
    for &off in &[0i32, -12, 7, 12] {
        let an = 0x80 | ((c_note + off).clamp(6, 95) as u8);
        if !tonal_notes.contains(&an) {
            tonal_notes.push(an);
        }
    }
    let g1_tonal = (0..(g1.wt_len as usize).min(8))
        .find(|&i| (0x10..0xF0).contains(&g1.wt_wave[i]) && (g1.wt_wave[i] & 0xF0) != 0x80 && g1.wt_note[i] != 0x80)
        .map(|i| g1.wt_note[i]);
    if let Some(nb1) = g1_tonal {
        let base1 = if nb1 > 0x80 { (nb1 & 0x7F) as i32 } else { c_note + nb1 as i32 };
        for &off in &[0i32, -12, 7, 12] {
            let an = 0x80 | ((base1 + off).clamp(6, 95) as u8);
            if !tonal_notes.contains(&an) {
                tonal_notes.push(an);
            }
        }
    }
    for &extra in &[0xAAu8, 0xBA] {
        if !tonal_notes.contains(&extra) {
            tonal_notes.push(extra);
        }
    }

    for &tn in &tonal_notes {
        for &(w_t, rm_r) in &[(0x11u8, 1.498f32), (0x41, 1.498), (0x31, 1.498), (0x15, 1.414), (0x57, 1.587)] {
            for &(ad_v, sr_v) in &[(0x05u8, 0x05u8), (0x08, 0x08), (0x09, 0x59)] {
                add_g2_group(
                    make_drum_genome(&[(w_t, tn)], 0x0500, -1, ad_v, sr_v, gt_hr, rm_r, eff_pitch, ms),
                    tonal_filters.clone(),
                );
            }
        }
        // Multi-row L2 seeds: Pitch-Drop shell & Transient->Body & 0xF6 decay knee
        let d1_l2 = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
        let hi_n = 0x80 | (((tn & 0x7F) as i32 + 9).clamp(12, 95) as u8);
        add_g2_group(
            make_drum_genome(
                &[(0x11, hi_n), (0xF2, 48), (d1_l2, 0x80), (0xF1, 0x00)],
                0x0400, -1, 0x05, 0x06, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
        add_g2_group(
            make_drum_genome(
                &[(0x81, 0xCE), (0x11, tn)],
                0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
        add_g2_group(
            make_drum_genome(
                &[(0x11, tn), (d1_l2, 0x80), (0xF6, 0x16)],
                0x0400, -1, 0x02, 0xD3, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
    }
    // Multi-row L2 noise-shimmer loop seed
    add_g2_group(
        make_drum_genome(&[(0x81, 0xD8), (0x81, 0xDF)], 0x0400, 0, 0x07, 0x08, gt_hr, 1.498, eff_pitch, ms),
        noise_filters.clone(),
    );

    // Seed Group D (v2.3+): Targeted Blue-Island Layer 2 synthesis with 16-bit ±50c micro-detune
    let compass_l1 = compute_drum_diff_compass(ref_wav, &y1_long, sr);
    let bi = &compass_l1.blue_island;
    if bi.deficit_db > 3.0 {
        let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
        let (bi_note, bi_cents) = hz_to_gt2_note_and_cents(bi.f_hz);
        let bi_raw = (bi_note & 0x7F) as i32;
        let bi_cut = hz_to_gt2_cutoff_byte(bi.f_hz, is_6581);
        let bi_filters = vec![
            FilterSpec::default(),
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: bi_cut,
                filt_res: 5,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: bi_cut,
                filt_res: 9,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: ((bi_cut as i32) + 12).clamp(cut_floor as i32, 0xFF) as u8,
                filt_res: 4,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: ((bi_cut as i32) - 12).clamp(cut_floor as i32, 0xFF) as u8,
                filt_res: 3,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
        ];

        let mut bi_adsrs: Vec<(u8, u8)> = if bi.t_start_frac < 0.15 {
            vec![(0x03, 0x04), (0x06, 0x06), (0x09, 0x08)]
        } else {
            vec![(0x07, 0x07), (0x38, 0x08), (0x59, 0x09), (0x79, 0x48)]
        };
        let span_sec = ((bi.t_end_frac - bi.t_start_frac).max(0.10) as f64) * dur_sec;
        if span_sec > 0.35 {
            bi_adsrs.push((0x0A, 0x4A));
        }

        for &off in &[-1i32, 0, 1] {
            let nb = 0x80 | ((bi_raw + off).clamp(6, 95) as u8);
            let det_off = if off == 0 { bi_cents } else { 0.0 };
            for &(w_b, rm_b) in &[
                (0x11u8, 1.498f32),
                (0x41, 1.498),
                (0x21, 1.498),
                (0x15, 1.414),
                (0x57, 1.587),
            ] {
                for &(ad_v, sr_v) in &bi_adsrs {
                    add_g2_group_detuned(
                        make_drum_genome(&[(w_b, nb)], 0x0500, -1, ad_v, sr_v, gt_hr, rm_b, eff_pitch, ms),
                        det_off,
                        bi_filters.clone(),
                    );
                }
            }
        }
        if bi.f_hz > 1400.0 {
            for &n_noise in &[0xD2u8, 0xD8, 0xDF] {
                for &(ad_v, sr_v) in &bi_adsrs {
                    add_g2_group_detuned(
                        make_drum_genome(&[(0x81, n_noise)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                        0.0,
                        bi_filters.clone(),
                    );
                }
            }
        }
    }

    // Screen all Layer 2 (g2, detune2_cents, f2, vol2) combinations in parallel (dry y2 rendered once per g2)
    let eval_g2_group = |&(ref g2, det2, ref f_list): &(SidGenome, f32, Vec<FilterSpec>)| {
        let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g2,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            det2,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_s, nf_s, t0_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g2,
            eff_pitch,
            gate_short,
            1.0,
            1,
            true,
            det2,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let mut best_l = f32::INFINITY;
        let mut best_f = FilterSpec::default();
        let mut best_v = 10u8;
        for fspec in f_list {
            let f_opt = active_filter_opt(fspec);
            let mut y2_l = renderer.apply_filter_to_dry_ex(
                &dry_l, nf_l, t0_l, f_opt, g2.role_ch, true, aa_decim,
            );
            if y2_l.len() > n_target {
                y2_l.truncate(n_target);
            } else if y2_l.len() < n_target {
                y2_l.resize(n_target, 0.0);
            }
            let mut y2_s = renderer.apply_filter_to_dry_ex(
                &dry_s, nf_s, t0_s, f_opt, g2.role_ch, true, aa_decim,
            );
            if y2_s.len() > n_target {
                y2_s.truncate(n_target);
            } else if y2_s.len() < n_target {
                y2_s.resize(n_target, 0.0);
            }
            for &v2 in &[3u8, 6, 10, 15] {
                let lv = eval_2sid_layer2_loss(
                    &y1_long, &y1_short, &y2_l, &y2_s, v2, &g1, g2, &ref_feat, sr,
                );
                if lv < best_l {
                    best_l = lv;
                    best_f = *fspec;
                    best_v = v2;
                }
            }
        }
        (best_l, *g2, det2, best_f, best_v)
    };

    report_subprogress(SUBSTAGE_CROSS_2V, 15, 1, 1, loss_1v_audio);
    let mut ranked_l2: Vec<(f32, SidGenome, f32, FilterSpec, u8)> = if use_par {
        g2_pool.par_iter().map(eval_g2_group).collect()
    } else {
        g2_pool.iter().map(eval_g2_group).collect()
    };
    ranked_l2.sort_by(|a, b| a.0.total_cmp(&b.0));
    let screen_best_2v = ranked_l2.first().map(|x| x.0).unwrap_or(loss_1v_audio).min(loss_1v_audio);
    report_subprogress(SUBSTAGE_CROSS_2V, 50, 1, 1, screen_best_2v);

    let eval_pair_2v = |cand_g2: &SidGenome, det2: f32, cand_f2: &FilterSpec, vol2: u8| {
        let f2_opt = active_filter_opt(cand_f2);
        let y2_l = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_long, det2, n_target, &renderer,
        );
        let y2_s = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_short, det2, n_target, &renderer,
        );
        eval_2sid_layer2_loss(&y1_long, &y1_short, &y2_l, &y2_s, vol2, &g1, cand_g2, &ref_feat, sr)
    };

    let polish_vol2_for_pair = |cand_g2: &SidGenome, det2: f32, cand_f2: &FilterSpec| -> (f32, u8) {
        let f2_opt = active_filter_opt(cand_f2);
        let y2_l = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_long, det2, n_target, &renderer,
        );
        let y2_s = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_short, det2, n_target, &renderer,
        );
        let vols: [u8; 15] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        let scores: Vec<(f32, u8)> = if use_par {
            vols.par_iter()
                .map(|&v| {
                    (
                        eval_2sid_layer2_loss(&y1_long, &y1_short, &y2_l, &y2_s, v, &g1, cand_g2, &ref_feat, sr),
                        v,
                    )
                })
                .collect()
        } else {
            vols.iter()
                .map(|&v| {
                    (
                        eval_2sid_layer2_loss(&y1_long, &y1_short, &y2_l, &y2_s, v, &g1, cand_g2, &ref_feat, sr),
                        v,
                    )
                })
                .collect()
        };
        scores
            .into_iter()
            .min_by(|a, b| a.0.total_cmp(&b.0))
            .unwrap_or((f32::INFINITY, 10))
    };

    // Coordinate-polish (g2, detune2_cents, f2, vol2) on the top 2 Layer-2 seeds
    let mut best_2v_loss = loss_1v_audio;
    let mut best_g2 = SidGenome::default();
    let mut best_det2 = 0.0f32;
    let mut best_f2 = FilterSpec::default();
    let mut best_vol2 = 0u8;

    for (l2_idx, &(seed_l, seed_g2, seed_det2, seed_f2, seed_v2)) in ranked_l2.iter().take(2).enumerate() {
        let base_p = 55 + l2_idx * 20;
        report_subprogress(SUBSTAGE_CROSS_2V, base_p as u8, 1, 1, best_2v_loss.min(seed_l));
        let mut cg2 = seed_g2;
        let mut cdet2 = seed_det2.clamp(-50.0, 50.0);
        let mut cf2 = seed_f2;
        let mut cv2 = seed_v2;
        let mut cl = seed_l;

        // 1. Polish vol2 (1..=15)
        let (vl, vv) = polish_vol2_for_pair(&cg2, cdet2, &cf2);
        if vl < cl {
            cl = vl;
            cv2 = vv;
        }

        // 2. Polish A (0..=8), D, S, R
        let base_d = cg2.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8)
            .map(|a| {
                let mut tg = cg2;
                tg.ad = (a << 4) | base_d;
                tg
            })
            .collect();
        let a_losses: Vec<f32> = if use_par {
            a_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            a_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in a_losses.into_iter().zip(a_cands.into_iter()) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_a = cg2.ad & 0xF0;
        let d_cands: Vec<SidGenome> = (0..=15u8)
            .map(|d| {
                let mut tg = cg2;
                tg.ad = base_a | d;
                tg
            })
            .collect();
        let d_losses: Vec<f32> = if use_par {
            d_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            d_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in d_losses.into_iter().zip(d_cands.into_iter()) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_r = cg2.sr & 0x0F;
        let s_cands: Vec<SidGenome> = (0..=15u8)
            .map(|s| {
                let mut tg = cg2;
                tg.sr = (s << 4) | base_r;
                tg
            })
            .collect();
        let s_losses: Vec<f32> = if use_par {
            s_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            s_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in s_losses.into_iter().zip(s_cands.into_iter()) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_s = (cg2.sr >> 4) & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .map(|r| {
                let mut tg = cg2;
                tg.sr = (base_s << 4) | r;
                tg
            })
            .collect();
        let r_losses: Vec<f32> = if use_par {
            r_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            r_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in r_losses.into_iter().zip(r_cands.into_iter()) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        // 3. Polish g2 pitch (semitones)
        let nb0 = cg2.wt_note[0];
        if (0x10..0xF0).contains(&cg2.wt_wave[0]) && nb0 != 0x80 {
            let n_cands: Vec<SidGenome> = [-12i32, -7, -5, -2, -1, 1, 2, 5, 7, 12]
                .iter()
                .map(|&delta| {
                    let mut tg = cg2;
                    let base = if nb0 > 0x80 { (nb0 & 0x7F) as i32 } else { c_note + nb0 as i32 };
                    tg.wt_note[0] = 0x80 | ((base + delta).clamp(6, 95) as u8);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            let n_losses: Vec<f32> = if use_par {
                n_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            } else {
                n_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            };
            for (lv, tg) in n_losses.into_iter().zip(n_cands.into_iter()) {
                if lv < cl {
                    cl = lv;
                    cg2 = tg;
                }
            }
        }

        // 3b. Coarse-to-fine ±50c micro-detune polish (16-bit SID frequency precision)
        if (0x10..0xF0).contains(&cg2.wt_wave[0]) && (cg2.wt_wave[0] & 0xF0) != 0x80 {
            let steps_and_deltas: &[(f32, &[f32])] = &[
                (25.0, &[-50.0, -25.0, 25.0, 50.0]),
                (10.0, &[-10.0, 10.0]),
                (3.0, &[-3.0, 3.0]),
                (1.0, &[-1.0, 1.0]),
            ];
            for &(_step, deltas) in steps_and_deltas {
                let mut det_cands: Vec<f32> = Vec::with_capacity(deltas.len());
                for &dd in deltas {
                    let d = (cdet2 + dd).clamp(-50.0, 50.0);
                    if (d - cdet2).abs() > 1e-3 && !det_cands.iter().any(|&x| (x - d).abs() < 1e-3) {
                        det_cands.push(d);
                    }
                }
                if det_cands.is_empty() {
                    continue;
                }
                let det_losses: Vec<f32> = if use_par {
                    det_cands.par_iter().map(|&d| eval_pair_2v(&cg2, d, &cf2, cv2)).collect()
                } else {
                    det_cands.iter().map(|&d| eval_pair_2v(&cg2, d, &cf2, cv2)).collect()
                };
                for (lv, d) in det_losses.into_iter().zip(det_cands.into_iter()) {
                    if lv < cl {
                        cl = lv;
                        cdet2 = d;
                    }
                }
            }
        }

        // 3c. delay_frames (0..=3 via 0xE0) for multi-hit flams / delayed shimmer (Clap, Vibraslap, Snare)
        let delay_cands: Vec<SidGenome> = (1u8..=3u8)
            .map(|df| {
                let mut tg = crate::sid_model::with_silent_delay(&cg2, df);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        let delay_losses: Vec<f32> = if use_par {
            delay_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            delay_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in delay_losses.into_iter().zip(delay_cands.into_iter()) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        // 4. Polish ring_mod_ratio / PW if applicable
        report_subprogress(SUBSTAGE_CROSS_2V, (base_p + 10) as u8, 1, 1, best_2v_loss.min(cl));
        if genome_uses_mod_flag(&cg2) {
            let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
                .iter()
                .map(|&cstep| {
                    let mut tg = cg2;
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 14.0);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            let rm_losses: Vec<f32> = if use_par {
                rm_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            } else {
                rm_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            };
            for (lv, tg) in rm_losses.into_iter().zip(rm_cands.into_iter()) {
                if lv < cl {
                    cl = lv;
                    cg2 = tg;
                }
            }
        }
        if genome_uses_pulse(&cg2) {
            let pw_cands: Vec<SidGenome> = [0x0240u16, 0x0400, 0x0580, 0x0700]
                .iter()
                .map(|&pw| {
                    let mut tg = cg2;
                    tg.pt_init = pw;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            let pw_losses: Vec<f32> = if use_par {
                pw_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            } else {
                pw_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            };
            for (lv, tg) in pw_losses.into_iter().zip(pw_cands.into_iter()) {
                if lv < cl {
                    cl = lv;
                    cg2 = tg;
                }
            }
        }

        // 5. Polish f2 (cutoff & resonance) with dry detuned cg2 cached
        if cf2.filt_enabled != 0 {
            let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &cg2, eff_pitch, gate_long, 1.0, 1, true, cdet2, aa_decim, Some(target_sec + 0.025),
            );
            let (dry_s, nf_s, t0_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &cg2, eff_pitch, gate_short, 1.0, 1, true, cdet2, aa_decim, Some(target_sec + 0.025),
            );
            let eval_f2 = |fspec: &FilterSpec| {
                let mut y2_l = renderer.apply_filter_to_dry_ex(
                    &dry_l, nf_l, t0_l, Some(fspec), cg2.role_ch, true, aa_decim,
                );
                if y2_l.len() > n_target { y2_l.truncate(n_target); } else if y2_l.len() < n_target { y2_l.resize(n_target, 0.0); }
                let mut y2_s = renderer.apply_filter_to_dry_ex(
                    &dry_s, nf_s, t0_s, Some(fspec), cg2.role_ch, true, aa_decim,
                );
                if y2_s.len() > n_target { y2_s.truncate(n_target); } else if y2_s.len() < n_target { y2_s.resize(n_target, 0.0); }
                eval_2sid_layer2_loss(&y1_long, &y1_short, &y2_l, &y2_s, cv2, &g1, &cg2, &ref_feat, sr)
            };
            for step in [16i32, 8, 4, 2] {
                let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&k| {
                        let mut f = cf2;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        f
                    })
                    .collect();
                let f_losses: Vec<f32> = if use_par {
                    cut_cands.par_iter().map(eval_f2).collect()
                } else {
                    cut_cands.iter().map(eval_f2).collect()
                };
                for (lv, fspec) in f_losses.into_iter().zip(cut_cands.into_iter()) {
                    if lv < cl {
                        cl = lv;
                        cf2 = fspec;
                    }
                }
            }
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .map(|r| {
                    let mut f = cf2;
                    f.filt_res = r;
                    f
                })
                .collect();
            let res_losses: Vec<f32> = if use_par {
                res_cands.par_iter().map(eval_f2).collect()
            } else {
                res_cands.iter().map(eval_f2).collect()
            };
            for (lv, fspec) in res_losses.into_iter().zip(res_cands.into_iter()) {
                if lv < cl {
                    cl = lv;
                    cf2 = fspec;
                }
            }
            let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0]
                .iter()
                .filter(|&&m| m != cf2.filt_mode)
                .map(|&m| {
                    let mut f = cf2;
                    f.filt_mode = m;
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            for fspec in mode_cands {
                let lv = eval_f2(&fspec);
                if lv < cl {
                    cl = lv;
                    cf2 = fspec;
                }
            }
        }

        // 6. Final vol2 polish (1..=15)
        let (vl2, vv2) = polish_vol2_for_pair(&cg2, cdet2, &cf2);
        if vl2 < cl {
            cl = vl2;
            cv2 = vv2;
        }

        sanitize_drum_genome(&mut cg2, eff_pitch, ms);
        if cl < best_2v_loss {
            best_2v_loss = cl;
            best_g2 = cg2;
            best_det2 = cdet2;
            best_f2 = cf2;
            best_vol2 = cv2;
        }
        report_subprogress(SUBSTAGE_CROSS_2V, (base_p + 18) as u8, 1, 1, best_2v_loss);
    }
    // AP2.5: True complementary (L1 = pure tonal shell/mode, L2 = filtered broadband noise/transient)
    // split start pairs so Snare / Electric Snare / Hi-Hat drums can escape the compromised 1V basin.
    let mut split_best: Option<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, f32, u8)> = None;
    {
        let mut l1_tonal_cands: Vec<(SidGenome, FilterSpec)> = Vec::new();
        let d1_sp = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
        let l1_lp = FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x48, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() };
        let l1_bp = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x44, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() };
        for &tn in tonal_notes.iter().take(4) {
            let hi_n = 0x80 | (((tn & 0x7F) as i32 + 7).clamp(12, 95) as u8);
            for &(w_t, ad_t, sr_t) in &[
                (0x11u8, 0x05u8, 0x05u8),
                (0x41, 0x06, 0x06),
                (0x15, 0x07, 0x07),
            ] {
                let g_t = make_drum_genome(&[(w_t, tn)], 0x0480, -1, ad_t, sr_t, gt_hr, 1.498, eff_pitch, ms);
                l1_tonal_cands.push((g_t, FilterSpec::default()));
                l1_tonal_cands.push((g_t, l1_lp));
            }
            let g_drop = make_drum_genome(
                &[(0x11, hi_n), (0xF2, 48), (d1_sp, 0x80), (0xF1, 0x00)],
                0x0400, -1, 0x05, 0x05, gt_hr, 1.498, eff_pitch, ms,
            );
            l1_tonal_cands.push((g_drop, l1_lp));
            l1_tonal_cands.push((g_drop, l1_bp));
        }
        let l2_noise_cands: Vec<(SidGenome, FilterSpec)> = vec![
            (make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x58, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xDF)], 0x0400, -1, 0x08, 0x08, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x98, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xD4)], 0x0400, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x68, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x0A, 0x3A, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x80, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() }),
        ];
        let l2_rendered: Vec<(SidGenome, FilterSpec, Vec<f32>, Vec<f32>)> = l2_noise_cands
            .into_iter()
            .map(|(gn, fn_s)| {
                let mut yl = render_drum_wav_for_gate_detuned(&gn, active_filter_opt(&fn_s), eff_pitch, gate_long, 0.0, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let mut ys = render_drum_wav_for_gate_detuned(&gn, active_filter_opt(&fn_s), eff_pitch, gate_short, 0.0, n_target, &renderer);
                if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                (gn, fn_s, yl, ys)
            })
            .collect();
        let split_evals: Vec<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, u8)> = if use_par {
            l1_tonal_cands.par_iter().map(|&(gt, ft)| {
                let y1l = render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_long, 0.0, n_target, &renderer);
                let y1s = render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_short, 0.0, n_target, &renderer);
                let mut bl = f32::INFINITY;
                let mut bg2 = l2_rendered[0].0;
                let mut bf2 = l2_rendered[0].1;
                let mut bv2 = 8u8;
                for (gn, fn_s, y2l, y2s) in &l2_rendered {
                    for &v in &[5u8, 9, 13, 15] {
                        let lv = eval_2sid_layer2_loss(&y1l, &y1s, y2l, y2s, v, &gt, gn, &ref_feat, sr);
                        if lv < bl {
                            bl = lv;
                            bg2 = *gn;
                            bf2 = *fn_s;
                            bv2 = v;
                        }
                    }
                }
                (bl, gt, ft, bg2, bf2, bv2)
            }).collect()
        } else {
            l1_tonal_cands.iter().map(|&(gt, ft)| {
                let y1l = render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_long, 0.0, n_target, &renderer);
                let y1s = render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_short, 0.0, n_target, &renderer);
                let mut bl = f32::INFINITY;
                let mut bg2 = l2_rendered[0].0;
                let mut bf2 = l2_rendered[0].1;
                let mut bv2 = 8u8;
                for (gn, fn_s, y2l, y2s) in &l2_rendered {
                    for &v in &[5u8, 9, 13, 15] {
                        let lv = eval_2sid_layer2_loss(&y1l, &y1s, y2l, y2s, v, &gt, gn, &ref_feat, sr);
                        if lv < bl {
                            bl = lv;
                            bg2 = *gn;
                            bf2 = *fn_s;
                            bv2 = v;
                        }
                    }
                }
                (bl, gt, ft, bg2, bf2, bv2)
            }).collect()
        };
        if let Some((sl, sg1, sf1, sg2, sf2, sv2)) = split_evals.into_iter().min_by(|a, b| a.0.total_cmp(&b.0)) {
            if sl.is_finite() {
                split_best = Some((sl, sg1, sf1, sg2, sf2, 0.0f32, sv2));
            }
        }
    }

    // Helper: true L1 <-> L2 Alternating Block-Coordinate Polish + full Joint-SA over both layers
    let refine_2v_pair = |init_l: f32, init_g1: SidGenome, init_f1: FilterSpec, init_g2: SidGenome, init_f2: FilterSpec, init_det2: f32, init_vol2: u8, seed_salt: u64|
        -> (f32, SidGenome, FilterSpec, SidGenome, FilterSpec, f32, u8)
    {
        let mut p_loss = init_l;
        let mut p_g1 = init_g1;
        let mut p_f1 = init_f1;
        let mut p_g2 = init_g2;
        let mut p_f2 = init_f2;
        let mut p_det2 = init_det2;
        let mut p_vol2 = init_vol2;

        for _alt_round in 0..2 {
            // --- Phase A: Polish L1 against fixed L2 ---
            let f2_opt = active_filter_opt(&p_f2);
            let mut y2_l = render_drum_wav_for_gate_detuned(&p_g2, f2_opt, eff_pitch, gate_long, p_det2, n_target, &renderer);
            if y2_l.len() > n_target { y2_l.truncate(n_target); } else if y2_l.len() < n_target { y2_l.resize(n_target, 0.0); }
            let mut y2_s = render_drum_wav_for_gate_detuned(&p_g2, f2_opt, eff_pitch, gate_short, p_det2, n_target, &renderer);
            if y2_s.len() > n_target { y2_s.truncate(n_target); } else if y2_s.len() < n_target { y2_s.resize(n_target, 0.0); }

            let eval_l1_fixed_l2 = |cg1: &SidGenome, cf1: &FilterSpec| -> f32 {
                let cf1_opt = active_filter_opt(cf1);
                let y1_l = render_drum_wav_for_gate_detuned(cg1, cf1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
                let y1_s = render_drum_wav_for_gate_detuned(cg1, cf1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer);
                eval_2sid_layer2_loss(&y1_l, &y1_s, &y2_l, &y2_s, p_vol2, cg1, &p_g2, &ref_feat, sr)
            };
            let eval_cands_l1 = |cands: &[SidGenome], cf1: &FilterSpec| -> Vec<f32> {
                if use_par {
                    cands.par_iter().map(|t| eval_l1_fixed_l2(t, cf1)).collect()
                } else {
                    cands.iter().map(|t| eval_l1_fixed_l2(t, cf1)).collect()
                }
            };

            let d1_now = p_g1.ad & 0x0F;
            let a1_cands: Vec<SidGenome> = (0..=8u8).map(|a| { let mut t = p_g1; t.ad = (a << 4) | d1_now; t }).collect();
            for (lv, tg) in eval_cands_l1(&a1_cands, &p_f1).into_iter().zip(a1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let a1_now = p_g1.ad & 0xF0;
            let d1_cands: Vec<SidGenome> = (0..=15u8).map(|d| { let mut t = p_g1; t.ad = a1_now | d; t }).collect();
            for (lv, tg) in eval_cands_l1(&d1_cands, &p_f1).into_iter().zip(d1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let r1_now = p_g1.sr & 0x0F;
            let s1_cands: Vec<SidGenome> = (0..=15u8).map(|s| { let mut t = p_g1; t.sr = (s << 4) | r1_now; t }).collect();
            for (lv, tg) in eval_cands_l1(&s1_cands, &p_f1).into_iter().zip(s1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let s1_now = (p_g1.sr >> 4) & 0x0F;
            let r1_cands: Vec<SidGenome> = (0..=15u8).map(|r| { let mut t = p_g1; t.sr = (s1_now << 4) | r; t }).collect();
            for (lv, tg) in eval_cands_l1(&r1_cands, &p_f1).into_iter().zip(r1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let wn1 = (p_g1.wt_len as usize).min(16);
            if wn1 > 0 && (0x10..0xF0).contains(&p_g1.wt_wave[0]) {
                let w1_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x41, 0x31, 0x51, 0x71, 0x81, 0x15, 0x55, 0x17]
                    .iter()
                    .filter(|&&w| w != p_g1.wt_wave[0])
                    .map(|&w| { let mut t = p_g1; t.wt_wave[0] = w; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                    .collect();
                for (lv, tg) in eval_cands_l1(&w1_cands, &p_f1).into_iter().zip(w1_cands) {
                    if lv < p_loss { p_loss = lv; p_g1 = tg; }
                }
            }
            for df in 1u8..=3u8 {
                let mut tg = crate::sid_model::with_silent_delay(&p_g1, df);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                let lv = eval_l1_fixed_l2(&tg, &p_f1);
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            if p_f1.filt_enabled != 0 {
                // Dry-buffer caching (A3): synthesize pre-filter dry L1 once for all mode/cutoff sweeps
                let aa_sc = renderer.sr >= 44100;
                let target_sec_sc = n_target as f64 / (renderer.sr as f64);
                let (d1_l, nf1_l, t0_1_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    &p_g1, eff_pitch, gate_long, 1.0, 1, true, 0.0, aa_sc, Some(target_sec_sc + 0.025),
                );
                let (d1_s, nf1_s, t0_1_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    &p_g1, eff_pitch, gate_short, 1.0, 1, true, 0.0, aa_sc, Some(target_sec_sc + 0.025),
                );
                let eval_f1_cached = |cf1: &FilterSpec| -> f32 {
                    let cf1_opt = active_filter_opt(cf1);
                    let mut y1_l = renderer.apply_filter_to_dry_ex(&d1_l, nf1_l, t0_1_l, cf1_opt, p_g1.role_ch, true, aa_sc);
                    if y1_l.len() > n_target { y1_l.truncate(n_target); } else if y1_l.len() < n_target { y1_l.resize(n_target, 0.0); }
                    let mut y1_s = renderer.apply_filter_to_dry_ex(&d1_s, nf1_s, t0_1_s, cf1_opt, p_g1.role_ch, true, aa_sc);
                    if y1_s.len() > n_target { y1_s.truncate(n_target); } else if y1_s.len() < n_target { y1_s.resize(n_target, 0.0); }
                    eval_2sid_layer2_loss(&y1_l, &y1_s, &y2_l, &y2_s, p_vol2, &p_g1, &p_g2, &ref_feat, sr)
                };
                for &m in &[0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0] {
                    let mut tf = p_f1;
                    tf.filt_mode = m;
                    sanitize_drum_filter(&mut tf);
                    let lv = eval_f1_cached(&tf);
                    if lv < p_loss { p_loss = lv; p_f1 = tf; }
                }
                for step in [16i32, 8, 4] {
                    for &k in &[-1i32, 1] {
                        let mut tf = p_f1;
                        tf.filt_cutoff = ((tf.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        sanitize_drum_filter(&mut tf);
                        let lv = eval_f1_cached(&tf);
                        if lv < p_loss { p_loss = lv; p_f1 = tf; }
                    }
                }
            }

            // --- Phase B: Re-polish L2 against the UPDATED L1 (true L1 <-> L2 alternating!) ---
            let f1_opt_new = active_filter_opt(&p_f1);
            let y1_l_new = render_drum_wav_for_gate_detuned(&p_g1, f1_opt_new, eff_pitch, gate_long, 0.0, n_target, &renderer);
            let y1_s_new = render_drum_wav_for_gate_detuned(&p_g1, f1_opt_new, eff_pitch, gate_short, 0.0, n_target, &renderer);
            let eval_l2_fixed_l1 = |cg2: &SidGenome, cf2: &FilterSpec, cdet2: f32, cv2: u8| -> f32 {
                let mut yl = render_drum_wav_for_gate_detuned(cg2, active_filter_opt(cf2), eff_pitch, gate_long, cdet2, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let mut ys = render_drum_wav_for_gate_detuned(cg2, active_filter_opt(cf2), eff_pitch, gate_short, cdet2, n_target, &renderer);
                if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                eval_2sid_layer2_loss(&y1_l_new, &y1_s_new, &yl, &ys, cv2, &p_g1, cg2, &ref_feat, sr)
            };
            let eval_cands_l2 = |cands: &[SidGenome], cf2: &FilterSpec| -> Vec<f32> {
                if use_par {
                    cands.par_iter().map(|t| eval_l2_fixed_l1(t, cf2, p_det2, p_vol2)).collect()
                } else {
                    cands.iter().map(|t| eval_l2_fixed_l1(t, cf2, p_det2, p_vol2)).collect()
                }
            };

            let d2_now = p_g2.ad & 0x0F;
            let a2_cands: Vec<SidGenome> = (0..=8u8).map(|a| { let mut t = p_g2; t.ad = (a << 4) | d2_now; t }).collect();
            for (lv, tg) in eval_cands_l2(&a2_cands, &p_f2).into_iter().zip(a2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let a2_now = p_g2.ad & 0xF0;
            let d2_cands: Vec<SidGenome> = (0..=15u8).map(|d| { let mut t = p_g2; t.ad = a2_now | d; t }).collect();
            for (lv, tg) in eval_cands_l2(&d2_cands, &p_f2).into_iter().zip(d2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let r2_now = p_g2.sr & 0x0F;
            let s2_cands: Vec<SidGenome> = [0u8, 3, 6, 9, 12, 15].iter().map(|&s| { let mut t = p_g2; t.sr = (s << 4) | r2_now; t }).collect();
            for (lv, tg) in eval_cands_l2(&s2_cands, &p_f2).into_iter().zip(s2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let s2_now = (p_g2.sr >> 4) & 0x0F;
            let r2_cands: Vec<SidGenome> = (0..=15u8).map(|r| { let mut t = p_g2; t.sr = (s2_now << 4) | r; t }).collect();
            for (lv, tg) in eval_cands_l2(&r2_cands, &p_f2).into_iter().zip(r2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            if p_f2.filt_enabled != 0 {
                // Dry-buffer caching (A3): synthesize pre-filter dry L2 once for all mode/cutoff sweeps
                let aa_sc = renderer.sr >= 44100;
                let target_sec_sc = n_target as f64 / (renderer.sr as f64);
                let (d2_l, nf2_l, t0_2_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    &p_g2, eff_pitch, gate_long, 1.0, 1, true, p_det2, aa_sc, Some(target_sec_sc + 0.025),
                );
                let (d2_s, nf2_s, t0_2_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    &p_g2, eff_pitch, gate_short, 1.0, 1, true, p_det2, aa_sc, Some(target_sec_sc + 0.025),
                );
                let eval_f2_cached = |cf2: &FilterSpec| -> f32 {
                    let cf2_opt = active_filter_opt(cf2);
                    let mut yl = renderer.apply_filter_to_dry_ex(&d2_l, nf2_l, t0_2_l, cf2_opt, p_g2.role_ch, true, aa_sc);
                    if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                    let mut ys = renderer.apply_filter_to_dry_ex(&d2_s, nf2_s, t0_2_s, cf2_opt, p_g2.role_ch, true, aa_sc);
                    if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                    eval_2sid_layer2_loss(&y1_l_new, &y1_s_new, &yl, &ys, p_vol2, &p_g1, &p_g2, &ref_feat, sr)
                };
                for &m in &[0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0] {
                    let mut tf = p_f2;
                    tf.filt_mode = m;
                    sanitize_drum_filter(&mut tf);
                    let lv = eval_f2_cached(&tf);
                    if lv < p_loss { p_loss = lv; p_f2 = tf; }
                }
                for step in [16i32, 8, 4] {
                    for &k in &[-1i32, 1] {
                        let mut tf = p_f2;
                        tf.filt_cutoff = ((tf.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        sanitize_drum_filter(&mut tf);
                        let lv = eval_f2_cached(&tf);
                        if lv < p_loss { p_loss = lv; p_f2 = tf; }
                    }
                }
            }
            // Re-polish vol balance against updated L1 & L2 (both L1=15/L2=v AND L2=15/L1=v via swap, Lever 3)
            let mut y2_l_new = render_drum_wav_for_gate_detuned(&p_g2, active_filter_opt(&p_f2), eff_pitch, gate_long, p_det2, n_target, &renderer);
            if y2_l_new.len() > n_target { y2_l_new.truncate(n_target); } else if y2_l_new.len() < n_target { y2_l_new.resize(n_target, 0.0); }
            let mut y2_s_new = render_drum_wav_for_gate_detuned(&p_g2, active_filter_opt(&p_f2), eff_pitch, gate_short, p_det2, n_target, &renderer);
            if y2_s_new.len() > n_target { y2_s_new.truncate(n_target); } else if y2_s_new.len() < n_target { y2_s_new.resize(n_target, 0.0); }
            let mut best_swap_v: Option<u8> = None;
            for v in 1u8..=15u8 {
                let lv = eval_2sid_layer2_loss(&y1_l_new, &y1_s_new, &y2_l_new, &y2_s_new, v, &p_g1, &p_g2, &ref_feat, sr);
                if lv < p_loss { p_loss = lv; p_vol2 = v; best_swap_v = None; }
                let lv_sw = eval_2sid_layer2_loss(&y2_l_new, &y2_s_new, &y1_l_new, &y1_s_new, v, &p_g2, &p_g1, &ref_feat, sr);
                if lv_sw < p_loss { p_loss = lv_sw; p_vol2 = v; best_swap_v = Some(v); }
            }
            if let Some(sv) = best_swap_v {
                std::mem::swap(&mut p_g1, &mut p_g2);
                std::mem::swap(&mut p_f1, &mut p_f2);
                p_det2 = -p_det2;
                p_vol2 = sv;
            }
        }

        // Joint-SA across (L1, L2) simultaneously with per-layer WAV caching (A1)
        let mut rng_j = SmallRng::seed_from_u64(task_seed.wrapping_add(seed_salt));
        let mut cur_j_l = p_loss;
        let mut cur_j = (p_g1, p_f1, p_g2, p_f2, p_det2, p_vol2);
        let mut cur_y1_l = render_drum_wav_for_gate_detuned(&cur_j.0, active_filter_opt(&cur_j.1), eff_pitch, gate_long, 0.0, n_target, &renderer);
        let mut cur_y1_s = render_drum_wav_for_gate_detuned(&cur_j.0, active_filter_opt(&cur_j.1), eff_pitch, gate_short, 0.0, n_target, &renderer);
        let mut cur_y2_l = render_drum_wav_for_gate_detuned(&cur_j.2, active_filter_opt(&cur_j.3), eff_pitch, gate_long, cur_j.4, n_target, &renderer);
        if cur_y2_l.len() > n_target { cur_y2_l.truncate(n_target); } else if cur_y2_l.len() < n_target { cur_y2_l.resize(n_target, 0.0); }
        let mut cur_y2_s = render_drum_wav_for_gate_detuned(&cur_j.2, active_filter_opt(&cur_j.3), eff_pitch, gate_short, cur_j.4, n_target, &renderer);
        if cur_y2_s.len() > n_target { cur_y2_s.truncate(n_target); } else if cur_y2_s.len() < n_target { cur_y2_s.resize(n_target, 0.0); }
        let j_steps = (iterations as usize / 2).clamp(48, 140);
        let j_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        for s_idx in 0..j_steps {
            let mut nxt = cur_j;
            let layer_pick = rng_j.random_range(0..2);
            let (g_mut, f_mut) = if layer_pick == 0 { (&mut nxt.0, &mut nxt.1) } else { (&mut nxt.2, &mut nxt.3) };
            match rng_j.random_range(0..8) {
                0 => {
                    let a = ((g_mut.ad >> 4) as i32 + rng_j.random_range(-2..=2)).clamp(0, 8) as u8;
                    let d = ((g_mut.ad & 0x0F) as i32 + rng_j.random_range(-2..=2)).clamp(0, 15) as u8;
                    let s = (((g_mut.sr >> 4) & 0x0F) as i32 + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    let r = ((g_mut.sr & 0x0F) as i32 + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    g_mut.ad = (a << 4) | d;
                    g_mut.sr = (s << 4) | r;
                }
                1 => mutate_drum_wt_structural(g_mut, &mut rng_j, eff_pitch, ms),
                2 => {
                    if f_mut.filt_enabled == 0 {
                        *f_mut = FilterSpec {
                            filt_enabled: 1,
                            filt_mode: j_modes[rng_j.random_range(0..j_modes.len())],
                            filt_cutoff: rng_j.random_range(0x20u8..=0xD8u8),
                            filt_res: rng_j.random_range(1u8..=12u8),
                            filt_voice_mask: 0x07,
                            ..FilterSpec::default()
                        };
                    } else {
                        if rng_j.random_range(0..4) == 0 {
                            f_mut.filt_mode = j_modes[rng_j.random_range(0..j_modes.len())];
                        }
                        if rng_j.random_range(0..5) == 0 {
                            match rng_j.random_range(0..3) {
                                0 => {
                                    f_mut.filt_env_ticks = 0;
                                    f_mut.filt_env_step = 0;
                                    f_mut.filt_stage2_delay = 0;
                                }
                                1 => {
                                    f_mut.filt_stage2_delay = 0;
                                    f_mut.filt_env_ticks = rng_j.random_range(4..=12);
                                    f_mut.filt_env_start = rng_j.random_range(0x24u8..=0xD8u8);
                                    let st = rng_j.random_range(-14i8..=14i8);
                                    f_mut.filt_env_step = if st == 0 { -8 } else { st };
                                }
                                _ => {
                                    f_mut.filt_env_ticks = 0;
                                    f_mut.filt_env_step = 0;
                                    f_mut.filt_stage2_delay = rng_j.random_range(1u8..=3u8);
                                    f_mut.filt_stage2_mode = j_modes[rng_j.random_range(0..j_modes.len())];
                                    f_mut.filt_stage2_cutoff = rng_j.random_range(0x24u8..=0xD0u8);
                                    f_mut.filt_stage2_res_mask = (rng_j.random_range(1u8..=12u8) << 4) | 0x07;
                                }
                            }
                        }
                        f_mut.filt_cutoff = ((f_mut.filt_cutoff as i32) + rng_j.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                        f_mut.filt_res = ((f_mut.filt_res as i32) + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    }
                    sanitize_drum_filter(f_mut);
                }
                3 => {
                    nxt.5 = ((nxt.5 as i32) + rng_j.random_range(-3..=3)).clamp(1, 15) as u8;
                }
                4 if genome_uses_pulse(g_mut) => {
                    g_mut.pt_init = ((g_mut.pt_init as i32) + rng_j.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                }
                5 if genome_uses_mod_flag(g_mut) => {
                    let step = rng_j.random_range(-5i32..=5);
                    g_mut.ring_mod_ratio = (g_mut.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 14.0);
                }
                6 => {
                    let df = rng_j.random_range(1u8..=3u8);
                    *g_mut = crate::sid_model::with_silent_delay(g_mut, df);
                }
                _ => {
                    nxt.4 = (nxt.4 + rng_j.random_range(-12.0f32..=12.0f32)).clamp(-50.0, 50.0);
                }
            }
            sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
            sanitize_drum_genome(&mut nxt.2, eff_pitch, ms);
            let l1_changed = nxt.0 != cur_j.0 || nxt.1 != cur_j.1;
            let l2_changed = nxt.2 != cur_j.2 || nxt.3 != cur_j.3 || (nxt.4 - cur_j.4).abs() > 1e-4;
            if !l1_changed && !l2_changed && nxt.5 == cur_j.5 {
                continue;
            }
            let new_y1 = if l1_changed {
                Some((
                    render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_long, 0.0, n_target, &renderer),
                    render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_short, 0.0, n_target, &renderer),
                ))
            } else {
                None
            };
            let new_y2 = if l2_changed {
                let mut yl = render_drum_wav_for_gate_detuned(&nxt.2, active_filter_opt(&nxt.3), eff_pitch, gate_long, nxt.4, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let mut ys = render_drum_wav_for_gate_detuned(&nxt.2, active_filter_opt(&nxt.3), eff_pitch, gate_short, nxt.4, n_target, &renderer);
                if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                Some((yl, ys))
            } else {
                None
            };
            let (y1_l_ref, y1_s_ref) = match &new_y1 {
                Some((l, s)) => (l.as_slice(), s.as_slice()),
                None => (cur_y1_l.as_slice(), cur_y1_s.as_slice()),
            };
            let (y2_l_ref, y2_s_ref) = match &new_y2 {
                Some((l, s)) => (l.as_slice(), s.as_slice()),
                None => (cur_y2_l.as_slice(), cur_y2_s.as_slice()),
            };
            let lv = eval_2sid_layer2_loss(y1_l_ref, y1_s_ref, y2_l_ref, y2_s_ref, nxt.5, &nxt.0, &nxt.2, &ref_feat, sr);
            let temp = (0.12 * (1.0 - (s_idx as f32) / (j_steps as f32))).max(0.01);
            let delta = lv - cur_j_l;
            if delta < -1e-4 || (delta > 0.0 && rng_j.random::<f32>() < (-delta / temp).exp()) {
                cur_j_l = lv;
                cur_j = nxt;
                if let Some((l, s)) = new_y1 {
                    cur_y1_l = l;
                    cur_y1_s = s;
                }
                if let Some((l, s)) = new_y2 {
                    cur_y2_l = l;
                    cur_y2_s = s;
                }
                if lv < p_loss {
                    p_loss = lv;
                    p_g1 = nxt.0;
                    p_f1 = nxt.1;
                    p_g2 = nxt.2;
                    p_f2 = nxt.3;
                    p_det2 = nxt.4;
                    p_vol2 = nxt.5;
                }
            }
        }
        (p_loss, p_g1, p_f1, p_g2, p_f2, p_det2, p_vol2)
    };

    let mut best_g1 = g1;
    let mut best_f1 = f1;
    if best_vol2 > 0 {
        let (rl, rg1, rf1, rg2, rf2, rdet2, rvol2) = refine_2v_pair(
            best_2v_loss, best_g1, best_f1, best_g2, best_f2, best_det2, best_vol2, 0x2B2B_2B2B,
        );
        if rl < best_2v_loss {
            best_2v_loss = rl;
            best_g1 = rg1;
            best_f1 = rf1;
            best_g2 = rg2;
            best_f2 = rf2;
            best_det2 = rdet2;
            best_vol2 = rvol2;
        }
    }
    if let Some((sl, sg1, sf1, sg2, sf2, sdet2, svol2)) = split_best {
        let (rl, rg1, rf1, rg2, rf2, rdet2, rvol2) = refine_2v_pair(
            sl, sg1, sf1, sg2, sf2, sdet2, svol2, 0x5A5A_A5A5,
        );
        if rl < best_2v_loss {
            best_2v_loss = rl;
            best_g1 = rg1;
            best_f1 = rf1;
            best_g2 = rg2;
            best_f2 = rf2;
            best_det2 = rdet2;
            best_vol2 = rvol2;
        }
    }

    report_subprogress(SUBSTAGE_CROSS_2V, 95, 1, 1, best_2v_loss);

    if best_vol2 > 0 && best_2v_loss <= loss_1v_audio - 0.010 {
        Drum2SidResult {
            g1: best_g1,
            f1: best_f1,
            loss_1v: loss_1v_audio,
            has_2sid: 1,
            vol2: best_vol2,
            _pad0: 0,
            g2: best_g2,
            f2: best_f2,
            loss_2sid: best_2v_loss,
            detune2_cents: best_det2,
        }
    } else {
        Drum2SidResult {
            g1,
            f1,
            loss_1v: loss_1v_audio,
            has_2sid: 0,
            vol2: 0,
            _pad0: 0,
            g2: SidGenome::default(),
            f2: FilterSpec::default(),
            loss_2sid: loss_1v_audio,
            detune2_cents: 0.0,
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Drum3SidResult {
    pub g1: SidGenome,
    pub f1: FilterSpec,
    pub g2: SidGenome,
    pub f2: FilterSpec,
    pub g3: SidGenome,
    pub f3: FilterSpec,
    pub detune1_cents: f32,
    pub detune2_cents: f32,
    pub detune3_cents: f32,
    pub loss_2sid: f32,
    pub loss_3sid: f32,
    pub vol1: u8,
    pub vol2: u8,
    pub vol3: u8,
    pub has_3sid: u8,
}

/// Optimizes a 3rd Cross-SID drum layer (`g3, f3, detune3_cents, vol3`) on top of an existing
/// 2-layer drum (`res2`) via Blue-Island residual analysis + `(vol1, vol2, vol3)` rebalancing
/// and alternating `L3` polish.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_cross_sid_3v(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum3SidResult {
    let mut out = Drum3SidResult {
        g1: res2.g1,
        f1: res2.f1,
        g2: res2.g2,
        f2: res2.f2,
        detune1_cents: 0.0,
        detune2_cents: res2.detune2_cents,
        loss_2sid: res2.loss_2sid,
        loss_3sid: res2.loss_2sid,
        vol1: 15,
        vol2: if res2.has_2sid != 0 { res2.vol2.clamp(1, 15) } else { 0 },
        vol3: 0,
        has_3sid: 0,
        ..Drum3SidResult::default()
    };
    if res2.has_2sid == 0 || ref_wav.is_empty() {
        return out;
    }

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let f1_opt = active_filter_opt(&out.f1);
    let f2_opt = active_filter_opt(&out.f2);
    let y1_l = render_drum_wav_for_gate_detuned(&out.g1, f1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
    let y1_s = render_drum_wav_for_gate_detuned(&out.g1, f1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer);
    let y2_l = render_drum_wav_for_gate_detuned(&out.g2, f2_opt, eff_pitch, gate_long, out.detune2_cents, n_target, &renderer);
    let y2_s = render_drum_wav_for_gate_detuned(&out.g2, f2_opt, eff_pitch, gate_short, out.detune2_cents, n_target, &renderer);

    let y12_l = mix_fixed_and_layer_vol(&y1_l, layer_vol_to_gain(out.vol1), &y2_l, out.vol2);
    let y12_s = mix_fixed_and_layer_vol(&y1_s, layer_vol_to_gain(out.vol1), &y2_s, out.vol2);
    let v12_sum = layer_vol_to_gain(out.vol1) + layer_vol_to_gain(out.vol2);

    let compass = compute_drum_diff_compass(ref_wav, &y12_l, sr);
    let bi = &compass.blue_island;
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let c_note = (eff_pitch - 12).clamp(0, 95);

    let mut g3_pool: Vec<(SidGenome, f32, Vec<FilterSpec>)> = Vec::new();
    let mut seen_g3: HashSet<(DrumBaseKey, i32)> = HashSet::new();
    let mut push_g3 = |mut g: SidGenome, det: f32, flist: Vec<FilterSpec>| {
        sanitize_drum_genome(&mut g, eff_pitch, ms);
        let dq = (det.clamp(-50.0, 50.0) * 10.0).round() as i32;
        if seen_g3.insert((drum_base_key(&g), dq)) {
            g3_pool.push((g, det.clamp(-50.0, 50.0), flist));
        }
    };

    let res_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x70, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x68, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x48, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x90, filt_res: 9, filt_voice_mask: 0x07, ..Default::default() },
    ];

    if bi.deficit_db > 2.0 {
        let (bi_n, bi_c) = hz_to_gt2_note_and_cents(bi.f_hz);
        let bi_cut = hz_to_gt2_cutoff_byte(bi.f_hz, is_6581);
        let bi_filt = vec![
            FilterSpec::default(),
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: bi_cut, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: bi_cut, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: bi_cut, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        ];
        let nb = 0x80 | ((bi_n & 0x7F).clamp(6, 95));
        for &w in &[0x11u8, 0x41, 0x15, 0x57, 0x35] {
            for &(ad_v, sr_v) in &[(0x04u8, 0x04u8), (0x07, 0x07), (0x0A, 0x3A)] {
                push_g3(
                    make_drum_genome(&[(w, nb)], 0x0480, -1, ad_v, sr_v, gt_hr, 1.587, eff_pitch, ms),
                    bi_c,
                    bi_filt.clone(),
                );
            }
        }
    }
    // Crisp transient / click + RingMod + Noise shimmer layer 3 candidates
    for &(w, n, rm) in &[
        (0x81u8, 0xD8u8, 1.498f32),
        (0x81, 0xDF, 1.498),
        (0x15, 0x80 | (c_note.clamp(6, 95) as u8), 1.85),
        (0x57, 0x80 | ((c_note + 7).clamp(6, 95) as u8), 2.24),
        (0x11, 0x80 | (c_note.clamp(6, 95) as u8), 1.498),
    ] {
        for &(ad_v, sr_v) in &[(0x03u8, 0x03u8), (0x06, 0x06), (0x09, 0x28)] {
            push_g3(
                make_drum_genome(&[(w, n)], 0x0400, -1, ad_v, sr_v, gt_hr, rm, eff_pitch, ms),
                0.0,
                res_filters.clone(),
            );
        }
    }

    let eval_3v_mix = |y3_l: &[f32], y3_s: &[f32], v3: u8| -> f32 {
        let mix_l = mix_fixed_and_layer_vol(&y12_l, v12_sum, y3_l, v3);
        let mix_s = mix_fixed_and_layer_vol(&y12_s, v12_sum, y3_s, v3);
        DRUM_GATE_LONG_W
            * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_l, sr), None)
            + DRUM_GATE_SHORT_W
                * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
    };

    let group_results: Vec<(f32, SidGenome, f32, FilterSpec, u8)> = if use_par {
        g3_pool
            .par_iter()
            .map(|&(ref g3, det3, ref flist)| {
                let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g3, eff_pitch, gate_long, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
                );
                let (dry_s, nf_s, t0_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g3, eff_pitch, gate_short, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
                );
                let mut best_l = f32::INFINITY;
                let mut best_f = FilterSpec::default();
                let mut best_v = 8u8;
                for &fspec in flist {
                    let mut y3_l = renderer.apply_filter_to_dry_ex(&dry_l, nf_l, t0_l, active_filter_opt(&fspec), g3.role_ch, true, aa_decim);
                    if y3_l.len() > n_target { y3_l.truncate(n_target); } else if y3_l.len() < n_target { y3_l.resize(n_target, 0.0); }
                    let mut y3_s = renderer.apply_filter_to_dry_ex(&dry_s, nf_s, t0_s, active_filter_opt(&fspec), g3.role_ch, true, aa_decim);
                    if y3_s.len() > n_target { y3_s.truncate(n_target); } else if y3_s.len() < n_target { y3_s.resize(n_target, 0.0); }
                    for &v3 in &[4u8, 8, 12, 15] {
                        let lv = eval_3v_mix(&y3_l, &y3_s, v3);
                        if lv < best_l {
                            best_l = lv;
                            best_f = fspec;
                            best_v = v3;
                        }
                    }
                }
                (best_l, *g3, det3, best_f, best_v)
            })
            .collect()
    } else {
        g3_pool
            .iter()
            .map(|&(ref g3, det3, ref flist)| {
                let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g3, eff_pitch, gate_long, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
                );
                let (dry_s, nf_s, t0_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g3, eff_pitch, gate_short, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
                );
                let mut best_l = f32::INFINITY;
                let mut best_f = FilterSpec::default();
                let mut best_v = 8u8;
                for &fspec in flist {
                    let mut y3_l = renderer.apply_filter_to_dry_ex(&dry_l, nf_l, t0_l, active_filter_opt(&fspec), g3.role_ch, true, aa_decim);
                    if y3_l.len() > n_target { y3_l.truncate(n_target); } else if y3_l.len() < n_target { y3_l.resize(n_target, 0.0); }
                    let mut y3_s = renderer.apply_filter_to_dry_ex(&dry_s, nf_s, t0_s, active_filter_opt(&fspec), g3.role_ch, true, aa_decim);
                    if y3_s.len() > n_target { y3_s.truncate(n_target); } else if y3_s.len() < n_target { y3_s.resize(n_target, 0.0); }
                    for &v3 in &[4u8, 8, 12, 15] {
                        let lv = eval_3v_mix(&y3_l, &y3_s, v3);
                        if lv < best_l {
                            best_l = lv;
                            best_f = fspec;
                            best_v = v3;
                        }
                    }
                }
                (best_l, *g3, det3, best_f, best_v)
            })
            .collect()
    };

    let mut ranked = group_results;
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
    if let Some(&(mut best_l, mut bg3, mut bdet3, mut bf3, mut bv3)) = ranked.first() {
        let eval_g3_pair = |g3: &SidGenome, det3: f32, f3: &FilterSpec, v3: u8| -> f32 {
            let y3_l = render_drum_wav_for_gate_detuned(g3, active_filter_opt(f3), eff_pitch, gate_long, det3, n_target, &renderer);
            let y3_s = render_drum_wav_for_gate_detuned(g3, active_filter_opt(f3), eff_pitch, gate_short, det3, n_target, &renderer);
            eval_3v_mix(&y3_l, &y3_s, v3)
        };
        // Polish vol3 (1..=15) without re-rendering g3 (A2: 15x faster!)
        {
            let y3_l_v = render_drum_wav_for_gate_detuned(&bg3, active_filter_opt(&bf3), eff_pitch, gate_long, bdet3, n_target, &renderer);
            let y3_s_v = render_drum_wav_for_gate_detuned(&bg3, active_filter_opt(&bf3), eff_pitch, gate_short, bdet3, n_target, &renderer);
            for v in 1u8..=15u8 {
                let lv = eval_3v_mix(&y3_l_v, &y3_s_v, v);
                if lv < best_l { best_l = lv; bv3 = v; }
            }
        }
        for df in 1u8..=3u8 {
            let mut tg = crate::sid_model::with_silent_delay(&bg3, df);
            sanitize_drum_genome(&mut tg, eff_pitch, ms);
            let lv = eval_g3_pair(&tg, bdet3, &bf3, bv3);
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let d_now = bg3.ad & 0x0F;
        for a in 0..=8u8 {
            let mut tg = bg3;
            tg.ad = (a << 4) | d_now;
            let lv = eval_g3_pair(&tg, bdet3, &bf3, bv3);
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let a_now = bg3.ad & 0xF0;
        for d in 0..=15u8 {
            let mut tg = bg3;
            tg.ad = a_now | d;
            let lv = eval_g3_pair(&tg, bdet3, &bf3, bv3);
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let r_now = bg3.sr & 0x0F;
        for s in [0u8, 4, 8, 12, 15] {
            let mut tg = bg3;
            tg.sr = (s << 4) | r_now;
            let lv = eval_g3_pair(&tg, bdet3, &bf3, bv3);
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let s_now = (bg3.sr >> 4) & 0x0F;
        for r in 0..=15u8 {
            let mut tg = bg3;
            tg.sr = (s_now << 4) | r;
            let lv = eval_g3_pair(&tg, bdet3, &bf3, bv3);
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        if (0x10..0xF0).contains(&bg3.wt_wave[0]) && (bg3.wt_wave[0] & 0xF0) != 0x80 {
            for dd in [-25.0f32, -10.0, -3.0, 3.0, 10.0, 25.0] {
                let d = (bdet3 + dd).clamp(-50.0, 50.0);
                let lv = eval_g3_pair(&bg3, d, &bf3, bv3);
                if lv < best_l { best_l = lv; bdet3 = d; }
            }
        }
        if bf3.filt_enabled != 0 {
            // Dry-buffer caching (A3): synthesize pre-filter dry L3 once for all mode/cutoff/res sweeps
            let (d3_l, nf3_l, t0_3_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &bg3, eff_pitch, gate_long, 1.0, 1, true, bdet3, aa_decim, Some(target_sec + 0.025),
            );
            let (d3_s, nf3_s, t0_3_s, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &bg3, eff_pitch, gate_short, 1.0, 1, true, bdet3, aa_decim, Some(target_sec + 0.025),
            );
            let eval_f3_cached = |tf: &FilterSpec| -> f32 {
                let f_opt = active_filter_opt(tf);
                let mut y3_l = renderer.apply_filter_to_dry_ex(&d3_l, nf3_l, t0_3_l, f_opt, bg3.role_ch, true, aa_decim);
                if y3_l.len() > n_target { y3_l.truncate(n_target); } else if y3_l.len() < n_target { y3_l.resize(n_target, 0.0); }
                let mut y3_s = renderer.apply_filter_to_dry_ex(&d3_s, nf3_s, t0_3_s, f_opt, bg3.role_ch, true, aa_decim);
                if y3_s.len() > n_target { y3_s.truncate(n_target); } else if y3_s.len() < n_target { y3_s.resize(n_target, 0.0); }
                eval_3v_mix(&y3_l, &y3_s, bv3)
            };
            for &m in &[0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0] {
                let mut tf = bf3;
                tf.filt_mode = m;
                sanitize_drum_filter(&mut tf);
                let lv = eval_f3_cached(&tf);
                if lv < best_l { best_l = lv; bf3 = tf; }
            }
            for step in [16i32, 8, 4] {
                for &k in &[-1i32, 1] {
                    let mut tf = bf3;
                    tf.filt_cutoff = ((tf.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                    sanitize_drum_filter(&mut tf);
                    let lv = eval_f3_cached(&tf);
                    if lv < best_l { best_l = lv; bf3 = tf; }
                }
            }
            for r in [0u8, 3, 6, 10, 14] {
                let mut tf = bf3;
                tf.filt_res = r;
                sanitize_drum_filter(&mut tf);
                let lv = eval_f3_cached(&tf);
                if lv < best_l { best_l = lv; bf3 = tf; }
            }
        }
        // Helper: 140-step Joint-SA across all 3 layers (L1, L2, L3) with per-layer WAV caching (A1),
        // L1 ±50c microtuning (Lever 3), and filt_env / filt_stage2 transitions (Lever 5)
        let run_3v_joint_sa = |init_state: (SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8),
                               init_loss: f32,
                               n_steps: usize,
                               seed: u64|
         -> (f32, (SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8)) {
            let mut rng_3 = SmallRng::seed_from_u64(seed);
            let mut cur_3_l = init_loss;
            let mut best_3_l = init_loss;
            let mut cur_3 = init_state;
            let mut best_3 = init_state;
            let mut c3_l1_l = render_drum_wav_for_gate_detuned(&cur_3.0, active_filter_opt(&cur_3.1), eff_pitch, gate_long, cur_3.2, n_target, &renderer);
            let mut c3_l1_s = render_drum_wav_for_gate_detuned(&cur_3.0, active_filter_opt(&cur_3.1), eff_pitch, gate_short, cur_3.2, n_target, &renderer);
            let mut c3_l2_l = render_drum_wav_for_gate_detuned(&cur_3.4, active_filter_opt(&cur_3.5), eff_pitch, gate_long, cur_3.6, n_target, &renderer);
            let mut c3_l2_s = render_drum_wav_for_gate_detuned(&cur_3.4, active_filter_opt(&cur_3.5), eff_pitch, gate_short, cur_3.6, n_target, &renderer);
            let mut c3_l3_l = render_drum_wav_for_gate_detuned(&cur_3.8, active_filter_opt(&cur_3.9), eff_pitch, gate_long, cur_3.10, n_target, &renderer);
            let mut c3_l3_s = render_drum_wav_for_gate_detuned(&cur_3.8, active_filter_opt(&cur_3.9), eff_pitch, gate_short, cur_3.10, n_target, &renderer);
            let j3_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];

            for s_idx in 0..n_steps {
                let mut nxt = cur_3;
                let pick = rng_3.random_range(0..3);
                let (g_mut, f_mut, d_mut, v_mut) = match pick {
                    0 => (&mut nxt.0, &mut nxt.1, &mut nxt.2, &mut nxt.3),
                    1 => (&mut nxt.4, &mut nxt.5, &mut nxt.6, &mut nxt.7),
                    _ => (&mut nxt.8, &mut nxt.9, &mut nxt.10, &mut nxt.11),
                };
                match rng_3.random_range(0..8) {
                    0 => {
                        let a = ((g_mut.ad >> 4) as i32 + rng_3.random_range(-2..=2)).clamp(0, 8) as u8;
                        let d = ((g_mut.ad & 0x0F) as i32 + rng_3.random_range(-2..=2)).clamp(0, 15) as u8;
                        let s = (((g_mut.sr >> 4) & 0x0F) as i32 + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((g_mut.sr & 0x0F) as i32 + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        g_mut.ad = (a << 4) | d;
                        g_mut.sr = (s << 4) | r;
                    }
                    1 => mutate_drum_wt_structural(g_mut, &mut rng_3, eff_pitch, ms),
                    2 => {
                        if f_mut.filt_enabled == 0 {
                            *f_mut = FilterSpec {
                                filt_enabled: 1,
                                filt_mode: j3_modes[rng_3.random_range(0..j3_modes.len())],
                                filt_cutoff: rng_3.random_range(0x20u8..=0xE8u8),
                                filt_res: rng_3.random_range(1u8..=13u8),
                                filt_voice_mask: 0x07,
                                ..FilterSpec::default()
                            };
                        } else {
                            if rng_3.random_range(0..4) == 0 {
                                f_mut.filt_mode = j3_modes[rng_3.random_range(0..j3_modes.len())];
                            }
                            if rng_3.random_range(0..4) == 0 {
                                match rng_3.random_range(0..3) {
                                    0 => {
                                        f_mut.filt_env_ticks = 0;
                                        f_mut.filt_env_step = 0;
                                        f_mut.filt_stage2_delay = 0;
                                    }
                                    1 => {
                                        f_mut.filt_stage2_delay = 0;
                                        f_mut.filt_env_ticks = rng_3.random_range(4..=12);
                                        f_mut.filt_env_start = rng_3.random_range(0x20u8..=0xE8u8);
                                        let st = rng_3.random_range(-16i8..=16i8);
                                        f_mut.filt_env_step = if st == 0 { -10 } else { st };
                                    }
                                    _ => {
                                        f_mut.filt_env_ticks = 0;
                                        f_mut.filt_env_step = 0;
                                        f_mut.filt_stage2_delay = rng_3.random_range(1u8..=3u8);
                                        f_mut.filt_stage2_mode = j3_modes[rng_3.random_range(0..j3_modes.len())];
                                        f_mut.filt_stage2_cutoff = rng_3.random_range(0x24u8..=0xE0u8);
                                        f_mut.filt_stage2_res_mask = (rng_3.random_range(1u8..=12u8) << 4) | 0x07;
                                        if rng_3.random_range(0..3) == 0 {
                                            f_mut.filt_mode = 0x00; // DRY attack -> filtered body
                                        }
                                    }
                                }
                            }
                            f_mut.filt_cutoff = ((f_mut.filt_cutoff as i32) + rng_3.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                            f_mut.filt_res = ((f_mut.filt_res as i32) + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        }
                        sanitize_drum_filter(f_mut);
                    }
                    3 => {
                        *v_mut = ((*v_mut as i32) + rng_3.random_range(-3..=3)).clamp(1, 15) as u8;
                    }
                    4 if genome_uses_pulse(g_mut) => {
                        g_mut.pt_init = ((g_mut.pt_init as i32) + rng_3.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                    }
                    5 if genome_uses_mod_flag(g_mut) => {
                        let st = rng_3.random_range(-7i32..=7);
                        g_mut.ring_mod_ratio = (g_mut.ring_mod_ratio * 2.0f32.powf((st as f32) / 60.0)).clamp(0.35, 14.0);
                    }
                    6 => {
                        // ±50c microtuning on ALL 3 layers (including L1!) for sharp modal drums
                        *d_mut = (*d_mut + rng_3.random_range(-14.0f32..=14.0f32)).clamp(-50.0, 50.0);
                    }
                    _ => {
                        let n = (g_mut.wt_len as usize).min(16);
                        if n > 0 && (0x10..0xF0).contains(&g_mut.wt_wave[0]) && g_mut.wt_note[0] > 0x80 {
                            g_mut.wt_note[0] = 0x80 | (((g_mut.wt_note[0] & 0x7F) as i32 + rng_3.random_range(-4..=4)).clamp(6, 95) as u8);
                        }
                    }
                }
                sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
                sanitize_drum_genome(&mut nxt.4, eff_pitch, ms);
                sanitize_drum_genome(&mut nxt.8, eff_pitch, ms);
                let ch1 = nxt.0 != cur_3.0 || nxt.1 != cur_3.1 || (nxt.2 - cur_3.2).abs() > 1e-4;
                let ch2 = nxt.4 != cur_3.4 || nxt.5 != cur_3.5 || (nxt.6 - cur_3.6).abs() > 1e-4;
                let ch3 = nxt.8 != cur_3.8 || nxt.9 != cur_3.9 || (nxt.10 - cur_3.10).abs() > 1e-4;
                if !ch1 && !ch2 && !ch3 && nxt.3 == cur_3.3 && nxt.7 == cur_3.7 && nxt.11 == cur_3.11 {
                    continue;
                }
                let new_l1 = if ch1 {
                    Some((
                        render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_long, nxt.2, n_target, &renderer),
                        render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_short, nxt.2, n_target, &renderer),
                    ))
                } else {
                    None
                };
                let new_l2 = if ch2 {
                    Some((
                        render_drum_wav_for_gate_detuned(&nxt.4, active_filter_opt(&nxt.5), eff_pitch, gate_long, nxt.6, n_target, &renderer),
                        render_drum_wav_for_gate_detuned(&nxt.4, active_filter_opt(&nxt.5), eff_pitch, gate_short, nxt.6, n_target, &renderer),
                    ))
                } else {
                    None
                };
                let new_l3 = if ch3 {
                    Some((
                        render_drum_wav_for_gate_detuned(&nxt.8, active_filter_opt(&nxt.9), eff_pitch, gate_long, nxt.10, n_target, &renderer),
                        render_drum_wav_for_gate_detuned(&nxt.8, active_filter_opt(&nxt.9), eff_pitch, gate_short, nxt.10, n_target, &renderer),
                    ))
                } else {
                    None
                };
                let (l1_l, l1_s) = match &new_l1 { Some((l, s)) => (l.as_slice(), s.as_slice()), None => (c3_l1_l.as_slice(), c3_l1_s.as_slice()) };
                let (l2_l, l2_s) = match &new_l2 { Some((l, s)) => (l.as_slice(), s.as_slice()), None => (c3_l2_l.as_slice(), c3_l2_s.as_slice()) };
                let (l3_l, l3_s) = match &new_l3 { Some((l, s)) => (l.as_slice(), s.as_slice()), None => (c3_l3_l.as_slice(), c3_l3_s.as_slice()) };
                let mix12_l = mix_fixed_and_layer_vol(l1_l, layer_vol_to_gain(nxt.3), l2_l, nxt.7);
                let mix12_s = mix_fixed_and_layer_vol(l1_s, layer_vol_to_gain(nxt.3), l2_s, nxt.7);
                let v12 = layer_vol_to_gain(nxt.3) + layer_vol_to_gain(nxt.7);
                let mix_l = mix_fixed_and_layer_vol(&mix12_l, v12, l3_l, nxt.11);
                let mix_s = mix_fixed_and_layer_vol(&mix12_s, v12, l3_s, nxt.11);
                let lv = DRUM_GATE_LONG_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_l, sr), None)
                    + DRUM_GATE_SHORT_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_s, sr), None);
                let temp = (0.14 * (1.0 - (s_idx as f32) / (n_steps.max(1) as f32))).max(0.01);
                let delta = lv - cur_3_l;
                if delta < -1e-4 || (delta > 0.0 && rng_3.random::<f32>() < (-delta / temp).exp()) {
                    cur_3_l = lv;
                    cur_3 = nxt;
                    if let Some((l, s)) = new_l1 { c3_l1_l = l; c3_l1_s = s; }
                    if let Some((l, s)) = new_l2 { c3_l2_l = l; c3_l2_s = s; }
                    if let Some((l, s)) = new_l3 { c3_l3_l = l; c3_l3_s = s; }
                    if lv < best_3_l {
                        best_3_l = lv;
                        best_3 = nxt;
                    }
                }
            }
            (best_3_l, best_3)
        };

        // Path A: 140-step Joint-SA starting from (res2 + best L3)
        let init_a = (out.g1, out.f1, out.detune1_cents, out.vol1, out.g2, out.f2, out.detune2_cents, out.vol2, bg3, bf3, bdet3, bv3);
        let (mut fin_l, mut fin_s) = run_3v_joint_sa(init_a, best_l, 140, 0x3D3D_3D3D ^ (bg3.ad as u64));

        // Path B (Lever 2): True 3-Mode Spectral Start Triple from top-3 log48 spectral peaks (Agogo, Triangle, Ride, Snare, Timbale, Woodblock)
        let mut peaks48: Vec<(f32, f64)> = Vec::new();
        for bi in 1..(FINE_SPEC_BINS - 1) {
            let v = ref_feat.fine_spec_db[bi];
            if v >= ref_feat.fine_spec_db[bi - 1] && v >= ref_feat.fine_spec_db[bi + 1] && v > -36.0 {
                peaks48.push((v, log48_bin_bounds(bi).1));
            }
        }
        peaks48.sort_by(|a, b| b.0.total_cmp(&a.0));
        let mut sel_hz: Vec<f64> = Vec::with_capacity(3);
        for &(_, hz) in &peaks48 {
            if sel_hz.iter().all(|&p| (hz / p).max(p / hz) > 1.18) {
                sel_hz.push(hz);
                if sel_hz.len() == 3 {
                    break;
                }
            }
        }
        if sel_hz.len() >= 2 {
            let f1_hz = sel_hz[0];
            let f2_hz = sel_hz[1];
            let f3_hz = if sel_hz.len() >= 3 { sel_hz[2] } else { (f2_hz * 1.618).min(3800.0) };
            let (n1, c1) = hz_to_gt2_note_and_cents(f1_hz as f32);
            let (n2, c2) = hz_to_gt2_note_and_cents(f2_hz as f32);
            let (n3, c3) = hz_to_gt2_note_and_cents(f3_hz as f32);
            let m_g1 = make_drum_genome(&[(0x11, 0x80 | (n1 & 0x7F).clamp(6, 95))], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms);
            let m_f1 = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(f1_hz as f32, is_6581), filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };
            let m_g2 = make_drum_genome(&[(0x57, 0x80 | (n2 & 0x7F).clamp(6, 95))], 0x0048, -1, 0x07, 0x07, gt_hr, 2.71, eff_pitch, ms);
            let m_f2 = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(f2_hz as f32, is_6581), filt_res: 7, filt_voice_mask: 0x07, ..Default::default() };
            let m_g3_tonal = make_drum_genome(&[(0x41, 0x80 | (n3 & 0x7F).clamp(6, 95))], 0x0024, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let m_f3_tonal = FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: hz_to_gt2_cutoff_byte(f3_hz as f32, is_6581), filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };
            let m_g3_noise = make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let m_f3_noise = FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x88, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };

            let triple_cands = [
                (m_g1, m_f1, c1, 15u8, m_g2, m_f2, c2, 11u8, m_g3_tonal, m_f3_tonal, c3, 9u8),
                (m_g1, m_f1, c1, 15u8, m_g2, m_f2, c2, 10u8, m_g3_noise, m_f3_noise, 0.0f32, 11u8),
            ];
            let mut best_modal_init: Option<(f32, (SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8, SidGenome, FilterSpec, f32, u8))> = None;
            for tc in triple_cands {
                let l1_l = render_drum_wav_for_gate_detuned(&tc.0, active_filter_opt(&tc.1), eff_pitch, gate_long, tc.2, n_target, &renderer);
                let l1_s = render_drum_wav_for_gate_detuned(&tc.0, active_filter_opt(&tc.1), eff_pitch, gate_short, tc.2, n_target, &renderer);
                let l2_l = render_drum_wav_for_gate_detuned(&tc.4, active_filter_opt(&tc.5), eff_pitch, gate_long, tc.6, n_target, &renderer);
                let l2_s = render_drum_wav_for_gate_detuned(&tc.4, active_filter_opt(&tc.5), eff_pitch, gate_short, tc.6, n_target, &renderer);
                let l3_l = render_drum_wav_for_gate_detuned(&tc.8, active_filter_opt(&tc.9), eff_pitch, gate_long, tc.10, n_target, &renderer);
                let l3_s = render_drum_wav_for_gate_detuned(&tc.8, active_filter_opt(&tc.9), eff_pitch, gate_short, tc.10, n_target, &renderer);
                let m12_l = mix_fixed_and_layer_vol(&l1_l, layer_vol_to_gain(tc.3), &l2_l, tc.7);
                let m12_s = mix_fixed_and_layer_vol(&l1_s, layer_vol_to_gain(tc.3), &l2_s, tc.7);
                let v12 = layer_vol_to_gain(tc.3) + layer_vol_to_gain(tc.7);
                let ml = mix_fixed_and_layer_vol(&m12_l, v12, &l3_l, tc.11);
                let ms_w = mix_fixed_and_layer_vol(&m12_s, v12, &l3_s, tc.11);
                let lv = DRUM_GATE_LONG_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&ml, sr), None)
                    + DRUM_GATE_SHORT_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&ms_w, sr), None);
                if best_modal_init.as_ref().map_or(true, |b| lv < b.0) {
                    best_modal_init = Some((lv, tc));
                }
            }
            if let Some((ml_init, ms_init)) = best_modal_init {
                let (ml_fin, ms_fin) = run_3v_joint_sa(ms_init, ml_init, 100, 0x7A7A_3333 ^ (eff_pitch as u64));
                if ml_fin < fin_l {
                    fin_l = ml_fin;
                    fin_s = ms_fin;
                }
            }
        }

        best_l = fin_l;
        out.g1 = fin_s.0; out.f1 = fin_s.1; out.detune1_cents = fin_s.2; out.vol1 = fin_s.3;
        out.g2 = fin_s.4; out.f2 = fin_s.5; out.detune2_cents = fin_s.6; out.vol2 = fin_s.7;
        bg3 = fin_s.8; bf3 = fin_s.9; bdet3 = fin_s.10; bv3 = fin_s.11;
        if best_l <= out.loss_2sid - 0.010 {
            out.g3 = bg3;
            out.f3 = bf3;
            out.detune3_cents = bdet3;
            out.vol3 = bv3;
            out.loss_3sid = best_l;
            out.has_3sid = 1;
        }
    }

    out
}

/// Optimizes a real Single-SID `SameChip2v` drum with per-Voice `$D417` filter routing:
/// tests both `(L1=F1 + L2=DRY)` and `(L1=F2 + L2=DRY)` (swapped), polishes the DRY layer's
/// ADSR, waveform, pulse width, ring-mod ratio, delay, and volume for unfiltered operation,
/// and finishes with a short Joint-SA keeping the shared `$D417` constraint intact.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_same_chip_2v(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum2SidResult {
    let mut out = Drum2SidResult {
        g1: res2.g1,
        f1: res2.f1,
        loss_1v: res2.loss_1v,
        has_2sid: 0,
        vol2: 0,
        _pad0: 0,
        g2: SidGenome::default(),
        f2: FilterSpec::default(),
        loss_2sid: res2.loss_1v,
        detune2_cents: 0.0,
    };
    if res2.has_2sid == 0 || ref_wav.is_empty() {
        return out;
    }

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);

    // Direct case: already valid on 1 SID chip (same $D418 volume AND L2 is DRY or shares identical filter)
    let already_same_chip = res2.vol2 == 15
        && (res2.f2.filt_enabled == 0
            || (res2.f1.filt_enabled != 0
                && res2.f1.filt_mode == res2.f2.filt_mode
                && res2.f1.filt_cutoff == res2.f2.filt_cutoff
                && res2.f1.filt_res == res2.f2.filt_res
                && res2.f1.filt_env_ticks == res2.f2.filt_env_ticks
                && res2.f1.filt_stage2_delay == res2.f2.filt_stage2_delay));
    if already_same_chip {
        return *res2;
    }

    let dry_f = FilterSpec::default();
    let routings: [(SidGenome, FilterSpec, SidGenome, f32, u8, u64); 2] = [
        (res2.g1, res2.f1, res2.g2, res2.detune2_cents, 15, 0x5C01_A001),
        (res2.g2, res2.f2, res2.g1, -res2.detune2_cents, 15, 0x5C02_B002),
    ];

    let mut best_sc_loss = f32::INFINITY;
    let mut best_sc: Option<(SidGenome, FilterSpec, SidGenome, f32, u8)> = None;

    for (init_gf, init_ff, init_gd, init_det, init_vol, salt) in routings {
        let mut gf = init_gf;
        let mut ff = init_ff;
        let mut gd = init_gd;
        let mut det = init_det.clamp(-50.0, 50.0);
        let mut vol = init_vol.clamp(1, 15);
        let aa_sc = renderer.sr >= 44100;
        let target_sec_sc = n_target as f64 / (renderer.sr as f64);

        let synth_dry_pair = |g: &SidGenome, d_cents: f32| -> (Vec<f32>, usize, Vec<f32>, usize) {
            let (dl, nfl, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g, eff_pitch, gate_long, 1.0, 1, true, d_cents, aa_sc, Some(target_sec_sc + 0.025),
            );
            let (ds, nfs, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g, eff_pitch, gate_short, 1.0, 1, true, d_cents, aa_sc, Some(target_sec_sc + 0.025),
            );
            (dl, nfl, ds, nfs)
        };

        // True MOS 8580 / 6581 single-SID shared-filter & shared-$D418 evaluation (both voices at 1.0)
        let eval_shared_dry = |d1: &(Vec<f32>, usize, Vec<f32>, usize), d2: &(Vec<f32>, usize, Vec<f32>, usize), cf: &FilterSpec, _cv: u8| -> f32 {
            let f_opt = active_filter_opt(cf);
            let vmask = if f_opt.is_some() { 0x01u8 } else { 0x00u8 };
            let mut mix_l = renderer.apply_shared_single_sid_filter_ex(&[(&d1.0, 1.0f32), (&d2.0, 1.0f32)], d1.1.max(d2.1), f_opt, vmask, aa_sc);
            if mix_l.len() > n_target { mix_l.truncate(n_target); } else if mix_l.len() < n_target { mix_l.resize(n_target, 0.0); }
            let mut mix_s = renderer.apply_shared_single_sid_filter_ex(&[(&d1.2, 1.0f32), (&d2.2, 1.0f32)], d1.3.max(d2.3), f_opt, vmask, aa_sc);
            if mix_s.len() > n_target { mix_s.truncate(n_target); } else if mix_s.len() < n_target { mix_s.resize(n_target, 0.0); }
            DRUM_GATE_LONG_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_l, sr), None)
                + DRUM_GATE_SHORT_W * compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
        };

        let mut d1_cur = synth_dry_pair(&gf, 0.0);
        let mut d2_cur = synth_dry_pair(&gd, det);

        let eval_dry = |cg: &SidGenome, cd: f32, cv: u8| -> f32 {
            let d2 = synth_dry_pair(cg, cd);
            eval_shared_dry(&d1_cur, &d2, &ff, cv)
        };
        let eval_dry_cands = |cands: &[SidGenome], cd: f32, cv: u8| -> Vec<f32> {
            if use_par {
                cands.par_iter().map(|t| eval_dry(t, cd, cv)).collect()
            } else {
                cands.iter().map(|t| eval_dry(t, cd, cv)).collect()
            }
        };

        let mut cur_l = eval_shared_dry(&d1_cur, &d2_cur, &ff, vol);
        // 1. ADSR polish for DRY layer (shared $D418 volume stays 15)
        let d_now = gd.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8).map(|a| { let mut t = gd; t.ad = (a << 4) | d_now; t }).collect();
        for (lv, tg) in eval_dry_cands(&a_cands, det, vol).into_iter().zip(a_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let a_now = gd.ad & 0xF0;
        let d_cands: Vec<SidGenome> = (0..=15u8).map(|d| { let mut t = gd; t.ad = a_now | d; t }).collect();
        for (lv, tg) in eval_dry_cands(&d_cands, det, vol).into_iter().zip(d_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let r_now = gd.sr & 0x0F;
        let s_cands: Vec<SidGenome> = [0u8, 3, 6, 9, 12, 15].iter().map(|&s| { let mut t = gd; t.sr = (s << 4) | r_now; t }).collect();
        for (lv, tg) in eval_dry_cands(&s_cands, det, vol).into_iter().zip(s_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let s_now = (gd.sr >> 4) & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8).map(|r| { let mut t = gd; t.sr = (s_now << 4) | r; t }).collect();
        for (lv, tg) in eval_dry_cands(&r_cands, det, vol).into_iter().zip(r_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        // 3. Waveform & PW polish for DRY layer
        let wn = (gd.wt_len as usize).min(16);
        if wn > 0 && (0x10..0xF0).contains(&gd.wt_wave[0]) {
            let w_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81, 0x15, 0x55, 0x17]
                .iter()
                .filter(|&&w| w != gd.wt_wave[0])
                .map(|&w| { let mut t = gd; t.wt_wave[0] = w; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                .collect();
            for (lv, tg) in eval_dry_cands(&w_cands, det, vol).into_iter().zip(w_cands) {
                if lv < cur_l { cur_l = lv; gd = tg; }
            }
        }
        if genome_uses_pulse(&gd) {
            let pw_cands: Vec<SidGenome> = [0x0024u16, 0x0048, 0x0100, 0x0200, 0x0380, 0x0500, 0x0700]
                .iter()
                .map(|&pw| { let mut t = gd; t.pt_init = pw; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                .collect();
            for (lv, tg) in eval_dry_cands(&pw_cands, det, vol).into_iter().zip(pw_cands) {
                if lv < cur_l { cur_l = lv; gd = tg; }
            }
        }
        d2_cur = synth_dry_pair(&gd, det);
        // 4. Short 32-step Joint-SA with cached pre-filter dry buffers (A1) & true shared filter (B2)
        let mut rng_sc = SmallRng::seed_from_u64(salt ^ (gf.ad as u64) ^ ((gd.ad as u64) << 8));
        let mut cur_s = (gf, ff, gd, det, vol);
        let mut cur_sl = cur_l;
        let sc_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        for s_idx in 0..32usize {
            let mut nxt = cur_s;
            let pick_dry = rng_sc.random_bool(0.65);
            if pick_dry {
                match rng_sc.random_range(0..5) {
                    0 => {
                        let a = ((nxt.2.ad >> 4) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 8) as u8;
                        let d = ((nxt.2.ad & 0x0F) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        let s = (((nxt.2.sr >> 4) & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((nxt.2.sr & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        nxt.2.ad = (a << 4) | d;
                        nxt.2.sr = (s << 4) | r;
                    }
                    1 => mutate_drum_wt_structural(&mut nxt.2, &mut rng_sc, eff_pitch, ms),
                    2 if genome_uses_pulse(&nxt.2) => {
                        nxt.2.pt_init = ((nxt.2.pt_init as i32) + rng_sc.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                    }
                    3 => {
                        let d = ((nxt.2.ad & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        let s = (((nxt.2.sr >> 4) & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        nxt.2.ad = (nxt.2.ad & 0xF0) | d;
                        nxt.2.sr = (s << 4) | (nxt.2.sr & 0x0F);
                    }
                    _ => {
                        nxt.3 = (nxt.3 + rng_sc.random_range(-10.0f32..=10.0f32)).clamp(-50.0, 50.0);
                    }
                }
            } else {
                match rng_sc.random_range(0..3) {
                    0 => {
                        let d = ((nxt.0.ad & 0x0F) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        nxt.0.ad = (nxt.0.ad & 0xF0) | d;
                    }
                    1 if nxt.1.filt_enabled != 0 => {
                        if rng_sc.random_range(0..4) == 0 {
                            nxt.1.filt_mode = sc_modes[rng_sc.random_range(0..sc_modes.len())];
                        }
                        if rng_sc.random_range(0..4) == 0 {
                            match rng_sc.random_range(0..3) {
                                0 => {
                                    nxt.1.filt_env_ticks = 0;
                                    nxt.1.filt_env_step = 0;
                                    nxt.1.filt_stage2_delay = 0;
                                }
                                1 => {
                                    nxt.1.filt_stage2_delay = 0;
                                    nxt.1.filt_env_ticks = rng_sc.random_range(4..=12);
                                    nxt.1.filt_env_start = rng_sc.random_range(0x20u8..=0xE8u8);
                                    let st = rng_sc.random_range(-16i8..=16i8);
                                    nxt.1.filt_env_step = if st == 0 { -10 } else { st };
                                }
                                _ => {
                                    nxt.1.filt_env_ticks = 0;
                                    nxt.1.filt_env_step = 0;
                                    nxt.1.filt_stage2_delay = rng_sc.random_range(1u8..=3u8);
                                    nxt.1.filt_stage2_mode = sc_modes[rng_sc.random_range(0..sc_modes.len())];
                                    nxt.1.filt_stage2_cutoff = rng_sc.random_range(0x24u8..=0xE0u8);
                                    nxt.1.filt_stage2_res_mask = (rng_sc.random_range(1u8..=12u8) << 4) | 0x07;
                                }
                            }
                        }
                        nxt.1.filt_cutoff = ((nxt.1.filt_cutoff as i32) + rng_sc.random_range(-14..=14)).clamp(0x04, 0xFF) as u8;
                        nxt.1.filt_res = ((nxt.1.filt_res as i32) + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        sanitize_drum_filter(&mut nxt.1);
                    }
                    _ => mutate_drum_wt_structural(&mut nxt.0, &mut rng_sc, eff_pitch, ms),
                }
            }
            sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
            sanitize_drum_genome(&mut nxt.2, eff_pitch, ms);
            let ch1 = nxt.0 != cur_s.0;
            let ch2 = nxt.2 != cur_s.2 || (nxt.3 - cur_s.3).abs() > 1e-4;
            if !ch1 && !ch2 && nxt.1 == cur_s.1 && nxt.4 == cur_s.4 {
                continue;
            }
            let new_d1 = if ch1 { Some(synth_dry_pair(&nxt.0, 0.0)) } else { None };
            let new_d2 = if ch2 { Some(synth_dry_pair(&nxt.2, nxt.3)) } else { None };
            let d1_ref = new_d1.as_ref().unwrap_or(&d1_cur);
            let d2_ref = new_d2.as_ref().unwrap_or(&d2_cur);
            let lv = eval_shared_dry(d1_ref, d2_ref, &nxt.1, nxt.4);
            let temp = (0.10 * (1.0 - (s_idx as f32) / 32.0)).max(0.01);
            let delta = lv - cur_sl;
            if delta < -1e-4 || (delta > 0.0 && rng_sc.random::<f32>() < (-delta / temp).exp()) {
                cur_sl = lv;
                cur_s = nxt;
                if let Some(d1) = new_d1 { d1_cur = d1; }
                if let Some(d2) = new_d2 { d2_cur = d2; }
                if lv < cur_l {
                    cur_l = lv;
                    gf = nxt.0;
                    ff = nxt.1;
                    gd = nxt.2;
                    det = nxt.3;
                    vol = nxt.4;
                }
            }
        }

        if cur_l < best_sc_loss {
            best_sc_loss = cur_l;
            best_sc = Some((gf, ff, gd, det, vol));
        }
    }

    if let Some((bg1, bf1, bg2, bdet2, bvol2)) = best_sc {
        if best_sc_loss <= res2.loss_1v - 0.010 {
            out.g1 = bg1;
            out.f1 = bf1;
            out.g2 = bg2;
            out.f2 = dry_f;
            out.detune2_cents = bdet2;
            out.vol2 = bvol2;
            out.loss_2sid = best_sc_loss;
            out.has_2sid = 1;
        }
    }
    out
}

/// Evaluates current drum loss (`eval_drum_dual_gate` for 1-layer, `eval_2sid_layer2_loss` for
/// 2/3-layer Cross-SID drums) for an existing drum tier.
#[allow(clippy::too_many_arguments)]
pub fn eval_drum_cross_sid_loss(
    ref_wav: &[f32],
    sample: &NoteSample,
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_aa: bool,
) -> f32 {
    if ref_wav.is_empty() || layers.is_empty() {
        return -1.0;
    }
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let render_layer_gate = |g: &SidGenome, f_opt: Option<&FilterSpec>, det: f32, gs: f64| -> Vec<f32> {
        let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g,
            eff_pitch,
            gs,
            1.0,
            1,
            true,
            det,
            enable_aa,
            Some(target_sec + 0.025),
        );
        let mut wav = renderer.apply_filter_to_dry_ex(
            &dry,
            n_frames,
            has_t0,
            f_opt,
            g.role_ch,
            true,
            enable_aa,
        );
        if wav.len() > n_target {
            wav.truncate(n_target);
        } else if wav.len() < n_target {
            wav.resize(n_target, 0.0);
        }
        wav
    };

    if layers.len() == 1 {
        let (g0, f0, det0, _) = layers[0];
        let y_l = render_layer_gate(g0, f0, det0, gate_long);
        let y_s = render_layer_gate(g0, f0, det0, gate_short);
        let l_long = compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y_l, sr), Some(g0));
        let l_short = compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y_s, sr), Some(g0));
        return DRUM_GATE_LONG_W * l_long + DRUM_GATE_SHORT_W * l_short;
    }

    let mix_layers_gate = |gs: f64| -> Vec<f32> {
        let rendered: Vec<(Vec<f32>, u8)> = layers
            .iter()
            .map(|&(g, f_opt, det, vol)| (render_layer_gate(g, f_opt, det, gs), vol))
            .collect();
        if rendered.len() == 2 && rendered[0].1.clamp(1, 15) == 15 {
            return mix_fixed_and_layer_vol(&rendered[0].0, 1.0, &rendered[1].0, rendered[1].1);
        }
        let total_gain: f32 = rendered
            .iter()
            .map(|(_, v)| layer_vol_to_gain(*v))
            .sum::<f32>()
            .max(1e-6);
        let inv_gain = 1.0f32 / total_gain;
        let mut mix = vec![0.0f32; n_target];
        for (wav, vol) in &rendered {
            let g_k = layer_vol_to_gain(*vol) * inv_gain;
            for i in 0..n_target.min(wav.len()) {
                mix[i] += wav[i] * g_k;
            }
        }
        let peak = mix.iter().fold(0.0f32, |acc, &v| acc.max(v.abs()));
        if peak > 1.0 {
            let inv_p = 1.0 / peak;
            for v in &mut mix {
                *v *= inv_p;
            }
        }
        mix
    };

    let m_long = mix_layers_gate(gate_long);
    let m_short = mix_layers_gate(gate_short);
    let f_long = compute_drum_audio_features(&m_long, sr);
    let f_short = compute_drum_audio_features(&m_short, sr);
    DRUM_GATE_LONG_W * compute_drum_patch_loss(&ref_feat, &f_long, None)
        + DRUM_GATE_SHORT_W * compute_drum_patch_loss(&ref_feat, &f_short, None)
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_patch_ex(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_filter: bool,
) -> (SidGenome, FilterSpec, f32, f32) {
    optimize_drum_patch_internal(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
        enable_filter,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_v22_trajectory_and_slope_matching() {
        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Bidirectional arc: 0xF1 up -> delay -> 0xF2 down
        let mut g_arc = SidGenome::default();
        g_arc.role_ch = 2;
        g_arc.ad = 0x2A;
        g_arc.sr = 0x0A;
        g_arc.firstwave = 0x09;
        g_arc.wt_len = 4;
        g_arc.wt_wave[0] = 0x11;
        g_arc.wt_note[0] = 0xA8;
        g_arc.wt_wave[1] = 0xF1;
        g_arc.wt_note[1] = 0x90;
        g_arc.wt_wave[2] = 0x0A;
        g_arc.wt_note[2] = 0x80;
        g_arc.wt_wave[3] = 0xF2;
        g_arc.wt_note[3] = 0x78;

        // Opposite monotonic down slide
        let mut g_down = g_arc;
        g_down.wt_len = 2;
        g_down.wt_wave[1] = 0xF2;
        g_down.wt_note[1] = 0x50;

        let (w_arc, _) = renderer.synthesize_genome_with_len_ex(
            &g_arc, 79, 0.50, 1.0, 1, None, true, true, Some(0.75),
        );
        let (w_down, _) = renderer.synthesize_genome_with_len_ex(
            &g_down, 79, 0.50, 1.0, 1, None, true, true, Some(0.75),
        );
        let f_arc = compute_drum_audio_features(&w_arc, sr);
        let f_down = compute_drum_audio_features(&w_down, sr);

        assert!(f_arc.centroid_curve[0] > 0.0 && f_arc.centroid_curve[2] > 0.0);
        assert!(
            f_arc.f0_curve[2] > f_arc.f0_curve[0] + 0.20,
            "0xF1 arc must show rising f0_curve ({} -> {})",
            f_arc.f0_curve[0],
            f_arc.f0_curve[2]
        );
        assert!(
            f_arc.f0_curve[2] > f_arc.f0_curve[5] + 0.15,
            "0xF1->0xF2 arc must show falling tail ({} -> {})",
            f_arc.f0_curve[2],
            f_arc.f0_curve[5]
        );
        assert!(
            f_down.f0_curve[2] < f_down.f0_curve[0],
            "0xF2 down slide must show falling f0_curve"
        );
        let self_loss = compute_drum_patch_loss(&f_arc, &f_arc, Some(&g_arc));
        let cross_loss = compute_drum_patch_loss(&f_arc, &f_down, Some(&g_down));
        assert!(self_loss < 1e-5);
        assert!(cross_loss > 0.8, "trajectory slope mismatch should strongly separate arc vs down ({cross_loss})");

        // Broadband noise should leave f0_curve at 0.0
        let mut g_noise = SidGenome::default();
        g_noise.ad = 0x08;
        g_noise.sr = 0x08;
        g_noise.firstwave = 0x09;
        g_noise.wt_len = 1;
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xDF;
        let (w_noise, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 46, 0.30, 1.0, 1, None, true, true, Some(0.50),
        );
        let f_noise = compute_drum_audio_features(&w_noise, sr);
        assert!(
            f_noise.f0_curve.iter().all(|&v| v == 0.0),
            "broadband noise should not populate tonal f0_curve"
        );
    }

    #[test]
    fn test_v22_dynamic_filter_env_and_bidirectional_arc() {
        let grid = build_drum_filter_grid();
        assert!(grid.iter().any(|f| f.filt_env_ticks > 0 && f.filt_env_step < 0));
        assert!(grid.iter().any(|f| f.filt_env_ticks > 0 && f.filt_env_step > 0));

        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome::default();
        target_g.role_ch = 2;
        target_g.ad = 0x8A;
        target_g.sr = 0x0A;
        target_g.firstwave = 0x09;
        target_g.wt_len = 4;
        target_g.wt_wave[0] = 0x21;
        target_g.wt_note[0] = 0xAE;
        target_g.wt_wave[1] = 0xF1;
        target_g.wt_note[1] = 0x70;
        target_g.wt_wave[2] = 0x06;
        target_g.wt_note[2] = 0x80;
        target_g.wt_wave[3] = 0xF2;
        target_g.wt_note[3] = 0x60;
        let target_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x70,
            filt_res: 6,
            filt_voice_mask: 0x07,
            filt_env_start: 0x1A,
            filt_env_ticks: 8,
            filt_env_step: 8,
            ..Default::default()
        };
        let (ref_wav, _) = renderer.synthesize_genome_with_len_ex(
            &target_g, 79, 0.45, 1.0, 1, Some(&target_f), true, true, Some(0.80),
        );
        let sample = NoteSample {
            midi_pitch: 79,
            gate_sec: 0.45,
            velocity_dyn: 1.0,
        };
        let bad_seed = SidGenome::default();
        let (best_g, best_f, init_l, best_l) =
            optimize_drum_patch_ex(&ref_wav, &sample, &bad_seed, 60, 777, sr, false, 1, true);
        assert!(
            best_l < init_l * 0.4,
            "v2.2 should strongly optimize bidirectional arc + env target (init={init_l}, best={best_l})"
        );
        assert!(
            (best_g.ad >> 4) >= 1 || best_f.filt_env_step > 0,
            "should discover soft attack or opening filter envelope for swelling arc (ad=0x{:02X}, step={})",
            best_g.ad,
            best_f.filt_env_step
        );
    }

    #[test]
    fn test_v23_diff_spec_compass_steering_and_blue_island() {
        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 1. 2-semitone dipole detection: ref at 0xBC vs cand at 0xBA
        let mut g_ref = SidGenome::default();
        g_ref.role_ch = 2;
        g_ref.ad = 0x0A;
        g_ref.sr = 0x08;
        g_ref.firstwave = 0x09;
        g_ref.wt_len = 1;
        g_ref.wt_wave[0] = 0x11;
        g_ref.wt_note[0] = 0xBC;

        let mut g_lo = g_ref;
        g_lo.wt_note[0] = 0xBA;

        let (w_ref, _) = renderer.synthesize_genome_with_len_ex(
            &g_ref, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
        );
        let (w_lo, _) = renderer.synthesize_genome_with_len_ex(
            &g_lo, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
        );
        let f_ref = compute_drum_audio_features(&w_ref, sr);
        let f_lo = compute_drum_audio_features(&w_lo, sr);
        let loss_dipole = compute_drum_patch_loss(&f_ref, &f_lo, Some(&g_lo));
        assert!(loss_dipole > 0.2, "48-bin fine spec must expose 2-semitone dipole ({loss_dipole})");

        let comp_dip = compute_drum_diff_compass(&w_ref, &w_lo, sr);
        assert!(
            (comp_dip.pitch_shift_st - 2.0).abs() < 0.7,
            "compass must detect +2 st shift, got {}",
            comp_dip.pitch_shift_st
        );

        // 2. Pitch slope polarity error: ref glides up (0xF1) vs cand glides down (0xF2)
        let mut g_up = g_ref;
        g_up.wt_len = 2;
        g_up.wt_wave[0] = 0x11;
        g_up.wt_note[0] = 0xB2;
        g_up.wt_wave[1] = 0xF1;
        g_up.wt_note[1] = 0x70;
        let mut g_dn = g_up;
        g_dn.wt_wave[1] = 0xF2;
        let (w_up, _) = renderer.synthesize_genome_with_len_ex(
            &g_up, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
        );
        let (w_dn, _) = renderer.synthesize_genome_with_len_ex(
            &g_dn, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
        );
        let comp_slp = compute_drum_diff_compass(&w_up, &w_dn, sr);
        assert!(
            comp_slp.pitch_slope_err_st > 1.5,
            "compass must detect opposing slope polarity ({})",
            comp_slp.pitch_slope_err_st
        );

        // 3. Blue island localization: synthetic ref = 180 Hz + mid/late 2200 Hz partial vs 180 Hz only
        let n = (0.50 * sr as f64) as usize;
        let mut s_ref = vec![0.0f32; n];
        let mut s_cand = vec![0.0f32; n];
        for i in 0..n {
            let t = (i as f32) / (sr as f32);
            let env_lo = (-t * 7.0).exp();
            let lo = (2.0 * PI * 180.0 * t).sin() * env_lo;
            let env_hi = ((t - 0.12).max(0.0) * 18.0).min(1.0) * (-(t - 0.12).max(0.0) * 6.0).exp();
            let hi = 0.65 * (2.0 * PI * 2200.0 * t).sin() * env_hi;
            s_cand[i] = lo;
            s_ref[i] = lo + hi;
        }
        let comp_bi = compute_drum_diff_compass(&s_ref, &s_cand, sr);
        assert!(
            comp_bi.blue_island.deficit_db > 10.0,
            "must detect strong blue island deficit ({})",
            comp_bi.blue_island.deficit_db
        );
        assert!(
            (comp_bi.blue_island.f_hz / 2200.0).log2().abs() < 0.25,
            "blue island freq should localize near 2200 Hz, got {} Hz",
            comp_bi.blue_island.f_hz
        );
        assert!(
            comp_bi.blue_island.t_start_frac >= 0.12,
            "late partial blue island should report t_start_frac >= 0.12, got {}",
            comp_bi.blue_island.t_start_frac
        );

        // 4. Cutoff & GT2 note conversion helpers
        let n_440 = hz_to_gt2_note_and_cents(440.0).0;
        assert_eq!(n_440, 0x80 | 57);
        let (n_bi, c_bi) = hz_to_gt2_note_and_cents(440.0 * 2.0f32.powf(0.35 / 12.0));
        assert_eq!(n_bi, 0x80 | 57);
        assert!((c_bi - 35.0).abs() < 0.25);
        let c_2200 = hz_to_gt2_cutoff_byte(2200.0, false);
        let rt_hz = crate::sid_model::gt2_cutoff_byte_to_hz(c_2200 as f64, false);
        assert!(
            (rt_hz / 2200.0 - 1.0).abs() < 0.08,
            "hz_to_gt2_cutoff_byte roundtrip off: 2200 vs {rt_hz}"
        );

        // 5. Mid/High crest factor distinguishes broadband noise vs discrete RingMod spikes
        let mut g_noise = SidGenome::default();
        g_noise.ad = 0x06;
        g_noise.sr = 0x05;
        g_noise.wt_len = 1;
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xDF;
        let mut g_rm = g_noise;
        g_rm.wt_wave[0] = 0x15;
        g_rm.wt_note[0] = 0xB1;
        g_rm.ring_mod_ratio = 1.498;
        let (w_noise, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
        );
        let (w_rm, _) = renderer.synthesize_genome_with_len_ex(
            &g_rm, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
        );
        let fn_noise = compute_drum_audio_features(&w_noise, sr);
        let fn_rm = compute_drum_audio_features(&w_rm, sr);
        assert!(
            fn_rm.crest_body > fn_noise.crest_body + 0.30,
            "RingMod must show higher mid/high crest factor than broadband noise (rm={} vs noise={})",
            fn_rm.crest_body,
            fn_noise.crest_body
        );
    }
}
