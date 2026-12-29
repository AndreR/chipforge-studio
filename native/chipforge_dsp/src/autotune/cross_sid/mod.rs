use super::eval::{
    build_gpu_note_job_with_filter, eval_layer_against_fixed, make_cross_filter,
    render_cross_sid_mix_exact_with_peak, render_layer_wavs_with_peak, scale_layer_wavs,
    strip_ringmod_sync_bits, sum_two_weighted_layer_wavs, try_eval_cross_sid_mix_batches_cuda,
};
use super::seeds::{clamp_cmd_setsr_invariant, set_wt_rows_with_loop};
use super::variants::compute_tonal_diff_compass;
use super::*;

mod seeds;
mod screen;
mod polish;
mod joint_sa;

pub(super) use seeds::{build_blue_island_layer_seeds, build_cross_sid_candidate_library};
use seeds::{
    build_analytical_2band_seed, build_analytical_3band_seed,
    build_sf2_inharmonic_peak_seeds, make_clean_cross_genome_synced,
};
use screen::{
    screen_and_polish_cross_sid_layer, try_screen_cross_sid_anchors_stft,
    CrossSidEvalEnv, CrossSidFixedAnchor,
};
use polish::{
    polish_cross_sid_layer, polish_joint_layers_vol_cutoff_res, CrossSidLayerPolishCfg,
};
use joint_sa::{joint_multi_chip_sa, joint_multi_chip_sa_lockstep_cuda};

pub(super) type FixedLayerSum = (Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32);
pub(super) type FixedLayerOverride<'a> = (usize, &'a [Vec<f32>], &'a [f32], &'a [f32]);
pub(super) type CrossSidPolishGroup<'a> =
    (&'a [Vec<f32>], &'a [f32], &'a [f32], f32, &'a SidGenome, Option<(u8, u8, u8)>);
pub(super) type AnchorScreenSpec =
    (SidGenome, FilterSpec, f32, Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32);
pub(crate) type CrossSid3vSeedTuple =
    (SidGenome, FilterSpec, SidGenome, FilterSpec, SidGenome, FilterSpec, u8, u8);
use super::eval::CrossSidLayerTuple;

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


#[derive(Clone)]
pub(super) struct CrossSidCandGroup {
    pub(super) genome: SidGenome,
    pub(super) detune_cents: f32,
    pub(super) role: u8,
    pub(super) filters: Vec<FilterSpec>,
    pub(super) cand_vols: &'static [u8],
}

#[derive(Clone, Copy)]
pub(super) struct CrossSidLayerSpec {
    pub(super) genome: SidGenome,
    pub(super) filter: FilterSpec,
    pub(super) detune_cents: f32,
    pub(super) vol: u8,
}


#[allow(clippy::too_many_arguments)]
pub(super) fn eval_joint_layers_slice(
    layer_wavs: &[Vec<Vec<f32>>],
    layer_peaks: &[Vec<f32>],
    layer_raw_peaks: &[Vec<f32>],
    layers: &[CrossSidLayerSpec],
    override_idx: Option<FixedLayerOverride<'_>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    sr: u32,
    multispeed: i32,
    brightness: f32,
) -> f32 {
    let k_len = layers.len();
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
        let mut max_layer_scaled_peak = 0.0f32;
        for k in 0..k_len {
            let (wk, pk, rk) = match override_idx {
                Some((ok, ow, op, orp)) if ok == k => (&ow[s_idx], op[s_idx], orp[s_idx]),
                _ => (&layer_wavs[k][s_idx], layer_peaks[k][s_idx], layer_raw_peaks[k][s_idx]),
            };
            min_len = min_len.min(wk.len());
            if pk > ep_max {
                ep_max = pk;
            }
            let g_k = layer_vol_to_gain(layers[k].vol) * inv_gain;
            if rk > 1.0 {
                max_layer_scaled_peak = max_layer_scaled_peak.max(rk * g_k);
            }
        }
        if min_len == usize::MAX {
            min_len = 0;
        }
        let mut mix = vec![0.0f32; min_len];
        for k in 0..k_len {
            let g_k = layer_vol_to_gain(layers[k].vol) * inv_gain;
            let wk: &[f32] = match override_idx {
                Some((ok, ow, _, _)) if ok == k => &ow[s_idx],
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
        let raw_peak = peak.max(max_layer_scaled_peak);
        if peak > 1.0 {
            let inv_p = 1.0 / peak;
            for v in &mut mix {
                *v *= inv_p;
            }
        }
        cand_feats.push(compute_audio_features_with_peak(
            &mix,
            sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
            Some(raw_peak),
            RESID_PATCH_FLAG_IS_REF,
        ));
    }
    compute_patch_loss_ms(
        ref_feats,
        &cand_feats,
        &layers[0].genome,
        dyns,
        brightness,
        ms_u8(multispeed),
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_joint_layers_with_cache<const K: usize>(
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    layer_raw_peaks: &[Vec<f32>; K],
    layers: &[CrossSidLayerSpec; K],
    override_idx: Option<FixedLayerOverride<'_>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    sr: u32,
    multispeed: i32,
    brightness: f32,
) -> f32 {
    eval_joint_layers_slice(
        layer_wavs.as_slice(),
        layer_peaks.as_slice(),
        layer_raw_peaks.as_slice(),
        layers.as_slice(),
        override_idx,
        samples,
        ref_feats,
        dyns,
        sr,
        multispeed,
        brightness,
    )
}

#[inline]
fn sample_pitch_bounds(samples: &[NoteSample]) -> (i32, i32) {
    let mut min_p = i32::MAX;
    let mut max_p = i32::MIN;
    for s in samples {
        let p = s.midi_pitch;
        if p < min_p {
            min_p = p;
        }
        if p > max_p {
            max_p = p;
        }
    }
    if min_p <= max_p {
        (min_p, max_p)
    } else {
        (24, 96)
    }
}

#[inline]
fn max_wt_rel_semis(genome: &SidGenome) -> i32 {
    let n = (genome.wt_len as usize).min(16);
    let mut max_st = 0i32;
    for i in 0..n {
        let wb = genome.wt_wave[i];
        let nb = genome.wt_note[i];
        if wb < 0xF0 && nb < 0x80 {
            max_st = max_st.max(nb as i32);
        }
    }
    max_st
}

#[inline]
pub(crate) fn layer_pitch_in_gt2_range(
    min_pitch: i32,
    max_pitch: i32,
    detune_cents: f32,
    genome: &SidGenome,
) -> bool {
    let base_semis = (detune_cents / 100.0).round() as i32;
    let wt_max = max_wt_rel_semis(genome);
    (min_pitch + base_semis) >= 12 && (max_pitch + base_semis + wt_max) <= 107
}


pub(super) fn build_fixed_sums_for_layers<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    layer_raw_peaks: &[Vec<f32>; K],
    n_s: usize,
) -> [FixedLayerSum; K] {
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
        let mut fixed_raw_peaks = vec![0.0f32; n_s];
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
                let rj = layer_raw_peaks[j][i];
                if rj > 1.0 {
                    fixed_raw_peaks[i] = fixed_raw_peaks[i].max(rj * gj);
                }
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }
        (fixed_sum, fixed_peaks, fixed_raw_peaks, fixed_gain)
    })
}

#[inline]
fn cross_layers_cache_key<const K: usize>(layers: &[CrossSidLayerSpec; K]) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64;
    let mix = |h: &mut u64, b: u8| {
        *h ^= b as u64;
        *h = h.wrapping_mul(0x0100_0000_01B3);
    };
    let mix_slice = |h: &mut u64, bytes: &[u8]| {
        for &b in bytes {
            mix(h, b);
        }
    };
    for l in layers {
        let g = &l.genome;
        let f = &l.filter;
        let wn = (g.wt_len as usize).min(16);
        let pn = (g.pt_len as usize).min(16);
        let fn_ = (f.ft_len as usize).min(16);
        let detune_q = (l.detune_cents * 10.0).round() as i32;
        let rm_q = (g.ring_mod_ratio * 1000.0).round() as i32;
        let rm_end_q = (g.mod_ratio_end * 1000.0).round() as i32;
        mix_slice(
            &mut h,
            &[
                g.ad,
                g.sr,
                g.gatetimer,
                g.firstwave,
                g.wt_len,
                g.wt_loop as u8,
                (g.pt_init & 0xFF) as u8,
                (g.pt_init >> 8) as u8,
                g.pt_len,
                g.pt_loop as u8,
                g.pt_att_ticks,
                (g.pt_att_delta as i32 & 0xFF) as u8,
                ((g.pt_att_delta as i32 >> 8) & 0xFF) as u8,
                g.pt_lfo_ticks,
                (g.pt_lfo_speed as i32 & 0xFF) as u8,
                ((g.pt_lfo_speed as i32 >> 8) & 0xFF) as u8,
                g.mod_sweep_ticks,
                g.has_vib,
                g.vibdelay,
                g.vib_cmp,
                g.vib_shift,
                f.filt_enabled,
                f.filt_mode,
                f.filt_cutoff,
                f.filt_res,
                f.filt_voice_mask,
                f.ft_len,
                f.ft_loop as u8,
                f.filt_env_start,
                f.filt_env_ticks,
                f.filt_env_step as u8,
                f.filt_env_delta as u8,
                f.filt_lfo_ticks,
                f.filt_lfo_speed,
                f.filt_stage2_delay,
                f.filt_stage2_mode,
                f.filt_stage2_cutoff,
                f.filt_stage2_res_mask,
                l.vol,
            ],
        );
        mix_slice(&mut h, &detune_q.to_le_bytes());
        mix_slice(&mut h, &rm_q.to_le_bytes());
        mix_slice(&mut h, &rm_end_q.to_le_bytes());
        for i in 0..wn {
            mix(&mut h, g.wt_wave[i]);
            mix(&mut h, g.wt_note[i]);
        }
        for i in 0..pn {
            mix(&mut h, g.pt_l[i]);
            mix(&mut h, g.pt_r[i]);
        }
        for i in 0..fn_ {
            mix(&mut h, f.ft_l[i]);
            mix(&mut h, f.ft_r[i]);
        }
    }
    h
}

