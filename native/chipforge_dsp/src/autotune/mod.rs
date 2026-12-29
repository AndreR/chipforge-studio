use crate::loss::{
    compute_audio_features, compute_audio_features_with_peak,
    compute_patch_loss_ms, AudioFeatures, RESID_PATCH_FLAG_FAST_F1, RESID_PATCH_FLAG_IS_REF,
    RESID_PATCH_FLAG_PITCH_STATIC, RESID_PATCH_FLAG_SKIP_TICK_FLUX,
};
use crate::resid_fp::EnvelopeGeneratorFp;
use crate::shared_opt::{
    active_filter_opt, hz_to_gt2_cutoff_byte, layer_vol_to_gain,
    mix_fixed_and_layer_vol_with_peak,
};
use crate::sid_model::{
    compute_physical_gatetimers, enforce_nohr_noise_invariant, genome_patch_flags,
    genome_uses_pulse, is_nohr_lfsr_safe, sanitize_pulsetable, with_silent_delay,
    FastGt2SidRenderer, FilterSpec, SidGenome, PAL_FPS, SID_ATT_MS_TBL, SID_RATE_PERIODS,
};
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use std::cell::Cell;
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::f32::consts::PI;
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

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
pub const SUBSTAGE_SAME_CHIP: u8 = 11;

const MAX_WORKER_SUBPROGRESS_SLOTS: usize = 64;
const MAX_WORKER_TOP_LOSSES: usize = 8;
static WORKER_SUBPROGRESS: [AtomicU64; MAX_WORKER_SUBPROGRESS_SLOTS] =
    [const { AtomicU64::new(0) }; MAX_WORKER_SUBPROGRESS_SLOTS];
static WORKER_STEP_TEMP: [AtomicU64; MAX_WORKER_SUBPROGRESS_SLOTS] =
    [const { AtomicU64::new(0) }; MAX_WORKER_SUBPROGRESS_SLOTS];
static WORKER_TOP_LOSSES: [[AtomicU32; MAX_WORKER_TOP_LOSSES]; MAX_WORKER_SUBPROGRESS_SLOTS] =
    [const { [const { AtomicU32::new(0) }; MAX_WORKER_TOP_LOSSES] }; MAX_WORKER_SUBPROGRESS_SLOTS];

thread_local! {
    static CURRENT_WORKER_SLOT: Cell<i32> = const { Cell::new(-1) };
}

#[inline]
pub fn set_worker_slot(slot: i32) {
    CURRENT_WORKER_SLOT.with(|c| {
        let prev = c.get();
        if prev >= 0 && (prev as usize) < MAX_WORKER_SUBPROGRESS_SLOTS && prev != slot {
            WORKER_SUBPROGRESS[prev as usize].store(0, Ordering::Relaxed);
            WORKER_STEP_TEMP[prev as usize].store(0, Ordering::Relaxed);
        }
        if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
            WORKER_SUBPROGRESS[slot as usize].store(0, Ordering::Relaxed);
            WORKER_STEP_TEMP[slot as usize].store(0, Ordering::Relaxed);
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
        if !matches!(
            sub_stage,
            SUBSTAGE_FUNNEL_S1
                | SUBSTAGE_FUNNEL_S2
                | SUBSTAGE_FUNNEL_S3
                | SUBSTAGE_CROSS_2V
                | SUBSTAGE_CROSS_3V
        ) {
            WORKER_STEP_TEMP[slot as usize].store(0, Ordering::Release);
        }
    }
}

#[inline]
pub fn get_worker_detail(slot: i32, out_losses: &mut [f32]) -> (u64, usize) {
    if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
        let idx = slot as usize;
        let packed = WORKER_STEP_TEMP[idx].load(Ordering::Acquire);
        let cnt = ((packed >> 48) as usize).min(MAX_WORKER_TOP_LOSSES).min(out_losses.len());
        for i in 0..cnt {
            out_losses[i] = f32::from_bits(WORKER_TOP_LOSSES[idx][i].load(Ordering::Relaxed));
        }
        (packed, cnt)
    } else {
        (0, 0)
    }
}

