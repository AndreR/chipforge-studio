use super::*;

pub static ACTIVE_WORKERS_HINT: AtomicUsize = AtomicUsize::new(0);

pub fn set_active_workers_hint(n: usize) {
    ACTIVE_WORKERS_HINT.store(n, AtomicOrdering::Relaxed);
}

#[inline]
pub fn active_workers_hint() -> usize {
    ACTIVE_WORKERS_HINT.load(AtomicOrdering::Relaxed)
}


/// Whether cross-worker GPU micro-batching is enabled (default `true`, disable via `CHIPFORGE_GPU_MICROBATCH=0`).
pub fn cuda_microbatch_enabled() -> bool {
    static ENABLED: LazyLock<bool> = LazyLock::new(|| {
        std::env::var("CHIPFORGE_GPU_MICROBATCH")
            .ok()
            .map(|v| {
                let t = v.trim().to_ascii_lowercase();
                !(t == "0" || t == "false" || t == "no")
            })
            .unwrap_or(true)
    });
    *ENABLED
}

/// Maximum time in milliseconds a micro-batch leader waits to accumulate jobs from peer workers
/// (`CHIPFORGE_GPU_BATCH_WAIT_MS`, default `8`).
pub fn gpu_batch_wait_ms() -> u64 {
    static WAIT_MS: LazyLock<u64> = LazyLock::new(|| {
        std::env::var("CHIPFORGE_GPU_BATCH_WAIT_MS")
            .ok()
            .and_then(|v| v.trim().parse::<u64>().ok())
            .unwrap_or(8)
    });
    *WAIT_MS
}

fn gpu_target_batch_override() -> Option<usize> {
    static OVERRIDE: LazyLock<Option<usize>> = LazyLock::new(|| {
        std::env::var("CHIPFORGE_GPU_TARGET_BATCH")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
    });
    *OVERRIDE
}

/// Target accumulated job count that immediately triggers a micro-batch GPU launch
/// (`CHIPFORGE_GPU_TARGET_BATCH`, default `4096`).
pub fn gpu_target_batch() -> usize {
    gpu_target_batch_override().unwrap_or(4096)
}

/// Minimum deterministic batch size to route through the cross-worker micro-batcher
/// (`16` default, overridable via `CHIPFORGE_GPU_MIN_JOBS`).
pub fn cuda_microbatch_min_jobs() -> usize {
    static MIN_JOBS: LazyLock<usize> = LazyLock::new(|| {
        std::env::var("CHIPFORGE_GPU_MIN_JOBS")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(16)
    });
    *MIN_JOBS
}

#[cfg(windows)]
mod win_mb {
    use super::*;
    use std::sync::atomic::Ordering;
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::{Duration, Instant};

    const MAX_MICROBATCH_CHUNK: usize = 32768;

    #[cfg(test)]
    pub(in crate::cuda_backend) static MB_MULTI_REF_LAUNCHES: std::sync::atomic::AtomicU64 =
        std::sync::atomic::AtomicU64::new(0);

    #[inline]
    pub(in crate::cuda_backend) fn dynamic_microbatch_chunk(
        max_dev_scratch_bytes: usize,
        n_out_samples: usize,
        include_feat_scratch: bool,
    ) -> usize {
        let feat_bytes = if include_feat_scratch {
            RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>()
        } else {
            0
        };
        let bytes_per_job = n_out_samples
            .max(1)
            .saturating_mul(std::mem::size_of::<f32>())
            .saturating_add(feat_bytes);
        (max_dev_scratch_bytes / bytes_per_job.max(1)).clamp(1, MAX_MICROBATCH_CHUNK)
    }

    struct MicroBatchSlot<T> {
        done: Mutex<Option<Result<T, String>>>,
        cv: Condvar,
    }

    impl<T> MicroBatchSlot<T> {
        fn new() -> Arc<Self> {
            Arc::new(Self {
                done: Mutex::new(None),
                cv: Condvar::new(),
            })
        }

        fn resolve(&self, res: Result<T, String>) {
            if let Ok(mut g) = self.done.lock() {
                if g.is_none() {
                    *g = Some(res);
                }
            }
            self.cv.notify_one();
        }
    }