#[inline]
fn record_top_cross_layers<const K: usize>(
    top: &mut Vec<(f32, [CrossSidLayerSpec; K])>,
    loss: f32,
    layers: [CrossSidLayerSpec; K],
    max_k: usize,
) {
    if !loss.is_finite() {
        return;
    }
    let key = cross_layers_cache_key(&layers);
    if let Some(pos) = top.iter().position(|(_, l)| cross_layers_cache_key(l) == key) {
        if loss < top[pos].0 {
            top[pos] = (loss, layers);
        }
    } else if top.len() < max_k {
        top.push((loss, layers));
    } else if let Some((w_i, w_l)) = top
        .iter()
        .enumerate()
        .max_by(|a, b| a.1 .0.total_cmp(&b.1 .0))
        .map(|(i, x)| (i, x.0))
    {
        if loss < w_l {
            top[w_i] = (loss, layers);
        }
    }
}

#[inline]
pub(super) fn cross_sid_seed_hash(base_g1: &SidGenome, samples: &[NoteSample], tag: u64) -> u64 {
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

pub(super) fn render_mix_feats<const K: usize>(
    layers: &[CrossSidLayerSpec; K],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Vec<AudioFeatures> {
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    samples
        .iter()
        .map(|s| {
            let mut layer_refs: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> =
                Vec::with_capacity(K);
            for l in layers {
                layer_refs.push((&l.genome, active_filter_opt(&l.filter), l.detune_cents, l.vol));
            }
            let (wav, ep, raw_peak) =
                render_cross_sid_mix_exact_with_peak(&layer_refs, s, renderer, aa_decim, exact_sec);
            compute_audio_features_with_peak(
                &wav,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep,
                Some(raw_peak),
                RESID_PATCH_FLAG_IS_REF,
            )
        })
        .collect()
}

#[allow(clippy::too_many_arguments)]
pub fn refine_cross_sid_variants_with_buckets_ex(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    extra_1v_seeds: &[(SidGenome, FilterSpec)],
    extra_2v_seeds: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, u8)],
    extra_3v_seeds: &[CrossSid3vSeedTuple],
) -> CrossSidVariantsResult {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);

    if samples.is_empty() || ref_feats.len() != samples.len() {
        let base_f1_opt = active_filter_opt(base_f1);
        let base_1v_loss = eval_single_genome_ms_ex(
            base_g1,
            samples,
            ref_feats,
            base_f1_opt,
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        return CrossSidVariantsResult {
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
    }

    // Render baseline Layer 1 PCM ONCE (0.0 cents anchor pitch, vol = 15) and derive both
    // `feats_1v` and `base_1v_loss` directly without redundant re-renders.
    let (y1_base, ep1_base, rp1_base) =
        render_layer_wavs_with_peak(base_g1, base_f1, 0.0, samples, ref_feats, renderer, aa_decim);
    let base_f1_opt = active_filter_opt(base_f1);
    let feats_1v: Vec<AudioFeatures> = samples
        .iter()
        .enumerate()
        .map(|(i, s)| {
            let pflags = candidate_patch_flags(base_g1, base_f1_opt, &ref_feats[i], false);
            compute_audio_features_with_peak(
                &y1_base[i],
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep1_base[i],
                Some(rp1_base[i]),
                pflags,
            )
        })
        .collect();
    let sample_dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_1v_loss = compute_patch_loss_ms(
        ref_feats,
        &feats_1v,
        base_g1,
        &sample_dyns,
        brightness,
        ms_u8(multispeed),
    );
    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let canonical_1v_loss = if final_aa && !aa_decim {
        eval_single_genome_ms_ex(
            base_g1,
            samples,
            ref_feats,
            base_f1_opt,
            1,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        )
    } else {
        base_1v_loss
    };

    let mut res = CrossSidVariantsResult {
        cross_2v_loss: canonical_1v_loss,
        cross_2v_genomes: [*base_g1, SidGenome::default()],
        cross_2v_filters: [*base_f1, FilterSpec::default()],
        cross_2v_detune_cents: [0.0, 0.0],
        cross_2v_layer_vol: [15, 15],
        cross_3v_loss: canonical_1v_loss,
        cross_3v_genomes: [*base_g1, SidGenome::default(), SidGenome::default()],
        cross_3v_filters: [*base_f1, FilterSpec::default(), FilterSpec::default()],
        cross_3v_detune_cents: [0.0, 0.0, 0.0],
        cross_3v_layer_vol: [15, 15, 15],
        ..CrossSidVariantsResult::default()
    };

    let (fixed_1_base, peaks_1_base, raw_peaks_1_base, gain_1_base) =
        scale_layer_wavs(&y1_base, &ep1_base, &rp1_base, 15);
    let library = build_cross_sid_candidate_library(base_g1, multispeed);

    // Compass-guided Blue-Island seeds + signal-driven SF2 peak extraction targeting 1-SID's spectral deficit
    let compass_1v = compute_tonal_diff_compass(ref_feats, &feats_1v, renderer.is_6581);
    let blue_2v_seeds = build_blue_island_layer_seeds(&compass_1v, base_g1, multispeed);
    let sf2_peak_2v_seeds = build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &feats_1v,
        base_g1,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    );
    let mut lib_2v = library.clone();
    lib_2v.extend(blue_2v_seeds.iter().cloned());
    lib_2v.extend(sf2_peak_2v_seeds.iter().cloned());

    // --- Stage A: Layer 2 Residual Screening (fixed = y1 * g(15)) + Multi-Anchor (shared STFT bank!) ---
    report_subprogress(SUBSTAGE_CROSS_2V, 5, 1, 1, base_1v_loss);
    let mut ranked_anchors: Vec<AnchorScreenSpec> = Vec::new();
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
        let mut alt_anchors: Vec<(SidGenome, FilterSpec, f32)> = Vec::new();
        for &ns in &note_shifts {
            for &aw in &alt_waves {
                if aw == base_w0 && ns == 0 && base_g1.wt_len <= 1 {
                    continue;
                }
                let mut alt_g1 = *base_g1;
                let (eff_ad, eff_sr) = effective_adsr(base_g1);
                alt_g1.ad = eff_ad;
                alt_g1.sr = eff_sr;
                alt_g1.wt_len = 1;
                alt_g1.wt_loop = -1;
                alt_g1.wt_wave = [0; 16];
                alt_g1.wt_note = [0; 16];
                alt_g1.wt_wave[0] = aw;
                alt_g1.wt_note[0] = ns.min(0x5F);
                if aw == 0x17 {
                    alt_g1.ring_mod_ratio = if base_g1.ring_mod_ratio > 0.35 {
                        base_g1.ring_mod_ratio
                    } else {
                        1.498
                    };
                }
                enforce_nohr_noise_invariant(&mut alt_g1, multispeed);
                alt_anchors.push((alt_g1, FilterSpec::default(), 0.0));
            }
            if oct_shift == 0 {
                break;
            }
        }
        // Also seed clean low/sub-fundamental Triangle anchors directly from the SF2's dominant
        // spectral peaks (e.g. bell hum / sub-octave energy far below nominal MIDI pitch).
        let zero_feats: Vec<AudioFeatures> = ref_feats
            .iter()
            .map(|rf| {
                let mut z = rf.clone();
                z.sust_fine_spec = [0.0; 48];
                z
            })
            .collect();
        let sf2_pure_peaks = build_sf2_inharmonic_peak_seeds(
            samples,
            ref_feats,
            &zero_feats,
            base_g1,
            multispeed,
            renderer.sr,
            renderer.is_6581,
        );
        let mut sub_added = 0usize;
        let (eff_ad, _) = effective_adsr(base_g1);
        for cg in sf2_pure_peaks {
            if cg.detune_cents <= -600.0 && cg.genome.wt_wave[0] == 0x11 && cg.genome.ad == eff_ad {
                for f_sub in cg.filters.into_iter().take(2) {
                    alt_anchors.push((cg.genome, f_sub, cg.detune_cents));
                }
                sub_added += 1;
                if sub_added >= 2 {
                    break;
                }
            }
        }
        if !alt_anchors.is_empty() {
            for (alt_g1, alt_f1, alt_d1) in alt_anchors {
                let (y1_alt, ep1_alt, rp1_alt) =
                    render_layer_wavs_with_peak(&alt_g1, &alt_f1, alt_d1, samples, ref_feats, renderer, aa_decim);
                let (fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) =
                    scale_layer_wavs(&y1_alt, &ep1_alt, &rp1_alt, 15);
                ranked_anchors.push((alt_g1, alt_f1, alt_d1, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt));
            }
        }
    }

    let mut stage_a_anchors = Vec::with_capacity(1 + ranked_anchors.len());
    stage_a_anchors.push((
        fixed_1_base.as_slice(),
        peaks_1_base.as_slice(),
        raw_peaks_1_base.as_slice(),
        gain_1_base,
        base_g1,
        lib_2v.len(),
        Some((SUBSTAGE_CROSS_2V, 6, 13)),
    ));
    for (alt_g1, _, _, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) in &ranked_anchors {
        stage_a_anchors.push((
            fixed_1_alt.as_slice(),
            peaks_1_alt.as_slice(),
            raw_peaks_1_alt.as_slice(),
            *gain_1_alt,
            alt_g1,
            lib_2v.len(),
            None,
        ));
    }

    let stage_a_results: Vec<(f32, SidGenome, FilterSpec, f32, u8)> =
        if let Some(stft_res) = try_screen_cross_sid_anchors_stft(
            &lib_2v,
            &stage_a_anchors,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        ) {
            stft_res
        } else {
            let eval_env = CrossSidEvalEnv {
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
            };
            let mut v = Vec::with_capacity(stage_a_anchors.len());
            let base_anchor = CrossSidFixedAnchor {
                fixed_sum_wavs: &fixed_1_base,
                fixed_peaks: &peaks_1_base,
                fixed_raw_peaks: &raw_peaks_1_base,
                fixed_gain_sum: gain_1_base,
            };
            v.push(screen_and_polish_cross_sid_layer(
                &lib_2v,
                &base_anchor,
                base_g1,
                &eval_env,
                Some((SUBSTAGE_CROSS_2V, 6, 13)),
            ));
            for (alt_g1, _, _, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) in &ranked_anchors {
                let alt_anchor = CrossSidFixedAnchor {
                    fixed_sum_wavs: fixed_1_alt,
                    fixed_peaks: peaks_1_alt,
                    fixed_raw_peaks: raw_peaks_1_alt,
                    fixed_gain_sum: *gain_1_alt,
                };
                v.push(screen_and_polish_cross_sid_layer(
                    &lib_2v,
                    &alt_anchor,
                    alt_g1,
                    &eval_env,
                    None,
                ));
            }
            v
        };

    let (mut best_a_loss, mut g2_2v_a, mut f2_2v_a, mut d2_2v_a, mut v2_2v_a) = stage_a_results[0];
    let mut best_anchor_g1 = *base_g1;
    let mut best_anchor_f1 = *base_f1;
    let mut best_anchor_d1 = 0.0f32;
    for (idx, &(alt_loss, ag2, af2, ad2, av2)) in stage_a_results.iter().skip(1).enumerate() {
        if alt_loss < best_a_loss {
            best_a_loss = alt_loss;
            best_anchor_g1 = ranked_anchors[idx].0;
            best_anchor_f1 = ranked_anchors[idx].1;
            best_anchor_d1 = ranked_anchors[idx].2;
            g2_2v_a = ag2;
            f2_2v_a = af2;
            d2_2v_a = ad2;
            v2_2v_a = av2;
        }
    }
    if opts.enable_greenfield != 0 {
        if let Some((gf_loss, gf_g1, gf_f1, gf_g2, gf_f2, gf_v2)) =
            super::greenfield_2v::try_greenfield_cross2v_pairs_ex(
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                best_a_loss,
                extra_1v_seeds,
            )
        {
            best_a_loss = gf_loss;
            best_anchor_g1 = gf_g1;
            best_anchor_f1 = gf_f1;
            best_anchor_d1 = 0.0;
            g2_2v_a = gf_g2;
            f2_2v_a = gf_f2;
            d2_2v_a = 0.0;
            v2_2v_a = gf_v2;
        }
    }
    let take_2v = (opts.restarts as usize).max(6);
    for &(eg1, ef1, eg2, ef2, ev2) in extra_2v_seeds.iter().take(take_2v) {
        let f1_opt = active_filter_opt(&ef1);
        let f2_opt = active_filter_opt(&ef2);
        let l = eval_cross_sid_layers_ms_ex(
            &[(&eg1, f1_opt, 0.0, 15), (&eg2, f2_opt, 0.0, ev2.clamp(1, 15))],
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            false,
        );
        if l < best_a_loss {
            best_a_loss = l;
            best_anchor_g1 = eg1;
            best_anchor_f1 = ef1;
            best_anchor_d1 = 0.0;
            g2_2v_a = eg2;
            f2_2v_a = ef2;
            d2_2v_a = 0.0;
            v2_2v_a = ev2.clamp(1, 15);
        }
    }
    report_subprogress(SUBSTAGE_CROSS_2V, 15, 1, 1, best_a_loss.min(base_1v_loss));

    // --- Stage B: Alternating Block-Coordinate Polish for Greedy 2-SID Seed ---
    let (y2_stage_a, ep2_stage_a, rp2_stage_a) =
        render_layer_wavs_with_peak(&g2_2v_a, &f2_2v_a, d2_2v_a, samples, ref_feats, renderer, aa_decim);
    let (fixed_2_a, peaks_2_a, raw_peaks_2_a, gain_2_a) =
        scale_layer_wavs(&y2_stage_a, &ep2_stage_a, &rp2_stage_a, v2_2v_a);
    let init_b1_loss = eval_layer_against_fixed(
        &best_anchor_g1,
        &best_anchor_f1,
        best_anchor_d1,
        15,
        &fixed_2_a,
        &peaks_2_a,
        &raw_peaks_2_a,
        gain_2_a,
        None,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        false,
    );
    let eval_env = CrossSidEvalEnv {
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    };
    let anchor_b1 = CrossSidFixedAnchor {
        fixed_sum_wavs: &fixed_2_a,
        fixed_peaks: &peaks_2_a,
        fixed_raw_peaks: &raw_peaks_2_a,
        fixed_gain_sum: gain_2_a,
    };
    let (loss_b1, g1_2v_g, f1_2v_g, d1_2v_g, v1_2v_g) = polish_cross_sid_layer(
        CrossSidLayerPolishCfg {
            init_g: best_anchor_g1,
            init_f: best_anchor_f1,
            init_detune: best_anchor_d1,
            init_vol: 15,
            init_l: init_b1_loss,
            allow_ringmod_sync: true,
            allow_detune: false,
        },
        &anchor_b1,
        None,
        &eval_env,
    );

    let (y1_2v_g, ep1_2v_g, rp1_2v_g) =
        render_layer_wavs_with_peak(&g1_2v_g, &f1_2v_g, d1_2v_g, samples, ref_feats, renderer, aa_decim);
    let (fixed_1_b, peaks_1_b, raw_peaks_1_b, gain_1_b) =
        scale_layer_wavs(&y1_2v_g, &ep1_2v_g, &rp1_2v_g, v1_2v_g);
    let anchor_b2 = CrossSidFixedAnchor {
        fixed_sum_wavs: &fixed_1_b,
        fixed_peaks: &peaks_1_b,
        fixed_raw_peaks: &raw_peaks_1_b,
        fixed_gain_sum: gain_1_b,
    };
    let (greedy_2v_loss, mut g2_2v_g, f2_2v_g, d2_2v_g, v2_2v_g) = polish_cross_sid_layer(
        CrossSidLayerPolishCfg {
            init_g: g2_2v_a,
            init_f: f2_2v_a,
            init_detune: d2_2v_a,
            init_vol: v2_2v_a,
            init_l: loss_b1,
            allow_ringmod_sync: false,
            allow_detune: true,
        },
        &anchor_b2,
        Some(&g1_2v_g),
        &eval_env,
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
        use_par,
    );
    report_subprogress(SUBSTAGE_CROSS_2V, 18, 1, 1, greedy_2v_loss.min(_spec_2v_loss));

    // --- Cross-SID v3: Joint 2-Chip SA from both Greedy & Analytical 2-Band seeds ---
    let sa2_seed_g = cross_sid_seed_hash(base_g1, samples, 0x2A01);
    let sa2_seed_s = cross_sid_seed_hash(base_g1, samples, 0x2B02);
    let use_cuda_joint = !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|c| c.has_cross_sid_mix_gpu());
    let sa2_steps = ((opts.restarts as usize) * 24).max(72);
    let (sa2_g_res, sa2_s_res) = if use_cuda_joint {
        let mut res2 = joint_multi_chip_sa_lockstep_cuda(
            &[(greedy_2v, sa2_seed_g), (spec_2v, sa2_seed_s)],
            sa2_steps,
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
                    sa2_steps,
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
                    sa2_steps,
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
                sa2_steps,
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
                sa2_steps,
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
        SUBSTAGE_CROSS_2V,
    );
    let eval_2v_canon = |layers: &[CrossSidLayerSpec; 2]| -> f32 {
        let l_args = [
            (&layers[0].genome, active_filter_opt(&layers[0].filter), layers[0].detune_cents, layers[0].vol),
            (&layers[1].genome, active_filter_opt(&layers[1].filter), layers[1].detune_cents, layers[1].vol),
        ];
        eval_cross_sid_layers_ms_ex(&l_args, samples, ref_feats, multispeed, brightness, renderer, final_aa)
    };
    let (mut final_2v, loss_2v) = if final_aa && !aa_decim {
        let l_g = eval_2v_canon(&greedy_2v);
        let l_p = eval_2v_canon(&pol2_layers);
        if l_g <= l_p { (greedy_2v, l_g) } else { (pol2_layers, l_p) }
    } else if greedy_2v_loss < pol2_loss {
        (greedy_2v, greedy_2v_loss)
    } else {
        (pol2_layers, pol2_loss)
    };
    strip_ringmod_sync_bits(&mut final_2v[1].genome);
    let loss_2v_final = if final_2v[1].genome != pol2_layers[1].genome && final_2v[1].genome != greedy_2v[1].genome {
        eval_2v_canon(&final_2v)
    } else {
        loss_2v
    };
    let (g1_2v, f1_2v, d1_2v, v1_2v) = (
        final_2v[0].genome,
        final_2v[0].filter,
        final_2v[0].detune_cents,
        final_2v[0].vol,
    );
    let (g2_2v, f2_2v, d2_2v, v2_2v) = (
        final_2v[1].genome,
        final_2v[1].filter,
        final_2v[1].detune_cents,
        final_2v[1].vol,
    );

    if loss_2v_final.is_finite() && loss_2v_final < canonical_1v_loss {
        res.has_cross_2v = 1;
        res.cross_2v_loss = loss_2v_final;
        res.cross_2v_genomes = [g1_2v, g2_2v];
        res.cross_2v_filters = [f1_2v, f2_2v];
        res.cross_2v_detune_cents = [d1_2v, d2_2v];
        res.cross_2v_layer_vol = [v1_2v, v2_2v];
    }

    if opts.target_loss > 0.0 && loss_2v_final.is_finite() && loss_2v_final <= opts.target_loss {
        return res;
    }

    // --- Stage C: Multi-Seed Layer 3 Screening + Compass Blue-Island Targeting + Joint 3-Chip SA ---
    report_subprogress(SUBSTAGE_CROSS_3V, 5, 1, 1, loss_2v_final.min(canonical_1v_loss));
    let feats_2v_post = render_mix_feats(&final_2v, samples, ref_feats, renderer, aa_decim);
    let compass_2v = compute_tonal_diff_compass(ref_feats, &feats_2v_post, renderer.is_6581);
    let blue_3v_seeds = build_blue_island_layer_seeds(&compass_2v, &g1_2v, multispeed);
    let sf2_peak_3v_seeds = build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &feats_2v_post,
        &g1_2v,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    );
    let mut lib_3v = library.clone();
    lib_3v.extend(blue_3v_seeds.iter().cloned());
    lib_3v.extend(sf2_peak_3v_seeds.iter().cloned());

    let prep_2v_fixed = |base_2v: [CrossSidLayerSpec; 2]| {
        let [l1_2, l2_2] = base_2v;
        let (y1_2, ep1_2, rp1_2) =
            render_layer_wavs_with_peak(&l1_2.genome, &l1_2.filter, l1_2.detune_cents, samples, ref_feats, renderer, aa_decim);
        let (y2_2, ep2_2, rp2_2) =
            render_layer_wavs_with_peak(&l2_2.genome, &l2_2.filter, l2_2.detune_cents, samples, ref_feats, renderer, aa_decim);
        let (fixed_12, peaks_12, raw_peaks_12, gain_12) =
            sum_two_weighted_layer_wavs(&y1_2, &ep1_2, &rp1_2, l1_2.vol, &y2_2, &ep2_2, &rp2_2, l2_2.vol);
        (y2_2, ep2_2, rp2_2, fixed_12, peaks_12, raw_peaks_12, gain_12)
    };

    let finish_greedy_3v_seed = |base_2v: [CrossSidLayerSpec; 2],
                                 y2_2: &[Vec<f32>],
                                 ep2_2: &[f32],
                                 rp2_2: &[f32],
                                 g3_3v_g: SidGenome,
                                 f3_3v_g: FilterSpec,
                                 d3_3v_g: f32,
                                 v3_3v_g: u8|
     -> (f32, [CrossSidLayerSpec; 3]) {
        let [l1_2, l2_2] = base_2v;
        let (y3_c, ep3_c, rp3_c) =
            render_layer_wavs_with_peak(&g3_3v_g, &f3_3v_g, d3_3v_g, samples, ref_feats, renderer, aa_decim);
        let (fixed_23, peaks_23, raw_peaks_23, gain_23) =
            sum_two_weighted_layer_wavs(y2_2, ep2_2, rp2_2, l2_2.vol, &y3_c, &ep3_c, &rp3_c, v3_3v_g);
        let init_c1_loss = eval_layer_against_fixed(
            &l1_2.genome,
            &l1_2.filter,
            l1_2.detune_cents,
            l1_2.vol,
            &fixed_23,
            &peaks_23,
            &raw_peaks_23,
            gain_23,
            None,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        let anchor_c1 = CrossSidFixedAnchor {
            fixed_sum_wavs: &fixed_23,
            fixed_peaks: &peaks_23,
            fixed_raw_peaks: &raw_peaks_23,
            fixed_gain_sum: gain_23,
        };
        let (loss_c1, g1_3v_g, f1_3v_g, d1_3v_g, v1_3v_g) = polish_cross_sid_layer(
            CrossSidLayerPolishCfg {
                init_g: l1_2.genome,
                init_f: l1_2.filter,
                init_detune: l1_2.detune_cents,
                init_vol: l1_2.vol,
                init_l: init_c1_loss,
                allow_ringmod_sync: true,
                allow_detune: false,
            },
            &anchor_c1,
            None,
            &eval_env,
        );

        let (y1_3v_g, ep1_3v_g, rp1_3v_g) =
            render_layer_wavs_with_peak(&g1_3v_g, &f1_3v_g, d1_3v_g, samples, ref_feats, renderer, aa_decim);
        let (fixed_13, peaks_13, raw_peaks_13, gain_13) =
            sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, &rp1_3v_g, v1_3v_g, &y3_c, &ep3_c, &rp3_c, v3_3v_g);
        let anchor_c2 = CrossSidFixedAnchor {
            fixed_sum_wavs: &fixed_13,
            fixed_peaks: &peaks_13,
            fixed_raw_peaks: &raw_peaks_13,
            fixed_gain_sum: gain_13,
        };
        let (loss_c2, mut g2_3v_g, f2_3v_g, d2_3v_g, v2_3v_g) = polish_cross_sid_layer(
            CrossSidLayerPolishCfg {
                init_g: l2_2.genome,
                init_f: l2_2.filter,
                init_detune: l2_2.detune_cents,
                init_vol: l2_2.vol,
                init_l: loss_c1,
                allow_ringmod_sync: false,
                allow_detune: true,
            },
            &anchor_c2,
            Some(&g1_3v_g),
            &eval_env,
        );
        strip_ringmod_sync_bits(&mut g2_3v_g);

        let (g3_loss, pg3, pf3, pd3, pv3) = if init_c1_loss - loss_c2 > 0.005 {
            let (y2_3v_g, ep2_3v_g, rp2_3v_g) =
                render_layer_wavs_with_peak(&g2_3v_g, &f2_3v_g, d2_3v_g, samples, ref_feats, renderer, aa_decim);
            let (fixed_12, peaks_12, raw_peaks_12, gain_12) =
                sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, &rp1_3v_g, v1_3v_g, &y2_3v_g, &ep2_3v_g, &rp2_3v_g, v2_3v_g);
            let anchor_c3 = CrossSidFixedAnchor {
                fixed_sum_wavs: &fixed_12,
                fixed_peaks: &peaks_12,
                fixed_raw_peaks: &raw_peaks_12,
                fixed_gain_sum: gain_12,
            };
            polish_cross_sid_layer(
                CrossSidLayerPolishCfg {
                    init_g: g3_3v_g,
                    init_f: f3_3v_g,
                    init_detune: d3_3v_g,
                    init_vol: v3_3v_g,
                    init_l: loss_c2,
                    allow_ringmod_sync: false,
                    allow_detune: true,
                },
                &anchor_c3,
                Some(&g1_3v_g),
                &eval_env,
            )
        } else {
            (loss_c2, g3_3v_g, f3_3v_g, d3_3v_g, v3_3v_g)
        };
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

    let (y2_post, ep2_post, rp2_post, fixed_12_post, peaks_12_post, raw_peaks_12_post, gain_12_post) =
        prep_2v_fixed(final_2v);
    let pre_2v_opt = if two_v_differs { Some(prep_2v_fixed(greedy_2v)) } else { None };

    let mut stage_c_anchors = Vec::with_capacity(2);
    stage_c_anchors.push((
        fixed_12_post.as_slice(),
        peaks_12_post.as_slice(),
        raw_peaks_12_post.as_slice(),
        gain_12_post,
        &final_2v[0].genome,
        lib_3v.len(),
        Some((SUBSTAGE_CROSS_3V, 6, 11)),
    ));
    if let Some((_, _, _, ref f12, ref p12, ref rp12, g12)) = pre_2v_opt {
        stage_c_anchors.push((
            f12.as_slice(),
            p12.as_slice(),
            rp12.as_slice(),
            g12,
            &greedy_2v[0].genome,
            lib_3v.len(),
            Some((SUBSTAGE_CROSS_3V, 12, 15)),
        ));
    }

    let stage_c_screened: Vec<(f32, SidGenome, FilterSpec, f32, u8)> =
        if let Some(stft_res) = try_screen_cross_sid_anchors_stft(
            &lib_3v,
            &stage_c_anchors,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        ) {
            stft_res
        } else {
            let mut v = Vec::with_capacity(stage_c_anchors.len());
            let post_anchor = CrossSidFixedAnchor {
                fixed_sum_wavs: &fixed_12_post,
                fixed_peaks: &peaks_12_post,
                fixed_raw_peaks: &raw_peaks_12_post,
                fixed_gain_sum: gain_12_post,
            };
            v.push(screen_and_polish_cross_sid_layer(
                &lib_3v,
                &post_anchor,
                &final_2v[0].genome,
                &eval_env,
                Some((SUBSTAGE_CROSS_3V, 6, 11)),
            ));
            if let Some((_, _, _, ref f12, ref p12, ref rp12, g12)) = pre_2v_opt {
                let pre_anchor = CrossSidFixedAnchor {
                    fixed_sum_wavs: f12,
                    fixed_peaks: p12,
                    fixed_raw_peaks: rp12,
                    fixed_gain_sum: g12,
                };
                v.push(screen_and_polish_cross_sid_layer(
                    &lib_3v,
                    &pre_anchor,
                    &greedy_2v[0].genome,
                    &eval_env,
                    Some((SUBSTAGE_CROSS_3V, 12, 15)),
                ));
            }
            v
        };

    let (_, g3_post, f3_post, d3_post, v3_post) = stage_c_screened[0];
    let (greedy_post_loss, greedy_post_3v) = finish_greedy_3v_seed(
        final_2v,
        &y2_post,
        &ep2_post,
        &rp2_post,
        g3_post,
        f3_post,
        d3_post,
        v3_post,
    );
    let mut greedy_best_loss = greedy_post_loss;
    let mut greedy_best_3v = greedy_post_3v;

    let mut stage_c_seeds: Vec<([CrossSidLayerSpec; 3], u64)> = vec![
        (greedy_post_3v, cross_sid_seed_hash(base_g1, samples, 0x3A01)),
    ];
    if let (true, Some((ref y2_pre, ref ep2_pre, ref rp2_pre, _, _, _, _))) = (two_v_differs, pre_2v_opt) {
        let (_, g3_pre, f3_pre, d3_pre, v3_pre) = stage_c_screened[1];
        let (greedy_pre_loss, greedy_pre_3v) =
            finish_greedy_3v_seed(greedy_2v, y2_pre, ep2_pre, rp2_pre, g3_pre, f3_pre, d3_pre, v3_pre);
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
        use_par,
    );
    report_subprogress(SUBSTAGE_CROSS_3V, 18, 1, 1, greedy_best_loss.min(_spec_3v_loss));
    stage_c_seeds.push((spec_3v, cross_sid_seed_hash(base_g1, samples, 0x3B02)));
    if opts.enable_greenfield != 0 {
        let gf_3v_seeds = super::greenfield_2v::build_greenfield_cross3v_beam_seeds_ex(
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            extra_1v_seeds,
        );
        for (gf_idx, gf_seed) in gf_3v_seeds.into_iter().enumerate() {
            stage_c_seeds.push((
                gf_seed,
                cross_sid_seed_hash(base_g1, samples, 0x3D10 + gf_idx as u64),
            ));
        }
    }
    let take_3v = (opts.restarts as usize / 2).max(4);
    for (m_idx, &(eg1, ef1, eg2, ef2, eg3, ef3, ev2, ev3)) in extra_3v_seeds.iter().take(take_3v).enumerate() {
        stage_c_seeds.push((
            [
                CrossSidLayerSpec {
                    genome: eg1,
                    filter: ef1,
                    detune_cents: 0.0,
                    vol: 15,
                },
                CrossSidLayerSpec {
                    genome: eg2,
                    filter: ef2,
                    detune_cents: 0.0,
                    vol: ev2.clamp(1, 15),
                },
                CrossSidLayerSpec {
                    genome: eg3,
                    filter: ef3,
                    detune_cents: 0.0,
                    vol: ev3.clamp(1, 15),
                },
            ],
            cross_sid_seed_hash(base_g1, samples, 0x3E10 + m_idx as u64),
        ));
    }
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
    let sa3_steps = ((opts.restarts as usize) * 32).max(96);
    let sa3_results: Vec<(f32, [CrossSidLayerSpec; 3])> = if use_cuda_joint {
        joint_multi_chip_sa_lockstep_cuda(
            &stage_c_seeds,
            sa3_steps,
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
                    sa3_steps,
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
                    sa3_steps,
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
        SUBSTAGE_CROSS_3V,
    );
    let eval_3v_canon = |layers: &[CrossSidLayerSpec; 3]| -> f32 {
        let l_args = [
            (&layers[0].genome, active_filter_opt(&layers[0].filter), layers[0].detune_cents, layers[0].vol),
            (&layers[1].genome, active_filter_opt(&layers[1].filter), layers[1].detune_cents, layers[1].vol),
            (&layers[2].genome, active_filter_opt(&layers[2].filter), layers[2].detune_cents, layers[2].vol),
        ];
        eval_cross_sid_layers_ms_ex(&l_args, samples, ref_feats, multispeed, brightness, renderer, final_aa)
    };
    let (mut final_3v, loss_3v) = if final_aa && !aa_decim {
        let l_g = eval_3v_canon(&greedy_best_3v);
        let l_p = eval_3v_canon(&pol3_layers);
        if l_g <= l_p { (greedy_best_3v, l_g) } else { (pol3_layers, l_p) }
    } else if greedy_best_loss < pol3_loss {
        (greedy_best_3v, greedy_best_loss)
    } else {
        (pol3_layers, pol3_loss)
    };
    let orig_l2 = final_3v[1].genome;
    let orig_l3 = final_3v[2].genome;
    strip_ringmod_sync_bits(&mut final_3v[1].genome);
    strip_ringmod_sync_bits(&mut final_3v[2].genome);
    let loss_3v_final = if final_3v[1].genome != orig_l2 || final_3v[2].genome != orig_l3 {
        eval_3v_canon(&final_3v)
    } else {
        loss_3v
    };
    let [l1_f, l2_f, l3_f] = final_3v;

    if loss_3v_final.is_finite() && loss_3v_final < loss_2v_final.min(canonical_1v_loss) {
        res.has_cross_3v = 1;
        res.cross_3v_loss = loss_3v_final;
        res.cross_3v_genomes = [l1_f.genome, l2_f.genome, l3_f.genome];
        res.cross_3v_filters = [l1_f.filter, l2_f.filter, l3_f.filter];
        res.cross_3v_detune_cents = [l1_f.detune_cents, l2_f.detune_cents, l3_f.detune_cents];
        res.cross_3v_layer_vol = [l1_f.vol, l2_f.vol, l3_f.vol];
    }

    res
}

