use crate::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use crate::shared_opt::{
    active_filter_opt, hz_to_gt2_cutoff_byte, layer_vol_to_gain, mix_fixed_and_layer_vol,
};
use crate::sid_model::{
    compute_physical_gatetimers, enforce_nohr_noise_invariant, genome_uses_pulse,
    is_nohr_lfsr_safe, sanitize_pulsetable, with_silent_delay, FastGt2SidRenderer, FilterSpec,
    SidGenome, PAL_FPS, SID_ATT_MS_TBL, SID_RATE_PERIODS,
};
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use std::cell::Cell;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::f32::consts::PI;
use std::sync::atomic::{AtomicU64, Ordering};

pub const SUBSTAGE_IDLE: u8 = 0;
pub const SUBSTAGE_COARSE_SWEEP: u8 = 1;
pub const SUBSTAGE_FUNNEL_S1: u8 = 2;
pub const SUBSTAGE_FUNNEL_S2: u8 = 3;
pub const SUBSTAGE_FUNNEL_S3: u8 = 4;
pub const SUBSTAGE_LOCAL_POLISH: u8 = 5;
pub const SUBSTAGE_COORD_POLISH: u8 = 6;
pub const SUBSTAGE_FILTER_GRID: u8 = 7;
pub const SUBSTAGE_RINGMOD: u8 = 8;
pub const SUBSTAGE_CROSS_2V: u8 = 9;
pub const SUBSTAGE_CROSS_3V: u8 = 10;

const MAX_WORKER_SUBPROGRESS_SLOTS: usize = 64;
static WORKER_SUBPROGRESS: [AtomicU64; MAX_WORKER_SUBPROGRESS_SLOTS] =
    [const { AtomicU64::new(0) }; MAX_WORKER_SUBPROGRESS_SLOTS];

thread_local! {
    static CURRENT_WORKER_SLOT: Cell<i32> = const { Cell::new(-1) };
}

#[inline]
pub fn set_worker_slot(slot: i32) {
    CURRENT_WORKER_SLOT.with(|c| {
        let prev = c.get();
        if prev >= 0 && (prev as usize) < MAX_WORKER_SUBPROGRESS_SLOTS && prev != slot {
            WORKER_SUBPROGRESS[prev as usize].store(0, Ordering::Relaxed);
        }
        if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
            WORKER_SUBPROGRESS[slot as usize].store(0, Ordering::Relaxed);
            c.set(slot);
        } else {
            c.set(-1);
        }
    });
}

#[inline]
pub fn get_worker_subprogress(slot: i32) -> u64 {
    if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
        WORKER_SUBPROGRESS[slot as usize].load(Ordering::Relaxed)
    } else {
        0
    }
}

