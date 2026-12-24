use super::microbatch::{
    append_loss_jobs_for_candidates, fnv1a_ref_feats, reduce_note_losses_to_candidates,
    MicroBatchState,
};
use super::*;
use std::ffi::c_void;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};

static CUDA_PROF_ENABLED: OnceLock<bool> = OnceLock::new();
static PROF_SYNTH_US: AtomicU64 = AtomicU64::new(0);
static PROF_SYNTH_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_FEAT_US: AtomicU64 = AtomicU64::new(0);
static PROF_FEAT_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_LOSS_US: AtomicU64 = AtomicU64::new(0);
static PROF_LOSS_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_STFT_MIX_US: AtomicU64 = AtomicU64::new(0);
static PROF_STFT_MIX_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_ANALYTIC_US: AtomicU64 = AtomicU64::new(0);
static PROF_ANALYTIC_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_DRUM_US: AtomicU64 = AtomicU64::new(0);
static PROF_DRUM_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_HOST_PACK_US: AtomicU64 = AtomicU64::new(0);
static PROF_HOST_PACK_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_MIX_US: AtomicU64 = AtomicU64::new(0);
static PROF_MIX_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_STFT_BANK_US: AtomicU64 = AtomicU64::new(0);
static PROF_STFT_BANK_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_SLOT_WAIT_US: AtomicU64 = AtomicU64::new(0);
static PROF_SLOT_WAIT_CALLS: AtomicU64 = AtomicU64::new(0);
static PROF_SLOT_HELD_US: AtomicU64 = AtomicU64::new(0);
static PROF_MAX_CONC_SLOTS: AtomicU64 = AtomicU64::new(0);
static PROF_CONC_SUM: AtomicU64 = AtomicU64::new(0);
static PROF_CONC_SAMPLES: AtomicU64 = AtomicU64::new(0);

#[inline]
fn print_cuda_prof_line() {
    let cs = PROF_CONC_SAMPLES.load(Ordering::Relaxed);
    let avg_conc = if cs > 0 {
        PROF_CONC_SUM.load(Ordering::Relaxed) as f64 / cs as f64
    } else {
        0.0
    };
    eprintln!(
        "[CUDA_PROF] synth({}):{:.1}ms feat({}):{:.1}ms loss({}):{:.1}ms stft_mix({}):{:.1}ms analytic({}):{:.1}ms drum({}):{:.1}ms | pack({}):{:.1}ms mix({}):{:.1}ms stft_bank({}):{:.1}ms slot_wait({}):{:.1}ms slot_held:{:.1}ms conc(avg={:.2},max={})",
        PROF_SYNTH_CALLS.load(Ordering::Relaxed),
        PROF_SYNTH_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_FEAT_CALLS.load(Ordering::Relaxed),
        PROF_FEAT_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_LOSS_CALLS.load(Ordering::Relaxed),
        PROF_LOSS_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_STFT_MIX_CALLS.load(Ordering::Relaxed),
        PROF_STFT_MIX_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_ANALYTIC_CALLS.load(Ordering::Relaxed),
        PROF_ANALYTIC_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_DRUM_CALLS.load(Ordering::Relaxed),
        PROF_DRUM_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_HOST_PACK_CALLS.load(Ordering::Relaxed),
        PROF_HOST_PACK_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_MIX_CALLS.load(Ordering::Relaxed),
        PROF_MIX_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_STFT_BANK_CALLS.load(Ordering::Relaxed),
        PROF_STFT_BANK_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_SLOT_WAIT_CALLS.load(Ordering::Relaxed),
        PROF_SLOT_WAIT_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_SLOT_HELD_US.load(Ordering::Relaxed) as f64 / 1e3,
        avg_conc,
        PROF_MAX_CONC_SLOTS.load(Ordering::Relaxed),
    );
}

#[inline]
fn cuda_prof_enabled() -> bool {
    *CUDA_PROF_ENABLED.get_or_init(|| {
        std::env::var("CHIPFORGE_CUDA_PROF")
            .ok()
            .is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("true"))
    })
}

impl CudaStreamSlot {
    #[allow(clippy::too_many_arguments)]
    pub(super) fn run_fused_to_device(
        &mut self,
        engine: &CudaResidEngine,
        jobs: &[GpuNoteJob],
        order: Option<&[usize]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<(CUdeviceptr, CUdeviceptr, CUdeviceptr), String> {
        let batch_size = jobs.len();
        let max_frames = n_frames.max(1);
        let spf = samples_per_frame.max(1);
        let sr = sample_rate.max(8000);

        unsafe {
            engine
                .api
                .check("cuCtxSetCurrent", (engine.api.cu_ctx_set_current)(engine.ctx))?;
        }

        let total_frames = batch_size
            .checked_mul(max_frames)
            .ok_or_else(|| "CUDA batch frame count overflow".to_string())?;
        let total_out = batch_size
            .checked_mul(n_out_samples)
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
            hs.rm.resize_pinned(&engine.api, batch_size, 1.0);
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
                if is_6581 {
                    fl |= RESID_FLAG_IS_6581;
                }
                if job.trim_test_f0 {
                    fl |= RESID_FLAG_TRIM_TEST_F0;
                }
                if peak_norm {
                    fl |= RESID_FLAG_PEAK_NORM;
                }
                hs.flags[i] = fl;
                hs.rm[i] = job.ring_mod_ratio;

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
        let d_rm = self
            .dev_scratch
            .rm
            .ensure(&engine.api, batch_size * std::mem::size_of::<f32>())?;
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
            engine.htod_async(d_rm, hs.rm.as_ptr() as *const c_void, batch_size * 4, stream, "htod(rm)")?;
            engine.htod_async(d_n_frames, hs.n_frames.as_ptr() as *const c_void, batch_size * 4, stream, "htod(n_frames)")?;

            let block_dim = optimal_fused_block_dim(batch_size);
            let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;
            let (kernel_fn, shared_mem_bytes) = if aa_decimation {
                (
                    if is_6581 {
                        engine.fn_fused_6581_aa
                    } else {
                        engine.fn_fused_8580_aa
                    },
                    0u32,
                )
            } else if is_6581 {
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
            let mut arg_rm = d_rm;
            let mut arg_n_frames = d_n_frames;
            let mut arg_out = d_out;
            let mut arg_ep = d_ep;
            let mut arg_raw_pk = d_raw_pk;
            let mut arg_batch = batch_size as i32;
            let mut arg_max_frames = max_frames as i32;
            let mut arg_spf = spf as i32;
            let mut arg_n_out = n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
            let mut arg_out_note_stride = n_out_samples as i32;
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
                (&mut arg_rm) as *mut CUdeviceptr as *mut c_void,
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
                // On Windows WDDM, draining the fused synth kernel before queueing
                // mix/feat/loss across concurrent streams avoids severe tail-latency stalls
                // (applies whenever active_slots > 1, regardless of block_dim;
                // w=4: 58.75s -> 40.06s, w=2: 77.79s -> 61.09s; w=1 stays un-synced at 101.18s;
                // note CHIPFORGE_CUDA_PROF=1 always syncs pre/post for isolated kernel timing).
                engine.sync_stream(stream, "sync(post_synth_pace)")?;
            }
        }
        Ok((d_out, d_ep, d_raw_pk))
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn run_filter_grid_to_device(
        &mut self,
        engine: &CudaResidEngine,
        dry_wavs: &[&[f32]],
        dry_indices: Option<&[i32]>,
        trim_f0_per_job: Option<&[bool]>,
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        trim_test_f0_default: bool,
        peak_norm: bool,
    ) -> Result<(CUdeviceptr, CUdeviceptr), String> {
        let batch_size = filter_frames.len();
        let n_dry_bufs = dry_wavs.len().max(1);
        let max_frames = n_frames.max(1);
        let spf = samples_per_frame.max(1);
        let sr = sample_rate.max(8000);
        let os = if aa_decimation { 4usize } else { 1usize };
        let expected_dry = n_out_samples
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
            .checked_mul(n_out_samples)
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

                let trim_f0 = trim_f0_per_job
                    .and_then(|s| s.get(i).copied())
                    .unwrap_or(trim_test_f0_default);
                let mut fl = 0u8;
                if *voice_filtered {
                    fl |= RESID_FLAG_VOICE_FILTERED;
                }
                if is_6581 {
                    fl |= RESID_FLAG_IS_6581;
                }
                if trim_f0 {
                    fl |= RESID_FLAG_TRIM_TEST_F0;
                }
                if peak_norm {
                    fl |= RESID_FLAG_PEAK_NORM;
                }
                hs.flags[i] = fl;
            }
        }

