use super::*;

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
    eval_single_genome_ms_ex(
        genome,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        1,
        brightness,
        renderer,
        aa_decimation,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn eval_single_genome_ms_ex(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    fast_f1: bool,
) -> f32 {
    eval_single_genome_ms_inner(
        genome,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        aa_decimation,
        fast_f1,
        false,
    )
}

#[derive(Clone, Copy)]
pub(crate) struct EvalGenomeMsConfig {
    pub(crate) voices_mode: i32,
    pub(crate) multispeed: i32,
    pub(crate) brightness: f32,
    pub(crate) aa_decimation: bool,
    pub(crate) fast_f1: bool,
}

pub(crate) fn eval_single_genome_ms_ex_with_fine_am(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    renderer: &FastGt2SidRenderer,
    cfg: EvalGenomeMsConfig,
) -> f32 {
    eval_single_genome_ms_inner(
        genome,
        samples,
        ref_feats,
        section_filter,
        cfg.voices_mode,
        cfg.multispeed,
        cfg.brightness,
        renderer,
        cfg.aa_decimation,
        cfg.fast_f1,
        true,
    )
}

#[allow(clippy::too_many_arguments)]
fn eval_single_genome_ms_inner(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    fast_f1: bool,
    include_fine_am: bool,
) -> f32 {
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    for (i, s) in samples.iter().enumerate() {
        let (wav_c, env_peak, raw_peak) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            genome,
            s.midi_pitch,
            s.gate_sec as f64,
            s.velocity_dyn as f64,
            voices_mode,
            section_filter,
            true,
            aa_decimation,
            None,
            exact_sec,
        );
        let flags = ref_feats
            .get(i)
            .map_or(if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 }, |rf| {
                candidate_patch_flags(genome, section_filter, rf, fast_f1)
            });
        cand_feats.push(compute_audio_features_with_peak(
            &wav_c,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            env_peak,
            Some(raw_peak),
            flags,
        ));
        dyns.push(s.velocity_dyn);
    }
    let mut loss = compute_patch_loss_ms(
        ref_feats,
        &cand_feats,
        genome,
        &dyns,
        brightness,
        ms_u8(multispeed),
    );
    if include_fine_am {
        loss += crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats);
    }
    loss
}

pub(super) fn build_gpu_note_job_with_filter(
    vf: &crate::sid_model::VoiceFrameSequence,
    genome: &SidGenome,
    filter_opt: Option<&FilterSpec>,
    renderer: &FastGt2SidRenderer,
    trim_test_f0: bool,
    midi_pitch: i32,
) -> crate::cuda_backend::GpuNoteJob {
    let voice_bit = 1u8 << (genome.role_ch & 0x07);
    let voice_is_filtered = filter_opt.is_some_and(|sf| {
        crate::sid_model::filter_is_active_for_voice_bit(sf, voice_bit)
    });
    let (frame_cut, frame_res, mut frame_fmode) = if voice_is_filtered {
        renderer.compute_filter_frames_raw(filter_opt, vf.n_frames, midi_pitch)
    } else {
        (vec![0xFF; vf.n_frames], vec![0; vf.n_frames], vec![0x90; vf.n_frames])
    };
    if voice_is_filtered {
        crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
    }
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
        mod_ratio_end: genome.mod_ratio_end,
        mod_sweep_ticks: genome.mod_sweep_ticks,
    }
}

#[inline]
pub(super) fn fused_batch_cfg(
    renderer: &FastGt2SidRenderer,
    n_frames: usize,
    n_out_samples: usize,
    aa_decimation: bool,
) -> crate::cuda_backend::FusedBatchConfig {
    crate::cuda_backend::FusedBatchConfig {
        sample_rate: renderer.sr,
        is_6581: renderer.is_6581,
        aa_decimation,
        n_frames,
        samples_per_frame: renderer.samples_per_frame,
        n_out_samples,
        peak_norm: true,
    }
}

pub(super) fn try_render_note_jobs_cuda(
    jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)>,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Option<crate::cuda_backend::FusedBatchWavs> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    let total = jobs_with_idx.len();
    if total == 0 {
        return Some((Vec::new(), Vec::new(), Vec::new()));
    }

    let first_nf = jobs_with_idx[0].1.frame_ctrl.len().max(1);
    let all_same_nf = jobs_with_idx
        .iter()
        .all(|(_, j)| j.frame_ctrl.len().max(1) == first_nf);

    if all_same_nf {
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            jobs_with_idx.into_iter().map(|(_, j)| j).collect();
        let n_out = first_nf * renderer.samples_per_frame;
        let cfg = fused_batch_cfg(renderer, first_nf, n_out, aa_decim);
        if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            return cuda.submit_fused_waveforms_microbatch(jobs, cfg).ok();
        }
        return cuda.render_fused_batch(&jobs, cfg).ok();
    }

    let mut buckets: BTreeMap<usize, Vec<(usize, crate::cuda_backend::GpuNoteJob)>> =
        BTreeMap::new();
    for (orig_idx, job) in jobs_with_idx {
        let nf = job.frame_ctrl.len().max(1);
        buckets.entry(nf).or_default().push((orig_idx, job));
    }

    let mut out_wavs = vec![Vec::new(); total];
    let mut out_eps = vec![0.0f32; total];
    let mut out_raw_pks = vec![0.0f32; total];
    for (nf, bucket) in buckets {
        let n_out = nf * renderer.samples_per_frame;
        let orig_indices: Vec<usize> = bucket.iter().map(|(i, _)| *i).collect();
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            bucket.into_iter().map(|(_, j)| j).collect();
        let cfg = fused_batch_cfg(renderer, nf, n_out, aa_decim);
        let (wavs, eps, raw_pks) = if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            cuda.submit_fused_waveforms_microbatch(jobs, cfg).ok()?
        } else {
            cuda.render_fused_batch(&jobs, cfg).ok()?
        };
        for (((orig_i, w), ep), rpk) in orig_indices.into_iter().zip(wavs).zip(eps).zip(raw_pks) {
            out_wavs[orig_i] = w;
            out_eps[orig_i] = ep;
            out_raw_pks[orig_i] = rpk;
        }
    }
    Some((out_wavs, out_eps, out_raw_pks))
}

#[inline]
pub(super) fn cuda_should_batch_note_jobs(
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

#[inline]
pub(super) fn try_upload_ref_handle(ref_feats: &[AudioFeatures]) -> Option<crate::cuda_backend::RefFeaturesHandle> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    if !cuda.has_gpu_loss_eval() || ref_feats.is_empty() {
        return None;
    }
    cuda.upload_ref_features(ref_feats).ok()
}

#[allow(clippy::too_many_arguments)]
pub(super) fn try_eval_note_losses_cuda(
    jobs_with_idx: &[(usize, crate::cuda_backend::GpuNoteJob)],
    ref_handle: &crate::cuda_backend::RefFeaturesHandle,
    genomes: &[SidGenome],
    job_pitches: &[i32],
    job_gates: &[Option<f64>],
    sample_dyns: &[f32],
    job_flags: Option<&[u32]>,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    brightness: f32,
    multispeed: u8,
    include_fine_am: bool,
    fast_f1_loss: bool,
) -> Option<Vec<f32>> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    if !cuda.has_gpu_loss_eval() {
        return None;
    }
    let n_cands = genomes.len();
    let n_samples = ref_handle.len();
    let total = jobs_with_idx.len();
    if n_cands == 0 || n_samples == 0 || total != n_cands.saturating_mul(n_samples) {
        return None;
    }
    let mut min_nf = usize::MAX;
    let mut max_nf = 0usize;
    let mut canonical = true;
    for (pos, (orig_i, j)) in jobs_with_idx.iter().enumerate() {
        if *orig_i != pos {
            canonical = false;
            break;
        }
        let nf = j.frame_ctrl.len().max(1);
        min_nf = min_nf.min(nf);
        max_nf = max_nf.max(nf);
    }
    if !canonical || max_nf == 0 || (max_nf - min_nf) > 2 {
        return None;
    }
    let n_out = max_nf.checked_mul(renderer.samples_per_frame)?;
    let sr = renderer.sr.max(8000);
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_frames_est = if n_out >= win_len {
        (n_out - win_len) / hop + 1
    } else {
        1
    };
    if n_frames_est > crate::cuda_backend::RESID_FEAT_MAX_FRAMES {
        return None;
    }
    trace_gpu_dispatch(&GPU_LOSS_DISPATCH_COUNT, "try_eval_note_losses_cuda", total, min_nf, max_nf);
    let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
        jobs_with_idx.iter().map(|(_, j)| j.clone()).collect();
    let cfg = fused_batch_cfg(renderer, max_nf, n_out, aa_decim);
    let loss_cfg = crate::cuda_backend::LossEvalConfig {
        brightness,
        multispeed,
        include_fine_am,
        fast_f1_loss,
    };
    if crate::cuda_backend::cuda_microbatch_enabled()
        && jobs.len() < crate::cuda_backend::gpu_target_batch()
    {
        return cuda
            .submit_fused_losses_microbatch(
                jobs,
                ref_handle,
                genomes.to_vec(),
                crate::cuda_backend::MicroBatchNotePayload {
                    midi_pitches: job_pitches.to_vec(),
                    gate_secs: job_gates.to_vec(),
                    sample_dyns: sample_dyns.to_vec(),
                    patch_flags: job_flags.map(|f| f.to_vec()),
                },
                loss_cfg,
                cfg,
            )
            .ok();
    }
    cuda.render_fused_losses_batch(
        &jobs,
        job_pitches,
        job_gates,
        &crate::cuda_backend::MelodicLossInputs {
            ref_handle,
            genomes,
            sample_dyns,
            patch_flags: job_flags,
            loss_cfg,
        },
        cfg,
    )
    .ok()
}