#[inline]
pub(crate) fn report_subprogress(
    sub_stage: u8,
    sub_pct: u8,
    active_restarts: u8,
    total_restarts: u8,
    best_loss: f32,
) {
    let slot = CURRENT_WORKER_SLOT.with(|c| c.get());
    if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
        let packed = (best_loss.to_bits() as u64)
            | (((sub_pct.min(100)) as u64) << 32)
            | ((active_restarts as u64) << 40)
            | ((total_restarts as u64) << 48)
            | ((sub_stage as u64) << 56);
        WORKER_SUBPROGRESS[slot as usize].store(packed, Ordering::Relaxed);
    }
}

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
#[derive(Clone, Copy, Debug, PartialEq)]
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
    /// Optional early-stop target loss (`<= 0.0` = disabled).
    pub target_loss: f32,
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
            target_loss: 0.0,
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
    ring_mod_ratio_q: u32,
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
    let ad_norm = if ((g.sr >> 4) & 0x0F) == 15 { g.ad & 0xF0 } else { g.ad };
    let uses_rm = (0..n).any(|i| (0x10..0xF0).contains(&wt_wave[i]) && (wt_wave[i] & 0x06) != 0);
    let ring_mod_ratio_q = if uses_rm && g.ring_mod_ratio.is_finite() {
        (g.ring_mod_ratio.clamp(0.0, 32.0) * 1000.0).round() as u32
    } else {
        0
    };
    GenomeCacheKey {
        ad: ad_norm,
        sr: g.sr,
        gatetimer: g.gatetimer,
        firstwave: g.firstwave,
        wt_len: n as u8,
        wt_loop: g.wt_loop,
        wt_wave,
        wt_note,
        pt_key,
        vib_key,
        ring_mod_ratio_q,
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
    // Continuous pitch-glide archetypes (Bird Tweet / synth FX / scoops)
    let glide_spd = ((24.0 / ms_scale).round() as i32).clamp(2, 120) as u8;
    wt_archetypes.push(vec![(0x11, 0x00), (0xF1, glide_spd)]);
    wt_archetypes.push(vec![(0x21, 0x00), (0xF2, glide_spd)]);
    if opts.enable_wave_alternation != 0 {
        // Octave/fifth shimmer for Drawbar/Rock Organ & metallic bells
        wt_archetypes.push(vec![(0x11, 0x00), (0x41, 12)]);
        wt_archetypes.push(vec![(0x21, 0x00), (0x11, 7)]);
        wt_archetypes.push(vec![(0x15, 0x00), (0x11, 12)]);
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
    for a in 0u8..=15u8 {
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
    seeds.push(make_seed(&[(0x61, 0x00)], (a_est + 1).min(15), d_est, s_est.saturating_sub(2), r_est, pw_best1, true));
    // 7b. Tri+Saw+Pulse (0x71)
    seeds.push(make_seed(&[(0x71, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
    // 7c. Analytical Vibrato seed if reference has vibrato
    let max_vib_cents = ref_feats.iter().map(|f| f.max_win_vib_cents).fold(0.0f32, f32::max);
    if max_vib_cents > 12.0 {
        let mut vib_g = make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true);
        vib_g.vibdelay = ((3.0 * ms_scale).round() as i32).clamp(1, 12) as u8;
        vib_g.vib_cmp = (((6.0 * ms_scale).round() as i32) & 0xFE).clamp(2, 16) as u8;
        vib_g.vib_shift = if max_vib_cents > 45.0 { 4 } else { 5 };
        seeds.push(vib_g);
    }
    // 7d. Analytical Onset-Noise/Chiff seed if reference has noisy attack
    let avg_flux = ref_feats.iter().map(|f| f.onset_post_flux_rms).sum::<f32>() / n;
    if avg_flux > 0.14 && a_est <= 2 {
        let d1_row = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        seeds.push(make_seed(&[(0x81, 0xD2), (d1_row, 0x80), (0x41, 0x00)], 0, d_est, s_est, r_est, pw_best1, false));
    }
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

    // 9. Universal octave-shift seeds when SF2 reference pitch or ERB centroid diverges strongly from played MIDI note
    let avg_pitch_st = ref_feats.iter().map(|f| f.tonal_pitch_st).sum::<f32>() / n;
    let mut erb_lo = 0.0f32;
    let mut erb_hi = 0.0f32;
    for f in ref_feats {
        for b in 0..12 {
            erb_lo += f.sust_erb[b].max(0.0);
        }
        for b in 16..24 {
            erb_hi += f.sust_erb[b].max(0.0);
        }
    }
    let hi_ratio = erb_hi / (erb_lo + erb_hi + 1e-6);
    if (avg_pitch_st.is_finite() && avg_pitch_st >= 10.0) || hi_ratio >= 0.70 {
        let mut shifts = [24u8, 36u8];
        if avg_pitch_st.is_finite() && avg_pitch_st >= 10.0 {
            let oct = (((avg_pitch_st / 12.0).round() as i32) * 12).clamp(12, 48) as u8;
            shifts[0] = oct;
        }
        let base_count = seeds.len().min(3);
        for &oct_shift in &shifts {
            for i in 0..base_count {
                let mut shifted = seeds[i];
                let wl = (shifted.wt_len as usize).min(16);
                for r in 0..wl {
                    if shifted.wt_wave[r] < 0xF0 && shifted.wt_note[r] < 0x80 {
                        shifted.wt_note[r] = shifted.wt_note[r].saturating_add(oct_shift).min(0x5F);
                    }
                }
                seeds.push(shifted);
            }
        }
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

    let a = rng.random_range(0u8..=if can_long_fx { 15u8 } else { 11u8 });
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

    let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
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

    let max_a_nib: i32 = if can_long_fx { 15 } else { 11 };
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
                0 => a = (a + delta).clamp(0, max_a_nib),
                1 if s < 15 => d = (d + delta).clamp(0, 15),
                1 => s = (s - 1).clamp(0, 15),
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
            a = (a + rng.random_range(-step_scale..=step_scale)).clamp(0, max_a_nib);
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
        let sust_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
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
            if opts.enable_cmd_setad_setsr != 0 {
                ops.push(12);
                ops.push(12);
            }
            if max_wt_cap >= 3 {
                ops.push(13); // Portamento 0xF1/0xF2 pitch-scoop / percussive drop
                ops.push(14); // Mid-WT Gate-Off / Re-Gating (Bit 0 = 0 or 0x00)
                ops.push(15); // Attack/Mid-WT Test-Bit Reset (0x08)
                ops.push(16); // Free wt_note step / wide jump (+1..+36, 0x80)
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
                } else if rng.random_bool(0.20) {
                    const SYNC_RM_POOL: [u8; 10] = [0x13, 0x15, 0x17, 0x43, 0x45, 0x47, 0x53, 0x55, 0x83, 0x23];
                    SYNC_RM_POOL[rng.random_range(0..SYNC_RM_POOL.len())]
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
        } else if sub_op == 12 && opts.enable_cmd_setad_setsr != 0 {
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
        } else if sub_op == 13 && max_wt_cap >= 3 {
            // Portamento 0xF1/0xF2 pitch-scoop, percussive drop, or continuous glide
            let base_w = if !wave_rows.is_empty() { wave_rows[0].0 } else { sust_w };
            let cmd = if rng.random_bool(0.55) { 0xF2u8 } else { 0xF1u8 };
            let spd = rng.random_range(6u8..=80u8);
            let d_row = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if rng.random_bool(0.35) {
                wt = vec![(base_w, 0x00), (cmd, spd)];
            } else if max_wt_cap >= 4 {
                wt = vec![(base_w, 0x00), (cmd, spd), (d_row, 0x80), (0xF1, 0x00)];
            } else {
                wt = vec![(base_w, 0x00), (cmd, spd), (0xF1, 0x00)];
            }
        } else if sub_op == 14 && max_wt_cap >= 3 {
            // Mid-WT Gate-Off (Bit 0 = 0 or silent 0x00) or Re-Gating (1 -> 0 -> 1)
            let base_w = if !wave_rows.is_empty() { wave_rows[0].0 } else { sust_w };
            let gate_off_w = if rng.random_bool(0.30) { 0x00 } else { base_w & 0xFE };
            let d_row = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if can_long_fx && max_wt_cap >= 5 && rng.random_bool(0.45) {
                wt = vec![(base_w, 0x00), (d_row, 0x80), (gate_off_w, 0x00), (d_row, 0x80), (base_w, 0x00)];
                new_wt_loop = 0;
            } else {
                wt = vec![(base_w, 0x00), (d_row, 0x80), (gate_off_w, 0x00)];
            }
        } else if sub_op == 15 && !wt.is_empty() {
            // Toggle Test-Bit (0x08) phase-reset on row 0 or an active waveform row
            let idx = if rng.random_bool(0.70) { 0 } else { rng.random_range(0..wt.len()) };
            if (0x10..0xF0).contains(&wt[idx].0) {
                wt[idx].0 ^= 0x08;
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 16 && !wt.is_empty() {
            // Free wt_note progression/jump mutation (ascending +1..+12, wide +13..+36, or 0x80 hold)
            let wave_indices: Vec<usize> = (0..wt.len()).filter(|&i| (0x10..0xF0).contains(&wt[i].0)).collect();
            if !wave_indices.is_empty() {
                if wave_indices.len() >= 2 && rng.random_bool(0.45) {
                    // Build a monotonic ascending/descending relative progression without forcing a loop
                    let step = rng.random_range(1u8..=4u8);
                    let mut cur = 0u8;
                    for &wi in &wave_indices {
                        wt[wi].1 = cur.min(36);
                        cur = cur.saturating_add(step);
                    }
                } else {
                    let wi = wave_indices[rng.random_range(0..wave_indices.len())];
                    const WIDE_OFFS: [u8; 10] = [0, 1, 2, 3, 4, 7, 12, 19, 24, 36];
                    wt[wi].1 = if rng.random_bool(0.20) {
                        0x80
                    } else {
                        WIDE_OFFS[rng.random_range(0..WIDE_OFFS.len())]
                    };
                }
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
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
        g.pt_init = ((g.pt_init as i32) + pw_delta).clamp(0x0040, 0x0FC0) as u16;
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
                let att_step_lim = ((12.0 / ms_scale).round() as i32).max(1);
                let att_d_cap = ((64.0 / ms_scale).round() as i32).clamp(8, 64);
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
        if rng.random::<f64>() < 0.15 {
            // Multi-stage Pulsetable: hard PW jump or 2-stage envelope
            let pw0 = g.pt_init.clamp(0x0040, 0x0FC0);
            let pw1 = ((pw0 as i32) + rng.random_range(-0x0600..=0x0600)).clamp(0x0040, 0x0FC0) as u16;
            let t1 = ((rng.random_range(2..=8) as f64 * ms_scale).round() as i32).clamp(1, 32) as u8;
            let d1 = rng.random_range(-32i8..=32i8);
            let t2 = ((rng.random_range(2..=12) as f64 * ms_scale).round() as i32).clamp(1, 32) as u8;
            let d2 = rng.random_range(-24i8..=24i8);
            g.pt_len = 4;
            g.pt_loop = if rng.random_bool(0.30) { 2 } else { -1 };
            g.pt_l[0] = 0x80 | (((pw0 >> 8) & 0x0F) as u8);
            g.pt_r[0] = (pw0 & 0xFF) as u8;
            g.pt_l[1] = t1;
            g.pt_r[1] = d1 as u8;
            g.pt_l[2] = 0x80 | (((pw1 >> 8) & 0x0F) as u8);
            g.pt_r[2] = (pw1 & 0xFF) as u8;
            g.pt_l[3] = t2;
            g.pt_r[3] = d2 as u8;
        } else if g.pt_len > 0 && rng.random::<f64>() < 0.25 {
            g.pt_len = 0;
            g.pt_loop = -1;
        }
        sanitize_pulsetable(&mut g);
    } else {
        let cur_vd = g.vibdelay as i32;
        let shift_add = (ms_scale.max(1.0).log2().round() as i32).max(0);
        let cmp_pool: Vec<u8> = [2u8, 4, 6, 8, 10, 12]
            .iter()
            .map(|&base_c| (((base_c as f64 * ms_scale).round() as i32) & 0xFE).clamp(2, 0x7E) as u8)
            .collect();
        let s_opts = [3 + shift_add, 4 + shift_add, 5 + shift_add, 6 + shift_add];

        if cur_vd == 0 {
            g.vibdelay = ((rng.random_range(1..20) as f64 * ms_scale).round() as i32).clamp(1, 220) as u8;
            g.vib_cmp = cmp_pool[rng.random_range(0..cmp_pool.len())];
            g.vib_shift = s_opts[rng.random_range(0..s_opts.len())].min(7) as u8;
        } else if rng.random::<f64>() < 0.30 {
            g.vibdelay = 0;
        } else {
            let raw_vstep = rng.random_range(-4..=4);
            let vstep = if raw_vstep != 0 {
                (raw_vstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let min_vd = ((1.0 * ms_scale).round() as i32).clamp(1, 200);
            let max_vd = ((28.0 * ms_scale).round() as i32).clamp(8, 220);
            g.vibdelay = (cur_vd + vstep).clamp(min_vd, max_vd) as u8;
            g.vib_cmp = cmp_pool[rng.random_range(0..cmp_pool.len())];
            g.vib_shift = s_opts[rng.random_range(0..s_opts.len())].min(7) as u8;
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

fn build_gpu_note_job_with_filter(
    vf: &crate::sid_model::VoiceFrameSequence,
    genome: &SidGenome,
    filter_opt: Option<&FilterSpec>,
    renderer: &FastGt2SidRenderer,
    trim_test_f0: bool,
) -> crate::cuda_backend::GpuNoteJob {
    let voice_bit = 1u8 << (genome.role_ch & 0x07);
    let voice_is_filtered = match filter_opt {
        Some(sf) if sf.filt_enabled != 0 => (sf.filt_voice_mask & voice_bit) != 0,
        _ => false,
    };
    let (frame_cut, frame_res, frame_fmode) = if voice_is_filtered {
        renderer.compute_filter_frames_raw(filter_opt, vf.n_frames)
    } else {
        (vec![0xFF; vf.n_frames], vec![0; vf.n_frames], vec![0x90; vf.n_frames])
    };
    crate::cuda_backend::GpuNoteJob {
        frame_ctrl: vf.frame_ctrl.clone(),
        frame_freq: vf.frame_freq.clone(),
        frame_pw: vf.frame_pw.clone(),
        frame_ad: vf.frame_ad.clone(),
        frame_sr: vf.frame_sr.clone(),
        frame_cut,
        frame_res,
        frame_fmode,
        voice_is_filtered,
        trim_test_f0: trim_test_f0 && vf.has_test_f0,
        ring_mod_ratio: genome.ring_mod_ratio,
    }
}

fn try_render_note_jobs_cuda(
    jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)>,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Option<(Vec<Vec<f32>>, Vec<f32>)> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    let total = jobs_with_idx.len();
    if total == 0 {
        return Some((Vec::new(), Vec::new()));
    }

    let first_nf = jobs_with_idx[0].1.frame_ctrl.len().max(1);
    let all_same_nf = jobs_with_idx
        .iter()
        .all(|(_, j)| j.frame_ctrl.len().max(1) == first_nf);

    if all_same_nf {
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            jobs_with_idx.into_iter().map(|(_, j)| j).collect();
        let n_out = first_nf * renderer.samples_per_frame;
        if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            let meta = crate::cuda_backend::MicroBatchMeta {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: aa_decim,
                n_frames: first_nf,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out,
                peak_norm: true,
            };
            return cuda.submit_fused_waveforms_microbatch(jobs, meta).ok();
        }
        return cuda
            .render_fused_batch_ex(
                &jobs,
                first_nf,
                renderer.samples_per_frame,
                n_out,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                true,
            )
            .ok();
    }

    let mut buckets: BTreeMap<usize, Vec<(usize, crate::cuda_backend::GpuNoteJob)>> =
        BTreeMap::new();
    for (orig_idx, job) in jobs_with_idx {
        let nf = job.frame_ctrl.len().max(1);
        buckets.entry(nf).or_default().push((orig_idx, job));
    }

    let mut out_wavs = vec![Vec::new(); total];
    let mut out_eps = vec![0.0f32; total];
    for (nf, bucket) in buckets {
        let n_out = nf * renderer.samples_per_frame;
        let orig_indices: Vec<usize> = bucket.iter().map(|(i, _)| *i).collect();
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            bucket.into_iter().map(|(_, j)| j).collect();
        let (wavs, eps) = if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            let meta = crate::cuda_backend::MicroBatchMeta {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: aa_decim,
                n_frames: nf,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out,
                peak_norm: true,
            };
            cuda.submit_fused_waveforms_microbatch(jobs, meta).ok()?
        } else {
            cuda.render_fused_batch_ex(
                &jobs,
                nf,
                renderer.samples_per_frame,
                n_out,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                true,
            )
            .ok()?
        };
        for ((orig_i, w), ep) in orig_indices.into_iter().zip(wavs).zip(eps) {
            out_wavs[orig_i] = w;
            out_eps[orig_i] = ep;
        }
    }
    Some((out_wavs, out_eps))
}

#[inline]
fn cuda_should_batch_note_jobs(
    _cuda: &crate::cuda_backend::CudaResidEngine,
    total_note_jobs: usize,
) -> bool {
    if total_note_jobs >= crate::cuda_backend::cuda_batch_threshold() {
        return true;
    }
    if crate::cuda_backend::cuda_microbatch_enabled()
        && total_note_jobs >= crate::cuda_backend::cuda_microbatch_min_jobs()
    {
        return true;
    }
    false
}

fn try_render_note_features_cuda(
    jobs_with_idx: &[(usize, crate::cuda_backend::GpuNoteJob)],
    job_pitches: &[i32],
    job_gates: &[Option<f64>],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Option<Vec<AudioFeatures>> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    if !cuda.has_gpu_feature_extraction() {
        return None;
    }
    let total = jobs_with_idx.len();
    if total == 0 {
        return Some(Vec::new());
    }

    let first_nf = jobs_with_idx[0].1.frame_ctrl.len().max(1);
    let all_same_nf = jobs_with_idx
        .iter()
        .all(|(_, j)| j.frame_ctrl.len().max(1) == first_nf);

    if all_same_nf {
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            jobs_with_idx.iter().map(|(_, j)| j.clone()).collect();
        let n_out = first_nf * renderer.samples_per_frame;
        if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            let meta = crate::cuda_backend::MicroBatchMeta {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: aa_decim,
                n_frames: first_nf,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out,
                peak_norm: true,
            };
            return cuda
                .submit_fused_features_microbatch(
                    jobs,
                    job_pitches.to_vec(),
                    job_gates.to_vec(),
                    meta,
                )
                .ok();
        }
        return cuda
            .render_fused_features_batch_ex(
                &jobs,
                job_pitches,
                job_gates,
                first_nf,
                renderer.samples_per_frame,
                n_out,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                true,
            )
            .ok();
    }

    let mut buckets: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
    for (pos, (_, job)) in jobs_with_idx.iter().enumerate() {
        let nf = job.frame_ctrl.len().max(1);
        buckets.entry(nf).or_default().push(pos);
    }

    let mut out_feats: Vec<Option<AudioFeatures>> = vec![None; total];
    for (nf, positions) in buckets {
        let n_out = nf * renderer.samples_per_frame;
        let mut b_jobs = Vec::with_capacity(positions.len());
        let mut b_pitches = Vec::with_capacity(positions.len());
        let mut b_gates = Vec::with_capacity(positions.len());
        for &pos in &positions {
            b_jobs.push(jobs_with_idx[pos].1.clone());
            b_pitches.push(job_pitches[pos]);
            b_gates.push(job_gates[pos]);
        }
        let feats = if crate::cuda_backend::cuda_microbatch_enabled()
            && b_jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            let meta = crate::cuda_backend::MicroBatchMeta {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: aa_decim,
                n_frames: nf,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out,
                peak_norm: true,
            };
            cuda.submit_fused_features_microbatch(b_jobs, b_pitches, b_gates, meta)
                .ok()?
        } else {
            cuda.render_fused_features_batch_ex(
                &b_jobs,
                &b_pitches,
                &b_gates,
                nf,
                renderer.samples_per_frame,
                n_out,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                true,
            )
            .ok()?
        };
        for (&pos, feat) in positions.iter().zip(feats) {
            out_feats[jobs_with_idx[pos].0] = Some(feat);
        }
    }
    out_feats.into_iter().collect()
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
        let n_s = samples.len();
        let total_note_jobs = uncached.len().saturating_mul(n_s);
        let cuda_evaluated: Option<Vec<(GenomeCacheKey, f32)>> = if voices_mode == 1
            && n_s > 0
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_note_jobs))
        {
            let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = if use_par {
                (0..total_note_jobs)
                    .into_par_iter()
                    .map(|job_i| {
                        let g_idx = job_i / n_s;
                        let s_idx = job_i % n_s;
                        let g = &uncached[g_idx].1;
                        let s = &samples[s_idx];
                        let vf = renderer.build_voice_frames(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            0.0,
                        );
                        (
                            job_i,
                            build_gpu_note_job_with_filter(&vf, g, section_filter, renderer, true),
                        )
                    })
                    .collect()
            } else {
                let mut v = Vec::with_capacity(total_note_jobs);
                for (g_idx, (_, g)) in uncached.iter().enumerate() {
                    for (s_idx, s) in samples.iter().enumerate() {
                        let job_i = g_idx * n_s + s_idx;
                        let vf = renderer.build_voice_frames(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            0.0,
                        );
                        v.push((
                            job_i,
                            build_gpu_note_job_with_filter(&vf, g, section_filter, renderer, true),
                        ));
                    }
                }
                v
            };

            let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
            let job_pitches: Vec<i32> = (0..total_note_jobs)
                .map(|job_i| samples[job_i % n_s].midi_pitch)
                .collect();
            let job_gates: Vec<Option<f64>> = (0..total_note_jobs)
                .map(|job_i| Some(samples[job_i % n_s].gate_sec as f64))
                .collect();

            if let Some(all_feats) = try_render_note_features_cuda(
                &jobs_with_idx,
                &job_pitches,
                &job_gates,
                renderer,
                aa_decimation,
            ) {
                let score_one = |g_idx: usize| -> (GenomeCacheKey, f32) {
                    let (ref ck, ref g) = uncached[g_idx];
                    let base = g_idx * n_s;
                    let loss = compute_patch_loss(
                        ref_feats,
                        &all_feats[base..base + n_s],
                        g,
                        &dyns,
                        brightness,
                    );
                    (ck.clone(), loss)
                };
                Some(if use_par {
                    (0..uncached.len()).into_par_iter().map(score_one).collect()
                } else {
                    (0..uncached.len()).map(score_one).collect()
                })
            } else {
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decimation).map(|(wavs, eps)| {
                    let score_one = |g_idx: usize| -> (GenomeCacheKey, f32) {
                        let (ref ck, ref g) = uncached[g_idx];
                        let base = g_idx * n_s;
                        let mut cand_feats = Vec::with_capacity(n_s);
                        for (s_idx, s) in samples.iter().enumerate() {
                            cand_feats.push(compute_audio_features(
                                &wavs[base + s_idx],
                                renderer.sr,
                                s.midi_pitch,
                                Some(s.gate_sec as f64),
                                eps[base + s_idx],
                            ));
                        }
                        let loss = compute_patch_loss(ref_feats, &cand_feats, g, &dyns, brightness);
                        (ck.clone(), loss)
                    };
                    if use_par {
                        (0..uncached.len()).into_par_iter().map(score_one).collect()
                    } else {
                        (0..uncached.len()).map(score_one).collect()
                    }
                })
            }
        } else {
            None
        };

        let evaluated: Vec<(GenomeCacheKey, f32)> = if let Some(res) = cuda_evaluated {
            res
        } else {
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
            if use_par {
                uncached.into_par_iter().map(eval_one).collect()
            } else {
                uncached.into_iter().map(eval_one).collect()
            }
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

#[allow(clippy::too_many_arguments)]
fn eval_genome_filter_pairs_ex(
    pairs: &[(SidGenome, FilterSpec)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Vec<f32> {
    if pairs.is_empty() || samples.is_empty() {
        return vec![0.0; pairs.len()];
    }
    let n_s = samples.len();
    let total_jobs = pairs.len().saturating_mul(n_s);
    if voices_mode == 1
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda.has_gpu_feature_extraction() && cuda_should_batch_note_jobs(cuda, total_jobs)
        })
    {
        let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = if use_par {
            (0..total_jobs)
                .into_par_iter()
                .map(|job_i| {
                    let p_idx = job_i / n_s;
                    let s_idx = job_i % n_s;
                    let (ref cg, ref cf) = pairs[p_idx];
                    let s = &samples[s_idx];
                    let vf = renderer.build_voice_frames(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        0.0,
                    );
                    (
                        job_i,
                        build_gpu_note_job_with_filter(&vf, cg, active_filter_opt(cf), renderer, true),
                    )
                })
                .collect()
        } else {
            let mut v = Vec::with_capacity(total_jobs);
            for (p_idx, (cg, cf)) in pairs.iter().enumerate() {
                let f_opt = active_filter_opt(cf);
                for (s_idx, s) in samples.iter().enumerate() {
                    let vf = renderer.build_voice_frames(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        0.0,
                    );
                    v.push((
                        p_idx * n_s + s_idx,
                        build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true),
                    ));
                }
            }
            v
        };
        let job_pitches: Vec<i32> = (0..total_jobs).map(|i| samples[i % n_s].midi_pitch).collect();
        let job_gates: Vec<Option<f64>> = (0..total_jobs)
            .map(|i| Some(samples[i % n_s].gate_sec as f64))
            .collect();
        if let Some(all_feats) = try_render_note_features_cuda(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            renderer,
            aa_decim,
        ) {
            let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
            let score_pair = |p_idx: usize| -> f32 {
                let base = p_idx * n_s;
                compute_patch_loss(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    &pairs[p_idx].0,
                    &dyns,
                    brightness,
                )
            };
            return if use_par {
                (0..pairs.len()).into_par_iter().map(score_pair).collect()
            } else {
                (0..pairs.len()).map(score_pair).collect()
            };
        }
    }

    let eval_one = |(cg, cf): &(SidGenome, FilterSpec)| -> f32 {
        eval_single_genome_ex(
            cg,
            samples,
            ref_feats,
            active_filter_opt(cf),
            voices_mode,
            brightness,
            renderer,
            aa_decim,
        )
    };
    if use_par {
        pairs.par_iter().map(eval_one).collect()
    } else {
        pairs.iter().map(eval_one).collect()
    }
}

#[inline]
fn cuda_sa_target_notes() -> usize {
    static TARGET: std::sync::OnceLock<usize> = std::sync::OnceLock::new();
    *TARGET.get_or_init(|| {
        std::env::var("CHIPFORGE_CUDA_SA_TARGET")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(1024)
    })
}

#[inline]
fn cuda_sa_batch_params(
    n_active: usize,
    pop: usize,
    n_samples: usize,
    plateau_patience: usize,
) -> (usize, usize) {
    let base_pop = pop.max(8);
    let per_step_base_notes = n_active
        .max(1)
        .saturating_mul(base_pop)
        .saturating_mul(n_samples.max(1));
    let target = cuda_sa_target_notes();
    let max_mult = if pop <= 1 { 8usize } else { 6usize };
    let mult = ((target + per_step_base_notes / 2) / per_step_base_notes.max(1)).clamp(1, max_mult);
    let cands_per_restart = base_pop * mult;
    let raw_adv = if pop <= 1 {
        (cands_per_restart / 2).max(1)
    } else {
        mult
    };
    let max_adv = (plateau_patience / 4).max(1);
    let step_advance = raw_adv.min(max_adv).max(1);
    (cands_per_restart, step_advance)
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
    let mut sig_best_loss = cur_loss;
    let mut restart_best_genome = cur_genome;
    let mut no_improve = 0usize;
    let mut no_sig_improve = 0usize;
    let explore_steps = (steps_per_restart / 5).max(4);
    let sig_patience = ((steps_per_restart * 15) / 100).max(6);
    if let Some(ref mut top) = top_local {
        record_top_candidate(top, cur_loss, cur_genome, 6, voices_mode, multispeed);
    }

    let use_cuda_multi = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let (eff_pop, step_advance) = if use_cuda_multi {
        let base_pop = pop.max(8);
        let n_s = samples.len().max(1);
        let target_single = (cuda_sa_target_notes() / 2).max(256);
        let mult = ((target_single + (base_pop * n_s) / 2) / (base_pop * n_s)).clamp(1, 8);
        let ep = base_pop * mult;
        let raw_adv = if pop <= 1 { (ep / 2).max(1) } else { mult };
        let sa = raw_adv.min((plateau_patience / 4).max(1)).max(1);
        (ep, sa)
    } else {
        (pop, 1usize)
    };
    let base_one_hop = pop.max(8).min(eff_pop);

    let mut step_i = 0usize;
    while step_i < steps_per_restart {
        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        let (cand_genome, loss) = if eff_pop <= 1 {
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
            let mut pop_cands = Vec::with_capacity(eff_pop);
            for m_idx in 0..eff_pop {
                let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                    generate_random_genome(rng, seed_genome, multispeed, opts)
                } else if use_cuda_multi && m_idx >= base_one_hop && (m_idx & 1) == 1 {
                    let parent = pop_cands[m_idx % base_one_hop];
                    mutate_genome_ex(&parent, rng, (temp * 0.85).max(0.20), multispeed, opts)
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
            no_improve += step_advance;
        }
        if loss < sig_best_loss - 0.002 {
            sig_best_loss = loss;
            no_sig_improve = 0;
        } else {
            no_sig_improve += step_advance;
        }

        let diff = ((loss - cur_loss) as f64).max(0.0);
        if loss <= cur_loss || rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
            cur_genome = cand_genome;
            cur_loss = loss;
        }
        if no_improve >= plateau_patience || (step_i >= explore_steps && no_sig_improve >= sig_patience) {
            break;
        }
        step_i += step_advance;
    }

    (restart_best_loss, restart_best_genome)
}

#[allow(clippy::too_many_arguments)]
fn run_sa_restarts_lockstep_cuda(
    starts: Vec<(f32, SidGenome, SmallRng)>,
    seed_genome: &SidGenome,
    steps_per_restart: usize,
    plateau_patience: usize,
    pop: usize,
    p_wild: f64,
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
    use_par: bool,
    collect_top_k: bool,
) -> Vec<(f32, SidGenome, Vec<(f32, SidGenome)>)> {
    struct RestartState {
        cur_genome: SidGenome,
        cur_loss: f32,
        restart_best_loss: f32,
        plateau_best_loss: f32,
        sig_best_loss: f32,
        restart_best_genome: SidGenome,
        no_improve: usize,
        no_sig_improve: usize,
        active: bool,
        rng: SmallRng,
        top_local: Vec<(f32, SidGenome)>,
    }

    let mut states: Vec<RestartState> = starts
        .into_iter()
        .map(|(r_loss, r_seed, rng)| {
            let mut top_local = if collect_top_k {
                Vec::with_capacity(6)
            } else {
                Vec::new()
            };
            if collect_top_k {
                record_top_candidate(&mut top_local, r_loss, r_seed, 6, voices_mode, multispeed);
            }
            RestartState {
                cur_genome: r_seed,
                cur_loss: r_loss,
                restart_best_loss: r_loss,
                plateau_best_loss: r_loss,
                sig_best_loss: r_loss,
                restart_best_genome: r_seed,
                no_improve: 0,
                no_sig_improve: 0,
                active: true,
                rng,
                top_local,
            }
        })
        .collect();

    let n_r = states.len();
    let funnel_enabled = n_r >= 6;
    let cut1 = (steps_per_restart / 4).max(1);
    let cut2 = ((steps_per_restart * 3) / 5).max(cut1 + 1);
    let keep1 = (n_r + 1) / 2;
    let keep2 = ((n_r + 3) / 4).max(2).min(keep1);
    let mut stage1_pruned = false;
    let mut stage2_pruned = false;
    let prune_funnel = |st_slice: &mut [RestartState], keep: usize| {
        let mut order: Vec<(f32, usize)> = st_slice
            .iter()
            .enumerate()
            .map(|(i, st)| (st.restart_best_loss, i))
            .collect();
        order.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
        for &(_, idx) in order.iter().skip(keep) {
            st_slice[idx].active = false;
        }
    };

    let explore_steps = (steps_per_restart / 5).max(4);
    let sig_patience = ((steps_per_restart * 15) / 100).max(6);
    let mut conv_pruned = false;
    let base_pop = pop.max(8);
    let mut step_i = 0usize;
    while step_i < steps_per_restart {
        if !conv_pruned && n_r > 2 && step_i >= explore_steps {
            let mut top2: Vec<(f32, usize)> = states
                .iter()
                .enumerate()
                .filter(|(_, s)| s.active)
                .map(|(i, s)| (s.restart_best_loss, i))
                .collect();
            top2.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
            if top2.len() >= 2 && ((top2[0].0 - top2[1].0).abs() < 0.005 || top2[0].0 < 0.03) {
                conv_pruned = true;
                for &(_, idx) in top2.iter().skip(2) {
                    states[idx].active = false;
                }
            }
        }
        if funnel_enabled && !stage1_pruned && step_i >= cut1 {
            stage1_pruned = true;
            prune_funnel(&mut states, keep1);
        }
        if funnel_enabled && !stage2_pruned && step_i >= cut2 {
            stage2_pruned = true;
            prune_funnel(&mut states, keep2);
        }

        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        let n_active = states.iter().filter(|s| s.active).count();
        if n_active == 0 {
            break;
        }
        let sub_stage = if !funnel_enabled || stage2_pruned {
            SUBSTAGE_FUNNEL_S3
        } else if stage1_pruned {
            SUBSTAGE_FUNNEL_S2
        } else {
            SUBSTAGE_FUNNEL_S1
        };
        let sub_pct = ((step_i * 100) / steps_per_restart.max(1)).min(99) as u8;
        let cur_best_l = states
            .iter()
            .map(|s| s.restart_best_loss)
            .fold(f32::INFINITY, f32::min);
        report_subprogress(
            sub_stage,
            sub_pct,
            n_active.min(255) as u8,
            n_r.min(255) as u8,
            cur_best_l,
        );
        if opts.target_loss > 0.0 && cur_best_l.is_finite() && cur_best_l <= opts.target_loss {
            break;
        }
        let (cands_per_r, step_advance) =
            cuda_sa_batch_params(n_active, pop, samples.len(), plateau_patience);

        let mut active_indices: Vec<usize> = Vec::with_capacity(n_active);
        let mut flat_cands: Vec<SidGenome> = Vec::with_capacity(n_active * cands_per_r);
        let mut local_cands: Vec<SidGenome> = Vec::with_capacity(cands_per_r);

        for (r_i, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            active_indices.push(r_i);
            local_cands.clear();
            for m_idx in 0..cands_per_r {
                let cand = if p_wild > 0.0 && st.rng.random::<f64>() < p_wild {
                    generate_random_genome(&mut st.rng, seed_genome, multispeed, opts)
                } else if m_idx >= base_pop && (m_idx & 1) == 1 {
                    let parent = local_cands[m_idx % base_pop];
                    mutate_genome_ex(&parent, &mut st.rng, (temp * 0.85).max(0.20), multispeed, opts)
                } else {
                    mutate_genome_ex(&st.cur_genome, &mut st.rng, temp, multispeed, opts)
                };
                local_cands.push(cand);
            }
            flat_cands.extend_from_slice(&local_cands);
        }

        // Evaluate all active restarts' expanded proposals together in ONE micro-batched GPU launch!
        let _ = eval_population_cached(
            &flat_cands,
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
            use_par,
        );

        for (chunk_idx, &r_i) in active_indices.iter().enumerate() {
            let base = chunk_idx * cands_per_r;
            let slice = &flat_cands[base..base + cands_per_r];
            let mut cand_genome = slice[0];
            let mut loss = eval_cache[&genome_cache_key(&cand_genome, voices_mode, multispeed)];
            for &cg in &slice[1..] {
                let l = eval_cache[&genome_cache_key(&cg, voices_mode, multispeed)];
                if l < loss {
                    loss = l;
                    cand_genome = cg;
                }
            }

            let st = &mut states[r_i];
            if collect_top_k {
                record_top_candidate(
                    &mut st.top_local,
                    loss,
                    cand_genome,
                    6,
                    voices_mode,
                    multispeed,
                );
            }
            if loss < st.restart_best_loss {
                st.restart_best_loss = loss;
                st.restart_best_genome = cand_genome;
            }
            if loss < st.plateau_best_loss - 1e-4 {
                st.plateau_best_loss = loss;
                st.no_improve = 0;
            } else {
                st.no_improve += step_advance;
            }
            if loss < st.sig_best_loss - 0.002 {
                st.sig_best_loss = loss;
                st.no_sig_improve = 0;
            } else {
                st.no_sig_improve += step_advance;
            }

            let diff = ((loss - st.cur_loss) as f64).max(0.0);
            if loss <= st.cur_loss || st.rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
                st.cur_genome = cand_genome;
                st.cur_loss = loss;
            }
            if st.no_improve >= plateau_patience
                || (step_i >= explore_steps && st.no_sig_improve >= sig_patience)
            {
                st.active = false;
            }
        }

        step_i += step_advance;
    }

    states
        .into_iter()
        .map(|st| (st.restart_best_loss, st.restart_best_genome, st.top_local))
        .collect()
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

fn cmp_genome_tiebreak(a: &SidGenome, b: &SidGenome) -> std::cmp::Ordering {
    a.ad.cmp(&b.ad)
        .then_with(|| a.sr.cmp(&b.sr))
        .then_with(|| a.gatetimer.cmp(&b.gatetimer))
        .then_with(|| a.firstwave.cmp(&b.firstwave))
        .then_with(|| a.role_ch.cmp(&b.role_ch))
        .then_with(|| a.has_vib.cmp(&b.has_vib))
        .then_with(|| a.vibdelay.cmp(&b.vibdelay))
        .then_with(|| a.vib_cmp.cmp(&b.vib_cmp))
        .then_with(|| a.vib_shift.cmp(&b.vib_shift))
        .then_with(|| a.wt_len.cmp(&b.wt_len))
        .then_with(|| a.wt_loop.cmp(&b.wt_loop))
        .then_with(|| a.wt_wave.cmp(&b.wt_wave))
        .then_with(|| a.wt_note.cmp(&b.wt_note))
        .then_with(|| a.pt_init.cmp(&b.pt_init))
        .then_with(|| a.pt_att_ticks.cmp(&b.pt_att_ticks))
        .then_with(|| a.pt_att_delta.cmp(&b.pt_att_delta))
        .then_with(|| a.pt_lfo_ticks.cmp(&b.pt_lfo_ticks))
        .then_with(|| a.pt_lfo_speed.cmp(&b.pt_lfo_speed))
        .then_with(|| a.ring_mod_ratio.total_cmp(&b.ring_mod_ratio))
        .then_with(|| a.max_gate_sec.total_cmp(&b.max_gate_sec))
        .then_with(|| a.dur_rows.cmp(&b.dur_rows))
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
    // Speedup 2: Main coarse sweep and SA restarts run without expensive AA decimation;
    // only CoordPolish / 48kPolish evaluate with AA decimation when enabled.
    let search_aa_decimation = false;
    let use_fine_rescore = !samples.is_empty() && (iterations >= 200 || ref_feats.iter().any(|rf| rf.fine_am_ring > 0.06));
    let collect_top_k = top_k > 1 || use_fine_rescore;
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
        search_aa_decimation,
    );
    eval_cache.insert(genome_cache_key(seed_genome, voices_mode, multispeed), init_loss);

    let mut global_best_genome = *seed_genome;
    let mut global_best_loss = init_loss;
    report_subprogress(
        SUBSTAGE_COARSE_SWEEP,
        0,
        (opts.restarts).max(1),
        (opts.restarts).max(1),
        global_best_loss,
    );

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
    if sweep_candidates.len() > 1 {
        let _ = eval_population_cached(
            &sweep_candidates[1..],
            &mut eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            search_aa_decimation,
            use_par,
        );
    }

    let mut scored_seeds: Vec<(f32, usize, SidGenome)> = Vec::with_capacity(sweep_candidates.len());
    scored_seeds.push((init_loss, 0, *seed_genome));
    for (idx, &sw_cand) in sweep_candidates[1..].iter().enumerate() {
        let sw_loss = eval_cache[&genome_cache_key(&sw_cand, voices_mode, multispeed)];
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
    let pop = (opts.population as usize).max(1);
    let lockstep_cuda = voices_mode == 1
        && !samples.is_empty()
        && n_restarts > 1
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda.has_gpu_feature_extraction()
                && cuda_should_batch_note_jobs(
                    cuda,
                    n_restarts.saturating_mul(pop.max(8)).saturating_mul(samples.len()),
                )
        });

    let rem_budget = if opts.sweep_counts_in_budget == 0 {
        iterations.max(24)
    } else {
        iterations.saturating_sub(sweep_candidates.len()).max(24)
    };
    let polish_pct = (opts.polish_pct as usize).min(100);
    let polish_budget = (rem_budget * polish_pct / 100).max(12);
    let anneal_budget = rem_budget.saturating_sub(polish_budget).max(12);
    // For >= 8 restarts under the CUDA 3-stage Successive-Halving funnel, divide budget by
    // effective weighted active restarts (~50% of n_restarts) so finalists keep deep cooling.
    let budget_restarts = if opts.parallel_restarts != 0 && lockstep_cuda && n_restarts >= 8 {
        ((n_restarts + 1) / 2).max(4)
    } else {
        n_restarts.max(1)
    };
    let steps_per_restart = (anneal_budget / budget_restarts).max(10);
    let plateau_patience = (steps_per_restart / 2).max(10);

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

    if opts.parallel_restarts != 0 && lockstep_cuda {
        let starts: Vec<(f32, SidGenome, SmallRng)> = (0..n_restarts)
            .map(|r_i| {
                let (r_loss, _, r_seed) = scored_seeds[r_i];
                let r_rng = SmallRng::seed_from_u64(
                    task_seed.wrapping_add(7919u64.wrapping_mul(r_i as u64)),
                );
                (r_loss, r_seed, r_rng)
            })
            .collect();
        let lockstep_results = run_sa_restarts_lockstep_cuda(
            starts,
            seed_genome,
            steps_per_restart,
            plateau_patience,
            pop,
            p_wild,
            &mut eval_cache,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            search_aa_decimation,
            use_par,
            collect_top_k,
        );
        for (best_l, best_g, top_local) in lockstep_results {
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                cand_pool.extend(top_local);
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }
    } else if opts.parallel_restarts != 0 {
        let base_cache = &eval_cache;
        let sa_done = std::sync::atomic::AtomicUsize::new(0);
        let sa_best_bits = std::sync::atomic::AtomicU32::new(global_best_loss.to_bits());
        report_subprogress(
            SUBSTAGE_FUNNEL_S1,
            0,
            n_restarts.min(255) as u8,
            n_restarts.min(255) as u8,
            global_best_loss,
        );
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
                search_aa_decimation,
                top_local.as_mut(),
            );
            let done = sa_done.fetch_add(1, std::sync::atomic::Ordering::Relaxed) + 1;
            let mut cur_bits = sa_best_bits.load(std::sync::atomic::Ordering::Relaxed);
            while best_l < f32::from_bits(cur_bits) {
                match sa_best_bits.compare_exchange_weak(
                    cur_bits,
                    best_l.to_bits(),
                    std::sync::atomic::Ordering::Relaxed,
                    std::sync::atomic::Ordering::Relaxed,
                ) {
                    Ok(_) => break,
                    Err(actual) => cur_bits = actual,
                }
            }
            let best_so_far = f32::from_bits(sa_best_bits.load(std::sync::atomic::Ordering::Relaxed));
            let pct = ((done * 100) / n_restarts.max(1)).min(99) as u8;
            report_subprogress(
                SUBSTAGE_FUNNEL_S1,
                pct,
                n_restarts.min(255) as u8,
                n_restarts.min(255) as u8,
                best_so_far,
            );
            (best_l, r_i, best_g, new_entries, top_local.unwrap_or_default())
        };
        let first_batch_end = n_restarts.min(2);
        let first_results: Vec<(f32, usize, SidGenome, Vec<(GenomeCacheKey, f32)>, Vec<(f32, SidGenome)>)> =
            if use_par {
                (0..first_batch_end).into_par_iter().map(run_restart).collect()
            } else {
                (0..first_batch_end).map(run_restart).collect()
            };

        let mut first_losses: Vec<f32> = Vec::with_capacity(2);
        let mut pending_entries: Vec<(GenomeCacheKey, f32)> = Vec::new();
        for (best_l, _r_i, best_g, new_entries, top_local) in first_results {
            first_losses.push(best_l);
            pending_entries.extend(new_entries);
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                cand_pool.extend(top_local);
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }

        let skip_remaining = first_losses.len() >= 2
            && ((first_losses[0] - first_losses[1]).abs() < 0.005
                || global_best_loss < 0.03
                || (opts.target_loss > 0.0 && global_best_loss.is_finite() && global_best_loss <= opts.target_loss));

        if !skip_remaining && n_restarts > first_batch_end {
            let restart_results: Vec<(f32, usize, SidGenome, Vec<(GenomeCacheKey, f32)>, Vec<(f32, SidGenome)>)> =
                if use_par {
                    (first_batch_end..n_restarts).into_par_iter().map(run_restart).collect()
                } else {
                    (first_batch_end..n_restarts).map(run_restart).collect()
                };

            // Merge deterministically by (loss, restart index)
            for (best_l, _r_i, best_g, new_entries, top_local) in restart_results {
                pending_entries.extend(new_entries);
                if collect_top_k {
                    cand_pool.push((best_l, best_g));
                    cand_pool.extend(top_local);
                }
                if best_l < global_best_loss {
                    global_best_loss = best_l;
                    global_best_genome = best_g;
                }
            }
        }
        for (ck, v) in pending_entries {
            eval_cache.insert(ck, v);
        }
    } else {
        report_subprogress(
            SUBSTAGE_FUNNEL_S1,
            0,
            n_restarts.min(255) as u8,
            n_restarts.min(255) as u8,
            global_best_loss,
        );
        let mut restart_losses: Vec<f32> = Vec::with_capacity(n_restarts);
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
                search_aa_decimation,
                top_local.as_mut(),
            );
            restart_losses.push(best_l);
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
            let pct = (((r_i + 1) * 100) / n_restarts.max(1)).min(99) as u8;
            report_subprogress(
                SUBSTAGE_FUNNEL_S1,
                pct,
                n_restarts.min(255) as u8,
                n_restarts.min(255) as u8,
                global_best_loss,
            );
            if opts.target_loss > 0.0 && global_best_loss.is_finite() && global_best_loss <= opts.target_loss {
                break;
            }
            if restart_losses.len() >= 2
                && ((restart_losses[0] - restart_losses[1]).abs() < 0.005 || global_best_loss < 0.03)
            {
                break;
            }
        }
    }

    let mut polish_rng = if opts.parallel_restarts != 0 {
        SmallRng::seed_from_u64(task_seed ^ 0xD1B5_4A32_D192_ED03)
    } else {
        rng
    };

    let use_cuda_polish = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let (eff_polish_pop, polish_step_adv) = if use_cuda_polish {
        let ep = (384 / samples.len().max(1)).clamp(pop.max(16), 96);
        let adv = (ep / pop.max(1)).clamp(1, 7);
        (ep, adv)
    } else {
        (pop, 1usize)
    };

    let mut no_improve_polish = 0usize;
    let mut polish_step = 0usize;
    while polish_step < polish_budget {
        let pol_pct = ((polish_step * 100) / polish_budget.max(1)).min(99) as u8;
        report_subprogress(SUBSTAGE_LOCAL_POLISH, pol_pct, 1, 1, global_best_loss);
        let (cand_genome, loss) = if eff_polish_pop <= 1 {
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
                    search_aa_decimation,
                );
                eval_cache.insert(ck, v);
                v
            };
            (cand, l)
        } else {
            let mut pop_cands = Vec::with_capacity(eff_polish_pop);
            for _ in 0..eff_polish_pop {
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
                search_aa_decimation,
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
            no_improve_polish += polish_step_adv;
        }
        if no_improve_polish >= 14 {
            break;
        }
        polish_step += polish_step_adv;
    }

    let coord_aa_decimation = if opts.enable_48k_polish != 0 {
        false
    } else {
        aa_decimation
    };
    if opts.enable_coord_polish != 0 {
        if coord_aa_decimation {
            eval_cache.clear();
            global_best_loss = eval_single_genome_ex(
                &global_best_genome,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                brightness,
                renderer,
                true,
            );
            eval_cache.insert(
                genome_cache_key(&global_best_genome, voices_mode, multispeed),
                global_best_loss,
            );
        }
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
            coord_aa_decimation,
        );
        if coord_l < global_best_loss {
            global_best_loss = coord_l;
            global_best_genome = coord_g;
        }
    }

    // Adaptive extra-restarts for hard tonal instruments (best_loss > 0.40, restarts >= 2):
    // launch 3 deterministic rescue restarts with wider ADSR/wave/PW/vibrato exploration.
    if global_best_loss > 0.40 && opts.restarts >= 2 {
        let rescue_count = 3usize;
        let rescue_steps = steps_per_restart.max(80);
        let rescue_patience = (rescue_steps / 2).max(16);
        let rescue_p_wild = (p_wild * 2.5).max(0.20).min(0.60);
        let lockstep_rescue_cuda = voices_mode == 1
            && !samples.is_empty()
            && crate::cuda_backend::cuda_microbatch_enabled()
            && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
                cuda.has_gpu_feature_extraction()
                    && cuda_should_batch_note_jobs(
                        cuda,
                        rescue_count.saturating_mul(pop.max(8)).saturating_mul(samples.len()),
                    )
            });

        let mut rescue_improved = false;
        if lockstep_rescue_cuda {
            let mut rescue_rngs = Vec::with_capacity(rescue_count);
            let mut rescue_inits = Vec::with_capacity(rescue_count);
            for r_k in 0..rescue_count {
                let r_seed_u64 = task_seed
                    ^ 0xA5A5_5A5A_1364_0001u64
                        .wrapping_add((r_k as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15));
                let mut r_rng = SmallRng::seed_from_u64(r_seed_u64);
                let rescue_init = match r_k {
                    0 => mutate_genome_ex(&global_best_genome, &mut r_rng, 0.65, multispeed, opts),
                    1 => {
                        let idx = (n_restarts + 1).min(scored_seeds.len().saturating_sub(1));
                        mutate_genome_ex(&scored_seeds[idx].2, &mut r_rng, 0.55, multispeed, opts)
                    }
                    _ => generate_random_genome(&mut r_rng, seed_genome, multispeed, opts),
                };
                rescue_rngs.push(r_rng);
                rescue_inits.push(rescue_init);
            }
            let _ = eval_population_cached(
                &rescue_inits,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                use_par,
            );
            let starts: Vec<(f32, SidGenome, SmallRng)> = rescue_inits
                .into_iter()
                .zip(rescue_rngs.into_iter())
                .map(|(init_g, r_rng)| {
                    let init_l = eval_cache[&genome_cache_key(&init_g, voices_mode, multispeed)];
                    (init_l, init_g, r_rng)
                })
                .collect();
            let rescue_results = run_sa_restarts_lockstep_cuda(
                starts,
                seed_genome,
                rescue_steps,
                rescue_patience,
                pop,
                rescue_p_wild,
                &mut eval_cache,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                opts,
                search_aa_decimation,
                use_par,
                collect_top_k,
            );
            for (rl, rg, top_local) in rescue_results {
                if collect_top_k {
                    cand_pool.push((rl, rg));
                    cand_pool.extend(top_local);
                }
                if rl < global_best_loss {
                    global_best_loss = rl;
                    global_best_genome = rg;
                    rescue_improved = true;
                }
            }
        } else {
        let base_cache = &eval_cache;
        let run_rescue = |r_k: usize| {
            let r_seed_u64 = task_seed
                ^ 0xA5A5_5A5A_1364_0001u64.wrapping_add((r_k as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15));
            let mut r_rng = SmallRng::seed_from_u64(r_seed_u64);
            let rescue_init = match r_k {
                0 => mutate_genome_ex(&global_best_genome, &mut r_rng, 0.65, multispeed, opts),
                1 => {
                    let idx = (n_restarts + 1).min(scored_seeds.len().saturating_sub(1));
                    mutate_genome_ex(&scored_seeds[idx].2, &mut r_rng, 0.55, multispeed, opts)
                }
                _ => generate_random_genome(&mut r_rng, seed_genome, multispeed, opts),
            };
            let mut local_cache = base_cache.clone();
            let r_init_loss = eval_single_genome_ex(
                &rescue_init,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                brightness,
                renderer,
                search_aa_decimation,
            );
            local_cache.insert(
                genome_cache_key(&rescue_init, voices_mode, multispeed),
                r_init_loss,
            );
            let mut new_entries = Vec::new();
            let mut top_local = if collect_top_k {
                Some(Vec::with_capacity(6))
            } else {
                None
            };
            let (rl, rg) = run_sa_restart(
                r_init_loss,
                rescue_init,
                seed_genome,
                rescue_steps,
                rescue_patience,
                pop,
                rescue_p_wild,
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
                search_aa_decimation,
                top_local.as_mut(),
            );
            (rl, r_k, rg, new_entries, top_local.unwrap_or_default())
        };
        let rescue_results: Vec<_> = if use_par {
            (0..rescue_count).into_par_iter().map(run_rescue).collect()
        } else {
            (0..rescue_count).map(run_rescue).collect()
        };
        for (rl, _rk, rg, new_entries, top_local) in rescue_results {
            for (ck, v) in new_entries {
                eval_cache.insert(ck, v);
            }
            if collect_top_k {
                cand_pool.push((rl, rg));
                cand_pool.extend(top_local);
            }
            if rl < global_best_loss {
                global_best_loss = rl;
                global_best_genome = rg;
                rescue_improved = true;
            }
        }
        }
        if rescue_improved && opts.enable_coord_polish != 0 {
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
    }

    if !collect_top_k {
        return (init_loss, global_best_loss, global_best_genome, Vec::new());
    }

    cand_pool.push((global_best_loss, global_best_genome));
    cand_pool.sort_by(|a, b| {
        a.0.total_cmp(&b.0)
            .then_with(|| cmp_genome_tiebreak(&a.1, &b.1))
    });

    if use_fine_rescore {
        // Coarse-to-Fine Stage 2: rescore top 8 distinct candidates with 1.45 ms fine AM ringing check
        let mut fine_pool: Vec<(f32, SidGenome)> = Vec::with_capacity(8);
        let mut seen_fine: HashSet<GenomeCacheKey> = HashSet::new();
        for (base_l, g) in cand_pool.iter().copied() {
            if fine_pool.len() >= 8 {
                break;
            }
            if seen_fine.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                let mut cand_feats = Vec::with_capacity(samples.len());
                for s in samples {
                    let (wav_c, ep_c) = renderer.synthesize_genome_ex(
                        &g,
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
                        ep_c,
                    ));
                }
                let fine_pen = crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats);
                fine_pool.push((base_l + fine_pen, g));
            }
        }
        if !fine_pool.is_empty() {
            fine_pool.sort_by(|a, b| {
                a.0.total_cmp(&b.0)
                    .then_with(|| cmp_genome_tiebreak(&a.1, &b.1))
            });
            global_best_loss = fine_pool[0].0;
            global_best_genome = fine_pool[0].1;
            if top_k <= 1 {
                return (init_loss, global_best_loss, global_best_genome, Vec::new());
            }
            let mut top_unique = Vec::with_capacity(top_k);
            let mut seen_top: HashSet<GenomeCacheKey> = HashSet::new();
            for (_, g) in fine_pool {
                if top_unique.len() >= top_k {
                    break;
                }
                if seen_top.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                    top_unique.push(g);
                }
            }
            for (_, g) in cand_pool {
                if top_unique.len() >= top_k {
                    break;
                }
                if seen_top.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                    top_unique.push(g);
                }
            }
            return (init_loss, global_best_loss, global_best_genome, top_unique);
        }
    }

    if top_k <= 1 {
        return (init_loss, global_best_loss, global_best_genome, Vec::new());
    }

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
    report_subprogress(SUBSTAGE_COORD_POLISH, 0, 1, 1, best_loss);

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

        // 2. Decay D (0..=15) - skip when Sustain == 15 (100%), as Decay has zero physical effect
        if ((best.sr >> 4) & 0x0F) < 15 {
            let d_cands: Vec<SidGenome> = (0u8..=15u8)
                .map(|d| {
                    let mut c = best;
                    c.ad = (c.ad & 0xF0) | d;
                    finalize_adsr(&mut c);
                    c
                })
                .collect();
            improved |= eval_axis(d_cands, &mut best, &mut best_loss);
        }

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

    let coalesce_cuda = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());

    // Continuous PW / LFO / Vibrato polish
    if genome_uses_pulse(&best) {
        if coalesce_cuda {
            let pw_offsets = [-384i32, -256, -192, -128, -96, -64, -32, -16, -8, 8, 16, 32, 64, 96, 128, 192, 256, 384];
            let pw_cands: Vec<SidGenome> = pw_offsets
                .iter()
                .map(|&d| {
                    let mut c = best;
                    c.pt_init = ((c.pt_init as i32) + d).clamp(0x0040, 0x0FC0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            if eval_axis(pw_cands, &mut best, &mut best_loss) {
                let fine_cands: Vec<SidGenome> = [-24i32, -16, -8, -4, 4, 8, 16, 24]
                    .iter()
                    .map(|&d| {
                        let mut c = best;
                        c.pt_init = ((c.pt_init as i32) + d).clamp(0x0040, 0x0FC0) as u16;
                        sanitize_pulsetable(&mut c);
                        c
                    })
                    .collect();
                eval_axis(fine_cands, &mut best, &mut best_loss);
            }
        } else {
            for step in [128i32, 32, 8] {
                let pw_cands: Vec<SidGenome> = [-3i32, -2, -1, 1, 2, 3]
                    .iter()
                    .map(|&k| {
                        let mut c = best;
                        c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0040, 0x0FC0) as u16;
                        sanitize_pulsetable(&mut c);
                        c
                    })
                    .collect();
                eval_axis(pw_cands, &mut best, &mut best_loss);
            }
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
        let max_note_frames: i32 = samples
            .iter()
            .map(|s| (((s.gate_sec + 0.25) * 50.0) * (ms_scale.max(1.0) as f32)).ceil() as i32)
            .max()
            .unwrap_or(100);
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

        if (best.vibdelay > 0 || best.has_vib != 0) && (best.vibdelay as i32) < max_note_frames {
            if coalesce_cuda {
                let mut vib_cands = Vec::with_capacity(10);
                for sh in 2u8..=7u8 {
                    let mut c = best;
                    c.vib_shift = sh;
                    vib_cands.push(c);
                }
                for &cmp in &[2u8, 4, 6, 8] {
                    let mut c = best;
                    c.vib_cmp = cmp;
                    vib_cands.push(c);
                }
                eval_axis(vib_cands, &mut best, &mut best_loss);
            } else {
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
    report_subprogress(SUBSTAGE_COORD_POLISH, 0, 1, 1, best_loss);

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
        let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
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

    if ((best.sr >> 4) & 0x0F) < 15 {
        let d_cands: Vec<SidGenome> = (0u8..=15u8)
            .map(|d| {
                let mut c = best;
                c.ad = (c.ad & 0xF0) | d;
                finalize_adsr(&mut c);
                c
            })
            .collect();
        eval_axis(d_cands, &mut best, &mut best_loss);
    }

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
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0040, 0x0FC0) as u16;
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

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let use_par = should_use_rayon(max_inner_threads);
    report_subprogress(SUBSTAGE_FILTER_GRID, 0, 1, 1, f32::INFINITY);

    // For smaller / single-genome filter grids (< cuda_batch_threshold()), skip CPU dry pre-rendering
    // and evaluate fused Stage 2b note features directly via the cross-worker micro-batcher.
    let n_s = samples.len();
    let n_f = filters.len();
    let total_fused_jobs = n_f.saturating_mul(n_s);
    if voices_mode == 1
        && n_f.saturating_mul(genomes.len()) < crate::cuda_backend::cuda_batch_threshold()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda.has_gpu_feature_extraction()
                && cuda_should_batch_note_jobs(cuda, total_fused_jobs)
        })
    {
        let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
            .iter()
            .enumerate()
            .map(|(i, s)| {
                let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[i] };
                renderer.build_voice_frames(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    0.0,
                )
            })
            .collect();

        let mut jobs_with_idx = Vec::with_capacity(total_fused_jobs);
        let mut job_pitches = Vec::with_capacity(total_fused_jobs);
        let mut job_gates = Vec::with_capacity(total_fused_jobs);
        for f_idx in 0..n_f {
            let f_opt = active_filter_opt(&filters[f_idx]);
            for s_idx in 0..n_s {
                let job_i = f_idx * n_s + s_idx;
                let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[s_idx] };
                jobs_with_idx.push((
                    job_i,
                    build_gpu_note_job_with_filter(
                        &vf_cache[s_idx],
                        g,
                        f_opt,
                        renderer,
                        true,
                    ),
                ));
                job_pitches.push(samples[s_idx].midi_pitch);
                job_gates.push(Some(samples[s_idx].gate_sec as f64));
            }
        }

        if let Some(all_feats) = try_render_note_features_cuda(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            renderer,
            aa_decimation,
        ) {
            let g0 = &genomes[0];
            let score_filter = |f_idx: usize| -> f32 {
                let base = f_idx * n_s;
                compute_patch_loss(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    g0,
                    &dyns,
                    brightness,
                )
            };
            return if use_par {
                (0..n_f).into_par_iter().map(score_filter).collect()
            } else {
                (0..n_f).map(score_filter).collect()
            };
        }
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

    if voices_mode == 1
        && filters.len().saturating_mul(genomes.len()) >= crate::cuda_backend::cuda_batch_threshold()
    {
        if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
            let os = if aa_decimation { 4usize } else { 1usize };
            let use_stage2b = cuda.has_gpu_feature_extraction();

            if use_stage2b && samples.len() > 1 {
                let mut nf_buckets: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
                for (s_idx, dc) in dry_cache.iter().enumerate() {
                    nf_buckets.entry(dc.1.max(1)).or_default().push(s_idx);
                }
                let n_f = filters.len();
                let mut per_sample_feats: Vec<Option<Vec<AudioFeatures>>> = vec![None; samples.len()];
                let mut fg_ok = true;
                for (nf, s_indices) in nf_buckets {
                    let m_dry = s_indices.len();
                    let mut local_dry_refs: Vec<&[f32]> = Vec::with_capacity(m_dry);
                    let mut n_out_common = 0usize;
                    for &s_idx in &s_indices {
                        local_dry_refs.push(dry_cache[s_idx].0.as_slice());
                        n_out_common = dry_cache[s_idx].0.len() / os;
                    }
                    let same_out_len = s_indices
                        .iter()
                        .all(|&s_idx| dry_cache[s_idx].0.len() / os == n_out_common);
                    if !same_out_len || n_out_common == 0 {
                        fg_ok = false;
                        break;
                    }

                    let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                        .iter()
                        .map(|fspec| {
                            if fspec.filt_enabled != 0 {
                                let (cut, res, fmode) =
                                    renderer.compute_filter_frames_raw(Some(fspec), nf);
                                (cut, res, fmode, true)
                            } else {
                                (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                            }
                        })
                        .collect();

                    let bucket_jobs = m_dry * n_f;
                    let mut b_frames = Vec::with_capacity(bucket_jobs);
                    let mut b_dry_idx = Vec::with_capacity(bucket_jobs);
                    let mut b_ep = Vec::with_capacity(bucket_jobs);
                    let mut b_trim = Vec::with_capacity(bucket_jobs);
                    let mut b_pitches = Vec::with_capacity(bucket_jobs);
                    let mut b_gates = Vec::with_capacity(bucket_jobs);

                    for (local_d, &s_idx) in s_indices.iter().enumerate() {
                        let (_, _, has_t0, env_peak, g) = dry_cache[s_idx];
                        let voice_bit = 1u8 << (g.role_ch & 0x07);
                        let s = &samples[s_idx];
                        for f_idx in 0..n_f {
                            let mut ff = filter_frame_cache[f_idx].clone();
                            ff.3 = ff.3 && (filters[f_idx].filt_voice_mask & voice_bit) != 0;
                            b_frames.push(ff);
                            b_dry_idx.push(local_d as i32);
                            b_ep.push(env_peak);
                            b_trim.push(has_t0);
                            b_pitches.push(s.midi_pitch);
                            b_gates.push(Some(s.gate_sec as f64));
                        }
                    }

                    match cuda.apply_multi_dry_filter_grid_features_batch_ex(
                        &local_dry_refs,
                        &b_dry_idx,
                        &b_ep,
                        &b_trim,
                        &b_pitches,
                        &b_gates,
                        nf,
                        renderer.samples_per_frame,
                        &b_frames,
                        n_out_common,
                        renderer.sr,
                        renderer.is_6581,
                        aa_decimation,
                        true,
                    ) {
                        Ok(feats) => {
                            for (local_d, &s_idx) in s_indices.iter().enumerate() {
                                let start = local_d * n_f;
                                per_sample_feats[s_idx] = Some(feats[start..start + n_f].to_vec());
                            }
                        }
                        Err(_) => {
                            fg_ok = false;
                            break;
                        }
                    }
                }
                if fg_ok {
                    if let Some(psf) = per_sample_feats.into_iter().collect::<Option<Vec<_>>>() {
                        let score_filter = |f_idx: usize| -> f32 {
                            let mut cand_feats = Vec::with_capacity(samples.len());
                            for i in 0..samples.len() {
                                cand_feats.push(psf[i][f_idx].clone());
                            }
                            compute_patch_loss(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness)
                        };
                        return if use_par {
                            (0..filters.len()).into_par_iter().map(score_filter).collect()
                        } else {
                            (0..filters.len()).map(score_filter).collect()
                        };
                    }
                }
            }

            let mut per_sample_feats: Vec<Vec<AudioFeatures>> = Vec::with_capacity(samples.len());
            let mut per_sample_wavs: Vec<Vec<Vec<f32>>> = Vec::with_capacity(samples.len());
            let mut cuda_ok = true;
            for (s_idx, (ref dry, n_frames, has_t0, env_peak, g)) in dry_cache.iter().enumerate() {
                let voice_bit = 1u8 << (g.role_ch & 0x07);
                let filter_frames: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                    .iter()
                    .map(|fspec| {
                        let voice_filtered =
                            fspec.filt_enabled != 0 && (fspec.filt_voice_mask & voice_bit) != 0;
                        if voice_filtered {
                            let (cut, res, fmode) =
                                renderer.compute_filter_frames_raw(Some(fspec), *n_frames);
                            (cut, res, fmode, true)
                        } else {
                            (
                                vec![0xFF; *n_frames],
                                vec![0; *n_frames],
                                vec![0x90; *n_frames],
                                false,
                            )
                        }
                    })
                    .collect();
                let n_out_samples = dry.len() / os;
                if use_stage2b {
                    match cuda.apply_filter_grid_features_batch_ex(
                        dry,
                        *n_frames,
                        renderer.samples_per_frame,
                        &filter_frames,
                        n_out_samples,
                        renderer.sr,
                        samples[s_idx].midi_pitch,
                        Some(samples[s_idx].gate_sec as f64),
                        *env_peak,
                        renderer.is_6581,
                        aa_decimation,
                        *has_t0,
                        true,
                    ) {
                        Ok(feats) => {
                            per_sample_feats.push(feats);
                            continue;
                        }
                        Err(_) => {
                            // Fall back cleanly to Stage 2a waveform D2H if feature bounds exceeded
                        }
                    }
                }
                match cuda.apply_filter_grid_batch_ex(
                    dry,
                    *n_frames,
                    renderer.samples_per_frame,
                    &filter_frames,
                    n_out_samples,
                    renderer.sr,
                    renderer.is_6581,
                    aa_decimation,
                    *has_t0,
                    true,
                ) {
                    Ok(wavs) => per_sample_wavs.push(wavs),
                    Err(_) => {
                        cuda_ok = false;
                        break;
                    }
                }
            }
            if cuda_ok && per_sample_feats.len() == samples.len() {
                let score_filter = |f_idx: usize| -> f32 {
                    let mut cand_feats = Vec::with_capacity(samples.len());
                    for i in 0..samples.len() {
                        cand_feats.push(per_sample_feats[i][f_idx].clone());
                    }
                    compute_patch_loss(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness)
                };
                return if use_par {
                    (0..filters.len()).into_par_iter().map(score_filter).collect()
                } else {
                    (0..filters.len()).map(score_filter).collect()
                };
            }
            if cuda_ok && per_sample_wavs.len() == samples.len() {
                let score_filter = |f_idx: usize| -> f32 {
                    let mut cand_feats = Vec::with_capacity(samples.len());
                    for (i, s) in samples.iter().enumerate() {
                        let env_peak = dry_cache[i].3;
                        cand_feats.push(compute_audio_features(
                            &per_sample_wavs[i][f_idx],
                            renderer.sr,
                            s.midi_pitch,
                            Some(s.gate_sec as f64),
                            env_peak,
                        ));
                    }
                    compute_patch_loss(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness)
                };
                return if use_par {
                    (0..filters.len()).into_par_iter().map(score_filter).collect()
                } else {
                    (0..filters.len()).map(score_filter).collect()
                };
            }
        }
    }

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
    if use_par {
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

pub(crate) fn build_preferred_filter_grid() -> Vec<FilterSpec> {
    let mut grid = Vec::with_capacity(144);
    // 1. Static LP across cutoffs (starting low at 0x10, 0x18) and 4-bit resonances
    for &cut in &[0x10u8, 0x18, 0x24, 0x38, 0x50, 0x6C, 0x8C, 0xB4] {
        for &res in &[1u8, 4, 8, 12] {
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
    // 2. Dynamic LP closing attack-decay sweeps (Piano/Pluck/Brass bite)
    for &start_cut in &[0x88u8, 0xB8, 0xE0] {
        for &ticks in &[8u8, 16] {
            for &step in &[-4i8, -8, -12] {
                let mut fs = FilterSpec {
                    filt_enabled: 1,
                    filt_mode: 0x90,
                    filt_cutoff: 0x20,
                    filt_res: 3,
                    filt_voice_mask: 0x07,
                    filt_env_start: start_cut,
                    filt_env_ticks: ticks,
                    filt_env_step: step,
                    ..FilterSpec::default()
                };
                crate::shared_opt::sanitize_filter_spec(&mut fs);
                grid.push(fs);
            }
        }
    }
    // 3. Dynamic LP opening sweeps (filt_env_step > 0 for swelling Brass/Strings/Pads)
    for &start_cut in &[0x18u8, 0x30] {
        for &ticks in &[12u8, 24] {
            for &step in &[3i8, 6, 10] {
                let sustain_cut =
                    ((start_cut as i32) + (ticks as i32) * (step as i32)).clamp(0x18, 0xE8) as u8;
                grid.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: 0x90,
                    filt_cutoff: sustain_cut,
                    filt_res: 4,
                    filt_voice_mask: 0x07,
                    filt_env_start: start_cut,
                    filt_env_ticks: ticks,
                    filt_env_step: step,
                    ..FilterSpec::default()
                });
            }
        }
    }
    // 4. Static BP across cutoffs and 4-bit resonances (Vocal/Oboe/Formant)
    for &cut in &[0x28u8, 0x40, 0x58, 0x74, 0x94, 0xB8] {
        for &res in &[1u8, 4, 8, 12] {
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
    // 5. Dynamic BP closing & opening formant sweeps
    for &start_cut in &[0xA0u8, 0xD0] {
        for &step in &[-4i8, -8] {
            let mut fs = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: 0x48,
                filt_res: 6,
                filt_voice_mask: 0x07,
                filt_env_start: start_cut,
                filt_env_ticks: 14,
                filt_env_step: step,
                ..FilterSpec::default()
            };
            crate::shared_opt::sanitize_filter_spec(&mut fs);
            grid.push(fs);
        }
    }
    for &start_cut in &[0x18u8, 0x30] {
        for &step in &[3i8, 6] {
            let sustain_cut = ((start_cut as i32) + 16 * (step as i32)).clamp(0x28, 0xD8) as u8;
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: sustain_cut,
                filt_res: 6,
                filt_voice_mask: 0x07,
                filt_env_start: start_cut,
                filt_env_ticks: 16,
                filt_env_step: step,
                ..FilterSpec::default()
            });
        }
    }
    // 6. Combined LP+BP (0xB0)
    for &cut in &[0x14u8, 0x24, 0x3C, 0x58, 0x78, 0xA0] {
        for &res in &[1u8, 4, 8, 12] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xB0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 7. Static HP (0xC0) & Combined HP+BP (0xE0)
    for &cut in &[0x18u8, 0x30, 0x50, 0x78] {
        for &res in &[1u8, 4, 8] {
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
    for &cut in &[0x20u8, 0x38, 0x58, 0x80] {
        for &res in &[2u8, 6, 10] {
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
    // 8. Notch (0xD0 LP+HP) & All-Sum (0xF0 LP+BP+HP)
    for &cut in &[0x28u8, 0x48, 0x6C, 0x94] {
        for &res in &[2u8, 6, 10] {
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
    for &cut in &[0x38u8, 0x60, 0x88] {
        for &res in &[4u8, 9] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xF0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 9. Dynamic envelopes for LP+BP (0xB0), HP (0xC0), HP+BP (0xE0), Notch (0xD0)
    for &(mode, start_c, ticks, step) in &[
        (0xB0u8, 0x98u8, 12u8, -6i8),
        (0xB0, 0x20, 14, 5),
        (0xC0, 0x90, 10, -7),
        (0xE0, 0xA0, 10, -7),
        (0xD0, 0xA8, 12, -6),
    ] {
        let mut fs = FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_res: 5,
            filt_voice_mask: 0x07,
            filt_env_start: start_c,
            filt_env_ticks: ticks,
            filt_env_step: step,
            ..FilterSpec::default()
        };
        crate::shared_opt::sanitize_filter_spec(&mut fs);
        grid.push(fs);
    }
    // 10. Filter-LFO presets (Pads, Choirs, Rotary Organs, FX)
    for &(mode, cut, res, lt, ls) in &[
        (0x90u8, 0x48u8, 5u8, 12u8, 3u8),
        (0xA0, 0x60, 7, 10, 4),
        (0xB0, 0x54, 6, 14, 3),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut,
            filt_res: res,
            filt_voice_mask: 0x07,
            filt_lfo_ticks: lt,
            filt_lfo_speed: ls,
            ..FilterSpec::default()
        });
    }
    // 11. 2-Stage GT2 Filter Tables (DRY attack bypass -> LP/BP body)
    for &(delay, s2_mode, s2_cut, s2_res) in &[
        (1u8, 0x90u8, 0x44u8, 4u8),
        (2, 0x90, 0x54, 5),
        (1, 0xA0, 0x68, 6),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x00,
            filt_cutoff: 0x80,
            filt_res: 0,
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

fn eval_multi_genome_filter_grid_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    filter_bases: &[SidGenome],
    filters: &[FilterSpec],
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    max_inner_threads: u8,
) -> Vec<(usize, usize, f32)> {
    let n_b = filter_bases.len();
    let n_f = filters.len();
    let n_s = samples.len();
    if n_b == 0 || n_f == 0 || n_s == 0 {
        return Vec::new();
    }
    let use_par = should_use_rayon(max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let total_pairs = n_b.saturating_mul(n_f);
    let total_note_jobs = total_pairs.saturating_mul(n_s);
    report_subprogress(SUBSTAGE_FILTER_GRID, 15, 1, 1, f32::INFINITY);

    if total_note_jobs >= crate::cuda_backend::cuda_batch_threshold() {
        if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
            if n_f >= 4 && cuda.has_gpu_feature_extraction() {
                let dry_caches: Vec<(Vec<f32>, usize, bool, f32)> = if use_par {
                    (0..(n_b * n_s))
                        .into_par_iter()
                        .map(|idx| {
                            let b_idx = idx / n_s;
                            let s_idx = idx % n_s;
                            let s = &samples[s_idx];
                            renderer.synthesize_prefilter_dry_ex(
                                &filter_bases[b_idx],
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                aa_decim,
                            )
                        })
                        .collect()
                } else {
                    (0..(n_b * n_s))
                        .map(|idx| {
                            let b_idx = idx / n_s;
                            let s_idx = idx % n_s;
                            let s = &samples[s_idx];
                            renderer.synthesize_prefilter_dry_ex(
                                &filter_bases[b_idx],
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                aa_decim,
                            )
                        })
                        .collect()
                };

                let os = if aa_decim { 4usize } else { 1usize };
                let mut nf_buckets: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
                for (d_idx, dc) in dry_caches.iter().enumerate() {
                    nf_buckets.entry(dc.1.max(1)).or_default().push(d_idx);
                }

                let mut all_feats: Vec<Option<AudioFeatures>> = vec![None; total_note_jobs];
                let mut fg_ok = true;
                for (nf, dry_indices_in_bucket) in nf_buckets {
                    let m_dry = dry_indices_in_bucket.len();
                    let mut local_dry_refs: Vec<&[f32]> = Vec::with_capacity(m_dry);
                    let mut n_out_common = 0usize;
                    for &d_idx in &dry_indices_in_bucket {
                        local_dry_refs.push(dry_caches[d_idx].0.as_slice());
                        n_out_common = dry_caches[d_idx].0.len() / os;
                    }
                    let same_out_len = dry_indices_in_bucket
                        .iter()
                        .all(|&d_idx| dry_caches[d_idx].0.len() / os == n_out_common);
                    if !same_out_len || n_out_common == 0 {
                        fg_ok = false;
                        break;
                    }

                    let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                        .iter()
                        .map(|fs| {
                            let is_filt = fs.filt_enabled != 0;
                            if is_filt {
                                let (cut, res, fmode) =
                                    renderer.compute_filter_frames_raw(Some(fs), nf);
                                (cut, res, fmode, true)
                            } else {
                                (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                            }
                        })
                        .collect();

                    let bucket_jobs = m_dry * n_f;
                    let mut b_frames = Vec::with_capacity(bucket_jobs);
                    let mut b_dry_idx = Vec::with_capacity(bucket_jobs);
                    let mut b_ep = Vec::with_capacity(bucket_jobs);
                    let mut b_trim = Vec::with_capacity(bucket_jobs);
                    let mut b_pitches = Vec::with_capacity(bucket_jobs);
                    let mut b_gates = Vec::with_capacity(bucket_jobs);
                    let mut b_job_orig = Vec::with_capacity(bucket_jobs);

                    for (local_d, &d_idx) in dry_indices_in_bucket.iter().enumerate() {
                        let b_idx = d_idx / n_s;
                        let s_idx = d_idx % n_s;
                        let voice_bit = 1u8 << (filter_bases[b_idx].role_ch & 0x07);
                        let ep = dry_caches[d_idx].3;
                        let ht0 = dry_caches[d_idx].2;
                        let s = &samples[s_idx];

                        for f_idx in 0..n_f {
                            let orig_job_i = (b_idx * n_f + f_idx) * n_s + s_idx;
                            let mut ff = filter_frame_cache[f_idx].clone();
                            ff.3 = ff.3 && (filters[f_idx].filt_voice_mask & voice_bit) != 0;
                            b_frames.push(ff);
                            b_dry_idx.push(local_d as i32);
                            b_ep.push(ep);
                            b_trim.push(ht0);
                            b_pitches.push(s.midi_pitch);
                            b_gates.push(Some(s.gate_sec as f64));
                            b_job_orig.push(orig_job_i);
                        }
                    }

                    match cuda.apply_multi_dry_filter_grid_features_batch_ex(
                        &local_dry_refs,
                        &b_dry_idx,
                        &b_ep,
                        &b_trim,
                        &b_pitches,
                        &b_gates,
                        nf,
                        renderer.samples_per_frame,
                        &b_frames,
                        n_out_common,
                        renderer.sr,
                        renderer.is_6581,
                        aa_decim,
                        true,
                    ) {
                        Ok(feats) => {
                            for (orig_i, feat) in b_job_orig.into_iter().zip(feats) {
                                all_feats[orig_i] = Some(feat);
                            }
                        }
                        Err(_) => {
                            fg_ok = false;
                            break;
                        }
                    }
                }

                if fg_ok {
                    if let Some(feats_vec) = all_feats.into_iter().collect::<Option<Vec<_>>>() {
                        let score_pair = |pair_idx: usize| -> (usize, usize, f32) {
                            let b_idx = pair_idx / n_f;
                            let f_idx = pair_idx % n_f;
                            let base = pair_idx * n_s;
                            let loss = compute_patch_loss(
                                ref_feats,
                                &feats_vec[base..base + n_s],
                                &filter_bases[b_idx],
                                &dyns,
                                brightness,
                            );
                            (b_idx, f_idx, loss)
                        };
                        return if use_par {
                            (0..total_pairs).into_par_iter().map(score_pair).collect()
                        } else {
                            (0..total_pairs).map(score_pair).collect()
                        };
                    }
                }
            }

            let build_vf = |bg: &SidGenome| -> Vec<crate::sid_model::VoiceFrameSequence> {
            samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames(
                        bg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        0.0,
                    )
                })
                .collect()
        };
        let vf_caches: Vec<Vec<crate::sid_model::VoiceFrameSequence>> = if use_par {
            filter_bases.par_iter().map(build_vf).collect()
        } else {
            filter_bases.iter().map(build_vf).collect()
        };

        let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = if use_par {
            (0..total_note_jobs)
                .into_par_iter()
                .map(|job_i| {
                    let pair_idx = job_i / n_s;
                    let s_idx = job_i % n_s;
                    let b_idx = pair_idx / n_f;
                    let f_idx = pair_idx % n_f;
                    let f_opt = if filters[f_idx].filt_enabled != 0 {
                        Some(&filters[f_idx])
                    } else {
                        None
                    };
                    (
                        job_i,
                        build_gpu_note_job_with_filter(
                            &vf_caches[b_idx][s_idx],
                            &filter_bases[b_idx],
                            f_opt,
                            renderer,
                            true,
                        ),
                    )
                })
                .collect()
        } else {
            let mut v = Vec::with_capacity(total_note_jobs);
            for b_idx in 0..n_b {
                for (f_idx, fspec) in filters.iter().enumerate() {
                    let f_opt = if fspec.filt_enabled != 0 {
                        Some(fspec)
                    } else {
                        None
                    };
                    for s_idx in 0..n_s {
                        let job_i = (b_idx * n_f + f_idx) * n_s + s_idx;
                        v.push((
                            job_i,
                            build_gpu_note_job_with_filter(
                                &vf_caches[b_idx][s_idx],
                                &filter_bases[b_idx],
                                f_opt,
                                renderer,
                                true,
                            ),
                        ));
                    }
                }
            }
            v
        };

        let job_pitches: Vec<i32> = (0..total_note_jobs)
            .map(|job_i| samples[job_i % n_s].midi_pitch)
            .collect();
        let job_gates: Vec<Option<f64>> = (0..total_note_jobs)
            .map(|job_i| Some(samples[job_i % n_s].gate_sec as f64))
            .collect();

        if let Some(all_feats) = try_render_note_features_cuda(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            renderer,
            aa_decim,
        ) {
            let score_pair = |pair_idx: usize| -> (usize, usize, f32) {
                let b_idx = pair_idx / n_f;
                let f_idx = pair_idx % n_f;
                let base = pair_idx * n_s;
                let loss = compute_patch_loss(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    &filter_bases[b_idx],
                    &dyns,
                    brightness,
                );
                (b_idx, f_idx, loss)
            };
            return if use_par {
                (0..total_pairs).into_par_iter().map(score_pair).collect()
            } else {
                (0..total_pairs).map(score_pair).collect()
            };
        }

        if let Some((wavs, eps)) = try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim) {
            let score_pair = |pair_idx: usize| -> (usize, usize, f32) {
                let b_idx = pair_idx / n_f;
                let f_idx = pair_idx % n_f;
                let base = pair_idx * n_s;
                let mut cand_feats = Vec::with_capacity(n_s);
                for (i, s) in samples.iter().enumerate() {
                    cand_feats.push(compute_audio_features(
                        &wavs[base + i],
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        eps[base + i],
                    ));
                }
                let loss = compute_patch_loss(
                    ref_feats,
                    &cand_feats,
                    &filter_bases[b_idx],
                    &dyns,
                    brightness,
                );
                (b_idx, f_idx, loss)
            };
            return if use_par {
                (0..total_pairs).into_par_iter().map(score_pair).collect()
            } else {
                (0..total_pairs).map(score_pair).collect()
            };
        }
        }
    }

    let mut out = Vec::with_capacity(total_pairs);
    for (b_idx, bg) in filter_bases.iter().enumerate() {
        let losses = eval_filter_grid_ex(
            samples,
            ref_feats,
            std::slice::from_ref(bg),
            filters,
            1,
            brightness,
            renderer,
            aa_decim,
            max_inner_threads,
        );
        for (f_idx, fl) in losses.into_iter().enumerate() {
            out.push((b_idx, f_idx, fl));
        }
    }
    out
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
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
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

    let coalesce_cuda = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());

    if best_f.filt_enabled != 0 {
        if coalesce_cuda {
            let mut batch1 = Vec::with_capacity(20);
            for &m in &[0x90u8, 0xA0, 0xB0, 0xC0, 0xE0] {
                if m != best_f.filt_mode {
                    let mut f = best_f;
                    f.filt_mode = m;
                    batch1.push(f);
                }
            }
            for &dc in &[-32i32, -24, -16, -12, -8, -4, -2, 2, 4, 8, 12, 16, 24, 32] {
                let mut f = best_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                batch1.push(f);
            }
            eval_f_cands(batch1, &best_g, &mut best_f, &mut best_l);

            let mut batch2 = Vec::with_capacity(22);
            for &dc in &[-6i32, -3, -2, -1, 1, 2, 3, 6] {
                let mut f = best_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                batch2.push(f);
            }
            for r in 0u8..=15u8 {
                if r != best_f.filt_res {
                    let mut f = best_f;
                    f.filt_res = r;
                    batch2.push(f);
                }
            }
            eval_f_cands(batch2, &best_g, &mut best_f, &mut best_l);
        } else {
            let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xE0]
                .iter()
                .filter(|&&m| m != best_f.filt_mode)
                .map(|&m| {
                    let mut f = best_f;
                    f.filt_mode = m;
                    f
                })
                .collect();
            eval_f_cands(mode_cands, &best_g, &mut best_f, &mut best_l);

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
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .map(|r| {
                    let mut f = best_f;
                    f.filt_res = r;
                    f
                })
                .collect();
            eval_f_cands(res_cands, &best_g, &mut best_f, &mut best_l);
        }

        if best_f.filt_env_ticks > 0 {
            let mut env_cands = Vec::new();
            for ds in [-24i32, -12, 12, 24] {
                let mut f = best_f;
                f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
                env_cands.push(f);
            }
            for step in [-14i8, -11, -8, -5, -3, 3, 6, 10] {
                let mut f = best_f;
                f.filt_env_step = step;
                env_cands.push(f);
            }
            for &ticks in &[8u8, 14, 20, 28] {
                let mut f = best_f;
                f.filt_env_ticks = ticks;
                env_cands.push(f);
            }
            eval_f_cands(env_cands, &best_g, &mut best_f, &mut best_l);
        }
    }

    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let eval_g_cands = |g_cands: Vec<SidGenome>, cur_f: &FilterSpec, cur_g: &mut SidGenome, cur_l: &mut f32| {
        if g_cands.is_empty() {
            return;
        }
        let f_opt = if cur_f.filt_enabled != 0 { Some(cur_f) } else { None };
        let n_s = samples.len();
        let total_jobs = g_cands.len().saturating_mul(n_s);
        let gpu_losses: Option<Vec<f32>> = if voices_mode == 1
            && n_s > 0
            && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
                cuda.has_gpu_feature_extraction() && cuda_should_batch_note_jobs(cuda, total_jobs)
            })
        {
            let mut jobs_with_idx = Vec::with_capacity(total_jobs);
            let mut job_pitches = Vec::with_capacity(total_jobs);
            let mut job_gates = Vec::with_capacity(total_jobs);
            for (g_idx, cg) in g_cands.iter().enumerate() {
                for (s_idx, s) in samples.iter().enumerate() {
                    let job_i = g_idx * n_s + s_idx;
                    let vf = renderer.build_voice_frames(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        0.0,
                    );
                    jobs_with_idx.push((
                        job_i,
                        build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true),
                    ));
                    job_pitches.push(s.midi_pitch);
                    job_gates.push(Some(s.gate_sec as f64));
                }
            }
            try_render_note_features_cuda(
                &jobs_with_idx,
                &job_pitches,
                &job_gates,
                renderer,
                aa_decim,
            )
            .map(|all_feats| {
                let score_one = |g_idx: usize| -> f32 {
                    let base = g_idx * n_s;
                    compute_patch_loss(
                        ref_feats,
                        &all_feats[base..base + n_s],
                        &g_cands[g_idx],
                        &dyns,
                        brightness,
                    )
                };
                if use_par {
                    (0..g_cands.len()).into_par_iter().map(score_one).collect()
                } else {
                    (0..g_cands.len()).map(score_one).collect()
                }
            })
        } else {
            None
        };

        let losses: Vec<f32> = if let Some(gl) = gpu_losses {
            gl
        } else {
            let run_one = |cg: &SidGenome| {
                eval_single_genome_ex(cg, samples, ref_feats, f_opt, voices_mode, brightness, renderer, aa_decim)
            };
            if use_par {
                g_cands.par_iter().map(run_one).collect()
            } else {
                g_cands.iter().map(run_one).collect()
            }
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

    if coalesce_cuda {
        let mut r_rm_pw = Vec::with_capacity(28);
        let cur_s = best_g.sr & 0xF0;
        let cur_r = (best_g.sr & 0x0F) as i32;
        for dr in -2i32..=2 {
            if dr == 0 {
                continue;
            }
            let mut c = best_g;
            c.sr = cur_s | ((cur_r + dr).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut c, ms);
            clamp_cmd_setsr_invariant(&mut c);
            r_rm_pw.push(c);
        }
        if (best_g.wt_wave[0] & 0x06) != 0 {
            for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
                let mut c = best_g;
                c.ring_mod_ratio = (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                r_rm_pw.push(c);
            }
            for &n_off in &[0x00u8, 0x0C] {
                if n_off != best_g.wt_note[0] {
                    let mut c = best_g;
                    c.wt_note[0] = n_off;
                    r_rm_pw.push(c);
                }
            }
        }
        if genome_uses_pulse(&best_g) {
            for &dp in &[-192i32, -96, -64, -32, -16, 16, 32, 64, 96, 192] {
                let mut c = best_g;
                c.pt_init = ((c.pt_init as i32) + dp).clamp(0x0040, 0x0FC0) as u16;
                sanitize_pulsetable(&mut c);
                r_rm_pw.push(c);
            }
        }
        eval_g_cands(r_rm_pw, &best_f, &mut best_g, &mut best_l);
    } else {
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

        if (best_g.wt_wave[0] & 0x06) != 0 {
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
                        c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0040, 0x0FC0) as u16;
                        sanitize_pulsetable(&mut c);
                        c
                    })
                    .collect();
                eval_g_cands(pw_cands, &best_f, &mut best_g, &mut best_l);
            }
        }
    }

    (best_l, best_g, best_f)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum DiffPhase {
    Attack,
    Sustain,
    Release,
}

