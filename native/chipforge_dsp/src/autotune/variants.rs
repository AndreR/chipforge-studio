use super::*;

#[inline]
fn resolve_filter_frames_for_sample(
    cached: &(Vec<u8>, Vec<u8>, Vec<u8>, bool),
    fspec: &FilterSpec,
    voice_bit: u8,
    nf: usize,
    midi_pitch: i32,
    renderer: &FastGt2SidRenderer,
) -> (Vec<u8>, Vec<u8>, Vec<u8>, bool) {
    let active = cached.3 && crate::sid_model::filter_is_active_for_voice_bit(fspec, voice_bit);
    if active && crate::sid_model::filter_keytrack_factor(fspec.filt_res) != 0.0 && midi_pitch != 60 {
        let (cut, res, mut fmode) = renderer.compute_filter_frames_raw(Some(fspec), nf, midi_pitch);
        crate::sid_model::normalize_fmode_for_single_voice(&mut fmode, voice_bit);
        (cut, res, fmode, true)
    } else {
        let mut ff = cached.clone();
        if active {
            crate::sid_model::normalize_fmode_for_single_voice(&mut ff.2, voice_bit);
        }
        ff.3 = active;
        ff
    }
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
    eval_filter_grid_ms_ex(
        samples,
        ref_feats,
        genomes,
        filters,
        voices_mode,
        1,
        brightness,
        renderer,
        aa_decimation,
        max_inner_threads,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_filter_grid_ms_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    genomes: &[SidGenome],
    filters: &[FilterSpec],
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    max_inner_threads: u8,
    fast_f1: bool,
) -> Vec<f32> {
    if samples.is_empty() || genomes.is_empty() || filters.is_empty() {
        return vec![0.0; filters.len()];
    }

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let ms_val = ms_u8(multispeed);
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
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
            .iter()
            .enumerate()
            .map(|(i, s)| {
                let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[i] };
                renderer.build_voice_frames_ex(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    0.0,
                )
            })
            .collect();

        let cand_genomes: Vec<SidGenome> = (0..n_f).map(|_| genomes[0]).collect();
        let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &cand_genomes, ref_feats);
        let mut jobs_with_idx = Vec::with_capacity(total_fused_jobs);
        let mut job_pitches = Vec::with_capacity(total_fused_jobs);
        let mut job_gates = Vec::with_capacity(total_fused_jobs);
        let mut job_flags = Vec::with_capacity(total_fused_jobs);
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
                        samples[s_idx].midi_pitch,
                    ),
                ));
                job_pitches.push(samples[s_idx].midi_pitch);
                job_gates.push(Some(samples[s_idx].gate_sec as f64));
                job_flags.push(
                    ref_feats
                        .get(s_idx)
                        .map_or(if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                            candidate_patch_flags(g, f_opt, rf, batch_fast_f1)
                        }),
                );
            }
        }
        if let Some(losses) = try_upload_ref_handle(ref_feats).and_then(|ref_h| {
            try_eval_note_losses_cuda(
                &jobs_with_idx,
                &ref_h,
                &cand_genomes,
                &job_pitches,
                &job_gates,
                &dyns,
                Some(&job_flags),
                renderer,
                aa_decimation,
                brightness,
                ms_val,
                false,
                batch_fast_f1,
            )
        }) {
            return losses;
        }
        if let Some(all_feats) = try_render_note_features_cuda_with_flags(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            Some(&job_flags),
            renderer,
            aa_decimation,
        ) {
            let g0 = &genomes[0];
            let score_filter = |f_idx: usize| -> f32 {
                let base = f_idx * n_s;
                compute_patch_loss_ms(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    g0,
                    &dyns,
                    brightness,
                    ms_val,
                )
            };
            return if use_par {
                (0..n_f).into_par_iter().map(score_filter).collect()
            } else {
                (0..n_f).map(score_filter).collect()
            };
        }
    }

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let dry_cache: Vec<(Vec<f32>, usize, bool, f32, &SidGenome)> = samples
        .iter()
        .enumerate()
        .map(|(i, s)| {
            let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[i] };
            let (dry, n_frames, has_t0, env_peak) = renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                voices_mode,
                true,
                0.0,
                aa_decimation,
                None,
                exact_sec,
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
                if nf_buckets.len() == 1 && cuda.has_gpu_loss_eval() && genomes.len() == 1 {
                    if let Some(ref_h) = try_upload_ref_handle(ref_feats) {
                        let (&nf, s_indices) = nf_buckets.iter().next().unwrap();
                        let n_out_common = dry_cache[0].0.len() / os;
                        let same_out_len = n_out_common > 0
                            && s_indices.iter().all(|&s_idx| dry_cache[s_idx].0.len() / os == n_out_common);
                        if same_out_len {
                            let local_dry_refs: Vec<&[f32]> =
                                dry_cache.iter().map(|dc| dc.0.as_slice()).collect();
                            let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                                .iter()
                                .map(|fspec| {
                                    if fspec.filt_enabled != 0 {
                                        let (cut, res, fmode) =
                                            renderer.compute_filter_frames_raw(Some(fspec), nf, 60);
                                        (cut, res, fmode, true)
                                    } else {
                                        (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                                    }
                                })
                                .collect();
                            let total_b = n_f * samples.len();
                            let g0 = dry_cache[0].4;
                            let voice_bit = 1u8 << (g0.role_ch & 0x07);
                            let grid_genomes = vec![*g0; n_f];
                            let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &grid_genomes, ref_feats);
                            let mut b_frames = Vec::with_capacity(total_b);
                            let mut b_dry_idx = Vec::with_capacity(total_b);
                            let mut b_ep = Vec::with_capacity(total_b);
                            let mut b_trim = Vec::with_capacity(total_b);
                            let mut b_pitches = Vec::with_capacity(total_b);
                            let mut b_gates = Vec::with_capacity(total_b);
                            let mut b_flags = Vec::with_capacity(total_b);
                            for f_idx in 0..n_f {
                                let f_opt = if filters[f_idx].filt_enabled != 0 {
                                    Some(&filters[f_idx])
                                } else {
                                    None
                                };
                                for (s_idx, s) in samples.iter().enumerate() {
                                    b_frames.push(resolve_filter_frames_for_sample(
                                        &filter_frame_cache[f_idx],
                                        &filters[f_idx],
                                        voice_bit,
                                        nf,
                                        s.midi_pitch,
                                        renderer,
                                    ));
                                    b_dry_idx.push(s_idx as i32);
                                    b_ep.push(dry_cache[s_idx].3);
                                    b_trim.push(dry_cache[s_idx].2);
                                    b_pitches.push(s.midi_pitch);
                                    b_gates.push(Some(s.gate_sec as f64));
                                    b_flags.push(
                                        ref_feats
                                            .get(s_idx)
                                            .map_or(if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                                                candidate_patch_flags(dry_cache[s_idx].4, f_opt, rf, batch_fast_f1)
                                            }),
                                    );
                                }
                            }
                            if let Ok(losses) = cuda.apply_multi_dry_filter_grid_losses_batch(
                                &crate::cuda_backend::MultiDryFilterInputs {
                                    dry_wavs: &local_dry_refs,
                                    dry_indices: &b_dry_idx,
                                    env_peaks: &b_ep,
                                    trim_f0_per_job: &b_trim,
                                    midi_pitches: &b_pitches,
                                    gate_secs: &b_gates,
                                    filter_frames: &b_frames,
                                },
                                &crate::cuda_backend::MelodicLossInputs {
                                    ref_handle: &ref_h,
                                    genomes: &grid_genomes,
                                    sample_dyns: &dyns,
                                    patch_flags: Some(&b_flags),
                                    loss_cfg: crate::cuda_backend::LossEvalConfig {
                                        brightness,
                                        multispeed: ms_val,
                                        include_fine_am: false,
                                        fast_f1_loss: batch_fast_f1,
                                    },
                                },
                                fused_batch_cfg(renderer, nf, n_out_common, aa_decimation),
                            ) {
                                return losses;
                            }
                        }
                    }
                }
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
                                    renderer.compute_filter_frames_raw(Some(fspec), nf, 60);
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
                    let mut b_flags = Vec::with_capacity(bucket_jobs);

                    for (local_d, &s_idx) in s_indices.iter().enumerate() {
                        let (_, _, has_t0, env_peak, g) = dry_cache[s_idx];
                        let voice_bit = 1u8 << (g.role_ch & 0x07);
                        let s = &samples[s_idx];
                        for f_idx in 0..n_f {
                            b_frames.push(resolve_filter_frames_for_sample(
                                &filter_frame_cache[f_idx],
                                &filters[f_idx],
                                voice_bit,
                                nf,
                                s.midi_pitch,
                                renderer,
                            ));
                            b_dry_idx.push(local_d as i32);
                            b_ep.push(env_peak);
                            b_trim.push(has_t0);
                            b_pitches.push(s.midi_pitch);
                            b_gates.push(Some(s.gate_sec as f64));
                            let f_opt = if filters[f_idx].filt_enabled != 0 {
                                Some(&filters[f_idx])
                            } else {
                                None
                            };
                            b_flags.push(
                                ref_feats
                                    .get(s_idx)
                                    .map_or(if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                                        candidate_patch_flags(g, f_opt, rf, fast_f1)
                                    }),
                            );
                        }
                    }

                    match cuda.apply_multi_dry_filter_grid_features_batch(
                        &crate::cuda_backend::MultiDryFilterInputs {
                            dry_wavs: &local_dry_refs,
                            dry_indices: &b_dry_idx,
                            env_peaks: &b_ep,
                            trim_f0_per_job: &b_trim,
                            midi_pitches: &b_pitches,
                            gate_secs: &b_gates,
                            filter_frames: &b_frames,
                        },
                        Some(&b_flags),
                        fused_batch_cfg(renderer, nf, n_out_common, aa_decimation),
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
                            compute_patch_loss_ms(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness, ms_val)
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
            let mut per_sample_raw_peaks: Vec<Vec<f32>> = Vec::with_capacity(samples.len());
            let mut cuda_ok = true;
            for (s_idx, (ref dry, n_frames, has_t0, env_peak, g)) in dry_cache.iter().enumerate() {
                let voice_bit = 1u8 << (g.role_ch & 0x07);
                let filter_frames: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                    .iter()
                    .map(|fspec| {
                        let voice_filtered =
                            crate::sid_model::filter_is_active_for_voice_bit(fspec, voice_bit);
                        if voice_filtered {
                            let (cut, res, mut fmode) = renderer.compute_filter_frames_raw(
                                Some(fspec),
                                *n_frames,
                                samples[s_idx].midi_pitch,
                            );
                            crate::sid_model::normalize_fmode_for_single_voice(&mut fmode, voice_bit);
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
                let cfg = fused_batch_cfg(renderer, *n_frames, n_out_samples, aa_decimation);
                if use_stage2b {
                    match cuda.apply_filter_grid_features_batch(
                        dry,
                        &filter_frames,
                        crate::cuda_backend::SingleDryFilterMeta {
                            midi_pitch: samples[s_idx].midi_pitch,
                            gate_sec: Some(samples[s_idx].gate_sec as f64),
                            env_peak: *env_peak,
                            trim_test_f0: *has_t0,
                        },
                        cfg,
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
                match cuda.apply_filter_grid_batch(dry, &filter_frames, *has_t0, cfg) {
                    Ok((wavs, raw_pks)) => {
                        per_sample_wavs.push(wavs);
                        per_sample_raw_peaks.push(raw_pks);
                    }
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
                    compute_patch_loss_ms(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness, ms_val)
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
                    let f_opt = active_filter_opt(&filters[f_idx]);
                    for (i, s) in samples.iter().enumerate() {
                        let env_peak = dry_cache[i].3;
                        let flags = ref_feats
                            .get(i)
                            .map_or(if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                                candidate_patch_flags(dry_cache[i].4, f_opt, rf, fast_f1)
                            });
                        cand_feats.push(compute_audio_features_with_peak(
                            &per_sample_wavs[i][f_idx],
                            renderer.sr,
                            s.midi_pitch,
                            Some(s.gate_sec as f64),
                            env_peak,
                            Some(per_sample_raw_peaks[i][f_idx]),
                            flags,
                        ));
                    }
                    compute_patch_loss_ms(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness, ms_val)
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
        let f_opt = active_filter_opt(fspec);
        for (i, s) in samples.iter().enumerate() {
            let (ref dry, n_frames, has_t0, env_peak, g) = dry_cache[i];
            let (wav, raw_peak) = renderer.apply_filter_to_dry_ex_with_peak(
                dry,
                n_frames,
                has_t0,
                Some(fspec),
                g.role_ch,
                true,
                aa_decimation,
                s.midi_pitch,
                true,
            );
            let flags = ref_feats
                .get(i)
                .map_or(if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                    candidate_patch_flags(g, f_opt, rf, fast_f1)
                });
            cand_feats.push(compute_audio_features_with_peak(
                &wav,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                env_peak,
                Some(raw_peak),
                flags,
            ));
        }
        compute_patch_loss_ms(ref_feats, &cand_feats, dry_cache[0].4, &dyns, brightness, ms_val)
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
    pub has_rm_cand: u8,
    pub _pad1: [u8; 2],
    pub v3_genome: SidGenome,
    pub v3_filter: FilterSpec,
    pub v3_loss: f32,
    pub rm_cand_genome: SidGenome,
    pub rm_cand_filter: FilterSpec,
    pub rm_cand_loss: f32,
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

fn build_preferred_filter_grid_for_refs(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    is_6581: bool,
) -> Vec<FilterSpec> {
    let mut grid = build_preferred_filter_grid();
    if samples.is_empty() || ref_feats.is_empty() {
        return grid;
    }
    let mut seen: HashSet<(u8, u8, u8, u8, u8, u8)> = grid
        .iter()
        .map(|f| {
            (
                f.filt_mode,
                f.filt_cutoff,
                f.filt_res,
                f.filt_env_ticks,
                f.filt_stage2_delay,
                f.ft_len,
            )
        })
        .collect();
    let mut push_unique = |mode: u8, cut_hz: f32, res: u8| {
        let cut = hz_to_gt2_cutoff_byte(cut_hz.clamp(60.0, 12000.0), is_6581);
        let key = (mode, cut, res, 0u8, 0u8, 0u8);
        if seen.insert(key) {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: mode,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    };

    for (sample, rf) in samples.iter().zip(ref_feats.iter()) {
        let h1 = 0.45 * rf.sust_harm_early[0] + 0.55 * rf.sust_harm_late[0];
        let h2 = 0.45 * rf.sust_harm_early[1] + 0.55 * rf.sust_harm_late[1];
        if h1 + 0.15 < h2 {
            let f0_hz = 440.0f32 * 2.0f32.powf((sample.midi_pitch as f32 - 69.0) / 12.0);
            let f_h2 = 2.0 * f0_hz;
            let mut best_h = 1usize;
            let mut best_hv = h2;
            for h in 2..16 {
                let hv = 0.45 * rf.sust_harm_early[h] + 0.55 * rf.sust_harm_late[h];
                if hv > best_hv {
                    best_hv = hv;
                    best_h = h;
                }
            }
            let f_formant = ((best_h + 1) as f32) * f0_hz;
            let mut best_b = 0usize;
            let mut best_eb = f32::NEG_INFINITY;
            for b in 0..24 {
                let eb = 0.45 * rf.sust_erb_early[b] + 0.55 * rf.sust_erb_late[b];
                if eb > best_eb {
                    best_eb = eb;
                    best_b = b;
                }
            }
            let f_erb = 0.5
                * (crate::sid_model::ERB_BAND_EDGES[best_b]
                    + crate::sid_model::ERB_BAND_EDGES[best_b + 1]) as f32;

            for &hp_hz in &[1.55 * f0_hz, f_h2, f_formant.min(f_h2 * 1.5)] {
                for &res in &[2u8, 5, 9] {
                    push_unique(0xC0, hp_hz, res);
                }
            }
            for &bp_hz in &[f_h2, f_formant, f_erb] {
                for &res in &[3u8, 6, 10] {
                    push_unique(0xA0, bp_hz, res);
                }
            }
        }
    }
    grid
}

#[allow(clippy::too_many_arguments)]
pub(super) fn try_eval_analytic_8580_filter_grid(
    cuda: &crate::cuda_backend::CudaResidEngine,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    filter_bases: &[SidGenome],
    filters: &[FilterSpec],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
    fast_f1: bool,
) -> Option<(Vec<(usize, usize, f32)>, Vec<(usize, usize, f32)>)> {
    let n_b = filter_bases.len();
    let n_f = filters.len();
    let n_s = samples.len();
    if renderer.is_6581
        || n_b == 0
        || n_f < 32
        || n_s == 0
        || !cuda.has_analytic_filter_gpu()
        || !cuda.has_gpu_loss_eval()
    {
        return None;
    }
    let ref_h = try_upload_ref_handle(ref_feats)?;

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let build_vf = |bg: &SidGenome| -> Vec<crate::sid_model::VoiceFrameSequence> {
        samples
            .iter()
            .map(|s| {
                renderer.build_voice_frames_ex(
                    bg,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    0.0,
                )
            })
            .collect()
    };
    let vf_caches: Vec<Vec<crate::sid_model::VoiceFrameSequence>> = if use_par && n_b > 1 {
        filter_bases.par_iter().map(build_vf).collect()
    } else {
        filter_bases.iter().map(build_vf).collect()
    };

    let min_nf = vf_caches.iter().flatten().map(|vf| vf.n_frames.max(1)).min().unwrap_or(1);
    let max_nf = vf_caches.iter().flatten().map(|vf| vf.n_frames.max(1)).max().unwrap_or(1);
    if max_nf > 256 || (max_nf - min_nf) > 2 {
        return None;
    }
    let nf_common = max_nf;
    let n_out_common = nf_common.checked_mul(renderer.samples_per_frame)?;
    if n_out_common == 0 {
        return None;
    }
    trace_gpu_dispatch(&GPU_ANALYTIC_DISPATCH_COUNT, "try_eval_analytic_8580_filter_grid", n_b * n_f * n_s, min_nf, max_nf);

    let mut dry_jobs = Vec::with_capacity(n_b * n_s);
    for b_idx in 0..n_b {
        for s_idx in 0..n_s {
            dry_jobs.push(build_gpu_note_job_with_filter(
                &vf_caches[b_idx][s_idx],
                &filter_bases[b_idx],
                None,
                renderer,
                true,
                samples[s_idx].midi_pitch,
            ));
        }
    }

    let vram_dry = cuda
        .render_dry_batch_to_vram(
            &dry_jobs,
            crate::cuda_backend::FusedBatchConfig {
                is_6581: false,
                peak_norm: false,
                ..fused_batch_cfg(renderer, nf_common, n_out_common, aa_decim)
            },
        )
        .ok()?;
    let dry_stft = cuda
        .extract_stft_bank_from_vram(&vram_dry, nf_common, renderer.samples_per_frame, n_out_common)
        .ok()?;
    drop(vram_dry);

    let total_pairs = n_b * n_f;
    let total_jobs = total_pairs * n_s;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let ms_val = ms_u8(multispeed);

    let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
        .iter()
        .map(|fs| {
            if fs.filt_enabled != 0 {
                let (cut, res, fmode) = renderer.compute_filter_frames_raw(Some(fs), nf_common, 60);
                (cut, res, fmode, true)
            } else {
                (vec![0xFF; nf_common], vec![0; nf_common], vec![0x90; nf_common], false)
            }
        })
        .collect();

    let mut dry_indices = Vec::with_capacity(total_jobs);
    let mut filter_frames = Vec::with_capacity(total_jobs);
    let mut pitches = Vec::with_capacity(total_jobs);
    let mut gates = Vec::with_capacity(total_jobs);
    let mut pair_genomes = Vec::with_capacity(total_pairs);
    for b_idx in 0..n_b {
        let voice_bit = 1u8 << (filter_bases[b_idx].role_ch & 0x07);
        for f_idx in 0..n_f {
            pair_genomes.push(filter_bases[b_idx]);
            let base_ff = &filter_frame_cache[f_idx];
            for s_idx in 0..n_s {
                dry_indices.push((b_idx * n_s + s_idx) as i32);
                filter_frames.push(resolve_filter_frames_for_sample(
                    base_ff,
                    &filters[f_idx],
                    voice_bit,
                    nf_common,
                    samples[s_idx].midi_pitch,
                    renderer,
                ));
                pitches.push(samples[s_idx].midi_pitch);
                gates.push(Some(samples[s_idx].gate_sec as f64));
            }
        }
    }

    let analytic_fast_f1 = gate_batch_fast_f1(fast_f1, &pair_genomes, ref_feats);
    let analytic_losses = cuda
        .eval_analytic_8580_filter_grid_losses(
            &crate::cuda_backend::AnalyticFilterGridInputs {
                dry_bank: &dry_stft,
                dry_indices: &dry_indices,
                filter_frames: &filter_frames,
                midi_pitches: &pitches,
                gate_secs: &gates,
                n_frames: nf_common,
                peak_norm: true,
            },
            &crate::cuda_backend::MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &pair_genomes,
                sample_dyns: &dyns,
                patch_flags: None,
                loss_cfg: crate::cuda_backend::LossEvalConfig {
                    brightness,
                    multispeed: ms_val,
                    include_fine_am: false,
                    fast_f1_loss: analytic_fast_f1,
                },
            },
        )
        .ok()?;
    drop(dry_stft);
    if analytic_losses.len() != total_pairs {
        return None;
    }

    // Select Top-24 overall + Top-3 per base + Top-1 per distinct (mode, stage2>0), deduplicated.
    let mut ranked: Vec<(f32, usize)> = analytic_losses
        .iter()
        .copied()
        .enumerate()
        .map(|(idx, l)| (l, idx))
        .collect();
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));

    let mut finalist_set: BTreeSet<usize> = BTreeSet::new();
    for &(_, p_idx) in ranked.iter().take(24) {
        finalist_set.insert(p_idx);
    }
    let mut per_base_counts = vec![0usize; n_b];
    let mut seen_mode_buckets: HashSet<(u8, bool)> = HashSet::new();
    for &(_, p_idx) in &ranked {
        let b_idx = p_idx / n_f;
        let f_idx = p_idx % n_f;
        if per_base_counts[b_idx] < 3 {
            per_base_counts[b_idx] += 1;
            finalist_set.insert(p_idx);
        }
        let fs = &filters[f_idx];
        let bucket = (fs.filt_mode, fs.filt_stage2_delay > 0);
        if seen_mode_buckets.insert(bucket) {
            finalist_set.insert(p_idx);
        }
        if per_base_counts.iter().all(|&c| c >= 3) && seen_mode_buckets.len() >= 12 {
            break;
        }
    }

    let finalists: Vec<usize> = finalist_set.into_iter().collect();
    let n_fin = finalists.len();
    let fin_total_jobs = n_fin * n_s;
    let fin_genomes: Vec<SidGenome> = finalists
        .iter()
        .map(|&p_idx| filter_bases[p_idx / n_f])
        .collect();
    let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &fin_genomes, ref_feats);
    let mut fin_jobs = Vec::with_capacity(fin_total_jobs);
    let mut fin_pitches = Vec::with_capacity(fin_total_jobs);
    let mut fin_gates = Vec::with_capacity(fin_total_jobs);
    let mut fin_flags = Vec::with_capacity(fin_total_jobs);

    for &p_idx in &finalists {
        let b_idx = p_idx / n_f;
        let f_idx = p_idx % n_f;
        let f_opt = if filters[f_idx].filt_enabled != 0 {
            Some(&filters[f_idx])
        } else {
            None
        };
        for s_idx in 0..n_s {
            let job_i = fin_jobs.len();
            fin_jobs.push((
                job_i,
                build_gpu_note_job_with_filter(
                    &vf_caches[b_idx][s_idx],
                    &filter_bases[b_idx],
                    f_opt,
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
                ),
            ));
            fin_pitches.push(samples[s_idx].midi_pitch);
            fin_gates.push(Some(samples[s_idx].gate_sec as f64));
            fin_flags.push(
                ref_feats
                    .get(s_idx)
                    .map_or(if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                        candidate_patch_flags(&filter_bases[b_idx], f_opt, rf, batch_fast_f1)
                    }),
            );
        }
    }

    let fin_losses: Vec<f32> = try_eval_note_losses_cuda(
        &fin_jobs,
        &ref_h,
        &fin_genomes,
        &fin_pitches,
        &fin_gates,
        &dyns,
        Some(&fin_flags),
        renderer,
        aa_decim,
        brightness,
        ms_val,
        false,
        batch_fast_f1,
    )
    .or_else(|| {
        let feats = try_render_note_features_cuda_with_flags(
            &fin_jobs,
            &fin_pitches,
            &fin_gates,
            Some(&fin_flags),
            renderer,
            aa_decim,
        )?;
        Some(
            (0..n_fin)
                .map(|i| {
                    let b_idx = finalists[i] / n_f;
                    let base = i * n_s;
                    compute_patch_loss_ms(
                        ref_feats,
                        &feats[base..base + n_s],
                        &filter_bases[b_idx],
                        &dyns,
                        brightness,
                        ms_val,
                    )
                })
                .collect(),
        )
    })?;

    if fin_losses.len() != n_fin {
        return None;
    }

    let mut is_fin = vec![false; total_pairs];
    let mut final_losses = analytic_losses;
    let mut min_exact = f32::INFINITY;
    let mut exact_verified = Vec::with_capacity(n_fin);
    for (&p_idx, &exact_l) in finalists.iter().zip(&fin_losses) {
        is_fin[p_idx] = true;
        final_losses[p_idx] = exact_l;
        exact_verified.push((p_idx / n_f, p_idx % n_f, exact_l));
        if exact_l.is_finite() && exact_l < min_exact {
            min_exact = exact_l;
        }
    }
    if min_exact.is_finite() {
        let floor_non_fin = min_exact + 1e-3;
        for (p_idx, l) in final_losses.iter_mut().enumerate() {
            if !is_fin[p_idx] {
                *l = l.max(floor_non_fin);
            }
        }
    }

    let all_scored = final_losses
        .into_iter()
        .enumerate()
        .map(|(pair_idx, l)| (pair_idx / n_f, pair_idx % n_f, l))
        .collect();
    Some((all_scored, exact_verified))
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_multi_genome_filter_grid_ms_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    filter_bases: &[SidGenome],
    filters: &[FilterSpec],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    max_inner_threads: u8,
    fast_f1: bool,
) -> Vec<(usize, usize, f32)> {
    eval_multi_genome_filter_grid_verified_ms_ex(
        samples,
        ref_feats,
        filter_bases,
        filters,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        max_inner_threads,
        fast_f1,
    )
    .0
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_multi_genome_filter_grid_verified_ms_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    filter_bases: &[SidGenome],
    filters: &[FilterSpec],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    max_inner_threads: u8,
    fast_f1: bool,
) -> (Vec<(usize, usize, f32)>, Option<Vec<(usize, usize, f32)>>) {
    let n_b = filter_bases.len();
    let n_f = filters.len();
    let n_s = samples.len();
    if n_b == 0 || n_f == 0 || n_s == 0 {
        return (Vec::new(), None);
    }
    let use_par = should_use_rayon(max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let ms_val = ms_u8(multispeed);
    let total_pairs = n_b.saturating_mul(n_f);
    let total_note_jobs = total_pairs.saturating_mul(n_s);
    report_subprogress(SUBSTAGE_FILTER_GRID, 15, 1, 1, f32::INFINITY);

    if total_note_jobs >= crate::cuda_backend::cuda_batch_threshold() {
        if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
            if let Some((analytic_res, exact_verified)) = try_eval_analytic_8580_filter_grid(
                cuda,
                samples,
                ref_feats,
                filter_bases,
                filters,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                fast_f1,
            ) {
                return (analytic_res, Some(exact_verified));
            }
            if n_f >= 4 && cuda.has_gpu_feature_extraction() {
                let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                let dry_caches: Vec<(Vec<f32>, usize, bool, f32)> = if use_par {
                    (0..(n_b * n_s))
                        .into_par_iter()
                        .map(|idx| {
                            let b_idx = idx / n_s;
                            let s_idx = idx % n_s;
                            let s = &samples[s_idx];
                            renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                                &filter_bases[b_idx],
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                0.0,
                                aa_decim,
                                None,
                                exact_sec,
                            )
                        })
                        .collect()
                } else {
                    (0..(n_b * n_s))
                        .map(|idx| {
                            let b_idx = idx / n_s;
                            let s_idx = idx % n_s;
                            let s = &samples[s_idx];
                            renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                                &filter_bases[b_idx],
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                0.0,
                                aa_decim,
                                None,
                                exact_sec,
                            )
                        })
                        .collect()
                };

                let os = if aa_decim { 4usize } else { 1usize };
                let mut nf_buckets: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
                for (d_idx, dc) in dry_caches.iter().enumerate() {
                    nf_buckets.entry(dc.1.max(1)).or_default().push(d_idx);
                }
                if nf_buckets.len() == 1 && cuda.has_gpu_loss_eval() {
                    if let Some(ref_h) = try_upload_ref_handle(ref_feats) {
                        let (&nf, d_indices) = nf_buckets.iter().next().unwrap();
                        let n_out_common = dry_caches[0].0.len() / os;
                        let same_out_len = n_out_common > 0
                            && d_indices.iter().all(|&d_idx| dry_caches[d_idx].0.len() / os == n_out_common);
                        if same_out_len {
                            let local_dry_refs: Vec<&[f32]> =
                                dry_caches.iter().map(|dc| dc.0.as_slice()).collect();
                            let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = filters
                                .iter()
                                .map(|fs| {
                                    if fs.filt_enabled != 0 {
                                        let (cut, res, fmode) =
                                            renderer.compute_filter_frames_raw(Some(fs), nf, 60);
                                        (cut, res, fmode, true)
                                    } else {
                                        (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                                    }
                                })
                                .collect();
                            let mut grid_genomes = Vec::with_capacity(total_pairs);
                            for b_idx in 0..n_b {
                                for _ in 0..n_f {
                                    grid_genomes.push(filter_bases[b_idx]);
                                }
                            }
                            let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &grid_genomes, ref_feats);
                            let mut b_frames = Vec::with_capacity(total_note_jobs);
                            let mut b_dry_idx = Vec::with_capacity(total_note_jobs);
                            let mut b_ep = Vec::with_capacity(total_note_jobs);
                            let mut b_trim = Vec::with_capacity(total_note_jobs);
                            let mut b_pitches = Vec::with_capacity(total_note_jobs);
                            let mut b_gates = Vec::with_capacity(total_note_jobs);
                            let mut b_flags = Vec::with_capacity(total_note_jobs);
                            for b_idx in 0..n_b {
                                let voice_bit = 1u8 << (filter_bases[b_idx].role_ch & 0x07);
                                for f_idx in 0..n_f {
                                    let f_opt = if filters[f_idx].filt_enabled != 0 {
                                        Some(&filters[f_idx])
                                    } else {
                                        None
                                    };
                                    for (s_idx, s) in samples.iter().enumerate() {
                                        let d_idx = b_idx * n_s + s_idx;
                                        b_frames.push(resolve_filter_frames_for_sample(
                                            &filter_frame_cache[f_idx],
                                            &filters[f_idx],
                                            voice_bit,
                                            nf,
                                            s.midi_pitch,
                                            renderer,
                                        ));
                                        b_dry_idx.push(d_idx as i32);
                                        b_ep.push(dry_caches[d_idx].3);
                                        b_trim.push(dry_caches[d_idx].2);
                                        b_pitches.push(s.midi_pitch);
                                        b_gates.push(Some(s.gate_sec as f64));
                                        b_flags.push(
                                            ref_feats
                                                .get(s_idx)
                                                .map_or(if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                                                    candidate_patch_flags(&filter_bases[b_idx], f_opt, rf, batch_fast_f1)
                                                }),
                                        );
                                    }
                                }
                            }
                            if let Ok(losses) = cuda.apply_multi_dry_filter_grid_losses_batch(
                                &crate::cuda_backend::MultiDryFilterInputs {
                                    dry_wavs: &local_dry_refs,
                                    dry_indices: &b_dry_idx,
                                    env_peaks: &b_ep,
                                    trim_f0_per_job: &b_trim,
                                    midi_pitches: &b_pitches,
                                    gate_secs: &b_gates,
                                    filter_frames: &b_frames,
                                },
                                &crate::cuda_backend::MelodicLossInputs {
                                    ref_handle: &ref_h,
                                    genomes: &grid_genomes,
                                    sample_dyns: &dyns,
                                    patch_flags: Some(&b_flags),
                                    loss_cfg: crate::cuda_backend::LossEvalConfig {
                                        brightness,
                                        multispeed: ms_val,
                                        include_fine_am: false,
                                        fast_f1_loss: batch_fast_f1,
                                    },
                                },
                                fused_batch_cfg(renderer, nf, n_out_common, aa_decim),
                            ) {
                                let res = losses
                                    .into_iter()
                                    .enumerate()
                                    .map(|(pair_idx, l)| (pair_idx / n_f, pair_idx % n_f, l))
                                    .collect();
                                return (res, None);
                            }
                        }
                    }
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
                                    renderer.compute_filter_frames_raw(Some(fs), nf, 60);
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
                    let mut b_flags = Vec::with_capacity(bucket_jobs);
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
                            b_frames.push(resolve_filter_frames_for_sample(
                                &filter_frame_cache[f_idx],
                                &filters[f_idx],
                                voice_bit,
                                nf,
                                s.midi_pitch,
                                renderer,
                            ));
                            b_dry_idx.push(local_d as i32);
                            b_ep.push(ep);
                            b_trim.push(ht0);
                            b_pitches.push(s.midi_pitch);
                            b_gates.push(Some(s.gate_sec as f64));
                            let f_opt = if filters[f_idx].filt_enabled != 0 {
                                Some(&filters[f_idx])
                            } else {
                                None
                            };
                            b_flags.push(
                                ref_feats
                                    .get(s_idx)
                                    .map_or(if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                                        candidate_patch_flags(&filter_bases[b_idx], f_opt, rf, fast_f1)
                                    }),
                            );
                            b_job_orig.push(orig_job_i);
                        }
                    }

                    match cuda.apply_multi_dry_filter_grid_features_batch(
                        &crate::cuda_backend::MultiDryFilterInputs {
                            dry_wavs: &local_dry_refs,
                            dry_indices: &b_dry_idx,
                            env_peaks: &b_ep,
                            trim_f0_per_job: &b_trim,
                            midi_pitches: &b_pitches,
                            gate_secs: &b_gates,
                            filter_frames: &b_frames,
                        },
                        Some(&b_flags),
                        fused_batch_cfg(renderer, nf, n_out_common, aa_decim),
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
                            let loss = compute_patch_loss_ms(
                                ref_feats,
                                &feats_vec[base..base + n_s],
                                &filter_bases[b_idx],
                                &dyns,
                                brightness,
                                ms_val,
                            );
                            (b_idx, f_idx, loss)
                        };
                        let res: Vec<(usize, usize, f32)> = if use_par {
                            (0..total_pairs).into_par_iter().map(score_pair).collect()
                        } else {
                            (0..total_pairs).map(score_pair).collect()
                        };
                        return (res, None);
                    }
                }
            }

            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let build_vf = |bg: &SidGenome| -> Vec<crate::sid_model::VoiceFrameSequence> {
            samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        bg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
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
                            samples[s_idx].midi_pitch,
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
                                samples[s_idx].midi_pitch,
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
        let pair_genomes: Vec<SidGenome> = (0..total_pairs)
            .map(|pair_idx| filter_bases[pair_idx / n_f])
            .collect();
        let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &pair_genomes, ref_feats);
        let job_flags: Vec<u32> = (0..total_note_jobs)
            .map(|job_i| {
                let pair_idx = job_i / n_s;
                let b_idx = pair_idx / n_f;
                let f_idx = pair_idx % n_f;
                let s_idx = job_i % n_s;
                let f_opt = if filters[f_idx].filt_enabled != 0 {
                    Some(&filters[f_idx])
                } else {
                    None
                };
                ref_feats
                    .get(s_idx)
                    .map_or(if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                        candidate_patch_flags(&filter_bases[b_idx], f_opt, rf, batch_fast_f1)
                    })
            })
            .collect();
        if let Some(losses) = try_upload_ref_handle(ref_feats).and_then(|ref_h| {
            try_eval_note_losses_cuda(
                &jobs_with_idx,
                &ref_h,
                &pair_genomes,
                &job_pitches,
                &job_gates,
                &dyns,
                Some(&job_flags),
                renderer,
                aa_decim,
                brightness,
                ms_val,
                false,
                batch_fast_f1,
            )
        }) {
            let res = losses
                .into_iter()
                .enumerate()
                .map(|(pair_idx, l)| (pair_idx / n_f, pair_idx % n_f, l))
                .collect();
            return (res, None);
        }
        if let Some(all_feats) = try_render_note_features_cuda_with_flags(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            Some(&job_flags),
            renderer,
            aa_decim,
        ) {
            let score_pair = |pair_idx: usize| -> (usize, usize, f32) {
                let b_idx = pair_idx / n_f;
                let f_idx = pair_idx % n_f;
                let base = pair_idx * n_s;
                let loss = compute_patch_loss_ms(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    &filter_bases[b_idx],
                    &dyns,
                    brightness,
                    ms_val,
                );
                (b_idx, f_idx, loss)
            };
            let res: Vec<(usize, usize, f32)> = if use_par {
                (0..total_pairs).into_par_iter().map(score_pair).collect()
            } else {
                (0..total_pairs).map(score_pair).collect()
            };
            return (res, None);
        }

        if let Some((wavs, eps, raw_pks)) = try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim) {
            let score_pair = |pair_idx: usize| -> (usize, usize, f32) {
                let b_idx = pair_idx / n_f;
                let f_idx = pair_idx % n_f;
                let base = pair_idx * n_s;
                let mut cand_feats = Vec::with_capacity(n_s);
                for (i, s) in samples.iter().enumerate() {
                    cand_feats.push(compute_audio_features_with_peak(
                        &wavs[base + i],
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        eps[base + i],
                        Some(raw_pks[base + i]),
                        job_flags[base + i],
                    ));
                }
                let loss = compute_patch_loss_ms(
                    ref_feats,
                    &cand_feats,
                    &filter_bases[b_idx],
                    &dyns,
                    brightness,
                    ms_val,
                );
                (b_idx, f_idx, loss)
            };
            let res: Vec<(usize, usize, f32)> = if use_par {
                (0..total_pairs).into_par_iter().map(score_pair).collect()
            } else {
                (0..total_pairs).map(score_pair).collect()
            };
            return (res, None);
        }
        }
    }

    let mut out = Vec::with_capacity(total_pairs);
    for (b_idx, bg) in filter_bases.iter().enumerate() {
        let losses = eval_filter_grid_ms_ex(
            samples,
            ref_feats,
            std::slice::from_ref(bg),
            filters,
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            max_inner_threads,
            fast_f1,
        );
        for (f_idx, fl) in losses.into_iter().enumerate() {
            out.push((b_idx, f_idx, fl));
        }
    }
    (out, None)
}

