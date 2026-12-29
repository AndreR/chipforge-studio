use super::engine::warp_sort_jobs;
use super::microbatch::{
    append_loss_jobs_for_candidates, fnv1a_ref_feats, reduce_note_losses_to_candidates,
};
use super::slot_ops::{FeatureDeviceInputs, FeatureNoteInputs, FilterGridDryInputs};
use super::*;
use std::ffi::c_void;
use std::sync::Arc;
use std::time::Duration;

fn eval_device_samples_losses(
    engine: &CudaResidEngine,
    slot: &mut CudaStreamSlot,
    dev_in: &FeatureDeviceInputs,
    notes: FeatureNoteInputs<'_>,
    loss_in: &MelodicLossInputs<'_>,
    inv_perm: Option<&[usize]>,
    sample_rate: u32,
) -> Result<Vec<f32>, String> {
    let n_samples = loss_in.ref_handle.len();
    let n_cands = loss_in.genomes.len();
    slot.host_scratch.loss_jobs.clear();
    append_loss_jobs_for_candidates(
        &loss_in.ref_handle.ref_feats,
        loss_in.genomes,
        loss_in.sample_dyns,
        loss_in.loss_cfg,
        inv_perm,
        &mut slot.host_scratch.loss_jobs,
    );
    let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);
    let (d_cand_feats, _masks_buf) =
        slot.extract_features_to_device(engine, dev_in, notes, sample_rate)?;
    let res = slot.eval_loss_from_device(
        engine,
        d_cand_feats,
        loss_in.ref_handle.d_ptr,
        None,
        &loss_jobs,
    );
    slot.host_scratch.loss_jobs = loss_jobs;
    res?;
    Ok(reduce_note_losses_to_candidates(
        &slot.host_scratch.out_losses,
        &slot.host_scratch.out_weights,
        Some(&slot.host_scratch.out_fine_am),
        n_cands,
        n_samples,
    ))
}