#[derive(Clone, Copy, Debug)]
struct DiffSpecCompass {
    hf_bias_db: f32,
    lf_bias_db: f32,
    early_bias_db: f32,
    late_bias_db: f32,
    blue_island_hz: f64,
    blue_island_cutoff: u8,
    blue_island_phase: DiffPhase,
    missing_harmonic_idx: usize,
}

fn compute_tonal_diff_compass(
    ref_feats: &[AudioFeatures],
    cand_feats: &[AudioFeatures],
    is_6581: bool,
) -> DiffSpecCompass {
    let n = ref_feats.len().min(cand_feats.len());
    if n == 0 {
        return DiffSpecCompass {
            hf_bias_db: 0.0,
            lf_bias_db: 0.0,
            early_bias_db: 0.0,
            late_bias_db: 0.0,
            blue_island_hz: 1500.0,
            blue_island_cutoff: hz_to_gt2_cutoff_byte(1500.0, is_6581),
            blue_island_phase: DiffPhase::Sustain,
            missing_harmonic_idx: 1,
        };
    }

    let inv_n = 1.0f32 / (n as f32);
    let mut hf_sum = 0.0f32;
    let mut lf_sum = 0.0f32;
    let mut early_sum = 0.0f32;
    let mut late_sum = 0.0f32;
    let mut att_def = [0.0f32; 24];
    let mut sust_def = [0.0f32; 24];
    let mut rel_def = [0.0f32; 24];
    let mut harm_def = [0.0f32; 8];

    for (rf, cf) in ref_feats.iter().zip(cand_feats.iter()) {
        for b in 13..24 {
            hf_sum += (cf.sust_erb[b] - rf.sust_erb[b]) * 60.0;
        }
        for b in 0..4 {
            lf_sum += (cf.sust_erb[b] - rf.sust_erb[b]) * 60.0;
        }
        for b in 0..24 {
            let ew = crate::loss::ERB_CONSTS.error_weights[b];
            early_sum += (cf.att_erb[b] - rf.att_erb[b]) * 60.0 * ew;
            let c_late = 0.5 * (cf.sust_erb_late[b] + cf.rel_erb[b]);
            let r_late = 0.5 * (rf.sust_erb_late[b] + rf.rel_erb[b]);
            late_sum += (c_late - r_late) * 60.0 * ew;

            att_def[b] += (rf.att_erb[b] - cf.att_erb[b]) * 60.0 * inv_n;
            let r_sust = 0.5 * (rf.sust_erb_early[b] + rf.sust_erb_late[b]);
            let c_sust = 0.5 * (cf.sust_erb_early[b] + cf.sust_erb_late[b]);
            sust_def[b] += (r_sust - c_sust) * 60.0 * inv_n;
            rel_def[b] += (rf.rel_erb[b] - cf.rel_erb[b]) * 60.0 * inv_n;
        }
        for h in 1..8 {
            let r_h = 0.5 * (rf.sust_harm_early[h] + rf.sust_harm_late[h]);
            let c_h = 0.5 * (cf.sust_harm_early[h] + cf.sust_harm_late[h]);
            harm_def[h] += (r_h - c_h) * inv_n;
        }
    }

    let hf_bias_db = hf_sum / ((n * 11) as f32);
    let lf_bias_db = lf_sum / ((n * 4) as f32);
    let early_bias_db = early_sum * inv_n;
    let late_bias_db = late_sum * inv_n;

    let mut blue_band = 10usize;
    let mut best_score = f32::NEG_INFINITY;
    for b in 0..24 {
        let ew = crate::loss::ERB_CONSTS.error_weights[b];
        let peak_def = att_def[b].max(sust_def[b]).max(0.75 * rel_def[b]);
        let score = peak_def * ew;
        if score > best_score {
            best_score = score;
            blue_band = b;
        }
    }

    let blue_phase = if att_def[blue_band] > sust_def[blue_band] + 1.5
        && att_def[blue_band] >= rel_def[blue_band]
    {
        DiffPhase::Attack
    } else if rel_def[blue_band] > sust_def[blue_band] + 2.0
        && rel_def[blue_band] > att_def[blue_band]
    {
        DiffPhase::Release
    } else {
        DiffPhase::Sustain
    };

    let blue_hz = 0.5
        * (crate::sid_model::ERB_BAND_EDGES[blue_band]
            + crate::sid_model::ERB_BAND_EDGES[blue_band + 1]);
    let blue_cut = hz_to_gt2_cutoff_byte(blue_hz as f32, is_6581);

    let mut missing_h = 1usize;
    let mut best_h_def = f32::NEG_INFINITY;
    for h in 1..8 {
        if harm_def[h] > best_h_def {
            best_h_def = harm_def[h];
            missing_h = h;
        }
    }

    DiffSpecCompass {
        hf_bias_db,
        lf_bias_db,
        early_bias_db,
        late_bias_db,
        blue_island_hz: blue_hz,
        blue_island_cutoff: blue_cut,
        blue_island_phase: blue_phase,
        missing_harmonic_idx: missing_h,
    }
}

#[inline]
fn harmonic_idx_to_wt_note(h: usize) -> u8 {
    match h {
        1 => 0x0C, // +12 (H2)
        2 => 0x13, // +19 (H3)
        3 => 0x18, // +24 (H4)
        4 => 0x1C, // +28 (H5)
        5 => 0x1F, // +31 (H6)
        _ => 0x0C,
    }
}

