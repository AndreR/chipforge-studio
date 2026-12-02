use crate::autotune::{should_use_rayon, NoteSample};
use crate::sid_model::{
    compute_physical_gatetimers, genome_uses_pulse, sanitize_pulsetable, FastGt2SidRenderer,
    FilterSpec, SidGenome, ERB_BAND_EDGES,
};
use once_cell::sync::Lazy;
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use realfft::{RealFftPlanner, RealToComplex};
use std::collections::{HashMap, HashSet};
use std::f32::consts::PI;
use std::sync::{Arc, Mutex};

static DRUM_FFT_CACHE: Lazy<Mutex<HashMap<usize, Arc<dyn RealToComplex<f32>>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

const CHATTER_BAND_EDGES: [f64; 9] = [
    30.0, 150.0, 350.0, 750.0, 1500.0, 3000.0, 6000.0, 12000.0, 22000.0,
];

fn get_drum_fft(len: usize) -> Arc<dyn RealToComplex<f32>> {
    {
        let cache = DRUM_FFT_CACHE.lock().unwrap();
        if let Some(fft) = cache.get(&len) {
            return Arc::clone(fft);
        }
    }
    let mut planner = RealFftPlanner::<f32>::new();
    let fft = planner.plan_fft_forward(len);
    let mut cache = DRUM_FFT_CACHE.lock().unwrap();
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
    pub env_curve: [f32; 20],
    pub far_tail_curve: Option<[f32; 6]>,
    pub centroid_trans: f32,
    pub centroid_body: f32,
    pub flatness_trans: f32,
    pub flatness_body: f32,
    pub band_ratios: [f32; 3],
    pub decay_ratio: f32,
    pub am_chatter: f32,
    pub hf_band_chatter: f32,
}

fn window_spec_stats(w_norm: &[f32], sr: u32, s0_ms: f64, s1_ms: f64) -> ([f32; 24], f32, f32) {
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
    let mut tot_p = 0.0f64;
    let mut sum_fp = 0.0f64;
    let mut p_max = 0.0f32;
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
        }
    }
    let centroid = (sum_fp / tot_p.max(1e-12)) as f32;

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

    (erb_db, centroid, flatness)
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
    let mut hf_sum = 0.0f32;
    let mut hf_max = 0.0f32;
    let mut pair_cnt = 0usize;

    for fi in 4..n_frames {
        if !(active[fi] && active[fi - 1]) {
            continue;
        }
        let am_jump = (rms[fi] - rms[fi - 1]).abs() / max_rms;
        am_sum += am_jump;
        if am_jump > am_max {
            am_max = am_jump;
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

    if pair_cnt == 0 {
        (0.0, 0.0)
    } else {
        let inv_cnt = 1.0 / (pair_cnt as f32);
        (am_sum * inv_cnt + am_max, hf_sum * inv_cnt + hf_max)
    }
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
            env_curve: [0.0; 20],
            far_tail_curve: None,
            centroid_trans: 1000.0,
            centroid_body: 500.0,
            flatness_trans: 0.5,
            flatness_body: 0.5,
            band_ratios: [0.33, 0.34, 0.33],
            decay_ratio: 0.0,
            am_chatter: 0.0,
            hf_band_chatter: 0.0,
        };
    }

    let inv_peak = 1.0 / peak;
    let w_norm: Vec<f32> = wav.iter().map(|&v| v * inv_peak).collect();

    let (erb_trans, centroid_trans, flatness_trans) = window_spec_stats(&w_norm, sr, 0.0, 42.0);
    let (erb_body, centroid_body, flatness_body) = window_spec_stats(&w_norm, sr, 35.0, 165.0);
    let (erb_tail, _, _) = window_spec_stats(&w_norm, sr, 155.0, 380.0);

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

    DrumAudioFeatures {
        peak,
        erb_trans,
        erb_body,
        erb_tail,
        env_curve,
        far_tail_curve,
        centroid_trans,
        centroid_body,
        flatness_trans,
        flatness_body,
        band_ratios,
        decay_ratio,
        am_chatter,
        hf_band_chatter,
    }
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

    let d_bands = (0..3)
        .map(|i| (ref_feat.band_ratios[i] - cand_feat.band_ratios[i]).abs())
        .sum::<f32>()
        / 3.0;

    let d_am_chatter = (cand_feat.am_chatter - ref_feat.am_chatter - 0.03).max(0.0);
    let d_hf_chatter = (cand_feat.hf_band_chatter - ref_feat.hf_band_chatter - 0.05).max(0.0);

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

    1.25 * d_trans
        + 1.35 * d_body
        + 0.55 * d_tail
        + 2.60 * d_env_punch
        + 1.00 * d_env_tail
        + 2.20 * d_env_far
        + 0.45 * d_dec
        + 0.70 * d_cent_t
        + 1.40 * d_cent_b
        + 1.00 * d_flat_t
        + 0.85 * d_flat_b
        + 1.80 * d_bands
        + 2.50 * d_am_chatter
        + 2.50 * d_hf_chatter
        + tonal_noise_pen
}

