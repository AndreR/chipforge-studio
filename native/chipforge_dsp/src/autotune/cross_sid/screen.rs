use crate::autotune::eval::{
    build_gpu_note_job_with_filter, cuda_should_batch_note_jobs, eval_layer_against_fixed,
    eval_rendered_layer_vols, fused_batch_cfg, try_eval_cross_sid_mix_batches_cuda,
    try_render_note_jobs_cuda, try_upload_ref_handle,
};
use super::*;
use super::seeds::select_diverse_cross_sid_seeds;
use super::polish::{polish_cross_sid_seeds_lockstep, polish_cross_sid_seeds_multi_anchor_lockstep};

/// Returns `true` when a filter is inactive (`filt_enabled == 0` or zero voice mask) or has
/// low true resonance `(filt_res & 0x0F) <= 8` (upper nibble `0xF0` holds keytracking).
#[inline]
pub(super) fn is_low_res_or_inactive_filter(f: &FilterSpec) -> bool {
    f.filt_enabled == 0 || (f.filt_voice_mask & 0x07) == 0 || (f.filt_res & 0x0F) <= 8
}

/// Returns the index of the lowest-loss candidate whose filter is inactive or satisfies
/// `(filt_res & 0x0F) <= 8` (preserving the upper keytracking nibble `0xF0`).
pub(super) fn select_low_res_filter_candidate_idx(cands: &[(f32, FilterSpec)]) -> Option<usize> {
    cands
        .iter()
        .enumerate()
        .filter(|(_, (loss, f))| loss.is_finite() && is_low_res_or_inactive_filter(f))
        .min_by(|(_, a), (_, b)| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal))
        .map(|(idx, _)| idx)
}