#[allow(clippy::too_many_arguments)]
fn compass_guided_polish_1v(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_l: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome, FilterSpec) {
    if samples.is_empty() || ref_feats.len() != samples.len() {
        return (init_l, init_g, init_f);
    }
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let mut best_g = init_g;
    let mut best_f = init_f;
    let mut best_l = init_l;

    let render_1v_feats = |g: &SidGenome, f: &FilterSpec| -> Vec<AudioFeatures> {
        let f_opt = active_filter_opt(f);
        samples
            .iter()
            .map(|s| {
                let (wav, ep) = renderer.synthesize_genome_ex(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    f_opt,
                    true,
                    aa_decim,
                );
                compute_audio_features(
                    &wav,
                    renderer.sr,
                    s.midi_pitch,
                    Some(s.gate_sec as f64),
                    ep,
                )
            })
            .collect()
    };

    for _round in 0..2 {
        let cand_feats = render_1v_feats(&best_g, &best_f);
        let compass = compute_tonal_diff_compass(ref_feats, &cand_feats, renderer.is_6581);
        let mut cands: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(28);

        if compass.hf_bias_db > 3.0 {
            if best_f.filt_enabled != 0 {
                for &dc in &[-6i32, -12, -20] {
                    for &dr in &[0i32, 2, 4] {
                        let mut f = best_f;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
                        f.filt_res = ((f.filt_res as i32) + dr).clamp(0, 15) as u8;
                        if (f.filt_mode & 0x10) == 0 {
                            f.filt_mode = 0x90;
                        }
                        cands.push((best_g, f));
                    }
                }
            } else {
                for &cut in &[0x20u8, 0x38, 0x58] {
                    for &res in &[2u8, 5] {
                        cands.push((best_g, make_cross_filter(0x90, cut, res)));
                    }
                }
            }
        } else if compass.hf_bias_db < -3.0 {
            if best_f.filt_enabled != 0 {
                for &dc in &[6i32, 12, 20] {
                    let mut f = best_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
                    cands.push((best_g, f));
                }
                let mut f_dry = best_f;
                f_dry.filt_enabled = 0;
                cands.push((best_g, f_dry));
            }
            if best_g.wt_len == 1 && (best_g.wt_wave[0] & 0x06) == 0 {
                for &w in &[0x21u8, 0x41, 0x61] {
                    if w != best_g.wt_wave[0] {
                        let mut g = best_g;
                        g.wt_wave[0] = w;
                        sanitize_pulsetable(&mut g);
                        enforce_nohr_noise_invariant(&mut g, ms);
                        clamp_cmd_setsr_invariant(&mut g);
                        cands.push((g, best_f));
                    }
                }
            }
        }

        if compass.lf_bias_db > 3.5 {
            for &mode in &[0xA0u8, 0xE0] {
                for &cut in &[compass.blue_island_cutoff, 0x38, 0x58] {
                    for &res in &[3u8, 7] {
                        cands.push((best_g, make_cross_filter(mode, cut, res)));
                    }
                }
            }
        }

        if compass.early_bias_db < -3.0 {
            let base_cut = if best_f.filt_enabled != 0 {
                best_f.filt_cutoff
            } else {
                0x28
            };
            let base_mode = if best_f.filt_enabled != 0 {
                best_f.filt_mode
            } else {
                0x90
            };
            for &delta in &[48i32, 76] {
                for &step in &[-6i8, -10] {
                    let mut f = best_f;
                    f.filt_enabled = 1;
                    f.filt_mode = base_mode;
                    f.filt_cutoff = base_cut;
                    f.filt_voice_mask = 0x07;
                    f.filt_env_start = ((base_cut as i32) + delta).clamp(0x60, 0xF0) as u8;
                    f.filt_env_ticks = 12;
                    f.filt_env_step = step;
                    cands.push((best_g, f));
                }
            }
            let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
            if base_a > 0 {
                let mut g = best_g;
                g.ad = (((base_a - 1).clamp(0, 11) as u8) << 4) | (g.ad & 0x0F);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                cands.push((g, best_f));
            }
        } else if compass.early_bias_db > 3.0 {
            let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
            for &da in &[1i32, 2] {
                let mut g = best_g;
                g.ad = (((base_a + da).clamp(0, 11) as u8) << 4) | (g.ad & 0x0F);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                cands.push((g, best_f));
            }
            let base_mode = if best_f.filt_enabled != 0 {
                best_f.filt_mode
            } else {
                0x90
            };
            for &step in &[4i8, 7] {
                let mut f = best_f;
                f.filt_enabled = 1;
                f.filt_mode = base_mode;
                f.filt_voice_mask = 0x07;
                f.filt_env_start = 0x1C;
                f.filt_env_ticks = 16;
                f.filt_env_step = step;
                f.filt_cutoff = (0x1Ci32 + 16 * (step as i32)).clamp(0x28, 0xD8) as u8;
                cands.push((best_g, f));
            }
        }

        if compass.late_bias_db.abs() > 3.0 {
            let base_d = (best_g.ad & 0x0F) as i32;
            let base_s = ((best_g.sr >> 4) & 0x0F) as i32;
            let base_r = (best_g.sr & 0x0F) as i32;
            let s_deltas: &[i32] = if compass.late_bias_db < -3.0 {
                &[2, 4]
            } else {
                &[-2, -4]
            };
            for &ds in s_deltas {
                let mut g = best_g;
                g.sr = (((base_s + ds).clamp(0, 15) as u8) << 4) | (base_r as u8);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                cands.push((g, best_f));
            }
            let r_delta = if compass.late_bias_db < -3.0 { 3i32 } else { -2 };
            let mut g_r = best_g;
            g_r.sr = (best_g.sr & 0xF0) | ((base_r + r_delta).clamp(0, 15) as u8);
            g_r.ad = (best_g.ad & 0xF0) | ((base_d + r_delta.clamp(-2, 2)).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut g_r, ms);
            clamp_cmd_setsr_invariant(&mut g_r);
            cands.push((g_r, best_f));
        }

        if cands.is_empty() {
            break;
        }
        let losses = eval_genome_filter_pairs_ex(
            &cands,
            samples,
            ref_feats,
            1,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        let mut improved = false;
        for (fl, (cg, cf)) in losses.into_iter().zip(cands.into_iter()) {
            if fl < best_l {
                best_l = fl;
                best_g = cg;
                best_f = cf;
                improved = true;
            }
        }
        if !improved {
            break;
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
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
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
    for w in [0x21u8, 0x31, 0x41, 0x51, 0x61, 0x71] {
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

    let scored_grid = eval_multi_genome_filter_grid_ex(
        samples,
        ref_feats,
        &filter_bases,
        &grid,
        brightness,
        renderer,
        aa_decim,
        opts.max_inner_threads,
    );
    // Collect Top-2 diverse filter-grid winners (best overall + best with distinct filter mode/stage2)
    let mut best_fl2 = f32::INFINITY;
    let mut best_fg2 = best_fg;
    let mut best_ff2 = FilterSpec::default();
    for (b_idx, f_idx, fl) in scored_grid {
        let bg = filter_bases[b_idx];
        let fspec = grid[f_idx];
        if fl < best_fl {
            if best_ff.filt_enabled != 0
                && (best_ff.filt_mode != fspec.filt_mode || best_ff.filt_stage2_delay != fspec.filt_stage2_delay)
                && best_fl < best_fl2
            {
                best_fl2 = best_fl;
                best_fg2 = best_fg;
                best_ff2 = best_ff;
            }
            best_fl = fl;
            best_fg = bg;
            best_ff = fspec;
        } else if fl < best_fl2
            && (fspec.filt_mode != best_ff.filt_mode || fspec.filt_stage2_delay != best_ff.filt_stage2_delay)
        {
            best_fl2 = fl;
            best_fg2 = bg;
            best_ff2 = fspec;
        }
        if fl < best_lp_fl {
            best_lp_fl = fl;
            best_lp_fg = bg;
            best_lp_ff = fspec;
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
    let (cl, cg, cf) = compass_guided_polish_1v(
        best_fg, best_ff, best_fl, samples, ref_feats, multispeed, brightness, renderer, opts,
    );
    if cl < best_fl {
        best_fl = cl;
        best_fg = cg;
        best_ff = cf;
    }
    // Short Joint-(Genome + Filter)-SA pass on Top-2 diverse Filtered 1V winners (mode/env/LFO/stage2)
    let mut sa_starts: Vec<(f32, SidGenome, FilterSpec)> = Vec::with_capacity(2);
    if best_ff.filt_enabled != 0 {
        sa_starts.push((best_fl, best_fg, best_ff));
    }
    if best_ff2.filt_enabled != 0 && best_fl2.is_finite() {
        sa_starts.push((best_fl2, best_fg2, best_ff2));
    }
    let f_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
    for (s_idx, (start_fl, start_fg, start_ff)) in sa_starts.into_iter().enumerate() {
        let mut rng_f1 = SmallRng::seed_from_u64(
            0x51A0_F117 ^ ((s_idx as u64).wrapping_mul(0x9E37_79B9)) ^ (start_fg.ad as u64) ^ ((start_ff.filt_cutoff as u64) << 8),
        );
        let mut cur_fg = start_fg;
        let mut cur_ff = start_ff;
        let mut cur_fl = start_fl;
        let n_steps = if s_idx == 0 { 64usize } else { 40usize };
        for step in 0..n_steps {
            let mut tg = cur_fg;
            let mut tf = cur_ff;
            if rng_f1.random_bool(0.55) {
                tg = mutate_genome_ex(&tg, &mut rng_f1, 0.40, ms, opts);
            } else {
                match rng_f1.random_range(0..7) {
                    0 => { tf.ft_len = 0; tf.filt_mode = f_modes[rng_f1.random_range(0..f_modes.len())]; }
                    1 => tf.filt_res = ((tf.filt_res as i32) + rng_f1.random_range(-3..=3)).clamp(0, 15) as u8,
                    2 => {
                        if tf.filt_lfo_speed > 0 {
                            tf.filt_lfo_ticks = 0;
                            tf.filt_lfo_speed = 0;
                        } else {
                            tf.filt_lfo_ticks = rng_f1.random_range(6..=16);
                            tf.filt_lfo_speed = rng_f1.random_range(2..=6);
                        }
                    }
                    3 => {
                        if tf.filt_stage2_delay > 0 {
                            if rng_f1.random_bool(0.25) {
                                tf.filt_stage2_delay = 0;
                            } else {
                                tf.filt_stage2_cutoff = ((tf.filt_stage2_cutoff as i32) + rng_f1.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                            }
                        } else {
                            tf.filt_env_ticks = 0;
                            tf.filt_env_step = 0;
                            tf.filt_stage2_delay = rng_f1.random_range(1u8..=3u8);
                            tf.filt_stage2_mode = f_modes[rng_f1.random_range(0..f_modes.len())];
                            tf.filt_stage2_cutoff = rng_f1.random_range(0x28u8..=0xC0u8);
                            tf.filt_stage2_res_mask = (rng_f1.random_range(2u8..=10u8) << 4) | 0x07;
                        }
                    }
                    4 => {
                        if tf.filt_env_ticks > 0 && rng_f1.random_bool(0.25) {
                            tf.filt_env_ticks = 0;
                            tf.filt_env_step = 0;
                        } else {
                            tf.filt_stage2_delay = 0;
                            tf.filt_env_start = rng_f1.random_range(0x20u8..=0xE0u8);
                            tf.filt_env_ticks = rng_f1.random_range(6u8..=20u8);
                            let st = rng_f1.random_range(-12i8..=10i8);
                            tf.filt_env_step = if st == 0 { -6 } else { st };
                        }
                    }
                    5 => {
                        tf.ft_len = 0;
                        tf.filt_cutoff = ((tf.filt_cutoff as i32) + rng_f1.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                    }
                    _ => {
                        // Multi-stage Filtertable: cutoff sweep + mid-note mode & resonance switch
                        let m0 = 0x80 | (f_modes[rng_f1.random_range(0..f_modes.len())] & 0x70);
                        let m1 = 0x80 | (f_modes[rng_f1.random_range(0..f_modes.len())] & 0x70);
                        let r0 = (rng_f1.random_range(1u8..=14u8) << 4) | 0x07;
                        let r1 = (rng_f1.random_range(1u8..=14u8) << 4) | 0x07;
                        let c0 = rng_f1.random_range(0x18u8..=0xE0u8);
                        let c1 = rng_f1.random_range(0x18u8..=0xE0u8);
                        let t_sw = rng_f1.random_range(2u8..=10u8);
                        let d_sw = rng_f1.random_range(-16i8..=16i8);
                        tf.filt_enabled = 1;
                        tf.ft_len = 5;
                        tf.ft_loop = -1;
                        tf.ft_l[0] = m0; tf.ft_r[0] = r0;
                        tf.ft_l[1] = 0x00; tf.ft_r[1] = c0;
                        tf.ft_l[2] = t_sw; tf.ft_r[2] = d_sw as u8;
                        tf.ft_l[3] = m1; tf.ft_r[3] = r1;
                        tf.ft_l[4] = 0x00; tf.ft_r[4] = c1;
                    }
                }
                crate::shared_opt::sanitize_filter_spec(&mut tf);
            }
            if tg == cur_fg && tf == cur_ff {
                continue;
            }
            let lv = eval_single_genome_ex(&tg, samples, ref_feats, Some(&tf), 1, brightness, renderer, aa_decim);
            let temp = (0.09 * (1.0 - (step as f32) / (n_steps as f32))).max(0.01);
            let delta = lv - cur_fl;
            if delta < -1e-4 || (delta > 0.0 && rng_f1.random::<f32>() < (-delta / temp).exp()) {
                cur_fl = lv;
                cur_fg = tg;
                cur_ff = tf;
                if lv < best_fl {
                    best_fl = lv;
                    best_fg = tg;
                    best_ff = tf;
                }
            }
        }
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
    // Screen steady 1-row carriers and 2-phase metallic-attack -> clean-body carriers across classic
    // inharmonic bell/metal ratios, then evaluate top candidates across the 142-pt filter grid.
    let rm_ratios: [f32; 18] = [
        0.55,
        0.667,
        0.7071068,
        0.85,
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
        1.5,
        1.5874011,
        2.756,
        3.1415927,
    ];
    let dry_env = (dry_winner.ad, dry_winner.sr);
    let mut rm_envs: Vec<(u8, u8)> = vec![dry_env];
    let filt_env = (res.filtered_1v_genome.ad, res.filtered_1v_genome.sr);
    if res.has_filtered_1v != 0 && !rm_envs.contains(&filt_env) {
        rm_envs.push(filt_env);
    }
    for &env in &[(0x0Au8, 0x2Au8), (0x09u8, 0x09u8)] {
        if !rm_envs.contains(&env) {
            rm_envs.push(env);
        }
    }
    let body_w = if res.has_filtered_1v != 0
        && (0x10..0x80).contains(&res.filtered_1v_genome.wt_wave[0])
        && (res.filtered_1v_genome.wt_wave[0] & 0x06) == 0
    {
        res.filtered_1v_genome.wt_wave[0]
    } else if (0x10..0x80).contains(&dry_winner.wt_wave[0]) && (dry_winner.wt_wave[0] & 0x06) == 0 {
        dry_winner.wt_wave[0]
    } else {
        0x11u8
    };
    let mut atk_specs: Vec<Option<(u8, u8)>> = vec![None, Some((0x04, 0x11)), Some((0x08, 0x11))];
    if body_w != 0x11 {
        atk_specs.push(Some((0x04, body_w)));
        atk_specs.push(Some((0x08, body_w)));
    }
    let rm_base_pt = if res.has_filtered_1v != 0 {
        res.filtered_1v_genome.pt_init.clamp(0x0040, 0x0FC0)
    } else {
        dry_winner.pt_init.clamp(0x0040, 0x0FC0)
    };
    let mut rm_screen: Vec<SidGenome> =
        Vec::with_capacity(rm_ratios.len() * 8 * rm_envs.len() * atk_specs.len());
    for &(ad_v, sr_v) in &rm_envs {
        for &w in &[0x15u8, 0x13u8, 0x17u8, 0x43u8, 0x45u8, 0x47u8, 0x83u8, 0x23u8] {
            for &wt_n in &[0x00u8, 0x0Cu8] {
                for &ratio in &rm_ratios {
                    for &atk in &atk_specs {
                        let mut g_rm = SidGenome::default();
                        g_rm.ad = ad_v;
                        g_rm.sr = sr_v;
                        g_rm.gatetimer = dry_winner.gatetimer;
                        g_rm.firstwave = 0xFF;
                        g_rm.pt_init = rm_base_pt;
                        g_rm.ring_mod_ratio = ratio;
                        match atk {
                            None => set_wt_rows_with_loop(&mut g_rm, &[(w, wt_n)], -1),
                            Some((d, bw)) => set_wt_rows_with_loop(
                                &mut g_rm,
                                &[(w, wt_n), (d, 0x80), (bw, 0x00)],
                                -1,
                            ),
                        }
                        enforce_nohr_noise_invariant(&mut g_rm, ms);
                        clamp_cmd_setsr_invariant(&mut g_rm);
                        rm_screen.push(g_rm);
                    }
                }
            }
        }
    }
    let mut rm_screen_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    let _ = eval_population_cached(
        &rm_screen,
        &mut rm_screen_cache,
        None,
        samples,
        ref_feats,
        None,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    let mut ranked_rm: Vec<(f32, SidGenome)> = rm_screen
        .iter()
        .map(|&g_c| {
            let l = rm_screen_cache[&genome_cache_key(&g_c, 1, multispeed)];
            (l, g_c)
        })
        .collect();
    ranked_rm.sort_by(|a, b| a.0.total_cmp(&b.0));

    // Also screen under the active 1V filter (filtered_1v_filter or best_lp_ff) so filter-dependent RingMod tones rank fairly
    let rm_screen_filt = if res.has_filtered_1v != 0 && res.filtered_1v_filter.filt_enabled != 0 {
        res.filtered_1v_filter
    } else {
        best_lp_ff
    };
    let mut ranked_rm_filt: Vec<(f32, SidGenome)> = Vec::new();
    if rm_screen_filt.filt_enabled != 0 {
        let mut rm_filt_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
        let _ = eval_population_cached(
            &rm_screen,
            &mut rm_filt_cache,
            None,
            samples,
            ref_feats,
            Some(&rm_screen_filt),
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        ranked_rm_filt = rm_screen
            .iter()
            .map(|&g_c| {
                let l = rm_filt_cache[&genome_cache_key(&g_c, 1, multispeed)];
                (l, g_c)
            })
            .collect();
        ranked_rm_filt.sort_by(|a, b| a.0.total_cmp(&b.0));
    }
    report_subprogress(
        SUBSTAGE_RINGMOD,
        35,
        1,
        1,
        ranked_rm.first().map(|r| r.0).unwrap_or(best_1v_loss),
    );

    // Collect up to 6 diverse RingMod bases (steady + 2-phase attack + best prefiltered) and sweep the 142-pt filter grid
    let mut rm_fg_bases: Vec<SidGenome> = Vec::with_capacity(6);
    let mut rm_fg_seen: HashSet<GenomeCacheKey> = HashSet::new();
    for g in ranked_rm.iter().filter(|(_, g)| g.wt_len == 1).take(2).map(|(_, g)| *g)
        .chain(ranked_rm.iter().filter(|(_, g)| g.wt_len > 1).take(2).map(|(_, g)| *g))
        .chain(ranked_rm_filt.iter().take(2).map(|(_, g)| *g))
    {
        if rm_fg_bases.len() < 6 && rm_fg_seen.insert(genome_cache_key(&g, 1, multispeed)) {
            rm_fg_bases.push(g);
        }
    }

    let mut rm_fg_best: Vec<(f32, SidGenome, FilterSpec)> = Vec::new();
    if !rm_fg_bases.is_empty() {
        let rm_grid_scores = eval_multi_genome_filter_grid_ex(
            samples,
            ref_feats,
            &rm_fg_bases,
            &grid,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
        );
        rm_fg_best = rm_grid_scores
            .into_iter()
            .map(|(b_idx, f_idx, fl)| (fl, rm_fg_bases[b_idx], grid[f_idx]))
            .collect();
        rm_fg_best.sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    let mut rm_refined_cands: Vec<(SidGenome, FilterSpec)> = Vec::new();
    let mut opt_filt: Vec<FilterSpec> = vec![FilterSpec::default()];
    for cand_fs in [res.filtered_1v_filter, best_lp_ff]
        .into_iter()
        .chain(rm_fg_best.iter().take(2).map(|x| x.2))
    {
        if cand_fs.filt_enabled != 0
            && !opt_filt.iter().any(|x| {
                x.filt_enabled == cand_fs.filt_enabled
                    && x.filt_mode == cand_fs.filt_mode
                    && x.filt_cutoff == cand_fs.filt_cutoff
                    && x.filt_res == cand_fs.filt_res
                    && x.filt_env_start == cand_fs.filt_env_start
                    && x.filt_env_ticks == cand_fs.filt_env_ticks
                    && x.filt_env_step == cand_fs.filt_env_step
            })
        {
            opt_filt.push(cand_fs);
        }
    }

    let mut rm_top_bases: Vec<SidGenome> = Vec::with_capacity(4);
    let mut rm_top_seen: HashSet<GenomeCacheKey> = HashSet::new();
    for g in rm_fg_best.iter().take(2).map(|x| x.1)
        .chain(ranked_rm_filt.iter().take(1).map(|x| x.1))
        .chain(ranked_rm.iter().take(2).map(|x| x.1))
    {
        if rm_top_bases.len() < 4 && rm_top_seen.insert(genome_cache_key(&g, 1, multispeed)) {
            rm_top_bases.push(g);
        }
    }
    let mut expand_envs: Vec<(u8, u8)> = vec![(dry_winner.ad, dry_winner.sr), (0x09, 0x09), (0x0A, 0x2A), (0x0B, 0x4B)];
    if res.has_filtered_1v != 0 && !expand_envs.contains(&(res.filtered_1v_genome.ad, res.filtered_1v_genome.sr)) {
        expand_envs.push((res.filtered_1v_genome.ad, res.filtered_1v_genome.sr));
    }
    for top_rm in rm_top_bases {
        for &w in &[0x15u8, 0x55u8, 0x13u8, 0x53u8, 0x17u8, 0x57u8, 0x43u8, 0x45u8, 0x47u8, 0x83u8, 0x23u8, 0x65u8] {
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
        // Also explore dynamic Voice-3 modulator sweeps from top_rm
        for &(end_mult, ticks) in &[(0.75f32, 10u8), (1.33f32, 10u8), (0.50f32, 16u8)] {
            let mut c = top_rm;
            c.mod_ratio_end = (c.ring_mod_ratio * end_mult).clamp(0.35, 6.0);
            c.mod_sweep_ticks = ((ticks as f64 * (ms.max(1) as f64)).round() as i32).clamp(2, 64) as u8;
            sanitize_pulsetable(&mut c);
            enforce_nohr_noise_invariant(&mut c, ms);
            rm_refined_cands.push((c, FilterSpec::default()));
        }
    }
    let rm_ref_losses = eval_genome_filter_pairs_ex(
        &rm_refined_cands,
        samples,
        ref_feats,
        1,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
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
        let (cl, cg, cf) = compass_guided_polish_1v(
            pg, pf, pl, samples, ref_feats, multispeed, brightness, renderer, opts,
        );
        best_rm_l = cl;
        best_rm_g = cg;
        best_rm_f = cf;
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
                    if genome.wt_loop >= 0 && (genome.wt_loop as usize) < (cand_g.wt_len as usize) {
                        cand_g.wt_loop = genome.wt_loop;
                    }
                    cand_g.ad = (a_c << 4) | d_c;
                    cand_g.sr = (s_c << 4) | r_c;
                    cand_g.gatetimer = gt_c;
                    cand_g.firstwave = fw_c;

                    let single_l = eval_single_genome_ex(
                        &cand_g,
                        &sample_arr,
                        &ref_feat_arr,
                        filter,
                        1,
                        brightness,
                        &renderer,
                        renderer.sr >= 44100,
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
                    let wav_3n = renderer.apply_filter_to_dry_ex(
                        &dry_3n,
                        n_fr_3n,
                        false,
                        filter,
                        cand_g.role_ch,
                        false,
                        renderer.sr >= 44100,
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

// ============================================================================
// Cross-SID 2-Voice and 3-Voice Multi-Filter Optimizer
// (Sequential Residual Layering + Alternating Block-Coordinate Polish)
// ============================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct CrossSidVariantsResult {
    pub has_cross_2v: u8,
    pub has_cross_3v: u8,
    pub _pad0: u16,
    pub cross_2v_loss: f32,
    pub cross_2v_genomes: [SidGenome; 2],
    pub cross_2v_filters: [FilterSpec; 2],
    pub cross_3v_loss: f32,
    pub cross_3v_genomes: [SidGenome; 3],
    pub cross_3v_filters: [FilterSpec; 3],
    pub cross_2v_detune_cents: [f32; 2],
    pub cross_3v_detune_cents: [f32; 3],
    pub cross_2v_layer_vol: [u8; 2],
    pub cross_3v_layer_vol: [u8; 3],
    pub _pad_vol: [u8; 3],
}

const _: () = assert!(std::mem::size_of::<CrossSidVariantsResult>() == 828);

impl Default for CrossSidVariantsResult {
    fn default() -> Self {
        Self {
            has_cross_2v: 0,
            has_cross_3v: 0,
            _pad0: 0,
            cross_2v_loss: 0.0,
            cross_2v_genomes: [SidGenome::default(); 2],
            cross_2v_filters: [FilterSpec::default(); 2],
            cross_3v_loss: 0.0,
            cross_3v_genomes: [SidGenome::default(); 3],
            cross_3v_filters: [FilterSpec::default(); 3],
            cross_2v_detune_cents: [0.0, 0.0],
            cross_3v_detune_cents: [0.0, 0.0, 0.0],
            cross_2v_layer_vol: [15, 15],
            cross_3v_layer_vol: [15, 15, 15],
            _pad_vol: [0; 3],
        }
    }
}

#[inline]
fn is_pitched_tonal_layer(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    (0..n).any(|i| {
        let w = g.wt_wave[i];
        (0x10..0xF0).contains(&w) && (w & 0xF0) != 0x80
    })
}

#[inline]
fn sync_vibrato_from_primary(dst: &mut SidGenome, src: &SidGenome) {
    dst.has_vib = src.has_vib;
    dst.vibdelay = src.vibdelay;
    dst.vib_cmp = src.vib_cmp;
    dst.vib_shift = src.vib_shift;
}

#[inline]
fn clear_vibrato(g: &mut SidGenome) {
    g.has_vib = 0;
    g.vibdelay = 0;
    g.vib_cmp = 0;
    g.vib_shift = 0;
}

#[inline]
fn maybe_inherit_primary_vibrato(dst: &mut SidGenome, src: &SidGenome) {
    if src.has_vib != 0 && is_pitched_tonal_layer(dst) {
        sync_vibrato_from_primary(dst, src);
    }
}

#[inline]
fn strip_ringmod_sync_bits(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if (0x10..0xF0).contains(&w) {
            g.wt_wave[i] = w & !0x06;
        }
    }
    if g.firstwave < 0xFE {
        g.firstwave &= !0x06;
    }
}

#[inline]
fn make_cross_filter(mode: u8, cutoff: u8, res: u8) -> FilterSpec {
    FilterSpec {
        filt_enabled: 1,
        filt_mode: mode,
        filt_cutoff: cutoff,
        filt_res: res,
        filt_voice_mask: 0x07,
        ..FilterSpec::default()
    }
}

fn render_single_chip_layer(
    g: &SidGenome,
    f_opt: Option<&FilterSpec>,
    detune_cents: f32,
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<f32>, f32) {
    let (dry, n_frames, has_t0, env_peak) = renderer.synthesize_prefilter_dry_detuned_ex(
        g,
        sample.midi_pitch,
        sample.gate_sec as f64,
        sample.velocity_dyn as f64,
        1,
        true,
        detune_cents,
        aa_decim,
    );
    let wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        f_opt,
        g.role_ch,
        true,
        aa_decim,
    );
    (wav, env_peak)
}

pub fn render_cross_sid_mix(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<f32>, f32) {
    if layers.is_empty() {
        return (Vec::new(), 0.0);
    }
    let total_gain: f32 = layers
        .iter()
        .map(|l| layer_vol_to_gain(l.3))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut mix: Vec<f32> = Vec::new();
    let mut max_ep = 0.0f32;
    for &(g, f_opt, detune_cents, vol) in layers {
        let (y, ep) =
            render_single_chip_layer(g, f_opt, detune_cents, sample, renderer, aa_decim);
        if ep > max_ep {
            max_ep = ep;
        }
        let g_k = layer_vol_to_gain(vol) * inv_gain;
        if mix.is_empty() {
            mix = y.into_iter().map(|v| v * g_k).collect();
        } else {
            let n = mix.len().min(y.len());
            for i in 0..n {
                mix[i] += y[i] * g_k;
            }
        }
    }
    let mut peak = 0.0f32;
    for &v in &mix {
        let av = v.abs();
        if av > peak {
            peak = av;
        }
    }
    if peak > 1.0 {
        let inv_p = 1.0 / peak;
        for v in &mut mix {
            *v *= inv_p;
        }
    }
    (mix, max_ep)
}

/// Renders a Cross-SID multi-layer note into interleaved stereo `f32` (`L0, R0, L1, R1, ...`),
/// applying hardware-exact 4-bit `$D418` per-layer volume (`1..=15`) and symmetric sustain-aware panning:
/// - 2-SID: balanced sustained layers pan `-65% / +65%`; if one layer is quiet (`<= 5`) or short transient
///   (`sustain_ratio < 0.25`), pan narrows (`-15% / +35%`, or `±25%` if both accents) so neither speaker sounds empty.
/// - 3-SID: if one layer is a short transient (`sustain_ratio < 0.25`) or quiet (`<= 5`), place it at center
///   (`0%`) and pan the two main sustained layers symmetrically `-70% / +70%`; otherwise `-70% / 0% / +70%`.
pub fn render_cross_sid_mix_stereo(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<f32>, f32) {
    if layers.is_empty() {
        return (Vec::new(), 0.0);
    }

    let mut rendered: Vec<(Vec<f32>, u8, f32)> = Vec::with_capacity(layers.len());
    let mut max_ep = 0.0f32;
    for &(g, f_opt, detune_cents, vol) in layers {
        let (y, ep) =
            render_single_chip_layer(g, f_opt, detune_cents, sample, renderer, aa_decim);
        if ep > max_ep {
            max_ep = ep;
        }
        let sust_start = ((0.15f64 * renderer.sr as f64).round() as usize)
            .min(y.len().saturating_mul(3) / 4);
        let total_rms = if !y.is_empty() {
            (y.iter().map(|&v| v * v).sum::<f32>() / (y.len() as f32)).sqrt()
        } else {
            0.0
        };
        let sust_rms = if y.len() > sust_start {
            (y[sust_start..].iter().map(|&v| v * v).sum::<f32>()
                / ((y.len() - sust_start) as f32))
                .sqrt()
        } else {
            0.0
        };
        let sustain_ratio = if total_rms > 1e-6 {
            sust_rms / total_rms
        } else {
            0.0
        };
        rendered.push((y, vol.clamp(1, 15), sustain_ratio));
    }

    let is_accent = |idx: usize| -> bool {
        rendered[idx].1 <= 5 || rendered[idx].2 < 0.25
    };

    let mut pans = vec![0.0f32; rendered.len()];
    match rendered.len() {
        1 => {
            pans[0] = 0.0;
        }
        2 => {
            let a0 = is_accent(0);
            let a1 = is_accent(1);
            if !a0 && a1 {
                pans[0] = -0.15;
                pans[1] = 0.35;
            } else if a0 && !a1 {
                pans[0] = 0.35;
                pans[1] = -0.15;
            } else if a0 && a1 {
                pans[0] = -0.25;
                pans[1] = 0.25;
            } else {
                pans[0] = -0.65;
                pans[1] = 0.65;
            }
        }
        3 => {
            let acc = [is_accent(0), is_accent(1), is_accent(2)];
            let n_acc = acc.iter().filter(|&&x| x).count();
            if n_acc == 1 {
                let c_idx = acc.iter().position(|&x| x).unwrap_or(1);
                pans[c_idx] = 0.0;
                let mut side = -0.70f32;
                for (i, p) in pans.iter_mut().enumerate() {
                    if i != c_idx {
                        *p = side;
                        side = 0.70;
                    }
                }
            } else if n_acc == 2 {
                let m_idx = acc.iter().position(|&x| !x).unwrap_or(0);
                pans[m_idx] = 0.0;
                let mut side = -0.45f32;
                for (i, p) in pans.iter_mut().enumerate() {
                    if i != m_idx {
                        *p = side;
                        side = 0.45;
                    }
                }
            } else {
                pans[0] = -0.70;
                pans[1] = 0.0;
                pans[2] = 0.70;
            }
        }
        _ => {}
    }

    let total_gain: f32 = rendered
        .iter()
        .map(|r| layer_vol_to_gain(r.1))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;

    let mut stereo: Vec<f32> = Vec::new();
    for (idx, (y, vol, _sr)) in rendered.into_iter().enumerate() {
        let pan = pans[idx].clamp(-1.0, 1.0);
        let theta = (pan + 1.0) * (PI * 0.25);
        let layer_scale = layer_vol_to_gain(vol) * inv_gain;
        let gain_l = theta.cos() * layer_scale;
        let gain_r = theta.sin() * layer_scale;

        if stereo.is_empty() {
            stereo.resize(y.len() * 2, 0.0);
        }
        let n = (stereo.len() / 2).min(y.len());
        for i in 0..n {
            let s = y[i];
            stereo[i * 2] += s * gain_l;
            stereo[i * 2 + 1] += s * gain_r;
        }
    }

    let mut peak = 0.0f32;
    for &v in &stereo {
        let av = v.abs();
        if av > peak {
            peak = av;
        }
    }
    if peak > 1.0 {
        let inv_p = 1.0 / peak;
        for v in &mut stereo {
            *v *= inv_p;
        }
    }
    (stereo, max_ep)
}

fn render_layer_wavs(
    g: &SidGenome,
    f: &FilterSpec,
    detune_cents: f32,
    samples: &[NoteSample],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<Vec<f32>>, Vec<f32>) {
    let f_opt = active_filter_opt(f);
    let mut wavs = Vec::with_capacity(samples.len());
    let mut peaks = Vec::with_capacity(samples.len());
    for s in samples {
        let (w, ep) = render_single_chip_layer(g, f_opt, detune_cents, s, renderer, aa_decim);
        wavs.push(w);
        peaks.push(ep);
    }
    (wavs, peaks)
}

fn scale_layer_wavs(
    wavs: &[Vec<f32>],
    peaks: &[f32],
    vol: u8,
) -> (Vec<Vec<f32>>, Vec<f32>, f32) {
    let g = layer_vol_to_gain(vol);
    let scaled_wavs: Vec<Vec<f32>> = wavs
        .iter()
        .map(|w| w.iter().map(|&v| v * g).collect())
        .collect();
    (scaled_wavs, peaks.to_vec(), g)
}

fn sum_two_weighted_layer_wavs(
    a_wavs: &[Vec<f32>],
    a_peaks: &[f32],
    a_vol: u8,
    b_wavs: &[Vec<f32>],
    b_peaks: &[f32],
    b_vol: u8,
) -> (Vec<Vec<f32>>, Vec<f32>, f32) {
    let ga = layer_vol_to_gain(a_vol);
    let gb = layer_vol_to_gain(b_vol);
    let n_s = a_wavs.len().min(b_wavs.len());
    let mut out_wavs = Vec::with_capacity(n_s);
    let mut out_peaks = Vec::with_capacity(n_s);
    for i in 0..n_s {
        let n = a_wavs[i].len().min(b_wavs[i].len());
        let mut sum = Vec::with_capacity(n);
        for j in 0..n {
            sum.push(ga * a_wavs[i][j] + gb * b_wavs[i][j]);
        }
        out_wavs.push(sum);
        out_peaks.push(a_peaks[i].max(b_peaks[i]));
    }
    (out_wavs, out_peaks, ga + gb)
}

#[allow(clippy::too_many_arguments)]
fn eval_rendered_layer_vols(
    layer_wavs: &[Vec<f32>],
    layer_peaks: &[f32],
    cand_vols: &[u8],
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    brightness: f32,
    sr: u32,
) -> (f32, u8) {
    let mut best_loss = f32::INFINITY;
    let mut best_vol = cand_vols.first().copied().unwrap_or(15).clamp(1, 15);
    for &vol_raw in cand_vols {
        let vol = vol_raw.clamp(1, 15);
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (i, s) in samples.iter().enumerate() {
            let mix = mix_fixed_and_layer_vol(
                &fixed_sum_wavs[i],
                fixed_gain_sum,
                &layer_wavs[i],
                vol,
            );
            let ep_max = fixed_peaks[i].max(layer_peaks[i]);
            cand_feats.push(compute_audio_features(
                &mix,
                sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep_max,
            ));
        }
        let loss = compute_patch_loss(ref_feats, &cand_feats, primary_g1, dyns, brightness)
            + crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats);
        if loss < best_loss {
            best_loss = loss;
            best_vol = vol;
        }
    }
    (best_loss, best_vol)
}

#[allow(clippy::too_many_arguments)]
fn eval_layer_against_fixed(
    cand_g: &SidGenome,
    cand_f: &FilterSpec,
    cand_detune_cents: f32,
    cand_vol: u8,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> f32 {
    let f_opt = active_filter_opt(cand_f);
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    for (i, s) in samples.iter().enumerate() {
        let (y, ep) = render_single_chip_layer(
            cand_g,
            f_opt,
            cand_detune_cents,
            s,
            renderer,
            aa_decim,
        );
        let mix = mix_fixed_and_layer_vol(&fixed_sum_wavs[i], fixed_gain_sum, &y, cand_vol);
        let ep_max = fixed_peaks[i].max(ep);
        cand_feats.push(compute_audio_features(
            &mix,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
        ));
        dyns.push(s.velocity_dyn);
    }
    let primary_g1 = primary_g1_if_fixed.unwrap_or(cand_g);
    compute_patch_loss(ref_feats, &cand_feats, primary_g1, &dyns, brightness)
}

#[allow(clippy::too_many_arguments)]
fn try_eval_cross_sid_mix_batches_cuda(
    layer_jobs: &[crate::cuda_backend::GpuNoteJob],
    fixed_groups: &[(&[Vec<f32>], &[f32], f32)],
    mix_cands: &[(usize, usize, u8, &SidGenome)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Option<Vec<f32>> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    if !cuda.has_cross_sid_mix_gpu()
        || samples.is_empty()
        || mix_cands.is_empty()
        || layer_jobs.is_empty()
        || fixed_groups.is_empty()
    {
        return None;
    }
    let n_s = samples.len();
    if layer_jobs.len() % n_s != 0 {
        return None;
    }
    let n_layer_groups = layer_jobs.len() / n_s;

    // Group samples by (n_frames, common_fixed_len) so every slice in a GPU bucket matches cleanly.
    let mut buckets: BTreeMap<(usize, usize), Vec<usize>> = BTreeMap::new();
    for s_idx in 0..n_s {
        let nf0 = layer_jobs[s_idx].frame_ctrl.len().max(1);
        let n_out = nf0 * renderer.samples_per_frame;
        // Verify all layer groups have matching nf for this sample index.
        if (1..n_layer_groups).any(|lg| layer_jobs[lg * n_s + s_idx].frame_ctrl.len().max(1) != nf0) {
            return None;
        }
        let mut flen = n_out;
        for &(fw, _, _) in fixed_groups {
            if s_idx >= fw.len() {
                return None;
            }
            flen = flen.min(fw[s_idx].len());
        }
        buckets.entry((nf0, flen)).or_default().push(s_idx);
    }

    let n_cands = mix_cands.len();
    let mut feats_flat: Vec<Option<AudioFeatures>> = vec![None; n_cands * n_s];
    let n_fg = fixed_groups.len();

    for ((nf, _flen), s_indices) in buckets {
        let b_s = s_indices.len();
        if b_s == 0 {
            continue;
        }
        let n_out = nf * renderer.samples_per_frame;

        let mut b_jobs = Vec::with_capacity(n_layer_groups * b_s);
        for lg in 0..n_layer_groups {
            for &s_idx in &s_indices {
                b_jobs.push(layer_jobs[lg * n_s + s_idx].clone());
            }
        }

        let common_fixed_len = {
            let mut m = n_out;
            for &(fw, _, _) in fixed_groups {
                for &s_idx in &s_indices {
                    m = m.min(fw[s_idx].len());
                }
            }
            m
        };
        let mut b_fixed_refs: Vec<&[f32]> = Vec::with_capacity(n_fg * b_s);
        let mut b_fixed_peaks: Vec<f32> = Vec::with_capacity(n_fg * b_s);
        for &(fw, fp, _) in fixed_groups {
            for &s_idx in &s_indices {
                b_fixed_refs.push(&fw[s_idx][..common_fixed_len]);
                b_fixed_peaks.push(fp[s_idx]);
            }
        }

        let mut b_mixes = Vec::with_capacity(n_cands * b_s);
        for &(lg_idx, fg_idx, vol, _) in mix_cands {
            let fg_gain = fixed_groups[fg_idx].2;
            for (local_s, &s_idx) in s_indices.iter().enumerate() {
                let samp = &samples[s_idx];
                b_mixes.push(crate::cuda_backend::CrossSidMixSpec {
                    layer_job_idx: lg_idx * b_s + local_s,
                    fixed_idx: fg_idx * b_s + local_s,
                    fixed_gain_sum: fg_gain,
                    layer_vol: vol,
                    midi_pitch: samp.midi_pitch,
                    gate_sec: Some(samp.gate_sec as f64),
                });
            }
        }

        let chunk_feats = cuda
            .render_cross_sid_layer_mix_features_ex(
                &b_jobs,
                &b_fixed_refs,
                &b_fixed_peaks,
                &b_mixes,
                nf,
                renderer.samples_per_frame,
                n_out,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                true,
            )
            .ok()?;

        if chunk_feats.len() != n_cands * b_s {
            return None;
        }
        for (c_idx, feats_c) in chunk_feats.chunks_exact(b_s).enumerate() {
            for (local_s, &s_idx) in s_indices.iter().enumerate() {
                feats_flat[c_idx * n_s + s_idx] = Some(feats_c[local_s].clone());
            }
        }
    }

    let score_cand = |c_idx: usize| -> Option<f32> {
        let base = c_idx * n_s;
        let cand_feats: Vec<AudioFeatures> = feats_flat[base..base + n_s]
            .iter()
            .map(|o| o.as_ref().cloned())
            .collect::<Option<Vec<_>>>()?;
        Some(compute_patch_loss(
            ref_feats,
            &cand_feats,
            mix_cands[c_idx].3,
            dyns,
            brightness,
        ))
    };
    if use_par {
        (0..n_cands).into_par_iter().map(score_cand).collect()
    } else {
        (0..n_cands).map(score_cand).collect()
    }
}

#[allow(clippy::too_many_arguments)]
fn eval_filter_list_against_fixed(
    cand_g: &SidGenome,
    cand_detune_cents: f32,
    cand_vol: u8,
    filters: &[FilterSpec],
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    max_inner_threads: u8,
) -> Vec<f32> {
    if samples.is_empty() || filters.is_empty() {
        return vec![0.0; filters.len()];
    }
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let primary_g1 = primary_g1_if_fixed.unwrap_or(cand_g);
    let use_par = should_use_rayon(max_inner_threads);

    let n_s = samples.len();
    let total_note_jobs = filters.len().saturating_mul(n_s);
    if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_note_jobs))
    {
        let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
            .iter()
            .map(|s| {
                renderer.build_voice_frames(
                    cand_g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    cand_detune_cents,
                )
            })
            .collect();
        let mut flat_jobs = Vec::with_capacity(total_note_jobs);
        for fspec in filters {
            let f_opt = active_filter_opt(fspec);
            for s_idx in 0..n_s {
                flat_jobs.push(build_gpu_note_job_with_filter(
                    &vf_cache[s_idx],
                    cand_g,
                    f_opt,
                    renderer,
                    true,
                ));
            }
        }
        let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = (0..filters.len())
            .map(|f_idx| (f_idx, 0usize, cand_vol, primary_g1))
            .collect();
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
            &flat_jobs,
            &[(fixed_sum_wavs, fixed_peaks, fixed_gain_sum)],
            &mix_cands,
            samples,
            ref_feats,
            &dyns,
            brightness,
            renderer,
            aa_decim,
            use_par,
        ) {
            return losses;
        }
        let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
            flat_jobs.into_iter().enumerate().collect();
        if let Some((wavs, eps)) = try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim) {
            let score_f = |f_idx: usize| -> f32 {
                let base = f_idx * n_s;
                let mut cand_feats = Vec::with_capacity(n_s);
                for (i, s) in samples.iter().enumerate() {
                    let mix = mix_fixed_and_layer_vol(
                        &fixed_sum_wavs[i],
                        fixed_gain_sum,
                        &wavs[base + i],
                        cand_vol,
                    );
                    let ep_max = fixed_peaks[i].max(eps[base + i]);
                    cand_feats.push(compute_audio_features(
                        &mix,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_max,
                    ));
                }
                compute_patch_loss(ref_feats, &cand_feats, primary_g1, &dyns, brightness)
            };
            return if use_par {
                (0..filters.len()).into_par_iter().map(score_f).collect()
            } else {
                (0..filters.len()).map(score_f).collect()
            };
        }
    }

    let dry_cache: Vec<(Vec<f32>, usize, bool, f32)> = samples
        .iter()
        .map(|s| {
            renderer.synthesize_prefilter_dry_detuned_ex(
                cand_g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                1,
                true,
                cand_detune_cents,
                aa_decim,
            )
        })
        .collect();

    let eval_one = |fspec: &FilterSpec| {
        let f_opt = active_filter_opt(fspec);
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (i, s) in samples.iter().enumerate() {
            let (ref dry, n_frames, has_t0, env_peak) = dry_cache[i];
            let y = renderer.apply_filter_to_dry_ex(
                dry,
                n_frames,
                has_t0,
                f_opt,
                cand_g.role_ch,
                true,
                aa_decim,
            );
            let mix = mix_fixed_and_layer_vol(&fixed_sum_wavs[i], fixed_gain_sum, &y, cand_vol);
            let ep_max = fixed_peaks[i].max(env_peak);
            cand_feats.push(compute_audio_features(
                &mix,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep_max,
            ));
        }
        compute_patch_loss(ref_feats, &cand_feats, primary_g1, &dyns, brightness)
    };

    if use_par {
        filters.par_iter().map(eval_one).collect()
    } else {
        filters.iter().map(eval_one).collect()
    }
}

#[derive(Clone)]
struct CrossSidCandGroup {
    genome: SidGenome,
    detune_cents: f32,
    role: u8,
    filters: Vec<FilterSpec>,
    cand_vols: &'static [u8],
}

fn build_cross_sid_candidate_library(
    base_g1: &SidGenome,
    multispeed: i32,
) -> Vec<CrossSidCandGroup> {
    let ms = multispeed.max(0);
    let mut library: Vec<CrossSidCandGroup> = Vec::with_capacity(110);
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    // Role A1 — Short Transient / Hammer / Chiff Layer (S = 0 so sustain is untouched!)
    let mut role_a_filters = Vec::with_capacity(10);
    for &cut in &[0x48u8, 0x70, 0x98, 0xC0] {
        for &res in &[2u8, 6] {
            role_a_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x40u8, 0x78] {
        role_a_filters.push(make_cross_filter(0xC0, cut, 2));
    }

    for &(ad, sr) in &[(0x02u8, 0x02u8), (0x04, 0x04), (0x06, 0x05)] {
        for &w in &[0x81u8, 0x41, 0x21, 0x51] {
            let note_opts: &[u8] = if w == 0x81 {
                &[0x00, 0x80 | 48, 0x80 | 68]
            } else {
                &[0x00, 0x0C]
            };
            for &wt_n in note_opts {
                let mut g = SidGenome::default();
                g.ad = ad;
                g.sr = sr; // S == 0
                g.gatetimer = base_g1.gatetimer;
                g.firstwave = 0xFF;
                g.role_ch = 0;
                g.pt_init = base_pt;
                set_wt_rows_with_loop(&mut g, &[(w, wt_n)], -1);
                sanitize_pulsetable(&mut g);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                strip_ringmod_sync_bits(&mut g);
                maybe_inherit_primary_vibrato(&mut g, base_g1);
                library.push(CrossSidCandGroup {
                    genome: g,
                    detune_cents: 0.0,
                    role: 0,
                    filters: role_a_filters.clone(),
                    cand_vols: &[2, 4, 7, 11, 15],
                });
            }
        }
    }

    // Role A2 — Sustained Low-Volume Breath / Air Noise (0x81 with BP/HP, vol = 2..5..15)
    let mut role_a_breath_filters = Vec::with_capacity(8);
    for &cut in &[0x50u8, 0x78, 0xA8] {
        for &res in &[2u8, 5] {
            role_a_breath_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x58u8, 0x88] {
        role_a_breath_filters.push(make_cross_filter(0xC0, cut, 2));
    }
    for &(ad, sr) in &[(0x29u8, 0xC8u8), (0x08, 0xA8)] {
        for &wt_n in &[0x00u8, 0x80 | 48, 0x80 | 68] {
            let mut g = SidGenome::default();
            g.ad = ad;
            g.sr = sr;
            g.gatetimer = base_g1.gatetimer;
            g.firstwave = 0xFF;
            g.role_ch = 0;
            g.pt_init = base_pt;
            set_wt_rows_with_loop(&mut g, &[(0x81, wt_n)], -1);
            sanitize_pulsetable(&mut g);
            enforce_nohr_noise_invariant(&mut g, ms);
            clamp_cmd_setsr_invariant(&mut g);
            strip_ringmod_sync_bits(&mut g);
            library.push(CrossSidCandGroup {
                genome: g,
                detune_cents: 0.0,
                role: 3,
                filters: role_a_breath_filters.clone(),
                cand_vols: &[2, 3, 5, 8, 15],
            });
        }
    }

    // Role B — Upper Harmonic Overtones & Formant Layer (+12, +19, +24 semitones; BP 0xA0 & LP 0x90)
    let mut role_b_filters = Vec::with_capacity(11);
    for &cut in &[0x38u8, 0x58, 0x78, 0xA0] {
        for &res in &[3u8, 6] {
            role_b_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x28u8, 0x50, 0x80] {
        role_b_filters.push(make_cross_filter(0x90, cut, 2));
    }
    let mut role_b_adsrs: Vec<(u8, u8)> = vec![(base_g1.ad, base_g1.sr)];
    if !role_b_adsrs.contains(&(0x39u8, 0xA8u8)) {
        role_b_adsrs.push((0x39u8, 0xA8u8));
    }
    for &w in &[0x11u8, 0x21, 0x41, 0x61] {
        for &wt_n in &[0x00u8, 0x0C, 0x13, 0x18] {
            let det_opts: &[f32] = if wt_n <= 0x0C { &[0.0f32, 6.0] } else { &[0.0f32] };
            for &(ad, sr) in &role_b_adsrs {
                for &det in det_opts {
                    let mut g = SidGenome::default();
                    g.ad = ad;
                    g.sr = sr;
                    g.gatetimer = base_g1.gatetimer;
                    g.firstwave = 0xFF;
                    g.role_ch = 0;
                    g.pt_init = base_pt;
                    set_wt_rows_with_loop(&mut g, &[(w, wt_n)], -1);
                    sanitize_pulsetable(&mut g);
                    enforce_nohr_noise_invariant(&mut g, ms);
                    clamp_cmd_setsr_invariant(&mut g);
                    strip_ringmod_sync_bits(&mut g);
                    maybe_inherit_primary_vibrato(&mut g, base_g1);
                    library.push(CrossSidCandGroup {
                        genome: g,
                        detune_cents: det,
                        role: 1,
                        filters: role_b_filters.clone(),
                        cand_vols: &[2, 4, 7, 11, 15],
                    });
                }
            }
        }
    }

    // Role C — Detuned Unison / Ensemble Layer (±6..±10 cents)
    let mut role_c_filters = Vec::with_capacity(7);
    for &cut in &[0x30u8, 0x58, 0x88, 0xB8] {
        role_c_filters.push(make_cross_filter(0x90, cut, 2));
    }
    for &cut in &[0x48u8, 0x78] {
        role_c_filters.push(make_cross_filter(0xB0, cut, 3));
    }
    role_c_filters.push(FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x28,
        filt_res: 3,
        filt_voice_mask: 0x07,
        filt_env_start: 0xB0,
        filt_env_ticks: 18,
        filt_env_step: -6,
        ..FilterSpec::default()
    });

    let mut role_c_base_genomes: Vec<SidGenome> = Vec::with_capacity(5);
    for &pw in &[0x0320u16, 0x0680] {
        let mut g = *base_g1;
        g.role_ch = 0;
        g.pt_init = pw;
        g.pt_lfo_speed = 4;
        g.pt_lfo_ticks = 28;
        strip_ringmod_sync_bits(&mut g);
        sanitize_pulsetable(&mut g);
        enforce_nohr_noise_invariant(&mut g, ms);
        clamp_cmd_setsr_invariant(&mut g);
        role_c_base_genomes.push(g);
    }
    for &(w, pw) in &[(0x41u8, 0x0320u16), (0x41, 0x0680), (0x21, base_pt), (0x11, base_pt)] {
        let mut g = SidGenome::default();
        g.ad = base_g1.ad;
        g.sr = base_g1.sr;
        g.gatetimer = base_g1.gatetimer;
        g.firstwave = 0xFF;
        g.role_ch = 0;
        g.pt_init = pw;
        g.pt_lfo_speed = if w == 0x41 { 4 } else { 0 };
        g.pt_lfo_ticks = if w == 0x41 { 28 } else { 0 };
        set_wt_rows_with_loop(&mut g, &[(w, 0x00)], -1);
        sanitize_pulsetable(&mut g);
        enforce_nohr_noise_invariant(&mut g, ms);
        clamp_cmd_setsr_invariant(&mut g);
        strip_ringmod_sync_bits(&mut g);
        maybe_inherit_primary_vibrato(&mut g, base_g1);
        role_c_base_genomes.push(g);
    }
    for g in role_c_base_genomes {
        for &det in &[6.0f32, -6.0, 10.0, -10.0] {
            library.push(CrossSidCandGroup {
                genome: g,
                detune_cents: det,
                role: 2,
                filters: role_c_filters.clone(),
                cand_vols: &[4, 8, 12, 15],
            });
        }
    }

    library
}

#[inline]
#[allow(dead_code)]
fn ref_has_secondary_attack_or_swell(ref_feats: &[AudioFeatures]) -> bool {
    for rf in ref_feats {
        if rf.rms.is_empty() {
            continue;
        }
        // Late swell peak after frames 0..1
        if rf.rise_frame >= 2
            && rf.rise_frame < rf.rms.len()
            && rf.rms[0] < rf.rms[rf.rise_frame] * 0.75
        {
            return true;
        }
        // Secondary attack / double-strike dip-then-rise in frames 2..min(gate_frames, 10)
        let check_end = rf.gate_frames.min(10).min(rf.rms.len());
        let mut seen_initial_peak = rf.rms[0] >= 0.20;
        for f in 2..check_end {
            if rf.rms[f - 1] >= 0.20 && rf.rms[f - 1] > rf.rms[0] * 0.5 {
                seen_initial_peak = true;
            }
            if seen_initial_peak && rf.rms[f] >= 0.25 && rf.rms[f] > rf.rms[f - 1] * 1.15 {
                return true;
            }
        }
    }
    false
}

#[allow(clippy::too_many_arguments)]
fn polish_cross_sid_layer(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_detune: f32,
    init_vol: u8,
    init_l: f32,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    polish_cross_sid_layer_capped(
        init_g, init_f, init_detune, init_vol, init_l,
        fixed_sum_wavs, fixed_peaks, fixed_gain_sum,
        primary_g1_if_fixed, allow_ringmod_sync, allow_detune,
        samples, ref_feats, multispeed, brightness, renderer, opts, None,
    )
}

fn polish_cross_sid_layer_capped(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_detune: f32,
    init_vol: u8,
    init_l: f32,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    abort_above: Option<f32>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let mut best_g = init_g;
    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }
    let mut best_f = init_f;
    let mut best_detune = if allow_detune { init_detune } else { 0.0 };
    let mut best_vol = init_vol.clamp(1, 15);
    let mut best_l = init_l;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let polish_vol = |cur_g: &SidGenome,
                      cur_f: &FilterSpec,
                      cur_detune: f32,
                      cur_vol: &mut u8,
                      cur_l: &mut f32| {
        if samples.is_empty() {
            return;
        }
        let (layer_wavs, layer_peaks) =
            render_layer_wavs(cur_g, cur_f, cur_detune, samples, renderer, aa_decim);
        let primary_g1 = primary_g1_if_fixed.unwrap_or(cur_g);
        for step in [4i32, 2, 1] {
            let mut v_cands = Vec::with_capacity(4);
            for &k in &[2i32, 1, -1, -2] {
                let v = ((*cur_vol as i32) + k * step).clamp(1, 15) as u8;
                if v != *cur_vol && !v_cands.contains(&v) {
                    v_cands.push(v);
                }
            }
            if v_cands.is_empty() {
                continue;
            }
            let (vl, vv) = eval_rendered_layer_vols(
                &layer_wavs,
                &layer_peaks,
                &v_cands,
                fixed_sum_wavs,
                fixed_peaks,
                fixed_gain_sum,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer.sr,
            );
            if vl < *cur_l {
                *cur_l = vl;
                *cur_vol = vv;
            }
        }
    };

    let eval_f_cands = |f_cands: Vec<FilterSpec>,
                        cur_g: &SidGenome,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_f: &mut FilterSpec,
                        cur_l: &mut f32| {
        // Deduplicate inactive filter specs (filt_enabled == 0 or filt_voice_mask == 0)
        let mut seen_inactive = false;
        let f_cands: Vec<FilterSpec> = f_cands
            .into_iter()
            .filter(|f| {
                if f.filt_enabled == 0 || (f.filt_voice_mask & 0x07) == 0 {
                    if seen_inactive {
                        return false;
                    }
                    seen_inactive = true;
                }
                true
            })
            .collect();
        if f_cands.is_empty() {
            return;
        }
        let losses = eval_filter_list_against_fixed(
            cur_g,
            cur_detune,
            cur_vol,
            &f_cands,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_gain_sum,
            primary_g1_if_fixed,
            samples,
            ref_feats,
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

    let eval_g_cands = |mut g_cands: Vec<SidGenome>,
                        cur_f: &FilterSpec,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_g: &mut SidGenome,
                        cur_l: &mut f32| {
        if g_cands.is_empty() {
            return;
        }
        if !allow_ringmod_sync {
            for cg in &mut g_cands {
                strip_ringmod_sync_bits(cg);
            }
        }
        let n_s = samples.len();
        let total_jobs = g_cands.len().saturating_mul(n_s);
        let f_opt = active_filter_opt(cur_f);
        let gpu_losses: Option<Vec<f32>> = if n_s > 0
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_jobs))
        {
            let mut flat_jobs = Vec::with_capacity(total_jobs);
            for cg in &g_cands {
                for s in samples {
                    let vf = renderer.build_voice_frames(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        cur_detune,
                    );
                    flat_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = g_cands
                .iter()
                .enumerate()
                .map(|(g_idx, cg)| (g_idx, 0usize, cur_vol, primary_g1_if_fixed.unwrap_or(cg)))
                .collect();
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &flat_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_gain_sum)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer,
                aa_decim,
                use_par,
            ) {
                Some(losses)
            } else {
                let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                    flat_jobs.into_iter().enumerate().collect();
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps)| {
                    let score_g = |g_idx: usize| -> f32 {
                        let base = g_idx * n_s;
                        let mut cand_feats = Vec::with_capacity(n_s);
                        for (i, s) in samples.iter().enumerate() {
                            let mix = mix_fixed_and_layer_vol(
                                &fixed_sum_wavs[i],
                                fixed_gain_sum,
                                &wavs[base + i],
                                cur_vol,
                            );
                            let ep_max = fixed_peaks[i].max(eps[base + i]);
                            cand_feats.push(compute_audio_features(
                                &mix,
                                renderer.sr,
                                s.midi_pitch,
                                Some(s.gate_sec as f64),
                                ep_max,
                            ));
                        }
                        let primary_g1 = primary_g1_if_fixed.unwrap_or(&g_cands[g_idx]);
                        compute_patch_loss(ref_feats, &cand_feats, primary_g1, &dyns, brightness)
                    };
                    if use_par {
                        (0..g_cands.len()).into_par_iter().map(score_g).collect()
                    } else {
                        (0..g_cands.len()).map(score_g).collect()
                    }
                })
            }
        } else {
            None
        };

        let losses: Vec<f32> = if let Some(gl) = gpu_losses {
            gl
        } else {
            let run_one = |cg: &SidGenome| {
                eval_layer_against_fixed(
                    cg,
                    cur_f,
                    cur_detune,
                    cur_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    brightness,
                    renderer,
                    aa_decim,
                )
            };
            if use_par {
                g_cands.par_iter().map(run_one).collect()
            } else {
                g_cands.iter().map(run_one).collect()
            }
        };
        for (gl, gcand) in losses.into_iter().zip(g_cands.into_iter()) {
            if gl < *cur_l {
                *cur_l = gl;
                *cur_g = gcand;
            }
        }
    };

    // 1. Filter mode / enabled / cutoff / resonance / envelope
    let mut filter_seeds: Vec<FilterSpec> = Vec::new();
    let active_mask = (1u8 << (best_g.role_ch & 0x07)) | best_f.filt_voice_mask | 0x07;
    if best_f.filt_enabled != 0 {
        for &mode in &[0x90u8, 0xA0, 0xC0, 0xB0] {
            if mode != best_f.filt_mode {
                let mut f = best_f;
                f.filt_mode = mode;
                f.filt_voice_mask = active_mask;
                filter_seeds.push(f);
            }
        }
        let mut dry_f = best_f;
        dry_f.filt_enabled = 0;
        filter_seeds.push(dry_f);
    } else {
        for &mode in &[0x90u8, 0xA0, 0xC0] {
            for &cut in &[0x38u8, 0x60, 0x90] {
                filter_seeds.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: mode,
                    filt_cutoff: cut,
                    filt_res: 2,
                    filt_voice_mask: active_mask,
                    ..FilterSpec::default()
                });
            }
        }
    }
    eval_f_cands(filter_seeds, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);

    let coalesce_cuda = !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|c| c.has_cross_sid_mix_gpu());

    let polish_filter_cutoff_res_env =
        |cur_g: &SidGenome,
         cur_detune: f32,
         cur_vol: u8,
         cur_f: &mut FilterSpec,
         cur_l: &mut f32,
         include_env: bool| {
            if cur_f.filt_enabled == 0 {
                return;
            }
            if coalesce_cuda {
                let mut cut_res_cands = Vec::with_capacity(28);
                for &dc in &[-32i32, -24, -16, -12, -8, -4, -2, 2, 4, 8, 12, 16, 24, 32] {
                    let mut f = *cur_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                    cut_res_cands.push(f);
                }
                for r in 0u8..=15u8 {
                    if r != cur_f.filt_res {
                        let mut f = *cur_f;
                        f.filt_res = r;
                        cut_res_cands.push(f);
                    }
                }
                eval_f_cands(cut_res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            } else {
                for step in [16i32, 8, 4, 2] {
                    let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                        .iter()
                        .map(|&k| {
                            let mut f = *cur_f;
                            f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                            f
                        })
                        .collect();
                    eval_f_cands(cut_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
                }
                let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                    .map(|r| {
                        let mut f = *cur_f;
                        f.filt_res = r;
                        f
                    })
                    .collect();
                eval_f_cands(res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }

            if include_env {
                let mut env_cands = Vec::new();
                if coalesce_cuda {
                    for &dc in &[-6i32, -3, -2, 2, 3, 6] {
                        let mut f = *cur_f;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                        env_cands.push(f);
                    }
                }
                if cur_f.filt_env_ticks > 0 {
                    for ds in [-24i32, -12, 12, 24] {
                        let mut f = *cur_f;
                        f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
                        env_cands.push(f);
                    }
                    for &step in &[-14i8, -11, -8, -5, -3, 3, 6, 10] {
                        let mut f = *cur_f;
                        f.filt_env_step = step;
                        env_cands.push(f);
                    }
                    for &ticks in &[8u8, 14, 20, 28] {
                        let mut f = *cur_f;
                        f.filt_env_ticks = ticks;
                        env_cands.push(f);
                    }
                    let mut f_no_env = *cur_f;
                    f_no_env.filt_env_ticks = 0;
                    f_no_env.filt_env_start = 0;
                    f_no_env.filt_env_step = 0;
                    env_cands.push(f_no_env);
                } else if (cur_f.filt_mode & 0x10) != 0 {
                    for &start_c in &[0xA0u8, 0xD0] {
                        for &step in &[-6i8, -10] {
                            let mut f = *cur_f;
                            f.filt_env_start = start_c;
                            f.filt_env_ticks = 14;
                            f.filt_env_step = step;
                            env_cands.push(f);
                        }
                    }
                }
                eval_f_cands(env_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }
        };

    polish_filter_cutoff_res_env(&best_g, best_detune, best_vol, &mut best_f, &mut best_l, true);
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    if let Some(cap) = abort_above {
        if best_l > cap {
            return (best_l, best_g, best_f, best_detune, best_vol);
        }
    }

    // 2. ADSR A / D / S / R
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
    eval_g_cands(ad_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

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
    eval_g_cands(r_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    // 3. Pulse width + LFO modulation
    if genome_uses_pulse(&best_g) {
        for step in [96i32, 32, 8] {
            let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut c = best_g;
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0040, 0x0FC0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_g_cands(pw_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        }
        let mut lfo_cands = Vec::new();
        for &spd in &[0u8, 2, 4, 8] {
            let mut c = best_g;
            c.pt_lfo_speed = spd;
            c.pt_lfo_ticks = if spd > 0 && c.pt_lfo_ticks == 0 {
                28
            } else {
                c.pt_lfo_ticks
            };
            sanitize_pulsetable(&mut c);
            lfo_cands.push(c);
        }
        eval_g_cands(lfo_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
    }

    // 4. Waveform / note-offset
    if best_g.wt_len == 1 {
        let mut wf_cands = Vec::new();
        let cur_w = best_g.wt_wave[0];
        let cur_n = best_g.wt_note[0];
        if (cur_w & 0x80) != 0 {
            for &n_off in &[0x00u8, 0x80 | 36, 0x80 | 48, 0x80 | 58, 0x80 | 68, 0x80 | 78] {
                if n_off != cur_n {
                    let mut c = best_g;
                    c.wt_note[0] = n_off;
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    wf_cands.push(c);
                }
            }
        } else if allow_ringmod_sync && (cur_w & 0x06) != 0 {
            for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
                let mut c = best_g;
                c.ring_mod_ratio =
                    (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                wf_cands.push(c);
            }
            for &n_off in &[0x00u8, 0x0C] {
                if n_off != cur_n {
                    let mut c = best_g;
                    c.wt_note[0] = n_off;
                    wf_cands.push(c);
                }
            }
        } else {
            for &w in &[0x11u8, 0x21, 0x41, 0x51, 0x61] {
                for &n_off in &[0x00u8, 0x0C, 0x13, 0x18] {
                    if w == cur_w && n_off == cur_n {
                        continue;
                    }
                    let mut c = best_g;
                    c.wt_wave[0] = w;
                    c.wt_note[0] = n_off;
                    sanitize_pulsetable(&mut c);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    wf_cands.push(c);
                }
            }
        }
        eval_g_cands(wf_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
    }

    // 4b. Per-layer detune cents polish (±12 cents)
    if allow_detune {
        let detune_grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
        let detune_cands: Vec<f32> = detune_grid
            .iter()
            .copied()
            .filter(|&d| (d - best_detune).abs() > 1e-3)
            .collect();
        if !detune_cands.is_empty() {
            let run_one = |&d: &f32| {
                eval_layer_against_fixed(
                    &best_g,
                    &best_f,
                    d,
                    best_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    brightness,
                    renderer,
                    aa_decim,
                )
            };
            let losses: Vec<f32> = if use_par {
                detune_cands.par_iter().map(run_one).collect()
            } else {
                detune_cands.iter().map(run_one).collect()
            };
            for (dl, d) in losses.into_iter().zip(detune_cands.into_iter()) {
                if dl < best_l {
                    best_l = dl;
                    best_detune = d;
                }
            }
        }
    }

    // 4c. Signal-driven Layer Start Delay (delay_frames 1..=3) for Cross-SID Layer 2/3
    if primary_g1_if_fixed.is_some() {
        let prev_l = best_l;
        let delay_cands: Vec<SidGenome> = (1u8..=3u8)
            .map(|d| with_silent_delay(&best_g, d))
            .collect();
        eval_g_cands(delay_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        if best_l < prev_l {
            // Re-polish ADSR & vol against delayed onset
            let base_a = (best_g.ad >> 4) & 0x0F;
            let base_d = best_g.ad & 0x0F;
            let mut d_cands = Vec::with_capacity(6);
            for dd in [-2i32, -1, 1, 2] {
                let mut cg = best_g;
                cg.ad = (base_a << 4) | (((base_d as i32) + dd).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut cg, ms);
                clamp_cmd_setsr_invariant(&mut cg);
                d_cands.push(cg);
            }
            eval_g_cands(d_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
            let (d_wavs, d_peaks) = render_layer_wavs(&best_g, &best_f, best_detune, samples, renderer, aa_decim);
            let (vl, vv) = eval_rendered_layer_vols(
                &d_wavs,
                &d_peaks,
                &[4u8, 6, 8, 10, 12, 14, 15],
                fixed_sum_wavs,
                fixed_peaks,
                fixed_gain_sum,
                primary_g1_if_fixed.unwrap(),
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer.sr,
            );
            if vl < best_l {
                best_l = vl;
                best_vol = vv;
            }
        }
    }

    // 4d. 4-bit $D418 volume polish across 1..=15 (reusing single y_layer render!)
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    // 5. Re-align filter cutoff & resonance after ADSR/PW/Wave/Detune/Vol polish
    if best_f.filt_enabled != 0 {
        if coalesce_cuda {
            let mut post_f_cands = Vec::with_capacity(26);
            for &dc in &[-16i32, -12, -8, -4, -2, 2, 4, 8, 12, 16] {
                let mut f = best_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                post_f_cands.push(f);
            }
            for r in 0u8..=15u8 {
                if r != best_f.filt_res {
                    let mut f = best_f;
                    f.filt_res = r;
                    post_f_cands.push(f);
                }
            }
            eval_f_cands(post_f_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
        } else {
            for step in [8i32, 4, 2] {
                let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&k| {
                        let mut f = best_f;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                        f
                    })
                    .collect();
                eval_f_cands(cut_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
            }
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .map(|r| {
                    let mut f = best_f;
                    f.filt_res = r;
                    f
                })
                .collect();
            eval_f_cands(res_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
        }
        polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
    }

    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }

    (best_l, best_g, best_f, best_detune, best_vol)
}

#[allow(clippy::too_many_arguments)]
fn screen_and_polish_cross_sid_layer(
    library: &[CrossSidCandGroup],
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    if let Some((st, p_lo, _)) = subprog {
        report_subprogress(st, p_lo, 1, 1, f32::INFINITY);
    }

    let mut tasks: Vec<(usize, FilterSpec)> = Vec::new();
    for (g_idx, grp) in library.iter().enumerate() {
        for &fspec in &grp.filters {
            tasks.push((g_idx, fspec));
        }
    }

    let n_s = samples.len();
    let total_note_jobs = tasks.len().saturating_mul(n_s);
    let cuda_ranked: Option<Vec<(f32, usize, FilterSpec, u8)>> = if n_s > 0
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_note_jobs))
    {
        let render_vf = |grp: &CrossSidCandGroup| -> Vec<crate::sid_model::VoiceFrameSequence> {
            samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames(
                        &grp.genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        grp.detune_cents,
                    )
                })
                .collect()
        };
        let vf_caches: Vec<Vec<crate::sid_model::VoiceFrameSequence>> = if use_par {
            library.par_iter().map(render_vf).collect()
        } else {
            library.iter().map(render_vf).collect()
        };

        let flat_jobs: Vec<crate::cuda_backend::GpuNoteJob> = if use_par {
            (0..total_note_jobs)
                .into_par_iter()
                .map(|job_i| {
                    let t_idx = job_i / n_s;
                    let s_idx = job_i % n_s;
                    let (g_idx, fspec) = tasks[t_idx];
                    let g = &library[g_idx].genome;
                    let vf = &vf_caches[g_idx][s_idx];
                    build_gpu_note_job_with_filter(
                        vf,
                        g,
                        active_filter_opt(&fspec),
                        renderer,
                        true,
                    )
                })
                .collect()
        } else {
            let mut v = Vec::with_capacity(total_note_jobs);
            for &(g_idx, fspec) in &tasks {
                let g = &library[g_idx].genome;
                let f_opt = active_filter_opt(&fspec);
                for s_idx in 0..n_s {
                    v.push(build_gpu_note_job_with_filter(
                        &vf_caches[g_idx][s_idx],
                        g,
                        f_opt,
                        renderer,
                        true,
                    ));
                }
            }
            v
        };

        let total_vols: usize = tasks.iter().map(|&(gi, _)| library[gi].cand_vols.len()).sum();
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::with_capacity(total_vols);
        let mut task_ranges: Vec<(usize, usize)> = Vec::with_capacity(tasks.len());
        for (t_idx, &(g_idx, _)) in tasks.iter().enumerate() {
            let start = mix_cands.len();
            let vols = library[g_idx].cand_vols;
            for &v in vols {
                mix_cands.push((t_idx, 0usize, v, primary_g1));
            }
            task_ranges.push((start, mix_cands.len()));
        }

        if let Some(mix_losses) = try_eval_cross_sid_mix_batches_cuda(
            &flat_jobs,
            &[(fixed_sum_wavs, fixed_peaks, fixed_gain_sum)],
            &mix_cands,
            samples,
            ref_feats,
            &dyns,
            brightness,
            renderer,
            aa_decim,
            use_par,
        ) {
            Some(
                tasks
                    .iter()
                    .enumerate()
                    .map(|(t_idx, &(g_idx, fspec))| {
                        let (lo, hi) = task_ranges[t_idx];
                        let vols = library[g_idx].cand_vols;
                        let mut best_loss = f32::INFINITY;
                        let mut best_vol = vols.first().copied().unwrap_or(15).clamp(1, 15);
                        for (off, &vl) in mix_losses[lo..hi].iter().enumerate() {
                            if vl < best_loss {
                                best_loss = vl;
                                best_vol = vols[off].clamp(1, 15);
                            }
                        }
                        (best_loss, g_idx, fspec, best_vol)
                    })
                    .collect(),
            )
        } else {
            let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                flat_jobs.into_iter().enumerate().collect();
            try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps)| {
                let score_task = |t_idx: usize| -> (f32, usize, FilterSpec, u8) {
                    let (g_idx, fspec) = tasks[t_idx];
                    let base = t_idx * n_s;
                    let (loss, best_vol) = eval_rendered_layer_vols(
                        &wavs[base..base + n_s],
                        &eps[base..base + n_s],
                        library[g_idx].cand_vols,
                        fixed_sum_wavs,
                        fixed_peaks,
                        fixed_gain_sum,
                        primary_g1,
                        samples,
                        ref_feats,
                        &dyns,
                        brightness,
                        renderer.sr,
                    );
                    (loss, g_idx, fspec, best_vol)
                };
                if use_par {
                    (0..tasks.len()).into_par_iter().map(score_task).collect()
                } else {
                    (0..tasks.len()).map(score_task).collect()
                }
            })
        }
    } else {
        None
    };

    let mut ranked: Vec<(f32, usize, FilterSpec, u8)> = if let Some(r) = cuda_ranked {
        r
    } else {
        // CPU fallback: pre-render dry prefilter PCM once per unique candidate group
        let render_dry =
            |grp: &CrossSidCandGroup| -> Vec<(Vec<f32>, usize, bool, f32)> {
                samples
                    .iter()
                    .map(|s| {
                        renderer.synthesize_prefilter_dry_detuned_ex(
                            &grp.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            grp.detune_cents,
                            aa_decim,
                        )
                    })
                    .collect()
            };
        let dry_caches: Vec<Vec<(Vec<f32>, usize, bool, f32)>> = if use_par {
            library.par_iter().map(render_dry).collect()
        } else {
            library.iter().map(render_dry).collect()
        };

        let eval_task = |&(g_idx, fspec): &(usize, FilterSpec)| -> (f32, usize, FilterSpec, u8) {
            let grp = &library[g_idx];
            let g = &grp.genome;
            let dcache = &dry_caches[g_idx];
            let f_opt = active_filter_opt(&fspec);
            let mut layer_wavs = Vec::with_capacity(samples.len());
            let mut layer_peaks = Vec::with_capacity(samples.len());
            for i in 0..samples.len() {
                let (ref dry, n_frames, has_t0, env_peak) = dcache[i];
                let y = renderer.apply_filter_to_dry_ex(
                    dry,
                    n_frames,
                    has_t0,
                    f_opt,
                    g.role_ch,
                    true,
                    aa_decim,
                );
                layer_wavs.push(y);
                layer_peaks.push(env_peak);
            }
            let (loss, best_vol) = eval_rendered_layer_vols(
                &layer_wavs,
                &layer_peaks,
                grp.cand_vols,
                fixed_sum_wavs,
                fixed_peaks,
                fixed_gain_sum,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer.sr,
            );
            (loss, g_idx, fspec, best_vol)
        };

        if use_par {
            tasks.par_iter().map(eval_task).collect()
        } else {
            tasks.iter().map(eval_task).collect()
        }
    };
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
    if let Some((st, p_lo, p_hi)) = subprog {
        let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
        report_subprogress(st, mid_p, 1, 1, ranked.first().map(|r| r.0).unwrap_or(f32::INFINITY));
    }

    // Diversity selection across complementary roles (Role A1 S=0, Role B overtone/formant, Role C detuned, Role A2 breath, Role D blue-island)
    let mut top_seeds: Vec<(f32, SidGenome, FilterSpec, f32, u8)> = Vec::with_capacity(6);
    let mut seen_roles = [false; 5];
    let mut seen_keys: Vec<(GenomeCacheKey, i32, u8)> = Vec::new();
    if let Some(&(l0, gi0, f0, v0)) = ranked.first() {
        let grp0 = &library[gi0];
        let k0 = (
            genome_cache_key(&grp0.genome, 1, multispeed),
            (grp0.detune_cents * 10.0).round() as i32,
            grp0.role,
        );
        top_seeds.push((l0, grp0.genome, f0, grp0.detune_cents, v0));
        seen_roles[(grp0.role as usize).min(4)] = true;
        seen_keys.push(k0);

        // Include best seed from each remaining complementary role
        for &(l, gi, f, v) in ranked.iter().skip(1) {
            let grp = &library[gi];
            let r_idx = (grp.role as usize).min(4);
            if !seen_roles[r_idx] {
                seen_roles[r_idx] = true;
                let k = (
                    genome_cache_key(&grp.genome, 1, multispeed),
                    (grp.detune_cents * 10.0).round() as i32,
                    grp.role,
                );
                seen_keys.push(k);
                top_seeds.push((l, grp.genome, f, grp.detune_cents, v));
                if seen_roles.iter().all(|&x| x) {
                    break;
                }
            }
        }

        // Ensure at least one detuned candidate is also polished if none selected yet
        if !top_seeds.iter().any(|s| s.3.abs() > 0.5) {
            if let Some(&(l, gi, f, v)) = ranked
                .iter()
                .find(|&&(_, gi, _, _)| library[gi].detune_cents.abs() > 0.5)
            {
                let grp = &library[gi];
                top_seeds.push((l, grp.genome, f, grp.detune_cents, v));
            }
        }
    }

    let mut best_l = f32::INFINITY;
    let mut best_g = SidGenome::default();
    let mut best_f = FilterSpec::default();
    let mut best_det = 0.0f32;
    let mut best_vol = 15u8;
    let n_top_seeds = top_seeds.len().max(1);
    for (seed_i, (init_l, init_g, init_f, init_det, init_vol)) in top_seeds.into_iter().enumerate() {
        if let Some((st, p_lo, p_hi)) = subprog {
            let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
            let pct = mid_p + (((seed_i + 1) * (p_hi.saturating_sub(mid_p) as usize)) / n_top_seeds) as u8;
            report_subprogress(st, pct, 1, 1, best_l);
        }
        let cap_opt = if best_l.is_finite() { Some(best_l * 1.35 + 0.05) } else { None };
        let (pl, pg, pf, pdet, pvol) = polish_cross_sid_layer_capped(
            init_g,
            init_f,
            init_det,
            init_vol,
            init_l,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_gain_sum,
            Some(primary_g1),
            false,
            true,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
            cap_opt,
        );
        if pl < best_l {
            best_l = pl;
            best_g = pg;
            best_f = pf;
            best_det = pdet;
            best_vol = pvol;
        }
    }

    (best_l, best_g, best_f, best_det, best_vol)
}

#[derive(Clone, Copy)]
struct CrossSidLayerSpec {
    genome: SidGenome,
    filter: FilterSpec,
    detune_cents: f32,
    vol: u8,
}

fn analyze_ref_erb_band_cutoffs(ref_feats: &[AudioFeatures], is_6581: bool) -> (u8, u8, u8) {
    if ref_feats.is_empty() {
        return (0x1C, 0x48, 0x88);
    }
    let inv_n = 1.0f32 / (ref_feats.len() as f32);
    let mut mean_sust = [0.0f32; 24];
    let mut mean_att = [0.0f32; 24];
    for rf in ref_feats {
        for b in 0..24 {
            mean_sust[b] += rf.sust_erb[b] * inv_n;
            mean_att[b] += rf.att_erb[b] * inv_n;
        }
    }
    let erb_center = |b: usize| -> f64 {
        0.5 * (crate::sid_model::ERB_BAND_EDGES[b] + crate::sid_model::ERB_BAND_EDGES[b + 1])
    };

    // Low-body rolloff (0x14..0x28): weighted centroid of low/mid ERB bands 0..10
    let mut low_w_sum = 0.0f64;
    let mut low_hz_sum = 0.0f64;
    for b in 0..10 {
        let w = (mean_sust[b].max(0.0) as f64).powi(2);
        low_w_sum += w;
        low_hz_sum += w * erb_center(b);
    }
    let low_hz = if low_w_sum > 1e-6 {
        (low_hz_sum / low_w_sum).clamp(180.0, 950.0)
    } else {
        420.0
    };
    let lp_cut = hz_to_gt2_cutoff_byte(low_hz as f32, is_6581).clamp(0x14, 0x28);

    // Mid formant peak (500..2200 Hz)
    let mut mid_best_hz = 1050.0f64;
    let mut mid_best_val = -1.0f32;
    for b in 0..24 {
        let c = erb_center(b);
        if (500.0..=2200.0).contains(&c) && mean_sust[b] > mid_best_val {
            mid_best_val = mean_sust[b];
            mid_best_hz = c;
        }
    }
    let mid_cut = hz_to_gt2_cutoff_byte(mid_best_hz as f32, is_6581).clamp(0x20, 0x88);

    // Upper brilliance / breath band peak (2200..6500 Hz)
    let mut hi_best_hz = 3600.0f64;
    let mut hi_best_val = -1.0f32;
    for b in 0..24 {
        let c = erb_center(b);
        if (2200.0..=6500.0).contains(&c) {
            let v = 0.6 * mean_sust[b] + 0.4 * mean_att[b];
            if v > hi_best_val {
                hi_best_val = v;
                hi_best_hz = c;
            }
        }
    }
    let hi_cut = hz_to_gt2_cutoff_byte(hi_best_hz as f32, is_6581).clamp(0x48, 0xC8);

    (lp_cut, mid_cut, hi_cut)
}

#[inline]
fn make_clean_cross_genome(
    ad: u8,
    sr: u8,
    gatetimer: u8,
    pt_init: u16,
    wave: u8,
    wt_note: u8,
    multispeed: i32,
) -> SidGenome {
    let mut g = SidGenome::default();
    g.ad = ad;
    g.sr = sr;
    g.gatetimer = gatetimer;
    g.firstwave = 0xFF;
    g.role_ch = 0;
    g.pt_init = if pt_init != 0 { pt_init } else { 0x0580 };
    set_wt_rows_with_loop(&mut g, &[(wave, wt_note)], -1);
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, multispeed.max(0));
    clamp_cmd_setsr_invariant(&mut g);
    strip_ringmod_sync_bits(&mut g);
    g
}

#[inline]
#[allow(clippy::too_many_arguments)]
fn make_clean_cross_genome_synced(
    ad: u8,
    sr: u8,
    gatetimer: u8,
    pt_init: u16,
    wave: u8,
    wt_note: u8,
    multispeed: i32,
    primary: &SidGenome,
) -> SidGenome {
    let mut g = make_clean_cross_genome(ad, sr, gatetimer, pt_init, wave, wt_note, multispeed);
    maybe_inherit_primary_vibrato(&mut g, primary);
    g
}

fn eval_joint_layers_with_cache<const K: usize>(
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    layers: &[CrossSidLayerSpec; K],
    override_idx: Option<(usize, &[Vec<f32>], &[f32])>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    sr: u32,
    brightness: f32,
) -> f32 {
    let total_gain: f32 = layers
        .iter()
        .map(|l| layer_vol_to_gain(l.vol))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut cand_feats = Vec::with_capacity(samples.len());
    for (s_idx, s) in samples.iter().enumerate() {
        let mut min_len = usize::MAX;
        let mut ep_max = 0.0f32;
        for k in 0..K {
            let (wk, pk) = match override_idx {
                Some((ok, ow, op)) if ok == k => (&ow[s_idx], op[s_idx]),
                _ => (&layer_wavs[k][s_idx], layer_peaks[k][s_idx]),
            };
            min_len = min_len.min(wk.len());
            if pk > ep_max {
                ep_max = pk;
            }
        }
        if min_len == usize::MAX {
            min_len = 0;
        }
        let mut mix = vec![0.0f32; min_len];
        for k in 0..K {
            let g_k = layer_vol_to_gain(layers[k].vol) * inv_gain;
            let wk: &[f32] = match override_idx {
                Some((ok, ow, _)) if ok == k => &ow[s_idx],
                _ => &layer_wavs[k][s_idx],
            };
            for i in 0..min_len {
                mix[i] += wk[i] * g_k;
            }
        }
        let mut peak = 0.0f32;
        for &v in &mix {
            let av = v.abs();
            if av > peak {
                peak = av;
            }
        }
        if peak > 1.0 {
            let inv_p = 1.0 / peak;
            for v in &mut mix {
                *v *= inv_p;
            }
        }
        cand_feats.push(compute_audio_features(
            &mix,
            sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
        ));
    }
    compute_patch_loss(ref_feats, &cand_feats, &layers[0].genome, dyns, brightness)
}

#[allow(clippy::too_many_arguments)]
fn build_analytical_2band_seed(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (f32, [CrossSidLayerSpec; 2]) {
    let (lp_cut, mid_cut, hi_cut) = analyze_ref_erb_band_cutoffs(ref_feats, renderer.is_6581);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    let mut chip0_cands = Vec::with_capacity(3);
    chip0_cands.push(CrossSidLayerSpec {
        genome: *base_g1,
        filter: make_cross_filter(0x90, lp_cut, 3),
        detune_cents: 0.0,
        vol: 15,
    });
    if base_f1.filt_enabled != 0 {
        chip0_cands.push(CrossSidLayerSpec {
            genome: *base_g1,
            filter: *base_f1,
            detune_cents: 0.0,
            vol: 15,
        });
    }
    chip0_cands.push(CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            base_g1.ad,
            base_g1.sr,
            base_g1.gatetimer,
            base_pt,
            0x41,
            0x00,
            multispeed,
            base_g1,
        ),
        filter: make_cross_filter(0x90, lp_cut, 2),
        detune_cents: 0.0,
        vol: 15,
    });

    let mut chip1_cands = Vec::with_capacity(6);
    // Mid/High BP Formants
    for &(w, n_off, cut, vol) in &[
        (0x21u8, 0x00u8, mid_cut, 10u8),
        (0x41, 0x0C, mid_cut, 10),
        (0x11, 0x0C, hi_cut.min(0x78), 11),
    ] {
        chip1_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                w,
                n_off,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, cut, 5),
            detune_cents: 5.0,
            vol,
        });
    }
    // Filter-Envelope Attack/Brilliance Sweep
    let att_a = ((base_g1.ad >> 4) & 0x0F).min(2);
    let rel_r = (base_g1.sr & 0x0F).max(4);
    let sweep_ad = (att_a << 4) | 5;
    let sweep_sr = (2 << 4) | rel_r;
    for &(w, n_off, vol) in &[(0x21u8, 0x00u8, 9u8), (0x61, 0x00, 8), (0x41, 0x0C, 8)] {
        let mut f_sw = make_cross_filter(0x90, 0x2C, 4);
        f_sw.filt_env_start = 0xD8;
        f_sw.filt_env_ticks = 14;
        f_sw.filt_env_step = -8;
        chip1_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                w,
                n_off,
                multispeed,
                base_g1,
            ),
            filter: f_sw,
            detune_cents: 5.0,
            vol,
        });
    }

    let c0_wavs: Vec<_> = chip0_cands
        .iter()
        .map(|c| render_layer_wavs(&c.genome, &c.filter, c.detune_cents, samples, renderer, aa_decim))
        .collect();
    let c1_wavs: Vec<_> = chip1_cands
        .iter()
        .map(|c| render_layer_wavs(&c.genome, &c.filter, c.detune_cents, samples, renderer, aa_decim))
        .collect();

    let mut best_loss = f32::INFINITY;
    let mut best_pair = [chip0_cands[0], chip1_cands[0]];
    for (i0, c0) in chip0_cands.iter().enumerate() {
        for (i1, c1) in chip1_cands.iter().enumerate() {
            let layers = [*c0, *c1];
            let wavs = [c0_wavs[i0].0.clone(), c1_wavs[i1].0.clone()];
            let peaks = [c0_wavs[i0].1.clone(), c1_wavs[i1].1.clone()];
            let l = eval_joint_layers_with_cache(
                &wavs,
                &peaks,
                &layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                brightness,
            );
            if l < best_loss {
                best_loss = l;
                best_pair = layers;
            }
        }
    }
    (best_loss, best_pair)
}

#[allow(clippy::too_many_arguments)]
fn build_analytical_3band_seed(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (f32, [CrossSidLayerSpec; 3]) {
    let (lp_cut, mid_cut, hi_cut) = analyze_ref_erb_band_cutoffs(ref_feats, renderer.is_6581);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    // Chip 0: Low Body / Fundamental (LP 0x90, 0x14..0x28, vol=15, det=0)
    let mut chip0_cands = Vec::with_capacity(3);
    chip0_cands.push(CrossSidLayerSpec {
        genome: *base_g1,
        filter: make_cross_filter(0x90, lp_cut, 3),
        detune_cents: 0.0,
        vol: 15,
    });
    if base_f1.filt_enabled != 0 {
        chip0_cands.push(CrossSidLayerSpec {
            genome: *base_g1,
            filter: *base_f1,
            detune_cents: 0.0,
            vol: 15,
        });
    }
    chip0_cands.push(CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            base_g1.ad,
            base_g1.sr,
            base_g1.gatetimer,
            base_pt,
            0x41,
            0x00,
            multispeed,
            base_g1,
        ),
        filter: make_cross_filter(0x90, lp_cut, 2),
        detune_cents: 0.0,
        vol: 15,
    });

    // Chip 1: Mid Formant / Harmonic Core (BP 0xA0 / LP+BP 0xB0 mapped from mid-band ERB peak)
    let chip1_cands = [
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, mid_cut, 5),
            detune_cents: 5.0,
            vol: 10,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x39,
                0xA8,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xB0, mid_cut, 4),
            detune_cents: 5.0,
            vol: 10,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                0x11,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xB0, mid_cut, 4),
            detune_cents: 6.0,
            vol: 11,
        },
    ];

    // Chip 2: Variant A (Filter-Env Attack/Brilliance Sweep) + Variant B (Upper Formant / Breath Air)
    let att_a = ((base_g1.ad >> 4) & 0x0F).min(2);
    let rel_r = (base_g1.sr & 0x0F).max(4);
    let sweep_ad = (att_a << 4) | 5;
    let sweep_sr = (2 << 4) | rel_r;
    let mut f_sweep_lp = make_cross_filter(0x90, 0x30, 4);
    f_sweep_lp.filt_env_start = 0xD8;
    f_sweep_lp.filt_env_ticks = 14;
    f_sweep_lp.filt_env_step = -8;
    let mut f_sweep_bp = make_cross_filter(0xB0, 0x38, 4);
    f_sweep_bp.filt_env_start = 0xE0;
    f_sweep_bp.filt_env_ticks = 12;
    f_sweep_bp.filt_env_step = -9;

    let chip2_cands = [
        // Variant A1: Saw/Pulse attack filter sweep
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: f_sweep_lp,
            detune_cents: -5.0,
            vol: 8,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: f_sweep_bp,
            detune_cents: -5.0,
            vol: 8,
        },
        // Variant B1: Upper +12/+19 BP formant
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x39,
                0xA8,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x13,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, hi_cut.min(0x88), 4),
            detune_cents: -6.0,
            vol: 6,
        },
        // Variant B2b: Sub-Octave (-12 semitones) & Tierce (+28 semitones) for Organ/Bass/Piano sub-resonance
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x19, 0xB8, base_g1.gatetimer, base_pt, 0x41, 0x00, multispeed, base_g1,
            ),
            filter: make_cross_filter(0x90, 0x38, 2),
            detune_cents: -1200.0,
            vol: 7,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x19, 0xA8, base_g1.gatetimer, base_pt, 0x11, 0x00, multispeed, base_g1,
            ),
            filter: make_cross_filter(0xA0, 0x70, 3),
            detune_cents: 2800.0,
            vol: 4,
        },
        // Variant B2: Sustained low-volume breath noise
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x18,
                0xB8,
                base_g1.gatetimer,
                base_pt,
                0x81,
                0x80 | 58,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, hi_cut.clamp(0x50, 0xA8), 4),
            detune_cents: 0.0,
            vol: 4,
        },
    ];

    let c0_wavs: Vec<_> = chip0_cands
        .iter()
        .map(|c| render_layer_wavs(&c.genome, &c.filter, c.detune_cents, samples, renderer, aa_decim))
        .collect();
    let c1_wavs: Vec<_> = chip1_cands
        .iter()
        .map(|c| render_layer_wavs(&c.genome, &c.filter, c.detune_cents, samples, renderer, aa_decim))
        .collect();
    let c2_wavs: Vec<_> = chip2_cands
        .iter()
        .map(|c| render_layer_wavs(&c.genome, &c.filter, c.detune_cents, samples, renderer, aa_decim))
        .collect();

    let mut best_loss = f32::INFINITY;
    let mut best_triplet = [chip0_cands[0], chip1_cands[0], chip2_cands[0]];
    for (i0, c0) in chip0_cands.iter().enumerate() {
        for (i1, c1) in chip1_cands.iter().enumerate() {
            for (i2, c2) in chip2_cands.iter().enumerate() {
                let layers = [*c0, *c1, *c2];
                let wavs = [
                    c0_wavs[i0].0.clone(),
                    c1_wavs[i1].0.clone(),
                    c2_wavs[i2].0.clone(),
                ];
                let peaks = [
                    c0_wavs[i0].1.clone(),
                    c1_wavs[i1].1.clone(),
                    c2_wavs[i2].1.clone(),
                ];
                let l = eval_joint_layers_with_cache(
                    &wavs,
                    &peaks,
                    &layers,
                    None,
                    samples,
                    ref_feats,
                    &dyns,
                    renderer.sr,
                    brightness,
                );
                if l < best_loss {
                    best_loss = l;
                    best_triplet = layers;
                }
            }
        }
    }
    (best_loss, best_triplet)
}