impl CudaResidEngine {
    pub fn render_fused_batch(
        &self,
        jobs: &[GpuNoteJob],
        cfg: FusedBatchConfig,
    ) -> Result<FusedBatchWavs, String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok((Vec::new(), Vec::new(), Vec::new()));
        }
        if cfg.n_out_samples == 0 {
            return Ok((
                vec![Vec::new(); batch_size],
                vec![0.0f32; batch_size],
                vec![0.0f32; batch_size],
            ));
        }
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(self, jobs, None, cfg)?;

        slot.host_scratch.out_flat.resize(total_out, 0.0);
        slot.host_scratch.ep.resize_pinned(&self.api, batch_size, 0.0);
        let mut raw_peaks = vec![0.0f32; batch_size];
        unsafe {
            let stream = slot.stream;
            self.dtoh_async(
                slot.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                d_out,
                total_out * std::mem::size_of::<f32>(),
                stream,
                "dtoh(out)",
            )?;
            self.dtoh_async(
                slot.host_scratch.ep.as_mut_ptr() as *mut c_void,
                d_ep,
                batch_size * std::mem::size_of::<f32>(),
                stream,
                "dtoh(ep)",
            )?;
            self.dtoh_async(
                raw_peaks.as_mut_ptr() as *mut c_void,
                d_raw_pk,
                batch_size * std::mem::size_of::<f32>(),
                stream,
                "dtoh(raw_pk)",
            )?;
            self.sync_stream(stream, "sync(render_fused)")?;
        }

        let out_flat = &slot.host_scratch.out_flat;
        let mut wavs = Vec::with_capacity(batch_size);
        for i in 0..batch_size {
            let start = i * cfg.n_out_samples;
            wavs.push(out_flat[start..start + cfg.n_out_samples].to_vec());
        }
        let eps = slot.host_scratch.ep[..batch_size].to_vec();
        Ok((wavs, eps, raw_peaks))
    }

    pub fn render_fused_features_batch(
        &self,
        jobs: &[GpuNoteJob],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        patch_flags: Option<&[u32]>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if cfg.n_out_samples == 0 || midi_pitches.is_empty() || gate_secs.is_empty() {
            return Err("Invalid empty sample metadata for GPU feature extraction".to_string());
        }
        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }

        let (perm_opt, _) = warp_sort_jobs(jobs);
        if let Some(order) = perm_opt {
            let s_pitches: Vec<i32> = order
                .iter()
                .map(|&idx| midi_pitches.get(idx).copied().unwrap_or(midi_pitches[0]))
                .collect();
            let s_gates: Vec<Option<f64>> = order
                .iter()
                .map(|&idx| gate_secs.get(idx).copied().unwrap_or(gate_secs[0]))
                .collect();
            let s_flags: Option<Vec<u32>> = patch_flags.map(|pf| {
                order
                    .iter()
                    .map(|&idx| pf.get(idx).copied().unwrap_or(pf[0]))
                    .collect()
            });

            let mut slot = self.acquire_slot()?;
            let (d_out, d_ep, d_raw_pk) =
                slot.run_fused_to_device(self, jobs, Some(&order), cfg)?;
            let sorted_feats = slot.extract_features_from_device(
                self,
                &FeatureDeviceInputs {
                    d_samples: d_out,
                    d_ep,
                    d_raw_peaks: d_raw_pk,
                    env_peak_scalar: 0.0,
                    batch_size,
                    n_out_samples: cfg.n_out_samples,
                },
                FeatureNoteInputs {
                    midi_pitches: &s_pitches,
                    gate_secs: &s_gates,
                    patch_flags: s_flags.as_deref(),
                },
                cfg.sample_rate,
            )?;
            drop(slot);

            let mut out: Vec<Option<AudioFeatures>> = vec![None; batch_size];
            for (sorted_pos, feat) in sorted_feats.into_iter().enumerate() {
                out[order[sorted_pos]] = Some(feat);
            }
            return Ok(out.into_iter().map(|o| o.unwrap()).collect());
        }

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(self, jobs, None, cfg)?;
        slot.extract_features_from_device(
            self,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: 0.0,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches,
                gate_secs,
                patch_flags,
            },
            cfg.sample_rate,
        )
    }

    pub fn apply_filter_grid_batch(
        &self,
        dry_wav: &[f32],
        filter_frames: &[FilterFrameTuple],
        trim_test_f0: bool,
        cfg: FusedBatchConfig,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok((Vec::new(), Vec::new()));
        }
        if cfg.n_out_samples == 0 || dry_wav.is_empty() {
            return Ok((
                vec![vec![0.0f32; cfg.n_out_samples]; batch_size],
                vec![0.0f32; batch_size],
            ));
        }
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            FilterGridDryInputs {
                dry_wavs: &[dry_wav],
                dry_indices: None,
                trim_f0_per_job: None,
                trim_test_f0_default: trim_test_f0,
            },
            filter_frames,
            cfg,
        )?;

        slot.host_scratch.out_flat.resize(total_out, 0.0);
        slot.host_scratch.raw_pk.resize_pinned(&self.api, batch_size, 0.0);
        unsafe {
            let stream = slot.stream;
            self.dtoh_async(
                slot.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                d_out,
                total_out * std::mem::size_of::<f32>(),
                stream,
                "dtoh(filter_grid_out)",
            )?;
            self.dtoh_async(
                slot.host_scratch.raw_pk.as_mut_ptr() as *mut c_void,
                d_raw_pk,
                batch_size * std::mem::size_of::<f32>(),
                stream,
                "dtoh(filter_grid_raw_pk)",
            )?;
            self.sync_stream(stream, "sync(filter_grid)")?;
        }

        let out_flat = &slot.host_scratch.out_flat;
        let raw_peaks = slot.host_scratch.raw_pk[..batch_size].to_vec();
        let mut wavs = Vec::with_capacity(batch_size);
        for i in 0..batch_size {
            let start = i * cfg.n_out_samples;
            wavs.push(out_flat[start..start + cfg.n_out_samples].to_vec());
        }
        Ok((wavs, raw_peaks))
    }

    pub fn apply_filter_grid_features_batch(
        &self,
        dry_wav: &[f32],
        filter_frames: &[FilterFrameTuple],
        note_meta: SingleDryFilterMeta,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if cfg.n_out_samples == 0 || dry_wav.is_empty() {
            return Err("Invalid empty buffer for CUDA filter-grid features".to_string());
        }
        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }
        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            FilterGridDryInputs {
                dry_wavs: &[dry_wav],
                dry_indices: None,
                trim_f0_per_job: None,
                trim_test_f0_default: note_meta.trim_test_f0,
            },
            filter_frames,
            cfg,
        )?;
        slot.extract_features_from_device(
            self,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep: 0,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: note_meta.env_peak,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches: &[note_meta.midi_pitch],
                gate_secs: &[note_meta.gate_sec],
                patch_flags: None,
            },
            cfg.sample_rate,
        )
    }

    pub fn apply_multi_dry_filter_grid_features_batch(
        &self,
        inputs: &MultiDryFilterInputs<'_>,
        patch_flags: Option<&[u32]>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = inputs.filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if inputs.dry_wavs.is_empty()
            || inputs.dry_indices.len() != batch_size
            || inputs.env_peaks.len() != batch_size
            || inputs.midi_pitches.is_empty()
            || inputs.gate_secs.is_empty()
            || cfg.n_out_samples == 0
        {
            return Err("Invalid arguments for multi-dry CUDA filter-grid features".to_string());
        }
        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }

        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            FilterGridDryInputs {
                dry_wavs: inputs.dry_wavs,
                dry_indices: Some(inputs.dry_indices),
                trim_f0_per_job: Some(inputs.trim_f0_per_job),
                trim_test_f0_default: false,
            },
            inputs.filter_frames,
            cfg,
        )?;

        let d_ep = slot
            .dev_scratch
            .ep
            .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
        unsafe {
            self.htod_async(
                d_ep,
                inputs.env_peaks.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "htod(ep)",
            )?;
        }

        slot.extract_features_from_device(
            self,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: 0.0,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches: inputs.midi_pitches,
                gate_secs: inputs.gate_secs,
                patch_flags,
            },
            cfg.sample_rate,
        )
    }

    pub fn upload_ref_features(&self, ref_feats: &[AudioFeatures]) -> Result<RefFeaturesHandle, String> {
        if ref_feats.is_empty() {
            return Err("Cannot upload empty ref_feats slice to GPU".to_string());
        }
        let gpu_refs: Vec<Box<GpuAudioFeatures>> = ref_feats
            .iter()
            .map(GpuAudioFeatures::from_audio_features)
            .collect();
        let hash = fnv1a_ref_feats(&gpu_refs);

        let mut rc = self
            .refs
            .lock()
            .map_err(|_| "CUDA refs mutex poisoned".to_string())?;

        let seq = rc.next_seq();
        for slot in &mut rc.ref_slots {
            if slot.hash == hash
                && slot.len == ref_feats.len()
                && slot.feats.as_slice() == ref_feats
            {
                slot.last_used_seq = seq;
                return Ok(RefFeaturesHandle {
                    d_ptr: slot.buf.ptr,
                    len: slot.len,
                    ref_feats: Arc::clone(&slot.feats),
                    _buf: Arc::clone(&slot.buf),
                });
            }
        }

        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
        }

        let elem_bytes = std::mem::size_of::<GpuAudioFeatures>();
        let total_bytes = ref_feats
            .len()
            .checked_mul(elem_bytes)
            .ok_or_else(|| "CUDA ref features allocation size overflow".to_string())?;
        let mut flat = Vec::with_capacity(ref_feats.len());
        for g in gpu_refs {
            flat.push(*g);
        }

        if self.alloc.is_under_pressure(total_bytes) {
            rc.evict_unreferenced_lru(8, 8);
        } else {
            rc.evict_unreferenced_lru(63, 64);
        }

        let on_oom = || {
            let _ = self.trim_idle_slots(Duration::ZERO, false);
        };
        let alloc_buf = Arc::new(self.alloc.alloc_owned(total_bytes, Some(&on_oom))?);
        let d_ptr = alloc_buf.ptr;
        unsafe {
            self.api.check(
                "cuMemcpyHtoD_v2(ref_feats)",
                (self.api.cu_memcpy_htod)(d_ptr, flat.as_ptr() as *const c_void, total_bytes),
            )?;
            if let Some(sync_fn) = self.api.cu_stream_synchronize {
                self.api
                    .check("cuStreamSynchronize(ref_feats)", sync_fn(std::ptr::null_mut()))?;
            } else {
                self.api
                    .check("cuCtxSynchronize(ref_feats)", (self.api.cu_ctx_synchronize)())?;
            }
        }

        let feats_arc = Arc::new(ref_feats.to_vec());
        rc.ref_slots.push(RefSlotEntry {
            hash,
            buf: Arc::clone(&alloc_buf),
            len: ref_feats.len(),
            last_used_seq: seq,
            feats: Arc::clone(&feats_arc),
        });

        Ok(RefFeaturesHandle {
            d_ptr,
            len: ref_feats.len(),
            ref_feats: feats_arc,
            _buf: alloc_buf,
        })
    }

    pub fn render_fused_losses_batch(
        &self,
        jobs: &[GpuNoteJob],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        loss_in: &MelodicLossInputs<'_>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        if n_cands == 0 {
            return Ok(Vec::new());
        }
        let batch_size = jobs.len();
        if n_samples == 0
            || batch_size != n_cands * n_samples
            || cfg.n_out_samples == 0
            || midi_pitches.is_empty()
            || gate_secs.is_empty()
        {
            return Err("Invalid arguments for GPU-native fused loss batch".to_string());
        }

        let (perm_opt, inv_perm) = warp_sort_jobs(jobs);
        let (s_pitches, s_gates, s_flags) = if let Some(ref order) = perm_opt {
            let sp: Vec<i32> = order
                .iter()
                .map(|&idx| midi_pitches.get(idx).copied().unwrap_or(midi_pitches[0]))
                .collect();
            let sg: Vec<Option<f64>> = order
                .iter()
                .map(|&idx| gate_secs.get(idx).copied().unwrap_or(gate_secs[0]))
                .collect();
            let sf: Option<Vec<u32>> = loss_in.patch_flags.map(|pf| {
                order
                    .iter()
                    .map(|&idx| pf.get(idx).copied().unwrap_or(pf[0]))
                    .collect()
            });
            (Some(sp), Some(sg), sf)
        } else {
            (None, None, None)
        };

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) =
            slot.run_fused_to_device(self, jobs, perm_opt.as_deref(), cfg)?;

        eval_device_samples_losses(
            self,
            &mut slot,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: 0.0,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches: s_pitches.as_deref().unwrap_or(midi_pitches),
                gate_secs: s_gates.as_deref().unwrap_or(gate_secs),
                patch_flags: s_flags.as_deref().or(loss_in.patch_flags),
            },
            loss_in,
            perm_opt.is_some().then_some(inv_perm.as_slice()),
            cfg.sample_rate,
        )
    }

    pub fn apply_multi_dry_filter_grid_losses_batch(
        &self,
        inputs: &MultiDryFilterInputs<'_>,
        loss_in: &MelodicLossInputs<'_>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let batch_size = inputs.filter_frames.len();
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        if n_cands == 0 || batch_size == 0 {
            return Ok(Vec::new());
        }
        if inputs.dry_wavs.is_empty()
            || n_samples == 0
            || batch_size != n_cands * n_samples
            || inputs.dry_indices.len() != batch_size
            || inputs.env_peaks.len() != batch_size
            || inputs.midi_pitches.is_empty()
            || inputs.gate_secs.is_empty()
            || cfg.n_out_samples == 0
        {
            return Err("Invalid arguments for GPU-native multi-dry filter-grid losses".to_string());
        }

        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            FilterGridDryInputs {
                dry_wavs: inputs.dry_wavs,
                dry_indices: Some(inputs.dry_indices),
                trim_f0_per_job: Some(inputs.trim_f0_per_job),
                trim_test_f0_default: false,
            },
            inputs.filter_frames,
            cfg,
        )?;

        let d_ep = slot
            .dev_scratch
            .ep
            .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
        unsafe {
            self.htod_async(
                d_ep,
                inputs.env_peaks.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "htod(ep)",
            )?;
        }

        eval_device_samples_losses(
            self,
            &mut slot,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: 0.0,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches: inputs.midi_pitches,
                gate_secs: inputs.gate_secs,
                patch_flags: loss_in.patch_flags,
            },
            loss_in,
            None,
            cfg.sample_rate,
        )
    }

    pub fn render_dry_batch_to_vram(
        &self,
        jobs: &[GpuNoteJob],
        cfg: FusedBatchConfig,
    ) -> Result<VramDryBuffer, String> {
        let batch_size = jobs.len();
        if batch_size == 0 || cfg.n_out_samples == 0 {
            return Err("Cannot render empty dry batch to VRAM".to_string());
        }
        let max_frames = cfg.n_frames.max(1);
        let sr = cfg.sample_rate.max(8000);
        let os = if cfg.aa_decimation { 4usize } else { 1usize };
        let synth_sr = sr * os as u32;
        let spf_dry = cfg.samples_per_frame.max(1) * os;
        let n_dry_samples = cfg
            .n_out_samples
            .checked_mul(os)
            .ok_or_else(|| "CUDA dry sample count overflow".to_string())?;
        let total_frames = batch_size
            .checked_mul(max_frames)
            .ok_or_else(|| "CUDA dry frame count overflow".to_string())?;
        let total_dry = batch_size
            .checked_mul(n_dry_samples)
            .ok_or_else(|| "CUDA dry buffer size overflow".to_string())?;

        let mut slot = self.acquire_slot()?;

        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
        }

        {
            let hs = &mut slot.host_scratch;
            hs.ctrl.resize_pinned(&self.api, total_frames, 0);
            hs.freq.resize_pinned(&self.api, total_frames, 0);
            hs.pw.resize_pinned(&self.api, total_frames, 0x0800);
            hs.ad.resize_pinned(&self.api, total_frames, 0);
            hs.sr.resize_pinned(&self.api, total_frames, 0);
            hs.flags.resize_pinned(&self.api, batch_size, 0);
            hs.mod_params
                .resize_pinned(&self.api, batch_size, ModParamsGpu::default());
            hs.n_frames.resize_pinned(&self.api, batch_size, max_frames as i32);
            for (i, job) in jobs.iter().enumerate() {
                let base = i * max_frames;
                let end = base + max_frames;
                pack_slice_padded(&mut hs.ctrl[base..end], &job.frame_ctrl, 0);
                pack_slice_padded(&mut hs.freq[base..end], &job.frame_freq, 0);
                pack_slice_padded(&mut hs.pw[base..end], &job.frame_pw, 0x0800);
                pack_slice_padded(&mut hs.ad[base..end], &job.frame_ad, 0);
                pack_slice_padded(&mut hs.sr[base..end], &job.frame_sr, 0);
                hs.flags[i] = if cfg.is_6581 { RESID_FLAG_IS_6581 } else { 0 };
                hs.mod_params[i] = ModParamsGpu {
                    ring_mod_ratio: job.ring_mod_ratio,
                    mod_ratio_end: job.mod_ratio_end,
                    mod_sweep_ticks: job.mod_sweep_ticks,
                    _pad: [0; 3],
                };
                hs.n_frames[i] = job.frame_ctrl.len().max(1).min(max_frames) as i32;
            }
        }

        let d_ctrl = slot.dev_scratch.ctrl.ensure(&self.api, total_frames)?;
        let d_freq = slot.dev_scratch.freq.ensure(&self.api, total_frames * 2)?;
        let d_pw = slot.dev_scratch.pw.ensure(&self.api, total_frames * 2)?;
        let d_ad = slot.dev_scratch.ad.ensure(&self.api, total_frames)?;
        let d_sr = slot.dev_scratch.sr.ensure(&self.api, total_frames)?;
        let d_flags = slot.dev_scratch.flags.ensure(&self.api, batch_size)?;
        let d_mod_params = slot.dev_scratch.mod_params.ensure(
            &self.api,
            batch_size * std::mem::size_of::<ModParamsGpu>(),
        )?;
        let d_n_frames = slot.dev_scratch.n_frames.ensure(&self.api, batch_size * 4)?;

        let dry_bytes = total_dry * std::mem::size_of::<f32>();
        let ep_bytes = batch_size * std::mem::size_of::<f32>();
        self.maybe_reclaim_for_pressure(dry_bytes.saturating_add(ep_bytes));
        let reclaim = || self.reclaim_for_pressure();
        let dry_buf = self
            .alloc
            .alloc_pooled_owned(slot.stream, dry_bytes, Some(&reclaim))?;
        let ep_buf = self
            .alloc
            .alloc_pooled_owned(slot.stream, ep_bytes, Some(&reclaim))?;
        let (d_dry, d_ep) = (dry_buf.ptr, ep_buf.ptr);

        slot.host_scratch.ep.resize_pinned(&self.api, batch_size, 0.0);
        unsafe {
            let api = &self.api;
            let hs = &slot.host_scratch;
            let stream = slot.stream;
            self.htod_async(d_ctrl, hs.ctrl.as_ptr() as *const c_void, total_frames, stream, "htod(ctrl)")?;
            self.htod_async(d_freq, hs.freq.as_ptr() as *const c_void, total_frames * 2, stream, "htod(freq)")?;
            self.htod_async(d_pw, hs.pw.as_ptr() as *const c_void, total_frames * 2, stream, "htod(pw)")?;
            self.htod_async(d_ad, hs.ad.as_ptr() as *const c_void, total_frames, stream, "htod(ad)")?;
            self.htod_async(d_sr, hs.sr.as_ptr() as *const c_void, total_frames, stream, "htod(sr)")?;
            self.htod_async(d_flags, hs.flags.as_ptr() as *const c_void, batch_size, stream, "htod(flags)")?;
            self.htod_async(
                d_mod_params,
                hs.mod_params.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<ModParamsGpu>(),
                stream,
                "htod(mod_params)",
            )?;
            self.htod_async(d_n_frames, hs.n_frames.as_ptr() as *const c_void, batch_size * 4, stream, "htod(n_frames)")?;

            let mut arg_t8580 = self.d_tables_8580;
            let mut arg_t6581 = self.d_tables_6581;
            let mut arg_ctrl = d_ctrl;
            let mut arg_freq = d_freq;
            let mut arg_pw = d_pw;
            let mut arg_ad = d_ad;
            let mut arg_sr = d_sr;
            let mut arg_flags = d_flags;
            let mut arg_mod_params = d_mod_params;
            let mut arg_nf = d_n_frames;
            let mut arg_dry = d_dry;
            let mut arg_ep = d_ep;
            let mut arg_batch = batch_size as i32;
            let mut arg_max_f = max_frames as i32;
            let mut arg_spf_dry = spf_dry as i32;
            let mut arg_ndry = n_dry_samples as i32;
            let mut arg_ssr = synth_sr;
            let mut arg_d_nstride = n_dry_samples as i32;
            let mut arg_d_sstride = 1i32;

            let mut params: [*mut c_void; 19] = [
                (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ctrl) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_freq) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_pw) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ad) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_sr) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_mod_params) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_nf) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_dry) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_batch) as *mut i32 as *mut c_void,
                (&mut arg_max_f) as *mut i32 as *mut c_void,
                (&mut arg_spf_dry) as *mut i32 as *mut c_void,
                (&mut arg_ndry) as *mut i32 as *mut c_void,
                (&mut arg_ssr) as *mut u32 as *mut c_void,
                (&mut arg_d_nstride) as *mut i32 as *mut c_void,
                (&mut arg_d_sstride) as *mut i32 as *mut c_void,
            ];

            let block_dim = optimal_fused_block_dim(batch_size);
            let grid_dim = (batch_size as u32).div_ceil(block_dim);
            api.check(
                "cuLaunchKernel(resid_fp_render_dry_batch)",
                (api.cu_launch_kernel)(
                    self.fn_render_dry,
                    grid_dim,
                    1,
                    1,
                    block_dim,
                    1,
                    1,
                    0,
                    stream,
                    params.as_mut_ptr(),
                    std::ptr::null_mut(),
                ),
            )?;
            self.dtoh_async(
                slot.host_scratch.ep.as_mut_ptr() as *mut c_void,
                d_ep,
                ep_bytes,
                stream,
                "dtoh(dry_ep)",
            )?;
            self.sync_stream(stream, "sync(render_dry)")?;
        }
        let env_peaks = slot.host_scratch.ep[..batch_size].to_vec();

        Ok(VramDryBuffer {
            d_dry,
            d_ep,
            count: batch_size,
            n_dry_samples,
            sample_rate: sr,
            aa_decimation: cfg.aa_decimation,
            env_peaks,
            _dry_buf: dry_buf,
            _ep_buf: ep_buf,
        })
    }

    fn validate_shared_filter_inputs(inputs: &SharedFilterInputs<'_>) -> Result<(), String> {
        for j in inputs.shared_jobs {
            if j.idx1 >= inputs.dry_v1.count || j.idx2 >= inputs.dry_v2.count {
                return Err("SharedFilterJob idx1/idx2 out of bounds".to_string());
            }
            if let (Some(i3), Some(d3)) = (j.idx3, inputs.dry_v3) {
                if i3 >= d3.count {
                    return Err("SharedFilterJob idx3 out of bounds".to_string());
                }
            }
        }
        Ok(())
    }

    pub fn apply_shared_filter_batch(
        &self,
        inputs: &SharedFilterInputs<'_>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<Vec<f32>>, String> {
        let batch_size = inputs.shared_jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if cfg.n_out_samples == 0 {
            return Ok(vec![Vec::new(); batch_size]);
        }
        Self::validate_shared_filter_inputs(inputs)?;
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA shared filter output size overflow".to_string())?;
        let mut slot = self.acquire_slot()?;

        let (d_out, _, _) = slot.run_shared_filter_to_device(
            self,
            (
                inputs.dry_v1.d_dry,
                inputs.dry_v2.d_dry,
                inputs.dry_v3.map_or(0, |d| d.d_dry),
            ),
            inputs.shared_jobs,
            cfg,
        )?;

        slot.host_scratch.out_flat.resize(total_out, 0.0);
        unsafe {
            let stream = slot.stream;
            self.dtoh_async(
                slot.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                d_out,
                total_out * std::mem::size_of::<f32>(),
                stream,
                "dtoh(shared_out)",
            )?;
            self.sync_stream(stream, "sync(shared_filter)")?;
        }
        let out_flat = &slot.host_scratch.out_flat;
        let mut wavs = Vec::with_capacity(batch_size);
        for i in 0..batch_size {
            let s = i * cfg.n_out_samples;
            wavs.push(out_flat[s..s + cfg.n_out_samples].to_vec());
        }
        Ok(wavs)
    }

    pub fn apply_shared_filter_losses_batch(
        &self,
        inputs: &SharedFilterInputs<'_>,
        loss_in: &MelodicLossInputs<'_>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let batch_size = inputs.shared_jobs.len();
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        if n_cands == 0 || batch_size == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0 || batch_size != n_cands * n_samples || cfg.n_out_samples == 0 {
            return Err("Invalid arguments for shared-filter GPU loss batch".to_string());
        }
        Self::validate_shared_filter_inputs(inputs)?;

        let midi_pitches: Vec<i32> = inputs.shared_jobs.iter().map(|j| j.midi_pitch).collect();
        let gate_secs: Vec<Option<f64>> = inputs.shared_jobs.iter().map(|j| j.gate_sec).collect();

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) = slot.run_shared_filter_to_device(
            self,
            (
                inputs.dry_v1.d_dry,
                inputs.dry_v2.d_dry,
                inputs.dry_v3.map_or(0, |d| d.d_dry),
            ),
            inputs.shared_jobs,
            cfg,
        )?;

        eval_device_samples_losses(
            self,
            &mut slot,
            &FeatureDeviceInputs {
                d_samples: d_out,
                d_ep,
                d_raw_peaks: d_raw_pk,
                env_peak_scalar: 0.0,
                batch_size,
                n_out_samples: cfg.n_out_samples,
            },
            FeatureNoteInputs {
                midi_pitches: &midi_pitches,
                gate_secs: &gate_secs,
                patch_flags: loss_in.patch_flags,
            },
            loss_in,
            None,
            cfg.sample_rate,
        )
    }
}