pub(super) fn try_render_note_features_cuda_with_flags(
    jobs_with_idx: &[(usize, crate::cuda_backend::GpuNoteJob)],
    job_pitches: &[i32],
    job_gates: &[Option<f64>],
    job_flags: Option<&[u32]>,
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
        let cfg = fused_batch_cfg(renderer, first_nf, n_out, aa_decim);
        if crate::cuda_backend::cuda_microbatch_enabled()
            && jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            return cuda
                .submit_fused_features_microbatch(
                    jobs,
                    job_pitches.to_vec(),
                    job_gates.to_vec(),
                    job_flags.map(|f| f.to_vec()),
                    cfg,
                )
                .ok();
        }
        return cuda
            .render_fused_features_batch(&jobs, job_pitches, job_gates, job_flags, cfg)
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
        let mut b_flags: Option<Vec<u32>> = job_flags.map(|_| Vec::with_capacity(positions.len()));
        for &pos in &positions {
            b_jobs.push(jobs_with_idx[pos].1.clone());
            b_pitches.push(job_pitches[pos]);
            b_gates.push(job_gates[pos]);
            if let (Some(ref mut bf), Some(jf)) = (&mut b_flags, job_flags) {
                bf.push(jf[pos]);
            }
        }
        let cfg = fused_batch_cfg(renderer, nf, n_out, aa_decim);
        let feats = if crate::cuda_backend::cuda_microbatch_enabled()
            && b_jobs.len() < crate::cuda_backend::gpu_target_batch()
        {
            cuda.submit_fused_features_microbatch(b_jobs, b_pitches, b_gates, b_flags, cfg)
                .ok()?
        } else {
            cuda.render_fused_features_batch(
                &b_jobs,
                &b_pitches,
                &b_gates,
                b_flags.as_deref(),
                cfg,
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
pub(super) fn eval_population_cached(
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
    eval_population_cached_ex(
        cands,
        eval_cache,
        new_entries,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        aa_decimation,
        use_par,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_population_cached_ex(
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
    fast_f1: bool,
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
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = if use_par {
                (0..total_note_jobs)
                    .into_par_iter()
                    .map(|job_i| {
                        let g_idx = job_i / n_s;
                        let s_idx = job_i % n_s;
                        let g = &uncached[g_idx].1;
                        let s = &samples[s_idx];
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            0.0,
                        );
                        (
                            job_i,
                            build_gpu_note_job_with_filter(&vf, g, section_filter, renderer, true, s.midi_pitch),
                        )
                    })
                    .collect()
            } else {
                let mut v = Vec::with_capacity(total_note_jobs);
                for (g_idx, (_, g)) in uncached.iter().enumerate() {
                    for (s_idx, s) in samples.iter().enumerate() {
                        let job_i = g_idx * n_s + s_idx;
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            0.0,
                        );
                        v.push((
                            job_i,
                            build_gpu_note_job_with_filter(&vf, g, section_filter, renderer, true, s.midi_pitch),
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
            let ms_val = ms_u8(multispeed);
            let uncached_genomes: Vec<SidGenome> = uncached.iter().map(|(_, g)| *g).collect();
            let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &uncached_genomes, ref_feats);
            let job_flags: Vec<u32> = (0..total_note_jobs)
                .map(|job_i| {
                    let g = &uncached[job_i / n_s].1;
                    let s_idx = job_i % n_s;
                    ref_feats.get(s_idx).map_or(
                        if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 },
                        |rf| candidate_patch_flags(g, section_filter, rf, batch_fast_f1),
                    )
                })
                .collect();
            let gpu_losses = try_upload_ref_handle(ref_feats).and_then(|ref_h| {
                try_eval_note_losses_cuda(
                    &jobs_with_idx,
                    &ref_h,
                    &uncached_genomes,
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
            });

            if let Some(losses) = gpu_losses {
                Some(
                    uncached
                        .iter()
                        .zip(losses)
                        .map(|((ck, _), l)| (ck.clone(), l))
                        .collect(),
                )
            } else if let Some(all_feats) = try_render_note_features_cuda_with_flags(
                &jobs_with_idx,
                &job_pitches,
                &job_gates,
                Some(&job_flags),
                renderer,
                aa_decimation,
            ) {
                let score_one = |g_idx: usize| -> (GenomeCacheKey, f32) {
                    let (ref ck, ref g) = uncached[g_idx];
                    let base = g_idx * n_s;
                    let loss = compute_patch_loss_ms(
                        ref_feats,
                        &all_feats[base..base + n_s],
                        g,
                        &dyns,
                        brightness,
                        ms_val,
                    );
                    (ck.clone(), loss)
                };
                Some(if use_par {
                    (0..uncached.len()).into_par_iter().map(score_one).collect()
                } else {
                    (0..uncached.len()).map(score_one).collect()
                })
            } else {
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decimation).map(|(wavs, eps, raw_pks)| {
                    let score_one = |g_idx: usize| -> (GenomeCacheKey, f32) {
                        let (ref ck, ref g) = uncached[g_idx];
                        let base = g_idx * n_s;
                        let mut cand_feats = Vec::with_capacity(n_s);
                        for (s_idx, s) in samples.iter().enumerate() {
                            cand_feats.push(compute_audio_features_with_peak(
                                &wavs[base + s_idx],
                                renderer.sr,
                                s.midi_pitch,
                                Some(s.gate_sec as f64),
                                eps[base + s_idx],
                                Some(raw_pks[base + s_idx]),
                                job_flags[base + s_idx],
                            ));
                        }
                        let loss = compute_patch_loss_ms(
                            ref_feats,
                            &cand_feats,
                            g,
                            &dyns,
                            brightness,
                            ms_val,
                        );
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
            let ref_no_vib = ref_feats.iter().all(|rf| rf.sust_vib_cents < 4.0);
            let eval_one = |(ck, g): (GenomeCacheKey, SidGenome)| {
                let cand_fast_f1 = fast_f1 && ref_no_vib && g.has_vib == 0;
                let v = eval_single_genome_ms_ex(
                    &g,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decimation,
                    cand_fast_f1,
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
pub(crate) fn eval_genome_filter_pairs_ms_ex(
    pairs: &[(SidGenome, FilterSpec)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
    fast_f1: bool,
) -> Vec<f32> {
    if pairs.is_empty() || samples.is_empty() {
        return vec![f32::INFINITY; pairs.len()];
    }
    let n_s = samples.len();
    let total_jobs = pairs.len().saturating_mul(n_s);
    if voices_mode == 1
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda.has_gpu_feature_extraction() && cuda_should_batch_note_jobs(cuda, total_jobs)
        })
    {
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = if use_par {
            (0..total_jobs)
                .into_par_iter()
                .map(|job_i| {
                    let p_idx = job_i / n_s;
                    let s_idx = job_i % n_s;
                    let (ref cg, ref cf) = pairs[p_idx];
                    let s = &samples[s_idx];
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        0.0,
                    );
                    (
                        job_i,
                        build_gpu_note_job_with_filter(&vf, cg, active_filter_opt(cf), renderer, true, s.midi_pitch),
                    )
                })
                .collect()
        } else {
            let mut v = Vec::with_capacity(total_jobs);
            for (p_idx, (cg, cf)) in pairs.iter().enumerate() {
                let f_opt = active_filter_opt(cf);
                for (s_idx, s) in samples.iter().enumerate() {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        0.0,
                    );
                    v.push((
                        p_idx * n_s + s_idx,
                        build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch),
                    ));
                }
            }
            v
        };
        let job_pitches: Vec<i32> = (0..total_jobs).map(|i| samples[i % n_s].midi_pitch).collect();
        let job_gates: Vec<Option<f64>> = (0..total_jobs)
            .map(|i| Some(samples[i % n_s].gate_sec as f64))
            .collect();
        let pair_genomes: Vec<SidGenome> = pairs.iter().map(|(g, _)| *g).collect();
        let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
        let ms_val = ms_u8(multispeed);
        let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &pair_genomes, ref_feats);
        let job_flags: Vec<u32> = (0..total_jobs)
            .map(|i| {
                let (ref cg, ref cf) = pairs[i / n_s];
                let s_idx = i % n_s;
                ref_feats.get(s_idx).map_or(
                    if batch_fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 },
                    |rf| candidate_patch_flags(cg, active_filter_opt(cf), rf, batch_fast_f1),
                )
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
            return losses;
        }
        if let Some(all_feats) = try_render_note_features_cuda_with_flags(
            &jobs_with_idx,
            &job_pitches,
            &job_gates,
            Some(&job_flags),
            renderer,
            aa_decim,
        ) {
            let score_pair = |p_idx: usize| -> f32 {
                let base = p_idx * n_s;
                compute_patch_loss_ms(
                    ref_feats,
                    &all_feats[base..base + n_s],
                    &pairs[p_idx].0,
                    &dyns,
                    brightness,
                    ms_val,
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
        eval_single_genome_ms_ex(
            cg,
            samples,
            ref_feats,
            active_filter_opt(cf),
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            fast_f1,
        )
    };
    if use_par {
        pairs.par_iter().map(eval_one).collect()
    } else {
        pairs.iter().map(eval_one).collect()
    }
}


#[inline]
pub(super) fn is_pitched_tonal_layer(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    (0..n).any(|i| {
        let w = g.wt_wave[i];
        (0x10..0xF0).contains(&w) && (w & 0xF0) != 0x80
    })
}

#[inline]
pub(super) fn sync_vibrato_from_primary(dst: &mut SidGenome, src: &SidGenome) {
    dst.has_vib = src.has_vib;
    dst.vibdelay = src.vibdelay;
    dst.vib_cmp = src.vib_cmp;
    dst.vib_shift = src.vib_shift;
}

#[inline]
pub(super) fn clear_vibrato(g: &mut SidGenome) {
    g.has_vib = 0;
    g.vibdelay = 0;
    g.vib_cmp = 0;
    g.vib_shift = 0;
}

/// Maps physical vibrato parameters `(vib_freq_hz, vib_depth_cents)` deterministically
/// to GT2 `(vib_cmp, vib_shift)` scaled for `multispeed` (`1x`/`2x`/`4x`), preventing
/// depth blow-up when `vib_cmp` scales with frame rate.
#[inline]
pub(crate) fn physical_vibrato_to_gt2(
    vib_freq_hz: f32,
    vib_depth_cents: f32,
    multispeed: i32,
) -> (u8, u8) {
    let ms_scale = if multispeed <= 0 { 0.5f32 } else { multispeed as f32 };
    let fps = crate::sid_model::PAL_FPS as f32 * ms_scale;
    let hz = vib_freq_hz.clamp(1.5, 12.0);
    let depth = vib_depth_cents.clamp(6.0, 95.0);
    let steps = (fps / (4.0 * hz)).round().clamp(2.0, 64.0) as i32;
    let vib_cmp = ((2 * (steps - 1)) & 0xFE).clamp(2, 0x7E) as u8;
    let actual_steps = ((vib_cmp as i32) / 2) + 1;
    let ideal_shift = ((actual_steps as f32) * 100.0 / depth).log2();
    let s_floor = (ideal_shift.floor() as i32).clamp(2, 7) as u8;
    let s_ceil = (ideal_shift.ceil() as i32).clamp(2, 7) as u8;
    let depth_for = |s: u8| -> f32 { (actual_steps as f32) * 100.0 / (1u32 << s) as f32 };
    let d_floor = depth_for(s_floor);
    let d_ceil = depth_for(s_ceil);
    let vib_shift = if d_floor <= 95.0 && (d_floor - depth).abs() <= (d_ceil - depth).abs() {
        s_floor
    } else {
        s_ceil
    };
    (vib_cmp, vib_shift)
}

/// Recovers approximate physical `(vib_freq_hz, vib_depth_cents)` from GT2 `(vib_cmp, vib_shift)`.
#[inline]
pub(crate) fn gt2_to_physical_vibrato(
    vib_cmp: u8,
    vib_shift: u8,
    multispeed: i32,
) -> (f32, f32) {
    let ms_scale = if multispeed <= 0 { 0.5f32 } else { multispeed as f32 };
    let fps = crate::sid_model::PAL_FPS as f32 * ms_scale;
    let steps = (((vib_cmp & 0x7E) as i32) / 2 + 1).max(1) as f32;
    let hz = fps / (4.0 * steps);
    let depth = steps * 100.0 / (1u32 << (vib_shift.min(7) as u32)) as f32;
    (hz, depth)
}

/// Perturbs GT2 vibrato in physical `(Hz, cents)` space, preserving `bit7` of `vib_cmp`.
#[inline]
pub(crate) fn perturb_physical_vibrato(
    rng: &mut SmallRng,
    vib_cmp: u8,
    vib_shift: u8,
    multispeed: i32,
) -> (u8, u8) {
    let (hz, depth) = gt2_to_physical_vibrato(vib_cmp, vib_shift, multispeed);
    let (next_hz, next_depth) = match rng.random_range(0..3) {
        0 => (hz * rng.random_range(0.75f32..=1.30f32), depth),
        1 => (hz, depth * rng.random_range(0.65f32..=1.45f32)),
        _ => (
            hz * rng.random_range(0.80f32..=1.25f32),
            depth * rng.random_range(0.70f32..=1.35f32),
        ),
    };
    let (new_cmp, new_shift) = physical_vibrato_to_gt2(
        next_hz.clamp(1.5, 12.0),
        next_depth.clamp(6.0, 95.0),
        multispeed,
    );
    ((vib_cmp & 0x80) | new_cmp, new_shift)
}

/// Builds a deduplicated physical `(vib_cmp, vib_shift)` candidate grid for coordinate descent.
pub(crate) fn physical_vibrato_grid(multispeed: i32, bit7: u8) -> Vec<(u8, u8)> {
    const HZ_GRID: [f32; 7] = [2.5, 3.5, 4.5, 5.5, 6.5, 8.0, 10.0];
    const DEPTH_GRID: [f32; 6] = [10.0, 18.0, 28.0, 42.0, 62.0, 85.0];
    let mut pairs = Vec::with_capacity(HZ_GRID.len() * DEPTH_GRID.len());
    for &hz in &HZ_GRID {
        for &depth in &DEPTH_GRID {
            let (cmp, sh) = physical_vibrato_to_gt2(hz, depth, multispeed);
            let pair = (bit7 | cmp, sh);
            if !pairs.contains(&pair) {
                pairs.push(pair);
            }
        }
    }
    pairs
}

#[inline]
pub(super) fn max_rendered_note_frames(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
) -> i32 {
    let ms = multispeed.clamp(0, 16);
    let ms_scale = if ms == 0 {
        0.5
    } else {
        ms as f64
    };
    let eff_fps = crate::sid_model::PAL_FPS * ms_scale;
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    samples
        .iter()
        .map(|s| {
            let g = s.gate_sec as f64;
            let tot = exact_sec.map_or(g + 0.45, |e| e.clamp(g + 0.12, g + 0.45));
            (tot * eff_fps).round() as i32
        })
        .max()
        .unwrap_or(100)
        .max(6)
}

#[inline]
pub(super) fn canonicalize_dead_vibrato(g: &mut SidGenome, max_note_frames: i32) {
    // Frame loop decrements vibdelay while > 1 across ticks 0..n_frames-1, so
    // vibdelay > max_note_frames guarantees vibrato executes 0 times (zero audio effect).
    if (g.has_vib != 0 || g.vibdelay > 0) && (g.vibdelay as i32) > max_note_frames.max(1) {
        clear_vibrato(g);
    }
}

#[inline]
pub(super) fn maybe_inherit_primary_vibrato(dst: &mut SidGenome, src: &SidGenome) {
    if src.has_vib != 0 && is_pitched_tonal_layer(dst) {
        sync_vibrato_from_primary(dst, src);
    }
}

#[inline]
pub(super) fn strip_ringmod_sync_bits(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    for w in &mut g.wt_wave[..n] {
        if (0x10..0xF0).contains(w) {
            *w &= !0x06;
        }
    }
    if g.firstwave < 0xFE {
        g.firstwave &= !0x06;
    }
}

#[inline]
pub(super) fn make_cross_filter(mode: u8, cutoff: u8, res: u8) -> FilterSpec {
    FilterSpec {
        filt_enabled: 1,
        filt_mode: mode,
        filt_cutoff: cutoff,
        filt_res: res,
        filt_voice_mask: 0x07,
        ..FilterSpec::default()
    }
}

pub(super) fn render_single_chip_layer_with_peak(
    g: &SidGenome,
    f_opt: Option<&FilterSpec>,
    detune_cents: f32,
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32, f32) {
    render_single_chip_layer_with_len_peak(
        g,
        f_opt,
        detune_cents,
        sample,
        renderer,
        aa_decim,
        None,
        exact_total_sec,
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn render_single_chip_layer_with_len_peak(
    g: &SidGenome,
    f_opt: Option<&FilterSpec>,
    detune_cents: f32,
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    min_total_sec: Option<f64>,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32, f32) {
    let (dry, n_frames, has_t0, env_peak) = renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
        g,
        sample.midi_pitch,
        sample.gate_sec as f64,
        sample.velocity_dyn as f64,
        1,
        true,
        detune_cents,
        aa_decim,
        min_total_sec,
        exact_total_sec,
    );
    let (wav, raw_peak) = renderer.apply_filter_to_dry_ex_with_peak(
        &dry,
        n_frames,
        has_t0,
        f_opt,
        g.role_ch,
        true,
        aa_decim,
        sample.midi_pitch,
        true,
    );
    (wav, env_peak, raw_peak)
}

pub(super) fn render_single_chip_layer(
    g: &SidGenome,
    f_opt: Option<&FilterSpec>,
    detune_cents: f32,
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32) {
    let (wav, env_peak, _) = render_single_chip_layer_with_peak(
        g,
        f_opt,
        detune_cents,
        sample,
        renderer,
        aa_decim,
        exact_total_sec,
    );
    (wav, env_peak)
}

pub fn render_cross_sid_mix(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<f32>, f32) {
    render_cross_sid_mix_exact(layers, sample, renderer, aa_decim, None)
}

pub fn render_cross_sid_mix_with_peak(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<f32>, f32, f32) {
    render_cross_sid_mix_exact_with_peak(layers, sample, renderer, aa_decim, None)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn eval_cross_sid_layers_ms_ex(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> f32 {
    if layers.is_empty() || samples.is_empty() || ref_feats.len() != samples.len() {
        return f32::INFINITY;
    }
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    for s in samples {
        let (mix, ep_max, raw_peak) =
            render_cross_sid_mix_exact_with_peak(layers, s, renderer, aa_decim, exact_sec);
        cand_feats.push(compute_audio_features_with_peak(
            &mix,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
            Some(raw_peak),
            RESID_PATCH_FLAG_IS_REF,
        ));
        dyns.push(s.velocity_dyn);
    }
    let extra_gs: Vec<&SidGenome> = layers[1..].iter().map(|l| l.0).collect();
    compute_patch_loss_ms(
        ref_feats,
        &cand_feats,
        layers[0].0,
        &dyns,
        brightness,
        ms_u8(multispeed),
    ) + crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats)
      + crate::loss::compute_extra_layers_pitch_penalty(ref_feats, &extra_gs)
}

pub(super) type CrossSidLayerTuple<'a> = (&'a SidGenome, Option<&'a FilterSpec>, f32, u8);

#[allow(clippy::too_many_arguments, clippy::type_complexity)]
pub(crate) fn eval_cross_sid_tiers_batch_ms_ex(
    tiers: &[(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Vec<f32> {
    let n_tiers = tiers.len();
    let n_s = samples.len();
    if n_tiers == 0 {
        return Vec::new();
    }
    if n_s == 0 || ref_feats.len() != n_s {
        return vec![f32::INFINITY; n_tiers];
    }

    let mut out = vec![f32::INFINITY; n_tiers];
    let mut resolved = vec![false; n_tiers];
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
        if cuda.has_gpu_loss_eval() && cuda.has_cross_sid_mix_gpu() {
            // 1. Batch all 1-layer 1V tiers (e.g., detuned 1V) on GPU in one call
            let mut single_1v_tier_idx: Vec<usize> = Vec::new();
            let mut single_1v_jobs: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = Vec::new();
            let mut single_1v_genomes: Vec<SidGenome> = Vec::new();
            let mut single_1v_pitches: Vec<i32> = Vec::new();
            let mut single_1v_gates: Vec<Option<f64>> = Vec::new();
            let mut single_1v_flags: Vec<u32> = Vec::new();

            // 2. Collect multi-layer (lc >= 2) tiers and deduplicate unique prefix layers 0..(lc - 1)
            let mut multi_tier_idx: Vec<usize> = Vec::new();
            let mut unique_layers: Vec<(SidGenome, Option<FilterSpec>, f32)> = Vec::new();
            let mut unique_layer_map: HashMap<(GenomeFilterCacheKey, i32), usize> = HashMap::new();
            let mut tier_prefix_ids: Vec<Vec<usize>> = Vec::new();

            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for (t_i, (layers, vm)) in tiers.iter().enumerate() {
                let lc = layers.len();
                if lc == 1 && *vm == 1 {
                    let (g0, f0, det0, _) = layers[0];
                    let cand_i = single_1v_tier_idx.len();
                    single_1v_tier_idx.push(t_i);
                    single_1v_genomes.push(*g0);
                    for (s_idx, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames_ex(
                            g0,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            det0,
                        );
                        single_1v_jobs.push((
                            cand_i * n_s + s_idx,
                            build_gpu_note_job_with_filter(&vf, g0, f0, renderer, true, s.midi_pitch),
                        ));
                        single_1v_pitches.push(s.midi_pitch);
                        single_1v_gates.push(Some(s.gate_sec as f64));
                        single_1v_flags.push(candidate_patch_flags(g0, f0, &ref_feats[s_idx], false));
                    }
                } else if (2..=3).contains(&lc) {
                    let mut p_ids = Vec::with_capacity(lc - 1);
                    for &(g, f_opt, det, _) in &layers[..lc - 1] {
                        let k = (
                            genome_filter_cache_key(g, f_opt, 1, multispeed),
                            (det * 100.0).round() as i32,
                        );
                        let u_id = *unique_layer_map.entry(k).or_insert_with(|| {
                            let id = unique_layers.len();
                            unique_layers.push((*g, f_opt.copied(), det));
                            id
                        });
                        p_ids.push(u_id);
                    }
                    multi_tier_idx.push(t_i);
                    tier_prefix_ids.push(p_ids);
                }
            }

            if !single_1v_tier_idx.is_empty() {
                if let Some(losses) = try_upload_ref_handle(ref_feats).and_then(|ref_h| {
                    try_eval_note_losses_cuda(
                        &single_1v_jobs,
                        &ref_h,
                        &single_1v_genomes,
                        &single_1v_pitches,
                        &single_1v_gates,
                        &dyns,
                        Some(&single_1v_flags),
                        renderer,
                        aa_decim,
                        brightness,
                        ms_u8(multispeed),
                        true,
                        false,
                    )
                }) {
                    for (t_i, l) in single_1v_tier_idx.into_iter().zip(losses) {
                        out[t_i] = l;
                        resolved[t_i] = true;
                    }
                }
            }

            if !multi_tier_idx.is_empty() && !unique_layers.is_empty() {
                let mut prefix_jobs: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                    Vec::with_capacity(unique_layers.len() * n_s);
                for (u_id, (g, f_opt, det)) in unique_layers.iter().enumerate() {
                    for (s_idx, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            *det,
                        );
                        prefix_jobs.push((
                            u_id * n_s + s_idx,
                            build_gpu_note_job_with_filter(&vf, g, f_opt.as_ref(), renderer, true, s.midi_pitch),
                        ));
                    }
                }

                if let Some((all_w, all_p, all_r)) = try_render_note_jobs_cuda(prefix_jobs, renderer, aa_decim)
                {
                    let n_multi = multi_tier_idx.len();
                    let mut owned_fixed: Vec<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32)> =
                        Vec::with_capacity(n_multi);
                    let mut last_layer_jobs: Vec<crate::cuda_backend::GpuNoteJob> =
                        Vec::with_capacity(n_multi * n_s);

                    for (m_i, &t_i) in multi_tier_idx.iter().enumerate() {
                        let layers = &tiers[t_i].0;
                        let lc = layers.len();
                        let p_ids = &tier_prefix_ids[m_i];
                        if lc == 2 {
                            let b0 = p_ids[0] * n_s;
                            owned_fixed.push(scale_layer_wavs(
                                &all_w[b0..b0 + n_s],
                                &all_p[b0..b0 + n_s],
                                &all_r[b0..b0 + n_s],
                                layers[0].3,
                            ));
                        } else {
                            let b0 = p_ids[0] * n_s;
                            let b1 = p_ids[1] * n_s;
                            owned_fixed.push(sum_two_weighted_layer_wavs(
                                &all_w[b0..b0 + n_s],
                                &all_p[b0..b0 + n_s],
                                &all_r[b0..b0 + n_s],
                                layers[0].3,
                                &all_w[b1..b1 + n_s],
                                &all_p[b1..b1 + n_s],
                                &all_r[b1..b1 + n_s],
                                layers[1].3,
                            ));
                        }
                        let (last_g, last_f_opt, last_det, _) = layers[lc - 1];
                        for s in samples {
                            let vf = renderer.build_voice_frames_ex(
                                last_g,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                last_det,
                            );
                            last_layer_jobs.push(build_gpu_note_job_with_filter(
                                &vf,
                                last_g,
                                last_f_opt,
                                renderer,
                                true,
                                s.midi_pitch,
                            ));
                        }
                    }

                    let fixed_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = owned_fixed
                        .iter()
                        .map(|(fw, fp, fr, fg)| (fw.as_slice(), fp.as_slice(), fr.as_slice(), *fg))
                        .collect();
                    let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = multi_tier_idx
                        .iter()
                        .enumerate()
                        .map(|(m_i, &t_i)| {
                            let layers = &tiers[t_i].0;
                            let last_vol = layers[layers.len() - 1].3;
                            (m_i, m_i, last_vol, layers[0].0)
                        })
                        .collect();

                    let _ts = CrossSidTraceScope::enter("eval_tier_last");
                    if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                        &last_layer_jobs,
                        &fixed_groups,
                        &mix_cands,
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
                        for (t_i, l) in multi_tier_idx.into_iter().zip(losses) {
                            let extra_gs: Vec<&SidGenome> = tiers[t_i].0[1..].iter().map(|x| x.0).collect();
                            out[t_i] = l + crate::loss::compute_extra_layers_pitch_penalty(ref_feats, &extra_gs);
                            resolved[t_i] = true;
                        }
                    }
                }
            }
        }
    }

    let remaining: Vec<usize> = (0..n_tiers).filter(|&i| !resolved[i]).collect();
    if !remaining.is_empty() {
        let eval_rem = |&t_i: &usize| -> (usize, f32) {
            let (ref layers, vm) = tiers[t_i];
            let l_val = if layers.len() == 1 && layers[0].2.abs() <= 1e-4 {
                eval_single_genome_ms_ex_with_fine_am(
                    layers[0].0,
                    samples,
                    ref_feats,
                    layers[0].1,
                    renderer,
                    EvalGenomeMsConfig {
                        voices_mode: vm,
                        multispeed,
                        brightness,
                        aa_decimation: aa_decim,
                        fast_f1: false,
                    },
                )
            } else {
                eval_cross_sid_layers_ms_ex(
                    layers,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            };
            (t_i, l_val)
        };
        let rem_results: Vec<(usize, f32)> = if use_par && remaining.len() > 1 {
            remaining.par_iter().map(eval_rem).collect()
        } else {
            remaining.iter().map(eval_rem).collect()
        };
        for (t_i, l) in rem_results {
            out[t_i] = l;
        }
    }
    out
}

/// Evaluates all `(tier, target)` entries in `chipforge_eval_cross_matrix_batch_ex` grouped by
/// duration bucket so each bucket (e.g. `short` ~21f, `long` ~62f, `sustained` ~132f) launches
/// only ONE 1V GPU feature batch + ONE multi-layer prefix/mix GPU feature batch instead of
/// separate tiny per-target launches / CPU fallbacks.
#[allow(clippy::too_many_arguments, clippy::type_complexity)]
pub(crate) fn eval_cross_matrix_buckets_ms_ex(
    targets: &[(usize, &[NoteSample], &[AudioFeatures], f32)],
    num_targets: usize,
    tiers: &[(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)],
    multispeed: i32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
    out_slice: &mut [f32],
) {
    let n_tiers = tiers.len();
    if targets.is_empty() || n_tiers == 0 {
        return;
    }

    let ms_val = ms_u8(multispeed);
    let mut resolved = vec![vec![false; num_targets]; n_tiers];

    // Group targets into duration buckets (differing by <= 1 estimated frame so even +1 test_f0
    // stays within the <= 2-frame tolerance of the CUDA kernels).
    let mut indexed_nf: Vec<(usize, usize)> = Vec::with_capacity(targets.len());
    for (t_pos, &(_, samp_sub, ref_feats, _)) in targets.iter().enumerate() {
        if samp_sub.is_empty() || ref_feats.len() != samp_sub.len() {
            continue;
        }
        let exact_sec = uniform_exact_total_sec(samp_sub, ref_feats);
        let max_gate = samp_sub.iter().map(|s| s.gate_sec as f64).fold(0.0f64, f64::max);
        let pitch0 = samp_sub[0].midi_pitch;
        let nf_est = renderer
            .build_voice_frames_ex(
                &SidGenome::default(),
                pitch0,
                max_gate,
                1.0,
                1,
                false,
                None,
                exact_sec,
                0.0,
            )
            .n_frames
            .max(1);
        indexed_nf.push((nf_est, t_pos));
    }
    indexed_nf.sort_unstable_by_key(|&(nf, pos)| (nf, pos));

    let mut buckets: Vec<Vec<usize>> = Vec::new();
    let mut cur_min_nf = 0usize;
    for (nf, t_pos) in indexed_nf {
        if buckets.is_empty() || nf > cur_min_nf + 1 {
            buckets.push(vec![t_pos]);
            cur_min_nf = nf;
        } else {
            buckets.last_mut().unwrap().push(t_pos);
        }
    }

    let one_v_tiers: Vec<usize> = (0..n_tiers)
        .filter(|&t_i| tiers[t_i].0.len() == 1 && tiers[t_i].1 == 1)
        .collect();
    let multi_tiers: Vec<usize> = (0..n_tiers)
        .filter(|&t_i| {
            let lc = tiers[t_i].0.len();
            (2..=3).contains(&lc)
        })
        .collect();

    if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
        let can_feat = cuda.has_gpu_feature_extraction();
        let can_mix = cuda.has_cross_sid_mix_gpu() && can_feat;

        for bucket in &buckets {
            if bucket.is_empty() {
                continue;
            }
            let target_dyns: Vec<Vec<f32>> = bucket
                .iter()
                .map(|&t_pos| targets[t_pos].1.iter().map(|s| s.velocity_dyn).collect())
                .collect();
            let target_exact_secs: Vec<Option<f64>> = bucket
                .iter()
                .map(|&t_pos| uniform_exact_total_sec(targets[t_pos].1, targets[t_pos].2))
                .collect();

            // --- Batch 1: ALL 1V tiers across ALL targets in this bucket in ONE GPU launch ---
            if can_feat && !one_v_tiers.is_empty() {
                let mut jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
                let mut pitches: Vec<i32> = Vec::new();
                let mut gates: Vec<Option<f64>> = Vec::new();
                let mut flags: Vec<u32> = Vec::new();
                let mut slices: Vec<(usize, usize, usize, usize)> = Vec::new();
                let (mut min_nf, mut max_nf) = (usize::MAX, 0usize);

                for &t_i in &one_v_tiers {
                    let (g0, f0, det0, _) = tiers[t_i].0[0];
                    for (b_i, &t_pos) in bucket.iter().enumerate() {
                        let (_, samp_sub, ref_feats, _) = targets[t_pos];
                        let exact_sec = target_exact_secs[b_i];
                        let feat_start = jobs.len();
                        for (s_idx, s) in samp_sub.iter().enumerate() {
                            let vf = renderer.build_voice_frames_ex(
                                g0,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                det0,
                            );
                            let job = build_gpu_note_job_with_filter(&vf, g0, f0, renderer, true, s.midi_pitch);
                            let nf = job.frame_ctrl.len().max(1);
                            min_nf = min_nf.min(nf);
                            max_nf = max_nf.max(nf);
                            jobs.push(job);
                            pitches.push(s.midi_pitch);
                            gates.push(Some(s.gate_sec as f64));
                            flags.push(candidate_patch_flags(g0, f0, &ref_feats[s_idx], false));
                        }
                        slices.push((t_i, b_i, feat_start, samp_sub.len()));
                    }
                }

                if !jobs.is_empty() && max_nf > 0 && max_nf <= 256 && max_nf.saturating_sub(min_nf) <= 2 {
                    let n_out = max_nf * renderer.samples_per_frame;
                    if let Ok(all_feats) = cuda.render_fused_features_batch(
                        &jobs,
                        &pitches,
                        &gates,
                        Some(&flags),
                        fused_batch_cfg(renderer, max_nf, n_out, aa_decim),
                    ) {
                        if all_feats.len() == jobs.len() {
                            let score_item = |&(t_i, b_i, f_start, f_len): &(usize, usize, usize, usize)| {
                                let t_pos = bucket[b_i];
                                let (m_idx, _, ref_feats, bright) = targets[t_pos];
                                let g0 = tiers[t_i].0[0].0;
                                let l_val = compute_patch_loss_ms(
                                    ref_feats,
                                    &all_feats[f_start..f_start + f_len],
                                    g0,
                                    &target_dyns[b_i],
                                    bright,
                                    ms_val,
                                );
                                (t_i, m_idx, l_val)
                            };
                            let scored: Vec<(usize, usize, f32)> = if use_par && slices.len() > 8 {
                                slices.par_iter().map(score_item).collect()
                            } else {
                                slices.iter().map(score_item).collect()
                            };
                            for (t_i, m_idx, l_val) in scored {
                                out_slice[t_i * num_targets + m_idx] = l_val;
                                resolved[t_i][m_idx] = true;
                            }
                        }
                    }
                }
            }

            // --- Batch 2: ALL Multi-layer (2V/3V) tiers across ALL targets in this bucket ---
            if can_mix && !multi_tiers.is_empty() {
                let mut unique_prefix_map: HashMap<(GenomeFilterCacheKey, i32, usize), usize> =
                    HashMap::new();
                let mut unique_prefix_specs: Vec<(SidGenome, Option<FilterSpec>, f32, usize)> =
                    Vec::new();
                let mut pair_prefix_ids: Vec<(usize, usize, Vec<usize>)> =
                    Vec::with_capacity(multi_tiers.len() * bucket.len());

                for &t_i in &multi_tiers {
                    let layers = &tiers[t_i].0;
                    let lc = layers.len();
                    for b_i in 0..bucket.len() {
                        let mut p_ids = Vec::with_capacity(lc - 1);
                        for &(g, f_opt, det, _) in &layers[..lc - 1] {
                            let k = (
                                genome_filter_cache_key(g, f_opt, 1, multispeed),
                                (det * 100.0).round() as i32,
                                b_i,
                            );
                            let u_id = *unique_prefix_map.entry(k).or_insert_with(|| {
                                let id = unique_prefix_specs.len();
                                unique_prefix_specs.push((*g, f_opt.copied(), det, b_i));
                                id
                            });
                            p_ids.push(u_id);
                        }
                        pair_prefix_ids.push((t_i, b_i, p_ids));
                    }
                }

                let mut prefix_jobs: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = Vec::new();
                let mut prefix_ranges: Vec<(usize, usize)> =
                    Vec::with_capacity(unique_prefix_specs.len());
                for (g, f_opt, det, b_i) in &unique_prefix_specs {
                    let samp_sub = targets[bucket[*b_i]].1;
                    let exact_sec = target_exact_secs[*b_i];
                    let start = prefix_jobs.len();
                    for s in samp_sub {
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            *det,
                        );
                        let j_idx = prefix_jobs.len();
                        prefix_jobs.push((
                            j_idx,
                            build_gpu_note_job_with_filter(&vf, g, f_opt.as_ref(), renderer, true, s.midi_pitch),
                        ));
                    }
                    prefix_ranges.push((start, samp_sub.len()));
                }

                if let Some((all_w, all_p, all_r)) =
                    try_render_note_jobs_cuda(prefix_jobs, renderer, aa_decim)
                {
                    let mut owned_fixed: Vec<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32)> =
                        Vec::with_capacity(pair_prefix_ids.len());
                    let mut last_layer_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
                    let mut pair_job_slices: Vec<(usize, usize, usize, usize, usize, usize)> =
                        Vec::with_capacity(pair_prefix_ids.len());
                    let (mut min_nf, mut max_nf) = (usize::MAX, 0usize);

                    for (fg_idx, (t_i, b_i, p_ids)) in pair_prefix_ids.iter().enumerate() {
                        let layers = &tiers[*t_i].0;
                        let lc = layers.len();
                        if lc == 2 {
                            let (s0, l0) = prefix_ranges[p_ids[0]];
                            owned_fixed.push(scale_layer_wavs(
                                &all_w[s0..s0 + l0],
                                &all_p[s0..s0 + l0],
                                &all_r[s0..s0 + l0],
                                layers[0].3,
                            ));
                        } else {
                            let (s0, l0) = prefix_ranges[p_ids[0]];
                            let (s1, l1) = prefix_ranges[p_ids[1]];
                            owned_fixed.push(sum_two_weighted_layer_wavs(
                                &all_w[s0..s0 + l0],
                                &all_p[s0..s0 + l0],
                                &all_r[s0..s0 + l0],
                                layers[0].3,
                                &all_w[s1..s1 + l1],
                                &all_p[s1..s1 + l1],
                                &all_r[s1..s1 + l1],
                                layers[1].3,
                            ));
                        }
                        let samp_sub = targets[bucket[*b_i]].1;
                        let exact_sec = target_exact_secs[*b_i];
                        let (last_g, last_f_opt, last_det, _) = layers[lc - 1];
                        let job_start = last_layer_jobs.len();
                        for s in samp_sub {
                            let vf = renderer.build_voice_frames_ex(
                                last_g,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                last_det,
                            );
                            let job = build_gpu_note_job_with_filter(
                                &vf,
                                last_g,
                                last_f_opt,
                                renderer,
                                true,
                                s.midi_pitch,
                            );
                            let nf = job.frame_ctrl.len().max(1);
                            min_nf = min_nf.min(nf);
                            max_nf = max_nf.max(nf);
                            last_layer_jobs.push(job);
                        }
                        pair_job_slices.push((*t_i, *b_i, fg_idx, job_start, samp_sub.len(), 0));
                    }

                    if !last_layer_jobs.is_empty()
                        && max_nf > 0
                        && max_nf <= 256
                        && max_nf.saturating_sub(min_nf) <= 2
                    {
                        let n_out = max_nf * renderer.samples_per_frame;
                        let mut common_fixed_len = n_out;
                        for (fw, _, _, _) in &owned_fixed {
                            for w in fw {
                                common_fixed_len = common_fixed_len.min(w.len());
                            }
                        }
                        if common_fixed_len > 0
                            && common_fixed_len + 2 * renderer.samples_per_frame >= n_out
                        {
                            let mut b_fixed_refs: Vec<&[f32]> = Vec::new();
                            let mut b_fixed_peaks: Vec<f32> = Vec::new();
                            let mut b_fixed_raw_peaks: Vec<f32> = Vec::new();
                            let mut fixed_offsets: Vec<usize> = Vec::with_capacity(owned_fixed.len());
                            for (fw, fp, fr, _) in &owned_fixed {
                                fixed_offsets.push(b_fixed_refs.len());
                                for (s_idx, w) in fw.iter().enumerate() {
                                    b_fixed_refs.push(&w[..common_fixed_len]);
                                    b_fixed_peaks.push(fp[s_idx]);
                                    b_fixed_raw_peaks.push(fr[s_idx]);
                                }
                            }

                            let mut b_mixes: Vec<crate::cuda_backend::CrossSidMixSpec> =
                                Vec::with_capacity(last_layer_jobs.len());
                            for item in &mut pair_job_slices {
                                let (t_i, b_i, fg_idx, job_start, n_s_k, _) = *item;
                                let layers = &tiers[t_i].0;
                                let last_vol = layers[layers.len() - 1].3;
                                let fg_gain = owned_fixed[fg_idx].3;
                                let f_off = fixed_offsets[fg_idx];
                                let samp_sub = targets[bucket[b_i]].1;
                                item.5 = b_mixes.len();
                                for (s_idx, samp) in samp_sub.iter().enumerate() {
                                    b_mixes.push(crate::cuda_backend::CrossSidMixSpec {
                                        layer_job_idx: job_start + s_idx,
                                        fixed_idx: f_off + s_idx,
                                        fixed_gain_sum: fg_gain,
                                        layer_vol: last_vol,
                                        midi_pitch: samp.midi_pitch,
                                        gate_sec: Some(samp.gate_sec as f64),
                                    });
                                }
                                debug_assert_eq!(n_s_k, samp_sub.len());
                            }

                            if let Ok(all_feats) = cuda.render_cross_sid_layer_mix_features(
                                &crate::cuda_backend::CrossSidMixInputs {
                                    layer_jobs: &last_layer_jobs,
                                    fixed_wavs: &b_fixed_refs,
                                    fixed_peaks: &b_fixed_peaks,
                                    fixed_raw_peaks: &b_fixed_raw_peaks,
                                    mixes: &b_mixes,
                                },
                                None,
                                fused_batch_cfg(renderer, max_nf, n_out, aa_decim),
                            ) {
                                if all_feats.len() == b_mixes.len() {
                                    let score_multi =
                                        |&(t_i, b_i, _, _, n_s_k, mix_start): &(
                                            usize,
                                            usize,
                                            usize,
                                            usize,
                                            usize,
                                            usize,
                                        )| {
                                            let t_pos = bucket[b_i];
                                            let (m_idx, _, ref_feats, bright) = targets[t_pos];
                                            let primary_g1 = tiers[t_i].0[0].0;
                                            let l_val = compute_patch_loss_ms(
                                                ref_feats,
                                                &all_feats[mix_start..mix_start + n_s_k],
                                                primary_g1,
                                                &target_dyns[b_i],
                                                bright,
                                                ms_val,
                                            );
                                            (t_i, m_idx, l_val)
                                        };
                                    let scored: Vec<(usize, usize, f32)> =
                                        if use_par && pair_job_slices.len() > 8 {
                                            pair_job_slices.par_iter().map(score_multi).collect()
                                        } else {
                                            pair_job_slices.iter().map(score_multi).collect()
                                        };
                                    for (t_i, m_idx, l_val) in scored {
                                        out_slice[t_i * num_targets + m_idx] = l_val;
                                        resolved[t_i][m_idx] = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // Fallback for any unresolved (tier, target) entries (SameChip2v/3v vm>1 or no CUDA)
    for &(m_idx, samp_sub, ref_feats, bright) in targets {
        let mut unres_1v_idx: Vec<usize> = Vec::new();
        let mut unres_1v_pairs: Vec<(SidGenome, FilterSpec)> = Vec::new();
        let mut unres_other_idx: Vec<usize> = Vec::new();
        for (t_i, (layers, vm)) in tiers.iter().enumerate() {
            if resolved[t_i][m_idx] || layers.is_empty() || layers.len() > 3 {
                continue;
            }
            if layers.len() == 1 && *vm == 1 && layers[0].2.abs() <= 1e-4 {
                unres_1v_idx.push(t_i);
                unres_1v_pairs.push((
                    *layers[0].0,
                    layers[0].1.copied().unwrap_or_default(),
                ));
            } else {
                unres_other_idx.push(t_i);
            }
        }
        if !unres_1v_pairs.is_empty() {
            let losses_1v = eval_genome_filter_pairs_ms_ex(
                &unres_1v_pairs,
                samp_sub,
                ref_feats,
                1,
                multispeed,
                bright,
                renderer,
                aa_decim,
                use_par,
                false,
            );
            for (t_i, l_val) in unres_1v_idx.into_iter().zip(losses_1v) {
                out_slice[t_i * num_targets + m_idx] = l_val;
            }
        }
        if !unres_other_idx.is_empty() {
            let batch_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> =
                unres_other_idx
                    .iter()
                    .map(|&t_i| tiers[t_i].clone())
                    .collect();
            let other_losses = eval_cross_sid_tiers_batch_ms_ex(
                &batch_specs,
                samp_sub,
                ref_feats,
                multispeed,
                bright,
                renderer,
                aa_decim,
                use_par,
            );
            for (t_i, l_val) in unres_other_idx.into_iter().zip(other_losses) {
                out_slice[t_i * num_targets + m_idx] = l_val;
            }
        }
    }
}

pub fn render_cross_sid_mix_exact(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32) {
    let (mix, max_ep, _) = render_cross_sid_mix_with_len_peak(
        layers,
        sample,
        renderer,
        aa_decim,
        exact_total_sec,
        exact_total_sec,
    );
    (mix, max_ep)
}

pub(super) fn render_cross_sid_mix_exact_with_peak(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32, f32) {
    render_cross_sid_mix_with_len_peak(layers, sample, renderer, aa_decim, None, exact_total_sec)
}

fn render_cross_sid_mix_with_len_peak(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample: &NoteSample,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    min_total_sec: Option<f64>,
    exact_total_sec: Option<f64>,
) -> (Vec<f32>, f32, f32) {
    if layers.is_empty() {
        return (Vec::new(), 0.0, 0.0);
    }
    let total_gain: f32 = layers
        .iter()
        .map(|l| layer_vol_to_gain(l.3))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut mix: Vec<f32> = Vec::new();
    let mut max_ep = 0.0f32;
    let mut max_layer_scaled_peak = 0.0f32;
    for &(g, f_opt, detune_cents, vol) in layers {
        let (y, ep, y_raw_peak) = render_single_chip_layer_with_len_peak(
            g,
            f_opt,
            detune_cents,
            sample,
            renderer,
            aa_decim,
            min_total_sec,
            exact_total_sec,
        );
        if ep > max_ep {
            max_ep = ep;
        }
        let g_k = layer_vol_to_gain(vol) * inv_gain;
        if y_raw_peak > 1.0 {
            max_layer_scaled_peak = max_layer_scaled_peak.max(y_raw_peak * g_k);
        }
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
    let raw_peak = peak.max(max_layer_scaled_peak);
    if peak > 1.0 {
        let inv_p = 1.0 / peak;
        for v in &mut mix {
            *v *= inv_p;
        }
    }
    (mix, max_ep, raw_peak)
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
            render_single_chip_layer(g, f_opt, detune_cents, sample, renderer, aa_decim, None);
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

pub(super) fn render_layer_wavs_with_peak(
    g: &SidGenome,
    f: &FilterSpec,
    detune_cents: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (Vec<Vec<f32>>, Vec<f32>, Vec<f32>) {
    let f_opt = active_filter_opt(f);
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let mut wavs = Vec::with_capacity(samples.len());
    let mut peaks = Vec::with_capacity(samples.len());
    let mut raw_peaks = Vec::with_capacity(samples.len());
    for s in samples {
        let (w, ep, rp) = render_single_chip_layer_with_peak(
            g,
            f_opt,
            detune_cents,
            s,
            renderer,
            aa_decim,
            exact_sec,
        );
        wavs.push(w);
        peaks.push(ep);
        raw_peaks.push(rp);
    }
    (wavs, peaks, raw_peaks)
}

#[inline]
pub(super) fn combine_mix_raw_peak(
    mix_peak: f32,
    fixed_weighted_raw_peak: f32,
    fixed_gain_sum: f32,
    layer_raw_peak: f32,
    layer_vol: u8,
) -> f32 {
    let g_k = layer_vol_to_gain(layer_vol);
    let inv_gain = 1.0f32 / (fixed_gain_sum + g_k).max(1e-6);
    let mut raw_pk = mix_peak;
    if fixed_weighted_raw_peak > 0.0 {
        raw_pk = raw_pk.max(fixed_weighted_raw_peak * inv_gain);
    }
    if layer_raw_peak > 1.0 {
        raw_pk = raw_pk.max(layer_raw_peak * g_k * inv_gain);
    }
    raw_pk
}

pub(super) fn scale_layer_wavs(
    wavs: &[Vec<f32>],
    peaks: &[f32],
    raw_peaks: &[f32],
    vol: u8,
) -> (Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32) {
    let g = layer_vol_to_gain(vol);
    let scaled_wavs: Vec<Vec<f32>> = wavs
        .iter()
        .map(|w| w.iter().map(|&v| v * g).collect())
        .collect();
    let weighted_raw_peaks: Vec<f32> = raw_peaks
        .iter()
        .map(|&rp| if rp > 1.0 { rp * g } else { 0.0 })
        .collect();
    (scaled_wavs, peaks.to_vec(), weighted_raw_peaks, g)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn sum_two_weighted_layer_wavs(
    a_wavs: &[Vec<f32>],
    a_peaks: &[f32],
    a_raw_peaks: &[f32],
    a_vol: u8,
    b_wavs: &[Vec<f32>],
    b_peaks: &[f32],
    b_raw_peaks: &[f32],
    b_vol: u8,
) -> (Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32) {
    let ga = layer_vol_to_gain(a_vol);
    let gb = layer_vol_to_gain(b_vol);
    let n_s = a_wavs.len().min(b_wavs.len());
    let mut out_wavs = Vec::with_capacity(n_s);
    let mut out_peaks = Vec::with_capacity(n_s);
    let mut out_raw_peaks = Vec::with_capacity(n_s);
    for i in 0..n_s {
        let n = a_wavs[i].len().min(b_wavs[i].len());
        let mut sum = Vec::with_capacity(n);
        for j in 0..n {
            sum.push(ga * a_wavs[i][j] + gb * b_wavs[i][j]);
        }
        out_wavs.push(sum);
        out_peaks.push(a_peaks[i].max(b_peaks[i]));
        let ar = a_raw_peaks.get(i).copied().unwrap_or(0.0);
        let br = b_raw_peaks.get(i).copied().unwrap_or(0.0);
        let aw = if ar > 1.0 { ar * ga } else { 0.0 };
        let bw = if br > 1.0 { br * gb } else { 0.0 };
        out_raw_peaks.push(aw.max(bw));
    }
    (out_wavs, out_peaks, out_raw_peaks, ga + gb)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_rendered_layer_vols_ex(
    layer_wavs: &[Vec<f32>],
    layer_peaks: &[f32],
    layer_raw_peaks: &[f32],
    cand_vols: &[u8],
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
    sr: u32,
    fast_f1: bool,
    use_par: bool,
) -> (f32, u8) {
    let flags = if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 };
    let ms_val = ms_u8(multispeed);
    let eval_one_vol = |&vol_raw: &u8| -> (f32, u8) {
        let vol = vol_raw.clamp(1, 15);
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (i, s) in samples.iter().enumerate() {
            let (mix, mix_peak) = mix_fixed_and_layer_vol_with_peak(
                &fixed_sum_wavs[i],
                fixed_gain_sum,
                &layer_wavs[i],
                vol,
            );
            let raw_peak = combine_mix_raw_peak(
                mix_peak,
                fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
                fixed_gain_sum,
                layer_raw_peaks.get(i).copied().unwrap_or(0.0),
                vol,
            );
            let ep_max = fixed_peaks[i].max(layer_peaks[i]);
            cand_feats.push(compute_audio_features_with_peak(
                &mix,
                sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep_max,
                Some(raw_peak),
                flags,
            ));
        }
        let loss = compute_patch_loss_ms(ref_feats, &cand_feats, primary_g1, dyns, brightness, ms_val)
            + if fast_f1 {
                0.0
            } else {
                crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats)
            };
        (loss, vol)
    };
    let scored: Vec<(f32, u8)> = if use_par && cand_vols.len() >= 2 {
        cand_vols.par_iter().map(eval_one_vol).collect()
    } else {
        cand_vols.iter().map(eval_one_vol).collect()
    };
    let mut best_loss = f32::INFINITY;
    let mut best_vol = cand_vols.first().copied().unwrap_or(15).clamp(1, 15);
    for (loss, vol) in scored {
        if loss < best_loss {
            best_loss = loss;
            best_vol = vol;
        }
    }
    (best_loss, best_vol)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_rendered_layer_vols(
    layer_wavs: &[Vec<f32>],
    layer_peaks: &[f32],
    layer_raw_peaks: &[f32],
    cand_vols: &[u8],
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
    sr: u32,
    fast_f1: bool,
) -> (f32, u8) {
    eval_rendered_layer_vols_ex(
        layer_wavs,
        layer_peaks,
        layer_raw_peaks,
        cand_vols,
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
        primary_g1,
        samples,
        ref_feats,
        dyns,
        multispeed,
        brightness,
        sr,
        fast_f1,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_layer_against_fixed(
    cand_g: &SidGenome,
    cand_f: &FilterSpec,
    cand_detune_cents: f32,
    cand_vol: u8,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    fast_f1: bool,
) -> f32 {
    let f_opt = active_filter_opt(cand_f);
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    let flags = if fast_f1 { RESID_PATCH_FLAG_FAST_F1 } else { 0 };
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    for (i, s) in samples.iter().enumerate() {
        let (y, ep, y_raw_peak) = render_single_chip_layer_with_peak(
            cand_g,
            f_opt,
            cand_detune_cents,
            s,
            renderer,
            aa_decim,
            exact_sec,
        );
        let (mix, mix_peak) =
            mix_fixed_and_layer_vol_with_peak(&fixed_sum_wavs[i], fixed_gain_sum, &y, cand_vol);
        let raw_peak = combine_mix_raw_peak(
            mix_peak,
            fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
            fixed_gain_sum,
            y_raw_peak,
            cand_vol,
        );
        let ep_max = fixed_peaks[i].max(ep);
        cand_feats.push(compute_audio_features_with_peak(
            &mix,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
            Some(raw_peak),
            flags,
        ));
        dyns.push(s.velocity_dyn);
    }
    let primary_g1 = primary_g1_if_fixed.unwrap_or(cand_g);
    compute_patch_loss_ms(
        ref_feats,
        &cand_feats,
        primary_g1,
        &dyns,
        brightness,
        ms_u8(multispeed),
    )
}

pub(super) type FixedLayerAudioGroup<'a> = (&'a [Vec<f32>], &'a [f32], &'a [f32], f32);

#[allow(clippy::too_many_arguments)]
pub(super) fn try_eval_cross_sid_mix_batches_cuda(
    layer_jobs: &[crate::cuda_backend::GpuNoteJob],
    fixed_groups: &[FixedLayerAudioGroup<'_>],
    mix_cands: &[(usize, usize, u8, &SidGenome)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
    fast_f1: bool,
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
    if !layer_jobs.len().is_multiple_of(n_s) {
        return None;
    }
    let n_layer_groups = layer_jobs.len() / n_s;

    let n_cands = mix_cands.len();
    let ms_val = ms_u8(multispeed);
    let min_nf = layer_jobs.iter().map(|j| j.frame_ctrl.len().max(1)).min().unwrap_or(1);
    let max_nf = layer_jobs.iter().map(|j| j.frame_ctrl.len().max(1)).max().unwrap_or(1);
    if max_nf <= 256 && (max_nf - min_nf) <= 2 && cuda.has_gpu_loss_eval() {
        if let Some(ref_h) = try_upload_ref_handle(ref_feats) {
            let n_out = max_nf * renderer.samples_per_frame;
            let mut common_fixed_len = n_out;
            let mut fixed_ok = true;
            for &(fw, fp, _, _) in fixed_groups {
                if fw.len() < n_s || fp.len() < n_s {
                    fixed_ok = false;
                    break;
                }
                for fw_s in fw.iter().take(n_s) {
                    common_fixed_len = common_fixed_len.min(fw_s.len());
                }
            }
            if fixed_ok
                && common_fixed_len > 0
                && common_fixed_len + 2 * renderer.samples_per_frame >= n_out
            {
                let mut b_fixed_refs: Vec<&[f32]> = Vec::with_capacity(fixed_groups.len() * n_s);
                let mut b_fixed_peaks: Vec<f32> = Vec::with_capacity(fixed_groups.len() * n_s);
                let mut b_fixed_raw_peaks: Vec<f32> = Vec::with_capacity(fixed_groups.len() * n_s);
                for &(fw, fp, fr, _) in fixed_groups {
                    for s_idx in 0..n_s {
                        b_fixed_refs.push(&fw[s_idx][..common_fixed_len]);
                        b_fixed_peaks.push(fp[s_idx]);
                        b_fixed_raw_peaks.push(fr.get(s_idx).copied().unwrap_or(0.0));
                    }
                }
                let mut b_mixes = Vec::with_capacity(n_cands * n_s);
                let mut mix_genomes = Vec::with_capacity(n_cands);
                for &(lg_idx, fg_idx, vol, pg) in mix_cands {
                    mix_genomes.push(*pg);
                    let fg_gain = fixed_groups[fg_idx].3;
                    for (s_idx, samp) in samples.iter().enumerate() {
                        b_mixes.push(crate::cuda_backend::CrossSidMixSpec {
                            layer_job_idx: lg_idx * n_s + s_idx,
                            fixed_idx: fg_idx * n_s + s_idx,
                            fixed_gain_sum: fg_gain,
                            layer_vol: vol,
                            midi_pitch: samp.midi_pitch,
                            gate_sec: Some(samp.gate_sec as f64),
                        });
                    }
                }
                let batch_fast_f1 = gate_batch_fast_f1(fast_f1, &mix_genomes, ref_feats);
                let b_flags: Option<Vec<u32>> = if batch_fast_f1 {
                    Some(vec![RESID_PATCH_FLAG_FAST_F1; b_mixes.len()])
                } else {
                    None
                };
                if let Ok(losses) = cuda.render_cross_sid_layer_mix_losses(
                    &crate::cuda_backend::CrossSidMixInputs {
                        layer_jobs,
                        fixed_wavs: &b_fixed_refs,
                        fixed_peaks: &b_fixed_peaks,
                        fixed_raw_peaks: &b_fixed_raw_peaks,
                        mixes: &b_mixes,
                    },
                    &crate::cuda_backend::MelodicLossInputs {
                        ref_handle: &ref_h,
                        genomes: &mix_genomes,
                        sample_dyns: dyns,
                        patch_flags: b_flags.as_deref(),
                        loss_cfg: crate::cuda_backend::LossEvalConfig {
                            brightness,
                            multispeed: ms_val,
                            include_fine_am: true,
                            fast_f1_loss: batch_fast_f1,
                        },
                    },
                    fused_batch_cfg(renderer, max_nf, n_out, aa_decim),
                ) {
                    trace_gpu_dispatch(&GPU_LOSS_DISPATCH_COUNT, "try_eval_cross_sid_mix_batches_cuda", b_mixes.len(), min_nf, max_nf);
                    return Some(losses);
                }
            }
        }
    }

    // Group samples by (n_frames, common_fixed_len) when GPU-native loss kernel skipped/unavailable.
    let mut buckets: BTreeMap<(usize, usize), Vec<usize>> = BTreeMap::new();
    for s_idx in 0..n_s {
        let nf0 = (0..n_layer_groups)
            .map(|lg| layer_jobs[lg * n_s + s_idx].frame_ctrl.len().max(1))
            .max()
            .unwrap_or(1);
        let n_out = nf0 * renderer.samples_per_frame;
        let mut flen = n_out;
        for &(fw, _, _, _) in fixed_groups {
            if s_idx >= fw.len() {
                return None;
            }
            flen = flen.min(fw[s_idx].len());
        }
        buckets.entry((nf0, flen)).or_default().push(s_idx);
    }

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
            for &(fw, _, _, _) in fixed_groups {
                for &s_idx in &s_indices {
                    m = m.min(fw[s_idx].len());
                }
            }
            m
        };
        let mut b_fixed_refs: Vec<&[f32]> = Vec::with_capacity(n_fg * b_s);
        let mut b_fixed_peaks: Vec<f32> = Vec::with_capacity(n_fg * b_s);
        let mut b_fixed_raw_peaks: Vec<f32> = Vec::with_capacity(n_fg * b_s);
        for &(fw, fp, fr, _) in fixed_groups {
            for &s_idx in &s_indices {
                b_fixed_refs.push(&fw[s_idx][..common_fixed_len]);
                b_fixed_peaks.push(fp[s_idx]);
                b_fixed_raw_peaks.push(fr.get(s_idx).copied().unwrap_or(0.0));
            }
        }

        let mut b_mixes = Vec::with_capacity(n_cands * b_s);
        for &(lg_idx, fg_idx, vol, _) in mix_cands {
            let fg_gain = fixed_groups[fg_idx].3;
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

        let b_flags: Option<Vec<u32>> = if fast_f1 {
            Some(vec![RESID_PATCH_FLAG_FAST_F1; b_mixes.len()])
        } else {
            None
        };
        let chunk_feats = cuda
            .render_cross_sid_layer_mix_features(
                &crate::cuda_backend::CrossSidMixInputs {
                    layer_jobs: &b_jobs,
                    fixed_wavs: &b_fixed_refs,
                    fixed_peaks: &b_fixed_peaks,
                    fixed_raw_peaks: &b_fixed_raw_peaks,
                    mixes: &b_mixes,
                },
                b_flags.as_deref(),
                fused_batch_cfg(renderer, nf, n_out, aa_decim),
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

    let ms_val = ms_u8(multispeed);
    let score_cand = |c_idx: usize| -> Option<f32> {
        let base = c_idx * n_s;
        let cand_feats: Vec<AudioFeatures> = feats_flat[base..base + n_s]
            .iter()
            .map(|o| o.as_ref().cloned())
            .collect::<Option<Vec<_>>>()?;
        Some(compute_patch_loss_ms(
            ref_feats,
            &cand_feats,
            mix_cands[c_idx].3,
            dyns,
            brightness,
            ms_val,
        ) + crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats))
    };
    if use_par {
        (0..n_cands).into_par_iter().map(score_cand).collect()
    } else {
        (0..n_cands).map(score_cand).collect()
    }
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_filter_list_against_fixed(
    cand_g: &SidGenome,
    cand_detune_cents: f32,
    cand_vol: u8,
    filters: &[FilterSpec],
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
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
    let ms_val = ms_u8(multispeed);

    let n_s = samples.len();
    let total_note_jobs = filters.len().saturating_mul(n_s);
    if crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
        (cuda.has_cross_sid_mix_gpu() && cuda.has_gpu_loss_eval())
            || cuda_should_batch_note_jobs(cuda, total_note_jobs)
    }) {
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
            .iter()
            .map(|s| {
                renderer.build_voice_frames_ex(
                    cand_g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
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
                    samples[s_idx].midi_pitch,
                ));
            }
        }
        let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = (0..filters.len())
            .map(|f_idx| (f_idx, 0usize, cand_vol, primary_g1))
            .collect();
        let _ts = CrossSidTraceScope::enter("eval_f_cands");
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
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
            false,
        ) {
            return losses;
        }
        let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
            flat_jobs.into_iter().enumerate().collect();
        if let Some((wavs, eps, raw_pks)) = try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim) {
            let score_f = |f_idx: usize| -> f32 {
                let base = f_idx * n_s;
                let mut cand_feats = Vec::with_capacity(n_s);
                for (i, s) in samples.iter().enumerate() {
                    let (mix, mix_peak) = mix_fixed_and_layer_vol_with_peak(
                        &fixed_sum_wavs[i],
                        fixed_gain_sum,
                        &wavs[base + i],
                        cand_vol,
                    );
                    let raw_peak = combine_mix_raw_peak(
                        mix_peak,
                        fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
                        fixed_gain_sum,
                        raw_pks[base + i],
                        cand_vol,
                    );
                    let ep_max = fixed_peaks[i].max(eps[base + i]);
                    cand_feats.push(compute_audio_features_with_peak(
                        &mix,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_max,
                        Some(raw_peak),
                        RESID_PATCH_FLAG_IS_REF,
                    ));
                }
                compute_patch_loss_ms(ref_feats, &cand_feats, primary_g1, &dyns, brightness, ms_val)
            };
            return if use_par {
                (0..filters.len()).into_par_iter().map(score_f).collect()
            } else {
                (0..filters.len()).map(score_f).collect()
            };
        }
    }

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let dry_cache: Vec<(Vec<f32>, usize, bool, f32)> = samples
        .iter()
        .map(|s| {
            renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                cand_g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                1,
                true,
                cand_detune_cents,
                aa_decim,
                None,
                exact_sec,
            )
        })
        .collect();

    let eval_one = |fspec: &FilterSpec| {
        let f_opt = active_filter_opt(fspec);
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (i, s) in samples.iter().enumerate() {
            let (ref dry, n_frames, has_t0, env_peak) = dry_cache[i];
            let (y, y_raw_peak) = renderer.apply_filter_to_dry_ex_with_peak(
                dry,
                n_frames,
                has_t0,
                f_opt,
                cand_g.role_ch,
                true,
                aa_decim,
                s.midi_pitch,
                true,
            );
            let (mix, mix_peak) = mix_fixed_and_layer_vol_with_peak(
                &fixed_sum_wavs[i],
                fixed_gain_sum,
                &y,
                cand_vol,
            );
            let raw_peak = combine_mix_raw_peak(
                mix_peak,
                fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
                fixed_gain_sum,
                y_raw_peak,
                cand_vol,
            );
            let ep_max = fixed_peaks[i].max(env_peak);
            cand_feats.push(compute_audio_features_with_peak(
                &mix,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep_max,
                Some(raw_peak),
                RESID_PATCH_FLAG_IS_REF,
            ));
        }
        compute_patch_loss_ms(ref_feats, &cand_feats, primary_g1, &dyns, brightness, ms_val)
    };

    if use_par {
        filters.par_iter().map(eval_one).collect()
    } else {
        filters.iter().map(eval_one).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn physical_vibrato_to_gt2_never_exceeds_95_cents_across_all_multispeeds() {
        for ms in [0i32, 1, 2, 4] {
            for hz_step in 0..=42 {
                let hz = 1.5f32 + (hz_step as f32) * 0.25f32;
                for d_step in 0..=178 {
                    let depth = 6.0f32 + (d_step as f32) * 0.5f32;
                    let (vc, vs) = physical_vibrato_to_gt2(hz, depth, ms);
                    assert_eq!(vc & 1, 0, "vib_cmp must be even: ms={ms} hz={hz} depth={depth} vc={vc}");
                    assert!((2..=0x7E).contains(&vc), "vib_cmp out of range: {vc}");
                    assert!((2..=7).contains(&vs), "vib_shift out of range: {vs}");
                    let (_actual_hz, actual_depth) = gt2_to_physical_vibrato(vc, vs, ms);
                    assert!(
                        actual_depth <= 95.0,
                        "vibrato depth cap 95.0 ct violated: ms={ms} hz={hz} depth={depth} -> vc={vc} vs={vs} actual_depth={actual_depth:.2} ct"
                    );
                }
            }
        }
    }

    #[test]
    fn physical_vibrato_to_gt2_4x_regression_cases_respect_cap() {
        // Specific 4x frequencies & requested depths near 85..95 ct that previously rounded
        // vib_shift down by 1 and overshot to 112.5..131.2 ct (Issue #57).
        for &(hz, req_depth, expected_cmp) in &[
            (5.01f32, 90.0f32, 18u8),
            (2.39f32, 92.0f32, 40u8),
            (2.64f32, 86.0f32, 36u8),
            (5.56f32, 85.0f32, 16u8),
        ] {
            let (vc, vs) = physical_vibrato_to_gt2(hz, req_depth, 4);
            assert_eq!(vc, expected_cmp);
            let (_, actual_depth) = gt2_to_physical_vibrato(vc, vs, 4);
            assert!(
                actual_depth <= 95.0,
                "4x regression hz={hz} req={req_depth} -> vc={vc} vs={vs} actual_depth={actual_depth:.2}"
            );
        }
    }
}