fn propose_joint_layer_mutation<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    rng: &mut SmallRng,
    ms: i32,
) -> Option<(usize, CrossSidLayerSpec, bool, Vec<usize>)> {
    let k = rng.random_range(0..K);
    let orig = cur_layers[k];
    let mut cand = orig;
    let mut m_kind = rng.random_range(0..100);

    if (58..70).contains(&m_kind) && !genome_uses_pulse(&cand.genome) {
        m_kind = if rng.random_bool(0.6) { 25 } else { 90 };
    }
    if (70..82).contains(&m_kind) && k == 0 {
        m_kind = if rng.random_bool(0.5) { 88 } else { 25 };
    }

    if m_kind < 18 {
        let a = ((cand.genome.ad >> 4) & 0x0F) as i32;
        let d = (cand.genome.ad & 0x0F) as i32;
        let s = ((cand.genome.sr >> 4) & 0x0F) as i32;
        let r = (cand.genome.sr & 0x0F) as i32;
        match rng.random_range(0..5) {
            0 => {
                let da = rng.random_range(-3..=3);
                let na = (a + da).clamp(0, 15) as u8;
                cand.genome.ad = (na << 4) | (d as u8);
            }
            1 => {
                let dd = rng.random_range(-4..=4);
                let nd = (d + dd).clamp(0, 15) as u8;
                cand.genome.ad = ((a as u8) << 4) | nd;
            }
            2 => {
                let ds = rng.random_range(-4..=4);
                let ns = (s + ds).clamp(0, 15) as u8;
                cand.genome.sr = (ns << 4) | (r as u8);
            }
            3 => {
                let dr = rng.random_range(-3..=3);
                let nr = (r + dr).clamp(0, 15) as u8;
                cand.genome.sr = ((s as u8) << 4) | nr;
            }
            _ => {
                if k > 0 && rng.random_bool(0.4) {
                    let nd = rng.random_range(2..=7) as u8;
                    cand.genome.ad = (0 << 4) | nd;
                    cand.genome.sr = (0 << 4) | nd.min(6);
                } else {
                    let nd = rng.random_range(3..=10) as u8;
                    let ns = rng.random_range(6..=15) as u8;
                    cand.genome.ad = ((a.min(6) as u8) << 4) | nd;
                    cand.genome.sr = (ns << 4) | (r as u8);
                }
            }
        }
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 42 {
        cand.filter.filt_voice_mask = 0x07;
        if cand.filter.filt_enabled == 0 {
            cand.filter.filt_enabled = 1;
            let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
            cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            cand.filter.filt_cutoff = rng.random_range(0x10..=0xB8);
            cand.filter.filt_res = rng.random_range(1..=12);
        } else {
            let f_act = rng.random_range(0..100);
            if f_act < 8 {
                cand.filter.filt_enabled = 0;
            } else if f_act < 24 {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            } else if f_act < 56 {
                let dc = rng.random_range(-24i32..=24);
                cand.filter.filt_cutoff =
                    ((cand.filter.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
            } else if f_act < 72 {
                cand.filter.filt_res = rng.random_range(0..=15);
            } else if cand.filter.filt_lfo_speed == 0 && rng.random_bool(0.15) {
                cand.filter.filt_lfo_ticks = rng.random_range(6..=16);
                cand.filter.filt_lfo_speed = rng.random_range(2..=6);
            } else if cand.filter.filt_stage2_delay == 0 && rng.random_bool(0.15) {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_stage2_delay = rng.random_range(1u8..=3u8);
                cand.filter.filt_stage2_mode = modes[rng.random_range(0..modes.len())];
                cand.filter.filt_stage2_cutoff = rng.random_range(0x28u8..=0xC0u8);
                cand.filter.filt_stage2_res_mask = (rng.random_range(2u8..=10u8) << 4) | 0x07;
            } else if cand.filter.filt_env_ticks > 0 && rng.random_bool(0.20) {
                cand.filter.filt_env_ticks = 0;
                cand.filter.filt_env_start = 0;
                cand.filter.filt_env_step = 0;
            } else if rng.random_bool(0.35) {
                let starts = [0x18u8, 0x28, 0x38];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(10..=24);
                let step = rng.random_range(3i8..=10);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x18, 0xE8) as u8;
            } else {
                let starts = [0x90u8, 0xB0, 0xC8, 0xD8, 0xE8];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(6..=24);
                let step = rng.random_range(-13i8..=-3);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x04, 0xFF) as u8;
            }
        }
    } else if m_kind < 58 {
        if k == 0 {
            if cand.genome.wt_len == 1 {
                let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                cand.genome.wt_wave[0] = waves[rng.random_range(0..waves.len())];
                cand.genome.wt_note[0] = 0x00;
            } else {
                let n = (cand.genome.wt_len as usize).min(16);
                let wave_rows: Vec<usize> = (0..n)
                    .filter(|&i| (0x10..0xF0).contains(&cand.genome.wt_wave[i]))
                    .collect();
                if !wave_rows.is_empty() {
                    let idx = wave_rows[rng.random_range(0..wave_rows.len())];
                    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                    cand.genome.wt_wave[idx] = waves[rng.random_range(0..waves.len())];
                }
            }
        } else {
            // Secondary Cross-SID layers allocate 1 voice on SID 2/3 (no dedicated Voice-3 modulator),
            // so keep secondary waveforms RingMod/Sync-free to match final export invariants.
            let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
            let w = waves[rng.random_range(0..waves.len())];
            let n_off = if w == 0x81 {
                let n_opts = [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68];
                n_opts[rng.random_range(0..n_opts.len())]
            } else {
                let n_opts = [0x00u8, 0x0C, 0x13, 0x18, 0x1C];
                n_opts[rng.random_range(0..n_opts.len())]
            };
            if rng.random_bool(0.25) {
                // Multi-row WT with 0xF6 decay knee on Layer 2/3
                let s_low = rng.random_range(0u8..=6u8);
                let r_k = cand.genome.sr & 0x0F;
                set_wt_rows_with_loop(&mut cand.genome, &[(w, n_off), (2, 0x80), (0xF6, (s_low << 4) | r_k)], -1);
            } else {
                set_wt_rows_with_loop(&mut cand.genome, &[(w, n_off)], -1);
            }
            if w == 0x81 {
                clear_vibrato(&mut cand.genome);
            } else if cur_layers[0].genome.has_vib != 0
                && orig.genome.has_vib == cur_layers[0].genome.has_vib
            {
                sync_vibrato_from_primary(&mut cand.genome, &cur_layers[0].genome);
            }
        }
        sanitize_pulsetable(&mut cand.genome);
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 70 {
        if rng.random_bool(0.30) {
            cand.genome.pt_att_ticks = rng.random_range(0u8..=10u8);
            cand.genome.pt_att_delta = rng.random_range(-28i8..=28i8);
        } else {
            let dp = rng.random_range(-160i32..=160);
            cand.genome.pt_init = ((cand.genome.pt_init as i32) + dp).clamp(0x0080, 0x08C0) as u16;
        }
        if rng.random_bool(0.35) {
            let spds = [0u8, 2, 4, 6, 8, 12];
            let sp = spds[rng.random_range(0..spds.len())];
            cand.genome.pt_lfo_speed = sp;
            if sp > 0 && cand.genome.pt_lfo_ticks == 0 {
                cand.genome.pt_lfo_ticks = 28;
            }
        }
        sanitize_pulsetable(&mut cand.genome);
    } else if m_kind < 82 {
        let base_semi = (cand.detune_cents / 100.0).round() * 100.0;
        let micro = cand.detune_cents - base_semi;
        if rng.random_bool(0.5) {
            let grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
            cand.detune_cents = base_semi + grid[rng.random_range(0..grid.len())];
        } else {
            let dd = rng.random_range(-4.0f32..=4.0);
            cand.detune_cents = base_semi + (micro + dd).clamp(-12.0, 12.0);
        }
    } else if m_kind >= 94
        && k > 0
        && cur_layers[0].genome.has_vib != 0
        && is_pitched_tonal_layer(&cand.genome)
    {
        let is_synced = cand.genome.has_vib == cur_layers[0].genome.has_vib
            && cand.genome.vibdelay == cur_layers[0].genome.vibdelay
            && cand.genome.vib_cmp == cur_layers[0].genome.vib_cmp
            && cand.genome.vib_shift == cur_layers[0].genome.vib_shift;
        if is_synced {
            clear_vibrato(&mut cand.genome);
        } else {
            sync_vibrato_from_primary(&mut cand.genome, &cur_layers[0].genome);
        }
    } else if m_kind >= 94 && k == 0 && orig.genome.has_vib != 0 {
        match rng.random_range(0..3) {
            0 => {
                let dd = rng.random_range(-6i32..=6);
                cand.genome.vibdelay = ((cand.genome.vibdelay as i32) + dd).clamp(1, 60) as u8;
            }
            1 => {
                let cur_cmp = (cand.genome.vib_cmp & 0x7F) as i32;
                let dc = rng.random_range(-2i32..=2);
                let bit7 = cand.genome.vib_cmp & 0x80;
                cand.genome.vib_cmp = bit7 | ((cur_cmp + dc).clamp(1, 24) as u8);
            }
            _ => {
                let ds = if rng.random_bool(0.5) { 1i32 } else { -1 };
                cand.genome.vib_shift = ((cand.genome.vib_shift as i32) + ds).clamp(2, 7) as u8;
            }
        }
    } else {
        let dv = rng.random_range(-4i32..=4);
        cand.vol = ((cand.vol as i32) + dv).clamp(1, 15) as u8;
    }

    if k > 0 {
        strip_ringmod_sync_bits(&mut cand.genome);
    } else {
        cand.detune_cents = 0.0;
    }

    let synth_changed = cand.genome != orig.genome
        || cand.filter != orig.filter
        || (cand.detune_cents - orig.detune_cents).abs() > 1e-4;
    if !synth_changed && cand.vol == orig.vol {
        return None;
    }

    let k0_vib_changed = k == 0
        && (cand.genome.has_vib != orig.genome.has_vib
            || cand.genome.vibdelay != orig.genome.vibdelay
            || cand.genome.vib_cmp != orig.genome.vib_cmp
            || cand.genome.vib_shift != orig.genome.vib_shift);
    let synced_followers: Vec<usize> = if k0_vib_changed && orig.genome.has_vib != 0 {
        (1..K)
            .filter(|&j| {
                is_pitched_tonal_layer(&cur_layers[j].genome)
                    && cur_layers[j].genome.has_vib == orig.genome.has_vib
                    && cur_layers[j].genome.vibdelay == orig.genome.vibdelay
                    && cur_layers[j].genome.vib_cmp == orig.genome.vib_cmp
                    && cur_layers[j].genome.vib_shift == orig.genome.vib_shift
            })
            .collect()
    } else {
        Vec::new()
    };

    Some((k, cand, synth_changed, synced_followers))
}

fn build_fixed_sums_for_layers<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    n_s: usize,
) -> [(Vec<Vec<f32>>, Vec<f32>, f32); K] {
    std::array::from_fn(|k| {
        let mut fixed_sum: Vec<Vec<f32>> = (0..n_s)
            .map(|i| {
                let min_l = (0..K)
                    .filter(|&j| j != k)
                    .map(|j| layer_wavs[j][i].len())
                    .min()
                    .unwrap_or(0);
                vec![0.0f32; min_l]
            })
            .collect();
        let mut fixed_peaks = vec![0.0f32; n_s];
        let mut fixed_gain = 0.0f32;
        for j in 0..K {
            if j == k {
                continue;
            }
            let gj = layer_vol_to_gain(cur_layers[j].vol);
            fixed_gain += gj;
            for i in 0..n_s {
                if layer_peaks[j][i] > fixed_peaks[i] {
                    fixed_peaks[i] = layer_peaks[j][i];
                }
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }
        (fixed_sum, fixed_peaks, fixed_gain)
    })
}

#[allow(clippy::too_many_arguments)]
fn joint_multi_chip_sa_lockstep_cuda<const K: usize>(
    starts: &[([CrossSidLayerSpec; K], u64)],
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Vec<(f32, [CrossSidLayerSpec; K])> {
    if starts.is_empty() {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let n_s = samples.len();
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let n_seeds = starts.len();

    struct SeedState<const K: usize> {
        cur_layers: [CrossSidLayerSpec; K],
        layer_wavs: [Vec<Vec<f32>>; K],
        layer_peaks: [Vec<f32>; K],
        fixed_for_layer: [(Vec<Vec<f32>>, Vec<f32>, f32); K],
        cur_loss: f32,
        best_loss: f32,
        best_layers: [CrossSidLayerSpec; K],
        rng: SmallRng,
    }

    // Batch-render all initial layer waveforms together in ONE GPU call if big enough!
    let mut init_jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
        Vec::with_capacity(n_seeds * K * n_s);
    let mut init_layers_vec: Vec<[CrossSidLayerSpec; K]> = Vec::with_capacity(n_seeds);
    for (s_i, &(mut cur_layers, _)) in starts.iter().enumerate() {
        for k in 1..K {
            strip_ringmod_sync_bits(&mut cur_layers[k].genome);
            cur_layers[k].vol = cur_layers[k].vol.clamp(1, 15);
        }
        cur_layers[0].detune_cents = 0.0;
        cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);
        for k in 0..K {
            let f_opt = active_filter_opt(&cur_layers[k].filter);
            for (samp_i, s) in samples.iter().enumerate() {
                let vf = renderer.build_voice_frames(
                    &cur_layers[k].genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    cur_layers[k].detune_cents,
                );
                let job_i = (s_i * K + k) * n_s + samp_i;
                init_jobs_with_idx.push((
                    job_i,
                    build_gpu_note_job_with_filter(&vf, &cur_layers[k].genome, f_opt, renderer, true),
                ));
            }
        }
        init_layers_vec.push(cur_layers);
    }

    let rendered_init = if !samples.is_empty() {
        try_render_note_jobs_cuda(init_jobs_with_idx, renderer, aa_decim)
    } else {
        None
    };

    let mut states: Vec<SeedState<K>> = Vec::with_capacity(n_seeds);
    for (s_i, &(_, seed_u64)) in starts.iter().enumerate() {
        let cur_layers = init_layers_vec[s_i];
        let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
        let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
        if let Some((ref all_w, ref all_p)) = rendered_init {
            for k in 0..K {
                let base = (s_i * K + k) * n_s;
                layer_wavs[k] = all_w[base..base + n_s].to_vec();
                layer_peaks[k] = all_p[base..base + n_s].to_vec();
            }
        } else {
            for k in 0..K {
                let (w, p) = render_layer_wavs(
                    &cur_layers[k].genome,
                    &cur_layers[k].filter,
                    cur_layers[k].detune_cents,
                    samples,
                    renderer,
                    aa_decim,
                );
                layer_wavs[k] = w;
                layer_peaks[k] = p;
            }
        }
        let cur_loss = eval_joint_layers_with_cache(
            &layer_wavs,
            &layer_peaks,
            &cur_layers,
            None,
            samples,
            ref_feats,
            &dyns,
            renderer.sr,
            brightness,
        );
        let fixed_for_layer = build_fixed_sums_for_layers(&cur_layers, &layer_wavs, &layer_peaks, n_s);
        states.push(SeedState {
            cur_layers,
            layer_wavs,
            layer_peaks,
            fixed_for_layer,
            cur_loss,
            best_loss: cur_loss,
            best_layers: cur_layers,
            rng: SmallRng::seed_from_u64(seed_u64),
        });
    }

    if n_steps == 0 || samples.is_empty() {
        return states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect();
    }

    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;
    let m_props = 12usize;
    let step_adv = 6usize;

    let mut step = 0usize;
    while step < n_steps {
        let j_stage = if K == 2 { SUBSTAGE_CROSS_2V } else { SUBSTAGE_CROSS_3V };
        let j_pct = (20 + ((step * 78) / n_steps.max(1))).min(99) as u8;
        let j_best = states.iter().map(|s| s.best_loss).fold(f32::INFINITY, f32::min);
        report_subprogress(j_stage, j_pct, n_seeds.min(255) as u8, n_seeds.min(255) as u8, j_best);
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);

        // Track best evaluated proposal per seed
        struct PropResult<const K: usize> {
            seed_idx: usize,
            k: usize,
            cand: CrossSidLayerSpec,
            synth_changed: bool,
            followers: Vec<usize>,
            loss: f32,
        }

        let mut per_seed_best: Vec<Option<PropResult<K>>> = (0..n_seeds).map(|_| None).collect();
        let mut gpu_jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            Vec::with_capacity(n_seeds * m_props * n_s);
        let mut gpu_cands: Vec<(usize, usize, CrossSidLayerSpec, usize)> =
            Vec::with_capacity(n_seeds * m_props); // (seed_idx, k, cand, fixed_group_idx)

        for (s_i, st) in states.iter_mut().enumerate() {
            for _ in 0..m_props {
                let Some((k, cand, synth_changed, synced_followers)) =
                    propose_joint_layer_mutation(&st.cur_layers, &mut st.rng, ms)
                else {
                    continue;
                };
                if !synced_followers.is_empty() {
                    let saved_layers = st.cur_layers;
                    let mut tmp_layers = saved_layers;
                    tmp_layers[0] = cand;
                    let mut f_wavs = st.layer_wavs.clone();
                    let mut f_peaks = st.layer_peaks.clone();
                    let (nw0, np0) = render_layer_wavs(
                        &cand.genome,
                        &cand.filter,
                        cand.detune_cents,
                        samples,
                        renderer,
                        aa_decim,
                    );
                    f_wavs[0] = nw0;
                    f_peaks[0] = np0;
                    for &j in &synced_followers {
                        sync_vibrato_from_primary(&mut tmp_layers[j].genome, &cand.genome);
                        let (nwj, npj) = render_layer_wavs(
                            &tmp_layers[j].genome,
                            &tmp_layers[j].filter,
                            tmp_layers[j].detune_cents,
                            samples,
                            renderer,
                            aa_decim,
                        );
                        f_wavs[j] = nwj;
                        f_peaks[j] = npj;
                    }
                    let l = eval_joint_layers_with_cache(
                        &f_wavs,
                        &f_peaks,
                        &tmp_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        brightness,
                    );
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: true,
                            followers: synced_followers,
                            loss: l,
                        });
                    }
                } else if !synth_changed {
                    let mut tmp_layers = st.cur_layers;
                    tmp_layers[k].vol = cand.vol;
                    let l = eval_joint_layers_with_cache(
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &tmp_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        brightness,
                    );
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: false,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                } else {
                    let f_opt = active_filter_opt(&cand.filter);
                    for s in samples {
                        let vf = renderer.build_voice_frames(
                            &cand.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            cand.detune_cents,
                        );
                        gpu_jobs.push(build_gpu_note_job_with_filter(&vf, &cand.genome, f_opt, renderer, true));
                    }
                    let fg_idx = s_i * K + k;
                    gpu_cands.push((s_i, k, cand, fg_idx));
                }
            }
        }

        if !gpu_cands.is_empty() {
            let mut fixed_groups: Vec<(&[Vec<f32>], &[f32], f32)> = Vec::with_capacity(n_seeds * K);
            for st in &states {
                for k in 0..K {
                    let (ref fw, ref fp, fg) = st.fixed_for_layer[k];
                    fixed_groups.push((fw.as_slice(), fp.as_slice(), fg));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = gpu_cands
                .iter()
                .enumerate()
                .map(|(lg_idx, &(s_i, k, cand, fg_idx))| {
                    let primary_g1 = if k == 0 {
                        &gpu_cands[lg_idx].2.genome
                    } else {
                        &states[s_i].cur_layers[0].genome
                    };
                    (lg_idx, fg_idx, cand.vol, primary_g1)
                })
                .collect();

            let gpu_losses = try_eval_cross_sid_mix_batches_cuda(
                &gpu_jobs,
                &fixed_groups,
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer,
                aa_decim,
                use_par,
            );
            if let Some(losses) = gpu_losses {
                for ((s_i, k, cand, _), l) in gpu_cands.into_iter().zip(losses.into_iter()) {
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: true,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            } else {
                for (s_i, k, cand, fg_idx) in gpu_cands {
                    let (ref fw, ref fp, fg) = fixed_groups[fg_idx];
                    let primary_opt = if k == 0 { None } else { Some(&states[s_i].cur_layers[0].genome) };
                    let l = eval_layer_against_fixed(
                        &cand.genome,
                        &cand.filter,
                        cand.detune_cents,
                        cand.vol,
                        fw,
                        fp,
                        fg,
                        primary_opt,
                        samples,
                        ref_feats,
                        brightness,
                        renderer,
                        aa_decim,
                    );
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: true,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            }
        }

        // Apply Metropolis accept & batch-render winning synth updates to keep layer_wavs current
        let mut accepted_renders: Vec<(usize, usize)> = Vec::new();
        for prop_opt in per_seed_best {
            let Some(prop) = prop_opt else { continue };
            let st = &mut states[prop.seed_idx];
            let accept = prop.loss <= st.cur_loss
                || (temp > 1e-6 && st.rng.random::<f32>() < ((st.cur_loss - prop.loss) / temp).exp());
            if accept {
                st.cur_loss = prop.loss;
                st.cur_layers[prop.k] = prop.cand;
                for &j in &prop.followers {
                    sync_vibrato_from_primary(&mut st.cur_layers[j].genome, &prop.cand.genome);
                    accepted_renders.push((prop.seed_idx, j));
                }
                if prop.synth_changed {
                    accepted_renders.push((prop.seed_idx, prop.k));
                } else {
                    st.fixed_for_layer =
                        build_fixed_sums_for_layers(&st.cur_layers, &st.layer_wavs, &st.layer_peaks, n_s);
                }
                if prop.loss < st.best_loss {
                    st.best_loss = prop.loss;
                    st.best_layers = st.cur_layers;
                }
            }
        }

        if !accepted_renders.is_empty() {
            let mut upd_seeds = vec![false; n_seeds];
            for &(s_i, _) in &accepted_renders {
                upd_seeds[s_i] = true;
            }
            let total_acc_jobs = accepted_renders.len() * n_s;
            let acc_cuda = if crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_acc_jobs))
            {
                let mut jobs_with_idx = Vec::with_capacity(total_acc_jobs);
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let spec = &states[s_i].cur_layers[lk];
                    let f_opt = active_filter_opt(&spec.filter);
                    for (samp_i, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames(
                            &spec.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            spec.detune_cents,
                        );
                        jobs_with_idx.push((
                            r_idx * n_s + samp_i,
                            build_gpu_note_job_with_filter(&vf, &spec.genome, f_opt, renderer, true),
                        ));
                    }
                }
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim)
            } else {
                None
            };

            if let Some((all_w, all_p)) = acc_cuda {
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let base = r_idx * n_s;
                    states[s_i].layer_wavs[lk] = all_w[base..base + n_s].to_vec();
                    states[s_i].layer_peaks[lk] = all_p[base..base + n_s].to_vec();
                }
            } else {
                for &(s_i, lk) in &accepted_renders {
                    let spec = &states[s_i].cur_layers[lk];
                    let (nw, np) = render_layer_wavs(
                        &spec.genome,
                        &spec.filter,
                        spec.detune_cents,
                        samples,
                        renderer,
                        aa_decim,
                    );
                    states[s_i].layer_wavs[lk] = nw;
                    states[s_i].layer_peaks[lk] = np;
                }
            }
            for s_i in 0..n_seeds {
                if upd_seeds[s_i] {
                    let st = &mut states[s_i];
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        n_s,
                    );
                }
            }
        }

        step += step_adv;
    }

    states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect()
}