#[allow(clippy::too_many_arguments)]
fn sweep_filter_keytrack(
    best_fg: &SidGenome,
    mut best_ff: FilterSpec,
    mut best_fl: f32,
    gf_cache: &mut HashMap<GenomeFilterCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> (FilterSpec, f32) {
    if best_ff.filt_enabled == 0 || !best_fl.is_finite() {
        return (best_ff, best_fl);
    }
    let base_res = best_ff.filt_res & 0x0F;
    let cur_kt = (best_ff.filt_res >> 4) & 0x0F;
    let mut uncached_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(3);
    let mut seen = HashSet::new();
    for &kt_idx in &[0u8, 2u8, 4u8] {
        if kt_idx == cur_kt {
            continue;
        }
        let mut f = best_ff;
        f.filt_res = (kt_idx << 4) | base_res;
        let key = genome_filter_cache_key(best_fg, active_filter_opt(&f), voices_mode, multispeed);
        if let Some(&cached_l) = gf_cache.get(&key) {
            if cached_l.is_finite() && cached_l < best_fl {
                best_fl = cached_l;
                best_ff = f;
            }
        } else if seen.insert(key) {
            uncached_pairs.push((*best_fg, f));
        }
    }
    if !uncached_pairs.is_empty() {
        let losses = eval_genome_filter_pairs_ms_ex(
            &uncached_pairs,
            samples,
            ref_feats,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        );
        for (fl, (_, fspec)) in losses.into_iter().zip(uncached_pairs.into_iter()) {
            let key = genome_filter_cache_key(best_fg, active_filter_opt(&fspec), voices_mode, multispeed);
            gf_cache.insert(key, fl);
            if fl.is_finite() && fl < best_fl {
                best_fl = fl;
                best_ff = fspec;
            }
        }
    }
    (best_ff, best_fl)
}

pub(super) fn polish_filtered_pair(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_l: f32,
    gf_cache: &mut HashMap<GenomeFilterCacheKey, f32>,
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
    let ms = multispeed.max(0);
    gf_cache
        .entry(genome_filter_cache_key(
            &best_g,
            active_filter_opt(&best_f),
            voices_mode,
            multispeed,
        ))
        .or_insert(best_l);

    let eval_f_cands = |f_cands: Vec<FilterSpec>,
                        cur_g: &SidGenome,
                        cur_f: &mut FilterSpec,
                        cur_l: &mut f32,
                        cache: &mut HashMap<GenomeFilterCacheKey, f32>| {
        if f_cands.is_empty() {
            return;
        }
        let mut uncached_f = Vec::with_capacity(f_cands.len());
        let mut seen = HashSet::new();
        for fspec in f_cands {
            let key = genome_filter_cache_key(cur_g, active_filter_opt(&fspec), voices_mode, multispeed);
            if let Some(&cached_l) = cache.get(&key) {
                if cached_l < *cur_l {
                    *cur_l = cached_l;
                    *cur_f = fspec;
                }
                continue;
            }
            if seen.insert(key) {
                uncached_f.push(fspec);
            }
        }
        if uncached_f.is_empty() {
            return;
        }
        let losses = eval_filter_grid_ms_ex(
            samples,
            ref_feats,
            std::slice::from_ref(cur_g),
            &uncached_f,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
            false,
        );
        for (fl, fspec) in losses.into_iter().zip(uncached_f.into_iter()) {
            let key = genome_filter_cache_key(cur_g, active_filter_opt(&fspec), voices_mode, multispeed);
            cache.insert(key, fl);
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

    if coalesce_cuda {
        // All-Axis 1-Shot Coalesced Block-Coordinate Polish over (SidGenome, FilterSpec) pairs.
        for _round in 0..3 {
            let mut all_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(140);
            if best_f.filt_enabled != 0 {
                for &m in &[0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0] {
                    if m != best_f.filt_mode {
                        let mut f = best_f;
                        f.filt_mode = m;
                        all_pairs.push((best_g, f));
                    }
                }
                for &dc in &[
                    -32i32, -24, -16, -12, -8, -6, -4, -3, -2, -1, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32,
                ] {
                    let mut f = best_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                    all_pairs.push((best_g, f));
                }
                let kt_nibble = best_f.filt_res & 0xF0;
                for r in 0u8..=15u8 {
                    if r != (best_f.filt_res & 0x0F) {
                        let mut f = best_f;
                        f.filt_res = kt_nibble | r;
                        all_pairs.push((best_g, f));
                    }
                }
                if best_f.filt_env_ticks > 0 {
                    for ds in [-24i32, -12, 12, 24] {
                        let mut f = best_f;
                        f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
                        all_pairs.push((best_g, f));
                    }
                    for &step in &[-14i8, -11, -8, -5, -3, 3, 6, 10] {
                        let mut f = best_f;
                        f.filt_env_step = step;
                        all_pairs.push((best_g, f));
                    }
                    for &ticks in &[8u8, 14, 20, 28] {
                        let mut f = best_f;
                        f.filt_env_ticks = ticks;
                        all_pairs.push((best_g, f));
                    }
                }
            }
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
                    c.ad = (((base_a + da).clamp(0, 11) as u8) << 4)
                        | ((base_d + dd).clamp(0, 15) as u8);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    all_pairs.push((c, best_f));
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
                all_pairs.push((c, best_f));
            }
            for dr in -2i32..=2 {
                if dr == 0 {
                    continue;
                }
                let mut c = best_g;
                c.sr = (best_g.sr & 0xF0) | ((base_r + dr).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut c, ms);
                clamp_cmd_setsr_invariant(&mut c);
                all_pairs.push((c, best_f));
            }
            if genome_has_mod_bits(&best_g) {
                for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
                    let mut c = best_g;
                    c.ring_mod_ratio =
                        (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                    all_pairs.push((c, best_f));
                }
                if best_g.wt_wave[0] < 0xF0 && (best_g.wt_wave[0] & 0x06) != 0 {
                    for &n_off in &[0x00u8, 0x0C] {
                        if n_off != best_g.wt_note[0] {
                            let mut c = best_g;
                            c.wt_note[0] = n_off;
                            all_pairs.push((c, best_f));
                        }
                    }
                }
            }
            if genome_uses_pulse(&best_g) {
                for &dp in &[-192i32, -96, -64, -32, -16, 16, 32, 64, 96, 192] {
                    let mut c = best_g;
                    c.pt_init = ((c.pt_init as i32) + dp).clamp(0x0040, 0x0FC0) as u16;
                    sanitize_pulsetable(&mut c);
                    all_pairs.push((c, best_f));
                }
            }

            let mut uncached_pairs = Vec::with_capacity(all_pairs.len());
            let mut seen = HashSet::new();
            let mut round_best_l = best_l;
            let mut round_best_g = best_g;
            let mut round_best_f = best_f;
            let mut best_f_only: (f32, Option<FilterSpec>) = (best_l, None);
            let mut best_g_only: (f32, Option<SidGenome>) = (best_l, None);
            for (cg, cf) in &all_pairs {
                let key = genome_filter_cache_key(cg, active_filter_opt(cf), voices_mode, multispeed);
                if let Some(&cl) = gf_cache.get(&key) {
                    if cl < round_best_l {
                        round_best_l = cl;
                        round_best_g = *cg;
                        round_best_f = *cf;
                    }
                    if *cg == best_g && cl < best_f_only.0 {
                        best_f_only = (cl, Some(*cf));
                    }
                    if *cf == best_f && cl < best_g_only.0 {
                        best_g_only = (cl, Some(*cg));
                    }
                } else if seen.insert(key) {
                    uncached_pairs.push((*cg, *cf));
                }
            }
            if !uncached_pairs.is_empty() {
                let losses = eval_genome_filter_pairs_ms_ex(
                    &uncached_pairs,
                    samples,
                    ref_feats,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                );
                for (fl, (cg, cf)) in losses.into_iter().zip(uncached_pairs.into_iter()) {
                    let key =
                        genome_filter_cache_key(&cg, active_filter_opt(&cf), voices_mode, multispeed);
                    gf_cache.insert(key, fl);
                    if fl < round_best_l {
                        round_best_l = fl;
                        round_best_g = cg;
                        round_best_f = cf;
                    }
                    if cg == best_g && fl < best_f_only.0 {
                        best_f_only = (fl, Some(cf));
                    }
                    if cf == best_f && fl < best_g_only.0 {
                        best_g_only = (fl, Some(cg));
                    }
                }
            }
            if let (Some(g_win), Some(f_win)) = (best_g_only.1, best_f_only.1) {
                let key = genome_filter_cache_key(
                    &g_win,
                    active_filter_opt(&f_win),
                    voices_mode,
                    multispeed,
                );
                let combo_l = if let Some(&cl) = gf_cache.get(&key) {
                    cl
                } else {
                    let l = eval_genome_filter_pairs_ms_ex(
                        &[(g_win, f_win)],
                        samples,
                        ref_feats,
                        voices_mode,
                        multispeed,
                        brightness,
                        renderer,
                        aa_decim,
                        use_par,
                        false,
                    )[0];
                    gf_cache.insert(key, l);
                    l
                };
                if combo_l < round_best_l {
                    round_best_l = combo_l;
                    round_best_g = g_win;
                    round_best_f = f_win;
                }
            }
            if round_best_l < best_l {
                best_l = round_best_l;
                best_g = round_best_g;
                best_f = round_best_f;
            } else {
                break;
            }
        }
        let (kt_f, kt_l) = sweep_filter_keytrack(
            &best_g,
            best_f,
            best_l,
            gf_cache,
            samples,
            ref_feats,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        return (kt_l, best_g, kt_f);
    }

    if best_f.filt_enabled != 0 {
        let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xE0]
            .iter()
            .filter(|&&m| m != best_f.filt_mode)
            .map(|&m| {
                let mut f = best_f;
                f.filt_mode = m;
                f
            })
            .collect();
        eval_f_cands(mode_cands, &best_g, &mut best_f, &mut best_l, gf_cache);

        for step in [16i32, 8, 4, 2] {
            let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut f = best_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                    f
                })
                .collect();
            eval_f_cands(cut_cands, &best_g, &mut best_f, &mut best_l, gf_cache);
        }
        let kt_nibble = best_f.filt_res & 0xF0;
        let res_cands: Vec<FilterSpec> = (0u8..=15u8)
            .map(|r| {
                let mut f = best_f;
                f.filt_res = kt_nibble | r;
                f
            })
            .collect();
        eval_f_cands(res_cands, &best_g, &mut best_f, &mut best_l, gf_cache);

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
            eval_f_cands(env_cands, &best_g, &mut best_f, &mut best_l, gf_cache);
        }
    }

    let eval_g_cands = |g_cands: Vec<SidGenome>,
                        cur_f: &FilterSpec,
                        cur_g: &mut SidGenome,
                        cur_l: &mut f32,
                        cache: &mut HashMap<GenomeFilterCacheKey, f32>| {
        if g_cands.is_empty() {
            return;
        }
        let f_opt = if cur_f.filt_enabled != 0 { Some(cur_f) } else { None };
        let mut uncached_g = Vec::with_capacity(g_cands.len());
        let mut seen = HashSet::new();
        for cg in g_cands {
            let key = genome_filter_cache_key(&cg, f_opt, voices_mode, multispeed);
            if let Some(&cached_l) = cache.get(&key) {
                if cached_l < *cur_l {
                    *cur_l = cached_l;
                    *cur_g = cg;
                }
                continue;
            }
            if seen.insert(key) {
                uncached_g.push(cg);
            }
        }
        if uncached_g.is_empty() {
            return;
        }
        let pairs: Vec<(SidGenome, FilterSpec)> =
            uncached_g.iter().map(|&cg| (cg, *cur_f)).collect();
        let losses = eval_genome_filter_pairs_ms_ex(
            &pairs,
            samples,
            ref_feats,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        );
        for (gl, gcand) in losses.into_iter().zip(uncached_g.into_iter()) {
            let key = genome_filter_cache_key(&gcand, f_opt, voices_mode, multispeed);
            cache.insert(key, gl);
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
    eval_g_cands(ad_cands, &best_f, &mut best_g, &mut best_l, gf_cache);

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
    eval_g_cands(r_cands, &best_f, &mut best_g, &mut best_l, gf_cache);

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
        eval_g_cands(rm_cands, &best_f, &mut best_g, &mut best_l, gf_cache);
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
            eval_g_cands(pw_cands, &best_f, &mut best_g, &mut best_l, gf_cache);
        }
    }

    let (kt_f, kt_l) = sweep_filter_keytrack(
        &best_g,
        best_f,
        best_l,
        gf_cache,
        samples,
        ref_feats,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    (kt_l, best_g, kt_f)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum DiffPhase {
    Attack,
    Sustain,
    Release,
}

#[derive(Clone, Copy, Debug)]
pub(super) struct DiffSpecCompass {
    pub(super) hf_bias_db: f32,
    pub(super) lf_bias_db: f32,
    pub(super) early_bias_db: f32,
    pub(super) late_bias_db: f32,
    pub(super) blue_island_hz: f64,
    pub(super) blue_island_cutoff: u8,
    pub(super) blue_island_phase: DiffPhase,
    pub(super) missing_harmonic_idx: usize,
}

pub(super) fn compute_tonal_diff_compass(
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
pub(super) fn harmonic_idx_to_wt_note(h: usize) -> u8 {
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
pub(super) fn compass_guided_polish_1v(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_l: f32,
    gf_cache: &mut HashMap<GenomeFilterCacheKey, f32>,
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
    gf_cache
        .entry(genome_filter_cache_key(
            &best_g,
            active_filter_opt(&best_f),
            1,
            multispeed,
        ))
        .or_insert(best_l);

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let render_1v_feats = |g: &SidGenome, f: &FilterSpec| -> Vec<AudioFeatures> {
        let f_opt = active_filter_opt(f);
        samples
            .iter()
            .enumerate()
            .map(|(i, s)| {
                let (wav, ep, raw_peak) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    f_opt,
                    true,
                    aa_decim,
                    None,
                    exact_sec,
                );
                let flags = ref_feats
                    .get(i)
                    .map_or(0, |rf| candidate_patch_flags(g, f_opt, rf, false));
                compute_audio_features_with_peak(
                    &wav,
                    renderer.sr,
                    s.midi_pitch,
                    Some(s.gate_sec as f64),
                    ep,
                    Some(raw_peak),
                    flags,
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
                        f.filt_res = (f.filt_res & 0xF0)
                            | (((f.filt_res & 0x0F) as i32) + dr).clamp(0, 15) as u8;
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

        let mut uncached_cands = Vec::with_capacity(cands.len());
        let mut seen = HashSet::new();
        let mut improved = false;
        for (cg, cf) in cands {
            let key = genome_filter_cache_key(&cg, active_filter_opt(&cf), 1, multispeed);
            if let Some(&cached_l) = gf_cache.get(&key) {
                if cached_l < best_l {
                    best_l = cached_l;
                    best_g = cg;
                    best_f = cf;
                    improved = true;
                }
                continue;
            }
            if seen.insert(key) {
                uncached_cands.push((cg, cf));
            }
        }
        if !uncached_cands.is_empty() {
            let losses = eval_genome_filter_pairs_ms_ex(
                &uncached_cands,
                samples,
                ref_feats,
                1,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            );
            for (fl, (cg, cf)) in losses.into_iter().zip(uncached_cands.into_iter()) {
                let key = genome_filter_cache_key(&cg, active_filter_opt(&cf), 1, multispeed);
                gf_cache.insert(key, fl);
                if fl < best_l {
                    best_l = fl;
                    best_g = cg;
                    best_f = cf;
                    improved = true;
                }
            }
        }
        if !improved {
            break;
        }
    }

    (best_l, best_g, best_f)
}

#[allow(clippy::too_many_arguments)]
/// Fast Filtered-1V refinement stage only (used by `chipforge_refine_filtered_1v_ex` FFI).
pub(crate) fn refine_filtered_1v_ex(
    dry_winner: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (bool, SidGenome, FilterSpec, f32) {
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);

    let dry_1v_loss = eval_single_genome_ms_ex(
        dry_winner,
        samples,
        ref_feats,
        None,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        false,
    );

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

    let grid = build_preferred_filter_grid_for_refs(samples, ref_feats, renderer.is_6581);
    let mut best_fg = *dry_winner;
    let mut best_ff = FilterSpec::default();
    let mut best_fl = dry_1v_loss;
    let mut best_fl2 = f32::INFINITY;
    let mut best_fg2 = best_fg;
    let mut best_ff2 = FilterSpec::default();

    let (scored_grid, verified_grid_opt) = eval_multi_genome_filter_grid_verified_ms_ex(
        samples,
        ref_feats,
        &filter_bases,
        &grid,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        opts.max_inner_threads,
        false,
    );
    let mut record_candidate = |bg: SidGenome, fspec: FilterSpec, fl: f32| {
        if fl < best_fl {
            if best_ff.filt_enabled != 0
                && (best_ff.filt_mode != fspec.filt_mode
                    || best_ff.filt_stage2_delay != fspec.filt_stage2_delay)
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
            && (fspec.filt_mode != best_ff.filt_mode
                || fspec.filt_stage2_delay != best_ff.filt_stage2_delay)
        {
            best_fl2 = fl;
            best_fg2 = bg;
            best_ff2 = fspec;
        }
    };
    for &(b_idx, f_idx, fl) in &scored_grid {
        record_candidate(filter_bases[b_idx], grid[f_idx], fl);
    }

    let mut gf_cache: HashMap<GenomeFilterCacheKey, f32> = HashMap::new();
    let cache_source = verified_grid_opt.as_deref().unwrap_or(&scored_grid);
    for &(b_idx, f_idx, fl) in cache_source {
        let key = genome_filter_cache_key(
            &filter_bases[b_idx],
            active_filter_opt(&grid[f_idx]),
            1,
            multispeed,
        );
        gf_cache.entry(key).or_insert(fl);
    }

    if opts.use_neural_seeds != 0 && !samples.is_empty() && !ref_feats.is_empty() {
        let mid_idx = samples.len().min(ref_feats.len()) / 2;
        let nn_pairs = crate::nn_seed::predict_seed_pairs_for_features(
            &ref_feats[mid_idx],
            samples[mid_idx].midi_pitch,
            multispeed.clamp(0, 255) as u8,
        );
        let mut nn_uncached: Vec<(SidGenome, FilterSpec)> = Vec::new();
        let mut seen_nn: HashSet<GenomeFilterCacheKey> = HashSet::new();
        for (mut ng, mut nf) in nn_pairs {
            if nf.filt_enabled == 0 {
                continue;
            }
            nf.filt_voice_mask = 0x07;
            if renderer.is_6581 {
                nf.filt_cutoff = crate::shared_opt::hz_to_gt2_cutoff_byte(
                    crate::sid_model::gt2_cutoff_byte_to_hz(nf.filt_cutoff as f64, false) as f32,
                    true,
                );
                if nf.filt_env_start != 0 {
                    nf.filt_env_start = crate::shared_opt::hz_to_gt2_cutoff_byte(
                        crate::sid_model::gt2_cutoff_byte_to_hz(nf.filt_env_start as f64, false) as f32,
                        true,
                    );
                }
            }
            enforce_nohr_noise_invariant(&mut ng, ms);
            crate::shared_opt::sanitize_filter_spec(&mut nf);
            if nf.filt_enabled == 0 {
                continue;
            }
            let key = genome_filter_cache_key(&ng, active_filter_opt(&nf), 1, multispeed);
            if !gf_cache.contains_key(&key) && seen_nn.insert(key) {
                nn_uncached.push((ng, nf));
            }
        }
        if !nn_uncached.is_empty() {
            let nn_losses = eval_genome_filter_pairs_ms_ex(
                &nn_uncached,
                samples,
                ref_feats,
                1,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            );
            for (fl, (bg, fspec)) in nn_losses.into_iter().zip(nn_uncached.into_iter()) {
                let key = genome_filter_cache_key(&bg, active_filter_opt(&fspec), 1, multispeed);
                gf_cache.insert(key, fl);
                record_candidate(bg, fspec, fl);
            }
        }
    }

    if best_ff.filt_enabled != 0 {
        let (pl, pg, pf) = polish_filtered_pair(
            best_fg,
            best_ff,
            best_fl,
            &mut gf_cache,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        best_fl = pl;
        best_fg = pg;
        best_ff = pf;
    }
    let (cl, cg, cf) = compass_guided_polish_1v(
        best_fg,
        best_ff,
        best_fl,
        &mut gf_cache,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    if cl < best_fl {
        best_fl = cl;
        best_fg = cg;
        best_ff = cf;
    }

    if best_ff2.filt_enabled != 0 && best_fl2.is_finite() && best_fl2 <= best_fl + 0.08 {
        let (pl2, pg2, pf2) = polish_filtered_pair(
            best_fg2,
            best_ff2,
            best_fl2,
            &mut gf_cache,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        best_fl2 = pl2;
        best_fg2 = pg2;
        best_ff2 = pf2;
        if best_fl2 < best_fl {
            best_fl = best_fl2;
            best_fg = best_fg2;
            best_ff = best_ff2;
        }
    }

    let mut sa_starts: Vec<(f32, SidGenome, FilterSpec)> = Vec::with_capacity(2);
    if best_ff.filt_enabled != 0 {
        sa_starts.push((best_fl, best_fg, best_ff));
    }
    if best_ff2.filt_enabled != 0
        && best_fl2.is_finite()
        && best_fl2 <= best_fl + 0.08
        && (best_fg2 != best_fg || best_ff2 != best_ff)
    {
        sa_starts.push((best_fl2, best_fg2, best_ff2));
    }
    let f_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
    let joint_batch_sz: usize = if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|cuda| cuda.has_gpu_feature_extraction())
    {
        16
    } else {
        8
    };
    for (s_idx, (start_fl, start_fg, start_ff)) in sa_starts.into_iter().enumerate() {
        let mut rng_f1 = SmallRng::seed_from_u64(
            0x51A0_F117 ^ ((s_idx as u64).wrapping_mul(0x9E37_79B9)) ^ (start_fg.ad as u64) ^ ((start_ff.filt_cutoff as u64) << 8),
        );
        let mut cur_fg = start_fg;
        let mut cur_ff = start_ff;
        let mut cur_fl = start_fl;
        let n_steps = if s_idx == 0 { 64usize } else { 32usize };
        let mut step = 0usize;
        while step < n_steps {
            let b_sz = joint_batch_sz.min(n_steps - step);
            let mut batch_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(b_sz);
            let mut uncached_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(b_sz);
            let mut seen_uncached = HashSet::new();
            for _ in 0..b_sz {
                let mut tg = cur_fg;
                let mut tf = cur_ff;
                if rng_f1.random_bool(0.55) {
                    tg = mutate_genome_ex(&tg, &mut rng_f1, 0.40, ms, opts);
                } else {
                    match rng_f1.random_range(0..7) {
                        0 => { tf.ft_len = 0; tf.filt_mode = f_modes[rng_f1.random_range(0..f_modes.len())]; }
                        1 => {
                            tf.filt_res = (tf.filt_res & 0xF0)
                                | (((tf.filt_res & 0x0F) as i32) + rng_f1.random_range(-3..=3))
                                    .clamp(0, 15) as u8;
                        }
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
                let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                if !gf_cache.contains_key(&key) && seen_uncached.insert(key) {
                    uncached_pairs.push((tg, tf));
                }
                batch_pairs.push((tg, tf));
            }
            if !uncached_pairs.is_empty() {
                let losses = eval_genome_filter_pairs_ms_ex(
                    &uncached_pairs,
                    samples,
                    ref_feats,
                    1,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                );
                for (lv, (tg, tf)) in losses.into_iter().zip(uncached_pairs.into_iter()) {
                    let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                    gf_cache.insert(key, lv);
                }
            }
            let mut best_batch: Option<(f32, SidGenome, FilterSpec)> = None;
            for (tg, tf) in batch_pairs {
                let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                let lv = gf_cache[&key];
                if best_batch.as_ref().map_or(true, |b| lv < b.0) {
                    best_batch = Some((lv, tg, tf));
                }
            }
            if let Some((lv, tg, tf)) = best_batch {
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
            step += b_sz;
        }
    }

    let (kt_ff, kt_fl) = sweep_filter_keytrack(
        &best_fg,
        best_ff,
        best_fl,
        &mut gf_cache,
        samples,
        ref_feats,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    best_ff = kt_ff;
    best_fl = kt_fl;

    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    if final_aa && !aa_decim && best_ff.filt_enabled != 0 && best_fl.is_finite() {
        best_fl = eval_single_genome_ms_ex(
            &best_fg,
            samples,
            ref_feats,
            active_filter_opt(&best_ff),
            1,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        );
    }

    (best_ff.filt_enabled != 0 && best_fl.is_finite(), best_fg, best_ff, best_fl)
}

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

    let dry_1v_loss = eval_single_genome_ms_ex(
        dry_winner,
        samples,
        ref_feats,
        None,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        false,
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

    let grid = build_preferred_filter_grid_for_refs(samples, ref_feats, renderer.is_6581);
    let mut best_fg = *dry_winner;
    let mut best_ff = FilterSpec::default();
    let mut best_fl = dry_1v_loss;
    let mut best_lp_fg = *dry_winner;
    let mut best_lp_ff = FilterSpec::default();
    let mut best_lp_fl = f32::INFINITY;

    let (scored_grid, verified_grid_opt) = eval_multi_genome_filter_grid_verified_ms_ex(
        samples,
        ref_feats,
        &filter_bases,
        &grid,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        opts.max_inner_threads,
        false,
    );
    // Collect Top-2 diverse filter-grid winners (best overall + best with distinct filter mode/stage2)
    let mut best_fl2 = f32::INFINITY;
    let mut best_fg2 = best_fg;
    let mut best_ff2 = FilterSpec::default();
    for &(b_idx, f_idx, fl) in &scored_grid {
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

    let mut gf_cache: HashMap<GenomeFilterCacheKey, f32> = HashMap::new();
    let cache_source = verified_grid_opt.as_deref().unwrap_or(&scored_grid);
    for &(b_idx, f_idx, fl) in cache_source {
        let key = genome_filter_cache_key(
            &filter_bases[b_idx],
            active_filter_opt(&grid[f_idx]),
            1,
            multispeed,
        );
        gf_cache.entry(key).or_insert(fl);
    }
    if best_ff.filt_enabled != 0 {
        let (pl, pg, pf) = polish_filtered_pair(
            best_fg,
            best_ff,
            best_fl,
            &mut gf_cache,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        best_fl = pl;
        best_fg = pg;
        best_ff = pf;
    }
    let (cl, cg, cf) = compass_guided_polish_1v(
        best_fg,
        best_ff,
        best_fl,
        &mut gf_cache,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    if cl < best_fl {
        best_fl = cl;
        best_fg = cg;
        best_ff = cf;
    }
    // Short Joint-(Genome + Filter)-SA pass on Top-2 diverse Filtered 1V winners (mode/env/LFO/stage2),
    // evaluating batched proposals via CUDA / Rayon with shared (Genome, FilterSpec) deduplicating cache.
    let mut sa_starts: Vec<(f32, SidGenome, FilterSpec)> = Vec::with_capacity(2);
    if best_ff.filt_enabled != 0 {
        sa_starts.push((best_fl, best_fg, best_ff));
    }
    if best_ff2.filt_enabled != 0 && best_fl2.is_finite() {
        sa_starts.push((best_fl2, best_fg2, best_ff2));
    }
    let f_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
    let joint_batch_sz: usize = if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|cuda| cuda.has_gpu_feature_extraction())
    {
        16
    } else {
        8
    };
    for (s_idx, (start_fl, start_fg, start_ff)) in sa_starts.into_iter().enumerate() {
        let mut rng_f1 = SmallRng::seed_from_u64(
            0x51A0_F117 ^ ((s_idx as u64).wrapping_mul(0x9E37_79B9)) ^ (start_fg.ad as u64) ^ ((start_ff.filt_cutoff as u64) << 8),
        );
        let mut cur_fg = start_fg;
        let mut cur_ff = start_ff;
        let mut cur_fl = start_fl;
        let n_steps = if s_idx == 0 { 64usize } else { 40usize };
        let mut step = 0usize;
        while step < n_steps {
            let b_sz = joint_batch_sz.min(n_steps - step);
            let mut batch_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(b_sz);
            let mut uncached_pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(b_sz);
            let mut seen_uncached = HashSet::new();
            for _ in 0..b_sz {
                let mut tg = cur_fg;
                let mut tf = cur_ff;
                if rng_f1.random_bool(0.55) {
                    tg = mutate_genome_ex(&tg, &mut rng_f1, 0.40, ms, opts);
                } else {
                    match rng_f1.random_range(0..7) {
                        0 => { tf.ft_len = 0; tf.filt_mode = f_modes[rng_f1.random_range(0..f_modes.len())]; }
                        1 => {
                            tf.filt_res = (tf.filt_res & 0xF0)
                                | (((tf.filt_res & 0x0F) as i32) + rng_f1.random_range(-3..=3))
                                    .clamp(0, 15) as u8;
                        }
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
                let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                if !gf_cache.contains_key(&key) && seen_uncached.insert(key) {
                    uncached_pairs.push((tg, tf));
                }
                batch_pairs.push((tg, tf));
            }
            if !uncached_pairs.is_empty() {
                let losses = eval_genome_filter_pairs_ms_ex(
                    &uncached_pairs,
                    samples,
                    ref_feats,
                    1,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                );
                for (lv, (tg, tf)) in losses.into_iter().zip(uncached_pairs.into_iter()) {
                    let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                    gf_cache.insert(key, lv);
                }
            }
            let mut best_batch: Option<(f32, SidGenome, FilterSpec)> = None;
            for (tg, tf) in batch_pairs {
                let key = genome_filter_cache_key(&tg, active_filter_opt(&tf), 1, multispeed);
                let lv = gf_cache[&key];
                if best_batch.as_ref().map_or(true, |b| lv < b.0) {
                    best_batch = Some((lv, tg, tf));
                }
            }
            if let Some((lv, tg, tf)) = best_batch {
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
            step += b_sz;
        }
    }
    let (kt_ff, kt_fl) = sweep_filter_keytrack(
        &best_fg,
        best_ff,
        best_fl,
        &mut gf_cache,
        samples,
        ref_feats,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    best_ff = kt_ff;
    best_fl = kt_fl;
    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let canon_dry_1v_loss = if final_aa && !aa_decim {
        eval_single_genome_ms_ex(
            dry_winner,
            samples,
            ref_feats,
            None,
            1,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        )
    } else {
        dry_1v_loss
    };
    res.dry_1v_loss = canon_dry_1v_loss;
    res.filtered_1v_loss = canon_dry_1v_loss;
    res.v2_loss = canon_dry_1v_loss;
    res.v3_loss = canon_dry_1v_loss;

    if final_aa && !aa_decim && best_ff.filt_enabled != 0 && best_fl.is_finite() {
        best_fl = eval_single_genome_ms_ex(
            &best_fg,
            samples,
            ref_feats,
            active_filter_opt(&best_ff),
            1,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        );
    }
    if best_ff.filt_enabled != 0 && best_fl.is_finite() && best_fl < canon_dry_1v_loss {
        res.has_filtered_1v = 1;
        res.filtered_1v_genome = best_fg;
        res.filtered_1v_filter = best_ff;
        res.filtered_1v_loss = best_fl;
    }

    let best_1v_loss = if res.has_filtered_1v != 0 {
        res.filtered_1v_loss
    } else {
        canon_dry_1v_loss
    };

    // --- Phase 4b: 2-Voice Variants (Track A: Ringmod/Sync, Track B: Detuned Ensemble) ---
    // Track A: Universal RingMod / Hard-Sync search (steady + 2-phase attack + filter grid + polish),
    // always evaluated without arbitrary pre-gate cutoffs so filtered/multi-row RingMod tones compete fairly.
    let rm_base_pt = if res.has_filtered_1v != 0 {
        res.filtered_1v_genome.pt_init.clamp(0x0040, 0x0FC0)
    } else {
        dry_winner.pt_init.clamp(0x0040, 0x0FC0)
    };
    let dry_env = effective_adsr(dry_winner);
    let rm_waves: [u8; 11] = [0x15, 0x13, 0x17, 0x43, 0x45, 0x47, 0x53, 0x55, 0x57, 0x83, 0x23];

    let mut best_rm_l = f32::INFINITY;
    let mut best_rm_g = *dry_winner;
    let mut best_rm_f = FilterSpec::default();
    {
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
        let mut rm_envs: Vec<(u8, u8)> = vec![dry_env];
        let filt_env = effective_adsr(&res.filtered_1v_genome);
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
        let make_rm_cand =
            |w: u8, wt_n: u8, ratio: f32, ad_v: u8, sr_v: u8, atk: Option<(u8, u8)>| -> SidGenome {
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
                g_rm
            };

        let rm_screen_filt = if res.has_filtered_1v != 0 && res.filtered_1v_filter.filt_enabled != 0 {
            res.filtered_1v_filter
        } else {
            best_lp_ff
        };

        // Stage 1: Screen all 18 ratios * 8 waves * 2 wt_n (= 288 base combinations) both as
        // steady 1-row (atk = None) and representative 2-phase attack (Some((0x04, body_w))),
        // dry AND (if active) under rm_screen_filt in one batched evaluation each.
        let anchor_wt_n = if dry_winner.wt_len > 0 && dry_winner.wt_wave[0] < 0xF0 {
            dry_winner.wt_note[0]
        } else {
            0x00
        };
        let mut stage1_specs: Vec<(u8, u8, f32)> = Vec::with_capacity(rm_ratios.len() * rm_waves.len() * 4);
        for &w in &rm_waves {
            let mut octs: Vec<u8> = if matches!(w, 0x13 | 0x15 | 0x17) {
                vec![0x00u8, 0x0Cu8, 0x18u8]
            } else {
                vec![0x00u8, 0x0Cu8]
            };
            if !octs.contains(&anchor_wt_n) {
                octs.push(anchor_wt_n);
            }
            for wt_n in octs {
                for &ratio in &rm_ratios {
                    stage1_specs.push((w, wt_n, ratio));
                }
            }
        }
        let n_s1 = stage1_specs.len();
        let s1_atk = Some((0x04u8, body_w));
        let build_s1_pop = |ad_v: u8, sr_v: u8| -> Vec<SidGenome> {
            let mut pop = Vec::with_capacity(n_s1 * 2);
            for &(w, wt_n, ratio) in &stage1_specs {
                pop.push(make_rm_cand(w, wt_n, ratio, ad_v, sr_v, None));
            }
            for &(w, wt_n, ratio) in &stage1_specs {
                pop.push(make_rm_cand(w, wt_n, ratio, ad_v, sr_v, s1_atk));
            }
            pop
        };
        let rank_s1_half = |pop: &[SidGenome], cache: &HashMap<GenomeCacheKey, f32>| -> Vec<(f32, usize)> {
            let mut v: Vec<(f32, usize)> = pop
                .iter()
                .enumerate()
                .map(|(idx, &g_c)| (cache[&genome_cache_key(&g_c, 1, multispeed)], idx))
                .collect();
            v.sort_by(|a, b| a.0.total_cmp(&b.0));
            v
        };

        let s1_dry_pop = build_s1_pop(dry_env.0, dry_env.1);
        let mut rm_screen_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
        let _ = eval_population_cached_ex(
            &s1_dry_pop,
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
            true,
        );
        let ranked_s1_dry_steady = rank_s1_half(&s1_dry_pop[..n_s1], &rm_screen_cache);
        let ranked_s1_dry_atk = rank_s1_half(&s1_dry_pop[n_s1..], &rm_screen_cache);

        let mut rm_filt_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
        let mut ranked_s1_filt_steady: Vec<(f32, usize)> = Vec::new();
        let mut ranked_s1_filt_atk: Vec<(f32, usize)> = Vec::new();
        if rm_screen_filt.filt_enabled != 0 {
            let s1_filt_env = if res.has_filtered_1v != 0 { filt_env } else { dry_env };
            let s1_filt_pop_owned: Option<Vec<SidGenome>> = if s1_filt_env == dry_env {
                None
            } else {
                Some(build_s1_pop(s1_filt_env.0, s1_filt_env.1))
            };
            let s1_filt_pop: &[SidGenome] = s1_filt_pop_owned.as_deref().unwrap_or(&s1_dry_pop);
            let _ = eval_population_cached_ex(
                s1_filt_pop,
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
                true,
            );
            ranked_s1_filt_steady = rank_s1_half(&s1_filt_pop[..n_s1], &rm_filt_cache);
            ranked_s1_filt_atk = rank_s1_half(&s1_filt_pop[n_s1..], &rm_filt_cache);
        }

        let select_diverse_specs = |ranked: &[(f32, usize)], k: usize| -> Vec<usize> {
            let mut chosen: Vec<usize> = Vec::with_capacity(k);
            let mut used = vec![false; n_s1];
            for &(_, idx) in ranked.iter().take(3) {
                if chosen.len() < k && !used[idx] {
                    used[idx] = true;
                    chosen.push(idx);
                }
            }
            let mut per_wave_octave: HashMap<(u8, u8), usize> = HashMap::new();
            for &idx in &chosen {
                let (w, wt_n, _) = stage1_specs[idx];
                *per_wave_octave.entry((w, wt_n)).or_insert(0) += 1;
            }
            for &(_, idx) in ranked {
                if chosen.len() >= k {
                    break;
                }
                if used[idx] {
                    continue;
                }
                let (w, wt_n, _) = stage1_specs[idx];
                let cnt = per_wave_octave.entry((w, wt_n)).or_insert(0);
                if *cnt < 2 {
                    *cnt += 1;
                    used[idx] = true;
                    chosen.push(idx);
                }
            }
            for &(_, idx) in ranked {
                if chosen.len() >= k {
                    break;
                }
                if !used[idx] {
                    used[idx] = true;
                    chosen.push(idx);
                }
            }
            chosen
        };

        let mut stage2_spec_indices: Vec<usize> = Vec::with_capacity(32);
        let mut s2_seen = vec![false; n_s1];
        for idx in select_diverse_specs(&ranked_s1_dry_steady, 8)
            .into_iter()
            .chain(select_diverse_specs(&ranked_s1_dry_atk, 8))
            .chain(select_diverse_specs(&ranked_s1_filt_steady, 8))
            .chain(select_diverse_specs(&ranked_s1_filt_atk, 8))
        {
            if !s2_seen[idx] {
                s2_seen[idx] = true;
                stage2_spec_indices.push(idx);
            }
        }

        // Stage 2: Expand top diverse dry + filtered Stage-1 winners across all rm_envs and atk_specs
        let mut rm_screen: Vec<SidGenome> =
            Vec::with_capacity(stage2_spec_indices.len() * rm_envs.len() * atk_specs.len());
        for &idx in &stage2_spec_indices {
            let (w, wt_n, ratio) = stage1_specs[idx];
            for &(ad_v, sr_v) in &rm_envs {
                for &atk in &atk_specs {
                    rm_screen.push(make_rm_cand(w, wt_n, ratio, ad_v, sr_v, atk));
                }
            }
        }
        let _ = eval_population_cached_ex(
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
            true,
        );
        let mut ranked_rm: Vec<(f32, SidGenome)> = rm_screen
            .iter()
            .map(|&g_c| {
                let l = rm_screen_cache[&genome_cache_key(&g_c, 1, multispeed)];
                (l, g_c)
            })
            .collect();
        ranked_rm.sort_by(|a, b| a.0.total_cmp(&b.0));

        // Also score Stage-2 candidates under the active 1V filter so filter-dependent RingMod tones rank fairly
        let mut ranked_rm_filt: Vec<(f32, SidGenome)> = Vec::new();
        if rm_screen_filt.filt_enabled != 0 {
            let _ = eval_population_cached_ex(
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
                true,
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
            let rm_grid_scores = eval_multi_genome_filter_grid_ms_ex(
                samples,
                ref_feats,
                &rm_fg_bases,
                &grid,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                opts.max_inner_threads,
                false,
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
        let rm_ref_losses = eval_genome_filter_pairs_ms_ex(
            &rm_refined_cands,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        );
        for (rl, (rg, rf)) in rm_ref_losses.into_iter().zip(rm_refined_cands.into_iter()) {
            if rl < best_rm_l {
                best_rm_l = rl;
                best_rm_g = rg;
                best_rm_f = rf;
            }
        }
        if best_rm_l < f32::INFINITY {
            let (pl, pg, pf) = polish_filtered_pair(
                best_rm_g,
                best_rm_f,
                best_rm_l,
                &mut gf_cache,
                samples,
                ref_feats,
                1,
                multispeed,
                brightness,
                renderer,
                opts,
            );
            let (cl, cg, cf) = compass_guided_polish_1v(
                pg,
                pf,
                pl,
                &mut gf_cache,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
            );
            best_rm_l = cl;
            best_rm_g = cg;
            best_rm_f = cf;
        }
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
        eval_single_genome_ms_ex(g_c, samples, ref_feats, f_opt, 2, multispeed, brightness, renderer, aa_decim, false)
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
            best_ens2_g,
            best_ens2_f,
            best_ens2_l,
            &mut gf_cache,
            samples,
            ref_feats,
            2,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        best_ens2_l = pl;
        best_ens2_g = pg;
        best_ens2_f = pf;
    }

    let (rm_canon_l, ens_canon_l) = if final_aa && !aa_decim {
        let rm_c = if best_rm_l.is_finite() {
            eval_single_genome_ms_ex(
                &best_rm_g, samples, ref_feats, active_filter_opt(&best_rm_f),
                1, multispeed, brightness, renderer, true, false,
            )
        } else {
            best_rm_l
        };
        let ens_c = if best_ens2_l.is_finite() {
            eval_single_genome_ms_ex(
                &best_ens2_g, samples, ref_feats, active_filter_opt(&best_ens2_f),
                2, multispeed, brightness, renderer, true, false,
            )
        } else {
            best_ens2_l
        };
        (rm_c, ens_c)
    } else {
        (best_rm_l, best_ens2_l)
    };
    if rm_canon_l.is_finite() && genome_has_mod_bits(&best_rm_g) {
        res.has_rm_cand = 1;
        res.rm_cand_genome = best_rm_g;
        res.rm_cand_filter = best_rm_f;
        res.rm_cand_loss = rm_canon_l;
    }
    let (win2_l, win2_g, win2_f, win2_rm) = if rm_canon_l <= ens_canon_l {
        (rm_canon_l, best_rm_g, best_rm_f, 1u8)
    } else {
        (ens_canon_l, best_ens2_g, best_ens2_f, 0u8)
    };
    if win2_l.is_finite() && win2_l < best_1v_loss {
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
        eval_single_genome_ms_ex(g_c, samples, ref_feats, f_opt, 3, multispeed, brightness, renderer, aa_decim, false)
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
            best_3_g,
            best_3_f,
            best_3_l,
            &mut gf_cache,
            samples,
            ref_feats,
            3,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        best_3_l = pl;
        best_3_g = pg;
        best_3_f = pf;
    }
    if final_aa && !aa_decim && best_3_l.is_finite() {
        best_3_l = eval_single_genome_ms_ex(
            &best_3_g,
            samples,
            ref_feats,
            active_filter_opt(&best_3_f),
            3,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        );
    }
    let threshold_3v = if res.has_2v != 0 {
        res.v2_loss.min(best_1v_loss)
    } else {
        best_1v_loss
    };
    if best_3_l.is_finite() && best_3_l < threshold_3v {
        res.has_3v = 1;
        res.v3_loss = best_3_l;
        res.v3_genome = best_3_g;
        res.v3_filter = best_3_f;
    }

    res
}

#[inline]
pub(crate) fn genome_has_mod_bits(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    (0..n).any(|i| g.wt_wave[i] < 0xF0 && (g.wt_wave[i] & 0x06) != 0)
}

/// Polishes RingMod / Hard-Sync 1-layer seeds (`wt_wave` contains `0x02`/`0x04`)
/// using the dedicated RingMod-aware pipeline (filter grid, `ring_mod_ratio` & ADSR/pulse
/// coordinate polish, dynamic modulator sweeps, and tonal diff compass) while strictly
/// preserving modulator bits.
pub fn polish_ringmod_seeds_ex(
    seeds: &[(SidGenome, FilterSpec)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> Option<(SidGenome, FilterSpec, f32)> {
    let valid_seeds: Vec<(SidGenome, FilterSpec)> = seeds
        .iter()
        .copied()
        .filter(|(g, _)| genome_has_mod_bits(g))
        .collect();
    if valid_seeds.is_empty() || samples.is_empty() || ref_feats.len() != samples.len() {
        return None;
    }

    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);

    let init_losses = eval_genome_filter_pairs_ms_ex(
        &valid_seeds,
        samples,
        ref_feats,
        1,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
        false,
    );

    let mut ranked: Vec<(f32, SidGenome, FilterSpec)> = init_losses
        .into_iter()
        .zip(valid_seeds.into_iter())
        .filter(|(l, _)| l.is_finite())
        .map(|(l, (g, f))| (l, g, f))
        .collect();
    if ranked.is_empty() {
        return None;
    }
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));

    let mut gf_cache: HashMap<GenomeFilterCacheKey, f32> = HashMap::new();
    for &(l, g, f) in &ranked {
        gf_cache
            .entry(genome_filter_cache_key(&g, active_filter_opt(&f), 1, multispeed))
            .or_insert(l);
    }

    let top_bases: Vec<SidGenome> = ranked.iter().take(4).map(|x| x.1).collect();
    let grid = build_preferred_filter_grid();
    let grid_scores = eval_multi_genome_filter_grid_ms_ex(
        samples,
        ref_feats,
        &top_bases,
        &grid,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        opts.max_inner_threads,
        false,
    );
    for &(b_idx, f_idx, fl) in &grid_scores {
        if fl.is_finite() {
            let g = top_bases[b_idx];
            let f = grid[f_idx];
            gf_cache
                .entry(genome_filter_cache_key(&g, active_filter_opt(&f), 1, multispeed))
                .or_insert(fl);
            ranked.push((fl, g, f));
        }
    }
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));

    // Add dynamic modulator ratio sweeps for the top candidates
    let mut sweep_cands: Vec<(SidGenome, FilterSpec)> = Vec::new();
    for &(_, g, f) in ranked.iter().take(2) {
        for &(end_mult, ticks) in &[(0.75f32, 10u8), (1.33f32, 10u8), (0.50f32, 16u8)] {
            let mut c = g;
            c.mod_ratio_end = (c.ring_mod_ratio * end_mult).clamp(0.35, 6.0);
            c.mod_sweep_ticks = ((ticks as f64 * (ms.max(1) as f64)).round() as i32).clamp(2, 64) as u8;
            sanitize_pulsetable(&mut c);
            enforce_nohr_noise_invariant(&mut c, ms);
            if genome_has_mod_bits(&c) {
                sweep_cands.push((c, f));
            }
        }
    }
    if !sweep_cands.is_empty() {
        let sweep_losses = eval_genome_filter_pairs_ms_ex(
            &sweep_cands,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        );
        for (sl, (sg, sf)) in sweep_losses.into_iter().zip(sweep_cands.into_iter()) {
            if sl.is_finite() {
                gf_cache
                    .entry(genome_filter_cache_key(&sg, active_filter_opt(&sf), 1, multispeed))
                    .or_insert(sl);
                ranked.push((sl, sg, sf));
            }
        }
        ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    let mut best_l = f32::INFINITY;
    let mut best_g = ranked[0].1;
    let mut best_f = ranked[0].2;

    let mut seen_polish = HashSet::new();
    let mut polished = 0usize;
    for &(l, g, f) in &ranked {
        if !seen_polish.insert(genome_filter_cache_key(&g, active_filter_opt(&f), 1, multispeed)) {
            continue;
        }
        let (pl, pg, pf) = polish_filtered_pair(
            g,
            f,
            l,
            &mut gf_cache,
            samples,
            ref_feats,
            1,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        let (cl, cg, cf) = compass_guided_polish_1v(
            pg,
            pf,
            pl,
            &mut gf_cache,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        if cl.is_finite() && genome_has_mod_bits(&cg) && cl < best_l {
            best_l = cl;
            best_g = cg;
            best_f = cf;
        }
        polished += 1;
        if polished >= 2 {
            break;
        }
    }

    if best_l.is_finite() && genome_has_mod_bits(&best_g) {
        Some((best_g, best_f, best_l))
    } else {
        None
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn refine_instrument_variants_with_48k_polish(
    dry_g: &SidGenome,
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) -> InstrumentVariantsResult {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let mut res = refine_instrument_variants_ex(
            dry_g,
            samp_slice,
            &ref_feats_half,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
        );

        let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        let aa_full = search_opts.enable_aa_decimation != 0;
        let rescore = |g: &SidGenome, f_opt: Option<&FilterSpec>, vm: i32| -> f32 {
            eval_single_genome_ms_ex(
                g,
                samp_slice,
                ref_feats_full,
                f_opt,
                vm,
                multispeed,
                brightness,
                &renderer_full,
                aa_full,
                false,
            )
        };
        let raw_dry_l = rescore(dry_g, None, 1);
        res.dry_1v_loss = if raw_dry_l.is_finite() && raw_dry_l >= 0.0 {
            raw_dry_l
        } else {
            f32::INFINITY
        };
        if res.has_filtered_1v != 0 {
            res.filtered_1v_loss = rescore(
                &res.filtered_1v_genome,
                active_filter_opt(&res.filtered_1v_filter),
                1,
            );
            if !res.filtered_1v_loss.is_finite()
                || res.filtered_1v_loss < 0.0
                || res.filtered_1v_loss >= res.dry_1v_loss
            {
                res.has_filtered_1v = 0;
                res.filtered_1v_loss = res.dry_1v_loss;
                res.filtered_1v_genome = *dry_g;
                res.filtered_1v_filter = FilterSpec::default();
            }
        } else {
            res.filtered_1v_loss = res.dry_1v_loss;
        }
        let best_1v_full = res.dry_1v_loss.min(res.filtered_1v_loss);
        if res.has_rm_cand != 0 {
            res.rm_cand_loss =
                rescore(&res.rm_cand_genome, active_filter_opt(&res.rm_cand_filter), 1);
        }
        if res.has_2v != 0 {
            let vm2 = if res.v2_is_ringmod != 0 { 1 } else { 2 };
            res.v2_loss = rescore(&res.v2_genome, active_filter_opt(&res.v2_filter), vm2);
            if !res.v2_loss.is_finite() || res.v2_loss < 0.0 || res.v2_loss >= best_1v_full {
                res.has_2v = 0;
                res.v2_loss = best_1v_full;
            }
        } else {
            res.v2_loss = best_1v_full;
        }
        let best_2v_full = best_1v_full.min(res.v2_loss);
        if res.has_3v != 0 {
            res.v3_loss = rescore(&res.v3_genome, active_filter_opt(&res.v3_filter), 3);
            if !res.v3_loss.is_finite() || res.v3_loss < 0.0 || res.v3_loss >= best_2v_full {
                res.has_3v = 0;
                res.v3_loss = best_2v_full;
            }
        } else {
            res.v3_loss = best_2v_full;
        }
        res
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        refine_instrument_variants_ex(
            dry_g,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer,
            search_opts,
        )
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn refine_filtered_1v_with_48k_polish(
    dry_g: &SidGenome,
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) -> (bool, SidGenome, FilterSpec, f32) {
    let (has_f, fg, ff, fl) = if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let (has_half, best_fg, best_ff, _half_loss) = refine_filtered_1v_ex(
            dry_g,
            samp_slice,
            &ref_feats_half,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
        );
        if has_half && best_ff.filt_enabled != 0 {
            let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
            let aa_full = search_opts.enable_aa_decimation != 0;
            let full_loss = eval_single_genome_ms_ex(
                &best_fg,
                samp_slice,
                ref_feats_full,
                active_filter_opt(&best_ff),
                1,
                multispeed,
                brightness,
                &renderer_full,
                aa_full,
                false,
            );
            (full_loss.is_finite(), best_fg, best_ff, full_loss)
        } else {
            (false, *dry_g, FilterSpec::default(), f32::INFINITY)
        }
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        refine_filtered_1v_ex(
            dry_g,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer,
            search_opts,
        )
    };
    (has_f && fl.is_finite() && fl >= 0.0, fg, ff, fl)
}