        let d_dry = self
            .dev_scratch
            .dry
            .ensure(&engine.api, total_dry * std::mem::size_of::<f32>())?;
        let d_dry_indices = if dry_indices.is_some() {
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

        let dry_src_ptr = if dry_wavs.len() == 1 && dry_wavs[0].len() >= expected_dry {
            dry_wavs[0].as_ptr()
        } else {
            let dp = &mut self.host_scratch.dry_pad;
            dp.resize_pinned_filled(&engine.api, total_dry, 0.0);
            for (bi, dw) in dry_wavs.iter().enumerate() {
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
            if let Some(d_idx) = dry_indices {
                engine.htod_async(d_dry_indices, d_idx.as_ptr() as *const c_void, batch_size * 4, stream, "htod(dry_indices)")?;
            }
            engine.htod_async(d_cut, hs.cut.as_ptr() as *const c_void, total_frames, stream, "htod(cut)")?;
            engine.htod_async(d_res, hs.res.as_ptr() as *const c_void, total_frames, stream, "htod(res)")?;
            engine.htod_async(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames, stream, "htod(fmode)")?;
            engine.htod_async(d_flags, hs.flags.as_ptr() as *const c_void, batch_size, stream, "htod(flags)")?;

            let kernel_fn = if is_6581 {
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
            let mut arg_n_out = n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
            let mut arg_dry_note_stride = if dry_indices.is_some() {
                expected_dry as i32
            } else {
                0i32
            };
            let mut arg_dry_sample_stride = 1i32;
            let mut arg_out_note_stride = n_out_samples as i32;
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
            let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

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

    #[allow(clippy::too_many_arguments)]
    pub(super) fn extract_features_to_device(
        &mut self,
        engine: &CudaResidEngine,
        d_samples: CUdeviceptr,
        d_ep: CUdeviceptr,
        d_raw_peaks: CUdeviceptr,
        env_peak_scalar: f32,
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        patch_flags: Option<&[u32]>,
        batch_size: usize,
        n_out_samples: usize,
        sample_rate: u32,
    ) -> Result<(CUdeviceptr, Arc<OwnedGpuBuf>), String> {
        let fn_feat = engine
            .fn_extract_features
            .ok_or_else(|| "CUDA PTX lacks resid_fp_extract_features_batch".to_string())?;
        let sr = sample_rate.max(8000);
        let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
        let win_len = hop * 2;
        let n_frames_est = if n_out_samples >= win_len {
            (n_out_samples - win_len) / hop + 1
        } else {
            1
        };
        if n_frames_est > RESID_FEAT_MAX_FRAMES {
            return Err(format!(
                "n_frames {n_frames_est} exceeds CUDA feature limit {RESID_FEAT_MAX_FRAMES}"
            ));
        }

        let masks_buf = {
            let mut mc = engine
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            if midi_pitches.is_empty() || gate_secs.is_empty() {
                return Err("CUDA extract_features_to_device requires non-empty midi_pitches and gate_secs".to_string());
            }
            let hs = &mut self.host_scratch;
            hs.mask_indices.clear();
            hs.mask_indices.reserve(batch_size);
            for i in 0..batch_size {
                let pitch = midi_pitches.get(i).copied().unwrap_or(midi_pitches[0]);
                hs.mask_indices.push(mc.ensure_mask_index(sr, pitch)? as i32);
            }
            hs.gate_sec.resize(batch_size, -1.0f32);
            for i in 0..batch_size {
                let gs = gate_secs.get(i).copied().unwrap_or(gate_secs[0]);
                hs.gate_sec[i] = match gs {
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
        let d_patch_flags: CUdeviceptr = if let Some(pf) = patch_flags {
            if pf.is_empty() {
                return Err("CUDA extract_features_to_device received empty patch_flags slice".to_string());
            }
            let hs = &mut self.host_scratch;
            hs.patch_flags.resize(batch_size, RESID_PATCH_FLAG_IS_REF);
            for i in 0..batch_size {
                hs.patch_flags[i] = pf.get(i).copied().unwrap_or(pf[0]);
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

            let mut arg_samples = d_samples;
            let mut arg_ep = d_ep;
            let mut arg_gate = d_gate_sec;
            let mut arg_masks = d_masks;
            let mut arg_mask_idx = d_mask_indices;
            let mut arg_scratch = d_feat_scratch;
            let mut arg_out_feats = d_out_feats;
            let mut arg_batch = batch_size as i32;
            let mut arg_n_out = n_out_samples as i32;
            let mut arg_stride = n_out_samples as i32;
            let mut arg_ep_scalar = env_peak_scalar;
            let mut arg_patch_flags = d_patch_flags;
            let mut arg_raw_peaks = d_raw_peaks;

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
                    // On Windows WDDM, draining prior htod(fixed_wavs)/mix launches before
                    // extract_features prevents multi-stream queue convoying (w=16: -8s).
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

    #[allow(clippy::too_many_arguments)]
    pub(super) fn extract_features_from_device(
        &mut self,
        engine: &CudaResidEngine,
        d_samples: CUdeviceptr,
        d_ep: CUdeviceptr,
        d_raw_peaks: CUdeviceptr,
        env_peak_scalar: f32,
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        patch_flags: Option<&[u32]>,
        batch_size: usize,
        n_out_samples: usize,
        sample_rate: u32,
    ) -> Result<Vec<AudioFeatures>, String> {
        let trace = cuda_trace_enabled();
        if trace {
            unsafe {
                let _ = engine.sync_stream(self.stream, "sync(trace_start)");
            }
        }
        let t_start = if trace { Some(Instant::now()) } else { None };
        let (d_out_feats, _masks_buf) = self.extract_features_to_device(
            engine,
            d_samples,
            d_ep,
            d_raw_peaks,
            env_peak_scalar,
            midi_pitches,
            gate_secs,
            patch_flags,
            batch_size,
            n_out_samples,
            sample_rate,
        )?;
        let feats_bytes = batch_size * std::mem::size_of::<GpuAudioFeatures>();
        unsafe {
            let api = &engine.api;
            if trace {
                let _ = engine.sync_stream(self.stream, "sync(trace_after_feat)");
            }
            let t_after_feat = if trace { Some(Instant::now()) } else { None };
            let out_slice = self.host_scratch.out_feats.ensure(api, batch_size);
            engine.dtoh_async(
                out_slice.as_mut_ptr() as *mut c_void,
                d_out_feats,
                feats_bytes,
                self.stream,
                "dtoh(out_feats)",
            )?;
            engine.sync_stream(self.stream, "sync(out_feats)")?;
            let t_after_d2h = if trace { Some(Instant::now()) } else { None };

            let res: Vec<AudioFeatures> = if batch_size >= 64 {
                use rayon::prelude::*;
                out_slice.par_iter().map(|gf| gf.to_audio_features()).collect()
            } else {
                out_slice.iter().map(|gf| gf.to_audio_features()).collect()
            };
            if let (Some(t1), Some(t2), Some(t3)) =
                (t_start, t_after_feat, t_after_d2h)
            {
                let t4 = Instant::now();
                eprintln!(
                    "[CUDA_TRACE] N={} n_out={} | feat_kern={:.2}ms | d2h({:.1}MB)={:.2}ms | cpu_conv={:.2}ms",
                    batch_size,
                    n_out_samples,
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
        let jobs_bytes = n_jobs * std::mem::size_of::<PatchLossJobGpu>();
        let f32_bytes = n_jobs * std::mem::size_of::<f32>();
        let d_loss_jobs = self.dev_scratch.loss_jobs.ensure(&engine.api, jobs_bytes)?;
        let d_ref_ptrs: CUdeviceptr = if let Some(ptrs) = ref_ptrs {
            debug_assert!(!ptrs.is_empty(), "ref_ptrs must be non-empty when provided");
            let ptrs_bytes = ptrs.len() * std::mem::size_of::<u64>();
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
            let grid_dim = ((n_jobs as u32) + block_dim - 1) / block_dim;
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

    #[allow(clippy::too_many_arguments)]
    pub(super) fn run_shared_filter_to_device(
        &mut self,
        engine: &CudaResidEngine,
        d_dry_v1: CUdeviceptr,
        d_dry_v2: CUdeviceptr,
        d_dry_v3: CUdeviceptr,
        shared_jobs: &[SharedFilterJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<(CUdeviceptr, CUdeviceptr, CUdeviceptr), String> {
        let fn_shared = engine
            .fn_shared_filter
            .ok_or_else(|| "CUDA PTX lacks resid_fp_shared_filter_batch".to_string())?;
        let batch_size = shared_jobs.len();
        let max_frames = n_frames.max(1);
        let spf = samples_per_frame.max(1);
        let sr = sample_rate.max(8000);
        let os = if aa_decimation { 4usize } else { 1usize };
        let n_dry_samples = n_out_samples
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
            .checked_mul(n_out_samples)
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
                if is_6581 {
                    flags |= 0x02;
                }
                if j.trim_test_f0 {
                    flags |= 0x04;
                }
                if peak_norm {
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
            let mut arg_n_out = n_out_samples as i32;
            let mut arg_sr_hz = sr;
            let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
            let mut arg_dry_note_stride = n_dry_samples as i32;
            let mut arg_dry_sample_stride = 1i32;
            let mut arg_out_note_stride = n_out_samples as i32;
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
            let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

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

    #[allow(clippy::too_many_arguments)]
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
        let stft_bytes = stft_elems * 8; // float2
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
        let jobs_bytes = n_jobs * std::mem::size_of::<DrumLossJobGpu>();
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


pub struct CudaResidEngine {
    device_name: String,
    sm_major: i32,
    sm_minor: i32,
    multiprocessor_count: i32,
    pub(super) api: CudaDriverApi,
    pub(super) ctx: CUcontext,
    pub(super) module: CUmodule,
    pub(super) fn_fused_batch: CUfunction,
    pub(super) fn_fused_8580_aa: CUfunction,
    pub(super) fn_fused_6581_aa: CUfunction,
    pub(super) fn_fused_8580_1x: Option<CUfunction>,
    pub(super) fn_fused_6581_1x: Option<CUfunction>,
    pub(super) fn_render_dry: CUfunction,
    pub(super) fn_apply_filter_batch: CUfunction,
    pub(super) fn_apply_filter_8580: CUfunction,
    pub(super) fn_apply_filter_6581: Option<CUfunction>,
    #[allow(dead_code)]
    pub(super) fn_transpose_f32: Option<CUfunction>,
    pub(super) fn_extract_features: Option<CUfunction>,
    pub(super) fn_mix_layers: Option<CUfunction>,
    pub(super) fn_eval_loss: Option<CUfunction>,
    pub(super) fn_shared_filter: Option<CUfunction>,
    pub(super) fn_extract_stft: Option<CUfunction>,
    pub(super) fn_mix_stft_loss: Option<CUfunction>,
    pub(super) fn_analytic_filter_loss: Option<CUfunction>,
    pub(super) fn_eval_drum_loss: Option<CUfunction>,
    pub(super) d_tables_8580: CUdeviceptr,
    pub(super) d_tables_6581: CUdeviceptr,
    pub(super) alloc: Arc<GpuAllocator>,
    pub(super) masks: Mutex<MaskCache>,
    pub(super) refs: Mutex<RefCaches>,
    pub(super) slots: Vec<Mutex<CudaStreamSlot>>,
    pub(super) active_slots: AtomicUsize,
    pub(super) slot_cursor: AtomicUsize,
    pub(super) mb_state: Mutex<MicroBatchState>,
    pub(super) mb_leader_cv: Condvar,
    pub(super) epoch_start: Instant,
    pub(super) last_concurrent_ms: AtomicU64,
    pub(super) last_idle_sweep_ms: AtomicU64,
    pub(super) mb_launches: AtomicU64,
    pub(super) mb_total_jobs: AtomicU64,
}

unsafe impl Send for CudaResidEngine {}

pub(super) struct AcquiredSlot<'a> {
    guard: Option<std::sync::MutexGuard<'a, CudaStreamSlot>>,
    engine: &'a CudaResidEngine,
    acquired_at: Option<Instant>,
}

impl<'a> std::ops::Deref for AcquiredSlot<'a> {
    type Target = CudaStreamSlot;
    fn deref(&self) -> &Self::Target {
        self.guard.as_ref().expect("AcquiredSlot guard taken")
    }
}

impl<'a> std::ops::DerefMut for AcquiredSlot<'a> {
    fn deref_mut(&mut self) -> &mut Self::Target {
        self.guard.as_mut().expect("AcquiredSlot guard taken")
    }
}

impl<'a> Drop for AcquiredSlot<'a> {
    fn drop(&mut self) {
        if let Some(mut g) = self.guard.take() {
            // Ensure any in-flight async DMA/kernel on error or panic completes before
            // trimming pinned host buffers or letting another worker reuse this stream slot.
            if !g.stream.is_null() {
                if let Some(sync_fn) = self.engine.api.cu_stream_synchronize {
                    unsafe {
                        let _ = (self.engine.api.cu_ctx_set_current)(self.engine.ctx);
                        let _ = sync_fn(g.stream);
                    }
                }
            }
            g.last_used = Instant::now();
            unsafe {
                g.host_scratch.trim_oversized(&self.engine.api);
            }
            drop(g);
        }
        self.engine.active_slots.fetch_sub(1, Ordering::Relaxed);
        if let Some(t0) = self.acquired_at {
            PROF_SLOT_HELD_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
        }
        self.engine.maybe_sweep_idle();
    }
}
unsafe impl Sync for CudaResidEngine {}

impl Drop for CudaResidEngine {
    fn drop(&mut self) {
        unsafe {
            let _ = (self.api.cu_ctx_set_current)(self.ctx);
            for slot_mu in &self.slots {
                if let Ok(mut slot) = slot_mu.lock() {
                    if !slot.stream.is_null() {
                        if let Some(sync_fn) = self.api.cu_stream_synchronize {
                            let _ = sync_fn(slot.stream);
                        }
                        if let Some(destroy_fn) = self.api.cu_stream_destroy {
                            let _ = destroy_fn(slot.stream);
                        }
                        slot.stream = std::ptr::null_mut();
                    }
                    slot.host_scratch.free_pinned(&self.api);
                    slot.dev_scratch.free_sync_all(&self.api);
                }
            }
            if let Ok(mut mc) = self.masks.lock() {
                mc.clear();
            }
            if let Ok(mut rc) = self.refs.lock() {
                rc.clear();
            }
            self.alloc.trim_pool_to_zero();
            // Serialize teardown against any surviving `OwnedGpuBuf::drop` before destroying ctx / unloading nvcuda.dll.
            let mut teardown_guard = self.alloc.lifecycle.write().ok();
            if let Some(ref mut alive) = teardown_guard {
                **alive = false;
            }
            if self.d_tables_8580 != 0 {
                let _ = (self.api.cu_mem_free)(self.d_tables_8580);
                self.d_tables_8580 = 0;
            }
            if self.d_tables_6581 != 0 {
                let _ = (self.api.cu_mem_free)(self.d_tables_6581);
                self.d_tables_6581 = 0;
            }
            if !self.module.is_null() {
                if let Some(unload) = self.api.cu_module_unload {
                    let _ = unload(self.module);
                }
                self.module = std::ptr::null_mut();
            }
            if !self.ctx.is_null() {
                let _ = (self.api.cu_ctx_destroy)(self.ctx);
                self.ctx = std::ptr::null_mut();
            }
            if !self.api.hmodule.is_null() {
                FreeLibrary(self.api.hmodule);
                self.api.hmodule = std::ptr::null_mut();
            }
        }
    }
}


#[inline]
fn analytic_mix_vib_penalty(
    ref_f: &AudioFeatures,
    g: &SidGenome,
    multispeed: u8,
    gate_sec_opt: Option<f64>,
) -> f32 {
    let has_stbl = g.has_vib != 0 || g.vibdelay > 0;
    let tick_fps = PAL_FPS * (multispeed.max(1) as f64);
    let span_sec = if ref_f.n_frames > 0 {
        (ref_f.n_frames as f64) / PAL_FPS
    } else {
        gate_sec_opt.unwrap_or_else(|| (ref_f.gate_frames as f64) / PAL_FPS)
    }
    .max(gate_sec_opt.unwrap_or(0.0))
    .max(0.05);
    let vib_delay_sec = if g.vibdelay > 1 {
        (g.vibdelay as f64 - 1.0) / tick_fps
    } else {
        0.0
    };
    let active_sec = (span_sec - vib_delay_sec).max(0.0);
    let active_frac = (active_sec / (span_sec * 0.65).max(0.05)).clamp(0.0, 1.0);

    let (
        cand_sust_vib,
        cand_max_win_vib,
        cand_late_vib,
        cand_fast_vib,
        cand_p95_dev,
        cand_rate_hz,
    ) = if has_stbl && active_frac > 0.05 {
        let vib_cmp = (g.vib_cmp & 0x7E) as f64;
        let vib_shift = g.vib_shift.clamp(2, 7) as u32;
        let half_ticks = vib_cmp + 2.0;
        let rate_hz = tick_fps / (2.0 * half_ticks);
        let peak_cents = 50.0 * half_ticks / ((1u32 << vib_shift) as f64);
        let rms_cents = (0.573 * peak_cents * active_frac.sqrt()).min(240.0);
        let p95_dev = (0.95 * peak_cents * active_frac.sqrt()).min(240.0);
        if (1.8..=9.0).contains(&rate_hz) {
            let win_frac = (active_sec / 0.24).clamp(0.0, 1.0);
            let max_win = (0.573 * peak_cents * win_frac.sqrt()).min(240.0).max(rms_cents);
            let late_frac = ((span_sec - vib_delay_sec.max(span_sec * 0.5)) / (span_sec * 0.5).max(0.05))
                .clamp(0.0, 1.0);
            let late_vib = (0.573 * peak_cents * late_frac.sqrt()).min(240.0);
            (rms_cents, max_win, late_vib, 0.0, p95_dev, rate_hz)
        } else if rate_hz > 9.0 && rate_hz <= 24.0 {
            (0.0, 0.0, 0.0, rms_cents, p95_dev, rate_hz)
        } else {
            (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)
        }
    } else {
        (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)
    };

    let ref_sust = ref_f.sust_vib_cents as f64;
    let vib_active = ref_sust > 0.0
        || cand_sust_vib > 0.0
        || ref_f.max_win_vib_cents > 0.0
        || cand_max_win_vib > 0.0
        || ref_f.p95_pitch_dev_cents > 0.0
        || cand_p95_dev > 0.0;
    if !vib_active {
        return 0.0;
    }

    let base_v = ((ref_sust - cand_sust_vib) / 18.0).powi(2);
    let base_ex = ((cand_sust_vib - ref_sust - 3.0).max(0.0) / 8.0).powi(2) * 1.5;
    let win_ex = ((cand_max_win_vib - ref_f.max_win_vib_cents as f64 - 3.5).max(0.0) / 8.0).powi(2) * 1.5;
    let win_diff = (((ref_f.max_win_vib_cents as f64) - cand_max_win_vib) / 20.0).powi(2) * 0.5;
    let late_ex = ((cand_late_vib - ref_f.late_vib_cents as f64 - 3.0).max(0.0) / 8.0).powi(2) * 1.4;
    let pdev_ex = ((cand_p95_dev - ref_f.p95_pitch_dev_cents as f64 - 5.0).max(0.0) / 12.0).powi(2) * 1.4;
    let fast_ex = ((cand_fast_vib - ref_f.fast_vib_cents as f64 - 2.0).max(0.0) / 6.0).powi(2) * 2.5;
    let fast_sym = (((ref_f.fast_vib_cents as f64) - cand_fast_vib) / 15.0).powi(2) * 0.3;
    let rate_match = if ref_sust >= 6.0 {
        if cand_sust_vib >= 6.0 {
            let lr = (((cand_rate_hz + 0.5) / (ref_f.vib_rate_hz as f64 + 0.5)).log2()) / 0.45;
            lr * lr * 0.8
        } else {
            let mv = (ref_sust - cand_sust_vib) / 10.0;
            mv * mv * 0.8
        }
    } else {
        0.0
    };
    (0.22 * (base_v + base_ex + win_ex + win_diff + late_ex + pdev_ex + fast_ex + fast_sym + rate_match)) as f32
}

impl CudaResidEngine {
    pub fn try_init() -> Option<Self> {
        if let Ok(dis) = std::env::var("CHIPFORGE_DISABLE_CUDA") {
            let d = dis.trim().to_ascii_lowercase();
            if d == "1" || d == "true" || d == "yes" {
                return None;
            }
        }

        let ptx_bytes = load_ptx_image()?;
        let api = unsafe { CudaDriverApi::load()? };

        unsafe {
            if (api.cu_init)(0) != CUDA_SUCCESS {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut dev_count: i32 = 0;
            if (api.cu_device_get_count)(&mut dev_count) != CUDA_SUCCESS || dev_count <= 0 {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut best_dev: Option<(CUdevice, i32, i32, i32, String)> = None;
            for ord in 0..dev_count {
                let mut dev: CUdevice = 0;
                if (api.cu_device_get)(&mut dev, ord) != CUDA_SUCCESS {
                    continue;
                }
                let mut major: i32 = 0;
                let mut minor: i32 = 0;
                let mut mps: i32 = 0;
                if (api.cu_device_get_attribute)(
                    &mut major,
                    CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR,
                    dev,
                ) != CUDA_SUCCESS
                {
                    continue;
                }
                if (api.cu_device_get_attribute)(
                    &mut minor,
                    CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR,
                    dev,
                ) != CUDA_SUCCESS
                {
                    minor = 0;
                }
                if major < 7 {
                    continue;
                }
                let _ = (api.cu_device_get_attribute)(
                    &mut mps,
                    CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT,
                    dev,
                );
                let mut name_buf = [0u8; 256];
                let name = if (api.cu_device_get_name)(
                    name_buf.as_mut_ptr(),
                    name_buf.len() as i32,
                    dev,
                ) == CUDA_SUCCESS
                {
                    let end = name_buf
                        .iter()
                        .position(|&b| b == 0)
                        .unwrap_or(name_buf.len());
                    String::from_utf8_lossy(&name_buf[..end]).trim().to_string()
                } else {
                    format!("CUDA Device #{ord}")
                };

                let score = (major * 100 + minor, mps);
                let take = match &best_dev {
                    None => true,
                    Some((_, bmaj, bmin, bmps, _)) => score > (*bmaj * 100 + *bmin, *bmps),
                };
                if take {
                    best_dev = Some((dev, major, minor, mps, name));
                }
            }

            let Some((dev, sm_major, sm_minor, multiprocessor_count, device_name)) = best_dev
            else {
                FreeLibrary(api.hmodule);
                return None;
            };

            let mut ctx: CUcontext = std::ptr::null_mut();
            if (api.cu_ctx_create)(&mut ctx, 0, dev) != CUDA_SUCCESS || ctx.is_null() {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut module: CUmodule = std::ptr::null_mut();
            if (api.cu_module_load_data)(&mut module, ptx_bytes.as_ptr() as *const c_void)
                != CUDA_SUCCESS
                || module.is_null()
            {
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            }

            let get_fn = |sym: &[u8]| -> Option<CUfunction> {
                let mut func: CUfunction = std::ptr::null_mut();
                if (api.cu_module_get_function)(&mut func, module, sym.as_ptr()) == CUDA_SUCCESS
                    && !func.is_null()
                {
                    Some(func)
                } else {
                    None
                }
            };

            let fn_fused_batch = get_fn(b"resid_fp_render_fused_batch\0");
            let fn_fused_8580_aa = get_fn(b"resid_fp_render_fused_8580_aa\0");
            let fn_fused_6581_aa = get_fn(b"resid_fp_render_fused_6581_aa\0");
            let fn_fused_8580_1x = get_fn(b"resid_fp_render_fused_8580_1x\0");
            let fn_fused_6581_1x = get_fn(b"resid_fp_render_fused_6581_1x\0");
            let fn_render_dry = get_fn(b"resid_fp_render_dry_batch\0");
            let fn_apply_filter_batch = get_fn(b"resid_fp_apply_filter_batch\0");
            let fn_apply_filter_8580 = get_fn(b"resid_fp_apply_filter_8580\0");
            let fn_apply_filter_6581 = get_fn(b"resid_fp_apply_filter_6581\0");
            let fn_transpose_f32 = get_fn(b"resid_fp_transpose_f32\0");
            let fn_extract_features = get_fn(b"resid_fp_extract_features_batch\0");
            let fn_mix_layers = get_fn(b"resid_fp_mix_layers_batch\0");
            let fn_eval_loss = get_fn(b"resid_fp_eval_loss_batch\0");
            let fn_shared_filter = get_fn(b"resid_fp_shared_filter_batch\0");
            let fn_extract_stft = get_fn(b"resid_fp_extract_stft_batch\0");
            let fn_mix_stft_loss = get_fn(b"resid_fp_mix_stft_loss_batch\0");
            let fn_analytic_filter_loss = get_fn(b"resid_fp_analytic_filter_loss_batch\0");
            let fn_eval_drum_loss = get_fn(b"resid_fp_eval_drum_loss_batch\0");

            // Request shared memory carveout on SM 8.9 for high-SMEM blocks (avoid cutting L1 on 64 B kernels).
            if let (Some(fn_feat), Some(set_attr)) = (fn_extract_features, api.cu_func_set_attribute) {
                let _ = set_attr(fn_feat, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 100);
            }
            if let (Some(fn_drum), Some(set_attr)) = (fn_eval_drum_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_drum, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 100);
            }
            // 2 blocks × 22,828 B = 45,656 B: 50% carveout (~64 KB SMEM / ~64 KB L1) gives headroom without starving L1.
            if let (Some(fn_mix), Some(set_attr)) = (fn_mix_stft_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_mix, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 50);
            }
            if let (Some(fn_an), Some(set_attr)) = (fn_analytic_filter_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_an, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 50);
            }

            let (
                Some(fn_fused_batch),
                Some(fn_fused_8580_aa),
                Some(fn_fused_6581_aa),
                Some(fn_render_dry),
                Some(fn_apply_filter_batch),
                Some(fn_apply_filter_8580),
            ) = (
                fn_fused_batch,
                fn_fused_8580_aa,
                fn_fused_6581_aa,
                fn_render_dry,
                fn_apply_filter_batch,
                fn_apply_filter_8580,
            )
            else {
                if let Some(unload) = api.cu_module_unload {
                    let _ = unload(module);
                }
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            };

            // Upload both ChipTablesGpu structs (8580 & 6581) once to persistent VRAM.
            let h_t8580 = ChipTablesGpu::from_chip_tables(chip_tables(false));
            let h_t6581 = ChipTablesGpu::from_chip_tables(chip_tables(true));
            let tbl_bytes = std::mem::size_of::<ChipTablesGpu>();

            let mut d_tables_8580: CUdeviceptr = 0;
            let mut d_tables_6581: CUdeviceptr = 0;
            let alloc_ok = (api.cu_mem_alloc)(&mut d_tables_8580, tbl_bytes) == CUDA_SUCCESS
                && (api.cu_mem_alloc)(&mut d_tables_6581, tbl_bytes) == CUDA_SUCCESS
                && (api.cu_memcpy_htod)(
                    d_tables_8580,
                    (&*h_t8580) as *const ChipTablesGpu as *const c_void,
                    tbl_bytes,
                ) == CUDA_SUCCESS
                && (api.cu_memcpy_htod)(
                    d_tables_6581,
                    (&*h_t6581) as *const ChipTablesGpu as *const c_void,
                    tbl_bytes,
                ) == CUDA_SUCCESS;

            if !alloc_ok {
                if d_tables_8580 != 0 {
                    let _ = (api.cu_mem_free)(d_tables_8580);
                }
                if d_tables_6581 != 0 {
                    let _ = (api.cu_mem_free)(d_tables_6581);
                }
                if let Some(unload) = api.cu_module_unload {
                    let _ = unload(module);
                }
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            }

            // Enable native CUDA 11.2+ stream-ordered default memory pool when supported.
            // `release_threshold = u64::MAX` keeps blocks warm across concurrent streams during active bursts;
            // explicit `cuMemPoolTrimTo(pool, 0)` on idle sweeps / VRAM pressure returns physical VRAM to WDDM.
            let pool: Option<CUmemoryPool> = {
                let mut supported: i32 = 0;
                let has_attr = (api.cu_device_get_attribute)(
                    &mut supported,
                    CU_DEVICE_ATTRIBUTE_MEMORY_POOLS_SUPPORTED,
                    dev,
                ) == CUDA_SUCCESS
                    && supported != 0;
                if has_attr {
                    if let (Some(get_pool), Some(set_attr), Some(_trim), Some(_aa), Some(_fa)) = (
                        api.cu_device_get_default_mem_pool,
                        api.cu_mem_pool_set_attribute,
                        api.cu_mem_pool_trim_to,
                        api.cu_mem_alloc_async,
                        api.cu_mem_free_async,
                    ) {
                        let mut p: CUmemoryPool = std::ptr::null_mut();
                        if get_pool(&mut p, dev) == CUDA_SUCCESS && !p.is_null() {
                            let mut threshold: u64 = u64::MAX;
                            let _ = set_attr(
                                p,
                                CU_MEMPOOL_ATTR_RELEASE_THRESHOLD,
                                (&mut threshold) as *mut u64 as *mut c_void,
                            );
                            Some(p)
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                } else {
                    None
                }
            };
            let alloc = Arc::new(GpuAllocator::new(&api, ctx, pool));

            let mut slots = Vec::with_capacity(NUM_CUDA_STREAMS);
            let now = Instant::now();
            for _ in 0..NUM_CUDA_STREAMS {
                let mut stream: CUstream = std::ptr::null_mut();
                if let Some(create_stream) = api.cu_stream_create {
                    let _ = create_stream(&mut stream, CU_STREAM_NON_BLOCKING);
                }
                slots.push(Mutex::new(CudaStreamSlot {
                    stream,
                    dev_scratch: DeviceScratch::new_stream_scoped(stream, Arc::clone(&alloc)),
                    host_scratch: HostScratch::default(),
                    last_used: now,
                }));
            }

            Some(Self {
                device_name,
                sm_major,
                sm_minor,
                multiprocessor_count,
                api,
                ctx,
                module,
                fn_fused_batch,
                fn_fused_8580_aa,
                fn_fused_6581_aa,
                fn_fused_8580_1x,
                fn_fused_6581_1x,
                fn_render_dry,
                fn_apply_filter_batch,
                fn_apply_filter_8580,
                fn_apply_filter_6581,
                fn_transpose_f32,
                fn_extract_features,
                fn_mix_layers,
                fn_eval_loss,
                fn_shared_filter,
                fn_extract_stft,
                fn_mix_stft_loss,
                fn_analytic_filter_loss,
                fn_eval_drum_loss,
                d_tables_8580,
                d_tables_6581,
                alloc,
                masks: Mutex::new(MaskCache::new()),
                refs: Mutex::new(RefCaches::new()),
                slots,
                active_slots: AtomicUsize::new(0),
                slot_cursor: AtomicUsize::new(0),
                mb_state: Mutex::new(MicroBatchState::default()),
                mb_leader_cv: Condvar::new(),
                epoch_start: now,
                last_concurrent_ms: AtomicU64::new(0),
                last_idle_sweep_ms: AtomicU64::new(0),
                mb_launches: AtomicU64::new(0),
                mb_total_jobs: AtomicU64::new(0),
            })
        }
    }

    /// Computes a dynamic per-call chunk sizing budget from real free physical VRAM (`cuMemGetInfo`),
    /// avoiding arbitrary fixed global pool caps while keeping single-batch scratch allocations bounded.
    pub(super) fn dynamic_scratch_budget_bytes(&self) -> usize {
        const MIN_CHUNK_BUDGET: usize = 64 * 1024 * 1024;
        const MAX_CHUNK_BUDGET: usize = 2 * 1024 * 1024 * 1024;
        let active_w = active_workers_hint()
            .max(self.active_slots.load(Ordering::Relaxed))
            .max(1);
        match self.alloc.query_mem_info() {
            Some((free_b, _total_b)) => (free_b / active_w.saturating_mul(4))
                .clamp(MIN_CHUNK_BUDGET, MAX_CHUNK_BUDGET),
            None => 256 * 1024 * 1024,
        }
    }

    /// Immediately frees all idle stream-slot scratch buffers, unreferenced reference cache entries,
    /// and returns unused driver memory-pool blocks to Windows WDDM / OS.
    pub fn release_idle_vram(&self) {
        let _ = self.trim_idle_slots(Duration::ZERO, true);
        if let Ok(mut rc) = self.refs.lock() {
            rc.evict_unreferenced_lru(0, 0);
        }
        self.alloc.trim_pool_to_zero();
    }

    fn reclaim_for_pressure(&self) {
        let _ = self.trim_idle_slots(Duration::ZERO, false);
        if let Ok(mut rc) = self.refs.lock() {
            rc.evict_unreferenced_lru(0, 0);
        }
        self.alloc.trim_pool_to_zero();
    }

    fn maybe_reclaim_for_pressure(&self, extra_bytes: usize) {
        if self.alloc.is_under_pressure(extra_bytes) {
            self.reclaim_for_pressure();
        }
    }

    fn maybe_sweep_idle(&self) {
        let now_ms = self.epoch_start.elapsed().as_millis() as u64;
        let prev_ms = self.last_idle_sweep_ms.load(Ordering::Relaxed);
        // Always respect the 2s cooldown so sequential single-worker bursts keep pool blocks warm.
        if now_ms.saturating_sub(prev_ms) < 2000 {
            return;
        }
        if self
            .last_idle_sweep_ms
            .compare_exchange(prev_ms, now_ms, Ordering::Relaxed, Ordering::Relaxed)
            .is_err()
        {
            return;
        }
        let under_pressure = self.alloc.is_under_pressure(0);
        let freed_any = if under_pressure {
            let f = self.trim_idle_slots(Duration::from_secs(2), false);
            if let Ok(mut rc) = self.refs.lock() {
                rc.evict_unreferenced_lru(8, 8);
            }
            f
        } else {
            self.trim_idle_slots(Duration::from_secs(5), false)
        };
        if freed_any || under_pressure {
            self.alloc.trim_pool_to_zero();
        }
    }

    fn trim_idle_slots(&self, max_idle: Duration, trim_host_pinned: bool) -> bool {
        let now = Instant::now();
        let mut freed_bytes = 0usize;
        unsafe {
            let _ = (self.api.cu_ctx_set_current)(self.ctx);
        }
        for slot_mu in &self.slots {
            if let Ok(mut slot) = slot_mu.try_lock() {
                if max_idle.is_zero() || now.saturating_duration_since(slot.last_used) >= max_idle {
                    unsafe {
                        freed_bytes += slot.dev_scratch.free_sync_all(&self.api);
                        if trim_host_pinned {
                            slot.host_scratch.free_pinned(&self.api);
                        }
                    }
                }
            }
        }
        freed_bytes > 0
    }

    fn finish_acquire<'a>(
        &'a self,
        mut guard: std::sync::MutexGuard<'a, CudaStreamSlot>,
        prof_on: bool,
    ) -> AcquiredSlot<'a> {
        guard.last_used = Instant::now();
        let c = self.active_slots.fetch_add(1, Ordering::Relaxed) + 1;
        let acquired_at = if prof_on {
            let c_u64 = c as u64;
            PROF_CONC_SUM.fetch_add(c_u64, Ordering::Relaxed);
            PROF_CONC_SAMPLES.fetch_add(1, Ordering::Relaxed);
            let mut mx = PROF_MAX_CONC_SLOTS.load(Ordering::Relaxed);
            while c_u64 > mx {
                match PROF_MAX_CONC_SLOTS.compare_exchange_weak(
                    mx,
                    c_u64,
                    Ordering::Relaxed,
                    Ordering::Relaxed,
                ) {
                    Ok(_) => break,
                    Err(cur) => mx = cur,
                }
            }
            Some(Instant::now())
        } else {
            None
        };
        AcquiredSlot {
            guard: Some(guard),
            engine: self,
            acquired_at,
        }
    }

    pub(super) fn acquire_slot(&self) -> Result<AcquiredSlot<'_>, String> {
        // Ensure CUDA context is current on calling worker thread before any `cuMemHostAlloc` / `cuMemAlloc`.
        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
        }
        let prof_on = cuda_prof_enabled();
        let n = self.slots.len();
        for idx in 0..n {
            if let Ok(guard) = self.slots[idx].try_lock() {
                return Ok(self.finish_acquire(guard, prof_on));
            }
        }
        let wait_t0 = prof_on.then(Instant::now);
        let fallback = self.slot_cursor.fetch_add(1, Ordering::Relaxed) % n;
        let guard = self.slots[fallback]
            .lock()
            .map_err(|_| "CUDA stream slot mutex poisoned".to_string())?;
        if let Some(t0) = wait_t0 {
            PROF_SLOT_WAIT_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_SLOT_WAIT_CALLS.fetch_add(1, Ordering::Relaxed);
        }
        Ok(self.finish_acquire(guard, prof_on))
    }

    #[inline]
    pub(super) unsafe fn htod_async(
        &self,
        dst: CUdeviceptr,
        src: *const c_void,
        bytes: usize,
        stream: CUstream,
        op: &str,
    ) -> Result<(), String> {
        if bytes == 0 {
            return Ok(());
        }
        if !stream.is_null() {
            if let Some(f) = self.api.cu_memcpy_htod_async {
                return self.api.check(op, f(dst, src, bytes, stream));
            }
        }
        self.api.check(op, (self.api.cu_memcpy_htod)(dst, src, bytes))
    }

    #[inline]
    pub(super) unsafe fn dtoh_async(
        &self,
        dst: *mut c_void,
        src: CUdeviceptr,
        bytes: usize,
        stream: CUstream,
        op: &str,
    ) -> Result<(), String> {
        if bytes == 0 {
            return Ok(());
        }
        if !stream.is_null() {
            if let Some(f) = self.api.cu_memcpy_dtoh_async {
                return self.api.check(op, f(dst, src, bytes, stream));
            }
        }
        self.api.check(op, (self.api.cu_memcpy_dtoh)(dst, src, bytes))
    }

    #[inline]
    pub(super) unsafe fn sync_stream(&self, stream: CUstream, op: &str) -> Result<(), String> {
        if !stream.is_null() {
            if let Some(f) = self.api.cu_stream_synchronize {
                return self.api.check(op, f(stream));
            }
        }
        self.api.check(op, (self.api.cu_ctx_synchronize)())
    }

    pub fn device_name(&self) -> &str {
        &self.device_name
    }

    pub fn sm_major(&self) -> i32 {
        self.sm_major
    }

    pub fn sm_minor(&self) -> i32 {
        self.sm_minor
    }

    pub fn multiprocessor_count(&self) -> i32 {
        self.multiprocessor_count
    }

    pub fn has_gpu_feature_extraction(&self) -> bool {
        self.fn_extract_features.is_some()
    }

    pub fn has_cross_sid_mix_gpu(&self) -> bool {
        self.fn_extract_features.is_some() && self.fn_mix_layers.is_some()
    }

    pub fn has_gpu_loss_eval(&self) -> bool {
        self.fn_extract_features.is_some() && self.fn_eval_loss.is_some()
    }

    pub fn has_shared_filter_gpu(&self) -> bool {
        self.fn_shared_filter.is_some() && self.fn_extract_features.is_some()
    }


    pub fn render_fused_batch(
        &self,
        jobs: &[GpuNoteJob],
        n_frames: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
    ) -> Result<Vec<Vec<f32>>, String> {
        let spf = default_samples_per_frame(sample_rate);
        let (wavs, _) = self.render_fused_batch_ex(
            jobs,
            n_frames,
            spf,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            true,
        )?;
        Ok(wavs)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_batch_ex(
        &self,
        jobs: &[GpuNoteJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
        let (wavs, eps, _) = self.render_fused_batch_with_peaks_ex(
            jobs,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;
        Ok((wavs, eps))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_batch_with_peaks_ex(
        &self,
        jobs: &[GpuNoteJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>), String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok((Vec::new(), Vec::new(), Vec::new()));
        }
        if n_out_samples == 0 {
            return Ok((
                vec![Vec::new(); batch_size],
                vec![0.0f32; batch_size],
                vec![0.0f32; batch_size],
            ));
        }
        let total_out = batch_size
            .checked_mul(n_out_samples)
            .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
            self,
            jobs,
            None,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;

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
            let start = i * n_out_samples;
            wavs.push(out_flat[start..start + n_out_samples].to_vec());
        }
        let eps = slot.host_scratch.ep[..batch_size].to_vec();
        Ok((wavs, eps, raw_peaks))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_features_batch_ex(
        &self,
        jobs: &[GpuNoteJob],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        self.render_fused_features_batch_with_flags(
            jobs,
            midi_pitches,
            gate_secs,
            None,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_features_batch_with_flags(
        &self,
        jobs: &[GpuNoteJob],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if n_out_samples == 0 || midi_pitches.is_empty() || gate_secs.is_empty() {
            return Err("Invalid empty sample metadata for GPU feature extraction".to_string());
        }

        // When launching with block_dim >= 2, group jobs into warp-homogeneous buckets
        // (noise, sync/ringmod, filter, trim_f0, n_frames) to eliminate intra-warp divergence.
        let perm: Option<Vec<usize>> = if optimal_fused_block_dim(batch_size) >= 2 {
            let mut keys: Vec<(u32, usize)> = Vec::with_capacity(batch_size);
            let mut sorted = true;
            let mut prev_k = 0u32;
            for (i, job) in jobs.iter().enumerate() {
                let k = warp_sort_key(job);
                if i > 0 && k < prev_k {
                    sorted = false;
                }
                prev_k = k;
                keys.push((k, i));
            }
            if sorted {
                None
            } else {
                keys.sort_unstable_by_key(|&(k, _)| k);
                Some(keys.into_iter().map(|(_, idx)| idx).collect())
            }
        } else {
            None
        };

        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }

        if let Some(order) = perm {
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
            let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
                self,
                jobs,
                Some(&order),
                n_frames,
                samples_per_frame,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                peak_norm,
            )?;
            let sorted_feats = slot.extract_features_from_device(
                self,
                d_out,
                d_ep,
                d_raw_pk,
                0.0,
                &s_pitches,
                &s_gates,
                s_flags.as_deref(),
                batch_size,
                n_out_samples,
                sample_rate,
            )?;
            drop(slot);

            let mut out: Vec<Option<AudioFeatures>> = vec![None; batch_size];
            for (sorted_pos, feat) in sorted_feats.into_iter().enumerate() {
                out[order[sorted_pos]] = Some(feat);
            }
            return Ok(out.into_iter().map(|o| o.unwrap()).collect());
        }

        let mut slot = self.acquire_slot()?;
        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
            self,
            jobs,
            None,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;
        slot.extract_features_from_device(
            self,
            d_out,
            d_ep,
            d_raw_pk,
            0.0,
            midi_pitches,
            gate_secs,
            patch_flags,
            batch_size,
            n_out_samples,
            sample_rate,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_grid_batch(
        &self,
        dry_wav: &[f32],
        n_frames: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
    ) -> Result<Vec<Vec<f32>>, String> {
        let spf = default_samples_per_frame(sample_rate);
        self.apply_filter_grid_batch_ex(
            dry_wav,
            n_frames,
            spf,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            false,
            true,
        )
        .map(|(wavs, _)| wavs)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_grid_batch_ex(
        &self,
        dry_wav: &[f32],
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        trim_test_f0: bool,
        peak_norm: bool,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok((Vec::new(), Vec::new()));
        }
        if n_out_samples == 0 || dry_wav.is_empty() {
            return Ok((vec![vec![0.0f32; n_out_samples]; batch_size], vec![0.0f32; batch_size]));
        }
        let total_out = batch_size
            .checked_mul(n_out_samples)
            .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            &[dry_wav],
            None,
            None,
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            trim_test_f0,
            peak_norm,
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
            let start = i * n_out_samples;
            wavs.push(out_flat[start..start + n_out_samples].to_vec());
        }
        Ok((wavs, raw_peaks))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_grid_features_batch_ex(
        &self,
        dry_wav: &[f32],
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        midi_pitch: i32,
        gate_sec: Option<f64>,
        env_peak: f32,
        is_6581: bool,
        aa_decimation: bool,
        trim_test_f0: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if n_out_samples == 0 || dry_wav.is_empty() {
            return Err("Invalid empty buffer for CUDA filter-grid features".to_string());
        }

        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }
        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            &[dry_wav],
            None,
            None,
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            trim_test_f0,
            peak_norm,
        )?;
        slot.extract_features_from_device(
            self,
            d_out,
            0,
            d_raw_pk,
            env_peak,
            &[midi_pitch],
            &[gate_sec],
            None,
            batch_size,
            n_out_samples,
            sample_rate,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_features_batch_ex(
        &self,
        dry_wavs: &[&[f32]],
        dry_indices: &[i32],
        env_peaks: &[f32],
        trim_f0_per_job: &[bool],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        self.apply_multi_dry_filter_grid_features_batch_with_flags(
            dry_wavs,
            dry_indices,
            env_peaks,
            trim_f0_per_job,
            midi_pitches,
            gate_secs,
            None,
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_features_batch_with_flags(
        &self,
        dry_wavs: &[&[f32]],
        dry_indices: &[i32],
        env_peaks: &[f32],
        trim_f0_per_job: &[bool],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if dry_wavs.is_empty()
            || dry_indices.len() != batch_size
            || env_peaks.len() != batch_size
            || midi_pitches.is_empty()
            || gate_secs.is_empty()
            || n_out_samples == 0
        {
            return Err("Invalid arguments for multi-dry CUDA filter-grid features".to_string());
        }

        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }
        let mut slot = self.acquire_slot()?;
        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            dry_wavs,
            Some(dry_indices),
            Some(trim_f0_per_job),
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            false,
            peak_norm,
        )?;

        let d_ep = slot
            .dev_scratch
            .ep
            .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
        unsafe {
            self.htod_async(
                d_ep,
                env_peaks.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "htod(ep)",
            )?;
        }

        slot.extract_features_from_device(
            self,
            d_out,
            d_ep,
            d_raw_pk,
            0.0,
            midi_pitches,
            gate_secs,
            patch_flags,
            batch_size,
            n_out_samples,
            sample_rate,
        )
    }

    /// Renders `layer_jobs` in VRAM, mixes each requested `(layer_job_idx, fixed_idx, layer_vol)`
    /// using `resid_fp_mix_layers_batch` (`mix_fixed_and_layer_vol` math), and runs Stage-2b
    /// `resid_fp_extract_features_batch` in VRAM — 0 MB waveform D2H and 0 CPU FFTs.
    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_features_ex(
        &self,
        layer_jobs: &[GpuNoteJob],
        fixed_wavs: &[&[f32]],
        fixed_peaks: &[f32],
        fixed_raw_peaks: &[f32],
        mixes: &[CrossSidMixSpec],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        self.render_cross_sid_layer_mix_features_with_flags(
            layer_jobs,
            fixed_wavs,
            fixed_peaks,
            fixed_raw_peaks,
            mixes,
            None,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_features_with_flags(
        &self,
        layer_jobs: &[GpuNoteJob],
        fixed_wavs: &[&[f32]],
        fixed_peaks: &[f32],
        fixed_raw_peaks: &[f32],
        mixes: &[CrossSidMixSpec],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        let n_layers = layer_jobs.len();
        let n_mixes = mixes.len();
        if n_mixes == 0 {
            return Ok(Vec::new());
        }
        if n_layers == 0
            || fixed_wavs.is_empty()
            || fixed_peaks.len() < fixed_wavs.len()
            || n_out_samples == 0
            || patch_flags.is_some_and(|pf| pf.len() < n_mixes)
        {
            return Err("Invalid arguments for CUDA Cross-SID mix feature batch".to_string());
        }
        let fixed_len = fixed_wavs[0].len().min(n_out_samples);
        for fw in fixed_wavs {
            if fw.len().min(n_out_samples) != fixed_len {
                return Err("Inconsistent fixed_wav lengths for CUDA Cross-SID mix batch".to_string());
            }
        }
        for sp in mixes {
            if sp.layer_job_idx >= n_layers || sp.fixed_idx >= fixed_wavs.len() {
                return Err("CrossSidMixSpec index out of bounds".to_string());
            }
        }

        // Warp-homogeneous sorting on layer_jobs so blockDim>=16 runs without warp divergence.
        let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
            if optimal_fused_block_dim(n_layers) >= 2 {
                let mut keys: Vec<(u32, usize)> = Vec::with_capacity(n_layers);
                let mut prev = 0u32;
                let mut sorted = true;
                for (i, j) in layer_jobs.iter().enumerate() {
                    let k = warp_sort_key(j);
                    if i > 0 && k < prev {
                        sorted = false;
                    }
                    prev = k;
                    keys.push((k, i));
                }
            if sorted {
                (None, Vec::new())
            } else {
                keys.sort_unstable_by_key(|&(k, _)| k);
                let mut perm = Vec::with_capacity(n_layers);
                let mut inv = vec![0usize; n_layers];
                for (sorted_pos, &(_, orig_i)) in keys.iter().enumerate() {
                    perm.push(orig_i);
                    inv[orig_i] = sorted_pos;
                }
                (Some(perm), inv)
            }
        } else {
            (None, Vec::new())
        };

        let fn_mix = self
            .fn_mix_layers
            .ok_or_else(|| "CUDA PTX lacks resid_fp_mix_layers_batch".to_string())?;
        if self.fn_extract_features.is_none() {
            return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
        }
        let mut slot = self.acquire_slot()?;

        let (d_layer_wavs, d_layer_eps, d_layer_raw_pk) = slot.run_fused_to_device(
            self,
            layer_jobs,
            perm_opt.as_deref(),
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;

        // Upload all fixed_sum slices (e.g. 3 x 69,934 floats = 840 KB) once into dev_scratch.dry.
        let n_fixed = fixed_wavs.len();
        let total_fixed = n_fixed
            .checked_mul(fixed_len.max(1))
            .ok_or_else(|| "CUDA Cross-SID fixed_wavs size overflow".to_string())?;
        let d_fixed = slot
            .dev_scratch
            .dry
            .ensure(&self.api, total_fixed * std::mem::size_of::<f32>())?;
        if fixed_len > 0 {
            let dp = &mut slot.host_scratch.dry_pad;
            dp.resize_pinned(&self.api, total_fixed, 0.0);
            for (fi, fw) in fixed_wavs.iter().enumerate() {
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

        const MAX_MIX_CHUNK: usize = 2048;
        let max_chunk_len = n_mixes.min(MAX_MIX_CHUNK);
        let mix_samples_bytes = max_chunk_len
            .checked_mul(n_out_samples)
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

        let mut out_feats = Vec::with_capacity(n_mixes);
        let mut h_specs: Vec<MixSpecGpu> = Vec::with_capacity(max_chunk_len);
        let mut chunk_pitches: Vec<i32> = Vec::with_capacity(max_chunk_len);
        let mut chunk_gates: Vec<Option<f64>> = Vec::with_capacity(max_chunk_len);

        for (chunk_idx, chunk) in mixes.chunks(MAX_MIX_CHUNK).enumerate() {
            let c_len = chunk.len();
            let chunk_flags = patch_flags.map(|pf| {
                let off = chunk_idx * MAX_MIX_CHUNK;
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
                    fixed_peak: fixed_peaks[sp.fixed_idx],
                    fixed_raw_peak: fixed_raw_peaks.get(sp.fixed_idx).copied().unwrap_or(0.0),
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
                let mut arg_nout = n_out_samples as i32;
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

            let chunk_feats = slot.extract_features_from_device(
                self,
                d_mix_out,
                d_mix_ep,
                d_mix_raw_pk,
                0.0,
                &chunk_pitches,
                &chunk_gates,
                chunk_flags,
                c_len,
                n_out_samples,
                sample_rate,
            )?;
            out_feats.extend(chunk_feats);
        }

        Ok(out_feats)
    }

    // ====================================================================
    // Phase 2: Persistent Ref Cache, GPU-Native Loss, VRAM Dry & Shared Filter
    // ====================================================================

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
            if slot.hash == hash && slot.len == ref_feats.len() {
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

        // Release unreferenced LRU entries only when under real VRAM pressure or above working set size.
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
                (self.api.cu_memcpy_htod)(
                    d_ptr,
                    flat.as_ptr() as *const c_void,
                    total_bytes,
                ),
            )?;
            if let Some(sync_fn) = self.api.cu_stream_synchronize {
                self.api.check("cuStreamSynchronize(ref_feats)", sync_fn(std::ptr::null_mut()))?;
            } else {
                self.api.check("cuCtxSynchronize(ref_feats)", (self.api.cu_ctx_synchronize)())?;
            }
        }
        let arc_feats = Arc::new(ref_feats.to_vec());
        rc.ref_slots.push(RefSlotEntry {
            hash,
            buf: Arc::clone(&alloc_buf),
            len: ref_feats.len(),
            last_used_seq: seq,
            feats: Arc::clone(&arc_feats),
        });

        Ok(RefFeaturesHandle {
            d_ptr,
            len: ref_feats.len(),
            ref_feats: arc_feats,
            _buf: alloc_buf,
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_losses_batch_ex(
        &self,
        jobs: &[GpuNoteJob],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        sample_dyns: &[f32],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
        if n_cands == 0 {
            return Ok(Vec::new());
        }
        let batch_size = jobs.len();
        if n_samples == 0
            || batch_size != n_cands * n_samples
            || n_out_samples == 0
            || midi_pitches.is_empty()
            || gate_secs.is_empty()
        {
            return Err("Invalid arguments for GPU-native fused loss batch".to_string());
        }

        let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
            if optimal_fused_block_dim(batch_size) >= 2 {
                let mut keys: Vec<(u32, usize)> = Vec::with_capacity(batch_size);
                let mut prev = 0u32;
                let mut sorted = true;
                for (i, j) in jobs.iter().enumerate() {
                    let k = warp_sort_key(j);
                    if i > 0 && k < prev {
                        sorted = false;
                    }
                    prev = k;
                    keys.push((k, i));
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

        let (s_pitches, s_gates, s_flags) = if let Some(ref order) = perm_opt {
            let sp: Vec<i32> = order
                .iter()
                .map(|&idx| midi_pitches.get(idx).copied().unwrap_or(midi_pitches[0]))
                .collect();
            let sg: Vec<Option<f64>> = order
                .iter()
                .map(|&idx| gate_secs.get(idx).copied().unwrap_or(gate_secs[0]))
                .collect();
            let sf: Option<Vec<u32>> = patch_flags.map(|pf| {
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

        slot.host_scratch.loss_jobs.clear();
        append_loss_jobs_for_candidates(
            &ref_handle.ref_feats,
            genomes,
            sample_dyns,
            brightness,
            multispeed,
            include_fine_am,
            fast_f1_loss,
            if perm_opt.is_some() { Some(&inv_perm) } else { None },
            &mut slot.host_scratch.loss_jobs,
        );
        let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);

        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
            self,
            jobs,
            perm_opt.as_deref(),
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;
        let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
            self,
            d_out,
            d_ep,
            d_raw_pk,
            0.0,
            s_pitches.as_deref().unwrap_or(midi_pitches),
            s_gates.as_deref().unwrap_or(gate_secs),
            s_flags.as_deref().or(patch_flags),
            batch_size,
            n_out_samples,
            sample_rate,
        )?;
        let res = slot.eval_loss_from_device(self, d_cand_feats, ref_handle.d_ptr, None, &loss_jobs);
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

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_losses_batch_ex(
        &self,
        dry_wavs: &[&[f32]],
        dry_indices: &[i32],
        env_peaks: &[f32],
        trim_f0_per_job: &[bool],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let batch_size = filter_frames.len();
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
        if n_cands == 0 || batch_size == 0 {
            return Ok(Vec::new());
        }
        if dry_wavs.is_empty()
            || n_samples == 0
            || batch_size != n_cands * n_samples
            || dry_indices.len() != batch_size
            || env_peaks.len() != batch_size
            || midi_pitches.is_empty()
            || gate_secs.is_empty()
            || n_out_samples == 0
        {
            return Err("Invalid arguments for GPU-native multi-dry filter-grid losses".to_string());
        }

        let mut slot = self.acquire_slot()?;

        slot.host_scratch.loss_jobs.clear();
        append_loss_jobs_for_candidates(
            &ref_handle.ref_feats,
            genomes,
            sample_dyns,
            brightness,
            multispeed,
            include_fine_am,
            fast_f1_loss,
            None,
            &mut slot.host_scratch.loss_jobs,
        );
        let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);

        let (d_out, d_raw_pk) = slot.run_filter_grid_to_device(
            self,
            dry_wavs,
            Some(dry_indices),
            Some(trim_f0_per_job),
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            false,
            peak_norm,
        )?;

        let d_ep = slot
            .dev_scratch
            .ep
            .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
        unsafe {
            self.htod_async(
                d_ep,
                env_peaks.as_ptr() as *const c_void,
                batch_size * std::mem::size_of::<f32>(),
                slot.stream,
                "htod(ep)",
            )?;
        }

        let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
            self,
            d_out,
            d_ep,
            d_raw_pk,
            0.0,
            midi_pitches,
            gate_secs,
            patch_flags,
            batch_size,
            n_out_samples,
            sample_rate,
        )?;
        let res = slot.eval_loss_from_device(self, d_cand_feats, ref_handle.d_ptr, None, &loss_jobs);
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

    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_losses_ex(
        &self,
        layer_jobs: &[GpuNoteJob],
        fixed_wavs: &[&[f32]],
        fixed_peaks: &[f32],
        fixed_raw_peaks: &[f32],
        mixes: &[CrossSidMixSpec],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let n_layers = layer_jobs.len();
        let n_mixes = mixes.len();
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
        if n_cands == 0 || n_mixes == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0
            || n_mixes != n_cands * n_samples
            || n_layers == 0
            || fixed_wavs.is_empty()
            || fixed_peaks.len() < fixed_wavs.len()
            || n_out_samples == 0
            || patch_flags.is_some_and(|pf| pf.len() < n_mixes)
        {
            return Err("Invalid arguments for GPU-native Cross-SID mix losses".to_string());
        }
        let fixed_len = fixed_wavs[0].len().min(n_out_samples);
        for fw in fixed_wavs {
            if fw.len().min(n_out_samples) != fixed_len {
                return Err("Inconsistent fixed_wav lengths for Cross-SID losses".to_string());
            }
        }
        for sp in mixes {
            if sp.layer_job_idx >= n_layers || sp.fixed_idx >= fixed_wavs.len() {
                return Err("CrossSidMixSpec index out of bounds".to_string());
            }
        }

        let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
            if optimal_fused_block_dim(n_layers) >= 2 {
                let mut keys: Vec<(u32, usize)> = layer_jobs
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
                    let mut perm = Vec::with_capacity(n_layers);
                    let mut inv = vec![0usize; n_layers];
                    for (sp, &(_, oi)) in keys.iter().enumerate() {
                        perm.push(oi);
                        inv[oi] = sp;
                    }
                    (Some(perm), inv)
                }
            } else {
                (None, Vec::new())
            };

        let fn_mix = self
            .fn_mix_layers
            .ok_or_else(|| "CUDA PTX lacks resid_fp_mix_layers_batch".to_string())?;
        let mut slot = self.acquire_slot()?;

        let (d_layer_wavs, d_layer_eps, d_layer_raw_pk) = slot.run_fused_to_device(
            self,
            layer_jobs,
            perm_opt.as_deref(),
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;

        let n_fixed = fixed_wavs.len();
        let total_fixed = n_fixed
            .checked_mul(fixed_len.max(1))
            .ok_or_else(|| "CUDA fixed_wavs buffer size overflow".to_string())?;
        let fixed_bytes = total_fixed
            .checked_mul(std::mem::size_of::<f32>())
            .ok_or_else(|| "CUDA fixed_wavs byte size overflow".to_string())?;
        let d_fixed = slot.dev_scratch.dry.ensure(&self.api, fixed_bytes)?;
        let mix_t0 = cuda_prof_enabled().then(Instant::now);
        if fixed_len > 0 {
            let dp = &mut slot.host_scratch.dry_pad;
            dp.resize_pinned(&self.api, total_fixed, 0.0);
            for (fi, fw) in fixed_wavs.iter().enumerate() {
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

        let mix_bytes_per_job = n_out_samples
            .max(1)
            .saturating_mul(std::mem::size_of::<f32>())
            .saturating_add(RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>());
        let mix_chunk_cap = (self.dynamic_scratch_budget_bytes() / mix_bytes_per_job.max(1)).clamp(1, 16384);
        let cands_per_chunk = (mix_chunk_cap / n_samples).max(1);
        let max_mix_chunk = cands_per_chunk * n_samples;
        let max_chunk_len = n_mixes.min(max_mix_chunk);
        let mix_samples_bytes = max_chunk_len
            .checked_mul(n_out_samples)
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

        let mut out_cand_losses = Vec::with_capacity(n_cands);
        let mut h_specs: Vec<MixSpecGpu> = Vec::with_capacity(max_chunk_len);
        let mut chunk_pitches: Vec<i32> = Vec::with_capacity(max_chunk_len);
        let mut chunk_gates: Vec<Option<f64>> = Vec::with_capacity(max_chunk_len);

        for (chunk_idx, chunk) in mixes.chunks(max_mix_chunk).enumerate() {
            let c_len = chunk.len();
            let cand_start = chunk_idx * cands_per_chunk;
            let chunk_cands = c_len / n_samples;
            let chunk_flags = patch_flags.map(|pf| {
                let off = chunk_idx * max_mix_chunk;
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
                    fixed_peak: fixed_peaks[sp.fixed_idx],
                    fixed_raw_peak: fixed_raw_peaks.get(sp.fixed_idx).copied().unwrap_or(0.0),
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
                let mut arg_nout = n_out_samples as i32;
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

            let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
                self,
                d_mix_out,
                d_mix_ep,
                d_mix_raw_pk,
                0.0,
                &chunk_pitches,
                &chunk_gates,
                chunk_flags,
                c_len,
                n_out_samples,
                sample_rate,
            )?;
            slot.host_scratch.loss_jobs.clear();
            append_loss_jobs_for_candidates(
                &ref_handle.ref_feats,
                &genomes[cand_start..cand_start + chunk_cands],
                sample_dyns,
                brightness,
                multispeed,
                include_fine_am,
                fast_f1_loss,
                None,
                &mut slot.host_scratch.loss_jobs,
            );
            let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);
            let res = slot.eval_loss_from_device(self, d_cand_feats, ref_handle.d_ptr, None, &loss_jobs);
            slot.host_scratch.loss_jobs = loss_jobs;
            res?;
            out_cand_losses.extend(reduce_note_losses_to_candidates(
                &slot.host_scratch.out_losses,
                &slot.host_scratch.out_weights,
                Some(&slot.host_scratch.out_fine_am),
                chunk_cands,
                n_samples,
            ));
        }

        Ok(out_cand_losses)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_dry_batch_to_vram(
        &self,
        jobs: &[GpuNoteJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
    ) -> Result<VramDryBuffer, String> {
        let batch_size = jobs.len();
        if batch_size == 0 || n_out_samples == 0 {
            return Err("Cannot render empty dry batch to VRAM".to_string());
        }
        let max_frames = n_frames.max(1);
        let sr = sample_rate.max(8000);
        let os = if aa_decimation { 4usize } else { 1usize };
        let synth_sr = sr * os as u32;
        let spf_dry = samples_per_frame.max(1) * os;
        let n_dry_samples = n_out_samples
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
            hs.rm.resize_pinned(&self.api, batch_size, 1.0);
            hs.n_frames.resize_pinned(&self.api, batch_size, max_frames as i32);
            for (i, job) in jobs.iter().enumerate() {
                let base = i * max_frames;
                let end = base + max_frames;
                pack_slice_padded(&mut hs.ctrl[base..end], &job.frame_ctrl, 0);
                pack_slice_padded(&mut hs.freq[base..end], &job.frame_freq, 0);
                pack_slice_padded(&mut hs.pw[base..end], &job.frame_pw, 0x0800);
                pack_slice_padded(&mut hs.ad[base..end], &job.frame_ad, 0);
                pack_slice_padded(&mut hs.sr[base..end], &job.frame_sr, 0);
                hs.flags[i] = if is_6581 { RESID_FLAG_IS_6581 } else { 0 };
                hs.rm[i] = job.ring_mod_ratio;
                hs.n_frames[i] = job.frame_ctrl.len().max(1).min(max_frames) as i32;
            }
        }

        let d_ctrl = slot.dev_scratch.ctrl.ensure(&self.api, total_frames)?;
        let d_freq = slot.dev_scratch.freq.ensure(&self.api, total_frames * 2)?;
        let d_pw = slot.dev_scratch.pw.ensure(&self.api, total_frames * 2)?;
        let d_ad = slot.dev_scratch.ad.ensure(&self.api, total_frames)?;
        let d_sr = slot.dev_scratch.sr.ensure(&self.api, total_frames)?;
        let d_flags = slot.dev_scratch.flags.ensure(&self.api, batch_size)?;
        let d_rm = slot.dev_scratch.rm.ensure(&self.api, batch_size * 4)?;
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
            self.htod_async(d_rm, hs.rm.as_ptr() as *const c_void, batch_size * 4, stream, "htod(rm)")?;
            self.htod_async(d_n_frames, hs.n_frames.as_ptr() as *const c_void, batch_size * 4, stream, "htod(n_frames)")?;

            let mut arg_t8580 = self.d_tables_8580;
            let mut arg_t6581 = self.d_tables_6581;
            let mut arg_ctrl = d_ctrl;
            let mut arg_freq = d_freq;
            let mut arg_pw = d_pw;
            let mut arg_ad = d_ad;
            let mut arg_sr = d_sr;
            let mut arg_flags = d_flags;
            let mut arg_rm = d_rm;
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
                (&mut arg_rm) as *mut CUdeviceptr as *mut c_void,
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
            let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;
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
            aa_decimation,
            env_peaks,
            _dry_buf: dry_buf,
            _ep_buf: ep_buf,
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_shared_filter_batch_ex(
        &self,
        dry_v1: &VramDryBuffer,
        dry_v2: &VramDryBuffer,
        dry_v3: Option<&VramDryBuffer>,
        shared_jobs: &[SharedFilterJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<Vec<f32>>, String> {
        let batch_size = shared_jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        if n_out_samples == 0 {
            return Ok(vec![Vec::new(); batch_size]);
        }
        for j in shared_jobs {
            if j.idx1 >= dry_v1.count || j.idx2 >= dry_v2.count {
                return Err("SharedFilterJob idx1/idx2 out of bounds".to_string());
            }
            if let (Some(i3), Some(d3)) = (j.idx3, dry_v3) {
                if i3 >= d3.count {
                    return Err("SharedFilterJob idx3 out of bounds".to_string());
                }
            }
        }
        let total_out = batch_size
            .checked_mul(n_out_samples)
            .ok_or_else(|| "CUDA shared filter output size overflow".to_string())?;
        let mut slot = self.acquire_slot()?;

        let (d_out, _, _) = slot.run_shared_filter_to_device(
            self,
            dry_v1.d_dry,
            dry_v2.d_dry,
            dry_v3.map_or(0, |d| d.d_dry),
            shared_jobs,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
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
            let s = i * n_out_samples;
            wavs.push(out_flat[s..s + n_out_samples].to_vec());
        }
        Ok(wavs)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_shared_filter_losses_batch(
        &self,
        dry_v1: &VramDryBuffer,
        dry_v2: &VramDryBuffer,
        dry_v3: Option<&VramDryBuffer>,
        shared_jobs: &[SharedFilterJob],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        patch_flags: Option<&[u32]>,
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
        brightness: f32,
        multispeed: u8,
        include_fine_am: bool,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let batch_size = shared_jobs.len();
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
        if n_cands == 0 || batch_size == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0 || batch_size != n_cands * n_samples || n_out_samples == 0 {
            return Err("Invalid arguments for shared-filter GPU loss batch".to_string());
        }
        for j in shared_jobs {
            if j.idx1 >= dry_v1.count || j.idx2 >= dry_v2.count {
                return Err("SharedFilterJob idx1/idx2 out of bounds".to_string());
            }
            if let (Some(i3), Some(d3)) = (j.idx3, dry_v3) {
                if i3 >= d3.count {
                    return Err("SharedFilterJob idx3 out of bounds".to_string());
                }
            }
        }

        let midi_pitches: Vec<i32> = shared_jobs.iter().map(|j| j.midi_pitch).collect();
        let gate_secs: Vec<Option<f64>> = shared_jobs.iter().map(|j| j.gate_sec).collect();

        let mut slot = self.acquire_slot()?;

        slot.host_scratch.loss_jobs.clear();
        append_loss_jobs_for_candidates(
            &ref_handle.ref_feats,
            genomes,
            sample_dyns,
            brightness,
            multispeed,
            include_fine_am,
            fast_f1_loss,
            None,
            &mut slot.host_scratch.loss_jobs,
        );
        let loss_jobs = std::mem::take(&mut slot.host_scratch.loss_jobs);

        let (d_out, d_ep, d_raw_pk) = slot.run_shared_filter_to_device(
            self,
            dry_v1.d_dry,
            dry_v2.d_dry,
            dry_v3.map_or(0, |d| d.d_dry),
            shared_jobs,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;

        let (d_cand_feats, _masks_buf) = slot.extract_features_to_device(
            self,
            d_out,
            d_ep,
            d_raw_pk,
            0.0,
            &midi_pitches,
            &gate_secs,
            patch_flags,
            batch_size,
            n_out_samples,
            sample_rate,
        )?;
        let res = slot.eval_loss_from_device(self, d_cand_feats, ref_handle.d_ptr, None, &loss_jobs);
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

    // ====================================================================
    // Phase 3B / 5B Public API: Linear-STFT Bank, Analytic 8580, GPU Drums
    // ====================================================================

    pub fn has_stft_bank_gpu(&self) -> bool {
        self.fn_extract_stft.is_some() && self.fn_mix_stft_loss.is_some()
    }

    pub fn has_analytic_filter_gpu(&self) -> bool {
        self.fn_extract_stft.is_some() && self.fn_analytic_filter_loss.is_some()
    }

    pub fn has_drum_loss_gpu(&self) -> bool {
        self.fn_eval_drum_loss.is_some()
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
            // Pass 4x-oversampled dry through filter-bypass (extfilt + 4x Butterworth AA)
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
                        grid_dim, 1, 1, block_dim, 1, 1, 0,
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

    #[allow(clippy::too_many_arguments)]
    pub fn render_jobs_to_stft_bank(
        &self,
        jobs: &[GpuNoteJob],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<VramStftBank, String> {
        let batch_size = jobs.len();
        if batch_size == 0 || n_out_samples == 0 {
            return Err("Cannot render empty jobs to STFT bank".to_string());
        }
        let sr = sample_rate.max(8000);
        let mut slot = self.acquire_slot()?;

        let (d_out, d_ep, d_raw_pk) = slot.run_fused_to_device(
            self,
            jobs,
            None,
            n_frames,
            samples_per_frame,
            n_out_samples,
            sr,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;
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
            slot.extract_stft_to_slot(self, d_out, batch_size, n_out_samples, sr)?;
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
            n_out_samples,
            has_extfilt: true,
            env_peaks,
            raw_stats,
            raw_peaks,
            _stft_buf: stft_buf,
            _rms_buf: rms_buf,
            _stats_buf: stats_buf,
        })
    }

    #[allow(clippy::too_many_arguments)]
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

    #[allow(clippy::too_many_arguments)]
    pub fn eval_stft_mix_losses_batch(
        &self,
        lib_bank: &VramStftBank,
        fixed_bank: &VramStftBank,
        mixes: &[CrossSidMixSpec],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        brightness: f32,
        multispeed: u8,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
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
            return Err("Invalid arguments or mismatched STFT banks for eval_stft_mix_losses_batch".to_string());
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
        let flags = if fast_f1_loss { 0x01u8 } else { 0u8 };
        let ms = multispeed.max(1);

        let masks_buf = {
            let mut mc = self
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            for c in 0..n_cands {
                let g = &genomes[c];
                for s in 0..n_samples {
                    let sp = &mixes[c * n_samples + s];
                    let g_k = (sp.layer_vol.clamp(1, 15) as f32) / 15.0;
                    let inv_gain = 1.0f32 / (sp.fixed_gain_sum + g_k).max(1e-6);
                    let mask_idx = mc.ensure_mask_index(sr, sp.midi_pitch)? as u32;
                    let vib_penalty = if fast_f1_loss {
                        0.0
                    } else {
                        analytic_mix_vib_penalty(&ref_handle.ref_feats[s], g, ms, sp.gate_sec)
                    };
                    let static_pitch_loss = (compute_genome_pitch_penalty(&ref_handle.ref_feats[s], g)
                        + compute_sustained_decay_extrapolation_penalty(&ref_handle.ref_feats[s], g)) as f32
                        + vib_penalty;
                    let vel_dyn = sample_dyns.get(s).copied().unwrap_or(1.0);
                    let fix_raw = fixed_bank.raw_peaks.get(sp.fixed_idx).copied().unwrap_or(0.0) * inv_gain;
                    let lib_raw_val = lib_bank.raw_peaks.get(sp.layer_job_idx).copied().unwrap_or(0.0);
                    let lib_raw = if lib_raw_val > 1.0 { lib_raw_val * g_k * inv_gain } else { 0.0 };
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
                        brightness,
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
                .and_then(|_| self.htod_async(d_specs, specs.as_ptr() as *const c_void, specs_bytes, stream, "htod(stft_specs)"))
                .and_then(|_| {
                    let mut arg_ls = lib_bank.d_stft;
                    let mut arg_lr = lib_bank.d_raw_stats;
                    let mut arg_fs = fixed_bank.d_stft;
                    let mut arg_fr = fixed_bank.d_raw_stats;
                    let mut arg_ref = ref_handle.d_ptr;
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
                            fn_mix_stft, n_mixes as u32, 1, 1, 256, 1, 1, 0,
                            stream, params.as_mut_ptr(), std::ptr::null_mut(),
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

    #[allow(clippy::too_many_arguments)]
    pub fn eval_analytic_8580_filter_grid_losses(
        &self,
        dry_bank: &VramStftBank,
        dry_indices: &[i32],
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        midi_pitches: &[i32],
        gate_secs: &[Option<f64>],
        ref_handle: &RefFeaturesHandle,
        genomes: &[SidGenome],
        sample_dyns: &[f32],
        n_frames: usize,
        peak_norm: bool,
        brightness: f32,
        multispeed: u8,
        fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        let n_jobs = filter_frames.len();
        let n_samples = ref_handle.len();
        let n_cands = genomes.len();
        if n_cands == 0 || n_jobs == 0 {
            return Ok(Vec::new());
        }
        if n_samples == 0
            || n_jobs != n_cands * n_samples
            || dry_indices.len() != n_jobs
            || midi_pitches.is_empty()
        {
            return Err("Invalid arguments for eval_analytic_8580_filter_grid_losses".to_string());
        }
        for &di in dry_indices {
            if di < 0 || (di as usize) >= dry_bank.count {
                return Err("dry_idx out of VramStftBank bounds".to_string());
            }
        }

        let fn_analytic = self
            .fn_analytic_filter_loss
            .ok_or_else(|| "CUDA PTX lacks resid_fp_analytic_filter_loss_batch".to_string())?;
        let sr = dry_bank.sample_rate;
        let max_filt_frames = n_frames.max(1);
        let total_filt_frames = n_jobs
            .checked_mul(max_filt_frames)
            .ok_or_else(|| "CUDA analytic filter frame count overflow".to_string())?;

        let mut slot = self.acquire_slot()?;

        {
            let hs = &mut slot.host_scratch;
            hs.cut.resize_pinned(&self.api, total_filt_frames, 0xFF);
            hs.res.resize_pinned(&self.api, total_filt_frames, 0);
            hs.fmode.resize_pinned(&self.api, total_filt_frames, 0x90);
            for (i, (cut, res, fmode, voice_filtered)) in filter_frames.iter().enumerate() {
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
        let mut flags = if fast_f1_loss { 0x01u8 } else { 0u8 };
        if !dry_bank.has_extfilt {
            flags |= 0x02u8;
        }
        if peak_norm {
            flags |= 0x04u8;
        }
        let ms = multispeed.max(1);

        let masks_buf = {
            let mut mc = self
                .masks
                .lock()
                .map_err(|_| "CUDA masks mutex poisoned".to_string())?;
            for c in 0..n_cands {
                let g = &genomes[c];
                for s in 0..n_samples {
                    let ji = c * n_samples + s;
                    let dry_idx = dry_indices[ji] as u32;
                    let pitch = midi_pitches.get(ji).copied().unwrap_or(midi_pitches[0]);
                    let gate_s = gate_secs.get(ji).copied().flatten();
                    let mask_idx = mc.ensure_mask_index(sr, pitch)? as u32;
                    let vib_penalty = if fast_f1_loss {
                        0.0
                    } else {
                        analytic_mix_vib_penalty(&ref_handle.ref_feats[s], g, ms, gate_s)
                    };
                    let static_pitch_loss = (compute_genome_pitch_penalty(&ref_handle.ref_feats[s], g)
                        + compute_sustained_decay_extrapolation_penalty(&ref_handle.ref_feats[s], g)) as f32
                        + vib_penalty;
                    let vel_dyn = sample_dyns.get(s).copied().unwrap_or(1.0);
                    let nf_j = filter_frames[ji].0.len().clamp(1, max_filt_frames) as i32;
                    jobs.push(AnalyticFilterJobGpu {
                        dry_idx,
                        filt_idx: ji as u32,
                        ref_idx: s as u32,
                        mask_idx,
                        vel_dyn,
                        brightness,
                        static_pitch_loss,
                        gate_sec: gate_s.map_or(-1.0f32, |v| v as f32),
                        env_peak: dry_bank.env_peaks[dry_idx as usize],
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
                    let mut arg_ds = dry_bank.d_stft;
                    let mut arg_dr = dry_bank.d_raw_stats;
                    let mut arg_cut = d_cut;
                    let mut arg_res = d_res;
                    let mut arg_fmode = d_fmode;
                    let mut arg_ref = ref_handle.d_ptr;
                    let mut arg_masks = d_masks;
                    let mut arg_jobs = d_jobs;
                    let mut arg_ol = d_out_losses;
                    let mut arg_ow = d_out_weights;
                    let mut arg_nj = n_jobs as i32;
                    let mut arg_mf = dry_bank.n_frames as i32;
                    let mut arg_bs = dry_bank.n_bins as i32;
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
                            fn_analytic, n_jobs as u32, 1, 1, 256, 1, 1, 0,
                            stream, params.as_mut_ptr(), std::ptr::null_mut(),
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
        let mut h = 0xcbf2_9ce4_8422_2325u64;
        for gr in &gpu_refs {
            let bytes = unsafe {
                std::slice::from_raw_parts(
                    gr as *const DrumRefFeaturesGpu as *const u8,
                    std::mem::size_of::<DrumRefFeaturesGpu>(),
                )
            };
            for &b in bytes {
                h ^= b as u64;
                h = h.wrapping_mul(0x0000_0100_0000_01b3u64);
            }
        }
        let flat_b: Vec<f32> = ref_feats.iter().map(|af| af.flatness_body).collect();

        let mut rc = self
            .refs
            .lock()
            .map_err(|_| "CUDA refs mutex poisoned".to_string())?;
        let seq = rc.next_seq();
        if let Some(slot) = rc
            .drum_ref_slots
            .iter_mut()
            .find(|s| s.hash == h && s.len == ref_feats.len() && s.sr == sr && s.n_samples == n_out_samples)
        {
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
        let refs_bytes = gpu_refs.len() * std::mem::size_of::<DrumRefFeaturesGpu>();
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
                self.api.check("cuStreamSynchronize(drum_refs)", sync_fn(std::ptr::null_mut()))?;
            } else {
                self.api.check("cuCtxSynchronize(drum_refs)", (self.api.cu_ctx_synchronize)())?;
            }
        }
        rc.drum_ref_slots.push(DrumRefSlotEntry {
            hash: h,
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

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_drum_losses_batch_ex(
        &self,
        jobs: &[GpuNoteJob],
        ref_handle: &RefDrumHandle,
        genomes: &[SidGenome],
        n_frames: usize,
        samples_per_frame: usize,
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<f32>, String> {
        let batch_size = jobs.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        let n_refs = ref_handle.len();
        if n_refs == 0 || (!genomes.is_empty() && genomes.len() != batch_size && genomes.len() * n_refs != batch_size) {
            return Err("Invalid arguments for render_fused_drum_losses_batch_ex".to_string());
        }

        let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
            if optimal_fused_block_dim(batch_size) >= 2 {
                let mut keys: Vec<(u32, usize)> = jobs.iter().enumerate().map(|(i, j)| (warp_sort_key(j), i)).collect();
                let sorted = keys.windows(2).all(|w| w[1].0 >= w[0].0);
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

        let mut slot = self.acquire_slot()?;

        let (d_out, _, _) = slot.run_fused_to_device(
            self,
            jobs,
            perm_opt.as_deref(),
            n_frames,
            samples_per_frame,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            peak_norm,
        )?;

        let mut drum_jobs = std::mem::take(&mut slot.host_scratch.drum_jobs);
        drum_jobs.clear();
        drum_jobs.reserve(batch_size);
        for j in 0..batch_size {
            let ref_idx = if n_refs == 1 { 0 } else { j % n_refs };
            let wav_idx = if perm_opt.is_some() { inv_perm[j] } else { j };
            let tonal_noise_pen = if genomes.is_empty() {
                0.0
            } else {
                let gi = if genomes.len() == batch_size { j } else { j / n_refs };
                compute_drum_tonal_noise_pen(ref_handle.ref_flat_b[ref_idx], &genomes[gi])
            };
            drum_jobs.push(DrumLossJobGpu {
                wav_idx: wav_idx as u32,
                ref_idx: ref_idx as u32,
                tonal_noise_pen,
                _pad: 0,
            });
        }
        let res = slot.eval_drum_loss_from_device(self, d_out, ref_handle, &drum_jobs, n_out_samples);
        slot.host_scratch.drum_jobs = drum_jobs;
        res
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_drum_filter_grid_losses_ex(
        &self,
        dry_wavs: &[&[f32]],
        dry_indices: &[i32],
        trim_f0_per_job: &[bool],
        ref_handle: &RefDrumHandle,
        genomes: &[SidGenome],
        n_frames: usize,
        samples_per_frame: usize,
        filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        n_out_samples: usize,
        sample_rate: u32,
        is_6581: bool,
        aa_decimation: bool,
        peak_norm: bool,
    ) -> Result<Vec<f32>, String> {
        let batch_size = filter_frames.len();
        if batch_size == 0 {
            return Ok(Vec::new());
        }
        let n_refs = ref_handle.len();
        if dry_wavs.is_empty()
            || dry_indices.len() != batch_size
            || n_refs == 0
            || (!genomes.is_empty() && genomes.len() != batch_size && genomes.len() * n_refs != batch_size)
        {
            return Err("Invalid arguments for apply_multi_dry_drum_filter_grid_losses_ex".to_string());
        }

        let mut slot = self.acquire_slot()?;

        let (d_out, _) = slot.run_filter_grid_to_device(
            self,
            dry_wavs,
            Some(dry_indices),
            Some(trim_f0_per_job),
            n_frames,
            samples_per_frame,
            filter_frames,
            n_out_samples,
            sample_rate,
            is_6581,
            aa_decimation,
            false,
            peak_norm,
        )?;

        let mut drum_jobs = std::mem::take(&mut slot.host_scratch.drum_jobs);
        drum_jobs.clear();
        drum_jobs.reserve(batch_size);
        for j in 0..batch_size {
            let ref_idx = if n_refs == 1 { 0 } else { j % n_refs };
            let tonal_noise_pen = if genomes.is_empty() {
                0.0
            } else {
                let gi = if genomes.len() == batch_size { j } else { j / n_refs };
                compute_drum_tonal_noise_pen(ref_handle.ref_flat_b[ref_idx], &genomes[gi])
            };
            drum_jobs.push(DrumLossJobGpu {
                wav_idx: j as u32,
                ref_idx: ref_idx as u32,
                tonal_noise_pen,
                _pad: 0,
            });
        }
        let res = slot.eval_drum_loss_from_device(self, d_out, ref_handle, &drum_jobs, n_out_samples);
        slot.host_scratch.drum_jobs = drum_jobs;
        res
    }
}