#[allow(clippy::too_many_arguments)]
fn joint_multi_chip_sa<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    seed: u64,
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (f32, [CrossSidLayerSpec; K]) {
    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let mut cur_layers = init_layers;
    for k in 1..K {
        strip_ringmod_sync_bits(&mut cur_layers[k].genome);
        cur_layers[k].vol = cur_layers[k].vol.clamp(1, 15);
    }
    cur_layers[0].detune_cents = 0.0;
    cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);

    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    for k in 0..K {
        let (w, p) = render_layer_wavs(
            &cur_layers[k].genome,
            &cur_layers[k].filter,
            cur_layers[k].detune_cents,
            samples,
            renderer,
            aa_decim,
        );
        layer_wavs[k] = w;
        layer_peaks[k] = p;
    }

    let mut cur_loss = eval_joint_layers_with_cache(
        &layer_wavs,
        &layer_peaks,
        &cur_layers,
        None,
        samples,
        ref_feats,
        &dyns,
        renderer.sr,
        brightness,
    );
    let mut best_loss = cur_loss;
    let mut best_layers = cur_layers;

    if n_steps == 0 || samples.is_empty() {
        return (best_loss, best_layers);
    }

    let mut rng = SmallRng::seed_from_u64(seed);
    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;

    for step in 0..n_steps {
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);

        let Some((k, cand, synth_changed, synced_followers)) =
            propose_joint_layer_mutation(&cur_layers, &mut rng, ms)
        else {
            continue;
        };
        let orig = cur_layers[k];

        if !synced_followers.is_empty() {
            let saved_layers = cur_layers;
            let mut follower_renders: Vec<(usize, Vec<Vec<f32>>, Vec<f32>)> =
                Vec::with_capacity(synced_followers.len() + 1);
            let (nw0, np0) = render_layer_wavs(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                renderer,
                aa_decim,
            );
            cur_layers[0] = cand;
            follower_renders.push((0, nw0, np0));
            for &j in &synced_followers {
                sync_vibrato_from_primary(&mut cur_layers[j].genome, &cand.genome);
                let (nwj, npj) = render_layer_wavs(
                    &cur_layers[j].genome,
                    &cur_layers[j].filter,
                    cur_layers[j].detune_cents,
                    samples,
                    renderer,
                    aa_decim,
                );
                follower_renders.push((j, nwj, npj));
            }
            let saved_wavs: Vec<(usize, Vec<Vec<f32>>, Vec<f32>)> = follower_renders
                .iter()
                .map(|&(j, _, _)| (j, layer_wavs[j].clone(), layer_peaks[j].clone()))
                .collect();
            for (j, nw, np) in follower_renders {
                layer_wavs[j] = nw;
                layer_peaks[j] = np;
            }
            let cand_loss = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                brightness,
            );
            let accept = cand_loss <= cur_loss
                || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
            if accept {
                cur_loss = cand_loss;
                if cand_loss < best_loss {
                    best_loss = cand_loss;
                    best_layers = cur_layers;
                }
            } else {
                cur_layers = saved_layers;
                for (j, ow, op) in saved_wavs {
                    layer_wavs[j] = ow;
                    layer_peaks[j] = op;
                }
            }
            continue;
        }

        let (cand_loss, new_wp) = if synth_changed {
            let (nw, np) = render_layer_wavs(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                renderer,
                aa_decim,
            );
            cur_layers[k] = cand;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &cur_layers,
                Some((k, &nw, &np)),
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                brightness,
            );
            (l, Some((nw, np)))
        } else {
            cur_layers[k].vol = cand.vol;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                brightness,
            );
            (l, None)
        };

        let accept = cand_loss <= cur_loss
            || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
        if accept {
            cur_loss = cand_loss;
            if let Some((nw, np)) = new_wp {
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
            }
            if cand_loss < best_loss {
                best_loss = cand_loss;
                best_layers = cur_layers;
            }
        } else {
            cur_layers[k] = orig;
        }
    }

    (best_loss, best_layers)
}