#[inline]
pub(crate) fn report_worker_detail(
    step: usize,
    total_steps: usize,
    temp: f64,
    top_losses: &[f32],
) {
    let slot = CURRENT_WORKER_SLOT.with(|c| c.get());
    if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
        let idx = slot as usize;
        let cnt = top_losses.len().min(MAX_WORKER_TOP_LOSSES);
        for i in 0..cnt {
            WORKER_TOP_LOSSES[idx][i].store(top_losses[i].to_bits(), Ordering::Relaxed);
        }
        let s16 = step.min(u16::MAX as usize) as u64;
        let t16 = total_steps.min(u16::MAX as usize) as u64;
        let temp_milli = (temp.clamp(0.0, 65.535) * 1000.0).round() as u64;
        let packed = s16 | (t16 << 16) | (temp_milli << 32) | ((cnt as u64) << 48);
        WORKER_STEP_TEMP[idx].store(packed, Ordering::Release);
    }
}

#[inline]
pub(crate) fn clear_worker_detail() {
    let slot = CURRENT_WORKER_SLOT.with(|c| c.get());
    if slot >= 0 && (slot as usize) < MAX_WORKER_SUBPROGRESS_SLOTS {
        WORKER_STEP_TEMP[slot as usize].store(0, Ordering::Release);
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

/// Generic branch re-anchoring across top distinct candidates (or fallback to best candidate).
#[inline]
pub(crate) fn select_reanchor_candidate<T: Clone, K: PartialEq, F: Fn(&T) -> K>(
    cur: &T,
    best_loss: f32,
    best_val: &T,
    top_branches: &[(f32, T)],
    reanchor_idx: usize,
    key_fn: F,
) -> Option<(f32, T)> {
    let cur_key = key_fn(cur);
    let mut sorted: Vec<(f32, T)> = top_branches.to_vec();
    sorted.sort_by(|a, b| a.0.total_cmp(&b.0));
    let distinct: Vec<(f32, T)> = sorted
        .into_iter()
        .filter(|(_, item)| key_fn(item) != cur_key)
        .take(4)
        .collect();
    if !distinct.is_empty() {
        Some(distinct[reanchor_idx % distinct.len()].clone())
    } else if key_fn(best_val) != cur_key {
        Some((best_loss, best_val.clone()))
    } else {
        None
    }
}

/// Selects up to the worst 20% of active restarts that are clearly behind the best
/// restart (relatively `> best * 1.15` and absolutely `> best + 0.025`) and stagnant
/// (`no_improve >= recent_improve_grace`). Never shrinks below 3 active restarts.
#[inline]
pub(crate) fn select_funnel_laggards(
    active_losses: &[(usize, f32, usize)],
    recent_improve_grace: usize,
) -> (Vec<usize>, Vec<usize>) {
    if active_losses.len() <= 3 {
        let mut sorted = active_losses.to_vec();
        sorted.sort_by(|a, b| a.1.total_cmp(&b.1).then_with(|| a.0.cmp(&b.0)));
        let donors = sorted.iter().take(2).map(|x| x.0).collect();
        return (donors, Vec::new());
    }
    let mut sorted = active_losses.to_vec();
    sorted.sort_by(|a, b| a.1.total_cmp(&b.1).then_with(|| a.0.cmp(&b.0)));
    let best_loss = sorted[0].1;
    let donors: Vec<usize> = sorted.iter().take(2).map(|x| x.0).collect();
    let max_kick = (sorted.len() / 5).max(1).min(sorted.len().saturating_sub(3));
    let mut laggards = Vec::with_capacity(max_kick);
    for &(idx, loss, no_imp) in sorted.iter().rev().take(max_kick) {
        let clearly_behind = !loss.is_finite()
            || (best_loss.is_finite() && loss > best_loss * 1.15 && (loss - best_loss) > 0.025);
        if clearly_behind && no_imp >= recent_improve_grace {
            laggards.push(idx);
        }
    }
    (donors, laggards)
}

#[inline]
pub(crate) fn sa_patience_params(steps_per_restart: usize) -> (usize, usize, usize) {
    let plateau_patience = (steps_per_restart / 2).max(10);
    // Allow hot exploration + initial cooling (down to T=0.50) before sig_patience can stop restarts.
    let explore_steps = (steps_per_restart / 2).max(8);
    let sig_patience = ((steps_per_restart * 25) / 100).max(10);
    (plateau_patience, explore_steps, sig_patience)
}

#[inline]
pub(crate) fn funnel_checkpoints(total_steps: usize) -> ([usize; 3], usize) {
    let cp_steps = [
        ((total_steps * 30) / 100).max(1),
        ((total_steps * 50) / 100).max(2),
        ((total_steps * 70) / 100).max(3),
    ];
    let recent_improve_grace = (total_steps / 20).max(3);
    (cp_steps, recent_improve_grace)
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NoteSample {
    pub midi_pitch: i32,
    pub gate_sec: f32,
    pub velocity_dyn: f32,
}

static GPU_LOSS_DISPATCH_COUNT: AtomicU64 = AtomicU64::new(0);
static GPU_STFT_DISPATCH_COUNT: AtomicU64 = AtomicU64::new(0);
static GPU_ANALYTIC_DISPATCH_COUNT: AtomicU64 = AtomicU64::new(0);
static GPU_SHARED_DISPATCH_COUNT: AtomicU64 = AtomicU64::new(0);

#[inline]
fn cuda_trace_enabled() -> bool {
    static ENABLED: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ENABLED.get_or_init(|| {
        std::env::var_os("CHIPFORGE_CUDA_TRACE")
            .is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("true"))
    })
}

std::thread_local! {
    static CROSS_SID_TRACE_TAG: std::cell::Cell<&'static str> = const { std::cell::Cell::new("") };
}

pub(super) struct CrossSidTraceScope(Option<&'static str>);

impl CrossSidTraceScope {
    #[inline]
    pub(super) fn enter(tag: &'static str) -> Self {
        if !cuda_trace_enabled() {
            return Self(None);
        }
        let prev = CROSS_SID_TRACE_TAG.with(|c| c.replace(tag));
        Self(Some(prev))
    }
}

impl Drop for CrossSidTraceScope {
    #[inline]
    fn drop(&mut self) {
        if let Some(prev) = self.0 {
            CROSS_SID_TRACE_TAG.with(|c| c.set(prev));
        }
    }
}

#[inline]
pub(super) fn current_cross_sid_trace_tag() -> &'static str {
    CROSS_SID_TRACE_TAG.with(|c| c.get())
}

#[inline]
fn trace_gpu_dispatch(counter: &AtomicU64, label: &str, items: usize, min_nf: usize, max_nf: usize) {
    let n = counter.fetch_add(1, Ordering::Relaxed) + 1;
    if cuda_trace_enabled() {
        let tag = current_cross_sid_trace_tag();
        if tag.is_empty() {
            eprintln!(
                "[CUDA_TRACE] {} #{} items={} nf={}..{}",
                label, n, items, min_nf, max_nf
            );
        } else {
            eprintln!(
                "[CUDA_TRACE] {}@{} #{} items={} nf={}..{}",
                label, tag, n, items, min_nf, max_nf
            );
        }
    }
}

#[inline]
pub(crate) fn uniform_exact_total_sec(samples: &[NoteSample], ref_feats: &[AudioFeatures]) -> Option<f64> {
    let mut max_gate = 0.0f64;
    let mut max_ref_dur = 0.0f64;
    let mut any_valid = false;
    for (i, s) in samples.iter().enumerate() {
        max_gate = max_gate.max(s.gate_sec as f64);
        if let Some(rf) = ref_feats.get(i) {
            if rf.n_frames > 1 {
                any_valid = true;
                let ref_dur = ((rf.n_frames + 1) as f64) / crate::sid_model::PAL_FPS;
                if ref_dur > max_ref_dur {
                    max_ref_dur = ref_dur;
                }
            }
        }
    }
    if !any_valid || max_gate <= 0.0 {
        return None;
    }
    let max_total = max_gate + 0.45;
    if max_ref_dur < max_gate + 0.41 {
        Some(max_ref_dur.clamp(max_gate + 0.12, max_total))
    } else {
        None
    }
}

#[inline]
fn compute_pitch_divergence(ref_feats: &[AudioFeatures]) -> f32 {
    if ref_feats.len() < 2 {
        return 0.0;
    }
    let mut max_div = 0.0f32;
    for i in 0..ref_feats.len() {
        for j in (i + 1)..ref_feats.len() {
            let a = &ref_feats[i];
            let b = &ref_feats[j];
            let erb_mad: f32 = (0..24)
                .map(|k| (a.sust_erb[k] - b.sust_erb[k]).abs())
                .sum::<f32>()
                / 24.0;
            let r_len = a.rms.len().min(b.rms.len());
            let rms_mad: f32 = if r_len > 0 {
                a.rms[..r_len]
                    .iter()
                    .zip(b.rms[..r_len].iter())
                    .map(|(x, y)| (x - y).abs())
                    .sum::<f32>()
                    / (r_len as f32)
            } else {
                0.0
            };
            let vib_diff = (a.sust_vib_cents - b.sust_vib_cents).abs() / 20.0;
            max_div = max_div.max(erb_mad.max(rms_mad).max(vib_diff));
        }
    }
    max_div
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
    pub enable_greenfield: u8,
    pub use_neural_seeds: u8,
    /// Optional early-stop target loss (`<= 0.0` = disabled).
    pub target_loss: f32,
    /// When non-zero, skip `generate_coarse_sweep_candidates_ex` and initialize from `seeds_slice`.
    pub skip_coarse_sweep: u8,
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
            enable_greenfield: 1,
            use_neural_seeds: 1,
            target_loss: 0.0,
            skip_coarse_sweep: 0,
        }
    }
}