/// Selects diverse polishing seeds from `primary` (exact Tier-F2 verified candidates),
/// optionally falling back to `secondary` (unverified screening candidates) only when `primary`
/// contains no low-resonance/inactive candidate.
/// Preserves:
///
/// 1. best overall seed at index 0,
/// 2. distinct complementary roles,
/// 3. at least one detuned seed (`|detune_cents| > 0.5`) when `limit >= 2`,
/// 4. at least one low-resonance/inactive filter seed when `limit >= 3` without evicting the sole detuned seed.
///
/// Returns `(seeds, used_secondary_ranked_idx)`.
#[allow(clippy::too_many_arguments)]
pub(super) fn finalize_ranked_and_polish_cross_sid_layer(
    library: &[CrossSidCandGroup],
    mut ranked: Vec<(f32, usize, FilterSpec, u8, usize)>,
    pre_built_task_jobs: Option<&[crate::cuda_backend::GpuNoteJob]>,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decim: bool,
    use_par: bool,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    let n_s = samples.len();
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));

    // Re-score Top-16 screened seeds with full Tier-F2 precision before selecting seeds to polish.
    let n_recheck = ranked.len().min(16);
    if n_recheck > 0 && n_s > 0 {
        let f2_losses_cuda: Option<Vec<f32>> = if crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, n_recheck.saturating_mul(n_s)))
        {
            let mut recheck_jobs = Vec::with_capacity(n_recheck * n_s);
            let mut recheck_mix = Vec::with_capacity(n_recheck);
            for (r_i, &(_, g_idx, fspec, v, t_idx)) in ranked[..n_recheck].iter().enumerate() {
                if let Some(all_jobs) = pre_built_task_jobs {
                    let base = t_idx * n_s;
                    recheck_jobs.extend_from_slice(&all_jobs[base..base + n_s]);
                } else {
                    let grp = &library[g_idx];
                    let f_opt = active_filter_opt(&fspec);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    for s in samples {
                        let vf = renderer.build_voice_frames_ex(
                            &grp.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            grp.detune_cents,
                        );
                        recheck_jobs.push(build_gpu_note_job_with_filter(
                            &vf,
                            &grp.genome,
                            f_opt,
                            renderer,
                            true,
                            s.midi_pitch,
                        ));
                    }
                }
                recheck_mix.push((r_i, 0usize, v, primary_g1));
            }
            let _ts = CrossSidTraceScope::enter("finalize_recheck");
            try_eval_cross_sid_mix_batches_cuda(
                &recheck_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &recheck_mix,
                samples,
                ref_feats,
                dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            )
        } else {
            None
        };
        let f2_losses: Vec<f32> = if let Some(gl) = f2_losses_cuda {
            gl
        } else {
            let eval_f2 = |&(_, g_idx, fspec, v, _): &(f32, usize, FilterSpec, u8, usize)| -> f32 {
                let grp = &library[g_idx];
                eval_layer_against_fixed(
                    &grp.genome,
                    &fspec,
                    grp.detune_cents,
                    v,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    Some(primary_g1),
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            if use_par {
                ranked[..n_recheck].par_iter().map(eval_f2).collect()
            } else {
                ranked[..n_recheck].iter().map(eval_f2).collect()
            }
        };
        for (i, fl) in f2_losses.into_iter().enumerate() {
            ranked[i].0 = fl;
        }
        ranked[..n_recheck].sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    if let Some((st, p_lo, p_hi)) = subprog {
        let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
        report_subprogress(st, mid_p, 1, 1, ranked.first().map(|r| r.0).unwrap_or(f32::INFINITY));
    }

    // Diversity selection capped to Top-3: prefer F2-verified slice (`ranked[..n_recheck]`)
    // before falling back to unverified tail (`ranked[n_recheck..]`) for low-res preservation.
    let (primary_slice, secondary_slice) = ranked.split_at(n_recheck);
    let (mut top_seeds, used_sec_idx) =
        select_diverse_cross_sid_seeds(library, primary_slice, secondary_slice, 3);
    if let Some(sec_i) = used_sec_idx {
        // Re-score the fallback secondary low-res seed at exact Tier-F2 so all polish seeds share one loss scale.
        let (_, gi, fspec, v, _) = secondary_slice[sec_i];
        let grp = &library[gi];
        let f2_l = eval_layer_against_fixed(
            &grp.genome,
            &fspec,
            grp.detune_cents,
            v,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_raw_peaks,
            fixed_gain_sum,
            Some(primary_g1),
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        if let Some(slot) = top_seeds.iter_mut().find(|s| {
            s.1 == grp.genome
                && s.2 == fspec
                && s.4 == v
                && (s.3 - grp.detune_cents).abs() < 1e-4
        }) {
            slot.0 = f2_l;
        }
    }

    polish_cross_sid_seeds_lockstep(
        top_seeds,
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
        primary_g1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
        subprog,
    )
}

#[allow(clippy::too_many_arguments, clippy::type_complexity)]
pub(super) fn try_screen_cross_sid_anchors_stft(
    library: &[CrossSidCandGroup],
    anchors: &[(&[Vec<f32>], &[f32], &[f32], f32, &SidGenome, usize, Option<(u8, u8, u8)>)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> Option<Vec<(f32, SidGenome, FilterSpec, f32, u8)>> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    let n_s = samples.len();
    if n_s == 0
        || anchors.is_empty()
        || !cuda.has_stft_bank_gpu()
        || !cuda.has_gpu_loss_eval()
    {
        return None;
    }
    let ref_h = try_upload_ref_handle(ref_feats)?;

    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let ms_val = ms_u8(multispeed);

    let mut tasks: Vec<(usize, FilterSpec)> = Vec::new();
    let mut prefix_task_ends: Vec<usize> = Vec::with_capacity(library.len() + 1);
    prefix_task_ends.push(0);
    for (g_idx, grp) in library.iter().enumerate() {
        for &fspec in &grp.filters {
            tasks.push((g_idx, fspec));
        }
        prefix_task_ends.push(tasks.len());
    }
    if tasks.is_empty() || !cuda_should_batch_note_jobs(cuda, tasks.len().saturating_mul(n_s)) {
        return None;
    }
    for &(_, _, _, _, _, _, subprog) in anchors {
        if let Some((st, p_lo, _)) = subprog {
            report_subprogress(st, p_lo, 1, 1, f32::INFINITY);
        }
    }

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let render_vf = |grp: &CrossSidCandGroup| -> Vec<crate::sid_model::VoiceFrameSequence> {
        samples
            .iter()
            .map(|s| {
                renderer.build_voice_frames_ex(
                    &grp.genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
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

    let (mut min_nf, mut max_nf) = (usize::MAX, 0usize);
    for v in &vf_caches {
        for vf in v {
            let nf = vf.n_frames.max(1);
            min_nf = min_nf.min(nf);
            max_nf = max_nf.max(nf);
        }
    }
    if max_nf == 0 || max_nf > 256 || max_nf.saturating_sub(min_nf) > 2 {
        return None;
    }
    let nf_common = max_nf;
    let n_out_common = nf_common.checked_mul(renderer.samples_per_frame)?;
    if n_out_common == 0 {
        return None;
    }
    for &(fw, fp, frp, _, _, _, _) in anchors {
        if fw.len() < n_s
            || fp.len() < n_s
            || frp.len() < n_s
            || fw[..n_s]
                .iter()
                .any(|w| w.is_empty() || w.len() + 2 * renderer.samples_per_frame < n_out_common)
        {
            return None;
        }
    }

    let total_note_jobs = tasks.len() * n_s;
    let all_lib_jobs: Vec<crate::cuda_backend::GpuNoteJob> = if use_par {
        (0..total_note_jobs)
            .into_par_iter()
            .map(|job_i| {
                let t_idx = job_i / n_s;
                let s_idx = job_i % n_s;
                let (g_idx, fspec) = tasks[t_idx];
                let g = &library[g_idx].genome;
                build_gpu_note_job_with_filter(
                    &vf_caches[g_idx][s_idx],
                    g,
                    active_filter_opt(&fspec),
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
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
                    samples[s_idx].midi_pitch,
                ));
            }
        }
        v
    };

    // 1. Render Cross-SID candidate library ONCE into VRAM STFT bank
    trace_gpu_dispatch(
        &GPU_STFT_DISPATCH_COUNT,
        "stft_anchor_screen",
        all_lib_jobs.len(),
        min_nf,
        max_nf,
    );
    let lib_bank = cuda
        .render_jobs_to_stft_bank(
            &all_lib_jobs,
            fused_batch_cfg(renderer, nf_common, n_out_common, aa_decim),
        )
        .ok()?;

    // 2. Upload ALL anchor fixed_sum_wavs ONCE into VRAM fixed STFT bank
    let mut fixed_refs: Vec<&[f32]> = Vec::with_capacity(anchors.len() * n_s);
    let mut fixed_eps: Vec<f32> = Vec::with_capacity(anchors.len() * n_s);
    let mut fixed_raw_pks: Vec<f32> = Vec::with_capacity(anchors.len() * n_s);
    for &(fw, fp, frp, _, _, _, _) in anchors {
        for s_idx in 0..n_s {
            let take = fw[s_idx].len().min(n_out_common);
            fixed_refs.push(&fw[s_idx][..take]);
            fixed_eps.push(fp[s_idx]);
            fixed_raw_pks.push(frp[s_idx]);
        }
    }
    let fixed_bank = cuda
        .render_fixed_wavs_to_stft_bank(&fixed_refs, &fixed_eps, &fixed_raw_pks, n_out_common, renderer.sr)
        .ok()?;

    // 3. Evaluate ALL (anchor x task x cand_vols) mixes in ONE GPU STFT-mix kernel launch
    let mut mixes: Vec<crate::cuda_backend::CrossSidMixSpec> = Vec::new();
    let mut mix_genomes: Vec<SidGenome> = Vec::new();
    let mut task_vol_slices: Vec<Vec<(usize, usize, usize)>> = Vec::with_capacity(anchors.len());
    for (a_idx, &(_, _, _, fixed_gain_sum, primary_g1, grp_limit, _)) in anchors.iter().enumerate() {
        let task_lim = prefix_task_ends[grp_limit.min(library.len())];
        let mut ranges = Vec::with_capacity(task_lim);
        for (t_idx, &(g_idx, _)) in tasks.iter().take(task_lim).enumerate() {
            let vols = library[g_idx].cand_vols;
            let cand_start = mix_genomes.len();
            for &v in vols {
                mix_genomes.push(*primary_g1);
                for (s_idx, s) in samples.iter().enumerate() {
                    mixes.push(crate::cuda_backend::CrossSidMixSpec {
                        layer_job_idx: t_idx * n_s + s_idx,
                        fixed_idx: a_idx * n_s + s_idx,
                        fixed_gain_sum,
                        layer_vol: v,
                        midi_pitch: s.midi_pitch,
                        gate_sec: Some(s.gate_sec as f64),
                    });
                }
            }
            ranges.push((t_idx, cand_start, mix_genomes.len()));
        }
        task_vol_slices.push(ranges);
    }

    let stft_fast_f1 = gate_batch_fast_f1(true, &mix_genomes, ref_feats);
    let mix_losses = cuda
        .eval_stft_mix_losses_batch(
            &lib_bank,
            &fixed_bank,
            &mixes,
            &crate::cuda_backend::MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &mix_genomes,
                sample_dyns: &dyns,
                patch_flags: None,
                loss_cfg: crate::cuda_backend::LossEvalConfig {
                    brightness,
                    multispeed: ms_val,
                    include_fine_am: false,
                    fast_f1_loss: stft_fast_f1,
                },
            },
        )
        .ok()?;
    drop(fixed_bank);
    drop(lib_bank);
    if mix_losses.len() != mix_genomes.len() {
        return None;
    }

    // 4. Collect Top-6 distinct per anchor -> ONE combined exact Tier-F2 verification across ALL anchors ->
    // polish Primary Top-2 + at most the single best qualifying secondary anchor Top-1!
    let mut top6_per_anchor: Vec<Vec<(f32, usize, FilterSpec, u8, usize)>> =
        Vec::with_capacity(anchors.len());
    for (a_idx, _) in anchors.iter().enumerate() {
        let ranges = &task_vol_slices[a_idx];
        let mut ranked = Vec::with_capacity(ranges.len());
        for &(t_idx, lo, hi) in ranges {
            let (g_idx, fspec) = tasks[t_idx];
            let vols = library[g_idx].cand_vols;
            let mut best_loss = f32::INFINITY;
            let mut best_vol = vols.first().copied().unwrap_or(15).clamp(1, 15);
            for (off, &vl) in mix_losses[lo..hi].iter().enumerate() {
                if vl < best_loss {
                    best_loss = vl;
                    best_vol = vols[off].clamp(1, 15);
                }
            }
            ranked.push((best_loss, g_idx, fspec, best_vol, t_idx));
        }
        ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
        let mut seen_cand: HashSet<(usize, Option<FilterCacheKey>)> = HashSet::with_capacity(8);
        let mut top6 = Vec::with_capacity(6);
        let mut best_low_res_skipped: Option<(f32, usize, FilterSpec, u8, usize)> = None;
        for item in ranked {
            if !seen_cand.insert((item.1, filter_cache_key(&item.2))) {
                continue;
            }
            if top6.len() < 6 {
                top6.push(item);
            } else if best_low_res_skipped.is_none()
                && !top6.iter().any(|r: &(f32, usize, FilterSpec, u8, usize)| is_low_res_or_inactive_filter(&r.2))
                && is_low_res_or_inactive_filter(&item.2)
            {
                best_low_res_skipped = Some(item);
                break;
            } else if top6.iter().any(|r: &(f32, usize, FilterSpec, u8, usize)| is_low_res_or_inactive_filter(&r.2)) {
                break;
            }
        }
        if let Some(lr_item) = best_low_res_skipped {
            if top6.len() == 6 {
                top6[5] = lr_item;
            } else {
                top6.push(lr_item);
            }
        }
        top6_per_anchor.push(top6);
    }

    // Combined exact Tier-F2 verification across all anchors' Top-6 in ONE GPU launch
    let mut fixed_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = Vec::with_capacity(anchors.len());
    for &(fw, fp, frp, fg_sum, _, _, _) in anchors {
        fixed_groups.push((fw, fp, frp, fg_sum));
    }
    let mut uniq_t_map: HashMap<usize, usize> = HashMap::new();
    let mut verify_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
    let mut verify_mix: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
    let mut verify_coords: Vec<(usize, usize)> = Vec::new();
    for (a_idx, top6) in top6_per_anchor.iter().enumerate() {
        let primary_g1 = anchors[a_idx].4;
        for (c_idx, &(_, _, _, v, t_idx)) in top6.iter().enumerate() {
            let lg_idx = *uniq_t_map.entry(t_idx).or_insert_with(|| {
                let id = verify_jobs.len() / n_s;
                let base = t_idx * n_s;
                verify_jobs.extend_from_slice(&all_lib_jobs[base..base + n_s]);
                id
            });
            verify_mix.push((lg_idx, a_idx, v, primary_g1));
            verify_coords.push((a_idx, c_idx));
        }
    }

    let _ts = CrossSidTraceScope::enter("anchor_verify_f2");
    if let Some(f2_losses) = try_eval_cross_sid_mix_batches_cuda(
        &verify_jobs,
        &fixed_groups,
        &verify_mix,
        samples,
        ref_feats,
        &dyns,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
        false,
    ) {
        for ((a_idx, c_idx), fl) in verify_coords.into_iter().zip(f2_losses) {
            top6_per_anchor[a_idx][c_idx].0 = fl;
        }
    } else {
        for (a_idx, &(fw, fp, frp, fixed_gain_sum, primary_g1, _, _)) in anchors.iter().enumerate() {
            let eval_f2 = |&(_, g_idx, fspec, v, _): &(f32, usize, FilterSpec, u8, usize)| -> f32 {
                let grp = &library[g_idx];
                eval_layer_against_fixed(
                    &grp.genome,
                    &fspec,
                    grp.detune_cents,
                    v,
                    fw,
                    fp,
                    frp,
                    fixed_gain_sum,
                    Some(primary_g1),
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            let fls: Vec<f32> = if use_par {
                top6_per_anchor[a_idx].par_iter().map(eval_f2).collect()
            } else {
                top6_per_anchor[a_idx].iter().map(eval_f2).collect()
            };
            for (c_idx, fl) in fls.into_iter().enumerate() {
                top6_per_anchor[a_idx][c_idx].0 = fl;
            }
        }
    }

    for top6 in &mut top6_per_anchor {
        top6.sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    let primary_best_l = top6_per_anchor
        .first()
        .and_then(|v| v.first())
        .map(|r| r.0)
        .unwrap_or(f32::INFINITY);
    let mut best_sec_idx: Option<usize> = None;
    let mut best_sec_l = f32::INFINITY;
    for (a_idx, top6) in top6_per_anchor.iter().enumerate().skip(1) {
        if let Some(first) = top6.first() {
            if first.0 <= primary_best_l + 0.10 && first.0 < best_sec_l {
                best_sec_l = first.0;
                best_sec_idx = Some(a_idx);
            }
        }
    }

    let mut results = vec![
        (f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0f32, 15u8);
        anchors.len()
    ];
    let mut polish_groups: Vec<CrossSidPolishGroup<'_>> = Vec::new();
    let mut polish_seeds_by_group: Vec<Vec<(f32, SidGenome, FilterSpec, f32, u8)>> = Vec::new();
    let mut polish_anchor_indices: Vec<usize> = Vec::new();

    for (a_idx, &(fw, fp, frp, fixed_gain_sum, primary_g1, _, subprog)) in anchors.iter().enumerate() {
        let verified = &top6_per_anchor[a_idx];
        if let Some(&(l0, gi0, f0, v0, _)) = verified.first() {
            let grp0 = &library[gi0];
            let polish_limit = if a_idx == 0 {
                3usize
            } else if best_sec_idx == Some(a_idx) {
                1usize
            } else {
                0usize
            };
            if polish_limit == 0 {
                results[a_idx] = (l0, grp0.genome, f0, grp0.detune_cents, v0);
            } else {
                let (top_seeds, _) =
                    select_diverse_cross_sid_seeds(library, verified, &[], polish_limit);
                polish_groups.push((fw, fp, frp, fixed_gain_sum, primary_g1, subprog));
                polish_seeds_by_group.push(top_seeds);
                polish_anchor_indices.push(a_idx);
            }
        }
    }
    if !polish_groups.is_empty() {
        let polished = polish_cross_sid_seeds_multi_anchor_lockstep(
            &polish_groups,
            polish_seeds_by_group,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        for (a_idx, res) in polish_anchor_indices.into_iter().zip(polished) {
            results[a_idx] = res;
        }
    }
    Some(results)
}

pub(super) struct CrossSidFixedAnchor<'a> {
    pub(super) fixed_sum_wavs: &'a [Vec<f32>],
    pub(super) fixed_peaks: &'a [f32],
    pub(super) fixed_raw_peaks: &'a [f32],
    pub(super) fixed_gain_sum: f32,
}

pub(super) struct CrossSidEvalEnv<'a> {
    pub(super) samples: &'a [NoteSample],
    pub(super) ref_feats: &'a [AudioFeatures],
    pub(super) multispeed: i32,
    pub(super) brightness: f32,
    pub(super) renderer: &'a FastGt2SidRenderer,
    pub(super) opts: &'a SearchOptions,
}

type DryCacheSample = (Vec<f32>, usize, bool, f32);

pub(super) fn screen_and_polish_cross_sid_layer(
    library: &[CrossSidCandGroup],
    anchor: &CrossSidFixedAnchor<'_>,
    primary_g1: &SidGenome,
    env: &CrossSidEvalEnv<'_>,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    let CrossSidFixedAnchor {
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
    } = *anchor;
    let CrossSidEvalEnv {
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    } = *env;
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
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let render_vf = |grp: &CrossSidCandGroup| -> Vec<crate::sid_model::VoiceFrameSequence> {
            samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &grp.genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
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
                        samples[s_idx].midi_pitch,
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
                        samples[s_idx].midi_pitch,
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

        let _ts = CrossSidTraceScope::enter("screen_mix");
        if let Some(mix_losses) = try_eval_cross_sid_mix_batches_cuda(
            &flat_jobs,
            &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
            &mix_cands,
            samples,
            ref_feats,
            &dyns,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            true,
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
            try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps, raw_pks)| {
                let score_task = |t_idx: usize| -> (f32, usize, FilterSpec, u8) {
                    let (g_idx, fspec) = tasks[t_idx];
                    let base = t_idx * n_s;
                    let (loss, best_vol) = eval_rendered_layer_vols(
                        &wavs[base..base + n_s],
                        &eps[base..base + n_s],
                        &raw_pks[base..base + n_s],
                        library[g_idx].cand_vols,
                        fixed_sum_wavs,
                        fixed_peaks,
                        fixed_raw_peaks,
                        fixed_gain_sum,
                        primary_g1,
                        samples,
                        ref_feats,
                        &dyns,
                        multispeed,
                        brightness,
                        renderer.sr,
                        true,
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

    let ranked: Vec<(f32, usize, FilterSpec, u8)> = if let Some(r) = cuda_ranked {
        r
    } else {
        // CPU fallback: pre-render dry prefilter PCM once per unique candidate group
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let render_dry =
            |grp: &CrossSidCandGroup| -> Vec<(Vec<f32>, usize, bool, f32)> {
                samples
                    .iter()
                    .map(|s| {
                        renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                            &grp.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            grp.detune_cents,
                            aa_decim,
                            None,
                            exact_sec,
                        )
                    })
                    .collect()
            };
        let dry_caches: Vec<Vec<DryCacheSample>> = if use_par {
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
            let mut layer_raw_peaks = Vec::with_capacity(samples.len());
            for i in 0..samples.len() {
                let (ref dry, n_frames, has_t0, env_peak) = dcache[i];
                let (y, raw_peak) = renderer.apply_filter_to_dry_ex_with_peak(
                    dry,
                    n_frames,
                    has_t0,
                    f_opt,
                    g.role_ch,
                    true,
                    aa_decim,
                    samples[i].midi_pitch,
                    true,
                );
                layer_wavs.push(y);
                layer_peaks.push(env_peak);
                layer_raw_peaks.push(raw_peak);
            }
            let (loss, best_vol) = eval_rendered_layer_vols(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                grp.cand_vols,
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                true,
            );
            (loss, g_idx, fspec, best_vol)
        };

        if use_par {
            tasks.par_iter().map(eval_task).collect()
        } else {
            tasks.iter().map(eval_task).collect()
        }
    };
    let ranked_with_tidx: Vec<(f32, usize, FilterSpec, u8, usize)> = ranked
        .into_iter()
        .enumerate()
        .map(|(t_idx, (l, g, f, v))| (l, g, f, v, t_idx))
        .collect();
    finalize_ranked_and_polish_cross_sid_layer(
        library,
        ranked_with_tidx,
        None,
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
        primary_g1,
        samples,
        ref_feats,
        &dyns,
        multispeed,
        brightness,
        renderer,
        opts,
        aa_decim,
        use_par,
        subprog,
    )
}