#[allow(clippy::too_many_arguments)]
fn polish_joint_layers_vol_cutoff_res<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, [CrossSidLayerSpec; K]) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let mut layers = init_layers;
    let mut cur_loss = init_loss;

    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    for k in 0..K {
        let (w, p) = render_layer_wavs(
            &layers[k].genome,
            &layers[k].filter,
            layers[k].detune_cents,
            samples,
            renderer,
            aa_decim,
        );
        layer_wavs[k] = w;
        layer_peaks[k] = p;
    }

    for k in 0..K {
        let mut fixed_sum = vec![vec![0.0f32; samples.first().map_or(0, |_| layer_wavs[0][0].len())]; samples.len()];
        let mut fixed_peaks = vec![0.0f32; samples.len()];
        let mut fixed_gain = 0.0f32;
        for (i, _s) in samples.iter().enumerate() {
            let mut min_l = usize::MAX;
            for j in 0..K {
                if j != k {
                    min_l = min_l.min(layer_wavs[j][i].len());
                    fixed_peaks[i] = fixed_peaks[i].max(layer_peaks[j][i]);
                }
            }
            if min_l == usize::MAX {
                min_l = 0;
            }
            fixed_sum[i].resize(min_l, 0.0);
        }
        for j in 0..K {
            if j == k {
                continue;
            }
            let gj = layer_vol_to_gain(layers[j].vol);
            fixed_gain += gj;
            for i in 0..samples.len() {
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }

        // Quick cutoff + resonance + vol polish on chip k
        if layers[k].filter.filt_enabled != 0 {
            let primary_opt = if k == 0 { None } else { Some(&layers[0].genome) };
            for step in [8i32, 4, 2] {
                let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&m| {
                        let mut f = layers[k].filter;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + m * step).clamp(0x10, 0xF4) as u8;
                        f
                    })
                    .collect();
                let losses = eval_filter_list_against_fixed(
                    &layers[k].genome,
                    layers[k].detune_cents,
                    layers[k].vol,
                    &cut_cands,
                    &fixed_sum,
                    &fixed_peaks,
                    fixed_gain,
                    primary_opt,
                    samples,
                    ref_feats,
                    brightness,
                    renderer,
                    aa_decim,
                    opts.max_inner_threads,
                );
                for (fl, fspec) in losses.into_iter().zip(cut_cands.into_iter()) {
                    if fl < cur_loss {
                        cur_loss = fl;
                        layers[k].filter = fspec;
                    }
                }
            }
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .map(|r| {
                    let mut f = layers[k].filter;
                    f.filt_res = r;
                    f
                })
                .collect();
            let losses = eval_filter_list_against_fixed(
                &layers[k].genome,
                layers[k].detune_cents,
                layers[k].vol,
                &res_cands,
                &fixed_sum,
                &fixed_peaks,
                fixed_gain,
                primary_opt,
                samples,
                ref_feats,
                brightness,
                renderer,
                aa_decim,
                opts.max_inner_threads,
            );
            for (fl, fspec) in losses.into_iter().zip(res_cands.into_iter()) {
                if fl < cur_loss {
                    cur_loss = fl;
                    layers[k].filter = fspec;
                }
            }
            let (nw, np) = render_layer_wavs(
                &layers[k].genome,
                &layers[k].filter,
                layers[k].detune_cents,
                samples,
                renderer,
                aa_decim,
            );
            layer_wavs[k] = nw;
            layer_peaks[k] = np;
        }

        // Exact 1..=15 $D418 volume polish (0 extra renders!)
        let primary_g1 = &layers[0].genome;
        for step in [4i32, 2, 1] {
            let mut v_cands = Vec::with_capacity(4);
            for &m in &[2i32, 1, -1, -2] {
                let v = ((layers[k].vol as i32) + m * step).clamp(1, 15) as u8;
                if v != layers[k].vol && !v_cands.contains(&v) {
                    v_cands.push(v);
                }
            }
            if v_cands.is_empty() {
                continue;
            }
            let (vl, vv) = eval_rendered_layer_vols(
                &layer_wavs[k],
                &layer_peaks[k],
                &v_cands,
                &fixed_sum,
                &fixed_peaks,
                fixed_gain,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                brightness,
                renderer.sr,
            );
            if vl < cur_loss {
                cur_loss = vl;
                layers[k].vol = vv;
            }
        }
        if k > 0 {
            strip_ringmod_sync_bits(&mut layers[k].genome);
        }
        let _ = multispeed;
    }

    (cur_loss, layers)
}

#[inline]
fn cross_sid_seed_hash(base_g1: &SidGenome, samples: &[NoteSample], tag: u64) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64 ^ tag;
    for &b in &[
        base_g1.ad,
        base_g1.sr,
        base_g1.gatetimer,
        base_g1.wt_len,
        base_g1.wt_wave[0],
        (base_g1.pt_init & 0xFF) as u8,
        (base_g1.pt_init >> 8) as u8,
    ] {
        h ^= b as u64;
        h = h.wrapping_mul(0x0100_0000_01B3);
    }
    for s in samples {
        h ^= s.midi_pitch as u64;
        h = h.wrapping_mul(0x0100_0000_01B3);
    }
    h
}

fn render_mix_feats<const K: usize>(
    layers: &[CrossSidLayerSpec; K],
    samples: &[NoteSample],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Vec<AudioFeatures> {
    samples
        .iter()
        .map(|s| {
            let mut layer_refs: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> =
                Vec::with_capacity(K);
            for l in layers {
                layer_refs.push((&l.genome, active_filter_opt(&l.filter), l.detune_cents, l.vol));
            }
            let (wav, ep) = render_cross_sid_mix(&layer_refs, s, renderer, aa_decim);
            compute_audio_features(
                &wav,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep,
            )
        })
        .collect()
}

fn build_blue_island_layer_seeds(
    compass: &DiffSpecCompass,
    base_g1: &SidGenome,
    multispeed: i32,
) -> Vec<CrossSidCandGroup> {
    let ms = multispeed.max(0);
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };
    let target_cut = compass.blue_island_cutoff.clamp(0x14, 0xE8);
    let harm_note = harmonic_idx_to_wt_note(compass.missing_harmonic_idx);

    let mut blue_filters = Vec::with_capacity(18);
    for &dc in &[-10i32, 0, 10] {
        let c = ((target_cut as i32) + dc).clamp(0x14, 0xE8) as u8;
        for &res in &[4u8, 8, 12] {
            blue_filters.push(make_cross_filter(0xA0, c, res));
            blue_filters.push(make_cross_filter(0xB0, c, res));
        }
    }

    let adsrs: Vec<(u8, u8)> = match compass.blue_island_phase {
        DiffPhase::Attack => vec![(0x02, 0x02), (0x04, 0x05)],
        DiffPhase::Release => {
            let r_long = (base_g1.sr & 0x0F).max(8);
            vec![(base_g1.ad, (base_g1.sr & 0xF0) | r_long), (0x39, 0xA9)]
        }
        DiffPhase::Sustain => {
            if (base_g1.ad, base_g1.sr) == (0x39, 0xA8) {
                vec![(0x39, 0xA8)]
            } else {
                vec![(base_g1.ad, base_g1.sr), (0x39, 0xA8)]
            }
        }
    };

    let mut note_opts = vec![harm_note];
    if !note_opts.contains(&0x00) {
        note_opts.push(0x00);
    }
    if !note_opts.contains(&0x0C) {
        note_opts.push(0x0C);
    }

    let mut out = Vec::with_capacity(32);
    for &(ad, sr) in &adsrs {
        for &w in &[0x11u8, 0x21, 0x41, 0x61] {
            for &wt_n in &note_opts {
                out.push(CrossSidCandGroup {
                    genome: make_clean_cross_genome_synced(
                        ad,
                        sr,
                        base_g1.gatetimer,
                        base_pt,
                        w,
                        wt_n,
                        ms,
                        base_g1,
                    ),
                    detune_cents: if wt_n == 0x00 { 5.0 } else { 0.0 },
                    role: 4,
                    filters: blue_filters.clone(),
                    cand_vols: &[2, 4, 7, 11, 15],
                });
            }
        }
    }

    if compass.blue_island_hz > 2500.0 {
        let mut noise_filters = Vec::with_capacity(8);
        for &c in &[target_cut, ((target_cut as i32) + 12).clamp(0x14, 0xE8) as u8] {
            for &res in &[2u8, 6, 10] {
                noise_filters.push(make_cross_filter(0xA0, c, res));
            }
        }
        noise_filters.push(make_cross_filter(0xC0, target_cut, 3));
        let (nad, nsr) = if compass.blue_island_phase == DiffPhase::Attack {
            (0x02, 0x03)
        } else {
            (0x18, 0xB8)
        };
        for &wt_n in &[0x00u8, 0x80 | 48, 0x80 | 68] {
            out.push(CrossSidCandGroup {
                genome: make_clean_cross_genome(
                    nad,
                    nsr,
                    base_g1.gatetimer,
                    base_pt,
                    0x81,
                    wt_n,
                    ms,
                ),
                detune_cents: 0.0,
                role: 4,
                filters: noise_filters.clone(),
                cand_vols: &[2, 3, 5, 8],
            });
        }
    }

    out
}