#[inline]
pub(crate) fn ms_u8(multispeed: i32) -> u8 {
    multispeed.clamp(1, 255) as u8
}

#[inline]
pub(super) fn gate_batch_fast_f1(
    fast_f1: bool,
    genomes: &[SidGenome],
    ref_feats: &[AudioFeatures],
) -> bool {
    fast_f1
        && !ref_feats.iter().any(|rf| rf.sust_vib_cents >= 4.0)
        && !genomes.iter().any(|g| g.has_vib != 0)
}

#[inline]
fn candidate_patch_flags(
    g: &SidGenome,
    f: Option<&FilterSpec>,
    ref_f: &AudioFeatures,
    fast_f1: bool,
) -> u32 {
    let g_flags = genome_patch_flags(g, f);
    let mut flags = 0u32;
    if (g_flags & 1) != 0 {
        flags |= RESID_PATCH_FLAG_PITCH_STATIC;
    }
    if (g_flags & 2) != 0 && ref_f.tick_spec_flux <= 0.08 {
        flags |= RESID_PATCH_FLAG_SKIP_TICK_FLUX;
    }
    if fast_f1 && ref_f.sust_vib_cents < 4.0 && g.has_vib == 0 {
        flags |= RESID_PATCH_FLAG_FAST_F1;
    }
    flags
}