#[cfg(test)]
mod cache_key_tests {
    use super::*;

    #[test]
    fn cross_layers_cache_key_distinguishes_row2_wt_and_pt_rows() {
        let mut g1 = SidGenome {
            wt_len: 3,
            wt_loop: -1,
            ..Default::default()
        };
        g1.wt_wave[..3].copy_from_slice(&[0x41, 0x02, 0x11]);
        g1.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x0C]);
        let mut g2 = g1;
        g2.wt_wave[2] = 0x21;

        let l1 = [CrossSidLayerSpec {
            genome: g1,
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        }];
        let l2 = [CrossSidLayerSpec {
            genome: g2,
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        }];
        assert_ne!(cross_layers_cache_key(&l1), cross_layers_cache_key(&l2));

        let mut g3 = g1;
        g3.pt_len = 2;
        g3.pt_l[..2].copy_from_slice(&[0x82, 0x02]);
        g3.pt_r[..2].copy_from_slice(&[0x00, 0x20]);
        let l3 = [CrossSidLayerSpec {
            genome: g3,
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        }];
        assert_ne!(cross_layers_cache_key(&l1), cross_layers_cache_key(&l3));
    }
}

/// Optimizes `CrossSid4v` (2 SIDs, Layer 0 = RingMod/Sync 2V + Layer 1 = 1V with independent
/// filter and `$D418` volume) and `CrossSid6v` (3 SIDs, adding Layer 2 = 1V).
#[allow(clippy::too_many_arguments)]
pub fn refine_cross_sid_mod_variants_ex(
    cross: &CrossSidVariantsResult,
    base_1v_loss: f32,
    rm_2v_g: &SidGenome,
    rm_2v_f: &FilterSpec,
    rm_2v_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> CrossSidVariantsResult {
    let mut out = CrossSidVariantsResult::default();
    if samples.is_empty()
        || samples.len() != ref_feats.len()
        || !super::variants::genome_has_mod_bits(rm_2v_g)
    {
        return out;
    }

    let ms = multispeed.max(0);
    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let dry_f = FilterSpec::default();
    let base_pt = if rm_2v_g.pt_init != 0 { rm_2v_g.pt_init } else { 0x0580 };

    let eval_layers = |layers: &[CrossSidLayerSpec]| -> f32 {
        let l_args: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> = layers
            .iter()
            .map(|l| (&l.genome, active_filter_opt(&l.filter), l.detune_cents, l.vol))
            .collect();
        eval_cross_sid_layers_ms_ex(
            &l_args,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            final_aa,
        )
    };

    let make_clean_layer = |w: u8, wt_n: u8, ad: u8, sr_b: u8, det: f32, f: FilterSpec| -> CrossSidLayerSpec {
        let mut g = make_clean_cross_genome_synced(ad, sr_b, rm_2v_g.gatetimer, base_pt, w, wt_n, ms, rm_2v_g);
        strip_ringmod_sync_bits(&mut g);
        CrossSidLayerSpec {
            genome: g,
            filter: f,
            detune_cents: det,
            vol: 15,
        }
    };

    let mut cand_pool: Vec<CrossSidLayerSpec> = Vec::with_capacity(14);
    let mut push_cand = |mut spec: CrossSidLayerSpec| {
        strip_ringmod_sync_bits(&mut spec.genome);
        if !cand_pool.iter().any(|c| {
            c.genome == spec.genome
                && c.filter == spec.filter
                && (c.detune_cents - spec.detune_cents).abs() < 1e-3
        }) {
            cand_pool.push(spec);
        }
    };

    if cross.has_cross_2v != 0 {
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_2v_genomes[1],
            filter: cross.cross_2v_filters[1],
            detune_cents: cross.cross_2v_detune_cents[1],
            vol: cross.cross_2v_layer_vol[1].max(1),
        });
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_2v_genomes[0],
            filter: cross.cross_2v_filters[0],
            detune_cents: cross.cross_2v_detune_cents[0],
            vol: cross.cross_2v_layer_vol[0].max(1),
        });
    }
    if cross.has_cross_3v != 0 {
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_3v_genomes[1],
            filter: cross.cross_3v_filters[1],
            detune_cents: cross.cross_3v_detune_cents[1],
            vol: cross.cross_3v_layer_vol[1].max(1),
        });
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_3v_genomes[2],
            filter: cross.cross_3v_filters[2],
            detune_cents: cross.cross_3v_detune_cents[2],
            vol: cross.cross_3v_layer_vol[2].max(1),
        });
    }

    let (eff_ad, eff_sr) = effective_adsr(rm_2v_g);
    let lp_warm = make_cross_filter(0x90, 0x48, 2);
    let (min_mod_p, max_mod_p) = sample_pitch_bounds(samples);
    let mut push_checked = |spec: CrossSidLayerSpec| {
        if layer_pitch_in_gt2_range(min_mod_p, max_mod_p, spec.detune_cents, &spec.genome) {
            push_cand(spec);
        }
    };
    // Clean low/fundamental & sub-octave anchors (bounded to GT2 playable MIDI [12..107]) + harmonic/noise accents
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, 0.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -1200.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -2400.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -3600.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -4800.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x0C, eff_ad, eff_sr, 0.0, dry_f));
    push_checked(make_clean_layer(0x41, 0x00, eff_ad, eff_sr, 0.0, lp_warm));
    push_checked(make_clean_layer(0x41, 0x00, eff_ad, eff_sr, -1200.0, lp_warm));
    push_cand(make_clean_layer(0x81, 0x80 | 58, 0x03, 0x03, 0.0, dry_f));

    // Also include signal-driven SF2 peak / sub-fundamental seeds relative to rm_2v_g's output
    let rm_feats: Vec<AudioFeatures> = samples
        .iter()
        .map(|s| {
            let (mix, ep, raw_peak) = eval::render_cross_sid_mix_with_peak(
                &[(rm_2v_g, active_filter_opt(rm_2v_f), 0.0, 15)],
                s,
                renderer,
                final_aa,
            );
            compute_audio_features_with_peak(
                &mix,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep,
                Some(raw_peak),
                RESID_PATCH_FLAG_IS_REF,
            )
        })
        .collect();
    for cg in build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &rm_feats,
        rm_2v_g,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    ) {
        if let Some(f0) = cg.filters.first().copied() {
            push_cand(CrossSidLayerSpec {
                genome: cg.genome,
                filter: f0,
                detune_cents: cg.detune_cents,
                vol: 15,
            });
        }
    }

    let rm_l0 = CrossSidLayerSpec {
        genome: *rm_2v_g,
        filter: *rm_2v_f,
        detune_cents: 0.0,
        vol: 15,
    };

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let use_par = should_use_rayon(opts.max_inner_threads);
    let has_cs_cuda = crate::cuda_backend::global_cuda_engine()
        .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());

    let build_layer_jobs = |layer_list: &[CrossSidLayerSpec]| -> Vec<crate::cuda_backend::GpuNoteJob> {
        let mut jobs = Vec::with_capacity(layer_list.len() * samples.len());
        for l in layer_list {
            let f_opt = active_filter_opt(&l.filter);
            for s in samples {
                let vf = renderer.build_voice_frames_ex(
                    &l.genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    l.detune_cents,
                );
                jobs.push(build_gpu_note_job_with_filter(&vf, &l.genome, f_opt, renderer, true, s.midi_pitch));
            }
        }
        jobs
    };

    // Keep exact CPU parity on the top-3 GPU candidates (immune to 1-ULP ties or ringmod drift).
    let verify_top3_4v = |losses: &[f32], pairs: &[[CrossSidLayerSpec; 2]]| -> Option<(f32, [CrossSidLayerSpec; 2])> {
        let mut idxs: Vec<usize> = (0..losses.len()).filter(|&i| losses[i].is_finite()).collect();
        idxs.sort_by(|&a, &b| losses[a].total_cmp(&losses[b]));
        let mut best: Option<(f32, [CrossSidLayerSpec; 2])> = None;
        for idx in idxs.into_iter().take(3) {
            let pair = pairs[idx];
            let lv = eval_layers(&pair);
            if lv.is_finite() && best.as_ref().is_none_or(|b| lv < b.0) {
                best = Some((lv, pair));
            }
        }
        best
    };

    // --- 1. CrossSid4v (2 SIDs: RingMod/Sync 2V + 1V with independent filter & $D418 volume) ---
    let mut best_4v: Option<(f32, [CrossSidLayerSpec; 2])> = None;
    let v_pairs_4v = [(15u8, 15u8), (10, 15), (6, 15), (15, 10), (15, 6)];
    let mut ran_4v_gpu = false;
    if has_cs_cuda && !cand_pool.is_empty() {
        let (rm_wavs, rm_peaks, rm_raws) = render_layer_wavs_with_peak(
            &rm_l0.genome, &rm_l0.filter, rm_l0.detune_cents, samples, ref_feats, renderer, final_aa,
        );
        let v0_levels = [15u8, 10u8, 6u8];
        let fg_owned: Vec<FixedLayerSum> = v0_levels
            .iter()
            .map(|&v0| scale_layer_wavs(&rm_wavs, &rm_peaks, &rm_raws, v0))
            .collect();
        let fg_refs: Vec<super::eval::FixedLayerAudioGroup<'_>> = fg_owned
            .iter()
            .map(|t| (t.0.as_slice(), t.1.as_slice(), t.2.as_slice(), t.3))
            .collect();
        let layer_jobs = build_layer_jobs(&cand_pool);
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> =
            Vec::with_capacity(cand_pool.len() * v_pairs_4v.len());
        let mut pairs_4v: Vec<[CrossSidLayerSpec; 2]> =
            Vec::with_capacity(cand_pool.len() * v_pairs_4v.len());
        for (ci, c1) in cand_pool.iter().enumerate() {
            for &(v0, v1) in &v_pairs_4v {
                let fg_idx = match v0 { 15 => 0, 10 => 1, _ => 2 };
                let mut l0 = rm_l0;
                let mut l1 = *c1;
                l0.vol = v0;
                l1.vol = v1;
                mix_cands.push((ci, fg_idx, v1, &rm_l0.genome));
                pairs_4v.push([l0, l1]);
            }
        }
        let _ts = CrossSidTraceScope::enter("cs46_4v_sweep");
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
            &layer_jobs, &fg_refs, &mix_cands, samples, ref_feats, &dyns,
            multispeed, brightness, renderer, final_aa, use_par, false,
        ) {
            ran_4v_gpu = true;
            best_4v = verify_top3_4v(&losses, &pairs_4v);
        }
    }
    if !ran_4v_gpu {
        for c1 in &cand_pool {
            for &(v0, v1) in &v_pairs_4v {
                let mut l0 = rm_l0;
                let mut l1 = *c1;
                l0.vol = v0;
                l1.vol = v1;
                let lv = eval_layers(&[l0, l1]);
                if lv.is_finite() && best_4v.as_ref().is_none_or(|b| lv < b.0) {
                    best_4v = Some((lv, [l0, l1]));
                }
            }
        }
    }

    // Also test clean narrowband Triangle-RingMod (0x15) on Layer 0 against top cand_pool anchors,
    // so broadband Hard-Sync seeds never block narrowband bell partial pairs.
    let hp_rm = make_cross_filter(0xC0, 0x58, 8);
    let top_c1_count = cand_pool.len().min(6);
    let mut tri_l0_list: Vec<CrossSidLayerSpec> = Vec::with_capacity(24);
    for &wt_n in &[0x00u8, 0x0Cu8, 0x18u8] {
        for &ratio in &[1.414f32, 1.5, 2.0, 2.756] {
            let mut tri_rm = SidGenome {
                ad: eff_ad,
                sr: eff_sr,
                gatetimer: rm_2v_g.gatetimer,
                firstwave: 0xFF,
                pt_init: base_pt,
                ring_mod_ratio: ratio,
                ..SidGenome::default()
            };
            set_wt_rows_with_loop(&mut tri_rm, &[(0x15, wt_n)], -1);
            enforce_nohr_noise_invariant(&mut tri_rm, ms);
            clamp_cmd_setsr_invariant(&mut tri_rm);
            for &f0_rm in &[dry_f, hp_rm] {
                tri_l0_list.push(CrossSidLayerSpec { genome: tri_rm, filter: f0_rm, detune_cents: 0.0, vol: 15 });
            }
        }
    }
    let v_pairs_tri = [(10u8, 15u8), (6, 15), (15, 10)];
    let mut ran_tri_gpu = false;
    if has_cs_cuda && top_c1_count > 0 && !tri_l0_list.is_empty() {
        let mut fg_owned: Vec<FixedLayerSum> =
            Vec::with_capacity(top_c1_count * 2);
        for c1 in cand_pool.iter().take(top_c1_count) {
            let (cw, cp, crp) = render_layer_wavs_with_peak(
                &c1.genome, &c1.filter, c1.detune_cents, samples, ref_feats, renderer, final_aa,
            );
            fg_owned.push(scale_layer_wavs(&cw, &cp, &crp, 15));
            fg_owned.push(scale_layer_wavs(&cw, &cp, &crp, 10));
        }
        let fg_refs: Vec<super::eval::FixedLayerAudioGroup<'_>> = fg_owned
            .iter()
            .map(|t| (t.0.as_slice(), t.1.as_slice(), t.2.as_slice(), t.3))
            .collect();
        let layer_jobs = build_layer_jobs(&tri_l0_list);
        let n_tri = tri_l0_list.len() * top_c1_count * v_pairs_tri.len();
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::with_capacity(n_tri);
        let mut pairs_tri: Vec<[CrossSidLayerSpec; 2]> = Vec::with_capacity(n_tri);
        for (ti, tri_l0) in tri_l0_list.iter().enumerate() {
            for (ci, c1) in cand_pool.iter().take(top_c1_count).enumerate() {
                for &(v0, v1) in &v_pairs_tri {
                    let fg_idx = ci * 2 + if v1 == 15 { 0 } else { 1 };
                    let mut l0 = *tri_l0;
                    let mut l1 = *c1;
                    l0.vol = v0;
                    l1.vol = v1;
                    // `primary_g1` must be `&tri_l0.genome` (matches `layers[0].0` in `eval_cross_sid_layers_ms_ex`).
                    mix_cands.push((ti, fg_idx, v0, &tri_l0.genome));
                    pairs_tri.push([l0, l1]);
                }
            }
        }
        let _ts = CrossSidTraceScope::enter("cs46_tri_rm_sweep");
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
            &layer_jobs, &fg_refs, &mix_cands, samples, ref_feats, &dyns,
            multispeed, brightness, renderer, final_aa, use_par, false,
        ) {
            ran_tri_gpu = true;
            if let Some(tri_best) = verify_top3_4v(&losses, &pairs_tri) {
                if best_4v.as_ref().is_none_or(|b| tri_best.0 < b.0) {
                    best_4v = Some(tri_best);
                }
            }
        }
    }
    if !ran_tri_gpu {
        for tri_l0 in &tri_l0_list {
            for c1 in cand_pool.iter().take(top_c1_count) {
                for &(v0, v1) in &v_pairs_tri {
                    let mut l0 = *tri_l0;
                    let mut l1 = *c1;
                    l0.vol = v0;
                    l1.vol = v1;
                    let lv = eval_layers(&[l0, l1]);
                    if lv.is_finite() && best_4v.as_ref().is_none_or(|b| lv < b.0) {
                        best_4v = Some((lv, [l0, l1]));
                    }
                }
            }
        }
    }

    let polish_cross_mod = |init: &[CrossSidLayerSpec],
                            mut cur_l: f32,
                            n_steps: usize,
                            seed: u64|
     -> (f32, Vec<CrossSidLayerSpec>) {
        let init_l = cur_l;
        let mut rng = SmallRng::seed_from_u64(seed);
        let mut cur = init.to_vec();
        let k_len = cur.len();
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        let n_s = samples.len();
        let mut layer_wavs: Vec<Vec<Vec<f32>>> = Vec::with_capacity(k_len);
        let mut layer_peaks: Vec<Vec<f32>> = Vec::with_capacity(k_len);
        let mut layer_raw_peaks: Vec<Vec<f32>> = Vec::with_capacity(k_len);
        for l in &cur {
            let (w, p, rp) = render_layer_wavs_with_peak(
                &l.genome, &l.filter, l.detune_cents, samples, ref_feats, renderer, final_aa,
            );
            layer_wavs.push(w);
            layer_peaks.push(p);
            layer_raw_peaks.push(rp);
        }
        let eval_cached = |layers: &[CrossSidLayerSpec],
                           lw: &[Vec<Vec<f32>>],
                           lp: &[Vec<f32>],
                           lrp: &[Vec<f32>],
                           override_k: Option<FixedLayerOverride<'_>>|
         -> f32 {
            if n_s == 0 || layers.is_empty() {
                return eval_layers(layers);
            }
            eval_joint_layers_slice(
                lw,
                lp,
                lrp,
                layers,
                override_k,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            )
        };
        for _ in 0..n_steps {
            let mut nxt = cur.clone();
            let pick = rng.random_range(0..k_len);
            let act = rng.random_range(0..100);
            if pick == 0 && act >= 60 {
                continue;
            }
            let mut synth_changed = false;
            if act < 25 {
                nxt[pick].vol = (nxt[pick].vol as i32 + rng.random_range(-4..=4)).clamp(2, 15) as u8;
            } else if pick == 0 && act < 40 {
                let delta = rng.random_range(-0.20f32..=0.20f32);
                nxt[0].genome.ring_mod_ratio = (nxt[0].genome.ring_mod_ratio + delta).clamp(0.35, 6.0);
                synth_changed = true;
            } else if act < 60 {
                let f = &mut nxt[pick].filter;
                if f.filt_enabled == 0 {
                    *f = make_cross_filter(
                        modes[rng.random_range(0..modes.len())],
                        rng.random_range(0x18..=0xC8),
                        rng.random_range(1..=11),
                    );
                } else if rng.random_bool(0.15) {
                    *f = dry_f;
                } else {
                    match rng.random_range(0..3) {
                        0 => f.filt_cutoff = (f.filt_cutoff as i32 + rng.random_range(-20..=20)).clamp(0x04, 0xFF) as u8,
                        1 => {
                            let kt = f.filt_res & 0xF0;
                            let r = ((f.filt_res & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                            f.filt_res = kt | r;
                        }
                        _ => f.filt_mode = modes[rng.random_range(0..modes.len())],
                    }
                    crate::shared_opt::sanitize_filter_spec(f);
                }
                synth_changed = true;
            } else if pick > 0 && act < 80 {
                let g = &mut nxt[pick].genome;
                let a = ((g.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((g.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                g.ad = (a << 4) | d;
                g.sr = (s << 4) | r;
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
                strip_ringmod_sync_bits(g);
                synth_changed = true;
            } else if pick > 0 {
                let base_semi = (nxt[pick].detune_cents / 100.0).round() * 100.0;
                let micro = nxt[pick].detune_cents - base_semi;
                nxt[pick].detune_cents = base_semi + (micro + rng.random_range(-5.0f32..=5.0)).clamp(-12.0, 12.0);
                synth_changed = true;
            }
            if !synth_changed {
                if nxt[pick].vol == cur[pick].vol {
                    continue;
                }
                let lv = eval_cached(&nxt, &layer_wavs, &layer_peaks, &layer_raw_peaks, None);
                if lv.is_finite() && lv < cur_l {
                    cur_l = lv;
                    cur = nxt;
                }
            } else {
                let (nw, np, nrp) = render_layer_wavs_with_peak(
                    &nxt[pick].genome,
                    &nxt[pick].filter,
                    nxt[pick].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    final_aa,
                );
                let lv = eval_cached(
                    &nxt,
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    Some((pick, &nw, &np, &nrp)),
                );
                if lv.is_finite() && lv < cur_l {
                    cur_l = lv;
                    cur = nxt;
                    layer_wavs[pick] = nw;
                    layer_peaks[pick] = np;
                    layer_raw_peaks[pick] = nrp;
                }
            }
        }
        let exact_l = eval_layers(&cur);
        if exact_l.is_finite() && exact_l <= init_l {
            (exact_l, cur)
        } else {
            (init_l, init.to_vec())
        }
    };

    let cross_2v_cap = if cross.has_cross_2v != 0 && cross.cross_2v_loss.is_finite() {
        cross.cross_2v_loss
    } else {
        f32::INFINITY
    };
    let rm_cap = if rm_2v_loss.is_finite() && rm_2v_loss > 0.0 {
        rm_2v_loss
    } else {
        f32::INFINITY
    };

    let mut best_4v_seed: Option<(f32, [CrossSidLayerSpec; 2])> = None;
    if let Some((init_4v_l, init_4v_layers)) = best_4v {
        let (fin_4v_l, fin_4v_vec) = polish_cross_mod(
            &init_4v_layers,
            init_4v_l,
            36,
            0x4C56_0001 ^ (rm_2v_g.ad as u64),
        );
        let pair = [fin_4v_vec[0], fin_4v_vec[1]];
        best_4v_seed = Some((fin_4v_l, pair));
        if fin_4v_l.is_finite() && fin_4v_l < base_1v_loss.min(rm_cap).min(cross_2v_cap) {
            out.has_cross_2v = 1;
            out.cross_2v_loss = fin_4v_l;
            out.cross_2v_genomes = [pair[0].genome, pair[1].genome];
            out.cross_2v_filters = [pair[0].filter, pair[1].filter];
            out.cross_2v_detune_cents = [pair[0].detune_cents, pair[1].detune_cents];
            out.cross_2v_layer_vol = [pair[0].vol, pair[1].vol];
        }
    }

    // --- 2. CrossSid6v (3 SIDs: best CrossSid4v base + Layer 2 on SID 3) ---
    if let Some((base4_l, base4)) = best_4v_seed {
        let mut best_6v: Option<(f32, [CrossSidLayerSpec; 3])> = None;
        let v2_levels = [15u8, 10u8, 6u8];
        let mut ran_6v_gpu = false;
        if has_cs_cuda && !cand_pool.is_empty() {
            let (w0, p0, rp0) = render_layer_wavs_with_peak(
                &base4[0].genome, &base4[0].filter, base4[0].detune_cents, samples, ref_feats, renderer, final_aa,
            );
            let (w1, p1, rp1) = render_layer_wavs_with_peak(
                &base4[1].genome, &base4[1].filter, base4[1].detune_cents, samples, ref_feats, renderer, final_aa,
            );
            let g0 = layer_vol_to_gain(base4[0].vol);
            let g1 = layer_vol_to_gain(base4[1].vol);
            let fixed_gain_sum = g0 + g1;
            let n_s = samples.len();
            let mut sum_wavs: Vec<Vec<f32>> = Vec::with_capacity(n_s);
            let mut sum_peaks: Vec<f32> = Vec::with_capacity(n_s);
            let mut sum_raws: Vec<f32> = Vec::with_capacity(n_s);
            for si in 0..n_s {
                let n = w0[si].len().min(w1[si].len());
                let mut sw = Vec::with_capacity(n);
                for k in 0..n {
                    sw.push(w0[si][k] * g0 + w1[si][k] * g1);
                }
                sum_wavs.push(sw);
                sum_peaks.push(p0[si].max(p1[si]));
                let r0 = if rp0[si] > 1.0 { rp0[si] * g0 } else { 0.0 };
                let r1 = if rp1[si] > 1.0 { rp1[si] * g1 } else { 0.0 };
                sum_raws.push(r0.max(r1));
            }
            let layer_jobs = build_layer_jobs(&cand_pool);
            let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> =
                Vec::with_capacity(cand_pool.len() * v2_levels.len());
            let mut triples_6v: Vec<[CrossSidLayerSpec; 3]> =
                Vec::with_capacity(cand_pool.len() * v2_levels.len());
            for (ci, c2) in cand_pool.iter().enumerate() {
                for &v2 in &v2_levels {
                    let mut l2 = *c2;
                    l2.vol = v2;
                    mix_cands.push((ci, 0usize, v2, &base4[0].genome));
                    triples_6v.push([base4[0], base4[1], l2]);
                }
            }
            let _ts = CrossSidTraceScope::enter("cs46_6v_sweep");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &layer_jobs,
                &[(sum_wavs.as_slice(), sum_peaks.as_slice(), sum_raws.as_slice(), fixed_gain_sum)],
                &mix_cands, samples, ref_feats, &dyns,
                multispeed, brightness, renderer, final_aa, use_par, false,
            ) {
                ran_6v_gpu = true;
                let mut idxs: Vec<usize> = (0..losses.len()).filter(|&i| losses[i].is_finite()).collect();
                idxs.sort_by(|&a, &b| losses[a].total_cmp(&losses[b]));
                for idx in idxs.into_iter().take(3) {
                    let triple = triples_6v[idx];
                    let lv = eval_layers(&triple);
                    if lv.is_finite() && best_6v.as_ref().is_none_or(|b| lv < b.0) {
                        best_6v = Some((lv, triple));
                    }
                }
            }
        }
        if !ran_6v_gpu {
            for c2 in &cand_pool {
                for &v2 in &v2_levels {
                    let mut l2 = *c2;
                    l2.vol = v2;
                    let lv = eval_layers(&[base4[0], base4[1], l2]);
                    if lv.is_finite() && best_6v.as_ref().is_none_or(|b| lv < b.0) {
                        best_6v = Some((lv, [base4[0], base4[1], l2]));
                    }
                }
            }
        }
        if let Some((init_6v_l, init_6v_layers)) = best_6v {
            let (fin_6v_l, fin_6v_vec) = polish_cross_mod(
                &init_6v_layers,
                init_6v_l,
                36,
                0x6C56_0002 ^ (rm_2v_g.ad as u64),
            );
            let cross_3v_cap = if cross.has_cross_3v != 0 && cross.cross_3v_loss.is_finite() {
                cross.cross_3v_loss
            } else {
                f32::INFINITY
            };
            if fin_6v_l.is_finite() && fin_6v_l < base4_l.min(cross_3v_cap).min(base_1v_loss).min(rm_cap) {
                out.has_cross_3v = 1;
                out.cross_3v_loss = fin_6v_l;
                out.cross_3v_genomes = [fin_6v_vec[0].genome, fin_6v_vec[1].genome, fin_6v_vec[2].genome];
                out.cross_3v_filters = [fin_6v_vec[0].filter, fin_6v_vec[1].filter, fin_6v_vec[2].filter];
                out.cross_3v_detune_cents = [
                    fin_6v_vec[0].detune_cents,
                    fin_6v_vec[1].detune_cents,
                    fin_6v_vec[2].detune_cents,
                ];
                out.cross_3v_layer_vol = [fin_6v_vec[0].vol, fin_6v_vec[1].vol, fin_6v_vec[2].vol];
            }
        }
    }

    out
}

#[allow(clippy::too_many_arguments)]
fn rescore_cross_sid_48k_volumes(
    res: &mut CrossSidVariantsResult,
    base_g1: &SidGenome,
    f1: &FilterSpec,
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) {
    let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
    let aa_full = search_opts.enable_aa_decimation != 0;
    let use_par_full = should_use_rayon(search_opts.max_inner_threads);
    let base_1v_full = eval_single_genome_ms_ex_with_fine_am(
        base_g1,
        samp_slice,
        ref_feats_full,
        active_filter_opt(f1),
        &renderer_full,
        crate::autotune::eval::EvalGenomeMsConfig {
            voices_mode: 1,
            multispeed,
            brightness,
            aa_decimation: aa_full,
            fast_f1: false,
        },
    );
    if res.has_cross_2v != 0 {
        let cur_v1 = res.cross_2v_layer_vol[1].clamp(1, 15);
        let mut cand_v1s = Vec::with_capacity(5);
        for v in [
            cur_v1,
            (cur_v1 as i32 - 3).clamp(1, 15) as u8,
            (cur_v1 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !cand_v1s.contains(&v) {
                cand_v1s.push(v);
            }
        }
        let tier_specs: Vec<(Vec<super::eval::CrossSidLayerTuple<'_>>, i32)> = cand_v1s
            .iter()
            .map(|&v1| {
                (
                    vec![
                        (
                            &res.cross_2v_genomes[0],
                            active_filter_opt(&res.cross_2v_filters[0]),
                            res.cross_2v_detune_cents[0],
                            res.cross_2v_layer_vol[0],
                        ),
                        (
                            &res.cross_2v_genomes[1],
                            active_filter_opt(&res.cross_2v_filters[1]),
                            res.cross_2v_detune_cents[1],
                            v1,
                        ),
                    ],
                    1,
                )
            })
            .collect();
        let losses2 = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer_full,
            aa_full,
            use_par_full,
        );
        let mut best_l2 = f32::INFINITY;
        let mut best_v1 = cur_v1;
        for (&v1, l) in cand_v1s.iter().zip(losses2) {
            if l.is_finite() && l >= 0.0 && l < best_l2 {
                best_l2 = l;
                best_v1 = v1;
            }
        }
        res.cross_2v_loss = best_l2;
        res.cross_2v_layer_vol[1] = best_v1;
        if res.cross_2v_loss >= base_1v_full {
            res.has_cross_2v = 0;
            res.cross_2v_loss = base_1v_full;
        }
    } else {
        res.cross_2v_loss = base_1v_full;
    }

    let best_pre3_full = base_1v_full.min(res.cross_2v_loss);
    if res.has_cross_3v != 0 {
        let cur_v1 = res.cross_3v_layer_vol[1].clamp(1, 15);
        let cur_v2 = res.cross_3v_layer_vol[2].clamp(1, 15);
        let mut vol_pairs: Vec<(u8, u8)> = Vec::with_capacity(9);
        for v2 in [
            cur_v2,
            (cur_v2 as i32 - 3).clamp(1, 15) as u8,
            (cur_v2 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !vol_pairs.contains(&(cur_v1, v2)) {
                vol_pairs.push((cur_v1, v2));
            }
        }
        for v1 in [
            (cur_v1 as i32 - 3).clamp(1, 15) as u8,
            (cur_v1 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !vol_pairs.contains(&(v1, cur_v2)) {
                vol_pairs.push((v1, cur_v2));
            }
        }
        let tier_specs: Vec<(Vec<super::eval::CrossSidLayerTuple<'_>>, i32)> = vol_pairs
            .iter()
            .map(|&(v1, v2)| {
                (
                    vec![
                        (
                            &res.cross_3v_genomes[0],
                            active_filter_opt(&res.cross_3v_filters[0]),
                            res.cross_3v_detune_cents[0],
                            res.cross_3v_layer_vol[0],
                        ),
                        (
                            &res.cross_3v_genomes[1],
                            active_filter_opt(&res.cross_3v_filters[1]),
                            res.cross_3v_detune_cents[1],
                            v1,
                        ),
                        (
                            &res.cross_3v_genomes[2],
                            active_filter_opt(&res.cross_3v_filters[2]),
                            res.cross_3v_detune_cents[2],
                            v2,
                        ),
                    ],
                    1,
                )
            })
            .collect();
        let losses3 = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer_full,
            aa_full,
            use_par_full,
        );
        let mut best_l3 = f32::INFINITY;
        let mut best_vp = (cur_v1, cur_v2);
        for (&vp, l) in vol_pairs.iter().zip(losses3) {
            if l.is_finite() && l >= 0.0 && l < best_l3 {
                best_l3 = l;
                best_vp = vp;
            }
        }
        res.cross_3v_loss = best_l3;
        res.cross_3v_layer_vol[1] = best_vp.0;
        res.cross_3v_layer_vol[2] = best_vp.1;
        if res.cross_3v_loss >= best_pre3_full {
            res.has_cross_3v = 0;
            res.cross_3v_loss = best_pre3_full;
        }
    } else {
        res.cross_3v_loss = best_pre3_full;
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn refine_cross_sid_variants_with_buckets_and_48k_polish(
    base_g1: &SidGenome,
    f1: &FilterSpec,
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
    extra_1v: &[(SidGenome, FilterSpec)],
    extra_2v: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, u8)],
    extra_3v: &[CrossSid3vSeedTuple],
) -> CrossSidVariantsResult {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let mut res = refine_cross_sid_variants_with_buckets_ex(
            base_g1,
            f1,
            samp_slice,
            &ref_feats_half,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
            extra_1v,
            extra_2v,
            extra_3v,
        );
        rescore_cross_sid_48k_volumes(
            &mut res,
            base_g1,
            f1,
            samp_slice,
            ref_feats_full,
            sample_rate,
            is_6581,
            multispeed,
            brightness,
            search_opts,
        );
        res
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        refine_cross_sid_variants_with_buckets_ex(
            base_g1,
            f1,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer,
            search_opts,
            extra_1v,
            extra_2v,
            extra_3v,
        )
    }
}

#[cfg(test)]
mod mod_variant_tests {
    use super::screen::{is_low_res_or_inactive_filter, select_low_res_filter_candidate_idx};
    use super::seeds::select_diverse_cross_sid_seeds;
    use super::*;

    #[test]
    fn test_refine_cross_sid_mod_variants_4v_and_6v() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let renderer = FastGt2SidRenderer::new(48000, false, 4);
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 0.85,
        };
        let mut rm_g = SidGenome {
            ad: 0x06,
            sr: 0x44,
            gatetimer: 0x02,
            firstwave: 0xFF,
            ring_mod_ratio: 1.498,
            ..SidGenome::default()
        };
        set_wt_rows_with_loop(&mut rm_g, &[(0x15, 0x00)], -1);
        let rm_f = FilterSpec::default();

        let mut body_g = SidGenome {
            ad: 0x08,
            sr: 0xC4,
            gatetimer: 0x02,
            firstwave: 0xFF,
            ..SidGenome::default()
        };
        set_wt_rows_with_loop(&mut body_g, &[(0x11, 0x00)], -1);
        let body_f = FilterSpec::default();

        let mut sub_g = SidGenome {
            ad: 0x08,
            sr: 0xC4,
            gatetimer: 0x02,
            firstwave: 0xFF,
            ..SidGenome::default()
        };
        set_wt_rows_with_loop(&mut sub_g, &[(0x11, 0x00)], -1);

        let (ref_mix, ep_max) = eval::render_cross_sid_mix(
            &[
                (&rm_g, Some(&rm_f), 0.0, 6),
                (&body_g, Some(&body_f), 0.0, 15),
                (&sub_g, None, -1200.0, 15),
            ],
            &sample,
            &renderer,
            true,
        );
        let ref_feats = vec![compute_audio_features(
            &ref_mix,
            renderer.sr,
            sample.midi_pitch,
            Some(sample.gate_sec as f64),
            ep_max,
        )];
        let samples = [sample];
        let rm_only_loss = eval::eval_single_genome_ms_ex(
            &rm_g,
            &samples,
            &ref_feats,
            Some(&rm_f),
            2,
            4,
            0.0,
            &renderer,
            true,
            false,
        );

        let cross = CrossSidVariantsResult {
            has_cross_2v: 1,
            cross_2v_loss: rm_only_loss + 0.5,
            cross_2v_genomes: [body_g, body_g],
            cross_2v_layer_vol: [15, 15],
            ..CrossSidVariantsResult::default()
        };
        let opts = SearchOptions::default();

        let res = refine_cross_sid_mod_variants_ex(
            &cross,
            rm_only_loss + 0.5,
            &rm_g,
            &rm_f,
            rm_only_loss,
            &samples,
            &ref_feats,
            4,
            0.0,
            &renderer,
            &opts,
        );
        assert_eq!(res.has_cross_2v, 1, "expected CrossSid4v result");
        assert!(
            super::super::variants::genome_has_mod_bits(&res.cross_2v_genomes[0]),
            "layer 0 of CrossSid4v should preserve RingMod/Sync bits"
        );
        assert!(
            res.cross_2v_loss < rm_only_loss,
            "expected CrossSid4v ({:.4}) to beat 2V RingMod alone ({:.4})",
            res.cross_2v_loss,
            rm_only_loss
        );
        assert_eq!(res.has_cross_3v, 1, "expected CrossSid6v result for 3-layer target");
        assert!(
            super::super::variants::genome_has_mod_bits(&res.cross_3v_genomes[0]),
            "layer 0 of CrossSid6v should preserve RingMod/Sync bits"
        );
        assert!(
            res.cross_3v_loss < res.cross_2v_loss,
            "expected CrossSid6v ({:.4}) to beat CrossSid4v ({:.4})",
            res.cross_3v_loss,
            res.cross_2v_loss
        );
    }

    #[test]
    fn filter_search_preserves_low_res_candidate_with_keytracking_nibble() {
        let high_res_no_kt = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0E, // resonance = 14 (> 8), keytracking = 0
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let low_res_with_kt = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x45, // keytracking = 4 (upper nibble!), true resonance = 5 (<= 8)!
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let inactive_zero_mask = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0F, // ignored because filt_voice_mask == 0
            filt_voice_mask: 0x00,
            ..FilterSpec::default()
        };
        let cands = [(0.50_f32, high_res_no_kt), (0.55_f32, low_res_with_kt)];
        let idx = select_low_res_filter_candidate_idx(&cands)
            .expect("keytracked low-resonance candidate must survive (filt_res & 0x0F) <= 8 filter");
        assert_eq!(idx, 1);
        assert_eq!(cands[idx].1.filt_res, 0x45);
        assert!((cands[idx].0 - 0.55).abs() < 1e-6);
        assert!(is_low_res_or_inactive_filter(&inactive_zero_mask));
    }

    #[test]
    fn select_diverse_cross_sid_seeds_keeps_sole_detuned_and_low_res() {
        let mk = |role: u8, detune: f32| CrossSidCandGroup {
            genome: SidGenome { ad: role + 1, ..SidGenome::default() },
            detune_cents: detune,
            role,
            filters: Vec::new(),
            cand_vols: &[15],
        };
        let library = vec![
            mk(0, 0.0),   // best overall, high-res
            mk(1, 0.0),   // distinct role 1, high-res
            mk(2, 10.0),  // sole detuned seed, high-res
            mk(3, 0.0),   // low-res, non-detuned
        ];
        let hi_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0D,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let lo_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x45, // keytrack = 4, res = 5
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let primary = vec![
            (0.40_f32, 0, hi_f, 15, 0),
            (0.45_f32, 1, hi_f, 15, 1),
            (0.48_f32, 2, hi_f, 15, 2),
            (0.55_f32, 3, lo_f, 15, 3),
        ];
        let (seeds, sec_idx) = select_diverse_cross_sid_seeds(&library, &primary, &[], 3);
        assert!(sec_idx.is_none());
        assert_eq!(seeds.len(), 3);
        assert!(seeds.iter().any(|s| s.3.abs() > 0.5), "sole detuned seed must survive low-res insertion");
        assert!(
            seeds.iter().any(|s| is_low_res_or_inactive_filter(&s.2)),
            "low-res candidate must be included in top_seeds"
        );
    }
}