#[inline]
fn genome_uses_mod(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if (0x10..0xF0).contains(&w) && (w & 0x06) != 0 {
            return true;
        }
    }
    let fw = g.firstwave;
    (0x10..0xF0).contains(&fw) && (fw & 0x06) != 0
}

pub fn sanitize_drum_genome(g: &mut SidGenome, eff_pitch: i32, multispeed: i32) {
    let ms = multispeed.max(0);
    let (gt_hr, _) = compute_physical_gatetimers(ms);

    let d_nib = (g.ad & 0x0F).min(13);
    let s_nib = ((g.sr >> 4) & 0x0F).min(10);
    let r_nib = (g.sr & 0x0F).min(12);
    g.ad = d_nib;
    g.sr = (s_nib << 4) | r_nib;
    g.gatetimer = gt_hr;
    g.firstwave = 0x09;
    g.vibdelay = 0;
    g.ring_mod_ratio = if g.ring_mod_ratio.is_finite() {
        g.ring_mod_ratio.clamp(0.35, 6.0)
    } else {
        1.498
    };

    let c_note = (eff_pitch - 12).clamp(0, 95);
    let max_safe_rel = (95 - c_note).clamp(0, 36) as u8;
    let raw_len = (g.wt_len as usize).min(8);
    let mut clean_wt: Vec<(u8, u8)> = Vec::with_capacity(8);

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
    g.wt_len = wt_rows.len().min(8) as u8;
    g.wt_loop = wt_loop;
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, n)) in wt_rows.iter().take(8).enumerate() {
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

    let rm_waves: [u8; 6] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57];
    let rm_notes: [u8; 6] = [0xB4, 0xBA, 0xC0, 0xC6, 0xCE, 0xD6];
    let rm_ratios: [f32; 5] = [1.414, 1.587, 1.85, 2.24, 2.756];
    let rm_envs: [(u8, u8); 3] = [(0x06, 0x06), (0x08, 0x08), (0x0A, 0x2A)];

    let mut cands = Vec::with_capacity(
        archetypes.len() * env_triplets.len()
            + rm_waves.len() * rm_notes.len() * rm_ratios.len() * rm_envs.len()
            + 4 * 3 * rm_ratios.len() * 2,
    );
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms,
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
    0.65 * eval_drum_at_gate(g, filter, eff_pitch, gate_long, n_target, ref_feat, renderer)
        + 0.35 * eval_drum_at_gate(g, filter, eff_pitch, gate_short, n_target, ref_feat, renderer)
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
    // 1. Highpass (0xC0): crucial for Hi-Hats, Crash, Shaker, Clap crispness
    for &cut in &[0x18u8, 0x30, 0x48, 0x64, 0x80, 0xA0] {
        for &res in &[0u8, 3, 6] {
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
    // 2. Bandpass (0xA0): crucial for Snare body, Clap slap, Cowbell/Woodblock formants
    for &cut in &[0x24u8, 0x40, 0x5C, 0x78, 0x98, 0xB8] {
        for &res in &[1u8, 4, 7] {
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
    // 4. HP+BP combo (0xE0): crisp focused metallic shimmer
    for &cut in &[0x30u8, 0x50, 0x70, 0x94] {
        for &res in &[1u8, 4] {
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
    grid
}

#[derive(Hash, Eq, PartialEq)]
struct DrumBaseKey {
    ad: u8,
    sr: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 8],
    wt_note: [u8; 8],
    pt_init: u16,
    rm_bits: u32,
}

fn drum_base_key(g: &SidGenome) -> DrumBaseKey {
    let mut w = [0u8; 8];
    let mut n = [0u8; 8];
    let k = (g.wt_len as usize).min(8);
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
        rm_bits: g.ring_mod_ratio.to_bits(),
    }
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
    let gate_long = (dur_sec * 0.85).min(gate_sec.max(0.32));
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

    let mut coarse_cands = build_drum_candidate_genomes(eff_pitch, ms);
    let mut sanitized_seed = *seed_genome;
    sanitize_drum_genome(&mut sanitized_seed, eff_pitch, ms);
    coarse_cands.push(sanitized_seed);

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

    let best_rm_stage1 = scored.iter().find(|(_, _, g)| genome_uses_mod(g)).map(|x| x.2);
    let mut best_loss = scored[0].0;
    let mut best_g = scored[0].2;
    let is_broadband_noise_ref = ref_feat.flatness_body >= 0.20;

    // Stage 2: Local coordinate refinement on top-2 coarse winners
    for &(seed_loss, _, seed_g) in scored.iter().take(2) {
        let mut cur_loss = seed_loss;
        let mut cur_g = seed_g;

        // 2a. Refine D (0..13), S (0..10), R (0..12)
        let d_cands: Vec<SidGenome> = (0..=13u8)
            .map(|d_try| {
                let mut tg = cur_g;
                tg.ad = d_try;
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
        let s_cands: Vec<SidGenome> = (0..=10u8)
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
        let r_cands: Vec<SidGenome> = (0..=12u8)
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

        // 2c. Refine waveform choices on each waveform row (0x10..0xEF)
        let cur_len = (cur_g.wt_len as usize).min(8);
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
            for &w_try in &[0x11u8, 0x21, 0x41, 0x51, 0x81, 0x15, 0x55, 0x13, 0x53, 0x17, 0x57] {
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

        // 2d. Refine pulse width if any row uses pulse
        if genome_uses_pulse(&cur_g) {
            let pw_cands: Vec<SidGenome> = [0x0200u16, 0x0340, 0x0480, 0x0600, 0x0740]
                .iter()
                .map(|&pw_try| {
                    let mut tg = cur_g;
                    tg.pt_init = pw_try;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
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

        // 2e. Refine or insert delay ticks at multispeed >= 2
        if ms >= 2 {
            for ins_pos in [1usize, 2, 3] {
                let cur_n = (cur_g.wt_len as usize).min(8);
                if cur_n <= 7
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
            let cur_n = (cur_g.wt_len as usize).min(8);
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
        }

        // 2f. Noise-shimmer WT loop refinement for broadband percussion
        let cur_n = (cur_g.wt_len as usize).min(8);
        if is_broadband_noise_ref && cur_g.wt_loop < 0 && cur_n > 0 && cur_n <= 6 {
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
        if genome_uses_mod(&cur_g) {
            let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
                .iter()
                .map(|&cstep| {
                    let mut tg = cur_g;
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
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

        if cur_loss < best_loss {
            best_loss = cur_loss;
            best_g = cur_g;
        }
    }

    // Stage 3: Stochastic SmallRng polish if iterations > 0
    if iterations > 0 {
        let mut rng = SmallRng::seed_from_u64(task_seed);
        let mut no_improve = 0usize;
        let max_steps = (iterations as usize).min(120);
        let has_mod = genome_uses_mod(&best_g);
        for _ in 0..max_steps {
            let mut tg = best_g;
            let op = rng.random_range(0..if has_mod { 4 } else { 3 });
            if op == 0 {
                let d = ((tg.ad & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 13) as u8;
                let s = (((tg.sr >> 4) & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 10) as u8;
                let r = ((tg.sr & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 12) as u8;
                tg.ad = d;
                tg.sr = (s << 4) | r;
            } else if op == 1 {
                let n = (tg.wt_len as usize).min(8);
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
                let pw_delta = rng.random_range(-128..=128);
                tg.pt_init = (tg.pt_init as i32 + pw_delta).clamp(0x0200, 0x08C0) as u16;
            } else if genome_uses_mod(&tg) {
                let step = rng.random_range(-5i32..=5);
                tg.ring_mod_ratio =
                    (tg.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 6.0);
            }
            sanitize_drum_genome(&mut tg, eff_pitch, ms);
            let lv = eval_drum_dual_gate(
                &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            if lv < best_loss - 1e-4 {
                best_loss = lv;
                best_g = tg;
                no_improve = 0;
            } else {
                no_improve += 1;
                if no_improve >= 20 {
                    break;
                }
            }
        }
    }

    sanitize_drum_genome(&mut best_g, eff_pitch, ms);
    let dry_best_loss = best_loss;

    if !enable_filter_cotune {
        return (best_g, FilterSpec::default(), init_loss, dry_best_loss);
    }

    // Stage 4: Per-Drum Filter Co-Tuning (HP / BP / LP / HP+BP) + RingMod/Sync/Clean bases
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let mut filter_bases: Vec<SidGenome> = Vec::with_capacity(14);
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
    let rm_ratio = if genome_uses_mod(&rm_ref_g) {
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

    let filter_grid = build_drum_filter_grid();
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let mut best_fg = best_g;
    let mut best_ff = FilterSpec::default();
    let mut best_fl = dry_best_loss;

    for bg in &filter_bases {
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
        let (dry_short, nf_short, t0_short, _) = renderer.synthesize_prefilter_dry_with_len_ex(
            bg,
            eff_pitch,
            gate_short,
            1.0,
            1,
            true,
            aa_decim,
            Some(target_sec + 0.025),
        );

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
                &ref_feat,
                &compute_drum_audio_features(&wl, renderer.sr),
                Some(bg),
            );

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
                &ref_feat,
                &compute_drum_audio_features(&ws, renderer.sr),
                Some(bg),
            );
            0.65 * fl_long + 0.35 * fl_short
        };

        let f_losses: Vec<f32> = if use_par {
            filter_grid.par_iter().map(eval_filter_on_base).collect()
        } else {
            filter_grid.iter().map(eval_filter_on_base).collect()
        };

        for (lv, &fspec) in f_losses.into_iter().zip(filter_grid.iter()) {
            if lv < best_fl {
                best_fl = lv;
                best_fg = *bg;
                best_ff = fspec;
            }
        }
    }

    // Coordinate-polish (cutoff, res, AD, SR, PW, ring_mod_ratio) on filtered winner
    if best_ff.filt_enabled != 0 {
        for step in [16i32, 8, 4, 2] {
            let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut f = best_ff;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x0C, 0xF4) as u8;
                    f
                })
                .collect();
            let losses: Vec<f32> = if use_par {
                cut_cands
                    .par_iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            &best_fg,
                            Some(f),
                            eff_pitch,
                            gate_long,
                            gate_short,
                            n_target,
                            &ref_feat,
                            &renderer,
                        )
                    })
                    .collect()
            } else {
                cut_cands
                    .iter()
                    .map(|f| {
                        eval_drum_dual_gate(
                            &best_fg,
                            Some(f),
                            eff_pitch,
                            gate_long,
                            gate_short,
                            n_target,
                            &ref_feat,
                            &renderer,
                        )
                    })
                    .collect()
            };
            for (lv, fspec) in losses.into_iter().zip(cut_cands.into_iter()) {
                if lv < best_fl {
                    best_fl = lv;
                    best_ff = fspec;
                }
            }
        }

        let res_cands: Vec<FilterSpec> = (0u8..=9u8)
            .map(|r| {
                let mut f = best_ff;
                f.filt_res = r;
                f
            })
            .collect();
        let res_losses: Vec<f32> = if use_par {
            res_cands
                .par_iter()
                .map(|f| {
                    eval_drum_dual_gate(
                        &best_fg,
                        Some(f),
                        eff_pitch,
                        gate_long,
                        gate_short,
                        n_target,
                        &ref_feat,
                        &renderer,
                    )
                })
                .collect()
        } else {
            res_cands
                .iter()
                .map(|f| {
                    eval_drum_dual_gate(
                        &best_fg,
                        Some(f),
                        eff_pitch,
                        gate_long,
                        gate_short,
                        n_target,
                        &ref_feat,
                        &renderer,
                    )
                })
                .collect()
        };
        for (lv, fspec) in res_losses.into_iter().zip(res_cands.into_iter()) {
            if lv < best_fl {
                best_fl = lv;
                best_ff = fspec;
            }
        }

        // Polish D, S, R with active filter
        let d_cands: Vec<SidGenome> = (0..=13u8)
            .map(|d_try| {
                let mut tg = best_fg;
                tg.ad = d_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &d_cands,
            Some(&best_ff),
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        )
        .into_iter()
        .zip(d_cands.into_iter())
        {
            if lv < best_fl {
                best_fl = lv;
                best_fg = tg;
            }
        }

        let base_r = best_fg.sr & 0x0F;
        let s_cands: Vec<SidGenome> = (0..=10u8)
            .map(|s_try| {
                let mut tg = best_fg;
                tg.sr = (s_try << 4) | base_r;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &s_cands,
            Some(&best_ff),
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        )
        .into_iter()
        .zip(s_cands.into_iter())
        {
            if lv < best_fl {
                best_fl = lv;
                best_fg = tg;
            }
        }

        let base_s = (best_fg.sr >> 4) & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=12u8)
            .map(|r_try| {
                let mut tg = best_fg;
                tg.sr = (base_s << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands,
            Some(&best_ff),
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < best_fl {
                best_fl = lv;
                best_fg = tg;
            }
        }

        // Polish PW with active filter
        if genome_uses_pulse(&best_fg) {
            for step in [96i32, 32] {
                let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&k| {
                        let mut tg = best_fg;
                        tg.pt_init = ((tg.pt_init as i32) + k * step).clamp(0x0200, 0x08C0) as u16;
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        tg
                    })
                    .collect();
                for (lv, tg) in eval_drum_cands(
                    &pw_cands,
                    Some(&best_ff),
                    eff_pitch,
                    gate_long,
                    gate_short,
                    n_target,
                    &ref_feat,
                    &renderer,
                    use_par,
                )
                .into_iter()
                .zip(pw_cands.into_iter())
                {
                    if lv < best_fl {
                        best_fl = lv;
                        best_fg = tg;
                    }
                }
            }
        }

        // Polish ring_mod_ratio with active filter
        if genome_uses_mod(&best_fg) {
            let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
                .iter()
                .map(|&cstep| {
                    let mut tg = best_fg;
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &rm_cands,
                Some(&best_ff),
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
                use_par,
            )
            .into_iter()
            .zip(rm_cands.into_iter())
            {
                if lv < best_fl {
                    best_fl = lv;
                    best_fg = tg;
                }
            }
        }

        sanitize_drum_genome(&mut best_fg, eff_pitch, ms);
    }

    if best_ff.filt_enabled != 0 && best_fl <= dry_best_loss - 0.02 {
        (best_fg, best_ff, init_loss, best_fl)
    } else {
        (best_g, FilterSpec::default(), init_loss, dry_best_loss)
    }
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_patch(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> (SidGenome, f32, f32) {
    let (best_g, _best_f, init_loss, best_loss) = optimize_drum_patch_internal(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
        false,
    );
    (best_g, init_loss, best_loss)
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
        true,
    )
}