#[derive(Hash, Eq, PartialEq, Clone)]
struct FilterCacheKey {
    filt_mode: u8,
    filt_cutoff: u8,
    filt_res: u8,
    filt_voice_mask: u8,
    filt_env_start: u8,
    filt_env_ticks: u8,
    filt_env_step: i8,
    filt_env_delta: i8,
    filt_lfo_ticks: u8,
    filt_lfo_speed: u8,
    filt_stage2_delay: u8,
    filt_stage2_mode: u8,
    filt_stage2_cutoff: u8,
    filt_stage2_res_mask: u8,
    ft_len: u8,
    ft_loop: i8,
    ft_l: [u8; 16],
    ft_r: [u8; 16],
}

#[inline]
fn filter_cache_key(f: &FilterSpec) -> Option<FilterCacheKey> {
    if f.filt_enabled == 0 {
        return None;
    }
    let ft_len = (f.ft_len as usize).min(16);
    let mut ft_l = [0u8; 16];
    let mut ft_r = [0u8; 16];
    ft_l[..ft_len].copy_from_slice(&f.ft_l[..ft_len]);
    ft_r[..ft_len].copy_from_slice(&f.ft_r[..ft_len]);
    Some(FilterCacheKey {
        filt_mode: f.filt_mode,
        filt_cutoff: f.filt_cutoff,
        filt_res: f.filt_res,
        filt_voice_mask: f.filt_voice_mask,
        filt_env_start: f.filt_env_start,
        filt_env_ticks: f.filt_env_ticks,
        filt_env_step: f.filt_env_step,
        filt_env_delta: f.filt_env_delta,
        filt_lfo_ticks: f.filt_lfo_ticks,
        filt_lfo_speed: f.filt_lfo_speed,
        filt_stage2_delay: f.filt_stage2_delay,
        filt_stage2_mode: f.filt_stage2_mode,
        filt_stage2_cutoff: f.filt_stage2_cutoff,
        filt_stage2_res_mask: f.filt_stage2_res_mask,
        ft_len: f.ft_len,
        ft_loop: f.ft_loop,
        ft_l,
        ft_r,
    })
}

