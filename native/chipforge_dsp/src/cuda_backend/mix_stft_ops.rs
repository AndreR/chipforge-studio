use super::engine::warp_sort_jobs;
use super::microbatch::{append_loss_jobs_for_candidates, reduce_note_losses_to_candidates};
use super::slot_ops::{FeatureDeviceInputs, FeatureNoteInputs};
use super::*;
use std::ffi::c_void;
use std::sync::atomic::Ordering;
use std::time::Instant;

struct MixChunkDevice<'a> {
    chunk_idx: usize,
    chunk_len: usize,
    d_mix_out: CUdeviceptr,
    d_mix_ep: CUdeviceptr,
    d_mix_raw_pk: CUdeviceptr,
    pitches: &'a [i32],
    gates: &'a [Option<f64>],
    flags: Option<&'a [u32]>,
}

impl CudaResidEngine {
    pub fn has_stft_bank_gpu(&self) -> bool {
        self.fn_extract_stft.is_some() && self.fn_mix_stft_loss.is_some()
    }

    pub fn has_analytic_filter_gpu(&self) -> bool {
        self.fn_extract_stft.is_some() && self.fn_analytic_filter_loss.is_some()
    }

    fn run_cross_sid_mix_chunks<F>(
        &self,
        inputs: &CrossSidMixInputs<'_>,
        patch_flags: Option<&[u32]>,
        cfg: FusedBatchConfig,
        max_mix_chunk: usize,
        mut on_chunk: F,
    ) -> Result<(), String>
    where
        F: FnMut(&mut CudaStreamSlot, &MixChunkDevice<'_>) -> Result<(), String>,
    {
        let n_layers = inputs.layer_jobs.len();
        let n_mixes = inputs.mixes.len();
        if n_mixes == 0 {
            return Ok(());
        }
        if n_layers == 0
            || inputs.fixed_wavs.is_empty()
            || inputs.fixed_peaks.len() < inputs.fixed_wavs.len()
            || cfg.n_out_samples == 0
            || patch_flags.is_some_and(|pf| pf.len() < n_mixes)
        {
            return Err("Invalid arguments for CUDA Cross-SID mix batch".to_string());
        }
        let fixed_len = inputs.fixed_wavs[0].len().min(cfg.n_out_samples);
        for fw in inputs.fixed_wavs {
            if fw.len().min(cfg.n_out_samples) != fixed_len {
                return Err("Inconsistent fixed_wav lengths for CUDA Cross-SID mix batch".to_string());
            }
        }
        for sp in inputs.mixes {
            if sp.layer_job_idx >= n_layers || sp.fixed_idx >= inputs.fixed_wavs.len() {
                return Err("CrossSidMixSpec index out of bounds".to_string());
            }
        }

        let fn_mix = self
            .fn_mix_layers
            .ok_or_else(|| "CUDA PTX lacks resid_fp_mix_layers_batch".to_string())?;
        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }

        let (perm_opt, inv_perm) = warp_sort_jobs(inputs.layer_jobs);
        let mut slot = self.acquire_slot()?;

        let (d_layer_wavs, d_layer_eps, d_layer_raw_pk) =
            slot.run_fused_to_device(self, inputs.layer_jobs, perm_opt.as_deref(), cfg)?;

        let n_fixed = inputs.fixed_wavs.len();
        let total_fixed = n_fixed
            .checked_mul(fixed_len.max(1))
            .ok_or_else(|| "CUDA Cross-SID fixed_wavs size overflow".to_string())?;
        let fixed_bytes = total_fixed
            .checked_mul(std::mem::size_of::<f32>())
            .ok_or_else(|| "CUDA fixed_wavs byte size overflow".to_string())?;
        let d_fixed = slot.dev_scratch.dry.ensure(&self.api, fixed_bytes)?;
        let mix_t0 = cuda_prof_enabled().then(Instant::now);
        if fixed_len > 0 {
            let dp = &mut slot.host_scratch.dry_pad;
            dp.resize_pinned(&self.api, total_fixed, 0.0);
            for (fi, fw) in inputs.fixed_wavs.iter().enumerate() {
                let off = fi * fixed_len;
                dp[off..off + fixed_len].copy_from_slice(&fw[..fixed_len]);
            }
            unsafe {
                self.htod_async(
                    d_fixed,
                    dp.as_ptr() as *const c_void,
                    total_fixed * std::mem::size_of::<f32>(),
                    slot.stream,
                    "htod(fixed_wavs)",
                )?;
            }
        }

        let max_chunk_len = n_mixes.min(max_mix_chunk.max(1));
        let mix_samples_bytes = max_chunk_len
            .checked_mul(cfg.n_out_samples)
            .and_then(|v| v.checked_mul(std::mem::size_of::<f32>()))
            .ok_or_else(|| "CUDA Cross-SID mix_out size overflow".to_string())?;
        let d_mix_out = slot.dev_scratch.mix_out.ensure(&self.api, mix_samples_bytes)?;
        let d_mix_ep = slot
            .dev_scratch
            .mix_ep
            .ensure(&self.api, max_chunk_len * std::mem::size_of::<f32>())?;
        let d_mix_raw_pk = slot
            .dev_scratch
            .mix_raw_pk
            .ensure(&self.api, max_chunk_len * std::mem::size_of::<f32>())?;
        let d_mix_specs = slot
            .dev_scratch
            .mix_specs
            .ensure(&self.api, max_chunk_len * std::mem::size_of::<MixSpecGpu>())?;

        let mut h_specs: Vec<MixSpecGpu> = Vec::with_capacity(max_chunk_len);
        let mut chunk_pitches: Vec<i32> = Vec::with_capacity(max_chunk_len);
        let mut chunk_gates: Vec<Option<f64>> = Vec::with_capacity(max_chunk_len);

        for (chunk_idx, chunk) in inputs.mixes.chunks(max_chunk_len).enumerate() {
            let c_len = chunk.len();
            let chunk_flags = patch_flags.map(|pf| {
                let off = chunk_idx * max_chunk_len;
                &pf[off..off + c_len]
            });
            h_specs.clear();
            chunk_pitches.clear();
            chunk_gates.clear();
            for sp in chunk {
                let g_k = (sp.layer_vol.clamp(1, 15) as f32) / 15.0;
                let inv_gain = 1.0f32 / (sp.fixed_gain_sum + g_k).max(1e-6);
                let mapped_layer = if perm_opt.is_some() {
                    inv_perm[sp.layer_job_idx] as u32
                } else {
                    sp.layer_job_idx as u32
                };
                h_specs.push(MixSpecGpu {
                    layer_idx: mapped_layer,
                    fixed_idx: sp.fixed_idx as u32,
                    layer_gain: g_k,
                    inv_gain,
                    fixed_peak: inputs.fixed_peaks[sp.fixed_idx],
                    fixed_raw_peak: inputs
                        .fixed_raw_peaks
                        .get(sp.fixed_idx)
                        .copied()
                        .unwrap_or(0.0),
                });
                chunk_pitches.push(sp.midi_pitch);
                chunk_gates.push(sp.gate_sec);
            }

            unsafe {
                let api = &self.api;
                let stream = slot.stream;
                self.htod_async(
                    d_mix_specs,
                    h_specs.as_ptr() as *const c_void,
                    c_len * std::mem::size_of::<MixSpecGpu>(),
                    stream,
                    "htod(mix_specs)",
                )?;

                let mut arg_layer = d_layer_wavs;
                let mut arg_lep = d_layer_eps;
                let mut arg_lraw = d_layer_raw_pk;
                let mut arg_fixed = d_fixed;
                let mut arg_specs = d_mix_specs;
                let mut arg_out = d_mix_out;
                let mut arg_oep = d_mix_ep;
                let mut arg_oraw = d_mix_raw_pk;
                let mut arg_nmix = c_len as i32;
                let mut arg_nout = cfg.n_out_samples as i32;
                let mut arg_nfix = fixed_len as i32;
                let mut arg_fstride = fixed_len as i32;

                let mut params: [*mut c_void; 12] = [
                    (&mut arg_layer) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_lep) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_lraw) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fixed) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_specs) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_oep) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_oraw) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_nmix) as *mut i32 as *mut c_void,
                    (&mut arg_nout) as *mut i32 as *mut c_void,
                    (&mut arg_nfix) as *mut i32 as *mut c_void,
                    (&mut arg_fstride) as *mut i32 as *mut c_void,
                ];

                api.check(
                    "cuLaunchKernel(resid_fp_mix_layers_batch)",
                    (api.cu_launch_kernel)(
                        fn_mix,
                        c_len as u32,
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
            }
            if let Some(t0) = mix_t0 {
                PROF_MIX_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
                PROF_MIX_CALLS.fetch_add(1, Ordering::Relaxed);
            }

            let info = MixChunkDevice {
                chunk_idx,
                chunk_len: c_len,
                d_mix_out,
                d_mix_ep,
                d_mix_raw_pk,
                pitches: &chunk_pitches,
                gates: &chunk_gates,
                flags: chunk_flags,
            };
            on_chunk(&mut slot, &info)?;
        }

        Ok(())
    }

    pub fn render_cross_sid_layer_mix_features(
        &self,
        inputs: &CrossSidMixInputs<'_>,
        patch_flags: Option<&[u32]>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<AudioFeatures>, String> {
        let mut out_feats = Vec::with_capacity(inputs.mixes.len());
        const MAX_MIX_CHUNK: usize = 2048;
        self.run_cross_sid_mix_chunks(inputs, patch_flags, cfg, MAX_MIX_CHUNK, |slot, ch| {
            let chunk_feats = slot.extract_features_from_device(
                self,
                &FeatureDeviceInputs {
                    d_samples: ch.d_mix_out,
                    d_ep: ch.d_mix_ep,
                    d_raw_peaks: ch.d_mix_raw_pk,
                    env_peak_scalar: 0.0,
                    batch_size: ch.chunk_len,
                    n_out_samples: cfg.n_out_samples,
                },
                FeatureNoteInputs {
                    midi_pitches: ch.pitches,
                    gate_secs: ch.gates,
                    patch_flags: ch.flags,
                },
                cfg.sample_rate,
            )?;
            out_feats.extend(chunk_feats);
            Ok(())
        })?;
        Ok(out_feats)
    }

    pub fn render_cross_sid_layer_mix_losses(
        &self,
        inputs: &CrossSidMixInputs<'_>,
        loss_in: &MelodicLossInputs<'_>,
        cfg: FusedBatchConfig,
    ) -> Result<Vec<f32>, String> {
        let n_mixes = inputs.mixes.len();
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        if n_cands == 0 || n_mixes == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0 || n_mixes != n_cands * n_samples {
            return Err("Invalid arguments for GPU-native Cross-SID mix losses".to_string());
        }

        let mix_bytes_per_job = cfg
            .n_out_samples
            .max(1)
            .saturating_mul(std::mem::size_of::<f32>())
            .saturating_add(RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>());
        let mix_chunk_cap =
            (self.dynamic_scratch_budget_bytes() / mix_bytes_per_job.max(1)).clamp(1, 16384);
        let cands_per_chunk = (mix_chunk_cap / n_samples).max(1);
        let max_mix_chunk = cands_per_chunk * n_samples;

        let mut out_cand_losses = Vec::with_capacity(n_cands);
        self.run_cross_sid_mix_chunks(
            inputs,
            loss_in.patch_flags,
            cfg,
            max_mix_chunk,
            |slot, ch| {
                let cand_start = ch.chunk_idx * cands_per_chunk;
                let chunk_cands = ch.chunk_len / n_samples;
                let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
                    self,
                    &FeatureDeviceInputs {
                        d_samples: ch.d_mix_out,
                        d_ep: ch.d_mix_ep,
                        d_raw_peaks: ch.d_mix_raw_pk,
                        env_peak_scalar: 0.0,
                        batch_size: ch.chunk_len,
                        n_out_samples: cfg.n_out_samples,
                    },
                    FeatureNoteInputs {
                        midi_pitches: ch.pitches,
                        gate_secs: ch.gates,
                        patch_flags: ch.flags,
                    },
                    cfg.sample_rate,
                )?;
                slot.host_scratch.loss_jobs.clear();
                append_loss_jobs_for_candidates(
                    &loss_in.ref_handle.ref_feats,
                    &loss_in.genomes[cand_start..cand_start + chunk_cands],
                    loss_in.sample_dyns,
                    loss_in.loss_cfg,
                    None,
                    &mut slot.host_scratch.loss_jobs,
                );
                let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);
                let res = slot.eval_loss_from_device(
                    self,
                    d_cand_feats,
                    loss_in.ref_handle.d_ptr,
                    None,
                    &loss_jobs,
                );
                slot.host_scratch.loss_jobs = loss_jobs;
                res?;
                out_cand_losses.extend(reduce_note_losses_to_candidates(
                    &slot.host_scratch.out_losses,
                    &slot.host_scratch.out_weights,
                    Some(&slot.host_scratch.out_fine_am),
                    chunk_cands,
                    n_samples,
                ));
                Ok(())
            },
        )?;
        Ok(out_cand_losses)
    }

    pub fn extract_stft_bank_from_vram(
        &self,
        dry_wavs: &VramDryBuffer,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
    ) -> Result<VramStftBank, String> {
        let batch_size = dry_wavs.count;
        if batch_size == 0 || n_out_samples == 0 {
            return Err("Cannot extract STFT bank from empty VramDryBuffer".to_string());
        }
        let sr = dry_wavs.sample_rate.max(8000);
        let mut slot = self.acquire_slot()?;

        let (d_wav_src, has_extfilt) = if dry_wavs.aa_decimation {
            let max_frames = n_frames.max(1);
            let spf = samples_per_frame.max(1);
            let total_frames = batch_size
                .checked_mul(max_frames)
                .ok_or_else(|| "CUDA STFT bypass frame count overflow".to_string())?;
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA STFT bypass output size overflow".to_string())?;
            {
                let hs = &mut slot.host_scratch;
                hs.dry_indices.clear();
                hs.dry_indices.extend(0..batch_size as i32);
                hs.cut.resize_pinned_filled(&self.api, total_frames, 0xFF);
                hs.res.resize_pinned_filled(&self.api, total_frames, 0);
                hs.fmode.resize_pinned_filled(&self.api, total_frames, 0x90);
                hs.flags.resize_pinned_filled(&self.api, batch_size, 0);
            }
            let d_dry_indices = slot
                .dev_scratch
                .dry_indices
                .ensure(&self.api, batch_size * std::mem::size_of::<i32>())?;
            let d_cut = slot.dev_scratch.cut.ensure(&self.api, total_frames)?;
            let d_res = slot.dev_scratch.res.ensure(&self.api, total_frames)?;
            let d_fmode = slot.dev_scratch.fmode.ensure(&self.api, total_frames)?;
            let d_flags = slot.dev_scratch.flags.ensure(&self.api, batch_size)?;
            let d_out = slot
                .dev_scratch
                .out
                .ensure(&self.api, total_out * std::mem::size_of::<f32>())?;

            unsafe {
                let api = &self.api;
                let hs = &slot.host_scratch;
                let stream = slot.stream;
                api.check("cuCtxSetCurrent", (api.cu_ctx_set_current)(self.ctx))?;
                self.htod_async(
                    d_dry_indices,
                    hs.dry_indices.as_ptr() as *const c_void,
                    batch_size * std::mem::size_of::<i32>(),
                    stream,
                    "htod(dry_idx)",
                )?;
                self.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_frames, stream, "htod(cut)")?;
                self.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_frames, stream, "htod(res)")?;
                self.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames, stream, "htod(fmode)")?;
                self.htod_async(d_flags, hs.flags.as_ptr() as *const c_void, batch_size, stream, "htod(flags)")?;

                let mut arg_t8580 = self.d_tables_8580;
                let mut arg_t6581 = self.d_tables_6581;
                let mut arg_dry = dry_wavs.d_dry;
                let mut arg_dry_idx = d_dry_indices;
                let mut arg_cut = d_cut;
                let mut arg_res = d_res;
                let mut arg_fmode = d_fmode;
                let mut arg_flags = d_flags;
                let mut arg_nnf: CUdeviceptr = 0;
                let mut arg_out = d_out;
                let mut arg_raw_pk: CUdeviceptr = 0;
                let mut arg_b = batch_size as i32;
                let mut arg_mf = max_frames as i32;
                let mut arg_spf = spf as i32;
                let mut arg_no = n_out_samples as i32;
                let mut arg_sr = sr;
                let mut arg_aa = 1i32;
                let mut arg_dns = dry_wavs.n_dry_samples as i32;
                let mut arg_dss = 1i32;
                let mut arg_ons = n_out_samples as i32;
                let mut arg_oss = 1i32;

                let mut params: [*mut c_void; 21] = [
                    (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry_idx) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_nnf) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_raw_pk) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_b) as *mut i32 as *mut c_void,
                    (&mut arg_mf) as *mut i32 as *mut c_void,
                    (&mut arg_spf) as *mut i32 as *mut c_void,
                    (&mut arg_no) as *mut i32 as *mut c_void,
                    (&mut arg_sr) as *mut u32 as *mut c_void,
                    (&mut arg_aa) as *mut i32 as *mut c_void,
                    (&mut arg_dns) as *mut i32 as *mut c_void,
                    (&mut arg_dss) as *mut i32 as *mut c_void,
                    (&mut arg_ons) as *mut i32 as *mut c_void,
                    (&mut arg_oss) as *mut i32 as *mut c_void,
                ];

                let block_dim = optimal_filter_block_dim(batch_size);
                let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;
                api.check(
                    "cuLaunchKernel(resid_fp_apply_filter_8580_bypass)",
                    (api.cu_launch_kernel)(
                        self.fn_apply_filter_8580,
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
            (d_out, true)
        } else {
            (dry_wavs.d_dry, false)
        };

        let (stft_buf, rms_buf, stats_buf, stft_frames, n_bins, m_main) =
            slot.extract_stft_to_slot(self, d_wav_src, batch_size, n_out_samples, sr)?;
        let raw_stats = slot.host_scratch.out_weights[..batch_size * 2].to_vec();

        Ok(VramStftBank {
            d_stft: stft_buf.ptr,
            d_rms_env: rms_buf.ptr,
            d_raw_stats: stats_buf.ptr,
            count: batch_size,
            n_frames: stft_frames,
            n_bins,
            m_main,
            sample_rate: sr,
            n_out_samples,
            has_extfilt,
            env_peaks: dry_wavs.env_peaks.clone(),
            raw_stats,
            raw_peaks: vec![0.0f32; batch_size],
            _stft_buf: stft_buf,
            _rms_buf: rms_buf,
            _stats_buf: stats_buf,
        })
    }

    pub fn render_jobs_to_stft_bank(
        &self,
        jobs: &[GpuNoteJob],
        cfg: FusedBatchConfig,
    ) -> Result<VramStftBank, String> {
        let batch_size = jobs.len();
        if batch_size == 0 || cfg.n_out_samples == 0 {
            return Err("Cannot render empty jobs to STFT bank".to_string());
        }
        let sr = cfg.sample_rate.max(8000);
        let mut slot = self.acquire_slot()?;

        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(self, jobs, None, cfg)?;
        slot.host_scratch.ep.resize_pinned(&self.api, batch_size, 0.0);
        slot.host_scratch.raw_pk.resize_pinned(&self.api, batch_size, 0.0);
        unsafe {
            self.dtoh_async(
                slot.host_scratch.ep.as_mut_ptr() as *mut c_void,
                d_ep,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "dtoh(stft_ep)",
            )?;
            self.dtoh_async(
                slot.host_scratch.raw_pk.as_mut_ptr() as *mut c_void,
                d_raw_pk,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "dtoh(stft_raw_pk)",
            )?;
        }

        let stft_b_t0 = cuda_prof_enabled().then(Instant::now);
        let (stft_buf, rms_buf, stats_buf, stft_frames, n_bins, m_main) =
            slot.extract_stft_to_slot(self, d_out, batch_size, cfg.n_out_samples, sr)?;
        if let Some(t0) = stft_b_t0 {
            PROF_STFT_BANK_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_STFT_BANK_CALLS.fetch_add(1, Ordering::Relaxed);
        }
        let env_peaks = slot.host_scratch.ep[..batch_size].to_vec();
        let raw_peaks = slot.host_scratch.raw_pk[..batch_size].to_vec();
        let raw_stats = slot.host_scratch.out_weights[..batch_size * 2].to_vec();

        Ok(VramStftBank {
            d_stft: stft_buf.ptr,
            d_rms_env: rms_buf.ptr,
            d_raw_stats: stats_buf.ptr,
            count: batch_size,
            n_frames: stft_frames,
            n_bins,
            m_main,
            sample_rate: sr,
            n_out_samples: cfg.n_out_samples,
            has_extfilt: true,
            env_peaks,
            raw_stats,
            raw_peaks,
            _stft_buf: stft_buf,
            _rms_buf: rms_buf,
            _stats_buf: stats_buf,
        })
    }

    pub fn render_fixed_wavs_to_stft_bank(
        &self,
        fixed_wavs: &[&[f32]],
        fixed_peaks: &[f32],
        fixed_raw_peaks: &[f32],
        n_out_samples: usize,
        sample_rate: u32,
    ) -> Result<VramStftBank, String> {
        let batch_size = fixed_wavs.len();
        if batch_size == 0 || fixed_peaks.len() < batch_size || n_out_samples == 0 {
            return Err("Invalid fixed_wavs for STFT bank".to_string());
        }
        let sr = sample_rate.max(8000);
        let mut slot = self.acquire_slot()?;

        let total = batch_size
            .checked_mul(n_out_samples)
            .ok_or_else(|| "CUDA fixed STFT buffer size overflow".to_string())?;
        {
            let dp = &mut slot.host_scratch.dry_pad;
            dp.resize_pinned_filled(&self.api, total, 0.0);
            for (i, fw) in fixed_wavs.iter().enumerate() {
                let off = i * n_out_samples;
                let cn = fw.len().min(n_out_samples);
                dp[off..off + cn].copy_from_slice(&fw[..cn]);
            }
        }
        let d_wavs = slot
            .dev_scratch
            .dry
            .ensure(&self.api, total * std::mem::size_of::<f32>())?;
        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
            self.htod_async(
                d_wavs,
                slot.host_scratch.dry_pad.as_ptr() as *const c_void,
                total * std::mem::size_of::<f32>(),
                slot.stream,
                "htod(fixed_stft_src)",
            )?;
        }
        let stft_b_t0 = cuda_prof_enabled().then(Instant::now);
        let (stft_buf, rms_buf, stats_buf, stft_frames, n_bins, m_main) =
            slot.extract_stft_to_slot(self, d_wavs, batch_size, n_out_samples, sr)?;
        if let Some(t0) = stft_b_t0 {
            PROF_STFT_BANK_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_STFT_BANK_CALLS.fetch_add(1, Ordering::Relaxed);
        }
        let raw_stats = slot.host_scratch.out_weights[..batch_size * 2].to_vec();
        let raw_peaks: Vec<f32> = (0..batch_size)
            .map(|i| fixed_raw_peaks.get(i).copied().unwrap_or(0.0))
            .collect();

        Ok(VramStftBank {
            d_stft: stft_buf.ptr,
            d_rms_env: rms_buf.ptr,
            d_raw_stats: stats_buf.ptr,
            count: batch_size,
            n_frames: stft_frames,
            n_bins,
            m_main,
            sample_rate: sr,
            n_out_samples,
            has_extfilt: true,
            env_peaks: fixed_peaks[..batch_size].to_vec(),
            raw_stats,
            raw_peaks,
            _stft_buf: stft_buf,
            _rms_buf: rms_buf,
            _stats_buf: stats_buf,
        })
    }

    pub fn eval_stft_mix_losses_batch(
        &self,
        lib_bank: &VramStftBank,
        fixed_bank: &VramStftBank,
        mixes: &[CrossSidMixSpec],
        loss_in: &MelodicLossInputs<'_>,
    ) -> Result<Vec<f32>, String> {
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        let n_mixes = mixes.len();
        if n_cands == 0 || n_mixes == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0
            || n_mixes != n_cands * n_samples
            || lib_bank.n_frames != fixed_bank.n_frames
            || lib_bank.n_bins != fixed_bank.n_bins
            || lib_bank.sample_rate != fixed_bank.sample_rate
        {
            return Err(
                "Invalid arguments or mismatched STFT banks for eval_stft_mix_losses_batch"
                    .to_string(),
            );
        }
        for sp in mixes {
            if sp.layer_job_idx >= lib_bank.count || sp.fixed_idx >= fixed_bank.count {
                return Err("CrossSidMixSpec index out of STFT bank bounds".to_string());
            }
        }

        let fn_mix_stft = self
            .fn_mix_stft_loss
            .ok_or_else(|| "CUDA PTX lacks resid_fp_mix_stft_loss_batch".to_string())?;
        let sr = lib_bank.sample_rate;
        let mut slot = self.acquire_slot()?;

        let mut specs = std::mem::take(&mut slot.host_scratch.stft_specs);
        specs.clear();
        specs.reserve(n_mixes);
        let fast_f1 = loss_in.loss_cfg.fast_f1_loss;
        let flags = if fast_f1 { 0x01u8 } else { 0u8 };
        let ms = loss_in.loss_cfg.multispeed.max(1);

        let masks_buf = {
            let mut mc = self
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            for c in 0..n_cands {
                let g = &loss_in.genomes[c];
                for s in 0..n_samples {
                    let sp = &mixes[c * n_samples + s];
                    let g_k = (sp.layer_vol.clamp(1, 15) as f32) / 15.0;
                    let inv_gain = 1.0f32 / (sp.fixed_gain_sum + g_k).max(1e-6);
                    let mask_idx = mc.ensure_mask_index(sr, sp.midi_pitch)? as u32;
                    let vib_penalty = if fast_f1 {
                        0.0
                    } else {
                        analytic_mix_vib_penalty(
                            &loss_in.ref_handle.ref_feats[s],
                            g,
                            ms,
                            sp.gate_sec,
                        )
                    };
                    let static_pitch_loss = (compute_genome_pitch_penalty(
                        &loss_in.ref_handle.ref_feats[s],
                        g,
                    ) + compute_sustained_decay_extrapolation_penalty(
                        &loss_in.ref_handle.ref_feats[s],
                        g,
                    )) as f32
                        + vib_penalty;
                    let vel_dyn = loss_in.sample_dyns.get(s).copied().unwrap_or(1.0);
                    let fix_raw =
                        fixed_bank.raw_peaks.get(sp.fixed_idx).copied().unwrap_or(0.0) * inv_gain;
                    let lib_raw_val = lib_bank.raw_peaks.get(sp.layer_job_idx).copied().unwrap_or(0.0);
                    let lib_raw = if lib_raw_val > 1.0 {
                        lib_raw_val * g_k * inv_gain
                    } else {
                        0.0
                    };
                    let pre_norm_raw_peak = fix_raw.max(lib_raw);
                    specs.push(MixStftSpecGpu {
                        lib_idx: sp.layer_job_idx as u32,
                        fixed_idx: sp.fixed_idx as u32,
                        ref_idx: s as u32,
                        mask_idx,
                        layer_gain: g_k,
                        inv_gain,
                        fixed_peak: fixed_bank.env_peaks[sp.fixed_idx],
                        layer_peak: lib_bank.env_peaks[sp.layer_job_idx],
                        vel_dyn,
                        brightness: loss_in.loss_cfg.brightness,
                        static_pitch_loss,
                        gate_sec: sp.gate_sec.map_or(-1.0f32, |v| v as f32),
                        pre_norm_raw_peak,
                        genome_ad: g.ad,
                        genome_gatetimer: g.gatetimer,
                        multispeed: ms,
                        flags,
                    });
                }
            }
            let on_oom = || self.reclaim_for_pressure();
            mc.upload_if_needed(&self.alloc, &self.api, self.ctx, Some(&on_oom))?
        };
        let d_masks = masks_buf.ptr;

        let specs_bytes = n_mixes
            .checked_mul(std::mem::size_of::<MixStftSpecGpu>())
            .ok_or_else(|| "CUDA stft_specs byte size overflow".to_string())?;
        let f32_bytes = n_mixes
            .checked_mul(std::mem::size_of::<f32>())
            .ok_or_else(|| "CUDA stft output byte size overflow".to_string())?;
        let d_specs = slot.dev_scratch.stft_specs.ensure(&self.api, specs_bytes)?;
        let d_out_losses = slot.dev_scratch.out_losses.ensure(&self.api, f32_bytes)?;
        let d_out_weights = slot.dev_scratch.out_weights.ensure(&self.api, f32_bytes)?;
        slot.host_scratch.out_losses.resize_pinned(&self.api, n_mixes, 0.0);
        slot.host_scratch.out_weights.resize_pinned(&self.api, n_mixes, 0.0);

        let prof_t0 = cuda_prof_enabled().then(Instant::now);
        let res = unsafe {
            let api = &self.api;
            let stream = slot.stream;
            api.check("cuCtxSetCurrent", (api.cu_ctx_set_current)(self.ctx))
                .and_then(|_| {
                    self.htod_async(
                        d_specs,
                        specs.as_ptr() as *const c_void,
                        specs_bytes,
                        stream,
                        "htod(stft_specs)",
                    )
                })
                .and_then(|_| {
                    let mut arg_ls = lib_bank.d_stft;
                    let mut arg_lr = lib_bank.d_raw_stats;
                    let mut arg_fs = fixed_bank.d_stft;
                    let mut arg_fr = fixed_bank.d_raw_stats;
                    let mut arg_ref = loss_in.ref_handle.d_ptr;
                    let mut arg_masks = d_masks;
                    let mut arg_specs = d_specs;
                    let mut arg_ol = d_out_losses;
                    let mut arg_ow = d_out_weights;
                    let mut arg_n = n_mixes as i32;
                    let mut arg_mf = lib_bank.n_frames as i32;
                    let mut arg_bs = lib_bank.n_bins as i32;
                    let mut params: [*mut c_void; 12] = [
                        (&mut arg_ls) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_lr) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_fs) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_fr) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ref) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_masks) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_specs) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ol) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ow) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_n) as *mut i32 as *mut c_void,
                        (&mut arg_mf) as *mut i32 as *mut c_void,
                        (&mut arg_bs) as *mut i32 as *mut c_void,
                    ];
                    api.check(
                        "cuLaunchKernel(resid_fp_mix_stft_loss_batch)",
                        (api.cu_launch_kernel)(
                            fn_mix_stft,
                            n_mixes as u32,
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
                    )
                })
                .and_then(|_| {
                    self.dtoh_async(
                        slot.host_scratch.out_losses.as_mut_ptr() as *mut c_void,
                        d_out_losses,
                        f32_bytes,
                        stream,
                        "dtoh(stft_losses)",
                    )
                })
                .and_then(|_| {
                    self.dtoh_async(
                        slot.host_scratch.out_weights.as_mut_ptr() as *mut c_void,
                        d_out_weights,
                        f32_bytes,
                        stream,
                        "dtoh(stft_weights)",
                    )
                })
                .and_then(|_| self.sync_stream(stream, "sync(eval_stft_mix_losses)"))
        };
        if let Some(t0) = prof_t0 {
            PROF_STFT_MIX_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_STFT_MIX_CALLS.fetch_add(1, Ordering::Relaxed);
            print_cuda_prof_line();
        }
        slot.host_scratch.stft_specs = specs;
        res?;

        Ok(reduce_note_losses_to_candidates(
            &slot.host_scratch.out_losses,
            &slot.host_scratch.out_weights,
            None,
            n_cands,
            n_samples,
        ))
    }

    pub fn eval_analytic_8580_filter_grid_losses(
        &self,
        inputs: &AnalyticFilterGridInputs<'_>,
        loss_in: &MelodicLossInputs<'_>,
    ) -> Result<Vec<f32>, String> {
        let n_jobs = inputs.filter_frames.len();
        let n_samples = loss_in.ref_handle.len();
        let n_cands = loss_in.genomes.len();
        if n_cands == 0 || n_jobs == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0
            || n_jobs != n_cands * n_samples
            || inputs.dry_indices.len() != n_jobs
            || inputs.midi_pitches.is_empty()
        {
            return Err("Invalid arguments for eval_analytic_8580_filter_grid_losses".to_string());
        }
        for &di in inputs.dry_indices {
            if di < 0 || (di as usize) >= inputs.dry_bank.count {
                return Err("dry_idx out of VramStftBank bounds".to_string());
            }
        }

        let fn_analytic = self
            .fn_analytic_filter_loss
            .ok_or_else(|| "CUDA PTX lacks resid_fp_analytic_filter_loss_batch".to_string())?;
        let sr = inputs.dry_bank.sample_rate;
        let max_filt_frames = inputs.n_frames.max(1);
        let total_filt_frames = n_jobs
            .checked_mul(max_filt_frames)
            .ok_or_else(|| "CUDA analytic filter frame count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;

        {
            let hs = &mut slot.host_scratch;
            hs.cut.resize_pinned(&self.api, total_filt_frames, 0xFF);
            hs.res.resize_pinned(&self.api, total_filt_frames, 0);
            hs.fmode.resize_pinned(&self.api, total_filt_frames, 0x90);
            for (i, (cut, res, fmode, voice_filtered)) in inputs.filter_frames.iter().enumerate() {
                let base = i * max_filt_frames;
                let end = base + max_filt_frames;
                pack_slice_padded(&mut hs.cut[base..end], cut, 0xFF);
                pack_slice_padded(&mut hs.res[base..end], res, 0);
                pack_slice_padded(&mut hs.fmode[base..end], fmode, 0x90);
                if !*voice_filtered {
                    for m in &mut hs.fmode[base..end] {
                        *m &= 0x7F;
                    }
                }
            }
        }

        let mut jobs = std::mem::take(&mut slot.host_scratch.analytic_jobs);
        jobs.clear();
        jobs.reserve(n_jobs);
        let fast_f1 = loss_in.loss_cfg.fast_f1_loss;
        let mut flags = if fast_f1 { 0x01u8 } else { 0u8 };
        if !inputs.dry_bank.has_extfilt {
            flags |= 0x02u8;
        }
        if inputs.peak_norm {
            flags |= 0x04u8;
        }
        let ms = loss_in.loss_cfg.multispeed.max(1);

        let masks_buf = {
            let mut mc = self
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            for c in 0..n_cands {
                let g = &loss_in.genomes[c];
                for s in 0..n_samples {
                    let ji = c * n_samples + s;
                    let dry_idx = inputs.dry_indices[ji] as u32;
                    let pitch = inputs
                        .midi_pitches
                        .get(ji)
                        .copied()
                        .unwrap_or(inputs.midi_pitches[0]);
                    let gate_s = inputs.gate_secs.get(ji).copied().flatten();
                    let mask_idx = mc.ensure_mask_index(sr, pitch)? as u32;
                    let vib_penalty = if fast_f1 {
                        0.0
                    } else {
                        analytic_mix_vib_penalty(
                            &loss_in.ref_handle.ref_feats[s],
                            g,
                            ms,
                            gate_s,
                        )
                    };
                    let static_pitch_loss = (compute_genome_pitch_penalty(
                        &loss_in.ref_handle.ref_feats[s],
                        g,
                    ) + compute_sustained_decay_extrapolation_penalty(
                        &loss_in.ref_handle.ref_feats[s],
                        g,
                    )) as f32
                        + vib_penalty;
                    let vel_dyn = loss_in.sample_dyns.get(s).copied().unwrap_or(1.0);
                    let nf_j = inputs.filter_frames[ji].0.len().clamp(1, max_filt_frames) as i32;
                    jobs.push(AnalyticFilterJobGpu {
                        dry_idx,
                        filt_idx: ji as u32,
                        ref_idx: s as u32,
                        mask_idx,
                        vel_dyn,
                        brightness: loss_in.loss_cfg.brightness,
                        static_pitch_loss,
                        gate_sec: gate_s.map_or(-1.0f32, |v| v as f32),
                        env_peak: inputs.dry_bank.env_peaks[dry_idx as usize],
                        genome_ad: g.ad,
                        genome_gatetimer: g.gatetimer,
                        multispeed: ms,
                        flags,
                        n_filt_frames: nf_j,
                    });
                }
            }
            let on_oom = || self.reclaim_for_pressure();
            mc.upload_if_needed(&self.alloc, &self.api, self.ctx, Some(&on_oom))?
        };
        let d_masks = masks_buf.ptr;

        let d_cut = slot.dev_scratch.cut.ensure(&self.api, total_filt_frames)?;
        let d_res = slot.dev_scratch.res.ensure(&self.api, total_filt_frames)?;
        let d_fmode = slot.dev_scratch.fmode.ensure(&self.api, total_filt_frames)?;
        let jobs_bytes = n_jobs
            .checked_mul(std::mem::size_of::<AnalyticFilterJobGpu>())
            .ok_or_else(|| "CUDA analytic_jobs byte size overflow".to_string())?;
        let f32_bytes = n_jobs
            .checked_mul(std::mem::size_of::<f32>())
            .ok_or_else(|| "CUDA analytic output byte size overflow".to_string())?;
        let d_jobs = slot.dev_scratch.analytic_jobs.ensure(&self.api, jobs_bytes)?;
        let d_out_losses = slot.dev_scratch.out_losses.ensure(&self.api, f32_bytes)?;
        let d_out_weights = slot.dev_scratch.out_weights.ensure(&self.api, f32_bytes)?;
        slot.host_scratch.out_losses.resize_pinned(&self.api, n_jobs, 0.0);
        slot.host_scratch.out_weights.resize_pinned(&self.api, n_jobs, 0.0);

        let prof_t0 = cuda_prof_enabled().then(Instant::now);
        let res = unsafe {
            let api = &self.api;
            let hs = &slot.host_scratch;
            let stream = slot.stream;
            api.check("cuCtxSetCurrent", (api.cu_ctx_set_current)(self.ctx))
                .and_then(|_| self.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_filt_frames, stream, "htod(cut)"))
                .and_then(|_| self.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_filt_frames, stream, "htod(res)"))
                .and_then(|_| self.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_filt_frames, stream, "htod(fmode)"))
                .and_then(|_| self.htod_async(d_jobs, jobs.as_ptr() as *const c_void, jobs_bytes, stream, "htod(analytic_jobs)"))
                .and_then(|_| {
                    let mut arg_ds = inputs.dry_bank.d_stft;
                    let mut arg_dr = inputs.dry_bank.d_raw_stats;
                    let mut arg_cut = d_cut;
                    let mut arg_res = d_res;
                    let mut arg_fmode = d_fmode;
                    let mut arg_ref = loss_in.ref_handle.d_ptr;
                    let mut arg_masks = d_masks;
                    let mut arg_jobs = d_jobs;
                    let mut arg_ol = d_out_losses;
                    let mut arg_ow = d_out_weights;
                    let mut arg_nj = n_jobs as i32;
                    let mut arg_mf = inputs.dry_bank.n_frames as i32;
                    let mut arg_bs = inputs.dry_bank.n_bins as i32;
                    let mut arg_ffs = max_filt_frames as i32;
                    let mut params: [*mut c_void; 14] = [
                        (&mut arg_ds) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_dr) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ref) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_masks) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_jobs) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ol) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_ow) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_nj) as *mut i32 as *mut c_void,
                        (&mut arg_mf) as *mut i32 as *mut c_void,
                        (&mut arg_bs) as *mut i32 as *mut c_void,
                        (&mut arg_ffs) as *mut i32 as *mut c_void,
                    ];
                    api.check(
                        "cuLaunchKernel(resid_fp_analytic_filter_loss_batch)",
                        (api.cu_launch_kernel)(
                            fn_analytic,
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
                    )
                })
                .and_then(|_| self.dtoh_async(slot.host_scratch.out_losses.as_mut_ptr() as *mut c_void, d_out_losses, f32_bytes, stream, "dtoh(an_losses)"))
                .and_then(|_| self.dtoh_async(slot.host_scratch.out_weights.as_mut_ptr() as *mut c_void, d_out_weights, f32_bytes, stream, "dtoh(an_weights)"))
                .and_then(|_| self.sync_stream(stream, "sync(eval_analytic)"))
        };
        if let Some(t0) = prof_t0 {
            PROF_ANALYTIC_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_ANALYTIC_CALLS.fetch_add(1, Ordering::Relaxed);
            print_cuda_prof_line();
        }
        slot.host_scratch.analytic_jobs = jobs;
        res?;

        Ok(reduce_note_losses_to_candidates(
            &slot.host_scratch.out_losses,
            &slot.host_scratch.out_weights,
            None,
            n_cands,
            n_samples,
        ))
    }
}
