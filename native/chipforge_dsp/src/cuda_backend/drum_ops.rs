use super::engine::warp_sort_jobs;
use super::*;
use std::ffi::c_void;
use std::sync::Arc;
use std::time::Duration;

fn build_drum_loss_jobs(
    ref_handle: &RefDrumHandle,
    genomes: &[SidGenome],
    batch_size: usize,
    inv_perm: Option<&[usize]>,
    dst: &mut Vec<DrumLossJobGpu>,
) {
    let n_refs = ref_handle.len();
    dst.clear();
    dst.reserve(batch_size);
    for j in 0..batch_size {
        let ref_idx = if n_refs == 1 { 0 } else { j % n_refs };
        let wav_idx = inv_perm.map_or(j, |ip| ip[j]);
        let tonal_noise_pen = if genomes.is_empty() {
            0.0
        } else {
            let gi = if genomes.len() == batch_size { j } else { j / n_refs };
            compute_drum_tonal_noise_pen(ref_handle.ref_flat_b[ref_idx], &genomes[gi])
        };
        dst.push(DrumLossJobGpu {
            wav_idx: wav_idx as u32,
            ref_idx: ref_idx as u32,
            tonal_noise_pen,
            _pad: 0,
        });
    }
}

impl CudaResidEngine {
    pub fn has_drum_loss_gpu(&self) -> bool {
        self.fn_eval_drum_loss.is_some()
    }

    pub fn upload_drum_ref_features(
        &self,
        ref_feats: &[DrumAudioFeatures],
        sample_rate: u32,
        n_out_samples: usize,
    ) -> Result<RefDrumHandle, String> {
        if ref_feats.is_empty() || n_out_samples < 64 {
            return Err("Cannot upload empty or too-short drum reference features".to_string());
        }
        let sr = sample_rate.max(8000);
        let gpu_refs: Vec<DrumRefFeaturesGpu> = ref_feats
            .iter()
            .map(|af| DrumRefFeaturesGpu::from_drum_features(af, sr, n_out_samples))
            .collect();
        let refs_bytes = gpu_refs.len() * std::mem::size_of::<DrumRefFeaturesGpu>();
        let raw_bytes = unsafe {
            std::slice::from_raw_parts(gpu_refs.as_ptr() as *const u8, refs_bytes)
        };
        let mut h = 0xcbf2_9ce4_8422_2325u64;
        for &b in raw_bytes {
            h ^= b as u64;
            h = h.wrapping_mul(0x0000_0100_0000_01b3u64);
        }
        let flat_b: Vec<f32> = ref_feats.iter().map(|af| af.flatness_body).collect();

        let mut rc = self
            .refs
            .lock()
            .map_err(|_| "CUDA refs mutex poisoned".to_string())?;
        let seq = rc.next_seq();
        if let Some(slot) = rc.drum_ref_slots.iter_mut().find(|s| {
            s.hash == h
                && s.len == ref_feats.len()
                && s.sr == sr
                && s.n_samples == n_out_samples
                && s.refs_bytes.as_slice() == raw_bytes
        }) {
            slot.last_used_seq = seq;
            return Ok(RefDrumHandle {
                d_refs: slot.refs_buf.ptr,
                d_masks: slot.masks_buf.ptr,
                len: slot.len,
                sample_rate: sr,
                n_samples: n_out_samples,
                ref_flat_b: slot.flat_b.clone(),
                _refs_buf: Arc::clone(&slot.refs_buf),
                _masks_buf: Arc::clone(&slot.masks_buf),
            });
        }

        let masks_one = build_drum_masks_gpu(sr, n_out_samples);
        let gpu_masks: Vec<DrumMasksGpu> = vec![*masks_one; ref_feats.len()];
        let masks_bytes = gpu_masks.len() * std::mem::size_of::<DrumMasksGpu>();

        if self.alloc.is_under_pressure(refs_bytes.saturating_add(masks_bytes)) {
            rc.evict_unreferenced_lru(8, 8);
        } else {
            rc.evict_unreferenced_lru(64, 63);
        }

        let on_oom = || {
            let _ = self.trim_idle_slots(Duration::ZERO, false);
        };
        let refs_buf = Arc::new(self.alloc.alloc_owned(refs_bytes, Some(&on_oom))?);
        let masks_buf = Arc::new(self.alloc.alloc_owned(masks_bytes, Some(&on_oom))?);
        let d_refs = refs_buf.ptr;
        let d_masks = masks_buf.ptr;
        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
            self.api.check(
                "cuMemcpyHtoD_v2(drum_refs)",
                (self.api.cu_memcpy_htod)(d_refs, gpu_refs.as_ptr() as *const c_void, refs_bytes),
            )?;
            self.api.check(
                "cuMemcpyHtoD_v2(drum_masks)",
                (self.api.cu_memcpy_htod)(d_masks, gpu_masks.as_ptr() as *const c_void, masks_bytes),
            )?;
            if let Some(sync_fn) = self.api.cu_stream_synchronize {
                self.api
                    .check("cuStreamSynchronize(drum_refs)", sync_fn(std::ptr::null_mut()))?;
            } else {
                self.api
                    .check("cuCtxSynchronize(drum_refs)", (self.api.cu_ctx_synchronize)())?;
            }
        }
        rc.drum_ref_slots.push(DrumRefSlotEntry {
            hash: h,
            refs_bytes: raw_bytes.to_vec(),
            refs_buf: Arc::clone(&refs_buf),
            masks_buf: Arc::clone(&masks_buf),
            len: ref_feats.len(),
            sr,
            n_samples: n_out_samples,
            last_used_seq: seq,
            flat_b: flat_b.clone(),
        });

