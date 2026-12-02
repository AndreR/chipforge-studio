use crate::autotune::NoteSample;
use crate::sid_model::{
    compute_physical_gatetimers, genome_uses_pulse, sanitize_pulsetable, FastGt2SidRenderer,
    SidGenome, ERB_BAND_EDGES,
};
use once_cell::sync::Lazy;
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use realfft::{RealFftPlanner, RealToComplex};
use std::collections::HashMap;
use std::f32::consts::PI;
use std::sync::{Arc, Mutex};

static DRUM_FFT_CACHE: Lazy<Mutex<HashMap<usize, Arc<dyn RealToComplex<f32>>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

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
        (Some(rf), Some(cf)) => {
            (0..6).map(|i| (rf[i] - cf[i]).abs()).sum::<f32>() / 6.0
        }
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

    let mut tonal_noise_pen = 0.0f32;
    if let Some(g) = cand_genome {
        if ref_flat_b >= 0.20 {
            let n = (g.wt_len as usize).min(16);
            let non_delay_waves: Vec<u8> = (0..n)
                .filter(|&i| g.wt_wave[i] >= 0x10)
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
        + tonal_noise_pen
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
            } else {
                // Single-voice drums cannot control Voice (v-1)%3's oscillator -> strip RingMod bit 2 (0x04)
                wb &= !0x04;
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

    if clean_wt.is_empty() || clean_wt.iter().all(|&(w, _)| w <= 0x0F) {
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
        if lp_i < clean_wt.len() && clean_wt[lp_i..].iter().any(|&(w, _)| w > 0x0F) {
            g.wt_loop = lp_i as i8;
        } else {
            g.wt_loop = -1;
        }
    } else {
        g.wt_loop = -1;
    }

    sanitize_pulsetable(g);
}

fn make_drum_genome(
    wt_rows: &[(u8, u8)],
    pw_val: u16,
    wt_loop: i8,
    ad_v: u8,
    sr_v: u8,
    gt_hr: u8,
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
    sanitize_drum_genome(&mut g, eff_pitch, ms);
    g
}

pub fn build_drum_candidate_genomes(eff_pitch: i32, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let d1 = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d2 = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d_shim = ((0.75 * ms_scale).round() as i32).clamp(1, 15) as u8;

    let mut archetypes: Vec<(Vec<(u8, u8)>, u16, i8)> = vec![
        // 1. Bass Drum / Kick
        (vec![(0x81, 0xB8), (0x11, 0x98), (0x11, 0x90), (0x11, 0x8A)], 0x0400, -1),
        (vec![(0x81, 0xC2), (0x41, 0x9E), (0x11, 0x96), (0x11, 0x8F), (0x11, 0x8A), (0x11, 0x86)], 0x0600, -1),
        (vec![(0x81, 0xBC), (0x21, 0x96), (0x11, 0x8E), (0x11, 0x88)], 0x0400, -1),
        (vec![(0x11, 0xA0), (0x11, 0x96), (0x11, 0x8E), (0x11, 0x89), (0x11, 0x86)], 0x0400, -1),
        // 2. Toms / Floor Tom / Conga / Bongo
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
        // 3. Snare / Clap / Rimshot
        (vec![(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1),
        (vec![(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE), (0x11, 0xA4), (0x81, 0xC8)], 0x0540, -1),
        (vec![(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 4),
        (vec![(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0), (0x11, 0x9E), (0x81, 0xCC)], 0x0500, -1),
        (vec![(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1),
        (vec![(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x41, 0xA6), (0x81, 0xB4)], 0x0500, -1),
        // 4. Cymbal / Hi-Hat / Tambourine / Shaker
        (vec![(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1),
        (vec![(0x81, 0xDF), (0x81, 0xD6), (0x81, 0xDC), (0x81, 0xD2)], 0x0400, 1),
        (vec![(0x81, 0xDC), (0x81, 0xD2), (0x81, 0xD8), (0x81, 0xCE)], 0x0400, 1),
        (vec![(0x81, 0xDE), (0x51, 0xD4), (0x81, 0xDA), (0x81, 0xD4)], 0x0380, 2),
        (vec![(0x81, 0xDF), (0x81, 0xD8), (0x81, 0xDD)], 0x0400, 1),
        (vec![(0x81, 0xD6), (0x51, 0xCA), (0x81, 0xD0)], 0x0480, -1),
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

    let mut cands = Vec::with_capacity(archetypes.len() * env_triplets.len());
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, eff_pitch, ms,
            ));
        }
    }
    cands
}

fn eval_drum_at_gate(
    g: &SidGenome,
    eff_pitch: i32,
    gate_sec: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    let (mut wav, _) = renderer.synthesize_genome(g, eff_pitch, gate_sec, 1.0, 1, None, true);
    if wav.len() > n_target {
        wav.truncate(n_target);
    } else if wav.len() < n_target {
        wav.resize(n_target, 0.0);
    }
    let cand_feat = compute_drum_audio_features(&wav, renderer.sr);
    compute_drum_patch_loss(ref_feat, &cand_feat, Some(g))
}

fn eval_drum_dual_gate(
    g: &SidGenome,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    0.65 * eval_drum_at_gate(g, eff_pitch, gate_long, n_target, ref_feat, renderer)
        + 0.35 * eval_drum_at_gate(g, eff_pitch, gate_short, n_target, ref_feat, renderer)
}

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
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;

    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = (dur_sec * 0.85).min(gate_sec.max(0.32));
    let gate_short = gate_sec.min(0.08);

    let init_loss = eval_drum_dual_gate(
        seed_genome,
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

    let mut scored: Vec<(f32, usize, SidGenome)> = coarse_cands
        .par_iter()
        .enumerate()
        .map(|(idx, g)| {
            let lv = eval_drum_dual_gate(
                g,
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
            );
            (lv, idx, *g)
        })
        .collect();

    scored.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });

    let mut best_loss = scored[0].0;
    let mut best_g = scored[0].2;
    let is_broadband_noise_ref = ref_feat.flatness_body >= 0.20;

    // Stage 2: Local coordinate refinement on top-2 coarse winners
    for &(seed_loss, _, seed_g) in scored.iter().take(2) {
        let mut cur_loss = seed_loss;
        let mut cur_g = seed_g;

        // 2a. Refine D (0..13), S (0..10), R (0..12)
        for d_try in 0..=13u8 {
            let mut tg = cur_g;
            tg.ad = d_try;
            let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }
        let base_r = cur_g.sr & 0x0F;
        for s_try in 0..=10u8 {
            let mut tg = cur_g;
            tg.sr = (s_try << 4) | base_r;
            let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }
        let base_s = (cur_g.sr >> 4) & 0x0F;
        for r_try in 0..=12u8 {
            let mut tg = cur_g;
            tg.sr = (base_s << 4) | r_try;
            let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        // 2b. Refine wavetable pitch bytes
        let wt_len = (cur_g.wt_len as usize).min(8);
        for row_i in 0..wt_len {
            let w_b = cur_g.wt_wave[row_i];
            let n_b = cur_g.wt_note[row_i];
            if w_b <= 0x0F || n_b == 0x80 {
                continue;
            }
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
                let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2c. Refine waveform choices on each non-delay row
        let cur_len = (cur_g.wt_len as usize).min(8);
        let last_wave_idx = (0..cur_len).rfind(|&i| cur_g.wt_wave[i] > 0x0F);
        for row_i in 0..cur_len {
            let w_b = cur_g.wt_wave[row_i];
            if w_b <= 0x0F {
                continue;
            }
            if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_b & 0xF0) == 0x80 {
                continue;
            }
            for &w_try in &[0x11u8, 0x21, 0x41, 0x51, 0x81] {
                if w_try == w_b {
                    continue;
                }
                if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_try & 0xF0) != 0x80 {
                    continue;
                }
                let mut tg = cur_g;
                tg.wt_wave[row_i] = w_try;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2d. Refine pulse width if any row uses pulse
        if genome_uses_pulse(&cur_g) {
            for &pw_try in &[0x0200u16, 0x0340, 0x0480, 0x0600, 0x0740] {
                let mut tg = cur_g;
                tg.pt_init = pw_try;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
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
                    && cur_g.wt_wave[ins_pos] > 0x0F
                    && cur_g.wt_wave[ins_pos - 1] > 0x0F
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
                        let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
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
                        let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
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
            if (last_w & 0xF0) == 0x80 && last_n > 0x80 {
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
                    let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
                    if lv < cur_loss {
                        cur_loss = lv;
                        cur_g = tg;
                    }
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
        for _ in 0..max_steps {
            let mut tg = best_g;
            let op = rng.random_range(0..3);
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
                    if tg.wt_wave[row_i] > 0x0F && tg.wt_note[row_i] != 0x80 {
                        let nb = tg.wt_note[row_i];
                        let delta = rng.random_range(-4..=4);
                        if nb > 0x80 {
                            tg.wt_note[row_i] = 0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                        } else {
                            tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 36) as u8;
                        }
                    }
                }
            } else if genome_uses_pulse(&tg) {
                let pw_delta = rng.random_range(-128..=128);
                tg.pt_init = (tg.pt_init as i32 + pw_delta).clamp(0x0200, 0x08C0) as u16;
            }
            sanitize_drum_genome(&mut tg, eff_pitch, ms);
            let lv = eval_drum_dual_gate(&tg, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer);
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
    (best_g, init_loss, best_loss)
}
