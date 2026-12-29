use super::*;
use std::ffi::c_void;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Instant;

pub(super) struct FeatureDeviceInputs {
    pub(super) d_samples: CUdeviceptr,
    pub(super) d_ep: CUdeviceptr,
    pub(super) d_raw_peaks: CUdeviceptr,
    pub(super) env_peak_scalar: f32,
    pub(super) batch_size: usize,
    pub(super) n_out_samples: usize,
}

pub(super) struct FeatureNoteInputs<'a> {
    pub(super) midi_pitches: &'a [i32],
    pub(super) gate_secs: &'a [Option<f64>],
    pub(super) patch_flags: Option<&'a [u32]>,
}

pub(super) struct FilterGridDryInputs<'a> {
    pub(super) dry_wavs: &'a [&'a [f32]],
    pub(super) dry_indices: Option<&'a [i32]>,
    pub(super) trim_f0_per_job: Option<&'a [bool]>,
    pub(super) trim_test_f0_default: bool,
}

impl CudaStreamSlot {
    pub(super) fn run_fused_to_device(
        &mut self,
        engine: &CudaResidEngine,
        jobs: &[GpuNoteJob],
        order: Option<&[usize]>,
        cfg: FusedBatchConfig,
    ) -> Result<(CUdeviceptr, CUdeviceptr, CUdeviceptr), String> {
        let batch_size = jobs.len();
        let max_frames = cfg.n_frames.max(1);
        let spf = cfg.samples_per_frame.max(1);
        let sr = cfg.sample_rate.max(8000);

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        let total_frames = batch_size
            .checked_mul(max_frames)
            .ok_or_else(|| "CUDA batch frame count overflow".to_string())?;
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

        let pack_t0 = cuda_prof_enabled().then(Instant::now);
        {
            let hs = &mut self.host_scratch;
            hs.ctrl.resize_pinned(&engine.api, total_frames, 0);
            hs.freq.resize_pinned(&engine.api, total_frames, 0);
            hs.pw.resize_pinned(&engine.api, total_frames, 0x0800);
            hs.ad.resize_pinned(&engine.api, total_frames, 0);
            hs.sr.resize_pinned(&engine.api, total_frames, 0);
            hs.cut.resize_pinned(&engine.api, total_frames, 0xFF);
            hs.res.resize_pinned(&engine.api, total_frames, 0);
            hs.fmode.resize_pinned(&engine.api, total_frames, 0x90);
            hs.flags.resize_pinned(&engine.api, batch_size, 0);
            hs.mod_params
                .resize_pinned(&engine.api, batch_size, ModParamsGpu::default());
            hs.n_frames.resize_pinned(&engine.api, batch_size, max_frames as i32);

            for i in 0..batch_size {
                let job = &jobs[order.map_or(i, |o| o[i])];
                let base = i * max_frames;
                let end = base + max_frames;
                pack_slice_padded(&mut hs.ctrl[base..end], &job.frame_ctrl, 0);
                pack_slice_padded(&mut hs.freq[base..end], &job.frame_freq, 0);
                pack_slice_padded(&mut hs.pw[base..end], &job.frame_pw, 0x0800);
                pack_slice_padded(&mut hs.ad[base..end], &job.frame_ad, 0);
                pack_slice_padded(&mut hs.sr[base..end], &job.frame_sr, 0);
                pack_slice_padded(&mut hs.cut[base..end], &job.frame_cut, 0xFF);
                pack_slice_padded(&mut hs.res[base..end], &job.frame_res, 0);
                pack_slice_padded(&mut hs.fmode[base..end], &job.frame_fmode, 0x90);

                let mut fl = 0u8;
                if job.voice_is_filtered {
                    fl |= RESID_FLAG_VOICE_FILTERED;
                }
                if cfg.is_6581 {
                    fl |= RESID_FLAG_IS_6581;
                }
                if job.trim_test_f0 {
                    fl |= RESID_FLAG_TRIM_TEST_F0;
                }
                if cfg.peak_norm {
                    fl |= RESID_FLAG_PEAK_NORM;
                }
                hs.flags[i] = fl;
                hs.mod_params[i] = ModParamsGpu {
                    ring_mod_ratio: job.ring_mod_ratio,
                    mod_ratio_end: job.mod_ratio_end,
                    mod_sweep_ticks: job.mod_sweep_ticks,
                    _pad: [0; 3],
                };

                let job_nf = job
                    .frame_ctrl
                    .len()
                    .min(job.frame_freq.len())
                    .min(job.frame_pw.len())
                    .min(job.frame_ad.len())
                    .min(job.frame_sr.len())
                    .clamp(1, max_frames);
                hs.n_frames[i] = job_nf as i32;
            }
        }
        if let Some(t0) = pack_t0 {
            PROF_HOST_PACK_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_HOST_PACK_CALLS.fetch_add(1, Ordering::Relaxed);
        }

        let d_ctrl = self.dev_scratch.ctrl.ensure(&engine.api, total_frames)?;
        let d_freq = self
            .dev_scratch
            .freq
            .ensure(&engine.api, total_frames * std::mem::size_of::<u16>())?;
        let d_pw = self
            .dev_scratch
            .pw
            .ensure(&engine.api, total_frames * std::mem::size_of::<u16>())?;
        let d_ad = self.dev_scratch.ad.ensure(&engine.api, total_frames)?;
        let d_sr = self.dev_scratch.sr.ensure(&engine.api, total_frames)?;
        let d_cut = self.dev_scratch.cut.ensure(&engine.api, total_frames)?;
        let d_res = self.dev_scratch.res.ensure(&engine.api, total_frames)?;
        let d_fmode = self.dev_scratch.fmode.ensure(&engine.api, total_frames)?;
        let d_flags = self.dev_scratch.flags.ensure(&engine.api, batch_size)?;
        let d_mod_params = self.dev_scratch.mod_params.ensure(
            &engine.api,
            batch_size * std::mem::size_of::<ModParamsGpu>(),
        )?;
        let d_n_frames = self
            .dev_scratch
            .n_frames
            .ensure(&engine.api, batch_size * std::mem::size_of::<i32>())?;
        let d_out = self
            .dev_scratch
            .out
            .ensure(&engine.api, total_out * std::mem::size_of::<f32>())?;
        let d_ep = self
            .dev_scratch
            .ep
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;
        let d_raw_pk = self
            .dev_scratch
            .raw_pk
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;

        unsafe {
            let api = &engine.api;
            let hs = &self.host_scratch;
            let stream = self.stream;
            engine.htod_async(d_ctrl, hs.ctrl.as_ptr() as *const c_void, total_frames, stream, "htod(ctrl)")?;
            engine.htod_async(d_freq, hs.freq.as_ptr() as *const c_void, total_frames * 2, stream, "htod(freq)")?;
            engine.htod_async(d_pw, hs.pw.as_ptr() as *const c_void, total_frames * 2, stream, "htod(pw)")?;
            engine.htod_async(d_ad, hs.ad.as_ptr() as *const c_void, total_frames, stream, "htod(ad)")?;
            engine.htod_async(d_sr, hs.sr.as_ptr() as *const c_void, total_frames, stream, "htod(sr)")?;
            engine.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_frames, stream, "htod(cut)")?;
            engine.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_frames, stream, "htod(res)")?;
            engine.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames, stream, "htod(fmode)")?;
            engine.htod_async(d_flags, hs.flags.as_ptr() as *const c_void, batch_size, stream, "htod(flags)")?;
            engine.htod_async(
                d_mod_params,
                hs.mod_params.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<ModParamsGpu>(),
                stream,
                "htod(mod_params)",
            )?;
            engine.htod_async(d_n_frames, hs.n_frames.as_ptr() as *const c_void, batch_size * 4, stream, "htod(n_frames)")?;

            let block_dim = optimal_fused_block_dim(batch_size);
            let grid_dim = (batch_size as u32).div_ceil(block_dim);
            let (kernel_fn, shared_mem_bytes) = if cfg.aa_decimation {
                (
                    if cfg.is_6581 {
                        engine.fn_fused_6581_aa
                    } else {
                        engine.fn_fused_8580_aa
                    },
                    0u32,
                )
            } else if cfg.is_6581 {
                (engine.fn_fused_6581_1x.unwrap_or(engine.fn_fused_batch), 0u32)
            } else if let Some(f8580_1x) = engine.fn_fused_8580_1x {
                (f8580_1x, 0u32)
            } else {
                (engine.fn_fused_batch, 0u32)
            };

            let mut arg_t8580 = engine.d_tables_8580;
            let mut arg_t6581 = engine.d_tables_6581;
            let mut arg_ctrl = d_ctrl;
            let mut arg_freq = d_freq;
            let mut arg_pw = d_pw;
            let mut arg_ad = d_ad;
            let mut arg_sr = d_sr;
            let mut arg_cut = d_cut;
            let mut arg_res = d_res;
            let mut arg_fmode = d_fmode;
            let mut arg_flags = d_flags;
            let mut arg_mod_params = d_mod_params;
            let mut arg_n_frames = d_n_frames;
            let mut arg_out = d_out;
            let mut arg_ep = d_ep;
            let mut arg_raw_pk = d_raw_pk;
            let mut arg_batch = batch_size as i32;
            let mut arg_max_frames = max_frames as i32;
            let mut arg_spf = spf as i32;
            let mut arg_n_out = cfg.n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if cfg.aa_decimation { 1i32 } else { 0i32 };
            let mut arg_out_note_stride = cfg.n_out_samples as i32;
            let mut arg_out_sample_stride = 1i32;

            let mut params: [*mut c_void; 24] = [
                (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ctrl) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_freq) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_pw) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ad) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_sr) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_mod_params) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_n_frames) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_raw_pk) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_batch) as *mut i32 as *mut c_void,
                (&mut arg_max_frames) as *mut i32 as *mut c_void,
                (&mut arg_spf) as *mut i32 as *mut c_void,
                (&mut arg_n_out) as *mut i32 as *mut c_void,
                (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                (&mut arg_aa) as *mut i32 as *mut c_void,
                (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
            ];

            let prof_t0 = if cuda_prof_enabled() {
                let _ = engine.sync_stream(stream, "prof_pre_synth");
                Some(Instant::now())
            } else {
                None
            };
            api.check(
                "cuLaunchKernel(resid_fp_render_fused)",
                (api.cu_launch_kernel)(
                    kernel_fn,
                    grid_dim,
                    1,
                    1,
                    block_dim,
                    1,
                    1,
                    shared_mem_bytes,
                    stream,
                    params.as_mut_ptr(),
                    std::ptr::null_mut(),
                ),
            )?;
            if let Some(t0) = prof_t0 {
                let _ = engine.sync_stream(stream, "prof_post_synth");
                PROF_SYNTH_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
                PROF_SYNTH_CALLS.fetch_add(1, Ordering::Relaxed);
            } else if cfg!(windows) && engine.active_slots.load(Ordering::Relaxed) > 1 {
                engine.sync_stream(stream, "sync(post_synth_pace)")?;
            }
        }
        Ok((d_out, d_ep, d_raw_pk))
    }

    pub(super) fn run_filter_grid_to_device(
        &mut self,
        engine: &CudaResidEngine,
        dry_in: FilterGridDryInputs<'_>,
        filter_frames: &[FilterFrameTuple],
        cfg: FusedBatchConfig,
    ) -> Result<(CUdeviceptr, CUdeviceptr), String> {
        let batch_size = filter_frames.len();
        let n_dry_bufs = dry_in.dry_wavs.len().max(1);
        if let Some(d_idx) = dry_in.dry_indices {
            if d_idx.len() != batch_size {
                return Err(format!(
                    "dry_indices length mismatch: got {}, expected {}",
                    d_idx.len(),
                    batch_size
                ));
            }
            if let Some(&bad) = d_idx.iter().find(|&&v| v < 0 || (v as usize) >= n_dry_bufs) {
                return Err(format!(
                    "dry_indices entry {} out of range for {} dry buffers",
                    bad, n_dry_bufs
                ));
            }
        }
        if let Some(trim_s) = dry_in.trim_f0_per_job {
            if trim_s.len() != batch_size {
                return Err(format!(
                    "trim_f0_per_job length mismatch: got {}, expected {}",
                    trim_s.len(),
                    batch_size
                ));
            }
        }
        let max_frames = cfg.n_frames.max(1);
        let spf = cfg.samples_per_frame.max(1);
        let sr = cfg.sample_rate.max(8000);
        let os = if cfg.aa_decimation { 4usize } else { 1usize };
        let expected_dry = cfg
            .n_out_samples
            .checked_mul(os)
            .ok_or_else(|| "CUDA dry sample count overflow".to_string())?;

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        let total_frames = batch_size
            .checked_mul(max_frames)
            .ok_or_else(|| "CUDA filter grid frame count overflow".to_string())?;
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;
        let total_dry = n_dry_bufs
            .checked_mul(expected_dry)
            .ok_or_else(|| "CUDA dry buffer total count overflow".to_string())?;

        {
            let hs = &mut self.host_scratch;
            hs.cut.resize_pinned(&engine.api, total_frames, 0xFF);
            hs.res.resize_pinned(&engine.api, total_frames, 0);
            hs.fmode.resize_pinned(&engine.api, total_frames, 0x90);
            hs.flags.resize_pinned(&engine.api, batch_size, 0);

            for (i, (cut, res, fmode, voice_filtered)) in filter_frames.iter().enumerate() {
                let base = i * max_frames;
                let end = base + max_frames;
                pack_slice_padded(&mut hs.cut[base..end], cut, 0xFF);
                pack_slice_padded(&mut hs.res[base..end], res, 0);
                pack_slice_padded(&mut hs.fmode[base..end], fmode, 0x90);

                let trim_f0 = dry_in
                    .trim_f0_per_job
                    .and_then(|s| s.get(i).copied())
                    .unwrap_or(dry_in.trim_test_f0_default);
                let mut fl = 0u8;
                if *voice_filtered {
                    fl |= RESID_FLAG_VOICE_FILTERED;
                }
                if cfg.is_6581 {
                    fl |= RESID_FLAG_IS_6581;
                }
                if trim_f0 {
                    fl |= RESID_FLAG_TRIM_TEST_F0;
                }
                if cfg.peak_norm {
                    fl |= RESID_FLAG_PEAK_NORM;
                }
                hs.flags[i] = fl;
            }
        }

        let d_dry = self
            .dev_scratch
            .dry
            .ensure(&engine.api, total_dry * std::mem::size_of::<f32>())?;
        let d_dry_indices = if dry_in.dry_indices.is_some() {
            self.dev_scratch
                .dry_indices
                .ensure(&engine.api, batch_size * std::mem::size_of::<i32>())?
        } else {
            0
        };
        let d_cut = self.dev_scratch.cut.ensure(&engine.api, total_frames)?;
        let d_res = self.dev_scratch.res.ensure(&engine.api, total_frames)?;
        let d_fmode = self.dev_scratch.fmode.ensure(&engine.api, total_frames)?;
        let d_flags = self.dev_scratch.flags.ensure(&engine.api, batch_size)?;
        let d_out = self
            .dev_scratch
            .out
            .ensure(&engine.api, total_out * std::mem::size_of::<f32>())?;
        let d_raw_pk = self
            .dev_scratch
            .raw_pk
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;

        let dry_src_ptr = if dry_in.dry_wavs.len() == 1 && dry_in.dry_wavs[0].len() >= expected_dry {
            dry_in.dry_wavs[0].as_ptr()
        } else {
            let dp = &mut self.host_scratch.dry_pad;
            dp.resize_pinned_filled(&engine.api, total_dry, 0.0);
            for (bi, dw) in dry_in.dry_wavs.iter().enumerate() {
                let off = bi * expected_dry;
                let copy_n = dw.len().min(expected_dry);
                dp[off..off + copy_n].copy_from_slice(&dw[..copy_n]);
            }
            dp.as_ptr()
        };

        unsafe {
            let api = &engine.api;
            let hs = &self.host_scratch;
            let stream = self.stream;
            engine.htod_async(d_dry, dry_src_ptr as *const c_void, total_dry * 4, stream, "htod(dry)")?;
            if let Some(d_idx) = dry_in.dry_indices {
                engine.htod_async(d_dry_indices, d_idx.as_ptr() as *const c_void, batch_size * 4, stream, "htod(dry_indices)")?;
            }
            engine.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_frames, stream, "htod(cut)")?;
            engine.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_frames, stream, "htod(res)")?;
            engine.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames, stream, "htod(fmode)")?;
            engine.htod_async(d_flags, hs.flags.as_ptr() as *const c_void, batch_size, stream, "htod(flags)")?;

            let kernel_fn = if cfg.is_6581 {
                engine.fn_apply_filter_6581.unwrap_or(engine.fn_apply_filter_batch)
            } else {
                engine.fn_apply_filter_8580
            };

            let mut arg_t8580 = engine.d_tables_8580;
            let mut arg_t6581 = engine.d_tables_6581;
            let mut arg_dry = d_dry;
            let mut arg_dry_indices: CUdeviceptr = d_dry_indices;
            let mut arg_cut = d_cut;
            let mut arg_res = d_res;
            let mut arg_fmode = d_fmode;
            let mut arg_flags = d_flags;
            let mut arg_note_n_frames: CUdeviceptr = 0;
            let mut arg_out = d_out;
            let mut arg_raw_pk = d_raw_pk;
            let mut arg_batch = batch_size as i32;
            let mut arg_max_frames = max_frames as i32;
            let mut arg_spf = spf as i32;
            let mut arg_n_out = cfg.n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if cfg.aa_decimation { 1i32 } else { 0i32 };
            let mut arg_dry_note_stride = if dry_in.dry_indices.is_some() {
                expected_dry as i32
            } else {
                0i32
            };
            let mut arg_dry_sample_stride = 1i32;
            let mut arg_out_note_stride = cfg.n_out_samples as i32;
            let mut arg_out_sample_stride = 1i32;

            let mut params: [*mut c_void; 21] = [
                (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_dry) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_dry_indices) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_note_n_frames) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_raw_pk) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_batch) as *mut i32 as *mut c_void,
                (&mut arg_max_frames) as *mut i32 as *mut c_void,
                (&mut arg_spf) as *mut i32 as *mut c_void,
                (&mut arg_n_out) as *mut i32 as *mut c_void,
                (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                (&mut arg_aa) as *mut i32 as *mut c_void,
                (&mut arg_dry_note_stride) as *mut i32 as *mut c_void,
                (&mut arg_dry_sample_stride) as *mut i32 as *mut c_void,
                (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
            ];

            let block_dim = optimal_filter_block_dim(batch_size);
            let grid_dim = (batch_size as u32).div_ceil(block_dim);

            api.check(
                "cuLaunchKernel(resid_fp_apply_filter)",
                (api.cu_launch_kernel)(
                    kernel_fn,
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
        }
        Ok((d_out, d_raw_pk))
    }

    pub(super) fn extract_features_to_device(
        &mut self,
        engine: &CudaResidEngine,
        dev_in: &FeatureDeviceInputs,
        notes: FeatureNoteInputs<'_>,
        sample_rate: u32,
    ) -> Result<(CUdeviceptr, Arc<OwnedGpuBuf>), String> {
        let fn_feat = engine
            .fn_extract_features
            .ok_or_else(|| "CUDA PTX lacks resid_fp_extract_features_batch".to_string())?;
        let sr = sample_rate.max(8000);
        let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
        let win_len = hop * 2;
        let n_frames_est = if dev_in.n_out_samples >= win_len {
            (dev_in.n_out_samples - win_len) / hop + 1
        } else {
            1
        };
        if n_frames_est > RESID_FEAT_MAX_FRAMES {
            return Err(format!(
                "n_frames {n_frames_est} exceeds CUDA feature limit {RESID_FEAT_MAX_FRAMES}"
            ));
        }

        let batch_size = dev_in.batch_size;
        let masks_buf = {
            let mut mc = engine
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            if notes.midi_pitches.is_empty() || notes.gate_secs.is_empty() {
                return Err("CUDA extract_features_to_device requires non-empty midi_pitches and gate_secs".to_string());
            }
            let hs = &mut self.host_scratch;
            hs.mask_indices.clear();
            hs.mask_indices.reserve(batch_size);
            for i in 0..batch_size {
                let pitch = notes.midi_pitches.get(i).copied().unwrap_or(notes.midi_pitches[0]);
                hs.mask_indices.push(mc.ensure_mask_index(sr, pitch)? as i32);
            }
            hs.gate_sec.resize(batch_size, -1.0f32);
            for (i, dst) in hs.gate_sec.iter_mut().take(batch_size).enumerate() {
                let gs = notes.gate_secs.get(i).copied().unwrap_or(notes.gate_secs[0]);
                *dst = match gs {
                    Some(v) => v as f32,
                    None => -1.0f32,
                };
            }
            let on_oom = || engine.reclaim_for_pressure();
            mc.upload_if_needed(&engine.alloc, &engine.api, engine.ctx, Some(&on_oom))?
        };
        let d_masks = masks_buf.ptr;

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        let d_mask_indices = self
            .dev_scratch
            .mask_indices
            .ensure(&engine.api, batch_size * std::mem::size_of::<i32>())?;
        let d_gate_sec = self
            .dev_scratch
            .gate_sec
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;
        let d_patch_flags: CUdeviceptr = if let Some(pf) = notes.patch_flags {
            if pf.is_empty() {
                return Err("CUDA extract_features_to_device received empty patch_flags slice".to_string());
            }
            let hs = &mut self.host_scratch;
            hs.patch_flags.resize(batch_size, RESID_PATCH_FLAG_IS_REF);
            for (i, dst) in hs.patch_flags.iter_mut().take(batch_size).enumerate() {
                *dst = pf.get(i).copied().unwrap_or(pf[0]);
            }
            let dp = self
                .dev_scratch
                .patch_flags
                .ensure(&engine.api, batch_size * std::mem::size_of::<u32>())?;
            unsafe {
                engine.htod_async(
                    dp,
                    hs.patch_flags.as_ptr() as *const c_void,
                    batch_size * std::mem::size_of::<u32>(),
                    self.stream,
                    "htod(patch_flags)",
                )?;
            }
            dp
        } else {
            0
        };
        let scratch_bytes = batch_size
            .checked_mul(RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>())
            .ok_or_else(|| "CUDA feature scratch overflow".to_string())?;
        let d_feat_scratch = self.dev_scratch.feat_scratch.ensure(&engine.api, scratch_bytes)?;
        let feats_bytes = batch_size
            .checked_mul(std::mem::size_of::<GpuAudioFeatures>())
            .ok_or_else(|| "CUDA GpuAudioFeatures size overflow".to_string())?;
        let d_out_feats = self.dev_scratch.out_feats.ensure(&engine.api, feats_bytes)?;

        unsafe {
            let api = &engine.api;
            let hs = &self.host_scratch;
            let stream = self.stream;
            engine.htod_async(
                d_mask_indices,
                hs.mask_indices.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<i32>(),
                stream,
                "htod(mask_indices)",
            )?;
            engine.htod_async(
                d_gate_sec,
                hs.gate_sec.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<f32>(),
                stream,
                "htod(gate_sec)",
            )?;

            let mut arg_samples = dev_in.d_samples;
            let mut arg_ep = dev_in.d_ep;
            let mut arg_gate = d_gate_sec;
            let mut arg_masks = d_masks;
            let mut arg_mask_idx = d_mask_indices;
            let mut arg_scratch = d_feat_scratch;
            let mut arg_out_feats = d_out_feats;
            let mut arg_batch = batch_size as i32;
            let mut arg_n_out = dev_in.n_out_samples as i32;
            let mut arg_stride = dev_in.n_out_samples as i32;
            let mut arg_ep_scalar = dev_in.env_peak_scalar;
            let mut arg_patch_flags = d_patch_flags;
            let mut arg_raw_peaks = dev_in.d_raw_peaks;

            let mut params: [*mut c_void; 13] = [
                (&mut arg_samples) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_gate) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_masks) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_mask_idx) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_scratch) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out_feats) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_batch) as *mut i32 as *mut c_void,
                (&mut arg_n_out) as *mut i32 as *mut c_void,
                (&mut arg_stride) as *mut i32 as *mut c_void,
                (&mut arg_ep_scalar) as *mut f32 as *mut c_void,
                (&mut arg_patch_flags) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_raw_peaks) as *mut CUdeviceptr as *mut c_void,
            ];

            let prof_t0 = if cuda_prof_enabled() {
                let _ = engine.sync_stream(stream, "prof_pre_feat");
                Some(Instant::now())
            } else {
                if cfg!(windows) && engine.active_slots.load(Ordering::Relaxed) > 1 {
                    engine.sync_stream(stream, "sync(pre_feat_pace)")?;
                }
                None
            };
            api.check(
                "cuLaunchKernel(resid_fp_extract_features_batch)",
                (api.cu_launch_kernel)(
                    fn_feat,
                    batch_size as u32,
                    1,
                    1,
                    256,
                    1,
                    1,
                    0,
                    stream,
                    params.as_mut_ptr(),
                    std::ptr::null_mut(),
                ),
            )?;
            if let Some(t0) = prof_t0 {
                let _ = engine.sync_stream(stream, "prof_post_feat");
                PROF_FEAT_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
                PROF_FEAT_CALLS.fetch_add(1, Ordering::Relaxed);
            } else if cfg!(windows) && engine.active_slots.load(Ordering::Relaxed) > 1 {
                engine.sync_stream(stream, "sync(post_feat_pace)")?;
            }
        }
        Ok((d_out_feats, masks_buf))
    }

    pub(super) fn extract_features_from_device(
        &mut self,
        engine: &CudaResidEngine,
        dev_in: &FeatureDeviceInputs,
        notes: FeatureNoteInputs<'_>,
        sample_rate: u32,
    ) -> Result<Vec<AudioFeatures>, String> {
        let trace = cuda_trace_enabled();
        if trace {
            unsafe {
                let _ = engine.sync_stream(self.stream, "sync(trace_start)");
            }
        }
        let t_start = if trace { Some(Instant::now()) } else { None };
        let (d_out_feats, _masks_buf) =
            self.extract_features_to_device(engine, dev_in, notes, sample_rate)?;
        let feats_bytes = dev_in.batch_size * std::mem::size_of::<GpuAudioFeatures>();
        unsafe {
            let api = &engine.api;
            if trace {
                let _ = engine.sync_stream(self.stream, "sync(trace_after_feat)");
            }
            let t_after_feat = if trace { Some(Instant::now()) } else { None };
            self.host_scratch
                .out_feats
                .resize_pinned(api, dev_in.batch_size, GpuAudioFeatures::default());
            engine.dtoh_async(
                self.host_scratch.out_feats.as_mut_ptr() as *mut c_void,
                d_out_feats,
                feats_bytes,
                self.stream,
                "dtoh(out_feats)",
            )?;
            engine.sync_stream(self.stream, "sync(out_feats)")?;
            let t_after_d2h = if trace { Some(Instant::now()) } else { None };

            let out_slice: &[GpuAudioFeatures] = &self.host_scratch.out_feats;
            let res: Vec<AudioFeatures> = if dev_in.batch_size >= 64 {
                use rayon::prelude::*;
                out_slice.par_iter().map(|gf| gf.to_audio_features()).collect()
            } else {
                out_slice.iter().map(|gf| gf.to_audio_features()).collect()
            };
            if let (Some(t1), Some(t2), Some(t3)) = (t_start, t_after_feat, t_after_d2h) {
                let t4 = Instant::now();
                eprintln!(
                    "[CUDA_TRACE] N={} n_out={} | feat_kern={:.2}ms | d2h({:.1}MB)={:.2}ms | cpu_conv={:.2}ms",
                    dev_in.batch_size,
                    dev_in.n_out_samples,
                    t2.duration_since(t1).as_secs_f64() * 1e3,
                    feats_bytes as f64 / (1024.0 * 1024.0),
                    t3.duration_since(t2).as_secs_f64() * 1e3,
                    t4.duration_since(t3).as_secs_f64() * 1e3,
                );
            }
            Ok(res)
        }
    }

    pub(super) fn eval_loss_from_device(
        &mut self,
        engine: &CudaResidEngine,
        d_cand_feats: CUdeviceptr,
        d_ref_feats: CUdeviceptr,
        ref_ptrs: Option<&[u64]>,
        loss_jobs: &[PatchLossJobGpu],
    ) -> Result<(), String> {
        let n_jobs = loss_jobs.len();
        if n_jobs == 0 {
            return Ok(());
        }
        let fn_loss = engine
            .fn_eval_loss
            .ok_or_else(|| "CUDA PTX lacks resid_fp_eval_loss_batch".to_string())?;
        let jobs_bytes = std::mem::size_of_val(loss_jobs);
        let f32_bytes = n_jobs * std::mem::size_of::<f32>();
        let d_loss_jobs = self.dev_scratch.loss_jobs.ensure(&engine.api, jobs_bytes)?;
        let d_ref_ptrs: CUdeviceptr = if let Some(ptrs) = ref_ptrs {
            debug_assert!(!ptrs.is_empty(), "ref_ptrs must be non-empty when provided");
            let ptrs_bytes = std::mem::size_of_val(ptrs);
            let dp = self.dev_scratch.ref_ptrs.ensure(&engine.api, ptrs_bytes)?;
            unsafe {
                engine.htod_async(
                    dp,
                    ptrs.as_ptr() as *const c_void,
                    ptrs_bytes,
                    self.stream,
                    "htod(ref_ptrs)",
                )?;
            }
            dp
        } else {
            0
        };
        let d_out_losses = self.dev_scratch.out_losses.ensure(&engine.api, f32_bytes)?;
        let d_out_weights = self.dev_scratch.out_weights.ensure(&engine.api, f32_bytes)?;
        let d_out_fine_am = self.dev_scratch.out_fine_am.ensure(&engine.api, f32_bytes)?;

        self.host_scratch.out_losses.resize_pinned(&engine.api, n_jobs, 0.0);
        self.host_scratch.out_weights.resize_pinned(&engine.api, n_jobs, 0.0);
        self.host_scratch.out_fine_am.resize_pinned(&engine.api, n_jobs, 0.0);

        unsafe {
            let api = &engine.api;
            let stream = self.stream;
            engine.htod_async(
                d_loss_jobs,
                loss_jobs.as_ptr() as *const c_void,
                jobs_bytes,
                stream,
                "htod(loss_jobs)",
            )?;

            let mut arg_cand = d_cand_feats;
            let mut arg_ref = d_ref_feats;
            let mut arg_ref_ptrs = d_ref_ptrs;
            let mut arg_jobs = d_loss_jobs;
            let mut arg_out_l = d_out_losses;
            let mut arg_out_w = d_out_weights;
            let mut arg_out_fam = d_out_fine_am;
            let mut arg_n = n_jobs as i32;

            let mut params: [*mut c_void; 8] = [
                (&mut arg_cand) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ref) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ref_ptrs) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_jobs) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out_l) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out_w) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out_fam) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_n) as *mut i32 as *mut c_void,
            ];

            let block_dim = 128u32;
            let grid_dim = (n_jobs as u32).div_ceil(block_dim);
            let prof_t0 = if cuda_prof_enabled() {
                let _ = engine.sync_stream(stream, "prof_pre_loss");
                Some(Instant::now())
            } else {
                None
            };
            api.check(
                "cuLaunchKernel(resid_fp_eval_loss_batch)",
                (api.cu_launch_kernel)(
                    fn_loss,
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

            engine.dtoh_async(
                self.host_scratch.out_losses.as_mut_ptr() as *mut c_void,
                d_out_losses,
                f32_bytes,
                stream,
                "dtoh(out_losses)",
            )?;
            engine.dtoh_async(
                self.host_scratch.out_weights.as_mut_ptr() as *mut c_void,
                d_out_weights,
                f32_bytes,
                stream,
                "dtoh(out_weights)",
            )?;
            engine.dtoh_async(
                self.host_scratch.out_fine_am.as_mut_ptr() as *mut c_void,
                d_out_fine_am,
                f32_bytes,
                stream,
                "dtoh(out_fine_am)",
            )?;
            engine.sync_stream(stream, "sync(eval_loss)")?;
            if let Some(t0) = prof_t0 {
                PROF_LOSS_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
                PROF_LOSS_CALLS.fetch_add(1, Ordering::Relaxed);
                print_cuda_prof_line();
            }
        }
        Ok(())
    }

    pub(super) fn run_shared_filter_to_device(
        &mut self,
        engine: &CudaResidEngine,
        dry_ptrs: (CUdeviceptr, CUdeviceptr, CUdeviceptr),
        shared_jobs: &[SharedFilterJob],
        cfg: FusedBatchConfig,
    ) -> Result<(CUdeviceptr, CUdeviceptr, CUdeviceptr), String> {
        let fn_shared = engine
            .fn_shared_filter
            .ok_or_else(|| "CUDA PTX lacks resid_fp_shared_filter_batch".to_string())?;
        let (d_dry_v1, d_dry_v2, d_dry_v3) = dry_ptrs;
        let batch_size = shared_jobs.len();
        let max_frames = cfg.n_frames.max(1);
        let spf = cfg.samples_per_frame.max(1);
        let sr = cfg.sample_rate.max(8000);
        let os = if cfg.aa_decimation { 4usize } else { 1usize };
        let n_dry_samples = cfg
            .n_out_samples
            .checked_mul(os)
            .ok_or_else(|| "CUDA shared filter dry sample overflow".to_string())?;

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        let total_frames = batch_size
            .checked_mul(max_frames)
            .ok_or_else(|| "CUDA shared filter frame count overflow".to_string())?;
        let total_out = batch_size
            .checked_mul(cfg.n_out_samples)
            .ok_or_else(|| "CUDA shared filter output overflow".to_string())?;

        {
            let hs = &mut self.host_scratch;
            hs.shared_specs.clear();
            hs.shared_specs.reserve(batch_size);
            hs.cut.resize_pinned(&engine.api, total_frames, 0xFF);
            hs.res.resize_pinned(&engine.api, total_frames, 0);
            hs.fmode.resize_pinned(&engine.api, total_frames, 0x90);
            hs.ep.resize_pinned(&engine.api, batch_size, 0.0);

            for (i, j) in shared_jobs.iter().enumerate() {
                let base = i * max_frames;
                let end = base + max_frames;
                pack_slice_padded(&mut hs.cut[base..end], &j.frame_cut, 0xFF);
                pack_slice_padded(&mut hs.res[base..end], &j.frame_res, 0);
                pack_slice_padded(&mut hs.fmode[base..end], &j.frame_fmode, 0x90);

                let k = if j.idx3.is_some() && d_dry_v3 != 0 { 3u8 } else { 2u8 };
                let vmask = j.voice_filt_mask & ((1u8 << k) - 1);
                let mut flags = 0u32;
                if j.has_filter && vmask != 0 {
                    flags |= 0x01;
                }
                if cfg.is_6581 {
                    flags |= 0x02;
                }
                if j.trim_test_f0 {
                    flags |= 0x04;
                }
                if cfg.peak_norm {
                    flags |= 0x08;
                }
                flags |= ((vmask as u32) & 0x07) << 4;

                let g_sum = (j.gain1 + j.gain2 + if k == 3 { j.gain3 } else { 0.0 }).max(1e-6);
                let inv_g = 1.0f32 / g_sum;
                hs.shared_specs.push(SharedFilterJobSpecGpu {
                    idx1: j.idx1 as i32,
                    idx2: j.idx2 as i32,
                    idx3: j.idx3.map_or(-1, |v| v as i32),
                    flags,
                    gain1: j.gain1 * inv_g,
                    gain2: j.gain2 * inv_g,
                    gain3: if k == 3 { j.gain3 * inv_g } else { 0.0 },
                    n_frames: j.frame_cut.len().max(1).min(max_frames) as i32,
                });
                hs.ep[i] = j.env_peak;
            }
        }

        let d_specs = self.dev_scratch.shared_specs.ensure(
            &engine.api,
            batch_size * std::mem::size_of::<SharedFilterJobSpecGpu>(),
        )?;
        let d_cut = self.dev_scratch.cut.ensure(&engine.api, total_frames)?;
        let d_res = self.dev_scratch.res.ensure(&engine.api, total_frames)?;
        let d_fmode = self.dev_scratch.fmode.ensure(&engine.api, total_frames)?;
        let d_ep = self
            .dev_scratch
            .ep
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;
        let d_out = self
            .dev_scratch
            .out
            .ensure(&engine.api, total_out * std::mem::size_of::<f32>())?;
        let d_raw_pk = self
            .dev_scratch
            .raw_pk
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;

        unsafe {
            let api = &engine.api;
            let hs = &self.host_scratch;
            let stream = self.stream;
            engine.htod_async(
                d_specs,
                hs.shared_specs.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<SharedFilterJobSpecGpu>(),
                stream,
                "htod(shared_specs)",
            )?;
            engine.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_frames, stream, "htod(cut)")?;
            engine.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_frames, stream, "htod(res)")?;
            engine.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames, stream, "htod(fmode)")?;
            engine.htod_async(d_ep, hs.ep.as_ptr() as *const c_void, batch_size * 4, stream, "htod(ep)")?;

            let mut arg_t8580 = engine.d_tables_8580;
            let mut arg_t6581 = engine.d_tables_6581;
            let mut arg_v1 = d_dry_v1;
            let mut arg_v2 = d_dry_v2;
            let mut arg_v3 = d_dry_v3;
            let mut arg_specs = d_specs;
            let mut arg_cut = d_cut;
            let mut arg_res = d_res;
            let mut arg_fmode = d_fmode;
            let mut arg_out = d_out;
            let mut arg_raw_pk = d_raw_pk;
            let mut arg_batch = batch_size as i32;
            let mut arg_max_frames = max_frames as i32;
            let mut arg_spf = spf as i32;
            let mut arg_n_out = cfg.n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if cfg.aa_decimation { 1i32 } else { 0i32 };
            let mut arg_dry_note_stride = n_dry_samples as i32;
            let mut arg_dry_sample_stride = 1i32;
            let mut arg_out_note_stride = cfg.n_out_samples as i32;
            let mut arg_out_sample_stride = 1i32;

            let mut params: [*mut c_void; 21] = [
                (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_v1) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_v2) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_v3) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_specs) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_raw_pk) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_batch) as *mut i32 as *mut c_void,
                (&mut arg_max_frames) as *mut i32 as *mut c_void,
                (&mut arg_spf) as *mut i32 as *mut c_void,
                (&mut arg_n_out) as *mut i32 as *mut c_void,
                (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                (&mut arg_aa) as *mut i32 as *mut c_void,
                (&mut arg_dry_note_stride) as *mut i32 as *mut c_void,
                (&mut arg_dry_sample_stride) as *mut i32 as *mut c_void,
                (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
            ];

            let block_dim = optimal_filter_block_dim(batch_size);
            let grid_dim = (batch_size as u32).div_ceil(block_dim);

            api.check(
                "cuLaunchKernel(resid_fp_shared_filter_batch)",
                (api.cu_launch_kernel)(
                    fn_shared,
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
        }
        Ok((d_out, d_ep, d_raw_pk))
    }

    pub(super) fn extract_stft_to_slot(
        &mut self,
        engine: &CudaResidEngine,
        d_samples: CUdeviceptr,
        batch_size: usize,
        n_out_samples: usize,
        sample_rate: u32,
    ) -> Result<(OwnedGpuBuf, OwnedGpuBuf, OwnedGpuBuf, usize, usize, usize), String> {
        let fn_stft = engine
            .fn_extract_stft
            .ok_or_else(|| "CUDA PTX lacks resid_fp_extract_stft_batch".to_string())?;
        let sr = sample_rate.max(8000);

        let (mask_idx, m_main, n_bins, hop, win_len, masks_buf) = {
            let mut mc = engine
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            let idx = mc.ensure_mask_index(sr, 60)?;
            let m = mc.h_masks[idx].m_main as usize;
            let nb = mc.h_masks[idx].n_bins as usize;
            let hp = mc.h_masks[idx].hop as usize;
            let wl = mc.h_masks[idx].win_len as usize;
            let on_oom = || engine.reclaim_for_pressure();
            let dm = mc.upload_if_needed(&engine.alloc, &engine.api, engine.ctx, Some(&on_oom))?;
            (idx, m, nb, hp, wl, dm)
        };
        let d_masks = masks_buf.ptr;
        let n_frames = if n_out_samples >= win_len {
            ((n_out_samples - win_len) / hop + 1).min(RESID_FEAT_MAX_FRAMES)
        } else {
            1
        };

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        self.host_scratch.mask_indices.resize(batch_size, mask_idx as i32);
        for v in &mut self.host_scratch.mask_indices[..batch_size] {
            *v = mask_idx as i32;
        }
        let d_mask_indices = self
            .dev_scratch
            .mask_indices
            .ensure(&engine.api, batch_size * std::mem::size_of::<i32>())?;

        let stft_elems = batch_size
            .checked_mul(n_frames)
            .and_then(|v| v.checked_mul(n_bins))
            .ok_or_else(|| "CUDA STFT bank size overflow".to_string())?;
        let stft_bytes = stft_elems * 8;
        let rms_bytes = batch_size * n_frames * 4;
        let stats_floats = batch_size * 2;
        let stats_bytes = stats_floats * 4;

        let reclaim = || engine.reclaim_for_pressure();
        engine.maybe_reclaim_for_pressure(stft_bytes.saturating_add(rms_bytes).saturating_add(stats_bytes));
        let stft_buf = engine
            .alloc
            .alloc_pooled_owned(self.stream, stft_bytes, Some(&reclaim))?;
        let rms_buf = engine
            .alloc
            .alloc_pooled_owned(self.stream, rms_bytes, Some(&reclaim))?;
        let stats_buf = engine
            .alloc
            .alloc_pooled_owned(self.stream, stats_bytes, Some(&reclaim))?;
        let (d_stft, d_rms, d_stats) = (stft_buf.ptr, rms_buf.ptr, stats_buf.ptr);

        self.host_scratch.out_weights.resize_pinned(&engine.api, stats_floats, 0.0);

        unsafe {
            let api = &engine.api;
            let stream = self.stream;
            engine.htod_async(
                d_mask_indices,
                self.host_scratch.mask_indices.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<i32>(),
                stream,
                "htod(stft_mask_idx)",
            )?;

            let mut arg_s = d_samples;
            let mut arg_m = d_masks;
            let mut arg_mi = d_mask_indices;
            let mut arg_ostft = d_stft;
            let mut arg_orms = d_rms;
            let mut arg_ostat = d_stats;
            let mut arg_b = batch_size as i32;
            let mut arg_no = n_out_samples as i32;
            let mut arg_st = n_out_samples as i32;
            let mut arg_mf = n_frames as i32;
            let mut arg_bs = n_bins as i32;

            let mut params: [*mut c_void; 11] = [
                (&mut arg_s) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_m) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_mi) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ostft) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_orms) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_ostat) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_b) as *mut i32 as *mut c_void,
                (&mut arg_no) as *mut i32 as *mut c_void,
                (&mut arg_st) as *mut i32 as *mut c_void,
                (&mut arg_mf) as *mut i32 as *mut c_void,
                (&mut arg_bs) as *mut i32 as *mut c_void,
            ];

            api.check(
                "cuLaunchKernel(resid_fp_extract_stft_batch)",
                (api.cu_launch_kernel)(
                    fn_stft,
                    batch_size as u32,
                    1,
                    1,
                    256,
                    1,
                    1,
                    0,
                    stream,
                    params.as_mut_ptr(),
                    std::ptr::null_mut(),
                ),
            )?;
            engine.dtoh_async(
                self.host_scratch.out_weights.as_mut_ptr() as *mut c_void,
                d_stats,
                stats_bytes,
                stream,
                "dtoh(stft_raw_stats)",
            )?;
            engine.sync_stream(stream, "sync(extract_stft)")?;
        }

        Ok((stft_buf, rms_buf, stats_buf, n_frames, n_bins, m_main))
    }

    pub(super) fn eval_drum_loss_from_device(
        &mut self,
        engine: &CudaResidEngine,
        d_samples: CUdeviceptr,
        ref_handle: &RefDrumHandle,
        drum_jobs: &[DrumLossJobGpu],
        n_out_samples: usize,
    ) -> Result<Vec<f32>, String> {
        let n_jobs = drum_jobs.len();
        if n_jobs == 0 {
            return Ok(Vec::new());
        }
        let fn_drum = engine
            .fn_eval_drum_loss
            .ok_or_else(|| "CUDA PTX lacks resid_fp_eval_drum_loss_batch".to_string())?;
        let jobs_bytes = std::mem::size_of_val(drum_jobs);
        let out_bytes = n_jobs * std::mem::size_of::<f32>();
        let d_jobs = self.dev_scratch.drum_jobs.ensure(&engine.api, jobs_bytes)?;
        let d_out = self.dev_scratch.out_losses.ensure(&engine.api, out_bytes)?;
        self.host_scratch.out_losses.resize_pinned(&engine.api, n_jobs, 0.0);

        let prof_t0 = cuda_prof_enabled().then(Instant::now);
        unsafe {
            let api = &engine.api;
            let stream = self.stream;
            engine.htod_async(d_jobs, drum_jobs.as_ptr() as *const c_void, jobs_bytes, stream, "htod(drum_jobs)")?;

            let mut arg_s = d_samples;
            let mut arg_r = ref_handle.d_refs;
            let mut arg_m = ref_handle.d_masks;
            let mut arg_j = d_jobs;
            let mut arg_o = d_out;
            let mut arg_n = n_jobs as i32;
            let mut arg_st = n_out_samples as i32;
            let mut params: [*mut c_void; 7] = [
                (&mut arg_s) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_r) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_m) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_j) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_o) as *mut CUdeviceptr as *mut c_void,
                (&mut arg_n) as *mut i32 as *mut c_void,
                (&mut arg_st) as *mut i32 as *mut c_void,
            ];

            api.check(
                "cuLaunchKernel(resid_fp_eval_drum_loss_batch)",
                (api.cu_launch_kernel)(
                    fn_drum,
                    n_jobs as u32,
                    1,
                    1,
                    256,
                    1,
                    1,
                    0,
                    stream,
                    params.as_mut_ptr(),
                    std::ptr::null_mut(),
                ),
            )?;
            engine.dtoh_async(
                self.host_scratch.out_losses.as_mut_ptr() as *mut c_void,
                d_out,
                out_bytes,
                stream,
                "dtoh(drum_losses)",
            )?;
            engine.sync_stream(stream, "sync(eval_drum_loss)")?;
            if let Some(t0) = prof_t0 {
                PROF_DRUM_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
                PROF_DRUM_CALLS.fetch_add(1, Ordering::Relaxed);
                print_cuda_prof_line();
            }
        }
        Ok(self.host_scratch.out_losses[..n_jobs].to_vec())
    }
}