#[allow(clippy::too_many_arguments)]
pub fn refine_cross_sid_variants_ex(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> CrossSidVariantsResult {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let base_f1_opt = active_filter_opt(base_f1);
    let base_1v_loss = eval_single_genome_ex(
        base_g1,
        samples,
        ref_feats,
        base_f1_opt,
        1,
        brightness,
        renderer,
        aa_decim,
    );

    let mut res = CrossSidVariantsResult {
        cross_2v_loss: base_1v_loss,
        cross_2v_genomes: [*base_g1, SidGenome::default()],
        cross_2v_filters: [*base_f1, FilterSpec::default()],
        cross_2v_detune_cents: [0.0, 0.0],
        cross_2v_layer_vol: [15, 15],
        cross_3v_loss: base_1v_loss,
        cross_3v_genomes: [*base_g1, SidGenome::default(), SidGenome::default()],
        cross_3v_filters: [*base_f1, FilterSpec::default(), FilterSpec::default()],
        cross_3v_detune_cents: [0.0, 0.0, 0.0],
        cross_3v_layer_vol: [15, 15, 15],
        ..CrossSidVariantsResult::default()
    };

    if samples.is_empty() || ref_feats.len() != samples.len() {
        return res;
    }

    // Render baseline Layer 1 PCM (0.0 cents anchor pitch, vol = 15)
    let (y1_base, ep1_base) =
        render_layer_wavs(base_g1, base_f1, 0.0, samples, renderer, aa_decim);
    let (fixed_1_base, peaks_1_base, gain_1_base) = scale_layer_wavs(&y1_base, &ep1_base, 15);
    let library = build_cross_sid_candidate_library(base_g1, multispeed);

    // Compass-guided Blue-Island seeds targeting 1-SID's biggest spectral deficit
    let feats_1v = render_mix_feats(
        &[CrossSidLayerSpec {
            genome: *base_g1,
            filter: *base_f1,
            detune_cents: 0.0,
            vol: 15,
        }],
        samples,
        renderer,
        aa_decim,
    );
    let compass_1v = compute_tonal_diff_compass(ref_feats, &feats_1v, renderer.is_6581);
    let blue_2v_seeds = build_blue_island_layer_seeds(&compass_1v, base_g1, multispeed);
    let mut lib_2v = library.clone();
    lib_2v.extend(blue_2v_seeds.iter().cloned());

    // --- Stage A: Layer 2 Residual Screening (fixed = y1 * g(15)) ---
    report_subprogress(SUBSTAGE_CROSS_2V, 5, 1, 1, base_1v_loss);
    let (mut best_a_loss, mut g2_2v_a, mut f2_2v_a, mut d2_2v_a, mut v2_2v_a) =
        screen_and_polish_cross_sid_layer(
            &lib_2v,
            &fixed_1_base,
            &peaks_1_base,
            gain_1_base,
            base_g1,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
            Some((SUBSTAGE_CROSS_2V, 6, 13)),
        );
    let mut best_anchor_g1 = *base_g1;
    let mut best_anchor_f1 = *base_f1;

    // Multi-Anchor 2v: also explore clean green-field Layer-1 waveforms (independent of the 1v winner),
    // including pitch-shifted anchors when the SF2 reference pitch is significantly above played MIDI pitch.
    if opts.restarts >= 2 {
        let base_w0 = if base_g1.wt_len > 0 { base_g1.wt_wave[0] } else { 0x11 };
        let avg_pitch_st = ref_feats.iter().map(|f| f.tonal_pitch_st).sum::<f32>()
            / (ref_feats.len().max(1) as f32);
        let oct_shift = if avg_pitch_st.is_finite() && avg_pitch_st >= 10.0 {
            (((avg_pitch_st / 12.0).round() as i32) * 12).clamp(12, 48) as u8
        } else {
            0u8
        };
        let alt_waves: [u8; 4] = [0x11, 0x21, 0x41, 0x17];
        let note_shifts: [u8; 2] = if oct_shift > 0 { [0, oct_shift] } else { [0, 0] };
        for &ns in &note_shifts {
            if ns == 0 && oct_shift > 0 && note_shifts[0] == note_shifts[1] {
                continue;
            }
            for &aw in &alt_waves {
                if aw == base_w0 && ns == 0 && base_g1.wt_len <= 1 {
                    continue;
                }
                let mut alt_g1 = *base_g1;
                alt_g1.wt_len = 1;
                alt_g1.wt_loop = -1;
                alt_g1.wt_wave = [0; 16];
                alt_g1.wt_note = [0; 16];
                alt_g1.wt_wave[0] = aw;
                alt_g1.wt_note[0] = ns.min(0x5F);
                if aw == 0x17 {
                    alt_g1.ring_mod_ratio = if base_g1.ring_mod_ratio > 0.35 { base_g1.ring_mod_ratio } else { 1.498 };
                }
                enforce_nohr_noise_invariant(&mut alt_g1, multispeed);
                let alt_f1 = FilterSpec::default();
                let (y1_alt, ep1_alt) = render_layer_wavs(&alt_g1, &alt_f1, 0.0, samples, renderer, aa_decim);
                let (fixed_1_alt, peaks_1_alt, gain_1_alt) = scale_layer_wavs(&y1_alt, &ep1_alt, 15);
                let (alt_loss, ag2, af2, ad2, av2) = screen_and_polish_cross_sid_layer(
                    &library,
                    &fixed_1_alt,
                    &peaks_1_alt,
                    gain_1_alt,
                    &alt_g1,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    opts,
                    None,
                );
                if alt_loss < best_a_loss {
                    best_a_loss = alt_loss;
                    best_anchor_g1 = alt_g1;
                    best_anchor_f1 = alt_f1;
                    g2_2v_a = ag2;
                    f2_2v_a = af2;
                    d2_2v_a = ad2;
                    v2_2v_a = av2;
                }
            }
            if oct_shift == 0 {
                break;
            }
        }
    }
    report_subprogress(SUBSTAGE_CROSS_2V, 15, 1, 1, best_a_loss.min(base_1v_loss));

    // --- Stage B: Alternating Block-Coordinate Polish for Greedy 2-SID Seed ---
    let (y2_stage_a, ep2_stage_a) =
        render_layer_wavs(&g2_2v_a, &f2_2v_a, d2_2v_a, samples, renderer, aa_decim);
    let (fixed_2_a, peaks_2_a, gain_2_a) = scale_layer_wavs(&y2_stage_a, &ep2_stage_a, v2_2v_a);
    let init_b1_loss = eval_layer_against_fixed(
        &best_anchor_g1,
        &best_anchor_f1,
        0.0,
        15,
        &fixed_2_a,
        &peaks_2_a,
        gain_2_a,
        None,
        samples,
        ref_feats,
        brightness,
        renderer,
        aa_decim,
    );
    let (loss_b1, g1_2v_g, f1_2v_g, d1_2v_g, v1_2v_g) = polish_cross_sid_layer(
        best_anchor_g1,
        best_anchor_f1,
        0.0,
        15,
        init_b1_loss,
        &fixed_2_a,
        &peaks_2_a,
        gain_2_a,
        None,
        true,
        false,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );

    let (y1_2v_g, ep1_2v_g) =
        render_layer_wavs(&g1_2v_g, &f1_2v_g, d1_2v_g, samples, renderer, aa_decim);
    let (fixed_1_b, peaks_1_b, gain_1_b) = scale_layer_wavs(&y1_2v_g, &ep1_2v_g, v1_2v_g);
    let (greedy_2v_loss, mut g2_2v_g, f2_2v_g, d2_2v_g, v2_2v_g) = polish_cross_sid_layer(
        g2_2v_a,
        f2_2v_a,
        d2_2v_a,
        v2_2v_a,
        loss_b1,
        &fixed_1_b,
        &peaks_1_b,
        gain_1_b,
        Some(&g1_2v_g),
        false,
        true,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    strip_ringmod_sync_bits(&mut g2_2v_g);

    let greedy_2v = [
        CrossSidLayerSpec {
            genome: g1_2v_g,
            filter: f1_2v_g,
            detune_cents: d1_2v_g,
            vol: v1_2v_g,
        },
        CrossSidLayerSpec {
            genome: g2_2v_g,
            filter: f2_2v_g,
            detune_cents: d2_2v_g,
            vol: v2_2v_g,
        },
    ];
    let (_spec_2v_loss, spec_2v) = build_analytical_2band_seed(
        base_g1,
        base_f1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
    );
    report_subprogress(SUBSTAGE_CROSS_2V, 18, 1, 1, greedy_2v_loss.min(_spec_2v_loss));

    // --- Cross-SID v3: Joint 2-Chip SA from both Greedy & Analytical 2-Band seeds ---
    let sa2_seed_g = cross_sid_seed_hash(base_g1, samples, 0x2A01);
    let sa2_seed_s = cross_sid_seed_hash(base_g1, samples, 0x2B02);
    let use_cuda_joint = !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|c| c.has_cross_sid_mix_gpu());
    let (sa2_g_res, sa2_s_res) = if use_cuda_joint {
        let mut res2 = joint_multi_chip_sa_lockstep_cuda(
            &[(greedy_2v, sa2_seed_g), (spec_2v, sa2_seed_s)],
            240,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        let s_res = res2.pop().unwrap();
        let g_res = res2.pop().unwrap();
        (g_res, s_res)
    } else if use_par {
        rayon::join(
            || {
                joint_multi_chip_sa(
                    greedy_2v,
                    sa2_seed_g,
                    240,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            },
            || {
                joint_multi_chip_sa(
                    spec_2v,
                    sa2_seed_s,
                    240,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            },
        )
    } else {
        (
            joint_multi_chip_sa(
                greedy_2v,
                sa2_seed_g,
                240,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                aa_decim,
            ),
            joint_multi_chip_sa(
                spec_2v,
                sa2_seed_s,
                240,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                aa_decim,
            ),
        )
    };
    let (best_sa2_loss, best_sa2_layers) = if sa2_s_res.0 < sa2_g_res.0 {
        sa2_s_res
    } else {
        sa2_g_res
    };
    let (pol2_loss, pol2_layers) = polish_joint_layers_vol_cutoff_res(
        best_sa2_layers,
        best_sa2_loss,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    let (loss_2v, final_2v) = if greedy_2v_loss < pol2_loss {
        (greedy_2v_loss, greedy_2v)
    } else {
        (pol2_loss, pol2_layers)
    };
    let (g1_2v, f1_2v, d1_2v, v1_2v) = (
        final_2v[0].genome,
        final_2v[0].filter,
        final_2v[0].detune_cents,
        final_2v[0].vol,
    );
    let (mut g2_2v, f2_2v, d2_2v, v2_2v) = (
        final_2v[1].genome,
        final_2v[1].filter,
        final_2v[1].detune_cents,
        final_2v[1].vol,
    );
    strip_ringmod_sync_bits(&mut g2_2v);

    if loss_2v <= base_1v_loss - 0.015 {
        res.has_cross_2v = 1;
        res.cross_2v_loss = loss_2v;
        res.cross_2v_genomes = [g1_2v, g2_2v];
        res.cross_2v_filters = [f1_2v, f2_2v];
        res.cross_2v_detune_cents = [d1_2v, d2_2v];
        res.cross_2v_layer_vol = [v1_2v, v2_2v];
    }

    if opts.target_loss > 0.0 && loss_2v.is_finite() && loss_2v <= opts.target_loss {
        return res;
    }

    // --- Stage C: Multi-Seed Layer 3 Screening + Compass Blue-Island Targeting + Joint 3-Chip SA ---
    report_subprogress(SUBSTAGE_CROSS_3V, 5, 1, 1, loss_2v.min(base_1v_loss));
    let feats_2v_post = render_mix_feats(&final_2v, samples, renderer, aa_decim);
    let compass_2v = compute_tonal_diff_compass(ref_feats, &feats_2v_post, renderer.is_6581);
    let blue_3v_seeds = build_blue_island_layer_seeds(&compass_2v, &g1_2v, multispeed);
    let mut lib_3v = library.clone();
    lib_3v.extend(blue_3v_seeds.iter().cloned());

    let build_greedy_3v_seed = |base_2v: [CrossSidLayerSpec; 2], sub_range: (u8, u8)| -> (f32, [CrossSidLayerSpec; 3]) {
        let [l1_2, l2_2] = base_2v;
        let (y1_2, ep1_2) =
            render_layer_wavs(&l1_2.genome, &l1_2.filter, l1_2.detune_cents, samples, renderer, aa_decim);
        let (y2_2, ep2_2) =
            render_layer_wavs(&l2_2.genome, &l2_2.filter, l2_2.detune_cents, samples, renderer, aa_decim);
        let (fixed_12_init, peaks_12_init, gain_12_init) =
            sum_two_weighted_layer_wavs(&y1_2, &ep1_2, l1_2.vol, &y2_2, &ep2_2, l2_2.vol);

        let (_loss_c, g3_3v_g, f3_3v_g, d3_3v_g, v3_3v_g) =
            screen_and_polish_cross_sid_layer(
                &lib_3v,
                &fixed_12_init,
                &peaks_12_init,
                gain_12_init,
                &l1_2.genome,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
                Some((SUBSTAGE_CROSS_3V, sub_range.0, sub_range.1)),
            );

        let (y3_c, ep3_c) =
            render_layer_wavs(&g3_3v_g, &f3_3v_g, d3_3v_g, samples, renderer, aa_decim);
        let (fixed_23, peaks_23, gain_23) =
            sum_two_weighted_layer_wavs(&y2_2, &ep2_2, l2_2.vol, &y3_c, &ep3_c, v3_3v_g);
        let init_c1_loss = eval_layer_against_fixed(
            &l1_2.genome,
            &l1_2.filter,
            l1_2.detune_cents,
            l1_2.vol,
            &fixed_23,
            &peaks_23,
            gain_23,
            None,
            samples,
            ref_feats,
            brightness,
            renderer,
            aa_decim,
        );
        let (loss_c1, g1_3v_g, f1_3v_g, d1_3v_g, v1_3v_g) = polish_cross_sid_layer(
            l1_2.genome,
            l1_2.filter,
            l1_2.detune_cents,
            l1_2.vol,
            init_c1_loss,
            &fixed_23,
            &peaks_23,
            gain_23,
            None,
            true,
            false,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );

        let (y1_3v_g, ep1_3v_g) =
            render_layer_wavs(&g1_3v_g, &f1_3v_g, d1_3v_g, samples, renderer, aa_decim);
        let (fixed_13, peaks_13, gain_13) =
            sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, v1_3v_g, &y3_c, &ep3_c, v3_3v_g);
        let (loss_c2, mut g2_3v_g, f2_3v_g, d2_3v_g, v2_3v_g) = polish_cross_sid_layer(
            l2_2.genome,
            l2_2.filter,
            l2_2.detune_cents,
            l2_2.vol,
            loss_c1,
            &fixed_13,
            &peaks_13,
            gain_13,
            Some(&g1_3v_g),
            false,
            true,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        strip_ringmod_sync_bits(&mut g2_3v_g);

        let (y2_3v_g, ep2_3v_g) =
            render_layer_wavs(&g2_3v_g, &f2_3v_g, d2_3v_g, samples, renderer, aa_decim);
        let (fixed_12, peaks_12, gain_12) =
            sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, v1_3v_g, &y2_3v_g, &ep2_3v_g, v2_3v_g);
        let (g3_loss, pg3, pf3, pd3, pv3) = polish_cross_sid_layer(
            g3_3v_g,
            f3_3v_g,
            d3_3v_g,
            v3_3v_g,
            loss_c2,
            &fixed_12,
            &peaks_12,
            gain_12,
            Some(&g1_3v_g),
            false,
            true,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        let mut g3_out = pg3;
        strip_ringmod_sync_bits(&mut g3_out);
        (
            g3_loss,
            [
                CrossSidLayerSpec {
                    genome: g1_3v_g,
                    filter: f1_3v_g,
                    detune_cents: d1_3v_g,
                    vol: v1_3v_g,
                },
                CrossSidLayerSpec {
                    genome: g2_3v_g,
                    filter: f2_3v_g,
                    detune_cents: d2_3v_g,
                    vol: v2_3v_g,
                },
                CrossSidLayerSpec {
                    genome: g3_out,
                    filter: pf3,
                    detune_cents: pd3,
                    vol: pv3,
                },
            ],
        )
    };

    let two_v_differs = greedy_2v[0].genome != final_2v[0].genome
        || greedy_2v[0].filter != final_2v[0].filter
        || greedy_2v[0].vol != final_2v[0].vol
        || greedy_2v[1].genome != final_2v[1].genome
        || greedy_2v[1].filter != final_2v[1].filter
        || (greedy_2v[1].detune_cents - final_2v[1].detune_cents).abs() > 1e-3
        || greedy_2v[1].vol != final_2v[1].vol;

    let (greedy_post_loss, greedy_post_3v) = build_greedy_3v_seed(final_2v, (6, 11));
    let mut greedy_best_loss = greedy_post_loss;
    let mut greedy_best_3v = greedy_post_3v;

    let mut stage_c_seeds: Vec<([CrossSidLayerSpec; 3], u64)> = vec![
        (greedy_post_3v, cross_sid_seed_hash(base_g1, samples, 0x3A01)),
    ];
    if two_v_differs {
        let (greedy_pre_loss, greedy_pre_3v) = build_greedy_3v_seed(greedy_2v, (12, 15));
        if greedy_pre_loss < greedy_best_loss {
            greedy_best_loss = greedy_pre_loss;
            greedy_best_3v = greedy_pre_3v;
        }
        stage_c_seeds.push((greedy_pre_3v, cross_sid_seed_hash(base_g1, samples, 0x3C03)));
    }
    report_subprogress(SUBSTAGE_CROSS_3V, 16, 1, 1, greedy_best_loss);
    let (_spec_3v_loss, spec_3v) = build_analytical_3band_seed(
        base_g1,
        base_f1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
    );
    report_subprogress(SUBSTAGE_CROSS_3V, 18, 1, 1, greedy_best_loss.min(_spec_3v_loss));
    stage_c_seeds.push((spec_3v, cross_sid_seed_hash(base_g1, samples, 0x3B02)));
    if let Some(blue_grp) = blue_3v_seeds.first() {
        let blue_f = blue_grp
            .filters
            .first()
            .copied()
            .unwrap_or_else(|| make_cross_filter(0xA0, compass_2v.blue_island_cutoff, 6));
        let blue_spec = CrossSidLayerSpec {
            genome: blue_grp.genome,
            filter: blue_f,
            detune_cents: blue_grp.detune_cents,
            vol: 6,
        };
        stage_c_seeds.push((
            [final_2v[0], final_2v[1], blue_spec],
            cross_sid_seed_hash(base_g1, samples, 0x3D04),
        ));
    }

    // --- Cross-SID v3: Joint 3-Chip SA across all Stage-C seeds ---
    let sa3_results: Vec<(f32, [CrossSidLayerSpec; 3])> = if use_cuda_joint {
        joint_multi_chip_sa_lockstep_cuda(
            &stage_c_seeds,
            360,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        )
    } else if use_par {
        stage_c_seeds
            .par_iter()
            .map(|&(seed_layers, rng_seed)| {
                joint_multi_chip_sa(
                    seed_layers,
                    rng_seed,
                    360,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            })
            .collect()
    } else {
        stage_c_seeds
            .iter()
            .map(|&(seed_layers, rng_seed)| {
                joint_multi_chip_sa(
                    seed_layers,
                    rng_seed,
                    360,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            })
            .collect()
    };
    let mut best_sa3_loss = f32::INFINITY;
    let mut best_sa3_layers = greedy_best_3v;
    for (sl, slayers) in sa3_results {
        if sl < best_sa3_loss {
            best_sa3_loss = sl;
            best_sa3_layers = slayers;
        }
    }
    let (pol3_loss, pol3_layers) = polish_joint_layers_vol_cutoff_res(
        best_sa3_layers,
        best_sa3_loss,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    let (loss_3v, final_3v) = if greedy_best_loss < pol3_loss {
        (greedy_best_loss, greedy_best_3v)
    } else {
        (pol3_loss, pol3_layers)
    };
    let [l1_f, mut l2_f, mut l3_f] = final_3v;
    strip_ringmod_sync_bits(&mut l2_f.genome);
    strip_ringmod_sync_bits(&mut l3_f.genome);

    if loss_3v <= loss_2v.min(base_1v_loss) - 0.015 && loss_3v <= base_1v_loss - 0.025 {
        res.has_cross_3v = 1;
        res.cross_3v_loss = loss_3v;
        res.cross_3v_genomes = [l1_f.genome, l2_f.genome, l3_f.genome];
        res.cross_3v_filters = [l1_f.filter, l2_f.filter, l3_f.filter];
        res.cross_3v_detune_cents = [l1_f.detune_cents, l2_f.detune_cents, l3_f.detune_cents];
        res.cross_3v_layer_vol = [l1_f.vol, l2_f.vol, l3_f.vol];
    }

    res
}

/// Optimizes real independent Single-SID `SameChip2v` & `SameChip3v` melodic tiers (#16)
/// with per-Voice `$D417` filter routing: on one SID chip, at most ONE shared filter is active
/// and each independent voice (`g_k, detune_k, vol_k`) routes either through that shared filter
/// or DRY (`FilterSpec::default()`).
#[allow(clippy::too_many_arguments)]
pub fn optimize_melodic_same_chip_ex(
    cross: &CrossSidVariantsResult,
    base_1v_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> CrossSidVariantsResult {
    let mut out = CrossSidVariantsResult::default();
    if samples.is_empty() || samples.len() != ref_feats.len() {
        return out;
    }
    let ms = multispeed.max(1);
    let aa_decim = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let dry_f = FilterSpec::default();

    // Pre-filter dry buffer per voice (per sample): `(dry_buf, n_frames, env_peak)`
    let render_dry_voice = |g: &SidGenome, detune_cents: f32| -> Vec<(Vec<f32>, usize, f32)> {
        samples
            .iter()
            .map(|s| {
                let (dry, nf, _t0, ep) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    false,
                    detune_cents,
                    aa_decim,
                    None,
                );
                (dry, nf, ep)
            })
            .collect()
    };

    // True MOS 8580 / 6581 single-SID shared-filter mix (B2): filtered voices summed BEFORE
    // the single nonlinear `FilterFp`, DRY voices bypass directly into the SID mixer, reusing
    // cached pre-filter dry buffers per voice (A1).
    let eval_k_dry_shared = |dry_cache: &[Vec<(Vec<f32>, usize, f32)>],
                             layers: &[CrossSidLayerSpec],
                             filt_mask: &[bool],
                             shared_f: &FilterSpec|
     -> f32 {
        let k_len = layers.len().min(3);
        let mut vmask = 0u8;
        for i in 0..k_len {
            if filt_mask[i] {
                vmask |= 1u8 << i;
            }
        }
        let sf_opt = if shared_f.filt_enabled != 0 && vmask != 0 {
            Some(shared_f)
        } else {
            None
        };
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (si, s) in samples.iter().enumerate() {
            let mut voice_refs: Vec<(&[f32], f32)> = Vec::with_capacity(k_len);
            let mut max_nf = 1usize;
            let mut peak = 0.0f32;
            for i in 0..k_len {
                let (ref buf, nf, ep) = dry_cache[i][si];
                if nf > max_nf {
                    max_nf = nf;
                }
                if ep > peak {
                    peak = ep;
                }
                voice_refs.push((buf.as_slice(), 1.0f32));
            }
            let mixed = renderer.apply_shared_single_sid_filter_ex(
                &voice_refs,
                max_nf,
                sf_opt,
                vmask,
                aa_decim,
            );
            if mixed.is_empty() {
                return f32::INFINITY;
            }
            cand_feats.push(compute_audio_features(
                &mixed,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                peak,
            ));
        }
        compute_patch_loss(ref_feats, &cand_feats, &layers[0].genome, &dyns, brightness)
    };

    // Generic Single-SID Joint-SA preserving the $D417 shared-filter invariant (at most 1 shared filter)
    // and caching pre-filter dry buffers per voice (only re-synthesizing the ONE mutated voice!).
    let run_same_chip_sa = |mut layers: Vec<CrossSidLayerSpec>,
                            filt_mask: Vec<bool>,
                            shared_f: FilterSpec,
                            mut best_l: f32,
                            n_steps: usize,
                            seed: u64|
     -> (f32, Vec<CrossSidLayerSpec>) {
        let mut rng = SmallRng::seed_from_u64(seed);
        let mut cur_l = best_l;
        let mut cur_layers = layers.clone();
        let mut cur_mask = filt_mask;
        let mut cur_sf = shared_f;
        let mut cur_dry: Vec<Vec<(Vec<f32>, usize, f32)>> = cur_layers
            .iter()
            .map(|l| render_dry_voice(&l.genome, l.detune_cents))
            .collect();
        let k_len = layers.len();
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];

        for step in 0..n_steps {
            let mut nxt_layers = cur_layers.clone();
            let mut nxt_mask = cur_mask.clone();
            let mut nxt_sf = cur_sf;
            let pick = rng.random_range(0..k_len);
            let act = rng.random_range(0..100);
            if act < 20 {
                // Mutate ADSR of voice `pick`
                let g = &mut nxt_layers[pick].genome;
                let a = ((g.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((g.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                g.ad = (a << 4) | d;
                g.sr = (s << 4) | r;
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
            } else if act < 40 {
                // Mutate shared SID filter (applied identically to all filtered voices!) or toggle $D417 voice bit
                if rng.random_bool(0.25) {
                    nxt_mask[pick] = !nxt_mask[pick];
                } else if nxt_sf.filt_enabled == 0 {
                    nxt_sf = FilterSpec {
                        filt_enabled: 1,
                        filt_mode: modes[rng.random_range(0..modes.len())],
                        filt_cutoff: rng.random_range(0x18..=0xC8),
                        filt_res: rng.random_range(1..=12),
                        filt_voice_mask: 0x07,
                        ..FilterSpec::default()
                    };
                    nxt_mask[pick] = true;
                } else {
                    match rng.random_range(0..4) {
                        0 => nxt_sf.filt_mode = modes[rng.random_range(0..modes.len())],
                        1 => nxt_sf.filt_res = ((nxt_sf.filt_res as i32) + rng.random_range(-3..=3)).clamp(0, 15) as u8,
                        2 => {
                            if nxt_sf.filt_env_ticks > 0 && rng.random_bool(0.30) {
                                nxt_sf.filt_env_ticks = 0;
                                nxt_sf.filt_env_step = 0;
                            } else {
                                nxt_sf.filt_stage2_delay = 0;
                                nxt_sf.filt_env_start = rng.random_range(0x20..=0xD8);
                                nxt_sf.filt_env_ticks = rng.random_range(6..=20);
                                let st = rng.random_range(-12i8..=10i8);
                                nxt_sf.filt_env_step = if st == 0 { -6 } else { st };
                            }
                        }
                        _ => nxt_sf.filt_cutoff = ((nxt_sf.filt_cutoff as i32) + rng.random_range(-18..=18)).clamp(0x04, 0xFF) as u8,
                    }
                    crate::shared_opt::sanitize_filter_spec(&mut nxt_sf);
                }
            } else if act < 60 && pick > 0 {
                // Mutate secondary voice waveform / harmonic interval (0, +12, +19, +24, +28)
                let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
                let w = waves[rng.random_range(0..waves.len())];
                let n_off = if w == 0x81 {
                    [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68][rng.random_range(0..4)]
                } else {
                    [0x00u8, 0x0C, 0x13, 0x18, 0x1C][rng.random_range(0..5)]
                };
                set_wt_rows_with_loop(&mut nxt_layers[pick].genome, &[(w, n_off)], -1);
                strip_ringmod_sync_bits(&mut nxt_layers[pick].genome);
                sanitize_pulsetable(&mut nxt_layers[pick].genome);
                enforce_nohr_noise_invariant(&mut nxt_layers[pick].genome, ms);
            } else if act < 75 && genome_uses_pulse(&nxt_layers[pick].genome) {
                let g = &mut nxt_layers[pick].genome;
                g.pt_init = ((g.pt_init as i32) + rng.random_range(-160..=160)).clamp(0x0080, 0x08C0) as u16;
                sanitize_pulsetable(g);
            } else if act < 88 && pick > 0 {
                let base_semi = (nxt_layers[pick].detune_cents / 100.0).round() * 100.0;
                let micro = nxt_layers[pick].detune_cents - base_semi;
                nxt_layers[pick].detune_cents = base_semi + (micro + rng.random_range(-4.0f32..=4.0)).clamp(-12.0, 12.0);
            } else {
                // Single-SID voices share $D418; balance level via ADSR sustain/decay instead
                let g = &mut nxt_layers[pick].genome;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                g.ad = (g.ad & 0xF0) | d;
                g.sr = (s << 4) | (g.sr & 0x0F);
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
            }

            // Enforce $D417 single-SID shared filter & shared $D418 volume invariant on every voice
            for i in 0..k_len {
                nxt_layers[i].filter = if nxt_mask[i] && nxt_sf.filt_enabled != 0 { nxt_sf } else { dry_f };
                nxt_layers[i].vol = 15;
                if i > 0 || k_len >= 3 {
                    strip_ringmod_sync_bits(&mut nxt_layers[i].genome);
                }
                if i == 0 {
                    nxt_layers[i].detune_cents = 0.0;
                }
            }

            let dry_changed = nxt_layers[pick].genome != cur_layers[pick].genome
                || (nxt_layers[pick].detune_cents - cur_layers[pick].detune_cents).abs() > 1e-4;
            let filt_changed = nxt_sf != cur_sf || nxt_mask != cur_mask || nxt_layers[pick].vol != cur_layers[pick].vol;
            if !dry_changed && !filt_changed {
                continue;
            }

            let saved_dry = if dry_changed {
                let new_d = render_dry_voice(&nxt_layers[pick].genome, nxt_layers[pick].detune_cents);
                Some(std::mem::replace(&mut cur_dry[pick], new_d))
            } else {
                None
            };

            let lv = eval_k_dry_shared(&cur_dry, &nxt_layers, &nxt_mask, &nxt_sf);
            let temp = (0.06 * (1.0 - (step as f32) / (n_steps as f32))).max(0.008);
            let delta = lv - cur_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_l = lv;
                cur_layers = nxt_layers;
                cur_mask = nxt_mask;
                cur_sf = nxt_sf;
                if lv < best_l {
                    best_l = lv;
                    layers = cur_layers.clone();
                }
            } else if let Some(old_d) = saved_dry {
                cur_dry[pick] = old_d;
            }
        }
        (best_l, layers)
    };

    // --- 1. Independent SameChip2v ---
    let mut best_2v_loss = base_1v_loss;
    if cross.has_cross_2v != 0 {
        let base_l0 = CrossSidLayerSpec {
            genome: cross.cross_2v_genomes[0],
            filter: cross.cross_2v_filters[0],
            detune_cents: 0.0,
            vol: 15,
        };
        let mut base_l1_g = cross.cross_2v_genomes[1];
        strip_ringmod_sync_bits(&mut base_l1_g);
        let base_l1 = CrossSidLayerSpec {
            genome: base_l1_g,
            filter: cross.cross_2v_filters[1],
            detune_cents: cross.cross_2v_detune_cents[1],
            vol: 15,
        };
        let dry2 = vec![
            render_dry_voice(&base_l0.genome, 0.0),
            render_dry_voice(&base_l1.genome, base_l1.detune_cents),
        ];
        let mut routings: Vec<(Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = Vec::new();
        if base_l0.filter.filt_enabled != 0 {
            let mut l1_d = base_l1;
            l1_d.filter = dry_f;
            routings.push((vec![base_l0, l1_d], vec![true, false], base_l0.filter));
            let mut l1_s = base_l1;
            l1_s.filter = base_l0.filter;
            routings.push((vec![base_l0, l1_s], vec![true, true], base_l0.filter));
        }
        if base_l1.filter.filt_enabled != 0 {
            let mut l0_d = base_l0;
            l0_d.filter = dry_f;
            routings.push((vec![l0_d, base_l1], vec![false, true], base_l1.filter));
        }
        if routings.is_empty() {
            let mut l0_d = base_l0; l0_d.filter = dry_f;
            let mut l1_d = base_l1; l1_d.filter = dry_f;
            routings.push((vec![l0_d, l1_d], vec![false, false], dry_f));
        }

        let mut best_init: Option<(f32, Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = None;
        for (rl, rm, sf) in routings {
            let lv = eval_k_dry_shared(&dry2, &rl, &rm, &sf);
            if best_init.as_ref().map_or(true, |b| lv < b.0) {
                best_init = Some((lv, rl, rm, sf));
            }
        }
        if let Some((init_l, init_layers, init_mask, init_sf)) = best_init {
            let (fin_l, fin_layers) = run_same_chip_sa(init_layers, init_mask, init_sf, init_l, 36, 0x5C20_0001 ^ (base_l0.genome.ad as u64));
            if fin_l <= base_1v_loss - 0.015 {
                out.has_cross_2v = 1;
                out.cross_2v_loss = fin_l;
                out.cross_2v_genomes = [fin_layers[0].genome, fin_layers[1].genome];
                out.cross_2v_filters = [fin_layers[0].filter, fin_layers[1].filter];
                out.cross_2v_detune_cents = [fin_layers[0].detune_cents, fin_layers[1].detune_cents];
                out.cross_2v_layer_vol = [fin_layers[0].vol, fin_layers[1].vol];
                best_2v_loss = fin_l;
            }
        }
    }

    // --- 2. Independent SameChip3v ---
    if cross.has_cross_3v != 0 {
        let mut base3: [CrossSidLayerSpec; 3] = [
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[0], filter: cross.cross_3v_filters[0], detune_cents: 0.0, vol: 15 },
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[1], filter: cross.cross_3v_filters[1], detune_cents: cross.cross_3v_detune_cents[1], vol: 15 },
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[2], filter: cross.cross_3v_filters[2], detune_cents: cross.cross_3v_detune_cents[2], vol: 15 },
        ];
        for l in &mut base3 {
            strip_ringmod_sync_bits(&mut l.genome);
        }
        let dry3 = vec![
            render_dry_voice(&base3[0].genome, 0.0),
            render_dry_voice(&base3[1].genome, base3[1].detune_cents),
            render_dry_voice(&base3[2].genome, base3[2].detune_cents),
        ];
        let mut shared_cands: Vec<FilterSpec> = Vec::new();
        for l in &base3 {
            if l.filter.filt_enabled != 0 && !shared_cands.contains(&l.filter) {
                shared_cands.push(l.filter);
            }
        }
        if shared_cands.is_empty() {
            shared_cands.push(dry_f);
        }
        let mut best_init3: Option<(f32, Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = None;
        for sf in shared_cands {
            let masks: [[bool; 3]; 3] = [
                [base3[0].filter == sf && sf.filt_enabled != 0, base3[1].filter == sf && sf.filt_enabled != 0, base3[2].filter == sf && sf.filt_enabled != 0],
                [sf.filt_enabled != 0, sf.filt_enabled != 0, sf.filt_enabled != 0],
                [sf.filt_enabled != 0, false, false],
            ];
            for m in masks {
                let mut rl = base3.to_vec();
                for i in 0..3 {
                    rl[i].filter = if m[i] { sf } else { dry_f };
                }
                let lv = eval_k_dry_shared(&dry3, &rl, &m, &sf);
                if best_init3.as_ref().map_or(true, |b| lv < b.0) {
                    best_init3 = Some((lv, rl, m.to_vec(), sf));
                }
            }
        }
        if let Some((init_l, init_layers, init_mask, init_sf)) = best_init3 {
            let (fin_l, fin_layers) = run_same_chip_sa(init_layers, init_mask, init_sf, init_l, 36, 0x5C30_0002 ^ (base3[0].genome.ad as u64));
            if fin_l <= best_2v_loss.min(base_1v_loss) - 0.015 {
                out.has_cross_3v = 1;
                out.cross_3v_loss = fin_l;
                out.cross_3v_genomes = [fin_layers[0].genome, fin_layers[1].genome, fin_layers[2].genome];
                out.cross_3v_filters = [fin_layers[0].filter, fin_layers[1].filter, fin_layers[2].filter];
                out.cross_3v_detune_cents = [fin_layers[0].detune_cents, fin_layers[1].detune_cents, fin_layers[2].detune_cents];
                out.cross_3v_layer_vol = [fin_layers[0].vol, fin_layers[1].vol, fin_layers[2].vol];
            }
        }
    }

    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn has_ringmod_or_sync(g: &SidGenome) -> bool {
        let n = (g.wt_len as usize).min(16);
        for i in 0..n {
            let w = g.wt_wave[i];
            if (0x10..0xF0).contains(&w) && (w & 0x06) != 0 {
                return true;
            }
        }
        g.firstwave < 0xFE && (g.firstwave & 0x06) != 0
    }

    #[test]
    fn test_cross_sid_variants_layout_and_invariants() {
        assert_eq!(std::mem::size_of::<SidGenome>(), 108);
        assert_eq!(std::mem::size_of::<FilterSpec>(), 49);
        assert_eq!(std::mem::size_of::<CrossSidVariantsResult>(), 828);

        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Create a rich target using two stacked SID layers (saw + detuned filtered high pulse)
        // so cross-SID refinement runs cleanly on a non-trivial reference.
        let mut target_g1 = SidGenome::default();
        target_g1.ad = 0x09;
        target_g1.sr = 0x98;
        set_wt_rows(&mut target_g1, &[(0x21, 0x00)]);

        let mut target_g2 = SidGenome::default();
        target_g2.ad = 0x04;
        target_g2.sr = 0x16;
        set_wt_rows(&mut target_g2, &[(0x41, 0x0C)]);
        let target_f2 = make_cross_filter(0xA0, 0x80, 5);

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 0.8,
        };
        let (ref_wav, _ep) = render_cross_sid_mix(
            &[(&target_g1, None, 0.0, 15), (&target_g2, Some(&target_f2), 6.0, 6)],
            &sample,
            &renderer,
            false,
        );
        let ref_feat = compute_audio_features(&ref_wav, sr, sample.midi_pitch, Some(sample.gate_sec as f64), 1.0);

        let mut base_g1 = target_g1;
        // Include a ringmod bit on Layer 1 to verify layers 2/3 strip ringmod/sync even if cloned.
        base_g1.wt_wave[0] = 0x15;
        let base_f1 = FilterSpec::default();
        let mut opts = SearchOptions::default();
        opts.max_inner_threads = 1;

        let res = refine_cross_sid_variants_ex(
            &base_g1,
            &base_f1,
            &[sample],
            &[ref_feat],
            1,
            0.0,
            &renderer,
            &opts,
        );

        assert!(res.cross_2v_loss.is_finite(), "cross_2v_loss must be finite");
        assert!(res.cross_3v_loss.is_finite(), "cross_3v_loss must be finite");
        assert!(!has_ringmod_or_sync(&res.cross_2v_genomes[1]), "Layer 2 must not use ringmod/sync");
        assert!(!has_ringmod_or_sync(&res.cross_3v_genomes[1]), "3v Layer 2 must not use ringmod/sync");
        assert!(!has_ringmod_or_sync(&res.cross_3v_genomes[2]), "3v Layer 3 must not use ringmod/sync");
        for d in res.cross_2v_detune_cents {
            assert!(d.is_finite() && d.abs() <= 12.1);
        }
        for d in res.cross_3v_detune_cents {
            assert!(d.is_finite() && d.abs() <= 12.1);
        }
        for v in res.cross_2v_layer_vol {
            assert!((1..=15).contains(&v), "2v layer_vol out of 1..=15: {v}");
        }
        for v in res.cross_3v_layer_vol {
            assert!((1..=15).contains(&v), "3v layer_vol out of 1..=15: {v}");
        }
        assert_eq!(res.cross_2v_detune_cents[0], 0.0, "2v Chip 0 detune must stay anchored at 0.0");
        assert_eq!(res.cross_3v_detune_cents[0], 0.0, "3v Chip 0 detune must stay anchored at 0.0");
        let cut_1k = hz_to_gt2_cutoff_byte(1000.0, false);
        assert!((0x10..=0xF0).contains(&cut_1k));

        // Verify 3-SID symmetric stereo panning: S=0 transient layer goes center (0%),
        // while two identical sustained layers pan symmetrically (-70% / +70%) => L/R RMS balanced!
        let mut sust_g = SidGenome::default();
        sust_g.ad = 0x09;
        sust_g.sr = 0xC8;
        set_wt_rows(&mut sust_g, &[(0x21, 0x00)]);
        let mut trans_g = SidGenome::default();
        trans_g.ad = 0x02;
        trans_g.sr = 0x02; // S=0 short transient
        set_wt_rows(&mut trans_g, &[(0x81, 0x00)]);
        let (st_wav, _) = render_cross_sid_mix_stereo(
            &[
                (&sust_g, None, 0.0, 15),
                (&sust_g, None, 0.0, 15),
                (&trans_g, None, 0.0, 15),
            ],
            &sample,
            &renderer,
            false,
        );
        let mut l_sq = 0.0f64;
        let mut r_sq = 0.0f64;
        for lr in st_wav.chunks_exact(2) {
            l_sq += (lr[0] as f64) * (lr[0] as f64);
            r_sq += (lr[1] as f64) * (lr[1] as f64);
        }
        let l_rms = (l_sq / (st_wav.len() / 2) as f64).sqrt();
        let r_rms = (r_sq / (st_wav.len() / 2) as f64).sqrt();
        let ratio = (l_rms / r_rms.max(1e-9)).max(r_rms / l_rms.max(1e-9));
        assert!(ratio < 1.05, "Symmetric 3-SID stereo L/R RMS must match within 5%, got ratio={ratio}");
    }

    #[test]
    fn test_autotune_cuda_stage2a_filter_grid_and_population_parity() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut target_g = SidGenome::default();
        target_g.ad = 0x09;
        target_g.sr = 0x88;
        set_wt_rows(&mut target_g, &[(0x41, 0x00)]);
        let target_f = make_cross_filter(0x90, 0x60, 4);
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.25,
            velocity_dyn: 0.8,
        };
        let (ref_wav, _) = renderer.synthesize_genome_ex(
            &target_g,
            sample.midi_pitch,
            sample.gate_sec as f64,
            sample.velocity_dyn as f64,
            1,
            Some(&target_f),
            true,
            false,
        );
        let ref_feat = compute_audio_features(
            &ref_wav,
            sr,
            sample.midi_pitch,
            Some(sample.gate_sec as f64),
            1.0,
        );

        // 1. Filter grid >= 384 specs exercises CUDA apply_filter_grid_batch_ex in eval_filter_grid_ex
        let mut filters = Vec::with_capacity(384);
        for i in 0..384 {
            let mode = [0x90u8, 0xA0, 0xC0][i % 3];
            let cut = (0x18 + (i % 16) * 12).min(0xE8) as u8;
            let res = ((i / 16) % 8) as u8;
            filters.push(make_cross_filter(mode, cut, res));
        }
        let grid_losses = eval_filter_grid_ex(
            &[sample],
            &[ref_feat.clone()],
            &[target_g],
            &filters,
            1,
            0.0,
            &renderer,
            false,
            0,
        );
        assert_eq!(grid_losses.len(), 384);
        let cpu_check_0 = eval_single_genome_ex(
            &target_g,
            &[sample],
            &[ref_feat.clone()],
            Some(&filters[0]),
            1,
            0.0,
            &renderer,
            false,
        );
        assert!(
            (grid_losses[0] - cpu_check_0).abs() < 1e-4,
            "CUDA filter grid loss mismatch: gpu={} vs cpu={}",
            grid_losses[0],
            cpu_check_0
        );

        // 2. eval_population_cached with 384 unique genomes exercises CUDA render_fused_batch_ex
        let mut pop = Vec::with_capacity(384);
        for i in 0..384 {
            let mut g = target_g;
            g.pt_init = (0x0200 + (i * 4)) as u16;
            pop.push(g);
        }
        let mut cache = HashMap::new();
        let (best_g, best_l) = eval_population_cached(
            &pop,
            &mut cache,
            None,
            &[sample],
            &[ref_feat.clone()],
            Some(&target_f),
            1,
            1,
            0.0,
            &renderer,
            false,
            true,
        );
        assert_eq!(cache.len(), 384);
        let cpu_best = eval_single_genome_ex(
            &best_g,
            &[sample],
            &[ref_feat],
            Some(&target_f),
            1,
            0.0,
            &renderer,
            false,
        );
        assert!(
            (best_l - cpu_best).abs() < 1e-4,
            "CUDA population eval mismatch: gpu={} vs cpu={}",
            best_l,
            cpu_best
        );
    }

    #[test]
    fn test_preferred_filter_grid_140_cuda_batch_and_modes() {
        let grid = build_preferred_filter_grid();
        assert_eq!(grid.len(), 171, "Expected 171-point preferred filter grid");
        assert!(grid.iter().any(|f| f.filt_mode == 0xB0), "Must include LP+BP (0xB0)");
        assert!(grid.iter().any(|f| f.filt_mode == 0xE0), "Must include HP+BP (0xE0)");
        assert!(grid.iter().any(|f| f.filt_env_step > 0), "Must include opening filter sweeps");
        assert!(grid.iter().any(|f| f.filt_res >= 12), "Must include 4-bit high resonance >= 12");

        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut bases = Vec::with_capacity(4);
        for &w in &[0x11u8, 0x21, 0x41, 0x61] {
            let mut g = SidGenome::default();
            g.ad = 0x09;
            g.sr = 0xA8;
            set_wt_rows(&mut g, &[(w, 0x00)]);
            bases.push(g);
        }
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.25,
            velocity_dyn: 0.8,
        };
        let target_f = make_cross_filter(0xB0, 0x3C, 12);
        let (ref_wav, _) = renderer.synthesize_genome_ex(
            &bases[1],
            sample.midi_pitch,
            sample.gate_sec as f64,
            sample.velocity_dyn as f64,
            1,
            Some(&target_f),
            true,
            false,
        );
        let ref_feat = compute_audio_features(
            &ref_wav,
            sr,
            sample.midi_pitch,
            Some(sample.gate_sec as f64),
            1.0,
        );

        assert!(bases.len() * grid.len() >= crate::cuda_backend::cuda_batch_threshold());
        let scored = eval_multi_genome_filter_grid_ex(
            &[sample],
            &[ref_feat.clone()],
            &bases,
            &grid,
            0.0,
            &renderer,
            false,
            0,
        );
        assert_eq!(scored.len(), bases.len() * grid.len());

        let check_pair = scored
            .iter()
            .find(|&&(b, f_i, _)| b == 1 && grid[f_i].filt_mode == 0xB0 && grid[f_i].filt_cutoff == 0x3C && grid[f_i].filt_res == 12)
            .copied()
            .expect("Target (0xB0@0x3C res=12) must be in grid");
        let cpu_check = eval_single_genome_ex(
            &bases[1],
            &[sample],
            &[ref_feat],
            Some(&target_f),
            1,
            0.0,
            &renderer,
            false,
        );
        assert!(
            (check_pair.2 - cpu_check).abs() < 1e-4,
            "Multi-genome CUDA filter grid parity mismatch: gpu={} vs cpu={}",
            check_pair.2,
            cpu_check
        );
    }

    #[test]
    fn test_diff_spec_compass_and_blue_island_targeting() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_dark = SidGenome::default();
        g_dark.ad = 0x09;
        g_dark.sr = 0xB8;
        set_wt_rows(&mut g_dark, &[(0x41, 0x00)]);
        let f_dark = make_cross_filter(0x90, 0x16, 2);

        let mut g_bright = SidGenome::default();
        g_bright.ad = 0x09;
        g_bright.sr = 0xB8;
        set_wt_rows(&mut g_bright, &[(0x21, 0x13)]);
        let f_bright = make_cross_filter(0xA0, 0x70, 6);

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 0.8,
        };
        let (ref_wav, _) = render_cross_sid_mix(
            &[(&g_dark, Some(&f_dark), 0.0, 15), (&g_bright, Some(&f_bright), 0.0, 12)],
            &sample,
            &renderer,
            false,
        );
        let (cand_wav, _) = render_cross_sid_mix(
            &[(&g_dark, Some(&f_dark), 0.0, 15)],
            &sample,
            &renderer,
            false,
        );
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(0.35), 1.0);
        let cand_feat = compute_audio_features(&cand_wav, sr, 60, Some(0.35), 1.0);

        let compass = compute_tonal_diff_compass(&[ref_feat], &[cand_feat], false);
        assert!(
            compass.hf_bias_db < -3.0,
            "Expected negative HF bias when missing +19 BP overtone, got {}",
            compass.hf_bias_db
        );
        assert!(
            compass.blue_island_hz >= 1000.0,
            "Expected blue_island_hz >= 1000 Hz, got {}",
            compass.blue_island_hz
        );
        let seeds = build_blue_island_layer_seeds(&compass, &g_dark, 1);
        assert!(!seeds.is_empty(), "Blue-Island seeds must be non-empty");
        for grp in &seeds {
            assert!(!has_ringmod_or_sync(&grp.genome));
            assert_eq!(grp.role, 4);
        }

        // Verify Cross-SID vibrato synchronization on Chips 1 & 2 (pitched inherits, 0x81 noise does not)
        let mut g_vib = g_dark;
        g_vib.has_vib = 1;
        g_vib.vibdelay = 22;
        g_vib.vib_cmp = 0x86;
        g_vib.vib_shift = 4;
        let lib_vib = build_cross_sid_candidate_library(&g_vib, 1);
        let pitched_synced = lib_vib.iter().any(|grp| {
            is_pitched_tonal_layer(&grp.genome)
                && grp.genome.has_vib == 1
                && grp.genome.vibdelay == 22
                && grp.genome.vib_cmp == 0x86
                && grp.genome.vib_shift == 4
        });
        let noise_unsynced = lib_vib.iter().all(|grp| {
            is_pitched_tonal_layer(&grp.genome) || grp.genome.has_vib == 0
        });
        assert!(pitched_synced, "Pitched Cross-SID candidates should inherit Chip 0 vibrato");
        assert!(noise_unsynced, "Noise Cross-SID candidates must not inherit Chip 0 vibrato");
    }
}
