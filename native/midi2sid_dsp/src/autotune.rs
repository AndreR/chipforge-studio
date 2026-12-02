use crate::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use crate::sid_model::{
    compute_physical_gatetimers, enforce_nohr_noise_invariant, genome_uses_pulse,
    is_nohr_lfsr_safe, sanitize_pulsetable, FastGt2SidRenderer, FilterSpec, SidGenome, PAL_FPS,
    SID_ATT_MS_TBL, SID_RATE_PERIODS,
};
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use std::collections::{HashMap, HashSet};
use std::f32::consts::PI;

/// Returns `true` when Rayon has >1 thread available; when `RAYON_NUM_THREADS=1`,
/// external caller threads run work inline to avoid serializing onto 1 global pool thread.
#[inline]
pub(crate) fn use_rayon_parallel() -> bool {
    rayon::current_num_threads() > 1
}

/// Returns `true` when Rayon parallelism should be used for an optimization call.
/// `max_inner_threads == 1` forces inline execution directly on the caller's OS thread
/// (ideal for large multi-worker batches), while `0` uses global Rayon work-stealing.
#[inline]
pub(crate) fn should_use_rayon(max_inner_threads: u8) -> bool {
    max_inner_threads != 1 && use_rayon_parallel()
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NoteSample {
    pub midi_pitch: i32,
    pub gate_sec: f32,
    pub velocity_dyn: f32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SearchOptions {
    pub struct_size: u32,
    pub max_wt_rows: u8,
    pub allow_wt_loop: u8,
    pub allow_noise_chiff_crisp: u8,
    pub enable_cmd_setad_setsr: u8,
    pub enable_cmd_porta: u8,
    pub enable_wave_alternation: u8,
    pub wildcard_pct: u8,
    pub restarts: u8,
    pub population: u8,
    pub parallel_restarts: u8,
    pub sweep_counts_in_budget: u8,
    pub polish_pct: u8,
    pub enable_onset_align: u8,
    pub enable_analytical_seeds: u8,
    pub enable_coord_polish: u8,
    pub enable_aa_decimation: u8,
    pub enable_48k_polish: u8,
    /// `0` = global Rayon work-stealing, `1` = inline single-thread per caller worker.
    pub max_inner_threads: u8,
    pub _pad0: u8,
    pub _pad1: u8,
}

impl Default for SearchOptions {
    fn default() -> Self {
        Self {
            struct_size: std::mem::size_of::<Self>() as u32,
            max_wt_rows: 5,
            allow_wt_loop: 0,
            allow_noise_chiff_crisp: 0,
            enable_cmd_setad_setsr: 0,
            enable_cmd_porta: 0,
            enable_wave_alternation: 0,
            wildcard_pct: 0,
            restarts: 3,
            population: 1,
            parallel_restarts: 0,
            sweep_counts_in_budget: 1,
            polish_pct: 25,
            enable_onset_align: 0,
            enable_analytical_seeds: 0,
            enable_coord_polish: 0,
            enable_aa_decimation: 0,
            enable_48k_polish: 0,
            max_inner_threads: 0,
            _pad0: 0,
            _pad1: 0,
        }
    }
}

#[derive(Hash, Eq, PartialEq, Clone)]
struct GenomeCacheKey {
    ad: u8,
    sr: u8,
    gatetimer: u8,
    firstwave: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 16],
    wt_note: [u8; 16],
    pt_key: Option<(u16, u8, i8, u8, u8)>,
    vib_key: (u8, u8, u8),
}

fn genome_cache_key(g: &SidGenome, voices_mode: i32, multispeed: i32) -> GenomeCacheKey {
    let ms_scale = if multispeed == 0 {
        0.5
    } else {
        multispeed.max(1) as f64
    };
    let uses_p = genome_uses_pulse(g) || voices_mode >= 2;
    let pt_key = if uses_p {
        let _ = ms_scale;
        Some((
            g.pt_init & 0x0FFF,
            g.pt_att_ticks,
            g.pt_att_delta,
            g.pt_lfo_ticks,
            g.pt_lfo_speed,
        ))
    } else {
        None
    };
    let vib_key = if g.vibdelay > 0 || g.has_vib != 0 {
        (g.vibdelay, g.vib_cmp & 0xFE, g.vib_shift)
    } else {
        (0, 0, 0)
    };
    let mut wt_wave = [0u8; 16];
    let mut wt_note = [0u8; 16];
    let n = (g.wt_len as usize).min(16);
    wt_wave[..n].copy_from_slice(&g.wt_wave[..n]);
    wt_note[..n].copy_from_slice(&g.wt_note[..n]);
    GenomeCacheKey {
        ad: g.ad,
        sr: g.sr,
        gatetimer: g.gatetimer,
        firstwave: g.firstwave,
        wt_len: n as u8,
        wt_loop: g.wt_loop,
        wt_wave,
        wt_note,
        pt_key,
        vib_key,
    }
}

fn set_wt_rows(g: &mut SidGenome, rows: &[(u8, u8)]) {
    set_wt_rows_with_loop(g, rows, -1);
}

fn set_wt_rows_with_loop(g: &mut SidGenome, rows: &[(u8, u8)], wt_loop: i8) {
    let n = rows.len().min(16);
    g.wt_len = n as u8;
    g.wt_loop = if wt_loop >= 0 && (wt_loop as usize) < n {
        wt_loop
    } else {
        -1
    };
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, note)) in rows[..n].iter().enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = note;
    }
}

#[inline]
fn safe_setsr_max_s(base_s: u8) -> u8 {
    // Matches `min_s_floor` in sid_model.rs (`(base_s / 2).clamp(1, 4)` when `base_s >= 2`),
    // guaranteeing `s_cmd <= scaled_s_idx` across all playback velocities (no SID ADSR wrap-to-zero).
    if base_s >= 2 {
        (base_s / 2).min(4)
    } else {
        0
    }
}

fn clamp_cmd_setsr_invariant(g: &mut SidGenome) {
    let safe_max_s = safe_setsr_max_s((g.sr >> 4) & 0x0F);
    let n = (g.wt_len as usize).min(16);
    let mut loop_has_adsr_cmd = false;
    let loop_start = if g.wt_loop >= 0 {
        Some(g.wt_loop as usize)
    } else {
        None
    };

    for i in 0..n {
        let w = g.wt_wave[i];
        if w == 0xF6 {
            let s_cmd = (g.wt_note[i] >> 4) & 0x0F;
            let r_cmd = g.wt_note[i] & 0x0F;
            if s_cmd > safe_max_s {
                g.wt_note[i] = (safe_max_s << 4) | r_cmd;
            }
        }
        if (w == 0xF5 || w == 0xF6) && loop_start.is_some_and(|ls| i >= ls) {
            loop_has_adsr_cmd = true;
        }
    }

    if loop_has_adsr_cmd {
        g.wt_loop = -1;
    }
}

fn merge_consecutive_delays(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    if n < 2 {
        return;
    }
    let mut merged: Vec<(u8, u8)> = Vec::with_capacity(n);
    let mut old_to_new: [usize; 16] = [0; 16];
    let mut i = 0usize;
    while i < n {
        let w = g.wt_wave[i];
        let note = g.wt_note[i];
        old_to_new[i] = merged.len();
        if (0x01..=0x0F).contains(&w) {
            let mut sum = w as u16;
            let mut j = i + 1;
            while j < n && (0x01..=0x0F).contains(&g.wt_wave[j]) && g.wt_note[j] == 0x80 {
                old_to_new[j] = merged.len();
                sum += g.wt_wave[j] as u16;
                j += 1;
            }
            let mut first = true;
            while sum > 15 {
                merged.push((15, if first { note } else { 0x80 }));
                first = false;
                sum -= 15;
            }
            merged.push((sum as u8, if first { note } else { 0x80 }));
            i = j;
        } else {
            merged.push((w, note));
            i += 1;
        }
    }
    if merged.len() != n {
        let new_loop = if g.wt_loop >= 0 && (g.wt_loop as usize) < n {
            old_to_new[g.wt_loop as usize] as i8
        } else {
            g.wt_loop
        };
        set_wt_rows_with_loop(g, &merged, new_loop);
    }
}

fn simplify_wavetable(g: &mut SidGenome) {
    merge_consecutive_delays(g);
    if g.wt_loop >= 0 {
        return;
    }
    while g.wt_len > 1 {
        let len = g.wt_len as usize;
        let w_last = g.wt_wave[len - 1];
        let n_last = g.wt_note[len - 1];
        let w_prev = g.wt_wave[len - 2];
        let n_prev = g.wt_note[len - 2];
        if (w_last >= 0x10 && w_last == w_prev && (n_last == n_prev || n_last == 0x80))
            || (w_last <= 0x0F && n_last == 0x80)
        {
            g.wt_wave[len - 1] = 0;
            g.wt_note[len - 1] = 0;
            g.wt_len -= 1;
        } else {
            break;
        }
    }
}

pub fn generate_coarse_sweep_candidates(seed_genome: &SidGenome, multispeed: i32) -> Vec<SidGenome> {
    generate_coarse_sweep_candidates_ex(seed_genome, multispeed, &SearchOptions::default())
}