    struct PendingFeatReq {
        jobs: Vec<GpuNoteJob>,
        midi_pitches: Vec<i32>,
        gate_secs: Vec<Option<f64>>,
        patch_flags: Option<Vec<u32>>,
        slot: Arc<MicroBatchSlot<Vec<AudioFeatures>>>,
    }

    struct PendingWavReq {
        jobs: Vec<GpuNoteJob>,
        slot: Arc<MicroBatchSlot<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>)>>,
    }

    struct PendingLossReq {
        jobs: Vec<GpuNoteJob>,
        ref_handle: RefFeaturesHandle,
        genomes: Vec<SidGenome>,
        midi_pitches: Vec<i32>,
        gate_secs: Vec<Option<f64>>,
        sample_dyns: Vec<f32>,
        patch_flags: Option<Vec<u32>>,
        loss_cfg: LossEvalConfig,
        slot: Arc<MicroBatchSlot<Vec<f32>>>,
    }

    #[derive(Default)]
    pub(in crate::cuda_backend) struct MicroBatchState {
        leader_collecting: bool,
        feat_buckets: Vec<(FusedBatchConfig, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(FusedBatchConfig, Vec<PendingWavReq>)>,
        loss_buckets: Vec<(FusedBatchConfig, Vec<PendingLossReq>)>,
        total_jobs: usize,
        pending_submitters: usize,
    }

    impl MicroBatchState {
        fn push_to<R>(
            buckets: &mut Vec<(FusedBatchConfig, Vec<R>)>,
            total_jobs: &mut usize,
            pending_submitters: &mut usize,
            meta: FusedBatchConfig,
            req: R,
            job_len: usize,
        ) {
            *total_jobs += job_len;
            *pending_submitters += 1;
            if let Some((_, list)) = buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                buckets.push((meta, vec![req]));
            }
        }

        fn push_feat(&mut self, meta: FusedBatchConfig, req: PendingFeatReq) {
            let n = req.jobs.len();
            Self::push_to(
                &mut self.feat_buckets,
                &mut self.total_jobs,
                &mut self.pending_submitters,
                meta,
                req,
                n,
            );
        }

        fn push_wav(&mut self, meta: FusedBatchConfig, req: PendingWavReq) {
            let n = req.jobs.len();
            Self::push_to(
                &mut self.wav_buckets,
                &mut self.total_jobs,
                &mut self.pending_submitters,
                meta,
                req,
                n,
            );
        }

        fn push_loss(&mut self, meta: FusedBatchConfig, req: PendingLossReq) {
            let n = req.jobs.len();
            Self::push_to(
                &mut self.loss_buckets,
                &mut self.total_jobs,
                &mut self.pending_submitters,
                meta,
                req,
                n,
            );
        }

        fn max_bucket_jobs(&self) -> usize {
            let max_f = self
                .feat_buckets
                .iter()
                .map(|(_, v)| v.iter().map(|r| r.jobs.len()).sum::<usize>())
                .max()
                .unwrap_or(0);
            let max_w = self
                .wav_buckets
                .iter()
                .map(|(_, v)| v.iter().map(|r| r.jobs.len()).sum::<usize>())
                .max()
                .unwrap_or(0);
            let max_l = self
                .loss_buckets
                .iter()
                .map(|(_, v)| v.iter().map(|r| r.jobs.len()).sum::<usize>())
                .max()
                .unwrap_or(0);
            max_f.max(max_w).max(max_l)
        }
    }

    pub(in crate::cuda_backend) struct DrainedMicroBatch {
        feat_buckets: Vec<(FusedBatchConfig, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(FusedBatchConfig, Vec<PendingWavReq>)>,
        loss_buckets: Vec<(FusedBatchConfig, Vec<PendingLossReq>)>,
    }

    impl Drop for DrainedMicroBatch {
        fn drop(&mut self) {
            for (_, reqs) in self.feat_buckets.drain(..) {
                for req in reqs {
                    req.slot
                        .resolve(Err("CUDA micro-batch leader aborted unexpectedly".to_string()));
                }
            }
            for (_, reqs) in self.wav_buckets.drain(..) {
                for req in reqs {
                    req.slot
                        .resolve(Err("CUDA micro-batch leader aborted unexpectedly".to_string()));
                }
            }
            for (_, reqs) in self.loss_buckets.drain(..) {
                for req in reqs {
                    req.slot
                        .resolve(Err("CUDA micro-batch leader aborted unexpectedly".to_string()));
                }
            }
        }
    }

    pub(in crate::cuda_backend) fn fnv1a_ref_feats(gpu_refs: &[Box<GpuAudioFeatures>]) -> u64 {
        let mut h = 0xcbf2_9ce4_8422_2325u64;
        for gr in gpu_refs {
            let bytes = unsafe {
                std::slice::from_raw_parts(
                    (&**gr) as *const GpuAudioFeatures as *const u8,
                    std::mem::size_of::<GpuAudioFeatures>(),
                )
            };
            for &b in bytes {
                h ^= b as u64;
                h = h.wrapping_mul(0x0000_0100_0000_01b3u64);
            }
        }
        h
    }

    pub(in crate::cuda_backend) fn append_loss_jobs_for_candidates(
        ref_feats: &[AudioFeatures],
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        loss_cfg: LossEvalConfig,
        inv_perm: Option<&[usize]>,
        dst: &mut Vec<PatchLossJobGpu>,
    ) {
        let n_samples = ref_feats.len();
        let n_cands = genomes.len();
        let flags = (if loss_cfg.include_fine_am { 0x01u8 } else { 0u8 })
            | (if loss_cfg.fast_f1_loss { 0x02u8 } else { 0u8 });
        dst.reserve(n_cands * n_samples);
        for c in 0..n_cands {
            let g = &genomes[c];
            for s in 0..n_samples {
                let orig_idx = c * n_samples + s;
                let feat_idx = inv_perm.map_or(orig_idx, |ip| ip[orig_idx]) as u32;
                let static_pitch_loss = (compute_genome_pitch_penalty(&ref_feats[s], g)
                    + compute_sustained_decay_extrapolation_penalty(&ref_feats[s], g)) as f32;
                let vel_dyn = sample_dyns.get(s).copied().unwrap_or(1.0);
                dst.push(PatchLossJobGpu {
                    feat_idx,
                    ref_idx: s as u32,
                    vel_dyn,
                    brightness: loss_cfg.brightness,
                    static_pitch_loss,
                    genome_ad: g.ad,
                    genome_gatetimer: g.gatetimer,
                    multispeed: loss_cfg.multispeed.max(1),
                    flags,
                });
            }
        }
    }

    fn drain_req_chunk<R>(
        reqs: &mut Vec<R>,
        max_chunk: usize,
        job_len: impl Fn(&R) -> usize,
    ) -> (Vec<R>, usize) {
        let mut take_count = 0usize;
        let mut chunk_jobs_len = 0usize;
        while take_count < reqs.len() {
            let next_len = job_len(&reqs[take_count]);
            if take_count > 0 && chunk_jobs_len + next_len > max_chunk {
                break;
            }
            chunk_jobs_len += next_len;
            take_count += 1;
        }
        (reqs.drain(..take_count).collect(), chunk_jobs_len)
    }

    pub(in crate::cuda_backend) fn reduce_note_losses_to_candidates(
        note_losses: &[f32],
        note_weights: &[f32],
        note_fine_am: Option<&[f32]>,
        n_cands: usize,
        n_samples: usize,
    ) -> Vec<f32> {
        let mut out = Vec::with_capacity(n_cands);
        for c in 0..n_cands {
            let base = c * n_samples;
            let mut sum_l = 0.0f64;
            let mut sum_w = 0.0f64;
            let mut sum_fam = 0.0f64;
            let mut max_s_loss = 0.0f64;
            let mut valid_cnt = 0usize;
            for s in 0..n_samples {
                let lw = note_losses[base + s] as f64;
                let w = note_weights[base + s] as f64;
                sum_l += lw;
                sum_w += w;
                if let Some(fam) = note_fine_am {
                    sum_fam += fam[base + s] as f64;
                }
                if w > 1e-6 {
                    let sl = lw / w;
                    if sl > max_s_loss {
                        max_s_loss = sl;
                    }
                    valid_cnt += 1;
                }
            }
            if sum_w <= 1e-6 {
                out.push(if n_samples > 0 { 10.0 } else { 0.0 });
            } else {
                let mean_loss = sum_l / sum_w;
                let spread_pen = if valid_cnt >= 2 {
                    let rel_spread = ((max_s_loss - mean_loss) / (mean_loss + 0.40) - 0.15).max(0.0);
                    0.35 * rel_spread + 0.50 * rel_spread * rel_spread
                } else {
                    0.0
                };
                let fine_am_pen = if note_fine_am.is_some() { sum_fam / sum_w } else { 0.0 };
                out.push((mean_loss + spread_pen + fine_am_pen) as f32);
            }
        }
        out
    }

    impl super::CudaResidEngine {
        pub fn has_concurrent_callers(&self) -> bool {
            let last = self.last_concurrent_ms.load(Ordering::Relaxed);
            if last == 0 {
                return false;
            }
            let now = self.epoch_start.elapsed().as_millis().min(u64::MAX as u128) as u64;
            now.saturating_sub(last) < 2000
        }

        pub fn microbatch_stats(&self) -> (u64, u64) {
            (
                self.mb_launches.load(Ordering::Relaxed),
                self.mb_total_jobs.load(Ordering::Relaxed),
            )
        }

        fn flush_drained_microbatch(&self, mut drained: DrainedMicroBatch) {
            for (meta, mut reqs) in drained.feat_buckets.drain(..) {
                let max_chunk = dynamic_microbatch_chunk(self.dynamic_scratch_budget_bytes(), meta.n_out_samples, true);
                while !reqs.is_empty() {
                    let (chunk, chunk_jobs_len) = drain_req_chunk(&mut reqs, max_chunk, |r| r.jobs.len());
                    let any_custom_flags = chunk.iter().any(|r| r.patch_flags.is_some());
                    let mut all_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut all_pitches = Vec::with_capacity(chunk_jobs_len);
                    let mut all_gates = Vec::with_capacity(chunk_jobs_len);
                    let mut all_flags = if any_custom_flags {
                        Vec::with_capacity(chunk_jobs_len)
                    } else {
                        Vec::new()
                    };
                    let mut slots = Vec::with_capacity(chunk.len());
                    for r in chunk {
                        let len = r.jobs.len();
                        all_jobs.extend(r.jobs);
                        all_pitches.extend(r.midi_pitches);
                        all_gates.extend(r.gate_secs);
                        if any_custom_flags {
                            if let Some(pf) = r.patch_flags {
                                all_flags.extend(pf);
                            } else {
                                all_flags.resize(all_flags.len() + len, RESID_PATCH_FLAG_IS_REF);
                            }
                        }
                        slots.push((r.slot, len));
                    }

                    self.mb_launches.fetch_add(1, Ordering::Relaxed);
                    self.mb_total_jobs
                        .fetch_add(chunk_jobs_len as u64, Ordering::Relaxed);

                    match self.render_fused_features_batch(
                        &all_jobs,
                        &all_pitches,
                        &all_gates,
                        if any_custom_flags { Some(&all_flags) } else { None },
                        meta,
                    ) {
                        Ok(all_feats) => {
                            let mut rest = all_feats.into_iter();
                            for (slot, len) in slots {
                                let part: Vec<AudioFeatures> = rest.by_ref().take(len).collect();
                                slot.resolve(Ok(part));
                            }
                        }
                        Err(e) => {
                            for (slot, _) in slots {
                                slot.resolve(Err(e.clone()));
                            }
                        }
                    }
                }
            }

            for (meta, mut reqs) in drained.wav_buckets.drain(..) {
                let max_chunk = dynamic_microbatch_chunk(self.dynamic_scratch_budget_bytes(), meta.n_out_samples, false);
                while !reqs.is_empty() {
                    let (chunk, chunk_jobs_len) = drain_req_chunk(&mut reqs, max_chunk, |r| r.jobs.len());
                    let mut all_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut slots = Vec::with_capacity(chunk.len());
                    for r in chunk {
                        let len = r.jobs.len();
                        all_jobs.extend(r.jobs);
                        slots.push((r.slot, len));
                    }

                    self.mb_launches.fetch_add(1, Ordering::Relaxed);
                    self.mb_total_jobs
                        .fetch_add(chunk_jobs_len as u64, Ordering::Relaxed);

                    match self.render_fused_batch(&all_jobs, meta) {
                        Ok((all_wavs, all_eps, all_raw_pks)) => {
                            let mut wav_it = all_wavs.into_iter();
                            let mut ep_it = all_eps.into_iter();
                            let mut raw_it = all_raw_pks.into_iter();
                            for (slot, len) in slots {
                                let wav_part: Vec<Vec<f32>> = wav_it.by_ref().take(len).collect();
                                let ep_part: Vec<f32> = ep_it.by_ref().take(len).collect();
                                let raw_part: Vec<f32> = raw_it.by_ref().take(len).collect();
                                slot.resolve(Ok((wav_part, ep_part, raw_part)));
                            }
                        }
                        Err(e) => {
                            for (slot, _) in slots {
                                slot.resolve(Err(e.clone()));
                            }
                        }
                    }
                }
            }

            for (meta, mut reqs) in drained.loss_buckets.drain(..) {
                let max_chunk = dynamic_microbatch_chunk(self.dynamic_scratch_budget_bytes(), meta.n_out_samples, true);
                while !reqs.is_empty() {
                    let (chunk, chunk_jobs_len) = drain_req_chunk(&mut reqs, max_chunk, |r| r.jobs.len());
                    let any_custom_flags = chunk.iter().any(|r| r.patch_flags.is_some());
                    let mut all_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut all_pitches = Vec::with_capacity(chunk_jobs_len);
                    let mut all_gates = Vec::with_capacity(chunk_jobs_len);
                    let mut all_flags = if any_custom_flags {
                        Vec::with_capacity(chunk_jobs_len)
                    } else {
                        Vec::new()
                    };
                    let mut all_loss_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut ref_handles: Vec<RefFeaturesHandle> = Vec::with_capacity(chunk.len());
                    let mut ref_ptrs: Vec<u64> = Vec::with_capacity(chunk.len());
                    let mut slots = Vec::with_capacity(chunk.len());
                    let mut job_offset = 0usize;

                    for r in chunk {
                        let j_len = r.jobs.len();
                        let n_cands = r.genomes.len();
                        let r_n_samples = r.ref_handle.len().max(1);
                        let ref_group_idx = if let Some(idx) = ref_ptrs.iter().position(|&p| p == r.ref_handle.d_ptr) {
                            idx
                        } else {
                            let idx = ref_ptrs.len();
                            ref_ptrs.push(r.ref_handle.d_ptr);
                            ref_handles.push(r.ref_handle.clone());
                            idx
                        };
                        assert!(
                            ref_group_idx <= u16::MAX as usize && r_n_samples <= u16::MAX as usize,
                            "Multi-ref PatchLossJobGpu u16 packing overflow: ref_group_idx={ref_group_idx}, r_n_samples={r_n_samples}"
                        );
                        let flags_byte = (if r.loss_cfg.include_fine_am { 0x01u8 } else { 0u8 })
                            | (if r.loss_cfg.fast_f1_loss { 0x02u8 } else { 0u8 });
                        for c in 0..n_cands {
                            let g = &r.genomes[c];
                            for s in 0..r_n_samples {
                                let feat_idx = (job_offset + c * r_n_samples + s) as u32;
                                let spl = (compute_genome_pitch_penalty(&r.ref_handle.ref_feats[s], g)
                                    + compute_sustained_decay_extrapolation_penalty(&r.ref_handle.ref_feats[s], g)) as f32;
                                let vel_dyn = r.sample_dyns.get(s).copied().unwrap_or(1.0);
                                all_loss_jobs.push(PatchLossJobGpu {
                                    feat_idx,
                                    ref_idx: ((ref_group_idx as u32) << 16) | (s as u32),
                                    vel_dyn,
                                    brightness: r.loss_cfg.brightness,
                                    static_pitch_loss: spl,
                                    genome_ad: g.ad,
                                    genome_gatetimer: g.gatetimer,
                                    multispeed: r.loss_cfg.multispeed.max(1),
                                    flags: flags_byte,
                                });
                            }
                        }
                        all_jobs.extend(r.jobs);
                        all_pitches.extend(r.midi_pitches);
                        all_gates.extend(r.gate_secs);
                        if any_custom_flags {
                            if let Some(pf) = r.patch_flags {
                                all_flags.extend(pf);
                            } else {
                                all_flags.resize(all_flags.len() + j_len, RESID_PATCH_FLAG_IS_REF);
                            }
                        }
                        slots.push((r.slot, n_cands, r_n_samples));
                        job_offset += j_len;
                    }
                    let use_ref_ptrs = ref_ptrs.len() > 1;
                    let single_ref_ptr = ref_ptrs[0];
                    if !use_ref_ptrs {
                        for lj in &mut all_loss_jobs {
                            lj.ref_idx &= 0xFFFF;
                        }
                    } else {
                        #[cfg(test)]
                        MB_MULTI_REF_LAUNCHES.fetch_add(1, Ordering::Relaxed);
                    }

                    self.mb_launches.fetch_add(1, Ordering::Relaxed);
                    self.mb_total_jobs
                        .fetch_add(chunk_jobs_len as u64, Ordering::Relaxed);

                    let exec_res: Result<Vec<Vec<f32>>, String> = (|| {
                        let batch_size = all_jobs.len();
                        let (perm_opt, inv_perm) = super::engine::warp_sort_jobs(&all_jobs);

                        if perm_opt.is_some() {
                            for lj in &mut all_loss_jobs {
                                lj.feat_idx = inv_perm[lj.feat_idx as usize] as u32;
                            }
                        }

                        let (s_pitches, s_gates, s_flags) = if let Some(ref order) = perm_opt {
                            let sp: Vec<i32> = order.iter().map(|&idx| all_pitches[idx]).collect();
                            let sg: Vec<Option<f64>> = order.iter().map(|&idx| all_gates[idx]).collect();
                            let sf: Option<Vec<u32>> = if any_custom_flags {
                                Some(order.iter().map(|&idx| all_flags[idx]).collect())
                            } else {
                                None
                            };
                            (sp, sg, sf)
                        } else {
                            (
                                all_pitches,
                                all_gates,
                                if any_custom_flags { Some(all_flags) } else { None },
                            )
                        };

                        let mut slot = self.acquire_slot()?;
                        let (d_out, d_ep, d_raw_pk) =
                            slot.run_fused_to_device(self, &all_jobs, perm_opt.as_deref(), meta)?;
                        let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
                            self,
                            &super::slot_ops::FeatureDeviceInputs {
                                d_samples: d_out,
                                d_ep,
                                d_raw_peaks: d_raw_pk,
                                env_peak_scalar: 0.0,
                                batch_size,
                                n_out_samples: meta.n_out_samples,
                            },
                            super::slot_ops::FeatureNoteInputs {
                                midi_pitches: &s_pitches,
                                gate_secs: &s_gates,
                                patch_flags: s_flags.as_deref(),
                            },
                            meta.sample_rate,
                        )?;
                        slot.eval_loss_from_device(
                            self,
                            d_cand_feats,
                            single_ref_ptr,
                            if use_ref_ptrs { Some(&ref_ptrs) } else { None },
                            &all_loss_jobs,
                        )?;
                        let _keep_refs_alive = &ref_handles;
                        let mut out_parts = Vec::with_capacity(slots.len());
                        let mut off = 0usize;
                        for &(_, n_cands, r_n_samples) in &slots {
                            let len = n_cands * r_n_samples;
                            out_parts.push(reduce_note_losses_to_candidates(
                                &slot.host_scratch.out_losses[off..off + len],
                                &slot.host_scratch.out_weights[off..off + len],
                                Some(&slot.host_scratch.out_fine_am[off..off + len]),
                                n_cands,
                                r_n_samples,
                            ));
                            off += len;
                        }
                        Ok(out_parts)
                    })();

                    match exec_res {
                        Ok(parts) => {
                            for ((slot, _, _), part) in slots.into_iter().zip(parts.into_iter()) {
                                slot.resolve(Ok(part));
                            }
                        }
                        Err(e) => {
                            for (slot, _, _) in slots {
                                slot.resolve(Err(e.clone()));
                            }
                        }
                    }
                }
            }
        }

        #[inline]
        fn coalesce_wait_cap(&self) -> usize {
            // Respect explicit CHIPFORGE_GPU_TARGET_BATCH overrides verbatim.
            if let Some(explicit) = gpu_target_batch_override() {
                return explicit;
            }
            // By default, only sleep in wait_timeout(<=2 ms) for tiny sub-256 batches (e.g. 32-note
            // callers): on Windows the default timer tick stretches brief Condvar waits to ~15 ms,
            // and staggered ~100 ms worker launches rarely meet inside the 2 ms idle gap.
            // Measured on 16c 1V (programs 0-15, RTX 4090, 128 SMs):
            //   w=4:  45.46s (cap=4096) -> 40.96s (cap=256)
            //   w=8:  31.99s (cap=4096) -> 27.34s (cap=256)
            //   w=16: 24.56s (cap=4096) -> 22.45s (cap=256)
            // This does NOT saturate the GPU at bdim=1; it avoids wasted leader sleep overhead.
            let sm_cap = (self.multiprocessor_count().max(1) as usize).saturating_mul(2);
            4096usize.min(sm_cap)
        }

        fn wait_leader_and_drain(&self) -> Option<DrainedMicroBatch> {
            let wait_ms = gpu_batch_wait_ms();
            let wait_cap = self.coalesce_wait_cap();
            let idle_gap = Duration::from_millis(wait_ms.min(2));
            let mut guard = self.mb_state.lock().ok()?;
            let active_w = active_workers_hint();
            if wait_ms > 0
                && guard.max_bucket_jobs() < wait_cap
                && active_w != 1
                && !(active_w > 0 && guard.pending_submitters >= active_w)
            {
                let deadline = Instant::now() + Duration::from_millis(wait_ms);
                let mut prev_total = guard.total_jobs;
                loop {
                    let aw = active_workers_hint();
                    if guard.max_bucket_jobs() >= wait_cap
                        || aw == 1
                        || (aw > 0 && guard.pending_submitters >= aw)
                    {
                        break;
                    }
                    let now = Instant::now();
                    if now >= deadline {
                        break;
                    }
                    let rem = deadline.saturating_duration_since(now).min(idle_gap);
                    let (new_guard, wait_res) = self
                        .mb_leader_cv
                        .wait_timeout(guard, rem)
                        .ok()?;
                    guard = new_guard;
                    if guard.total_jobs == prev_total && wait_res.timed_out() {
                        // No new worker submitted within idle_gap -> flush immediately instead of idling!
                        break;
                    }
                    prev_total = guard.total_jobs;
                }
            }
            let feat_buckets = std::mem::take(&mut guard.feat_buckets);
            let wav_buckets = std::mem::take(&mut guard.wav_buckets);
            let loss_buckets = std::mem::take(&mut guard.loss_buckets);
            guard.total_jobs = 0;
            guard.pending_submitters = 0;
            guard.leader_collecting = false;
            drop(guard);
            Some(DrainedMicroBatch {
                feat_buckets,
                wav_buckets,
                loss_buckets,
            })
        }

        fn submit_microbatch_req<T>(
            &self,
            slot: Arc<MicroBatchSlot<T>>,
            enqueue: impl FnOnce(&mut MicroBatchState),
        ) -> Result<T, String> {
            let target_batch = self.coalesce_wait_cap();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                enqueue(&mut guard);
                if guard.leader_collecting {
                    let now_ms = self.epoch_start.elapsed().as_millis().min(u64::MAX as u128) as u64;
                    self.last_concurrent_ms.store(now_ms.max(1), Ordering::Relaxed);
                    let aw = active_workers_hint();
                    if guard.max_bucket_jobs() >= target_batch
                        || (aw > 0 && guard.pending_submitters >= aw)
                    {
                        self.mb_leader_cv.notify_one();
                    }
                    false
                } else {
                    guard.leader_collecting = true;
                    true
                }
            };

            if is_leader {
                if let Some(drained) = self.wait_leader_and_drain() {
                    self.flush_drained_microbatch(drained);
                }
            }

            let mut done_guard = slot
                .done
                .lock()
                .map_err(|_| "CUDA micro-batch result slot poisoned".to_string())?;
            while done_guard.is_none() {
                done_guard = slot
                    .cv
                    .wait(done_guard)
                    .map_err(|_| "CUDA micro-batch result wait poisoned".to_string())?;
            }
            done_guard
                .take()
                .ok_or_else(|| "CUDA micro-batch slot resolved empty".to_string())?
        }

        pub fn submit_fused_losses_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            ref_handle: &RefFeaturesHandle,
            genomes: Vec<SidGenome>,
            notes: MicroBatchNotePayload,
            loss_cfg: LossEvalConfig,
            cfg: FusedBatchConfig,
        ) -> Result<Vec<f32>, String> {
            let n_cands = genomes.len();
            let n_samples = ref_handle.len();
            if n_cands == 0 {
                return Ok(Vec::new());
            }
            if n_samples == 0
                || jobs.len() != n_cands * n_samples
                || notes.midi_pitches.len() != jobs.len()
                || notes.gate_secs.len() != jobs.len()
                || cfg.n_out_samples == 0
                || notes.patch_flags.as_ref().is_some_and(|pf| pf.len() != jobs.len())
            {
                return Err("Invalid metadata lengths for CUDA loss micro-batch".to_string());
            }

            let slot = MicroBatchSlot::new();
            let req = PendingLossReq {
                jobs,
                ref_handle: ref_handle.clone(),
                genomes,
                midi_pitches: notes.midi_pitches,
                gate_secs: notes.gate_secs,
                sample_dyns: notes.sample_dyns,
                patch_flags: notes.patch_flags,
                loss_cfg,
                slot: Arc::clone(&slot),
            };
            self.submit_microbatch_req(slot, |st| st.push_loss(cfg, req))
        }

        pub fn submit_fused_features_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            midi_pitches: Vec<i32>,
            gate_secs: Vec<Option<f64>>,
            patch_flags: Option<Vec<u32>>,
            cfg: FusedBatchConfig,
        ) -> Result<Vec<AudioFeatures>, String> {
            let n = jobs.len();
            if n == 0 {
                return Ok(Vec::new());
            }
            if cfg.n_out_samples == 0
                || midi_pitches.len() != n
                || gate_secs.len() != n
                || patch_flags.as_ref().is_some_and(|pf| pf.len() != n)
            {
                return Err("Invalid metadata lengths for CUDA feature micro-batch".to_string());
            }

            let slot = MicroBatchSlot::new();
            let req = PendingFeatReq {
                jobs,
                midi_pitches,
                gate_secs,
                patch_flags,
                slot: Arc::clone(&slot),
            };
            self.submit_microbatch_req(slot, |st| st.push_feat(cfg, req))
        }

        pub fn submit_fused_waveforms_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            cfg: FusedBatchConfig,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>), String> {
            let n = jobs.len();
            if n == 0 {
                return Ok((Vec::new(), Vec::new(), Vec::new()));
            }
            if cfg.n_out_samples == 0 {
                return Ok((vec![Vec::new(); n], vec![0.0f32; n], vec![0.0f32; n]));
            }

            let slot = MicroBatchSlot::new();
            let req = PendingWavReq {
                jobs,
                slot: Arc::clone(&slot),
            };
            self.submit_microbatch_req(slot, |st| st.push_wav(cfg, req))
        }
    }
}

#[cfg(windows)]
pub(super) use win_mb::*;
