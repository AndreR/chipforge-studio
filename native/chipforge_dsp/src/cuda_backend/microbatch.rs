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
    static ENABLED: Lazy<bool> = Lazy::new(|| {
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
    static WAIT_MS: Lazy<u64> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_BATCH_WAIT_MS")
            .ok()
            .and_then(|v| v.trim().parse::<u64>().ok())
            .unwrap_or(8)
    });
    *WAIT_MS
}

fn gpu_target_batch_override() -> Option<usize> {
    static OVERRIDE: Lazy<Option<usize>> = Lazy::new(|| {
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
    static MIN_JOBS: Lazy<usize> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_MIN_JOBS")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(16)
    });
    *MIN_JOBS
}

/// Homogeneous launch metadata used to coalesce cross-worker micro-batches.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct MicroBatchMeta {
    pub sample_rate: u32,
    pub is_6581: bool,
    pub aa_decimation: bool,
    pub n_frames: usize,
    pub samples_per_frame: usize,
    pub n_out_samples: usize,
    pub peak_norm: bool,
}

/// Mix specification for GPU Cross-SID layer screening and joint SA:
/// mixes `fixed_wavs[fixed_idx]` + `(layer_vol/15.0) * d_layer_wavs[layer_job_idx]`.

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
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
        slot: Arc<MicroBatchSlot<Vec<f32>>>,
    }

    #[derive(Default)]
    pub(in crate::cuda_backend) struct MicroBatchState {
        leader_collecting: bool,
        feat_buckets: Vec<(MicroBatchMeta, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(MicroBatchMeta, Vec<PendingWavReq>)>,
        loss_buckets: Vec<(MicroBatchMeta, Vec<PendingLossReq>)>,
        total_jobs: usize,
        pending_submitters: usize,
    }

    impl MicroBatchState {
        fn push_feat(&mut self, meta: MicroBatchMeta, req: PendingFeatReq) {
            self.total_jobs += req.jobs.len();
            self.pending_submitters += 1;
            if let Some((_, list)) = self.feat_buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                self.feat_buckets.push((meta, vec![req]));
            }
        }

        fn push_wav(&mut self, meta: MicroBatchMeta, req: PendingWavReq) {
            self.total_jobs += req.jobs.len();
            self.pending_submitters += 1;
            if let Some((_, list)) = self.wav_buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                self.wav_buckets.push((meta, vec![req]));
            }
        }

        fn push_loss(&mut self, meta: MicroBatchMeta, req: PendingLossReq) {
            self.total_jobs += req.jobs.len();
            self.pending_submitters += 1;
            if let Some((_, list)) = self.loss_buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                self.loss_buckets.push((meta, vec![req]));
            }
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
        feat_buckets: Vec<(MicroBatchMeta, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(MicroBatchMeta, Vec<PendingWavReq>)>,
        loss_buckets: Vec<(MicroBatchMeta, Vec<PendingLossReq>)>,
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
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
        inv_perm: Option<&[usize]>,
        dst: &mut Vec<PatchLossJobGpu>,
    ) {
        let n_samples = ref_feats.len();
        let n_cands = genomes.len();
        let flags = (if include_fine_am { 0x01u8 } else { 0u8 })
            | (if fast_f1_loss { 0x02u8 } else { 0u8 });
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
                    brightness,
                    static_pitch_loss,
                    genome_ad: g.ad,
                    genome_gatetimer: g.gatetimer,
                    multispeed: multispeed.max(1),
                    flags,
                });
            }
        }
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
                    let mut take_count = 0usize;
                    let mut chunk_jobs_len = 0usize;
                    while take_count < reqs.len() {
                        let next_len = reqs[take_count].jobs.len();
                        if take_count > 0 && chunk_jobs_len + next_len > max_chunk {
                            break;
                        }
                        chunk_jobs_len += next_len;
                        take_count += 1;
                    }
                    let chunk: Vec<PendingFeatReq> = reqs.drain(..take_count).collect();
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

                    match self.render_fused_features_batch_with_flags(
                        &all_jobs,
                        &all_pitches,
                        &all_gates,
                        if any_custom_flags { Some(&all_flags) } else { None },
                        meta.n_frames,
                        meta.samples_per_frame,
                        meta.n_out_samples,
                        meta.sample_rate,
                        meta.is_6581,
                        meta.aa_decimation,
                        meta.peak_norm,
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
                    let mut take_count = 0usize;
                    let mut chunk_jobs_len = 0usize;
                    while take_count < reqs.len() {
                        let next_len = reqs[take_count].jobs.len();
                        if take_count > 0 && chunk_jobs_len + next_len > max_chunk {
                            break;
                        }
                        chunk_jobs_len += next_len;
                        take_count += 1;
                    }
                    let chunk: Vec<PendingWavReq> = reqs.drain(..take_count).collect();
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

                    match self.render_fused_batch_with_peaks_ex(
                        &all_jobs,
                        meta.n_frames,
                        meta.samples_per_frame,
                        meta.n_out_samples,
                        meta.sample_rate,
                        meta.is_6581,
                        meta.aa_decimation,
                        meta.peak_norm,
                    ) {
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
                    let mut take_count = 0usize;
                    let mut chunk_jobs_len = 0usize;
                    while take_count < reqs.len() {
                        let next_len = reqs[take_count].jobs.len();
                        if take_count > 0 && chunk_jobs_len + next_len > max_chunk {
                            break;
                        }
                        chunk_jobs_len += next_len;
                        take_count += 1;
                    }
                    let chunk: Vec<PendingLossReq> = reqs.drain(..take_count).collect();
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
                        let flags_byte = (if r.include_fine_am { 0x01u8 } else { 0u8 })
                            | (if r.fast_f1_loss { 0x02u8 } else { 0u8 });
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
                                    brightness: r.brightness,
                                    static_pitch_loss: spl,
                                    genome_ad: g.ad,
                                    genome_gatetimer: g.gatetimer,
                                    multispeed: r.multispeed.max(1),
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
                        let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
                            if optimal_fused_block_dim(batch_size) >= 2 {
                                let mut keys: Vec<(u32, usize)> = all_jobs
                                    .iter()
                                    .enumerate()
                                    .map(|(i, j)| (warp_sort_key(j), i))
                                    .collect();
                                let mut sorted = true;
                                for w in keys.windows(2) {
                                    if w[1].0 < w[0].0 {
                                        sorted = false;
                                        break;
                                    }
                                }
                                if sorted {
                                    (None, Vec::new())
                                } else {
                                    keys.sort_unstable_by_key(|&(k, _)| k);
                                    let mut perm = Vec::with_capacity(batch_size);
                                    let mut inv = vec![0usize; batch_size];
                                    for (sp, &(_, oi)) in keys.iter().enumerate() {
                                        perm.push(oi);
                                        inv[oi] = sp;
                                    }
                                    (Some(perm), inv)
                                }
                            } else {
                                (None, Vec::new())
                            };

                        if let Some(ref inv) = if perm_opt.is_some() { Some(inv_perm) } else { None } {
                            for lj in &mut all_loss_jobs {
                                lj.feat_idx = inv[lj.feat_idx as usize] as u32;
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
                        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
                            self,
                            &all_jobs,
                            perm_opt.as_deref(),
                            meta.n_frames,
                            meta.samples_per_frame,
                            meta.n_out_samples,
                            meta.sample_rate,
                            meta.is_6581,
                            meta.aa_decimation,
                            meta.peak_norm,
                        )?;
                        let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
                            self,
                            d_out,
                            d_ep,
                            d_raw_pk,
                            0.0,
                            &s_pitches,
                            &s_gates,
                            s_flags.as_deref(),
                            batch_size,
                            meta.n_out_samples,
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

        #[allow(clippy::too_many_arguments)]
        pub fn submit_fused_losses_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            ref_handle: &RefFeaturesHandle,
            genomes: Vec<SidGenome>,
            midi_pitches: Vec<i32>,
            gate_secs: Vec<Option<f64>>,
            sample_dyns: Vec<f32>,
            patch_flags: Option<Vec<u32>>,
            brightness: f32,
            multispeed: u8,
            include_fine_am: bool,
            fast_f1_loss: bool,
            meta: MicroBatchMeta,
        ) -> Result<Vec<f32>, String> {
            let n_cands = genomes.len();
            let n_samples = ref_handle.len();
            if n_cands == 0 {
                return Ok(Vec::new());
            }
            if n_samples == 0
                || jobs.len() != n_cands * n_samples
                || midi_pitches.len() != jobs.len()
                || gate_secs.len() != jobs.len()
                || meta.n_out_samples == 0
                || patch_flags.as_ref().is_some_and(|pf| pf.len() != jobs.len())
            {
                return Err("Invalid metadata lengths for CUDA loss micro-batch".to_string());
            }

            let slot = MicroBatchSlot::new();
            let req = PendingLossReq {
                jobs,
                ref_handle: ref_handle.clone(),
                genomes,
                midi_pitches,
                gate_secs,
                sample_dyns,
                patch_flags,
                brightness,
                multispeed,
                include_fine_am,
                fast_f1_loss,
                slot: Arc::clone(&slot),
            };

            let target_batch = self.coalesce_wait_cap();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                guard.push_loss(meta, req);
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
                .map_err(|_| "CUDA loss micro-batch result slot poisoned".to_string())?;
            while done_guard.is_none() {
                done_guard = slot
                    .cv
                    .wait(done_guard)
                    .map_err(|_| "CUDA loss micro-batch result wait poisoned".to_string())?;
            }
            done_guard.take().unwrap()
        }

        pub fn submit_fused_features_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            midi_pitches: Vec<i32>,
            gate_secs: Vec<Option<f64>>,
            meta: MicroBatchMeta,
        ) -> Result<Vec<AudioFeatures>, String> {
            self.submit_fused_features_microbatch_with_flags(
                jobs,
                midi_pitches,
                gate_secs,
                None,
                meta,
            )
        }

        pub fn submit_fused_features_microbatch_with_flags(
            &self,
            jobs: Vec<GpuNoteJob>,
            midi_pitches: Vec<i32>,
            gate_secs: Vec<Option<f64>>,
            patch_flags: Option<Vec<u32>>,
            meta: MicroBatchMeta,
        ) -> Result<Vec<AudioFeatures>, String> {
            let n = jobs.len();
            if n == 0 {
                return Ok(Vec::new());
            }
            if meta.n_out_samples == 0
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

            let target_batch = self.coalesce_wait_cap();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                guard.push_feat(meta, req);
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
            done_guard.take().unwrap()
        }

        pub fn submit_fused_waveforms_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            meta: MicroBatchMeta,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>), String> {
            let n = jobs.len();
            if n == 0 {
                return Ok((Vec::new(), Vec::new(), Vec::new()));
            }
            if meta.n_out_samples == 0 {
                return Ok((vec![Vec::new(); n], vec![0.0f32; n], vec![0.0f32; n]));
            }

            let slot = MicroBatchSlot::new();
            let req = PendingWavReq {
                jobs,
                slot: Arc::clone(&slot),
            };

            let target_batch = self.coalesce_wait_cap();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                guard.push_wav(meta, req);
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
            done_guard.take().unwrap()
        }
    }
}

#[cfg(windows)]
#[allow(unused_imports)]
pub(super) use win_mb::*;