#[derive(Hash, Eq, PartialEq, Clone)]
struct GenomeFilterCacheKey {
    g: GenomeCacheKey,
    pt_len: u8,
    pt_loop: i8,
    pt_l: [u8; 16],
    pt_r: [u8; 16],
    f: Option<FilterCacheKey>,
}

#[inline]
fn genome_filter_cache_key(
    g: &SidGenome,
    f: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
) -> GenomeFilterCacheKey {
    let pt_len = (g.pt_len as usize).min(16);
    let mut pt_l = [0u8; 16];
    let mut pt_r = [0u8; 16];
    pt_l[..pt_len].copy_from_slice(&g.pt_l[..pt_len]);
    pt_r[..pt_len].copy_from_slice(&g.pt_r[..pt_len]);
    GenomeFilterCacheKey {
        g: genome_cache_key(g, voices_mode, multispeed),
        pt_len: g.pt_len,
        pt_loop: g.pt_loop,
        pt_l,
        pt_r,
        f: f.and_then(filter_cache_key),
    }
}

#[derive(Hash, Eq, PartialEq, Clone)]
struct GenomeCacheKey {
    voices_mode: i32,
    multispeed: i32,
    ad: u8,
    sr: u8,
    gatetimer: u8,
    firstwave: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 16],
    wt_note: [u8; 16],
    pt_key: Option<(u16, u8, i8, u8, u8, u8, i8, [u8; 16], [u8; 16])>,
    vib_key: (u8, u8, u8),
    ring_mod_ratio_q: u32,
    mod_ratio_end_q: u32,
    mod_sweep_ticks: u8,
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
        let pt_len = (g.pt_len as usize).min(16);
        let mut pt_l = [0u8; 16];
        let mut pt_r = [0u8; 16];
        pt_l[..pt_len].copy_from_slice(&g.pt_l[..pt_len]);
        pt_r[..pt_len].copy_from_slice(&g.pt_r[..pt_len]);
        Some((
            g.pt_init & 0x0FFF,
            g.pt_att_ticks,
            g.pt_att_delta,
            g.pt_lfo_ticks,
            g.pt_lfo_speed,
            pt_len as u8,
            g.pt_loop,
            pt_l,
            pt_r,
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
    let mod_ratio_end_q = if uses_rm && g.mod_ratio_end.is_finite() {
        (g.mod_ratio_end.clamp(0.0, 32.0) * 1000.0).round() as u32
    } else {
        0
    };
    let mod_sweep_ticks = if uses_rm { g.mod_sweep_ticks } else { 0 };
    GenomeCacheKey {
        voices_mode,
        multispeed,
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
        mod_ratio_end_q,
        mod_sweep_ticks,
    }
}


mod eval;
mod seeds;
mod search_1v;
mod variants;
mod cross_sid;
mod greenfield_2v;
mod same_chip;
#[cfg(test)]
mod tests;

#[allow(unused_imports)]
use eval::*;
#[allow(unused_imports)]
use seeds::*;
#[allow(unused_imports)]
use search_1v::*;
#[allow(unused_imports)]
use variants::*;
#[allow(unused_imports)]
use cross_sid::*;
#[allow(unused_imports)]
use same_chip::*;

#[allow(unused_imports)]
pub(crate) use cross_sid::layer_pitch_in_gt2_range;
#[allow(unused_imports)]
pub use eval::{
    eval_single_genome, eval_single_genome_ex, render_cross_sid_mix, render_cross_sid_mix_exact,
    render_cross_sid_mix_stereo, render_cross_sid_mix_with_peak,
};
#[allow(unused_imports)]
pub(crate) use eval::{eval_single_genome_ms_ex, eval_single_genome_ms_ex_with_fine_am, eval_genome_filter_pairs_ms_ex, eval_cross_sid_layers_ms_ex, eval_cross_sid_tiers_batch_ms_ex, eval_cross_matrix_buckets_ms_ex};
#[allow(unused_imports)]
pub use seeds::{generate_coarse_sweep_candidates_ex, trim_preroll_silence, generate_analytical_seeds, mutate_genome, generate_random_genome, mutate_genome_ex};
#[allow(unused_imports)]
pub use search_1v::{optimize_instrument_sa, optimize_instrument_sa_ex, optimize_instrument_sa_top_k, focused_48k_coord_polish, compute_2note_boundary_stats, refine_legato_retrigger};
#[allow(unused_imports)]
pub(crate) use search_1v::{
    SaSearchOutput, coordinate_descent_polish_ex, optimize_instrument_multi_seed_pairs_ex,
    optimize_instrument_multi_seed_pairs_with_48k_polish,
    optimize_instrument_sa_multi_seed_ex, optimize_instrument_sa_multi_seed_with_48k_polish,
    optimize_instrument_sa_with_48k_polish,
};
#[allow(unused_imports)]
pub use variants::{eval_filter_grid_parallel, eval_filter_grid_ex, InstrumentVariantsResult, polish_ringmod_seeds_ex, refine_instrument_variants_ex};
#[allow(unused_imports)]
pub(crate) use variants::{
    build_preferred_filter_grid, refine_filtered_1v_ex, refine_filtered_1v_with_48k_polish,
    refine_instrument_variants_with_48k_polish,
};
pub(super) fn effective_adsr(g: &SidGenome) -> (u8, u8) {
    crate::loss::resolve_effective_sustained_adsr(g, None)
}

pub(crate) fn prepare_half_rate_refs(
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    sample_rate: u32,
) -> (u32, Vec<AudioFeatures>) {
    let half_sr = (sample_rate / 2).max(8000);
    let mut ref_feats_half: Vec<AudioFeatures> = Vec::with_capacity(samp_slice.len());
    for (i, &(w_full, eff_g)) in trimmed_refs.iter().enumerate() {
        let w_half = crate::resid_fp::downsample_2x_butterworth(w_full, sample_rate);
        ref_feats_half.push(compute_audio_features(
            &w_half,
            half_sr,
            samp_slice[i].midi_pitch,
            Some(eff_g),
            1.0,
        ));
    }
    (half_sr, ref_feats_half)
}

#[allow(unused_imports)]
pub use cross_sid::{
    CrossSidVariantsResult, refine_cross_sid_mod_variants_ex,
    refine_cross_sid_variants_with_buckets_ex,
};
#[allow(unused_imports)]
pub(crate) use cross_sid::refine_cross_sid_variants_with_buckets_and_48k_polish;
#[allow(unused_imports)]
pub use same_chip::{optimize_melodic_same_chip_ex};
#[allow(unused_imports)]
pub use greenfield_2v::{
    DiscoverHit, DiscoverMultiHit, discover_score_batch, discover_drum_score_batch,
    discover_greenfield_2v3v_batch, pack_erb_sig444,
};