pub fn generate_coarse_sweep_candidates_ex(
    seed_genome: &SidGenome,
    multispeed: i32,
    opts: &SearchOptions,
) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut candidates = vec![*seed_genome];

    let seed_off0 = if seed_genome.wt_len > 0 && seed_genome.wt_note[0] < 0x80 {
        seed_genome.wt_note[0]
    } else {
        0x00
    };

    let d3 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d6 = ((6.0 * ms_scale).round() as i32).clamp(1, 15) as u8;

    let mut wt_archetypes: Vec<Vec<(u8, u8)>> = vec![
        vec![(0x21, 0x00)],
        vec![(0x41, 0x00)],
        vec![(0x11, 0x00)],
        vec![(0x51, 0x00)],
        vec![(0x41, seed_off0), (0x21, 0x00)],
        vec![(0x51, seed_off0), (0x21, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x51, 0x00), (d6, 0x80), (0x21, 0x00)],
        vec![(0x11, 0x00), (d3, 0x80), (0x41, 0x00), (d5, 0x80), (0x61, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x21, 0x00)],
    ];
    if seed_genome.wt_len > 0 && seed_genome.wt_wave[0] == 0x81 {
        wt_archetypes.push(vec![(0x81, 0x9C)]);
        wt_archetypes.push(vec![(0x81, 0xAE)]);
        wt_archetypes.push(vec![(0x81, 0xC0)]);
        wt_archetypes.push(vec![(0x81, 0xD0)]);
    }
    if ms >= 2 || opts.allow_noise_chiff_crisp != 0 {
        wt_archetypes.push(vec![(0x81, 0xD6), (0x21, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD4), (0x11, 0x00), (d4, 0x80), (0x21, 0x00)]);
    }
    if ms >= 4 {
        wt_archetypes.push(vec![(0x81, 0xDA), (0x41, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD8), (0x11, 0x00), (d3, 0x80), (0x21, 0x00)]);
    }

    let pw_archetypes: [(u16, u8, i8, u8, u8); 5] = [
        (0x0740, 0, 0, ((32.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((6.0 / ms_scale).round() as i32).max(1) as u8),
        (
            0x0580,
            ((8.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((16.0 / ms_scale).round() as i32).max(1) as i8,
            ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((10.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (
            0x0380,
            ((6.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((20.0 / ms_scale).round() as i32).max(1) as i8,
            ((24.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((14.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (0x0240, 0, 0, ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((10.0 / ms_scale).round() as i32).max(1) as u8),
        (0x0400, 0, 0, 0, 0),
    ];

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let env_archetypes: [(u8, u8, u8, u8); 9] = [
        (seed_genome.ad, seed_genome.sr, seed_genome.gatetimer, seed_genome.firstwave),
        (0x06, 0x28, gt_hr, 0x09),
        (0x08, 0x29, gt_hr, 0xFF),
        (0x09, 0x5A, gt_hr, 0x09),
        (0x14, 0xB8, gt_hr, 0xFF),
        (0x28, 0xD8, gt_hr, 0xFF),
        (0x48, 0xE8, gt_nohr, 0xFF),
        (0x78, 0xF8, gt_nohr, 0xFF),
        (0x98, 0xF8, gt_nohr, 0xFF),
    ];

    for wt_seq in &wt_archetypes {
        let uses_p_seq = wt_seq.iter().any(|&(w, _)| (0x40..0xE0).contains(&w) && (w & 0x40) != 0);
        let (pw_i, att_t, att_d, lfo_t, lfo_s) = if uses_p_seq {
            pw_archetypes[1]
        } else {
            pw_archetypes[0]
        };
        let is_morph = wt_seq.len() >= 3;
        let envs_for_wt: &[usize] = if is_morph {
            &[0, 4, 5, 6]
        } else {
            &[0, 1, 2, 3, 4, 5, 6, 7, 8]
        };
        for &ei in envs_for_wt {
            let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
            let mut cand = *seed_genome;
            cand.ad = ad_val;
            cand.sr = sr_val;
            cand.gatetimer = gt_val;
            cand.firstwave = fw_val;
            set_wt_rows(&mut cand, wt_seq);
            cand.pt_init = pw_i;
            cand.pt_att_ticks = att_t;
            cand.pt_att_delta = att_d;
            cand.pt_lfo_ticks = lfo_t;
            cand.pt_lfo_speed = lfo_s;
            sanitize_pulsetable(&mut cand);
            enforce_nohr_noise_invariant(&mut cand, ms);
            simplify_wavetable(&mut cand);
            candidates.push(cand);
        }
    }

    let extra_wts: [&[(u8, u8)]; 2] = [&[(0x41, 0x00)], &[(0x51, 0x00), (0x41, 0x00)]];
    for pw_spec in &pw_archetypes[2..] {
        for wt_seq in &extra_wts {
            for &ei in &[1usize, 4usize] {
                let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
                let mut cand = *seed_genome;
                cand.ad = ad_val;
                cand.sr = sr_val;
                cand.gatetimer = gt_val;
                cand.firstwave = fw_val;
                set_wt_rows(&mut cand, wt_seq);
                cand.pt_init = pw_spec.0;
                cand.pt_att_ticks = pw_spec.1;
                cand.pt_att_delta = pw_spec.2;
                cand.pt_lfo_ticks = pw_spec.3;
                cand.pt_lfo_speed = pw_spec.4;
                sanitize_pulsetable(&mut cand);
                candidates.push(cand);
            }
        }
    }

    let mut seen = HashSet::new();
    let mut unique = Vec::with_capacity(candidates.len());
    for c in candidates {
        let k = genome_cache_key(&c, 1, ms);
        if seen.insert(k) {
            unique.push(c);
        }
    }
    unique
}

/// Strips leading digital silence / attack pre-roll (up to 45 ms below -46 dB of global peak)
/// from a reference waveform while retaining a 1 ms lead-in.
pub fn trim_preroll_silence(wav: &[f32], sr: u32) -> &[f32] {
    if wav.len() < 64 || sr == 0 {
        return wav;
    }
    let max_abs = wav.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if max_abs < 1e-5 {
        return wav;
    }
    let thresh = max_abs * 0.005;
    let max_trim = ((0.045 * sr as f64).round() as usize).min(wav.len().saturating_sub(64));
    let mut first_idx = None;
    for (i, &v) in wav[..max_trim].iter().enumerate() {
        if v.abs() >= thresh {
            first_idx = Some(i);
            break;
        }
    }
    let trim_start = match first_idx {
        Some(idx) => {
            let lead = (0.001 * sr as f64).round() as usize;
            idx.saturating_sub(lead)
        }
        None => max_trim,
    };
    if trim_start == 0 || wav.len().saturating_sub(trim_start) < 64 {
        wav
    } else {
        &wav[trim_start..]
    }
}

/// Generates strictly additive, analytically informed seed genomes from reference `AudioFeatures`
/// (ADSR estimation + harmonic-comb pulse-width estimator + waveform spectral profile).
pub fn generate_analytical_seeds(
    seed_genome: &SidGenome,
    ref_feats: &[AudioFeatures],
    multispeed: i32,
) -> Vec<SidGenome> {
    if ref_feats.is_empty() {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let n = ref_feats.len() as f32;

    let avg_rise_ms = ref_feats.iter().map(|f| f.onset_rise_ms).sum::<f32>() / n;
    let target_att_ms = (avg_rise_ms as f64) * 1.35;
    let mut a_est = 0u8;
    let mut best_att_diff = f64::INFINITY;
    for a in 0u8..=11u8 {
        let diff = (SID_ATT_MS_TBL[a as usize] - target_att_ms).abs();
        if diff < best_att_diff {
            best_att_diff = diff;
            a_est = a;
        }
    }

    let avg_sust = ref_feats.iter().map(|f| f.sust_late_rms).sum::<f32>() / n;
    let s_est = (avg_sust * 15.0).round().clamp(0.0, 15.0) as u8;
    let s_db = if avg_sust < 0.35 {
        (avg_sust.sqrt() * 15.0).round().clamp(1.0, 15.0) as u8
    } else {
        s_est
    };

    let avg_rel = ref_feats.iter().map(|f| f.rel_rms).sum::<f32>() / n;
    let avg_rel_late = ref_feats.iter().map(|f| f.rel_late_rms).sum::<f32>() / n;
    let r_est: u8 = if avg_rel_late < 0.05 {
        if avg_rel < 0.10 { 3 } else { 5 }
    } else if avg_rel_late < 0.20 {
        if avg_rel < 0.35 { 6 } else { 8 }
    } else if avg_rel_late < 0.45 {
        9
    } else {
        10
    };

    let avg_sust_early = ref_feats.iter().map(|f| f.sust_early_rms).sum::<f32>() / n;
    let drop = (1.0 - avg_sust_early).clamp(0.0, 1.0);
    let d_est = (10.0 - drop * 6.0).round().clamp(4.0, 10.0) as u8;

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

    let mut h_ref = [0.0f32; 16];
    for f in ref_feats {
        for i in 0..16 {
            h_ref[i] += 0.5 * (f.sust_harm_early[i] + f.sust_harm_late[i]);
        }
    }
    for v in &mut h_ref {
        *v /= n;
    }
    let h_norm = h_ref.iter().map(|x| x * x).sum::<f32>().sqrt().max(1e-6);

    let mut ranked_pw: Vec<(f32, u16)> = Vec::with_capacity(16);
    for k in 0..16 {
        let d = 0.08f32 + (k as f32) * ((0.50f32 - 0.08f32) / 15.0);
        let pw = ((d * 4095.0).round() as i32).clamp(0x0180, 0x0800) as u16;
        let mut p = [0.0f32; 16];
        let mut p_sq = 0.0f32;
        for i in 0..16 {
            let h = (i + 1) as f32;
            let raw = ((h * PI * d).sin().abs() / h) * 6.0;
            let val = raw.ln_1p() * harm_weights[i];
            p[i] = val;
            p_sq += val * val;
        }
        let p_norm = p_sq.sqrt().max(1e-6);
        let mut dist = 0.0f32;
        for i in 0..16 {
            let diff = (p[i] / p_norm) - (h_ref[i] / h_norm);
            dist += diff * diff;
        }
        ranked_pw.push((dist, pw));
    }
    ranked_pw.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    let pw_best1 = ranked_pw[0].1;
    let pw_best2 = ranked_pw
        .iter()
        .map(|x| x.1)
        .find(|&pw| (pw as i32 - pw_best1 as i32).abs() >= 0x0080)
        .unwrap_or(ranked_pw[1].1);

    let odd_sum = h_ref[0] + h_ref[2] + h_ref[4] + h_ref[6];
    let even_sum = h_ref[1] + h_ref[3] + h_ref[5] + h_ref[7];
    let odd_even_ratio = odd_sum / (even_sum + 1e-5);
    let mean_h2_6 = (h_ref[1] + h_ref[2] + h_ref[3] + h_ref[4] + h_ref[5]) / 5.0;
    let spectral_slope = h_ref[0] / (mean_h2_6 + 1e-5);
    let avg_centroid_drop = ref_feats.iter().map(|f| f.centroid_drop).sum::<f32>() / n;

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let lfo_t = ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8;
    let lfo_s = ((6.0 / ms_scale).round() as i32).clamp(1, 28) as u8;

    let make_seed = |wt: &[(u8, u8)], a: u8, d: u8, s: u8, r: u8, pw: u16, use_lfo: bool| -> SidGenome {
        let mut cand = *seed_genome;
        let a_c = a.min(11);
        let d_c = d.min(15);
        let s_c = s.min(15);
        let r_c = r.min(15);
        cand.ad = (a_c << 4) | d_c;
        cand.sr = (s_c << 4) | r_c;
        if a_c <= 2 {
            cand.gatetimer = gt_hr;
            cand.firstwave = 0x09;
        } else if a_c <= 4 {
            cand.gatetimer = gt_hr;
            cand.firstwave = 0xFF;
        } else {
            cand.gatetimer = gt_nohr;
            cand.firstwave = 0xFF;
        }
        set_wt_rows(&mut cand, wt);
        cand.pt_init = pw;
        cand.pt_att_ticks = 0;
        cand.pt_att_delta = 0;
        if use_lfo {
            cand.pt_lfo_ticks = lfo_t;
            cand.pt_lfo_speed = lfo_s;
        } else {
            cand.pt_lfo_ticks = 0;
            cand.pt_lfo_speed = 0;
        }
        sanitize_pulsetable(&mut cand);
        enforce_nohr_noise_invariant(&mut cand, ms);
        simplify_wavetable(&mut cand);
        clamp_cmd_setsr_invariant(&mut cand);
        cand
    };

    let mut seeds = Vec::with_capacity(8);
    // 1. Pure Pulse (0x41) at pw_best1 (static)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 2. Pure Pulse (0x41) at pw_best1 (gentle LFO + dB sustain)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_db, r_est, pw_best1, true));
    // 3. Pure Pulse (0x41) at pw_best2 (gentle LFO)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best2, true));
    // 4. Triangle (0x11)
    seeds.push(make_seed(&[(0x11, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 5. Pulse+Tri (0x51) at pw_best1
    seeds.push(make_seed(&[(0x51, 0x00)], a_est.saturating_sub(1), d_est, s_est, r_est, pw_best1, true));
    // 6. Sawtooth (0x21)
    seeds.push(make_seed(&[(0x21, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 7. Saw+Pulse (0x61) at pw_best1
    seeds.push(make_seed(&[(0x61, 0x00)], (a_est + 1).min(11), d_est, s_est.saturating_sub(2), r_est, pw_best1, true));
    // 8. Attack-transient or spectral-profile variant
    if avg_centroid_drop > 0.3 {
        if odd_even_ratio < 1.35 || spectral_slope < 1.5 {
            seeds.push(make_seed(&[(0x41, 0x00), (0x21, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
        } else {
            seeds.push(make_seed(&[(0x51, 0x00), (0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
        }
    } else if odd_even_ratio < 1.35 && spectral_slope < 1.6 {
        seeds.push(make_seed(&[(0x21, 0x00)], a_est.saturating_sub(1), d_est, (s_est + 2).min(15), r_est, pw_best1, false));
    } else {
        seeds.push(make_seed(&[(0x41, 0x00)], (a_est + 1).min(11), d_est, (s_est + 2).min(15), r_est, pw_best1, true));
    }
    seeds
}

pub fn mutate_genome(
    base_genome: &SidGenome,
    rng: &mut SmallRng,
    temperature: f64,
    multispeed: i32,
) -> SidGenome {
    mutate_genome_ex(base_genome, rng, temperature, multispeed, &SearchOptions::default())
}

pub fn generate_random_genome(
    rng: &mut SmallRng,
    seed_genome: &SidGenome,
    multispeed: i32,
    opts: &SearchOptions,
) -> SidGenome {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let max_wt_cap = (opts.max_wt_rows as usize).clamp(1, 16);
    let mut g = *seed_genome;

    let can_long_fx = if g.max_gate_sec > 0.0 {
        g.max_gate_sec >= 0.35
    } else if g.dur_rows >= 0 {
        g.dur_rows >= 6
    } else {
        true
    };

    let a = rng.random_range(0u8..=11u8);
    let d = rng.random_range(0u8..=15u8);
    let s = rng.random_range(0u8..=15u8);
    let r = rng.random_range(0u8..=15u8);
    g.ad = (a << 4) | d;
    g.sr = (s << 4) | r;

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
    let onset = onset_modes[rng.random_range(0..onset_modes.len())];
    g.gatetimer = onset.0;
    g.firstwave = onset.1;

    let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61];
    let allow_noise = ms >= 2 || (opts.allow_noise_chiff_crisp != 0 && a <= 2);
    let allow_loop = (opts.allow_wt_loop != 0 || opts.enable_wave_alternation != 0) && can_long_fx;

    let mut wt: Vec<(u8, u8)> = Vec::with_capacity(max_wt_cap);
    let mut wt_loop: i8 = -1;

    let mode = rng.random_range(0..4);
    if mode == 0 || max_wt_cap < 2 {
        let w = wave_pool[rng.random_range(0..wave_pool.len())];
        wt.push((w, 0x00));
    } else if mode == 1 && allow_loop && max_wt_cap >= 3 {
        let w1 = wave_pool[rng.random_range(0..wave_pool.len())];
        let w2 = wave_pool[rng.random_range(0..wave_pool.len())];
        if opts.enable_wave_alternation != 0 && rng.random_bool(0.45) {
            let offs = [12u8, 7, 5, 4, 3, 2];
            let off2 = offs[rng.random_range(0..offs.len())];
            let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if max_wt_cap >= 4 {
                wt.push((w1, 0x00));
                wt.push((d_t, 0x80));
                wt.push((w2, off2));
                if max_wt_cap >= 4 {
                    wt.push((d_t, 0x80));
                }
                wt_loop = 0;
            } else {
                wt.push((w1, 0x00));
                wt.push((w2, off2));
                wt_loop = 0;
            }
        } else {
            let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            wt.push((w1, 0x00));
            let loop_start = wt.len() as i8;
            wt.push((w1, 0x80));
            if max_wt_cap >= 5 {
                wt.push((d_t, 0x80));
                wt.push((w2, 0x80));
                wt.push((d_t, 0x80));
                wt_loop = loop_start;
            } else {
                wt.push((w2, 0x80));
                wt_loop = loop_start;
            }
        }
    } else {
        let att_w = if allow_noise && rng.random_bool(0.35) {
            0x81u8
        } else {
            wave_pool[rng.random_range(0..wave_pool.len())]
        };
        let att_n = if att_w == 0x81 {
            rng.random_range(0xD0u8..0xE0u8)
        } else if rng.random_bool(0.25) {
            0x0C
        } else {
            0x00
        };
        wt.push((att_w, att_n));
        let n_stages = rng.random_range(1..=((max_wt_cap - 1) / 2).max(1).min(4));
        for st_i in 0..n_stages {
            if wt.len() + 2 <= max_wt_cap && (st_i > 0 || rng.random_bool(0.65)) {
                let d_t = ((rng.random_range(1..=8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((d_t, 0x80));
            }
            if opts.enable_cmd_setad_setsr != 0 && s >= 2 && st_i + 1 == n_stages && wt.len() + 1 <= max_wt_cap && rng.random_bool(0.45) {
                let safe_max_s = safe_setsr_max_s(s);
                let s_low = rng.random_range(0..=safe_max_s);
                let r_cmd = rng.random_range(0u8..=15u8);
                wt.push((0xF6, (s_low << 4) | r_cmd));
            } else if wt.len() + 1 <= max_wt_cap {
                let w = wave_pool[rng.random_range(0..wave_pool.len())];
                wt.push((w, 0x00));
            }
        }
    }

    let final_len = wt.len().min(max_wt_cap);
    set_wt_rows_with_loop(&mut g, &wt[..final_len], wt_loop);

    g.pt_init = rng.random_range(0x0200u16..=0x08C0u16);
    if rng.random_bool(0.55) {
        g.pt_att_ticks = ((rng.random_range(2..=14) as f64 * ms_scale).round() as i32).clamp(1, 127) as u8;
        let delta = rng.random_range(-24i8..=24i8);
        g.pt_att_delta = if delta == 0 { 12 } else { delta };
    } else {
        g.pt_att_ticks = 0;
        g.pt_att_delta = 0;
    }
    if rng.random_bool(0.60) {
        g.pt_lfo_ticks = ((rng.random_range(12..=36) as f64 * ms_scale).round() as i32).clamp(2, 127) as u8;
        g.pt_lfo_speed = ((rng.random_range(3..=18) as f64 / ms_scale).round() as i32).clamp(1, 28) as u8;
    } else {
        g.pt_lfo_ticks = 0;
        g.pt_lfo_speed = 0;
    }

    if can_long_fx && rng.random_bool(0.45) {
        g.has_vib = 1;
        g.vibdelay = ((rng.random_range(8..=24) as f64 * ms_scale).round() as i32).clamp(2, 220) as u8;
        g.vib_cmp = if rng.random_bool(0.5) { 2 } else { 4 };
        g.vib_shift = rng.random_range(4u8..=6u8);
    } else {
        g.has_vib = 0;
        g.vibdelay = 0;
    }

    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, ms);
    simplify_wavetable(&mut g);
    clamp_cmd_setsr_invariant(&mut g);
    g
}

pub fn mutate_genome_ex(
    base_genome: &SidGenome,
    rng: &mut SmallRng,
    temperature: f64,
    multispeed: i32,
    opts: &SearchOptions,
) -> SidGenome {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut g = *base_genome;
    let can_long_fx = if g.max_gate_sec > 0.0 {
        g.max_gate_sec >= 0.35
    } else if g.dur_rows >= 0 {
        g.dur_rows >= 6
    } else {
        true
    };
    let can_vib = can_long_fx;

    let mut allowed = [0u8; 4];
    let mut n_allowed = 2usize;
    allowed[0] = 0;
    allowed[1] = 1;
    if genome_uses_pulse(&g) {
        allowed[n_allowed] = 2;
        n_allowed += 1;
    }
    if can_vib {
        allowed[n_allowed] = 3;
        n_allowed += 1;
    }
    let choice = allowed[rng.random_range(0..n_allowed)];
    let step_scale: i32 = if temperature >= 0.55 { 3 } else { 1 };

    if choice == 0 {
        let mut a = ((g.ad >> 4) & 0x0F) as i32;
        let mut d = (g.ad & 0x0F) as i32;
        let mut s = ((g.sr >> 4) & 0x0F) as i32;
        let mut r = (g.sr & 0x0F) as i32;
        let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
        let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
        let cur_onset = (g.gatetimer, g.firstwave);
        if temperature < 0.35 {
            let which = rng.random_range(0..5);
            let delta = if rng.random_bool(0.5) { 1 } else { -1 };
            match which {
                0 => a = (a + delta).clamp(0, 11),
                1 => d = (d + delta).clamp(0, 15),
                2 => s = (s + delta).clamp(0, 15),
                3 => r = (r + delta).clamp(0, 15),
                _ => {
                    let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                    let pick = if alt.is_empty() {
                        onset_modes[rng.random_range(0..onset_modes.len())]
                    } else {
                        alt[rng.random_range(0..alt.len())]
                    };
                    g.gatetimer = pick.0;
                    g.firstwave = pick.1;
                }
            }
        } else {
            a = (a + rng.random_range(-step_scale..=step_scale)).clamp(0, 11);
            d = (d + rng.random_range(-2..=2)).clamp(0, 15);
            s = (s + rng.random_range(-2..=2)).clamp(0, 15);
            r = (r + rng.random_range(-2..=2)).clamp(0, 15);
            if rng.random::<f64>() < 0.25 {
                let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                let pick = if alt.is_empty() {
                    onset_modes[rng.random_range(0..onset_modes.len())]
                } else {
                    alt[rng.random_range(0..alt.len())]
                };
                g.gatetimer = pick.0;
                g.firstwave = pick.1;
            }
        }
        g.ad = ((a as u8) << 4) | (d as u8);
        g.sr = ((s as u8) << 4) | (r as u8);
    } else if choice == 1 {
        let wt_len = (g.wt_len as usize).min(16);
        let mut wt: Vec<(u8, u8)> = (0..wt_len).map(|i| (g.wt_wave[i], g.wt_note[i])).collect();
        let sust_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61];
        let sust_w = sust_pool[rng.random_range(0..sust_pool.len())];
        let wave_rows: Vec<(u8, u8)> = wt.iter().copied().filter(|&(w, _)| (0x10..0xF0).contains(&w)).collect();
        let cur_off0 = if wave_rows.len() >= 2 && wave_rows[0].1 < 0x80 {
            wave_rows[0].1
        } else {
            0x00
        };
        let off0 = if cur_off0 != 0x00 && rng.random::<f64>() < 0.45 {
            cur_off0
        } else {
            0x00
        };

        let a_nib = (g.ad >> 4) & 0x0F;
        let has_noise = wt.iter().any(|&(w, _)| w == 0x81);
        let allow_rosin = has_noise || ms >= 2 || (opts.allow_noise_chiff_crisp != 0 && a_nib <= 2);
        let delay_idxs: Vec<usize> = wt
            .iter()
            .enumerate()
            .filter_map(|(i, &(w, _))| if (0x01..=0x0F).contains(&w) { Some(i) } else { None })
            .collect();
        let can_morph = can_long_fx;
        let max_wt_cap = (opts.max_wt_rows as usize).clamp(1, 16);
        let preserve_loop_flag = opts.allow_wt_loop != 0 || opts.enable_wave_alternation != 0;
        let has_ext_wt_ops = max_wt_cap > 5
            || opts.allow_wt_loop != 0
            || opts.enable_cmd_setad_setsr != 0
            || opts.enable_wave_alternation != 0;

        let sub_op: i32 = if !has_ext_wt_ops {
            rng.random_range(0i32..if can_morph { 6 } else { 4 })
        } else {
            let mut ops: Vec<i32> = if can_morph {
                vec![0, 1, 2, 3, 4, 5]
            } else {
                vec![0, 1, 2, 3]
            };
            if max_wt_cap > 5 {
                ops.push(6);
                ops.push(7);
                if wt.len() >= 4 {
                    ops.push(8);
                }
            }
            if opts.allow_wt_loop != 0 && can_long_fx {
                ops.push(9);
                ops.push(9);
            }
            if opts.enable_wave_alternation != 0 && can_long_fx {
                ops.push(10);
                ops.push(11);
            }
            if opts.enable_cmd_setad_setsr != 0 && can_long_fx {
                ops.push(12);
                ops.push(12);
            }
            ops[rng.random_range(0..ops.len())]
        };

        let mut new_wt_loop: i8 = -1;

        if sub_op == 0 {
            let mut trans_cands = vec![0x41u8, 0x51, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.random_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.random_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            wt = vec![(att_w, att_n), (sust_w, 0x00)];
        } else if sub_op == 1 {
            wt = vec![(sust_w, 0x00)];
        } else if sub_op == 2 {
            let mut trans_cands = vec![0x51u8, 0x41, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.random_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.random_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            let chiff_pool = [0x21u8, 0x41, 0x11, 0x51];
            let chiff_w = chiff_pool[rng.random_range(0..chiff_pool.len())];
            if can_morph && rng.random::<f64>() < 0.65 {
                let d_ticks = ((rng.random_range(2..9) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt = vec![(att_w, att_n), (d_ticks, 0x80), (chiff_w, 0x00), (sust_w, 0x00)];
            } else {
                wt = vec![(att_w, att_n), (chiff_w, 0x00), (sust_w, 0x00)];
            }
        } else if sub_op == 4 && !delay_idxs.is_empty() {
            let d_i = delay_idxs[rng.random_range(0..delay_idxs.len())];
            let cur_d = (wt[d_i].0 & 0x0F) as i32;
            let raw_step_pool = [-2i32, -1, 1, 2];
            let raw_step = raw_step_pool[rng.random_range(0..raw_step_pool.len())];
            let mut d_step = (raw_step as f64 * ms_scale).round() as i32;
            if d_step == 0 {
                d_step = if raw_step > 0 { 1 } else { -1 };
            }
            let new_d = (cur_d + d_step).clamp(1, 15) as u8;
            wt[d_i] = (new_d, 0x80);
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 5 && can_morph {
            let d1 = ((rng.random_range(2..7) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let d2 = ((rng.random_range(3..8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let mid_pool = [0x41u8, 0x51, 0x61];
            let mid_w = mid_pool[rng.random_range(0..mid_pool.len())];
            if rng.random::<f64>() < 0.50 {
                wt = vec![(0x11, 0x00), (d1, 0x80), (mid_w, 0x00), (d2, 0x80), (sust_w, 0x00)];
            } else {
                wt = vec![(0x11, 0x00), (d1, 0x80), (sust_w, 0x00)];
            }
        } else if sub_op == 6 {
            // Extend existing WT by inserting a stage, or build a 6-8 row multi-stage morph
            let mid_pool = [0x11u8, 0x21, 0x41, 0x51, 0x61];
            if wt.len() + 2 <= max_wt_cap && wt.len() >= 2 && rng.random_bool(0.65) {
                let d_new = ((rng.random_range(2..=8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let w_new = mid_pool[rng.random_range(0..mid_pool.len())];
                let insert_pos = rng.random_range(1..wt.len());
                wt.insert(insert_pos, (d_new, 0x80));
                wt.insert(insert_pos + 1, (w_new, 0x00));
                if preserve_loop_flag && g.wt_loop >= 0 {
                    new_wt_loop = if (insert_pos as i8) <= g.wt_loop {
                        g.wt_loop + 2
                    } else {
                        g.wt_loop
                    };
                }
            } else {
                let d1 = ((rng.random_range(1..=5) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let d2 = ((rng.random_range(2..=7) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let d3 = ((rng.random_range(3..=10) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let att_w = if allow_rosin && rng.random_bool(0.30) {
                    0x81u8
                } else {
                    mid_pool[rng.random_range(0..mid_pool.len())]
                };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { off0 };
                let m1 = mid_pool[rng.random_range(0..mid_pool.len())];
                let m2 = mid_pool[rng.random_range(0..mid_pool.len())];
                wt = vec![
                    (att_w, att_n),
                    (d1, 0x80),
                    (m1, 0x00),
                    (d2, 0x80),
                    (m2, 0x00),
                    (d3, 0x80),
                    (sust_w, 0x00),
                ];
            }
        } else if sub_op == 7 && !wt.is_empty() {
            // In-place tweak of a single row
            let idx = rng.random_range(0..wt.len());
            let (rw, rn) = wt[idx];
            if (0x01..=0x0F).contains(&rw) {
                let step = if rng.random_bool(0.5) { 1i32 } else { -1i32 };
                wt[idx] = (((rw as i32) + step).clamp(1, 15) as u8, 0x80);
            } else if (0x10..0xF0).contains(&rw) {
                let new_w = if idx == 0 && allow_rosin && rng.random_bool(0.20) {
                    0x81
                } else {
                    sust_w
                };
                let new_n = if new_w == 0x81 {
                    rng.random_range(0xD0u8..0xE0u8)
                } else {
                    rn
                };
                wt[idx] = (new_w, new_n);
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 8 && wt.len() >= 4 {
            // Trim an intermediate stage
            let rm_i = rng.random_range(1..wt.len() - 1);
            wt.remove(rm_i);
            if preserve_loop_flag && g.wt_loop >= 0 {
                let gl = g.wt_loop as usize;
                new_wt_loop = if gl == rm_i {
                    gl.min(wt.len() - 1) as i8
                } else if gl > rm_i {
                    (gl - 1) as i8
                } else {
                    g.wt_loop
                };
            }
        } else if sub_op == 9 && opts.allow_wt_loop != 0 && can_long_fx {
            // General WT loop operator: toggle, set, or shift loop target
            if g.wt_loop >= 0 && rng.random_bool(0.25) {
                new_wt_loop = -1;
            } else if wt.len() >= 2 {
                // Never place a loop start on/before 0xF5/0xF6 one-shot ADSR commands.
                let min_safe_loop = wt
                    .iter()
                    .rposition(|&(w, _)| w == 0xF5 || w == 0xF6)
                    .map_or(0, |idx| idx + 1);
                let max_l = wt.len().saturating_sub(2);
                if min_safe_loop <= max_l {
                    let l_idx = if max_l == min_safe_loop {
                        min_safe_loop
                    } else {
                        rng.random_range(min_safe_loop..=max_l)
                    };
                    for r_i in l_idx..wt.len() {
                        if (0x10..0xF0).contains(&wt[r_i].0) && wt[r_i].1 == 0x00 && r_i > 0 {
                            wt[r_i].1 = 0x80;
                        }
                    }
                    new_wt_loop = l_idx as i8;
                } else {
                    new_wt_loop = -1;
                }
            } else if max_wt_cap >= 3 {
                let w2 = sust_pool[rng.random_range(0..sust_pool.len())];
                let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt = vec![(wt[0].0, 0x00), (d_t, 0x80), (w2, 0x80), (d_t, 0x80)];
                new_wt_loop = 0;
            }
        } else if sub_op == 10 && opts.enable_wave_alternation != 0 && can_long_fx {
            // Periodic waveform alternation (pseudo-chorus / PWM shimmer)
            let pairs: [(u8, u8); 7] = [
                (0x41, 0x21),
                (0x51, 0x41),
                (0x61, 0x21),
                (0x41, 0x11),
                (0x51, 0x11),
                (0x21, 0x11),
                (0x61, 0x41),
            ];
            let (w1, w2) = pairs[rng.random_range(0..pairs.len())];
            let use_att = max_wt_cap >= 5 && rng.random_bool(0.45);
            let use_delay = if use_att {
                max_wt_cap >= 5 && rng.random_bool(0.65)
            } else {
                max_wt_cap >= 4 && rng.random_bool(0.75)
            };
            wt.clear();
            if use_att {
                let att_w = if allow_rosin && rng.random_bool(0.30) { 0x81 } else { sust_w };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { off0 };
                wt.push((att_w, att_n));
                if max_wt_cap >= 6 && rng.random_bool(0.50) {
                    let d_att = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                    wt.push((d_att, 0x80));
                }
            }
            let loop_start = wt.len() as i8;
            if use_delay && wt.len() + 4 <= max_wt_cap {
                let d_alt = ((rng.random_range(1..=3) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((w1, if loop_start == 0 { 0x00 } else { 0x80 }));
                wt.push((d_alt, 0x80));
                wt.push((w2, 0x80));
                wt.push((d_alt, 0x80));
            } else {
                wt.push((w1, if loop_start == 0 { 0x00 } else { 0x80 }));
                wt.push((w2, 0x80));
            }
            new_wt_loop = loop_start;
        } else if sub_op == 11 && opts.enable_wave_alternation != 0 && can_long_fx {
            // Note-offset alternation loop (octave/fifth/trill/arpeggio)
            let offs = [12u8, 12, 7, 7, 5, 4, 3, 2, 1];
            let off2 = offs[rng.random_range(0..offs.len())];
            let w1 = sust_pool[rng.random_range(0..sust_pool.len())];
            let w2 = if rng.random_bool(0.5) {
                w1
            } else {
                sust_pool[rng.random_range(0..sust_pool.len())]
            };
            let use_att = max_wt_cap >= 5 && rng.random_bool(0.35);
            wt.clear();
            if use_att {
                let att_w = if allow_rosin && rng.random_bool(0.25) { 0x81 } else { 0x11 };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { 0x00 };
                wt.push((att_w, att_n));
            }
            let loop_start = wt.len() as i8;
            if max_wt_cap >= wt.len() + 4 && rng.random_bool(0.70) {
                let d_arp = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((w1, 0x00));
                wt.push((d_arp, 0x80));
                wt.push((w2, off2));
                wt.push((d_arp, 0x80));
            } else if max_wt_cap >= wt.len() + 3 && rng.random_bool(0.45) {
                let off3 = offs[rng.random_range(0..offs.len())];
                wt.push((w1, 0x00));
                wt.push((w2, off2));
                wt.push((w1, off3));
            } else {
                wt.push((w1, 0x00));
                wt.push((w2, off2));
            }
            new_wt_loop = loop_start;
        } else if sub_op == 12 && opts.enable_cmd_setad_setsr != 0 && can_long_fx {
            // Mid-note SETAD (0xF5) / SETSR (0xF6, sustain-lowering ONLY)
            let s_cur = (g.sr >> 4) & 0x0F;
            let r_cur = g.sr & 0x0F;
            let a_cur = (g.ad >> 4) & 0x0F;
            let d_cur = g.ad & 0x0F;
            let sr_cmd_idx = wt.iter().position(|&(w, _)| w == 0xF6);
            let safe_max_s = safe_setsr_max_s(s_cur);
            if let Some(ci) = sr_cmd_idx {
                let new_s = rng.random_range(0..=safe_max_s);
                let new_r = if rng.random_bool(0.5) { r_cur } else { rng.random_range(0u8..=15u8) };
                wt[ci] = (0xF6, (new_s << 4) | new_r);
                if ci > 0 && (0x01..=0x0F).contains(&wt[ci - 1].0) && rng.random_bool(0.5) {
                    let step = if rng.random_bool(0.5) { 2i32 } else { -2i32 };
                    wt[ci - 1].0 = ((wt[ci - 1].0 as i32) + step).clamp(1, 15) as u8;
                }
                new_wt_loop = -1;
            } else {
                let base_w = if !wave_rows.is_empty() {
                    wave_rows[wave_rows.len() - 1].0
                } else {
                    sust_w
                };
                let d_mid = ((rng.random_range(2..=12) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let s_low = rng.random_range(0..=safe_max_s);
                let new_sr = (s_low << 4) | r_cur;
                let include_setad = max_wt_cap >= 4 && rng.random_bool(0.45);
                let new_d = rng.random_range(3u8..=13u8).max(d_cur.min(13));
                let new_ad = (a_cur << 4) | new_d;
                if wt.len() + if include_setad { 3 } else { 2 } <= max_wt_cap && wt.len() >= 1 && g.wt_loop < 0 {
                    wt.push((d_mid, 0x80));
                    if include_setad {
                        wt.push((0xF5, new_ad));
                    }
                    wt.push((0xF6, new_sr));
                } else {
                    let att_w = if !wt.is_empty() && (0x10..0xF0).contains(&wt[0].0) { wt[0].0 } else { sust_w };
                    let att_n = if !wt.is_empty() && att_w == wt[0].0 { wt[0].1 } else { 0x00 };
                    wt = if att_w != base_w && max_wt_cap >= 5 {
                        vec![(att_w, att_n), (base_w, 0x00), (d_mid, 0x80), (0xF6, new_sr)]
                    } else if include_setad && max_wt_cap >= 4 {
                        vec![(base_w, 0x00), (d_mid, 0x80), (0xF5, new_ad), (0xF6, new_sr)]
                    } else {
                        vec![(base_w, 0x00), (d_mid, 0x80), (0xF6, new_sr)]
                    };
                }
            }
        } else if wave_rows.len() >= 2 {
            for r_i in (0..wt.len()).rev() {
                if (0x10..0xF0).contains(&wt[r_i].0) {
                    wt[r_i] = (sust_w, if preserve_loop_flag && g.wt_loop >= 0 && r_i >= g.wt_loop as usize && wt[r_i].1 == 0x80 { 0x80 } else { 0x00 });
                    break;
                }
            }
            if !wt.is_empty() && (0x10..0xF0).contains(&wt[0].0) && wt[0].0 != 0x81 {
                wt[0] = (wt[0].0, off0);
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else {
            wt = vec![(sust_w, 0x00)];
        }

        let max_len = wt.len().min(max_wt_cap);
        if new_wt_loop >= 0 && (new_wt_loop as usize) >= max_len {
            new_wt_loop = -1;
        }
        set_wt_rows_with_loop(&mut g, &wt[..max_len], new_wt_loop);
    } else if choice == 2 {
        let pw_delta = if temperature >= 0.4 {
            rng.random_range(-256..=256)
        } else {
            rng.random_range(-80..=80)
        };
        g.pt_init = ((g.pt_init as i32) + pw_delta).clamp(0x0200, 0x08C0) as u16;
        if rng.random::<f64>() < 0.65 {
            let raw_astep = rng.random_range(-3..=4);
            let astep = if raw_astep != 0 {
                (raw_astep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let max_att_t = ((16.0 * ms_scale).round() as i32).max(4).min(127);
            g.pt_att_ticks = ((g.pt_att_ticks as i32) + astep).clamp(0, max_att_t) as u8;
            if g.pt_att_ticks > 0 {
                let att_step_lim = ((8.0 / ms_scale).round() as i32).max(1);
                let att_d_cap = ((28.0 / ms_scale).round() as i32).clamp(4, 28);
                let cur_d = if g.pt_att_delta != 0 {
                    g.pt_att_delta as i32
                } else {
                    let pool = [-20.0, -12.0, 12.0, 20.0];
                    let v = pool[rng.random_range(0..4)];
                    let r = (v / ms_scale).round() as i32;
                    if r == 0 { if v > 0.0 { 1 } else { -1 } } else { r }
                };
                g.pt_att_delta = (cur_d + rng.random_range(-att_step_lim..=att_step_lim)).clamp(-att_d_cap, att_d_cap) as i8;
            } else {
                g.pt_att_delta = 0;
            }
        }
        if g.pt_lfo_speed == 0 {
            if rng.random::<f64>() < 0.40 {
                g.pt_lfo_ticks = ((rng.random_range(16..32) as f64 * ms_scale).round() as i32).clamp(4, 127) as u8;
                g.pt_lfo_speed = ((rng.random_range(4..16) as f64 / ms_scale).round() as i32).clamp(1, 28) as u8;
            }
        } else if rng.random::<f64>() < 0.18 {
            g.pt_lfo_ticks = 0;
            g.pt_lfo_speed = 0;
        } else {
            let raw_lstep = rng.random_range(-6..=6);
            let lstep = if raw_lstep != 0 {
                (raw_lstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let lfo_step_lim = ((4.0 / ms_scale).round() as i32).max(1);
            let lfo_s_cap = ((28.0 / ms_scale).round() as i32).clamp(4, 28);
            let min_lt = ((4.0 * ms_scale).round() as i32).clamp(2, 64);
            let max_lt = ((44.0 * ms_scale).round() as i32).clamp(8, 127);
            g.pt_lfo_ticks = ((g.pt_lfo_ticks as i32) + lstep).clamp(min_lt, max_lt) as u8;
            g.pt_lfo_speed = ((g.pt_lfo_speed as i32) + rng.random_range(-lfo_step_lim..=lfo_step_lim)).clamp(0, lfo_s_cap) as u8;
        }
        sanitize_pulsetable(&mut g);
    } else {
        let cur_vd = g.vibdelay as i32;
        let shift_add = (ms_scale.max(1.0).log2().round() as i32).max(0);
        let c1 = (((2.0 * ms_scale).round() as i32) & 0xFE).clamp(2, 0x7E) as u8;
        let c2 = (((4.0 * ms_scale).round() as i32) & 0xFE).clamp(2, 0x7E) as u8;
        let cmp_pool: Vec<u8> = if c1 == c2 { vec![c1] } else { vec![c1.min(c2), c1.max(c2)] };
        let wide_cmp = if cmp_pool.len() > 1 { cmp_pool[1] as i32 } else { -1 };
        let s_narrow = [4 + shift_add, 5 + shift_add, 6 + shift_add];
        let s_wide = [5 + shift_add, 6 + shift_add];

        if cur_vd == 0 {
            g.vibdelay = ((rng.random_range(10..20) as f64 * ms_scale).round() as i32).clamp(2, 220) as u8;
            let v_cmp = cmp_pool[rng.random_range(0..cmp_pool.len())];
            g.vib_cmp = v_cmp;
            let sp = if v_cmp as i32 == wide_cmp {
                s_wide[rng.random_range(0..s_wide.len())]
            } else {
                s_narrow[rng.random_range(0..s_narrow.len())]
            };
            g.vib_shift = sp.min(7) as u8;
        } else if rng.random::<f64>() < 0.30 {
            g.vibdelay = 0;
        } else {
            let raw_vstep = rng.random_range(-4..=4);
            let vstep = if raw_vstep != 0 {
                (raw_vstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let min_vd = ((6.0 * ms_scale).round() as i32).clamp(2, 200);
            let max_vd = ((28.0 * ms_scale).round() as i32).clamp(8, 220);
            g.vibdelay = (cur_vd + vstep).clamp(min_vd, max_vd) as u8;
            let v_cmp = cmp_pool[rng.random_range(0..cmp_pool.len())];
            g.vib_cmp = v_cmp;
            let sp = if v_cmp as i32 == wide_cmp {
                s_wide[rng.random_range(0..s_wide.len())]
            } else {
                s_narrow[rng.random_range(0..s_narrow.len())]
            };
            g.vib_shift = sp.min(7) as u8;
        }
    }
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, ms);
    simplify_wavetable(&mut g);
    clamp_cmd_setsr_invariant(&mut g);
    g
}

pub fn eval_single_genome(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    eval_single_genome_ex(
        genome,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        brightness,
        renderer,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn eval_single_genome_ex(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
) -> f32 {
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    for s in samples {
        let (wav_c, env_peak) = renderer.synthesize_genome_ex(
            genome,
            s.midi_pitch,
            s.gate_sec as f64,
            s.velocity_dyn as f64,
            voices_mode,
            section_filter,
            true,
            aa_decimation,
        );
        cand_feats.push(compute_audio_features(
            &wav_c,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            env_peak,
        ));
        dyns.push(s.velocity_dyn);
    }
    compute_patch_loss(ref_feats, &cand_feats, genome, &dyns, brightness)
}

#[allow(clippy::too_many_arguments)]
fn eval_population_cached(
    cands: &[SidGenome],
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    new_entries: Option<&mut Vec<(GenomeCacheKey, f32)>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    use_par: bool,
) -> (SidGenome, f32) {
    let mut keys: Vec<GenomeCacheKey> = Vec::with_capacity(cands.len());
    let mut uncached: Vec<(GenomeCacheKey, SidGenome)> = Vec::new();
    let mut queued: HashSet<GenomeCacheKey> = HashSet::new();

    for &g in cands {
        let ck = genome_cache_key(&g, voices_mode, multispeed);
        if !eval_cache.contains_key(&ck) && queued.insert(ck.clone()) {
            uncached.push((ck.clone(), g));
        }
        keys.push(ck);
    }

    if !uncached.is_empty() {
        let eval_one = |(ck, g): (GenomeCacheKey, SidGenome)| {
            let v = eval_single_genome_ex(
                &g,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                brightness,
                renderer,
                aa_decimation,
            );
            (ck, v)
        };
        let evaluated: Vec<(GenomeCacheKey, f32)> = if use_par {
            uncached.into_par_iter().map(eval_one).collect()
        } else {
            uncached.into_iter().map(eval_one).collect()
        };
        if let Some(log) = new_entries {
            log.extend(evaluated.iter().cloned());
        }
        for (ck, v) in evaluated {
            eval_cache.insert(ck, v);
        }
    }

    let mut best_g = cands[0];
    let mut best_l = eval_cache[&keys[0]];
    for i in 1..cands.len() {
        let l = eval_cache[&keys[i]];
        if l < best_l {
            best_l = l;
            best_g = cands[i];
        }
    }
    (best_g, best_l)
}

#[inline]
fn record_top_candidate(
    top: &mut Vec<(f32, SidGenome)>,
    loss: f32,
    genome: SidGenome,
    cap: usize,
    voices_mode: i32,
    multispeed: i32,
) {
    let key = genome_cache_key(&genome, voices_mode, multispeed);
    if let Some(pos) = top
        .iter()
        .position(|(_, g)| genome_cache_key(g, voices_mode, multispeed) == key)
    {
        if loss < top[pos].0 {
            top[pos] = (loss, genome);
        }
    } else if top.len() < cap {
        top.push((loss, genome));
    } else if let Some((max_i, &(max_l, _))) = top
        .iter()
        .enumerate()
        .max_by(|a, b| a.1 .0.total_cmp(&b.1 .0))
    {
        if loss < max_l {
            top[max_i] = (loss, genome);
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn run_sa_restart(
    r_seed_loss: f32,
    r_seed: SidGenome,
    seed_genome: &SidGenome,
    steps_per_restart: usize,
    plateau_patience: usize,
    pop: usize,
    p_wild: f64,
    rng: &mut SmallRng,
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    mut new_entries: Option<&mut Vec<(GenomeCacheKey, f32)>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decimation: bool,
    mut top_local: Option<&mut Vec<(f32, SidGenome)>>,
) -> (f32, SidGenome) {
    let mut cur_genome = r_seed;
    let mut cur_loss = r_seed_loss;
    let mut restart_best_loss = cur_loss;
    let mut plateau_best_loss = cur_loss;
    let mut restart_best_genome = cur_genome;
    let mut no_improve = 0usize;
    if let Some(ref mut top) = top_local {
        record_top_candidate(top, cur_loss, cur_genome, 6, voices_mode, multispeed);
    }

    for step_i in 0..steps_per_restart {
        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        let (cand_genome, loss) = if pop <= 1 {
            let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                generate_random_genome(rng, seed_genome, multispeed, opts)
            } else {
                mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
            };
            let ck = genome_cache_key(&cand, voices_mode, multispeed);
            let l = if let Some(&v) = eval_cache.get(&ck) {
                v
            } else {
                let v = eval_single_genome_ex(
                    &cand,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    brightness,
                    renderer,
                    aa_decimation,
                );
                eval_cache.insert(ck.clone(), v);
                if let Some(ref mut log) = new_entries {
                    log.push((ck, v));
                }
                v
            };
            (cand, l)
        } else {
            let mut pop_cands = Vec::with_capacity(pop);
            for _ in 0..pop {
                let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                    generate_random_genome(rng, seed_genome, multispeed, opts)
                } else {
                    mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
                };
                pop_cands.push(cand);
            }
            eval_population_cached(
                &pop_cands,
                eval_cache,
                new_entries.as_deref_mut(),
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                should_use_rayon(opts.max_inner_threads),
            )
        };

        if let Some(ref mut top) = top_local {
            record_top_candidate(top, loss, cand_genome, 6, voices_mode, multispeed);
        }

        if loss < restart_best_loss {
            restart_best_loss = loss;
            restart_best_genome = cand_genome;
        }
        if loss < plateau_best_loss - 1e-4 {
            plateau_best_loss = loss;
            no_improve = 0;
        } else {
            no_improve += 1;
        }

        let diff = ((loss - cur_loss) as f64).max(0.0);
        if loss <= cur_loss || rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
            cur_genome = cand_genome;
            cur_loss = loss;
        }
        if no_improve >= plateau_patience {
            break;
        }
    }

    (restart_best_loss, restart_best_genome)
}

pub fn optimize_instrument_sa(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> (f32, f32, SidGenome) {
    optimize_instrument_sa_ex(
        samples,
        ref_feats,
        seed_genome,
        section_filter,
        iterations,
        task_seed,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        &SearchOptions::default(),
    )
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_instrument_sa_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, f32, SidGenome) {
    let (init_l, best_l, best_g, _) = optimize_instrument_sa_top_k(
        samples,
        ref_feats,
        seed_genome,
        section_filter,
        iterations,
        task_seed,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        opts,
        1,
    );
    (init_l, best_l, best_g)
}

fn genome_bytes_tiebreak(g: &SidGenome) -> &[u8] {
    unsafe {
        std::slice::from_raw_parts(
            g as *const SidGenome as *const u8,
            std::mem::size_of::<SidGenome>(),
        )
    }
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_instrument_sa_top_k(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    top_k: usize,
) -> (f32, f32, SidGenome, Vec<SidGenome>) {
    let aa_decimation = opts.enable_aa_decimation != 0;
    let collect_top_k = top_k > 1;
    let mut rng = SmallRng::seed_from_u64(task_seed);
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();

    let init_loss = eval_single_genome_ex(
        seed_genome,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        brightness,
        renderer,
        aa_decimation,
    );
    eval_cache.insert(genome_cache_key(seed_genome, voices_mode, multispeed), init_loss);

    let mut global_best_genome = *seed_genome;
    let mut global_best_loss = init_loss;

    let mut sweep_candidates = generate_coarse_sweep_candidates_ex(seed_genome, multispeed, opts);
    let base_sweep_len = sweep_candidates.len();
    if opts.wildcard_pct > 0 {
        let n_wild = ((opts.wildcard_pct as usize) * base_sweep_len + 99) / 100;
        let mut seen: HashSet<GenomeCacheKey> = sweep_candidates
            .iter()
            .map(|c| genome_cache_key(c, voices_mode, multispeed))
            .collect();
        let mut wild_rng = SmallRng::seed_from_u64(task_seed ^ 0x9E37_79B9_7F4A_7C15);
        let max_attempts = n_wild.saturating_mul(4).max(n_wild);
        let mut added = 0usize;
        for _ in 0..max_attempts {
            if added >= n_wild {
                break;
            }
            let wg = generate_random_genome(&mut wild_rng, seed_genome, multispeed, opts);
            let wk = genome_cache_key(&wg, voices_mode, multispeed);
            if seen.insert(wk) {
                sweep_candidates.push(wg);
                added += 1;
            }
        }
    }
    if opts.enable_analytical_seeds != 0 {
        let analytical = generate_analytical_seeds(seed_genome, ref_feats, multispeed);
        let mut seen: HashSet<GenomeCacheKey> = sweep_candidates
            .iter()
            .map(|c| genome_cache_key(c, voices_mode, multispeed))
            .collect();
        for ag in analytical {
            let ak = genome_cache_key(&ag, voices_mode, multispeed);
            if seen.insert(ak) {
                sweep_candidates.push(ag);
            }
        }
    }

    let use_par = should_use_rayon(opts.max_inner_threads);
    let eval_cand = |cand: &SidGenome| {
        eval_single_genome_ex(
            cand,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            brightness,
            renderer,
            aa_decimation,
        )
    };
    let sweep_losses: Vec<f32> = if use_par {
        sweep_candidates[1..].par_iter().map(eval_cand).collect()
    } else {
        sweep_candidates[1..].iter().map(eval_cand).collect()
    };

    let mut scored_seeds: Vec<(f32, usize, SidGenome)> = Vec::with_capacity(sweep_candidates.len());
    scored_seeds.push((init_loss, 0, *seed_genome));
    for (idx, (&sw_loss, &sw_cand)) in sweep_losses.iter().zip(sweep_candidates[1..].iter()).enumerate() {
        eval_cache.insert(genome_cache_key(&sw_cand, voices_mode, multispeed), sw_loss);
        scored_seeds.push((sw_loss, idx + 1, sw_cand));
        if sw_loss < global_best_loss {
            global_best_loss = sw_loss;
            global_best_genome = sw_cand;
        }
    }

    scored_seeds.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });
    let req_restarts = (opts.restarts as usize).max(1);
    let n_restarts = scored_seeds.len().min(req_restarts);

    let rem_budget = if opts.sweep_counts_in_budget == 0 {
        iterations.max(24)
    } else {
        iterations.saturating_sub(sweep_candidates.len()).max(24)
    };
    let polish_pct = (opts.polish_pct as usize).min(100);
    let polish_budget = (rem_budget * polish_pct / 100).max(12);
    let anneal_budget = rem_budget.saturating_sub(polish_budget).max(12);
    let steps_per_restart = (anneal_budget / n_restarts.max(1)).max(10);
    let plateau_patience = (steps_per_restart / 2).max(10);

    let pop = (opts.population as usize).max(1);
    let p_wild = if opts.wildcard_pct > 0 {
        (opts.wildcard_pct as f64 / 100.0) * 0.25
    } else {
        0.0
    };

    let mut cand_pool: Vec<(f32, SidGenome)> = Vec::new();
    if collect_top_k {
        for &(sl, _, sg) in scored_seeds.iter().take(top_k) {
            cand_pool.push((sl, sg));
        }
    }

    if opts.parallel_restarts != 0 {
        let base_cache = &eval_cache;
        let run_restart = |r_i: usize| {
            let (r_loss, _, r_seed) = scored_seeds[r_i];
            let mut local_cache = base_cache.clone();
            let mut new_entries = Vec::new();
            let mut r_rng = SmallRng::seed_from_u64(
                task_seed.wrapping_add(7919u64.wrapping_mul(r_i as u64)),
            );
            let mut top_local = if collect_top_k { Some(Vec::with_capacity(6)) } else { None };
            let (best_l, best_g) = run_sa_restart(
                r_loss,
                r_seed,
                seed_genome,
                steps_per_restart,
                plateau_patience,
                pop,
                p_wild,
                &mut r_rng,
                &mut local_cache,
                Some(&mut new_entries),
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                opts,
                aa_decimation,
                top_local.as_mut(),
            );
            (best_l, r_i, best_g, new_entries, top_local.unwrap_or_default())
        };
        let restart_results: Vec<(f32, usize, SidGenome, Vec<(GenomeCacheKey, f32)>, Vec<(f32, SidGenome)>)> =
            if use_par {
                (0..n_restarts).into_par_iter().map(run_restart).collect()
            } else {
                (0..n_restarts).map(run_restart).collect()
            };

        // Merge deterministically by (loss, restart index)
        for (best_l, _r_i, best_g, new_entries, top_local) in restart_results {
            for (ck, v) in new_entries {
                eval_cache.insert(ck, v);
            }
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                cand_pool.extend(top_local);
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }
    } else {
        for r_i in 0..n_restarts {
            let (r_loss, _, r_seed) = scored_seeds[r_i];
            let mut top_local = if collect_top_k { Some(Vec::with_capacity(6)) } else { None };
            let (best_l, best_g) = run_sa_restart(
                r_loss,
                r_seed,
                seed_genome,
                steps_per_restart,
                plateau_patience,
                pop,
                p_wild,
                &mut rng,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                opts,
                aa_decimation,
                top_local.as_mut(),
            );
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                if let Some(tl) = top_local {
                    cand_pool.extend(tl);
                }
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }
    }

    let mut polish_rng = if opts.parallel_restarts != 0 {
        SmallRng::seed_from_u64(task_seed ^ 0xD1B5_4A32_D192_ED03)
    } else {
        rng
    };

    let mut no_improve_polish = 0usize;
    for _ in 0..polish_budget {
        let (cand_genome, loss) = if pop <= 1 {
            let cand = mutate_genome_ex(&global_best_genome, &mut polish_rng, 0.20, multispeed, opts);
            let ck = genome_cache_key(&cand, voices_mode, multispeed);
            let l = if let Some(&v) = eval_cache.get(&ck) {
                v
            } else {
                let v = eval_single_genome_ex(
                    &cand,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    brightness,
                    renderer,
                    aa_decimation,
                );
                eval_cache.insert(ck, v);
                v
            };
            (cand, l)
        } else {
            let mut pop_cands = Vec::with_capacity(pop);
            for _ in 0..pop {
                pop_cands.push(mutate_genome_ex(
                    &global_best_genome,
                    &mut polish_rng,
                    0.20,
                    multispeed,
                    opts,
                ));
            }
            eval_population_cached(
                &pop_cands,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                use_par,
            )
        };
        if collect_top_k {
            cand_pool.push((loss, cand_genome));
        }
        if loss < global_best_loss {
            global_best_loss = loss;
            global_best_genome = cand_genome;
            no_improve_polish = 0;
        } else {
            no_improve_polish += 1;
        }
        if no_improve_polish >= 14 {
            break;
        }
    }

    if opts.enable_coord_polish != 0 {
        let (coord_l, coord_g) = coordinate_descent_polish(
            global_best_genome,
            global_best_loss,
            &mut eval_cache,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            aa_decimation,
        );
        if coord_l < global_best_loss {
            global_best_loss = coord_l;
            global_best_genome = coord_g;
        }
    }

    if !collect_top_k {
        return (init_loss, global_best_loss, global_best_genome, Vec::new());
    }

    cand_pool.sort_by(|a, b| {
        a.0.total_cmp(&b.0)
            .then_with(|| genome_bytes_tiebreak(&a.1).cmp(genome_bytes_tiebreak(&b.1)))
    });
    let mut top_unique = Vec::with_capacity(top_k);
    let mut seen_top: HashSet<GenomeCacheKey> = HashSet::new();
    // Always include the final winner first
    if seen_top.insert(genome_cache_key(&global_best_genome, voices_mode, multispeed)) {
        top_unique.push(global_best_genome);
    }
    for (_, g) in cand_pool {
        if top_unique.len() >= top_k {
            break;
        }
        let k = genome_cache_key(&g, voices_mode, multispeed);
        if seen_top.insert(k) {
            top_unique.push(g);
        }
    }

    (init_loss, global_best_loss, global_best_genome, top_unique)
}

#[allow(clippy::too_many_arguments)]
fn coordinate_descent_polish(
    init_genome: SidGenome,
    init_loss: f32,
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decimation: bool,
) -> (f32, SidGenome) {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut best = init_genome;
    let mut best_loss = init_loss;

    let mut eval_axis = |cands: Vec<SidGenome>, cur_best: &mut SidGenome, cur_loss: &mut f32| -> bool {
        if cands.is_empty() {
            return false;
        }
        let (cg, cl) = eval_population_cached(
            &cands,
            eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            should_use_rayon(opts.max_inner_threads),
        );
        if cl < *cur_loss {
            *cur_loss = cl;
            *cur_best = cg;
            true
        } else {
            false
        }
    };

    let finalize_adsr = |c: &mut SidGenome| {
        enforce_nohr_noise_invariant(c, ms);
        clamp_cmd_setsr_invariant(c);
    };

    // Pass 1 & 2 over ADSR nibbles + onset mode (early exit if no improvement)
    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
    for _pass in 0..2 {
        let mut improved = false;

        // 1. Attack A (0..=11)
        let a_cands: Vec<SidGenome> = (0u8..=11u8)
            .map(|a| {
                let mut c = best;
                c.ad = (a << 4) | (c.ad & 0x0F);
                finalize_adsr(&mut c);
                c
            })
            .collect();
        improved |= eval_axis(a_cands, &mut best, &mut best_loss);

        // 2. Decay D (0..=15)
        let d_cands: Vec<SidGenome> = (0u8..=15u8)
            .map(|d| {
                let mut c = best;
                c.ad = (c.ad & 0xF0) | d;
                finalize_adsr(&mut c);
                c
            })
            .collect();
        improved |= eval_axis(d_cands, &mut best, &mut best_loss);

        // 3. Sustain S (0..=15)
        let s_cands: Vec<SidGenome> = (0u8..=15u8)
            .map(|s| {
                let mut c = best;
                c.sr = (s << 4) | (c.sr & 0x0F);
                finalize_adsr(&mut c);
                c
            })
            .collect();
        improved |= eval_axis(s_cands, &mut best, &mut best_loss);

        // 4. Release R (0..=15)
        let r_cands: Vec<SidGenome> = (0u8..=15u8)
            .map(|r| {
                let mut c = best;
                c.sr = (c.sr & 0xF0) | r;
                finalize_adsr(&mut c);
                c
            })
            .collect();
        improved |= eval_axis(r_cands, &mut best, &mut best_loss);

        // 5. Onset mode
        let o_cands: Vec<SidGenome> = onset_modes
            .iter()
            .map(|&(gt, fw)| {
                let mut c = best;
                c.gatetimer = gt;
                c.firstwave = fw;
                finalize_adsr(&mut c);
                c
            })
            .collect();
        improved |= eval_axis(o_cands, &mut best, &mut best_loss);

        if !improved {
            break;
        }
    }

    // Continuous PW / LFO / Vibrato polish
    if genome_uses_pulse(&best) {
        for step in [128i32, 32, 8] {
            let pw_cands: Vec<SidGenome> = [-3i32, -2, -1, 1, 2, 3]
                .iter()
                .map(|&k| {
                    let mut c = best;
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0180, 0x08C0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_axis(pw_cands, &mut best, &mut best_loss);
        }

        let cur_ls = best.pt_lfo_speed as i32;
        let default_lt = ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8;
        let lfo_s_vals = [0i32, cur_ls - 8, cur_ls - 4, cur_ls - 2, cur_ls - 1, cur_ls + 1, cur_ls + 2, cur_ls + 4, cur_ls + 8];
        let lfo_s_cands: Vec<SidGenome> = lfo_s_vals
            .iter()
            .map(|&v| {
                let mut c = best;
                let s_new = v.clamp(0, 28) as u8;
                c.pt_lfo_speed = s_new;
                if s_new > 0 && c.pt_lfo_ticks < 2 {
                    c.pt_lfo_ticks = default_lt;
                }
                sanitize_pulsetable(&mut c);
                c
            })
            .collect();
        eval_axis(lfo_s_cands, &mut best, &mut best_loss);

        if best.pt_lfo_speed > 0 {
            let cur_lt = best.pt_lfo_ticks as i32;
            let lfo_t_cands: Vec<SidGenome> = [-16i32, -8, -4, -2, 2, 4, 8, 16]
                .iter()
                .map(|&d| {
                    let mut c = best;
                    c.pt_lfo_ticks = (cur_lt + d).clamp(2, 127) as u8;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_axis(lfo_t_cands, &mut best, &mut best_loss);
        }

        if best.pt_att_ticks > 0 {
            let cur_at = best.pt_att_ticks as i32;
            let att_t_vals = [0i32, cur_at - 8, cur_at - 4, cur_at - 2, cur_at - 1, cur_at + 1, cur_at + 2, cur_at + 4, cur_at + 8];
            let att_t_cands: Vec<SidGenome> = att_t_vals
                .iter()
                .map(|&v| {
                    let mut c = best;
                    c.pt_att_ticks = v.clamp(0, 127) as u8;
                    if c.pt_att_ticks == 0 {
                        c.pt_att_delta = 0;
                    }
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_axis(att_t_cands, &mut best, &mut best_loss);

            if best.pt_att_ticks > 0 {
                let cur_ad = best.pt_att_delta as i32;
                let att_d_cands: Vec<SidGenome> = [-12i32, -8, -4, -2, 2, 4, 8, 12]
                    .iter()
                    .map(|&d| {
                        let mut c = best;
                        c.pt_att_delta = (cur_ad + d).clamp(-32, 32) as i8;
                        sanitize_pulsetable(&mut c);
                        c
                    })
                    .collect();
                eval_axis(att_d_cands, &mut best, &mut best_loss);
            }
        }
    }

    if best.vibdelay > 0 || best.has_vib != 0 {
        let cur_vd = best.vibdelay as i32;
        let mut vd_cands = Vec::with_capacity(7);
        {
            let mut c_off = best;
            c_off.has_vib = 0;
            c_off.vibdelay = 0;
            vd_cands.push(c_off);
        }
        for &d in &[-8i32, -4, -2, 2, 4, 8] {
            let mut c = best;
            c.has_vib = 1;
            c.vibdelay = (cur_vd + d).clamp(1, 220) as u8;
            vd_cands.push(c);
        }
        eval_axis(vd_cands, &mut best, &mut best_loss);

        if best.vibdelay > 0 || best.has_vib != 0 {
            let vs_cands: Vec<SidGenome> = (2u8..=7u8)
                .map(|sh| {
                    let mut c = best;
                    c.vib_shift = sh;
                    c
                })
                .collect();
            eval_axis(vs_cands, &mut best, &mut best_loss);

            let vc_cands: Vec<SidGenome> = [2u8, 4, 6, 8]
                .iter()
                .map(|&cmp| {
                    let mut c = best;
                    c.vib_cmp = cmp;
                    c
                })
                .collect();
            eval_axis(vc_cands, &mut best, &mut best_loss);
        }
    }

    (best_loss, best)
}

/// Focused 1-pass coordinate-descent polish at full rate (48 kHz) over base waveform `wt_w0`,
/// `ad`, `sr`, and `pt_init` [64, 16, 4].
#[allow(clippy::too_many_arguments)]
pub fn focused_48k_coord_polish(
    init_genome: SidGenome,
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome) {
    let ms = multispeed.max(0);
    let aa_decimation = opts.enable_aa_decimation != 0;
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    eval_cache.insert(genome_cache_key(&init_genome, voices_mode, multispeed), init_loss);
    let mut best = init_genome;
    let mut best_loss = init_loss;

    let mut eval_axis = |cands: Vec<SidGenome>, cur_best: &mut SidGenome, cur_loss: &mut f32| -> bool {
        if cands.is_empty() {
            return false;
        }
        let (cg, cl) = eval_population_cached(
            &cands,
            &mut eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            should_use_rayon(opts.max_inner_threads),
        );
        if cl < *cur_loss {
            *cur_loss = cl;
            *cur_best = cg;
            true
        } else {
            false
        }
    };

    let finalize_adsr = |c: &mut SidGenome| {
        enforce_nohr_noise_invariant(c, ms);
        clamp_cmd_setsr_invariant(c);
    };

    // 1. Base / single-row waveform (wt_w0)
    let wt_len = (best.wt_len as usize).min(16);
    let base_idx = if wt_len <= 1 {
        Some(0usize)
    } else {
        (0..wt_len).rfind(|&i| (0x10..0xF0).contains(&best.wt_wave[i]))
    };
    if let Some(bi) = base_idx {
        let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61];
        let w_cands: Vec<SidGenome> = wave_pool
            .iter()
            .map(|&w| {
                let mut c = best;
                if c.wt_len == 0 {
                    c.wt_len = 1;
                    c.wt_loop = -1;
                    c.wt_note[0] = 0x00;
                }
                c.wt_wave[bi] = w;
                sanitize_pulsetable(&mut c);
                finalize_adsr(&mut c);
                c
            })
            .collect();
        eval_axis(w_cands, &mut best, &mut best_loss);
    }

    // 2. Attack A (0..=11) & Decay D (0..=15)
    let a_cands: Vec<SidGenome> = (0u8..=11u8)
        .map(|a| {
            let mut c = best;
            c.ad = (a << 4) | (c.ad & 0x0F);
            finalize_adsr(&mut c);
            c
        })
        .collect();
    eval_axis(a_cands, &mut best, &mut best_loss);

    let d_cands: Vec<SidGenome> = (0u8..=15u8)
        .map(|d| {
            let mut c = best;
            c.ad = (c.ad & 0xF0) | d;
            finalize_adsr(&mut c);
            c
        })
        .collect();
    eval_axis(d_cands, &mut best, &mut best_loss);

    // 3. Sustain S (0..=15) & Release R (0..=15)
    let s_cands: Vec<SidGenome> = (0u8..=15u8)
        .map(|s| {
            let mut c = best;
            c.sr = (s << 4) | (c.sr & 0x0F);
            finalize_adsr(&mut c);
            c
        })
        .collect();
    eval_axis(s_cands, &mut best, &mut best_loss);

    let r_cands: Vec<SidGenome> = (0u8..=15u8)
        .map(|r| {
            let mut c = best;
            c.sr = (c.sr & 0xF0) | r;
            finalize_adsr(&mut c);
            c
        })
        .collect();
    eval_axis(r_cands, &mut best, &mut best_loss);

    // 4. Pulse width pt_init (coarse-to-fine 64 / 16 / 4)
    if genome_uses_pulse(&best) {
        for step in [64i32, 16, 4] {
            let pw_cands: Vec<SidGenome> = [-3i32, -2, -1, 1, 2, 3]
                .iter()
                .map(|&k| {
                    let mut c = best;
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0180, 0x08C0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_axis(pw_cands, &mut best, &mut best_loss);
        }
    }

    (best_loss, best)
}


pub fn eval_filter_grid_parallel(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    genomes: &[SidGenome],
    filters: &[FilterSpec],
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    eval_filter_grid_ex(
        samples,
        ref_feats,
        genomes,
        filters,
        voices_mode,
        brightness,
        renderer,
        false,
        0,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn eval_filter_grid_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    genomes: &[SidGenome],
    filters: &[FilterSpec],
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    max_inner_threads: u8,
) -> Vec<f32> {
    if samples.is_empty() || genomes.is_empty() || filters.is_empty() {
        return vec![0.0; filters.len()];
    }

    let dry_cache: Vec<(Vec<f32>, usize, bool, f32, &SidGenome)> = samples
        .iter()
        .enumerate()
        .map(|(i, s)| {
            let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[i] };
            let (dry, n_frames, has_t0, env_peak) = renderer.synthesize_prefilter_dry_ex(
                g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                voices_mode,
                true,
                aa_decimation,
            );
            (dry, n_frames, has_t0, env_peak, g)
        })
        .collect();

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let eval_filter = |fspec: &FilterSpec| {
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (i, s) in samples.iter().enumerate() {
            let (ref dry, n_frames, has_t0, env_peak, g) = dry_cache[i];
            let wav = renderer.apply_filter_to_dry_ex(
                dry,
                n_frames,
                has_t0,
                Some(fspec),
                g.role_ch,
                true,
                aa_decimation,
            );
            cand_feats.push(compute_audio_features(
                &wav,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                env_peak,
            ));
        }
        compute_patch_loss(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness)
    };
    if should_use_rayon(max_inner_threads) {
        filters.par_iter().map(eval_filter).collect()
    } else {
        filters.iter().map(eval_filter).collect()
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct InstrumentVariantsResult {
    pub has_filtered_1v: u8,
    pub has_2v: u8,
    pub has_3v: u8,
    pub _pad0: u8,
    pub dry_1v_loss: f32,
    pub filtered_1v_genome: SidGenome,
    pub filtered_1v_filter: FilterSpec,
    pub filtered_1v_loss: f32,
    pub v2_genome: SidGenome,
    pub v2_filter: FilterSpec,
    pub v2_loss: f32,
    pub v2_is_ringmod: u8,
    pub _pad1: [u8; 3],
    pub v3_genome: SidGenome,
    pub v3_filter: FilterSpec,
    pub v3_loss: f32,
}

fn build_preferred_filter_grid() -> Vec<FilterSpec> {
    let mut grid = Vec::with_capacity(48);
    // 1. Static LP across cutoffs and resonances
    for &cut in &[0x24u8, 0x3C, 0x54, 0x70, 0x90, 0xB4] {
        for &res in &[1u8, 3, 6] {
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
    // 2. Dynamic LP attack-decay filter envelopes (ideal for Piano/Pluck/Brass)
    for &start_cut in &[0x88u8, 0xB8, 0xE0] {
        for &ticks in &[8u8, 14] {
            for &step in &[-4i8, -8, -12] {
                grid.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: 0x90,
                    filt_cutoff: 0x24,
                    filt_res: 2,
                    filt_voice_mask: 0x07,
                    filt_env_start: start_cut,
                    filt_env_ticks: ticks,
                    filt_env_step: step,
                    ..FilterSpec::default()
                });
            }
        }
    }
    // 3. Bandpass & Highpass variants
    for &cut in &[0x48u8, 0x70, 0x98] {
        for &res in &[2u8, 5] {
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
    for &cut in &[0x20u8, 0x38] {
        for &res in &[1u8, 3] {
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
    grid
}

fn polish_filtered_pair(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_l: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome, FilterSpec) {
    let aa_decim = opts.enable_aa_decimation != 0;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let mut best_g = init_g;
    let mut best_f = init_f;
    let mut best_l = init_l;

    let eval_f_cands = |f_cands: Vec<FilterSpec>, cur_g: &SidGenome, cur_f: &mut FilterSpec, cur_l: &mut f32| {
        if f_cands.is_empty() {
            return;
        }
        let losses = eval_filter_grid_ex(
            samples,
            ref_feats,
            std::slice::from_ref(cur_g),
            &f_cands,
            voices_mode,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
        );
        for (fl, fspec) in losses.into_iter().zip(f_cands.into_iter()) {
            if fl < *cur_l {
                *cur_l = fl;
                *cur_f = fspec;
            }
        }
    };

    if best_f.filt_enabled != 0 {
        for step in [16i32, 8, 4, 2] {
            let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut f = best_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                    f
                })
                .collect();
            eval_f_cands(cut_cands, &best_g, &mut best_f, &mut best_l);
        }
        let res_cands: Vec<FilterSpec> = (0u8..=7u8)
            .map(|r| {
                let mut f = best_f;
                f.filt_res = r;
                f
            })
            .collect();
        eval_f_cands(res_cands, &best_g, &mut best_f, &mut best_l);

        if best_f.filt_env_ticks > 0 {
            let mut env_cands = Vec::new();
            for ds in [-24i32, -12, 12, 24] {
                let mut f = best_f;
                f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x40, 0xF8) as u8;
                env_cands.push(f);
            }
            for step in [-3i8, -5, -8, -11, -14] {
                let mut f = best_f;
                f.filt_env_step = step;
                env_cands.push(f);
            }
            eval_f_cands(env_cands, &best_g, &mut best_f, &mut best_l);
        }
    }

    let ms = multispeed.max(0);
    let eval_g_cands = |g_cands: Vec<SidGenome>, cur_f: &FilterSpec, cur_g: &mut SidGenome, cur_l: &mut f32| {
        if g_cands.is_empty() {
            return;
        }
        let f_opt = if cur_f.filt_enabled != 0 { Some(cur_f) } else { None };
        let run_one = |cg: &SidGenome| {
            eval_single_genome_ex(cg, samples, ref_feats, f_opt, voices_mode, brightness, renderer, aa_decim)
        };
        let losses: Vec<f32> = if use_par {
            g_cands.par_iter().map(run_one).collect()
        } else {
            g_cands.iter().map(run_one).collect()
        };
        for (gl, gcand) in losses.into_iter().zip(g_cands.into_iter()) {
            if gl < *cur_l {
                *cur_l = gl;
                *cur_g = gcand;
            }
        }
    };

    let mut ad_cands = Vec::new();
    let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
    let base_d = (best_g.ad & 0x0F) as i32;
    let base_s = ((best_g.sr >> 4) & 0x0F) as i32;
    let base_r = (best_g.sr & 0x0F) as i32;
    for da in -2i32..=2 {
        for dd in -2i32..=2 {
            if da == 0 && dd == 0 {
                continue;
            }
            let mut c = best_g;
            c.ad = (((base_a + da).clamp(0, 11) as u8) << 4) | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut c, ms);
            clamp_cmd_setsr_invariant(&mut c);
            ad_cands.push(c);
        }
    }
    for ds in -2i32..=2 {
        if ds == 0 {
            continue;
        }
        let mut c = best_g;
        c.sr = (((base_s + ds).clamp(0, 15) as u8) << 4) | (base_r as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        ad_cands.push(c);
    }
    eval_g_cands(ad_cands, &best_f, &mut best_g, &mut best_l);

    // Refine Release R as well (important for ringing bells/plucks and clean note-offs)
    let cur_s = best_g.sr & 0xF0;
    let cur_r = (best_g.sr & 0x0F) as i32;
    let mut r_cands = Vec::new();
    for dr in -2i32..=2 {
        if dr == 0 {
            continue;
        }
        let mut c = best_g;
        c.sr = cur_s | ((cur_r + dr).clamp(0, 15) as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        r_cands.push(c);
    }
    eval_g_cands(r_cands, &best_f, &mut best_g, &mut best_l);

    if (best_g.wt_wave[0] & 0x06) != 0 && best_g.wt_len == 1 {
        let mut rm_cands = Vec::new();
        for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
            let mut c = best_g;
            c.ring_mod_ratio = (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
            rm_cands.push(c);
        }
        for &n_off in &[0x00u8, 0x0C] {
            if n_off != best_g.wt_note[0] {
                let mut c = best_g;
                c.wt_note[0] = n_off;
                rm_cands.push(c);
            }
        }
        eval_g_cands(rm_cands, &best_f, &mut best_g, &mut best_l);
    }

    if genome_uses_pulse(&best_g) {
        for step in [96i32, 32] {
            let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut c = best_g;
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0180, 0x08C0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_g_cands(pw_cands, &best_f, &mut best_g, &mut best_l);
        }
    }

    (best_l, best_g, best_f)
}

#[allow(clippy::too_many_arguments)]
pub fn refine_instrument_variants_ex(
    dry_winner: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> InstrumentVariantsResult {
    let aa_decim = opts.enable_aa_decimation != 0;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);

    let dry_1v_loss = eval_single_genome_ex(
        dry_winner, samples, ref_feats, None, 1, brightness, renderer, aa_decim,
    );

    let mut res = InstrumentVariantsResult {
        dry_1v_loss,
        filtered_1v_genome: *dry_winner,
        filtered_1v_loss: dry_1v_loss,
        v2_genome: *dry_winner,
        v2_loss: dry_1v_loss,
        v3_genome: *dry_winner,
        v3_loss: dry_1v_loss,
        ..InstrumentVariantsResult::default()
    };

    // --- Phase 4a: Per-Instrument Preferred Filter Co-Tuning ---
    let mut filter_bases: Vec<SidGenome> = vec![*dry_winner];
    let mut seen_bases: HashSet<GenomeCacheKey> =
        HashSet::from([genome_cache_key(dry_winner, 1, multispeed)]);
    for w in [0x21u8, 0x41, 0x61] {
        let mut cg = *dry_winner;
        cg.role_ch = 0;
        cg.firstwave = 0xFF;
        set_wt_rows_with_loop(&mut cg, &[(w, 0x00)], -1);
        sanitize_pulsetable(&mut cg);
        enforce_nohr_noise_invariant(&mut cg, ms);
        clamp_cmd_setsr_invariant(&mut cg);
        if seen_bases.insert(genome_cache_key(&cg, 1, multispeed)) {
            filter_bases.push(cg);
        }
    }

    let grid = build_preferred_filter_grid();
    let mut best_fg = *dry_winner;
    let mut best_ff = FilterSpec::default();
    let mut best_fl = dry_1v_loss;
    let mut best_lp_fg = *dry_winner;
    let mut best_lp_ff = FilterSpec::default();
    let mut best_lp_fl = f32::INFINITY;

    for bg in &filter_bases {
        let losses = eval_filter_grid_ex(
            samples,
            ref_feats,
            std::slice::from_ref(bg),
            &grid,
            1,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
        );
        for (fl, &fspec) in losses.into_iter().zip(grid.iter()) {
            if fl < best_fl {
                best_fl = fl;
                best_fg = *bg;
                best_ff = fspec;
            }
            if fl < best_lp_fl {
                best_lp_fl = fl;
                best_lp_fg = *bg;
                best_lp_ff = fspec;
            }
        }
    }

    if best_ff.filt_enabled != 0 {
        let (pl, pg, pf) = polish_filtered_pair(
            best_fg, best_ff, best_fl, samples, ref_feats, 1, multispeed, brightness, renderer, opts,
        );
        best_fl = pl;
        best_fg = pg;
        best_ff = pf;
    }
    if best_ff.filt_enabled != 0 && best_fl <= dry_1v_loss - 0.015 {
        res.has_filtered_1v = 1;
        res.filtered_1v_genome = best_fg;
        res.filtered_1v_filter = best_ff;
        res.filtered_1v_loss = best_fl;
    }

    let best_1v_loss = if res.has_filtered_1v != 0 {
        res.filtered_1v_loss
    } else {
        dry_1v_loss
    };

    // --- Phase 4b: 2-Voice Variants (Track A: Ringmod/Sync, Track B: Detuned Ensemble) ---
    // Track A: Metallic Ringmod / Hard-Sync (carrier + Voice-3 modulator -> voices_mode = 1 in sid_model)
    // Screen clean 1-row carriers (no inherited dry WT cutoffs!) across 0x00 and +12 (0x0C) note offsets
    // and both dry_winner's ADSR and clean bell/percussion decaying ADSR profiles.
    let rm_ratios: [f32; 12] = [
        2.0f32.powf(5.0 / 12.0),
        2.0f32.powf(6.0 / 12.0),
        2.0f32.powf(7.0 / 12.0),
        2.0f32.powf(10.0 / 12.0),
        2.0f32.powf(11.0 / 12.0),
        2.0,
        2.0f32.powf(14.0 / 12.0),
        2.0f32.powf(17.0 / 12.0),
        2.0f32.powf(19.0 / 12.0),
        1.4142135,
        1.5874011,
        2.756,
    ];
    let dry_env = (dry_winner.ad, dry_winner.sr);
    let mut rm_envs: Vec<(u8, u8)> = vec![dry_env];
    for &env in &[(0x0Au8, 0x2Au8), (0x09u8, 0x09u8)] {
        if env != dry_env {
            rm_envs.push(env);
        }
    }
    let mut rm_screen: Vec<SidGenome> = Vec::with_capacity(rm_ratios.len() * 4 * rm_envs.len());
    for &(ad_v, sr_v) in &rm_envs {
        for &w in &[0x15u8, 0x13u8, 0x17u8] {
            for &wt_n in &[0x00u8, 0x0Cu8] {
                for &ratio in &rm_ratios {
                    let mut g_rm = SidGenome::default();
                    g_rm.ad = ad_v;
                    g_rm.sr = sr_v;
                    g_rm.gatetimer = dry_winner.gatetimer;
                    g_rm.firstwave = 0xFF;
                    g_rm.pt_init = dry_winner.pt_init.clamp(0x0180, 0x08C0);
                    g_rm.ring_mod_ratio = ratio;
                    set_wt_rows_with_loop(&mut g_rm, &[(w, wt_n)], -1);
                    enforce_nohr_noise_invariant(&mut g_rm, ms);
                    clamp_cmd_setsr_invariant(&mut g_rm);
                    rm_screen.push(g_rm);
                }
            }
        }
    }
    let eval_rm_one = |(g_c, f_c): &(SidGenome, FilterSpec)| {
        let f_opt = if f_c.filt_enabled != 0 { Some(f_c) } else { None };
        eval_single_genome_ex(g_c, samples, ref_feats, f_opt, 1, brightness, renderer, aa_decim)
    };
    let screen_losses: Vec<f32> = if use_par {
        rm_screen
            .par_iter()
            .map(|g_c| eval_single_genome_ex(g_c, samples, ref_feats, None, 1, brightness, renderer, aa_decim))
            .collect()
    } else {
        rm_screen
            .iter()
            .map(|g_c| eval_single_genome_ex(g_c, samples, ref_feats, None, 1, brightness, renderer, aa_decim))
            .collect()
    };
    let mut ranked_rm: Vec<(f32, SidGenome)> = screen_losses
        .into_iter()
        .zip(rm_screen.into_iter())
        .collect();
    ranked_rm.sort_by(|a, b| a.0.total_cmp(&b.0));

    let mut rm_refined_cands: Vec<(SidGenome, FilterSpec)> = Vec::new();
    let opt_filt = if best_lp_ff.filt_enabled != 0 {
        vec![FilterSpec::default(), best_lp_ff]
    } else {
        vec![FilterSpec::default()]
    };
    let expand_envs: [(u8, u8); 4] = [(dry_winner.ad, dry_winner.sr), (0x09, 0x09), (0x0A, 0x2A), (0x0B, 0x4B)];
    for &(_, top_rm) in ranked_rm.iter().take(2) {
        for &w in &[0x15u8, 0x55u8, 0x13u8, 0x53u8, 0x17u8, 0x57u8] {
            for &(ad_e, sr_e) in &expand_envs {
                for &fs in &opt_filt {
                    let mut c = top_rm;
                    c.ad = ad_e;
                    c.sr = sr_e;
                    c.wt_wave[0] = w;
                    sanitize_pulsetable(&mut c);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    rm_refined_cands.push((c, fs));
                }
            }
        }
    }
    let rm_ref_losses: Vec<f32> = if use_par {
        rm_refined_cands.par_iter().map(eval_rm_one).collect()
    } else {
        rm_refined_cands.iter().map(eval_rm_one).collect()
    };
    let mut best_rm_l = f32::INFINITY;
    let mut best_rm_g = *dry_winner;
    let mut best_rm_f = FilterSpec::default();
    for (rl, (rg, rf)) in rm_ref_losses.into_iter().zip(rm_refined_cands.into_iter()) {
        if rl < best_rm_l {
            best_rm_l = rl;
            best_rm_g = rg;
            best_rm_f = rf;
        }
    }
    if best_rm_l < f32::INFINITY {
        let (pl, pg, pf) = polish_filtered_pair(
            best_rm_g, best_rm_f, best_rm_l, samples, ref_feats, 1, multispeed, brightness, renderer, opts,
        );
        best_rm_l = pl;
        best_rm_g = pg;
        best_rm_f = pf;
    }

    // Track B: 2-Voice Detuned Ensemble (`voices_mode = 2`)
    let mut ens2_seeds: Vec<(SidGenome, FilterSpec)> = vec![(*dry_winner, FilterSpec::default())];
    if best_lp_ff.filt_enabled != 0 {
        ens2_seeds.push((best_lp_fg, best_lp_ff));
    }
    if res.has_filtered_1v != 0 {
        ens2_seeds.push((res.filtered_1v_genome, res.filtered_1v_filter));
    }
    let eval_v2_one = |(g_c, f_c): &(SidGenome, FilterSpec)| {
        let f_opt = if f_c.filt_enabled != 0 { Some(f_c) } else { None };
        eval_single_genome_ex(g_c, samples, ref_feats, f_opt, 2, brightness, renderer, aa_decim)
    };
    let ens2_losses: Vec<f32> = if use_par {
        ens2_seeds.par_iter().map(eval_v2_one).collect()
    } else {
        ens2_seeds.iter().map(eval_v2_one).collect()
    };
    let mut best_ens2_l = f32::INFINITY;
    let mut best_ens2_g = *dry_winner;
    let mut best_ens2_f = FilterSpec::default();
    for (el, (eg, ef)) in ens2_losses.into_iter().zip(ens2_seeds.into_iter()) {
        if el < best_ens2_l {
            best_ens2_l = el;
            best_ens2_g = eg;
            best_ens2_f = ef;
        }
    }
    if best_ens2_l < f32::INFINITY {
        let (pl, pg, pf) = polish_filtered_pair(
            best_ens2_g, best_ens2_f, best_ens2_l, samples, ref_feats, 2, multispeed, brightness, renderer, opts,
        );
        best_ens2_l = pl;
        best_ens2_g = pg;
        best_ens2_f = pf;
    }

    let (win2_l, win2_g, win2_f, win2_rm) = if best_rm_l <= best_ens2_l {
        (best_rm_l, best_rm_g, best_rm_f, 1u8)
    } else {
        (best_ens2_l, best_ens2_g, best_ens2_f, 0u8)
    };
    if win2_l <= best_1v_loss - 0.020 {
        res.has_2v = 1;
        res.v2_loss = win2_l;
        res.v2_genome = win2_g;
        res.v2_filter = win2_f;
        res.v2_is_ringmod = win2_rm;
    }

    // --- Phase 4b: 3-Voice Ensemble (`voices_mode = 3`) ---
    let mut ens3_seeds: Vec<(SidGenome, FilterSpec)> = vec![(*dry_winner, FilterSpec::default())];
    if res.has_filtered_1v != 0 {
        ens3_seeds.push((res.filtered_1v_genome, res.filtered_1v_filter));
    } else if best_lp_ff.filt_enabled != 0 {
        ens3_seeds.push((best_lp_fg, best_lp_ff));
    }
    if res.has_2v != 0 && res.v2_is_ringmod == 0 {
        ens3_seeds.push((res.v2_genome, res.v2_filter));
    }
    let eval_v3_one = |(g_c, f_c): &(SidGenome, FilterSpec)| {
        let f_opt = if f_c.filt_enabled != 0 { Some(f_c) } else { None };
        eval_single_genome_ex(g_c, samples, ref_feats, f_opt, 3, brightness, renderer, aa_decim)
    };
    let ens3_losses: Vec<f32> = if use_par {
        ens3_seeds.par_iter().map(eval_v3_one).collect()
    } else {
        ens3_seeds.iter().map(eval_v3_one).collect()
    };
    let mut best_3_l = f32::INFINITY;
    let mut best_3_g = *dry_winner;
    let mut best_3_f = FilterSpec::default();
    for (el, (eg, ef)) in ens3_losses.into_iter().zip(ens3_seeds.into_iter()) {
        if el < best_3_l {
            best_3_l = el;
            best_3_g = eg;
            best_3_f = ef;
        }
    }
    if best_3_l < f32::INFINITY {
        let (pl, pg, pf) = polish_filtered_pair(
            best_3_g, best_3_f, best_3_l, samples, ref_feats, 3, multispeed, brightness, renderer, opts,
        );
        best_3_l = pl;
        best_3_g = pg;
        best_3_f = pf;
    }
    let threshold_3v = if res.has_2v != 0 {
        res.v2_loss.min(best_1v_loss) - 0.015
    } else {
        best_1v_loss - 0.020
    };
    if best_3_l <= threshold_3v && best_3_l <= best_1v_loss - 0.020 {
        res.has_3v = 1;
        res.v3_loss = best_3_l;
        res.v3_genome = best_3_g;
        res.v3_filter = best_3_f;
    }

    res
}

pub fn compute_2note_boundary_stats(
    wav: &[f32],
    sr: u32,
    dur_sec: f64,
    p2_midi: Option<i32>,
    dc_wav: Option<&[f32]>,
) -> (f32, f32, f32, f32, f32, f32, f32, f32) {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_frames = if wav.len() >= win_len {
        ((wav.len() - win_len) / hop + 1).max(4)
    } else {
        4
    };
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

    let mut rms = Vec::with_capacity(n_frames);
    for f in 0..n_frames {
        let s0 = f * hop;
        let mut sum_sq = 0.0f32;
        for &v in &w_slice[s0..s0 + win_len] {
            sum_sq += v * v;
        }
        rms.push((sum_sq / win_len as f32 + 1e-8).sqrt());
    }

    let b = ((dur_sec * PAL_FPS).round() as usize).clamp(2, n_frames - 2);
    let f_n1_s = b.saturating_sub((((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_dip0 = b.saturating_sub(1);
    let f_dip1 = n_frames.min(b + (((0.12f64).min(dur_sec * 0.40) * PAL_FPS).round() as usize).max(2));
    let f_n2_e0 = b.min(n_frames - 1);
    let f_n2_e1 = n_frames.min(b + (((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_n2_l0 = ((1.45 * dur_sec * PAL_FPS).round() as usize).min(n_frames - 1);
    let f_n2_l1 = ((1.90 * dur_sec * PAL_FPS).round() as usize).min(n_frames).max(f_n2_l0 + 1);

    let mut pre_rms = if b > f_n1_s {
        rms[f_n1_s..b].iter().sum::<f32>() / (b - f_n1_s) as f32
    } else {
        rms[b.saturating_sub(1)]
    };
    let mut dip_rms = rms[f_dip0..f_dip1].iter().copied().fold(f32::INFINITY, f32::min);

    let s_b_hr = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32));
    let w10 = ((0.010 * sr as f64).round() as usize).max(32);
    let h5 = ((0.005 * sr as f64).round() as usize).max(16);
    if wav.len() > w10 {
        let d_lo = s_b_hr.saturating_sub((0.045f64.min(0.55 * dur_sec) * sr as f64).round() as usize);
        let d_hi = (wav.len() - w10).min(s_b_hr + (0.010 * sr as f64).round() as usize);
        if d_hi >= d_lo {
            let mut k = d_lo;
            while k <= d_hi {
                let mut sum_sq = 0.0f32;
                for &v in &wav[k..k + w10] {
                    sum_sq += v * v;
                }
                let r = (sum_sq / w10 as f32 + 1e-8).sqrt();
                if r < dip_rms {
                    dip_rms = r;
                }
                k += h5;
            }
        }
    }

    if dur_sec < 0.12 {
        let b1_s = s_b_hr.saturating_sub((0.90 * dur_sec * sr as f64).round() as usize);
        let b1_e = s_b_hr
            .saturating_sub((0.040f64.min(0.55 * dur_sec) * sr as f64).round() as usize)
            .max(b1_s + w10);
        if b1_e <= wav.len() && b1_e > b1_s + 16 {
            let mut sum_sq = 0.0f32;
            for &v in &wav[b1_s..b1_e] {
                sum_sq += v * v;
            }
            let body_rms = (sum_sq / (b1_e - b1_s) as f32 + 1e-8).sqrt();
            if body_rms > pre_rms {
                pre_rms = body_rms;
            }
        }
    }

    let n2_early = if f_n2_e1 > f_n2_e0 {
        rms[f_n2_e0..f_n2_e1].iter().sum::<f32>() / (f_n2_e1 - f_n2_e0) as f32
    } else {
        rms[f_n2_e0]
    };
    let n2_late = if f_n2_l1 > f_n2_l0 {
        rms[f_n2_l0..f_n2_l1].iter().sum::<f32>() / (f_n2_l1 - f_n2_l0) as f32
    } else {
        n2_early
    };
    let n2_jump = rms[f_n2_e0..f_n2_e1].iter().copied().fold(0.0f32, f32::max) / pre_rms.max(1e-6);

    let s_b = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32))
        .min(wav.len());
    let mut pre_end = s_b.saturating_sub((0.045f64.min(0.25 * dur_sec) * sr as f64).round() as usize).max(16).min(s_b);
    let mut pre_start = s_b.saturating_sub((0.18f64.min(0.65 * dur_sec) * sr as f64).round() as usize);
    if pre_end <= pre_start + 16 {
        pre_start = s_b.saturating_sub(s_b.min((0.12 * sr as f64).round() as usize));
        pre_end = s_b;
    }
    let n2_end = wav.len().min(s_b + ((0.025 * sr as f64).round() as usize).max(32));
    let n2_fast_end = wav.len().min(s_b + ((0.008 * sr as f64).round() as usize).max(32));

    let mut dc_win_sec = 0.006f64;
    if let Some(p2) = p2_midi {
        let f_p2 = 440.0 * 2.0f64.powf((p2 as f64 - 69.0) / 12.0);
        if f_p2 > 40.0 {
            dc_win_sec = (1.0 / f_p2).clamp(0.006, 0.025);
        }
    }
    let dc_win = ((dc_win_sec * sr as f64).round() as usize).max(32);

    let slice_rms_and_hf = |sl: &[f32]| -> (f32, f32) {
        let mut s_sq = 0.0f32;
        for &v in sl {
            s_sq += v * v;
        }
        let r = (s_sq / sl.len() as f32 + 1e-8).sqrt().max(1e-5);
        let mut d_sq = 0.0f32;
        for i in 0..sl.len().saturating_sub(1) {
            let d = sl[i + 1] - sl[i];
            d_sq += d * d;
        }
        let hf = (d_sq / sl.len().saturating_sub(1).max(1) as f32 + 1e-8).sqrt() / r;
        (r, hf)
    };

    let (n2_hf_ratio, n2_fast_burst, n2_dc_step) =
        if pre_end >= pre_start + 8 && n2_end >= s_b + 8 {
            let (rms_pre, hf_pre) = slice_rms_and_hf(&wav[pre_start..pre_end]);
            let (rms_n2, mut hf_n2) = slice_rms_and_hf(&wav[s_b..n2_end]);
            let mut fast_burst = rms_n2 / rms_pre;
            if n2_fast_end >= s_b + 8 {
                let (rms_n2_fast, hf_n2_fast) = slice_rms_and_hf(&wav[s_b..n2_fast_end]);
                hf_n2 = hf_n2.max(hf_n2_fast);
                fast_burst = fast_burst.max(rms_n2_fast / rms_pre);
            }
            let hf_ratio = hf_n2 / hf_pre.max(1e-4);

            let dc_sig = match dc_wav {
                Some(d) if d.len() == wav.len() => d,
                _ => wav,
            };
            let sl_pre_dc = &dc_sig[pre_start..pre_end];
            let mean_pre = sl_pre_dc.iter().sum::<f32>() / sl_pre_dc.len() as f32;
            let var_pre = sl_pre_dc
                .iter()
                .map(|&v| (v - mean_pre) * (v - mean_pre))
                .sum::<f32>()
                / sl_pre_dc.len() as f32;
            let ac_pre = var_pre.sqrt().max(1e-5);

            let mut dc_step = 0.0f32;
            if dc_sig.len() > dc_win {
                let dc_lo = s_b.saturating_sub((0.010 * sr as f64).round() as usize);
                let dc_hi = (dc_sig.len() - dc_win).min(s_b + (0.010 * sr as f64).round() as usize);
                let step_samp = ((0.001 * sr as f64).round() as usize).max(8);
                if dc_hi >= dc_lo {
                    let mut k = dc_lo;
                    while k <= dc_hi {
                        let m_k = dc_sig[k..k + dc_win].iter().sum::<f32>() / dc_win as f32;
                        let diff = (m_k - mean_pre).abs() / ac_pre;
                        if diff > dc_step {
                            dc_step = diff;
                        }
                        k += step_samp;
                    }
                }
            }
            (hf_ratio, fast_burst, dc_step)
        } else {
            (1.0, 1.0, 0.0)
        };

    let n1_all = &wav[..s_b];
    let n2_all = &wav[s_b..wav.len().min(s_b + s_b)];
    let n1_rms_all = if n1_all.len() >= 16 {
        (n1_all.iter().map(|&v| v * v).sum::<f32>() / n1_all.len() as f32 + 1e-8).sqrt().max(1e-5)
    } else {
        1.0
    };
    let n2_n1_rms_ratio = if n1_all.len() >= 16 && n2_all.len() >= 16 {
        (n2_all.iter().map(|&v| v * v).sum::<f32>() / n2_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        1.0
    };

    let s_b2 = wav.len().min(s_b + s_b);
    let s_b3 = wav.len().min(s_b + s_b + s_b);
    let n3_all = &wav[s_b2..s_b3];
    let n3_n1_rms_ratio = if n1_all.len() >= 16 && n3_all.len() >= ((0.65 * s_b as f64).round() as usize).max(16) {
        (n3_all.iter().map(|&v| v * v).sum::<f32>() / n3_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        n2_n1_rms_ratio
    };

    (
        dip_rms / pre_rms.max(1e-6),
        n2_early / n2_late.max(1e-6),
        n2_jump,
        n2_hf_ratio,
        n2_fast_burst,
        n2_dc_step,
        n2_n1_rms_ratio,
        n3_n1_rms_ratio,
    )
}

pub fn refine_legato_retrigger(
    ref_wav: &[f32],
    sample: &NoteSample,
    genome: &SidGenome,
    filter: Option<&FilterSpec>,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
) -> SidGenome {
    if ref_wav.is_empty() {
        return *genome;
    }
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_audio_features(
        ref_wav,
        sr,
        sample.midi_pitch,
        Some(sample.gate_sec as f64),
        1.0,
    );

    let dur_2n = (sample.gate_sec as f64).clamp(0.12, 0.85);
    let total_3n = (3.0 * dur_2n + 0.35).min(4.2);
    let p1 = sample.midi_pitch;
    let p2 = (sample.midi_pitch + 2).min(95);
    let dyn_2n = (sample.velocity_dyn as f64).clamp(0.1, 1.0);

    // Construct 3-note reference envelope from ref_wav at 0, dur_2n, 2*dur_2n
    let n_3n = ((total_3n * sr as f64).round() as usize).max(128);
    let mut ref_3n = vec![0.0f32; n_3n];
    let step_samp = (dur_2n * sr as f64).round() as usize;
    for k in 0..3usize {
        let start = k * step_samp;
        if start >= n_3n {
            break;
        }
        let take = ref_wav.len().min(n_3n - start);
        for i in 0..take {
            ref_3n[start + i] += ref_wav[i];
        }
    }
    let (ref_dip, ref_n2el, ref_jump, ref_hf, ref_burst, ref_dc, ref_n2n1, ref_n3n1) =
        compute_2note_boundary_stats(&ref_3n, sr, dur_2n, Some(p2), Some(&ref_3n));
    let ref_n3n2 = ref_n3n1 / ref_n2n1.max(1e-4);

    let a_cur = (genome.ad >> 4) & 0x0F;
    let d_cur = genome.ad & 0x0F;
    let s_cur = (genome.sr >> 4) & 0x0F;
    let r_cur = genome.sr & 0x0F;

    let a_cands: Vec<u8> = if a_cur < 8 {
        vec![a_cur]
    } else {
        let mut a_set = HashSet::new();
        a_set.insert(a_cur);
        a_set.insert(a_cur.saturating_sub(1));
        a_set.insert(a_cur.saturating_sub(2));
        if a_cur >= 9 {
            let settled_as: Vec<u8> = (5..a_cur)
                .filter(|&a_i| (255.0 * SID_RATE_PERIODS[a_i as usize] / 985248.4) <= 0.65 * dur_2n)
                .collect();
            if let Some(&last_s) = settled_as.last() {
                a_set.insert(last_s);
                a_set.insert(last_s.saturating_sub(1).max(5));
            } else if a_cur >= 10 {
                a_set.insert(a_cur.saturating_sub(3).max(5));
                a_set.insert(a_cur.saturating_sub(4).max(5));
            }
        }
        let mut v: Vec<u8> = a_set.into_iter().collect();
        v.sort_by(|a, b| b.cmp(a));
        v
    };

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);

    let orig_len = (genome.wt_len as usize).min(16);
    let orig_wt: Vec<(u8, u8)> = (0..orig_len)
        .map(|i| (genome.wt_wave[i], genome.wt_note[i]))
        .collect();
    let mut wt_variants: Vec<Vec<(u8, u8)>> = Vec::new();
    if !orig_wt.is_empty() {
        wt_variants.push(orig_wt.clone());
        if orig_wt.len() >= 2 && orig_wt[0].0 == 0x81 {
            let mut start = 1usize;
            while orig_wt.len() - start >= 2 && orig_wt[start].0 <= 0x0F {
                start += 1;
            }
            if start < orig_wt.len() {
                wt_variants.push(orig_wt[start..].to_vec());
            }
        }
        if orig_wt.len() >= 2 && orig_wt[0].0 != orig_wt[orig_wt.len() - 1].0 {
            let pure_sust = vec![orig_wt[orig_wt.len() - 1]];
            if !wt_variants.contains(&pure_sust) {
                wt_variants.push(pure_sust);
            }
        }
    } else {
        wt_variants.push(vec![(0x41, 0x00)]);
    }

    let mut best_g = *genome;
    let mut best_joint_loss = f32::INFINITY;
    let sample_arr = [*sample];
    let ref_feat_arr = [ref_feat];

    for wt_v in &wt_variants {
        for &a_c in &a_cands {
            let s_cands: Vec<u8> = if a_cur >= 9 && a_c < a_cur {
                let mut s_set = vec![s_cur, (s_cur + 4).max(8).min(15), 14u8];
                s_set.sort();
                s_set.dedup();
                s_set
            } else {
                vec![s_cur]
            };
            for &s_c in &s_cands {
                let mut onset_cands: Vec<(u8, u8, u8, u8)> = vec![
                    (gt_hr, 0xFF, d_cur, r_cur),
                    (gt_nohr, 0xFF, d_cur, r_cur),
                    (gt_hr, 0x09, d_cur, r_cur),
                ];
                let ad_orig = (a_c << 4) | d_cur;
                let sr_orig = (s_c << 4) | r_cur;
                if is_nohr_lfsr_safe(ad_orig, sr_orig) {
                    onset_cands.push((0x81, 0xFF, d_cur, r_cur));
                } else {
                    let r_safe = r_cur.min(a_c);
                    let d_safe = d_cur.min(r_safe);
                    onset_cands.push((0x81, 0xFF, d_safe, r_safe));
                    onset_cands.push((gt_nohr, 0xFF, d_safe, r_safe));
                }
                let mut seen_onsets = HashSet::new();
                for (gt_c, fw_c, d_c, r_c) in onset_cands {
                    if !seen_onsets.insert((gt_c, fw_c, d_c, r_c)) {
                        continue;
                    }
                    let mut cand_g = *genome;
                    set_wt_rows(&mut cand_g, wt_v);
                    cand_g.ad = (a_c << 4) | d_c;
                    cand_g.sr = (s_c << 4) | r_c;
                    cand_g.gatetimer = gt_c;
                    cand_g.firstwave = fw_c;

                    let single_l = eval_single_genome(
                        &cand_g,
                        &sample_arr,
                        &ref_feat_arr,
                        filter,
                        1,
                        brightness,
                        &renderer,
                    );

                    let dry_3n = renderer.synthesize_channel_sequence_dry(
                        &[
                            (0.0, dur_2n, &cand_g, p1, dyn_2n),
                            (dur_2n, dur_2n, &cand_g, p2, dyn_2n),
                            (2.0 * dur_2n, dur_2n, &cand_g, p1, dyn_2n),
                        ],
                        total_3n,
                    );
                    let n_fr_3n = (dry_3n.len() / renderer.samples_per_frame).max(6);
                    let wav_3n = renderer.apply_filter_to_dry(
                        &dry_3n,
                        n_fr_3n,
                        false,
                        filter,
                        cand_g.role_ch,
                        false,
                    );
                    let (c_dip, c_n2el, c_jump, c_hf, c_burst, c_dc, c_n2n1, c_n3n1) =
                        compute_2note_boundary_stats(&wav_3n, sr, dur_2n, Some(p2), Some(&dry_3n));
                    let c_n3n2 = c_n3n1 / c_n2n1.max(1e-4);

                    let reattack_pen = 2.0 * (ref_jump - c_jump - 0.15).max(0.0).powi(2);
                    let hf_crack_pen = 3.0 * (c_hf - ref_hf - 0.15).max(0.0).powi(2);
                    let burst_click_pen = 3.0 * (c_burst - ref_burst - 0.15).max(0.0).powi(2);
                    let dc_click_pen = 6.0 * (c_dc - ref_dc - 0.08).max(0.0).powi(2);
                    let max_lvl_dev = (c_n2n1 - ref_n2n1).abs().max((c_n3n1 - ref_n3n1).abs());
                    let step23_dev = (c_n3n2 - ref_n3n2).abs();
                    let runaway_pen = 5.0 * (max_lvl_dev - 0.10).max(0.0).powi(2)
                        + 3.0 * (step23_dev - 0.08).max(0.0).powi(2);
                    let hole_pen = 1.5 * (ref_dip - c_dip - 0.08).max(0.0).powi(2)
                        + 1.0 * (ref_n2el - c_n2el - 0.15).max(0.0).powi(2)
                        + reattack_pen
                        + hf_crack_pen
                        + burst_click_pen
                        + dc_click_pen
                        + runaway_pen;

                    let joint_l = single_l + hole_pen;
                    if joint_l < best_joint_loss {
                        best_joint_loss = joint_l;
                        best_g = cand_g;
                    }
                }
            }
        }
    }

    best_g
}