        Ok(RefDrumHandle {
            d_refs,
            d_masks,
            len: ref_feats.len(),
            sample_rate: sr,
            n_samples: n_out_samples,
            ref_flat_b: flat_b,
            _refs_buf: refs_buf,
            _masks_buf: masks_buf,
        })
    }

    pub fn render_fused_drum_losses_batch(
        &self,
        jobs: &[GpuNoteJob],
        ref_handle: &RefDrumHandle,
        genomes: &[SidGenome],
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        let n_refs = ref_handle.len();
        if n_refs == 0
            || ref_handle.sample_rate != cfg.sample_rate
            || ref_handle.n_samples != cfg.n_out_samples
            || (!genomes.is_empty()
                && genomes.len() != batch_size
                && genomes.len() * n_refs != batch_size)
        {
            return Err("Invalid arguments for render_fused_drum_losses_batch".to_string());
        }

        let (perm_opt, inv_perm) = warp_sort_jobs(jobs);
        let mut slot = self.acquire_slot()?;

        let (d_out, _, _) = slot.run_fused_to_device(self, jobs, perm_opt.as_deref(), cfg)?;

        let mut drum_jobs = std::mem::take(&mut slot.host_scratch.drum_jobs);
        build_drum_loss_jobs(
            ref_handle,
            genomes,
            batch_size,
            perm_opt.is_some().then_some(inv_perm.as_slice()),
            &mut drum_jobs,
        );
        let res = slot.eval_drum_loss_from_device(self, d_out, ref_handle, &drum_jobs, cfg.n_out_samples);
        slot.host_scratch.drum_jobs = drum_jobs;
        res
    }

    pub fn apply_multi_dry_drum_filter_grid_losses(
        &self,
        inputs: &DrumFilterGridInputs<'_>,
        ref_handle: &RefDrumHandle,
        genomes: &[SidGenome],
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let batch_size = inputs.filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        let n_refs = ref_handle.len();
        if inputs.dry_wavs.is_empty()
            || inputs.dry_indices.len() != batch_size
            || inputs.trim_f0_per_job.len() != batch_size
            || n_refs == 0
            || ref_handle.sample_rate != cfg.sample_rate
            || ref_handle.n_samples != cfg.n_out_samples
            || (!genomes.is_empty()
                && genomes.len() != batch_size
                && genomes.len() * n_refs != batch_size)
        {
            return Err("Invalid arguments for apply_multi_dry_drum_filter_grid_losses".to_string());
        }

        let mut slot = self.acquire_slot()?;

        let (d_out, _) = slot.run_filter_grid_to_device(
            self,
            super::slot_ops::FilterGridDryInputs {
                dry_wavs: inputs.dry_wavs,
                dry_indices: Some(inputs.dry_indices),
                trim_f0_per_job: Some(inputs.trim_f0_per_job),
                trim_test_f0_default: false,
            },
            inputs.filter_frames,
            cfg,
        )?;

        let mut drum_jobs = std::mem::take(&mut slot.host_scratch.drum_jobs);
        build_drum_loss_jobs(ref_handle, genomes, batch_size, None, &mut drum_jobs);
        let res = slot.eval_drum_loss_from_device(self, d_out, ref_handle, &drum_jobs, cfg.n_out_samples);
        slot.host_scratch.drum_jobs = drum_jobs;
        res
    }
}
