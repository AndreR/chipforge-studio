use super::gt2_stepper::{
    build_ftbl_into, build_ptbl_into, Gt2FilterState, Gt2TableStepper, Gt2VoiceState,
    MAX_MOD_TBL_LEN,
};
use super::types::*;
use crate::resid_fp::{
    chip_tables, ButterworthLp4, ExternalFilterFp, FilterFp, SidFpSingleVoice, PAL_CLOCK_HZ,
};

#[derive(Clone, Copy, Debug)]
pub struct SynthNoteParams {
    pub midi_pitch: i32,
    pub gate_sec: f64,
    pub velocity_dyn: f64,
    pub voices_mode: i32,
}

impl SynthNoteParams {
    pub const fn new(
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
    ) -> Self {
        Self {
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
        }
    }
}

struct FilterFrameArrays<'a> {
    cut: &'a [u8],
    res: &'a [u8],
    fmode: &'a [u8],
}

struct VoiceFrameArrays<'a> {
    ctrl: &'a [u8],
    freq: &'a [u16],
    pw: &'a [u16],
    ad: &'a [u8],
    sr: &'a [u8],
}

pub struct FastGt2SidRenderer {
    pub sr: u32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub ms_scale: f64,
    pub eff_fps: f64,
    pub samples_per_frame: usize,
}

impl FastGt2SidRenderer {
    pub fn new(sample_rate: u32, is_6581: bool, multispeed: i32) -> Self {
        let sr = sample_rate.max(8000);
        let ms = multispeed.clamp(0, 16);
        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let eff_fps = PAL_FPS * ms_scale;
        let samples_per_frame = ((sr as f64 / eff_fps).round() as usize).max(16);

        // Warm up the static reSID-fp chip tables once
        let _ = chip_tables(is_6581);

        Self {
            sr,
            is_6581,
            multispeed: ms,
            ms_scale,
            eff_fps,
            samples_per_frame,
        }
    }

    pub fn build_temp_ptbl_static(genome: &SidGenome) -> (Vec<u8>, Vec<u8>) {
        let mut pt_l = [0u8; MAX_MOD_TBL_LEN];
        let mut pt_r = [0u8; MAX_MOD_TBL_LEN];
        let len = build_ptbl_into(genome, &mut pt_l, &mut pt_r);
        (pt_l[..len].to_vec(), pt_r[..len].to_vec())
    }

    pub fn build_temp_ftbl_static(fs: &FilterSpec, is_6581: bool, midi_pitch: i32) -> (Vec<u8>, Vec<u8>) {
        let mut ft_l = [0u8; MAX_MOD_TBL_LEN];
        let mut ft_r = [0u8; MAX_MOD_TBL_LEN];
        let len = build_ftbl_into(fs, is_6581, midi_pitch, &mut ft_l, &mut ft_r);
        (ft_l[..len].to_vec(), ft_r[..len].to_vec())
    }

    pub(crate) fn compute_filter_frames_raw(
        &self,
        fs: Option<&FilterSpec>,
        n_frames: usize,
        midi_pitch: i32,
    ) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        let fs = match fs {
            Some(f) if f.filt_enabled != 0 => f,
            _ => {
                return (
                    vec![0xFF; n_frames],
                    vec![0; n_frames],
                    vec![0x90; n_frames],
                );
            }
        };

        let f_res = fs.filt_res & 0x0F;
        let f_mask = fs.filt_voice_mask & 0x0F;
        let mut f_mode = fs.filt_mode & 0xF0;
        if (f_mode & 0x70) == 0 {
            f_mode = 0x90;
        } else {
            f_mode |= 0x80;
        }
        f_mode |= f_mask;
        let cut_floor: u8 = if self.is_6581 { 0x34 } else { 0x04 };
        let f_cut = apply_filter_keytrack(
            fs.filt_cutoff.clamp(cut_floor, 0xFF),
            midi_pitch,
            fs.filt_res,
            self.is_6581,
        )
        .clamp(cut_floor, 0xFF);

        if fs.ft_len == 0 && fs.filt_stage2_delay > 0 {
            let s1_bypass = (fs.filt_mode & 0x70) == 0;
            let s1_fmode = if s1_bypass { 0x00 } else { f_mode };
            let s2_bypass = (fs.filt_stage2_mode & 0x70) == 0;
            let s2_fmode = if s2_bypass { 0x00 } else { 0x80 | (fs.filt_stage2_mode & 0x70) | f_mask };
            let s2_res = (fs.filt_stage2_res_mask >> 4) & 0x0F;
            let s2_cut = apply_filter_keytrack(
                fs.filt_stage2_cutoff.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                self.is_6581,
            )
            .clamp(cut_floor, 0xFF);
            let delay_f = (fs.filt_stage2_delay as usize).clamp(1, 32).min(n_frames);
            let mut frame_cut = vec![f_cut; n_frames];
            let mut frame_res = vec![f_res; n_frames];
            let mut frame_fmode = vec![s1_fmode; n_frames];
            for f in delay_f..n_frames {
                frame_cut[f] = s2_cut;
                frame_res[f] = s2_res;
                frame_fmode[f] = s2_fmode;
            }
            return (frame_cut, frame_res, frame_fmode);
        }

        if fs.ft_len == 0 && fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
            let env_start = apply_filter_keytrack(
                fs.filt_env_start.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                self.is_6581,
            )
            .clamp(cut_floor, 0xFF) as i32;
            let env_step = fs.filt_env_step as i32;
            let sweep_n = (fs.filt_env_ticks as usize).clamp(1, 127).min(n_frames);
            let mut frame_cut = vec![f_cut; n_frames];
            for (f, dst) in frame_cut.iter_mut().take(sweep_n).enumerate() {
                *dst = (env_start + (f as i32) * env_step).clamp(0, 255) as u8;
            }
            return (frame_cut, vec![f_res; n_frames], vec![f_mode; n_frames]);
        }

        if fs.ft_len == 0
            && (fs.filt_env_ticks == 0 || fs.filt_env_delta == 0)
            && (fs.filt_lfo_ticks == 0 || fs.filt_lfo_speed == 0)
        {
            return (vec![f_cut; n_frames], vec![f_res; n_frames], vec![f_mode; n_frames]);
        }

        let mut ft_l = [0u8; MAX_MOD_TBL_LEN];
        let mut ft_r = [0u8; MAX_MOD_TBL_LEN];
        let ft_len = build_ftbl_into(fs, self.is_6581, midi_pitch, &mut ft_l, &mut ft_r);
        let mut fstate = Gt2FilterState {
            ft_ptr: if ft_len > 0 { 1 } else { 0 },
            filttime: 0,
            filt_cutoff: f_cut,
            filt_res: f_res,
            filt_mode: f_mode & 0xF0,
            filt_mask: f_mask,
            master_vol: 15,
            has_filter: true,
        };

        let mut frame_cut = Vec::with_capacity(n_frames);
        let mut frame_res = Vec::with_capacity(n_frames);
        let mut frame_fmode = Vec::with_capacity(n_frames);

        for _ in 0..n_frames {
            Gt2TableStepper::exec_ftbl(&mut fstate, &ft_l[..ft_len], &ft_r[..ft_len]);
            frame_cut.push(fstate.filt_cutoff);
            frame_res.push(fstate.filt_res);
            frame_fmode.push((fstate.filt_mode & 0xF0) | (fstate.filt_mask & 0x0F));
        }
        (frame_cut, frame_res, frame_fmode)
    }

    /// Apply exact reSID-fp `FilterFp` + `ExternalFilterFp` at half SID clock rate (492.6 kHz)
    /// to a normalized single-voice dry buffer. When `aa_decimation` is true, `dry_out` is
    /// expected at `4 * self.sr` and Stage 2 applies a 4th-order Butterworth LP before 4x decimation.
    fn apply_resid_fp_filter(
        &self,
        dry_out: &[f32],
        voice_is_filtered: bool,
        voice_bit: u8,
        frames: FilterFrameArrays<'_>,
        aa_decimation: bool,
    ) -> Vec<f32> {
        let FilterFrameArrays {
            cut: frame_cut,
            res: frame_res,
            fmode: frame_fmode,
        } = frames;
        let n = dry_out.len();
        if n == 0 {
            return Vec::new();
        }
        let os = if aa_decimation { 4usize } else { 1usize };
        let n_out = if aa_decimation { n / 4 } else { n };
        let mut out = vec![0.0f32; n_out];
        let mut aa_lp = if aa_decimation {
            Some(ButterworthLp4::for_decimation_4x(self.sr))
        } else {
            None
        };

        // Fast-path for MOS 8580 unfiltered voices: FilterFp is exact unity gain (1.0) with
        // voice_dc = 0.0, so bypass FilterFp::clock entirely and run only the 4-FLOP
        // ExternalFilterFp 1-pole LP/HP directly in normalized float scale (bit-exact to GPU).
        if !voice_is_filtered && !self.is_6581 {
            let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
            let mut extfilt = ExternalFilterFp::new(fclk);
            let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
            let mut cyc_acc = 0.0f64;
            for i in 0..n {
                cyc_acc += filter_cycles_per_sample;
                let n_cyc = (cyc_acc as u32).max(1);
                cyc_acc -= n_cyc as f64;
                let x0 = dry_out[i];
                let x1 = if i + 1 < n { dry_out[i + 1] } else { x0 };
                let inv_nc = 1.0f32 / (n_cyc as f32);
                let mut sum = 0.0f32;
                let step = (x1 - x0) * inv_nc;
                let mut v = x0;
                for _ in 0..n_cyc {
                    extfilt.clock(v);
                    sum += extfilt.output();
                    v += step;
                }
                let sample = sum * inv_nc;
                if let Some(ref mut lp) = aa_lp {
                    let y = lp.process(sample);
                    if (i & 3) == 3 {
                        let out_idx = i >> 2;
                        if out_idx < out.len() {
                            out[out_idx] = y;
                        }
                    }
                } else {
                    out[i] = sample;
                }
            }
            return out;
        }

        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let mut filter = FilterFp::new(self.is_6581, fclk);
        let mut extfilt = ExternalFilterFp::new(fclk);
        let voice_dc = chip_tables(self.is_6581).voice_dc;
        const FULL_SCALE: f32 = 2047.0 * 255.0;
        const INV_SCALE: f32 = 1.0 / FULL_SCALE;

        let spf = self.samples_per_frame.max(1) * os;
        let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
        let mut cyc_acc = 0.0f64;

        let mut prev_f = usize::MAX;
        let n_frames = frame_cut.len().max(1);

        if !voice_is_filtered {
            filter.write_res_filt(0x00);
            filter.write_mode_vol(0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
        } else {
            let vmask0 = if (frame_fmode[0] & 0x80) != 0 && (frame_fmode[0] & voice_bit) != 0 {
                0x01
            } else {
                0x00
            };
            filter.write_fc_lo(0x00);
            filter.write_fc_hi(frame_cut[0]);
            filter.write_res_filt((frame_res[0] << 4) | vmask0);
            filter.write_mode_vol((frame_fmode[0] & 0x70) | 0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
            prev_f = 0;
        }

        for i in 0..n {
            if voice_is_filtered {
                let f = (i / spf).min(n_frames - 1);
                if f != prev_f {
                    prev_f = f;
                    let vmask = if (frame_fmode[f] & 0x80) != 0 && (frame_fmode[f] & voice_bit) != 0 {
                        0x01
                    } else {
                        0x00
                    };
                    filter.write_fc_lo(0x00);
                    filter.write_fc_hi(frame_cut[f]);
                    filter.write_res_filt((frame_res[f] << 4) | vmask);
                    filter.write_mode_vol((frame_fmode[f] & 0x70) | 0x0F);
                }
            }

            cyc_acc += filter_cycles_per_sample;
            let n_cyc = (cyc_acc as u32).max(1);
            cyc_acc -= n_cyc as f64;

            let x0 = dry_out[i] * FULL_SCALE + voice_dc;
            let x1 = if i + 1 < n {
                dry_out[i + 1] * FULL_SCALE + voice_dc
            } else {
                x0
            };
            let inv_nc = 1.0 / (n_cyc as f32);
            let mut sum = 0.0f32;
            for c in 0..n_cyc {
                let t = (c as f32) * inv_nc;
                let v = x0 + (x1 - x0) * t;
                let fout = filter.clock(v, 0.0, 0.0, 0.0);
                extfilt.clock(fout);
                sum += extfilt.output();
            }
            let sample = (sum * inv_nc) * INV_SCALE;
            if let Some(ref mut lp) = aa_lp {
                let y = lp.process(sample);
                if (i & 3) == 3 {
                    let out_idx = i >> 2;
                    if out_idx < out.len() {
                        out[out_idx] = y;
                    }
                }
            } else {
                out[i] = sample;
            }
        }
        out
    }

    /// True MOS 8580 / 6581 single-SID 2/3-voice shared-filter mix:
    /// Sums all voices whose `$D417` bit (`voice_filt_mask` bits 0..2) is set BEFORE the single
    /// nonlinear `FilterFp` stage, while DRY voices (bit = 0) bypass directly into the SID mixer.
    pub fn apply_shared_single_sid_filter_ex(
        &self,
        dry_voices: &[(&[f32], f32)],
        n_frames: usize,
        shared_filter: Option<&FilterSpec>,
        voice_filt_mask: u8,
        aa_decimation: bool,
        midi_pitch: i32,
    ) -> Vec<f32> {
        let k = dry_voices.len().min(3);
        if k == 0 {
            return Vec::new();
        }
        let n = dry_voices[..k].iter().map(|(b, _)| b.len()).min().unwrap_or(0);
        if n == 0 {
            return Vec::new();
        }
        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let mut filter = FilterFp::new(self.is_6581, fclk);
        let mut extfilt = ExternalFilterFp::new(fclk);
        let voice_dc = chip_tables(self.is_6581).voice_dc;
        const FULL_SCALE: f32 = 2047.0 * 255.0;
        const INV_SCALE: f32 = 1.0 / FULL_SCALE;

        let gain_sum: f32 = dry_voices[..k].iter().map(|(_, g)| *g).sum::<f32>().max(1e-6);
        let inv_gain_sum = 1.0 / gain_sum;
        let gains: [f32; 3] = [
            if k > 0 { dry_voices[0].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
            if k > 1 { dry_voices[1].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
            if k > 2 { dry_voices[2].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
        ];
        let v_mask_active = voice_filt_mask & ((1u8 << k) - 1);
        let has_filter = shared_filter.is_some_and(|f| f.filt_enabled != 0) && v_mask_active != 0;

        let (frame_cut, frame_res, frame_fmode) = if has_filter {
            self.compute_filter_frames_raw(shared_filter, n_frames.max(1), midi_pitch)
        } else {
            (vec![0u8; 1], vec![0u8; 1], vec![0x00u8; 1])
        };

        let os = if aa_decimation { 4usize } else { 1usize };
        let spf = self.samples_per_frame.max(1) * os;
        let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
        let mut cyc_acc = 0.0f64;
        let n_out = if aa_decimation { n / 4 } else { n };
        let mut out = vec![0.0f32; n_out];
        let mut aa_lp = if aa_decimation {
            Some(ButterworthLp4::for_decimation_4x(self.sr))
        } else {
            None
        };

        let mut prev_f = usize::MAX;
        let n_fr = frame_cut.len().max(1);

        if !has_filter {
            filter.write_res_filt(0x00);
            filter.write_mode_vol(0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
        } else {
            let vmask0 = if (frame_fmode[0] & 0x80) != 0 { v_mask_active } else { 0x00 };
            filter.write_fc_lo(0x00);
            filter.write_fc_hi(frame_cut[0]);
            filter.write_res_filt((frame_res[0] << 4) | vmask0);
            filter.write_mode_vol((frame_fmode[0] & 0x70) | 0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
            prev_f = 0;
        }

        let b0 = dry_voices[0].0;
        let b1 = if k > 1 { dry_voices[1].0 } else { b0 };
        let b2 = if k > 2 { dry_voices[2].0 } else { b0 };

        for i in 0..n {
            if has_filter {
                let f = (i / spf).min(n_fr - 1);
                if f != prev_f {
                    prev_f = f;
                    let vmask = if (frame_fmode[f] & 0x80) != 0 { v_mask_active } else { 0x00 };
                    filter.write_fc_lo(0x00);
                    filter.write_fc_hi(frame_cut[f]);
                    filter.write_res_filt((frame_res[f] << 4) | vmask);
                    filter.write_mode_vol((frame_fmode[f] & 0x70) | 0x0F);
                }
            }

            cyc_acc += filter_cycles_per_sample;
            let n_cyc = (cyc_acc as u32).max(1);
            cyc_acc -= n_cyc as f64;

            let i1 = if i + 1 < n { i + 1 } else { i };
            let x0_0 = b0[i] * gains[0] + voice_dc;
            let x1_0 = b0[i1] * gains[0] + voice_dc;
            let x0_1 = if k > 1 { b1[i] * gains[1] } else { 0.0 };
            let x1_1 = if k > 1 { b1[i1] * gains[1] } else { 0.0 };
            let x0_2 = if k > 2 { b2[i] * gains[2] } else { 0.0 };
            let x1_2 = if k > 2 { b2[i1] * gains[2] } else { 0.0 };

            let inv_nc = 1.0 / (n_cyc as f32);
            let mut sum = 0.0f32;
            for c in 0..n_cyc {
                let t = (c as f32) * inv_nc;
                let v1 = x0_0 + (x1_0 - x0_0) * t;
                let v2 = x0_1 + (x1_1 - x0_1) * t;
                let v3 = x0_2 + (x1_2 - x0_2) * t;
                let fout = filter.clock(v1, v2, v3, 0.0);
                extfilt.clock(fout);
                sum += extfilt.output();
            }
            let sample = (sum * inv_nc) * INV_SCALE;
            if let Some(ref mut lp) = aa_lp {
                let y = lp.process(sample);
                if (i & 3) == 3 {
                    let out_idx = i >> 2;
                    if out_idx < out.len() {
                        out[out_idx] = y;
                    }
                }
            } else {
                out[i] = sample;
            }
        }
        out
    }

    /// Cycle-accurate reSID-fp dry synthesis from per-frame GT2 SID registers.
    fn synthesize_resid_fp_dry_from_frames(
        &self,
        frames: VoiceFrameArrays<'_>,
        n_samples: usize,
        spf: usize,
        voices_mode: i32,
        ring_mod_ratio: f64,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        let rm_ratio_start = if ring_mod_ratio > 0.01 { ring_mod_ratio } else { 1.0 };
        Self::synthesize_resid_fp_dry_from_frames_ex_inner(
            self.is_6581,
            self.sr,
            frames.ctrl,
            frames.freq,
            frames.pw,
            frames.ad,
            frames.sr,
            n_samples,
            spf,
            voices_mode,
            rm_ratio_start,
            0.0,
            0,
            aa_decimation,
        )
    }

    #[allow(clippy::too_many_arguments)]
    fn synthesize_resid_fp_dry_from_frames_ex_inner(
        is_6581: bool,
        sr_hz: u32,
        frame_ctrl: &[u8],
        frame_freq: &[u16],
        frame_pw: &[u16],
        frame_ad: &[u8],
        frame_sr: &[u8],
        n_samples: usize,
        spf: usize,
        voices_mode: i32,
        rm_ratio_start: f64,
        mod_ratio_end: f64,
        mod_sweep_ticks: u8,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        let synth_sr = if aa_decimation { sr_hz * 4 } else { sr_hz };
        let mut sid = SidFpSingleVoice::new(is_6581, synth_sr);
        let need_mod = frame_ctrl.iter().any(|&c| (c & 0x06) != 0);
        let has_mod_sweep = mod_sweep_ticks > 0 && mod_ratio_end > 0.01;

        let mut sid2 = if voices_mode >= 2 {
            Some(SidFpSingleVoice::new(is_6581, synth_sr))
        } else {
            None
        };
        let mut sid3 = if voices_mode >= 3 {
            Some(SidFpSingleVoice::new(is_6581, synth_sr))
        } else {
            None
        };

        let mut dry_out = vec![0.0f32; n_samples];
        let mut env_peak = 0.0f32;
        let mut idx = 0usize;

        for (f, &ctrl) in frame_ctrl.iter().enumerate() {
            let freq = frame_freq[f];
            let pw = frame_pw[f] & 0x0FFE; // GT2 masks PW_LO bit 0 (gplay.c:945)
            let ad = frame_ad[f];
            let sr = frame_sr[f];
            let rm_ratio = if has_mod_sweep {
                let t = ((f as f64) / (mod_sweep_ticks as f64)).clamp(0.0, 1.0);
                rm_ratio_start + (mod_ratio_end - rm_ratio_start) * t
            } else {
                rm_ratio_start
            };

            sid.env.write_attack_decay(ad);
            sid.env.write_sustain_release(sr);
            sid.wave.write_pw(pw);
            let has_sync = (ctrl & 0x02) != 0;
            if has_sync {
                // Hard-Sync (0x13/0x53 and combined Sync+Ringmod 0x17/0x57) resets Voice 1's phase
                // at mod_wave's overflow rate: mod_wave sets the audible fundamental pitch while
                // carrier wave shapes upper bell/metallic formants.
                let carrier_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
                sid.wave.write_freq(carrier_freq);
                sid.mod_wave.write_freq(freq);
            } else {
                sid.wave.write_freq(freq);
                if need_mod {
                    let mod_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
                    sid.mod_wave.write_freq(mod_freq);
                }
            }
            sid.write_control(ctrl);

            if let Some(ref mut s2) = sid2 {
                s2.env.write_attack_decay(ad);
                s2.env.write_sustain_release(sr);
                s2.wave.write_freq(((freq as f64) * 1.0028).round().clamp(1.0, 65535.0) as u16);
                s2.wave.write_pw((4096u16.saturating_sub(pw)).clamp(0x180, 0xE80));
                s2.write_control((ctrl & 0x0F) | 0x40);
            }
            if let Some(ref mut s3) = sid3 {
                s3.env.write_attack_decay(ad);
                s3.env.write_sustain_release(sr);
                s3.wave.write_freq(((freq as f64) * 0.9975).round().clamp(1.0, 65535.0) as u16);
                s3.wave.write_pw(pw);
                s3.write_control((ctrl & 0x0F) | 0x10);
            }

            let n_end = (idx + spf).min(n_samples);
            for dst in &mut dry_out[idx..n_end] {
                let (mut s, ep) = sid.render_sample_dry(need_mod);
                if ep > env_peak {
                    env_peak = ep;
                }
                if let Some(ref mut s2) = sid2 {
                    let (v2, _) = s2.render_sample_dry(false);
                    if let Some(ref mut s3) = sid3 {
                        let (v3, _) = s3.render_sample_dry(false);
                        s = 0.60 * s + 0.25 * v2 + 0.15 * v3;
                    } else {
                        s = 0.70 * s + 0.30 * v2;
                    }
                }
                *dst = s;
            }
            idx = n_end;
        }
        (dry_out, env_peak)
    }

    pub fn synthesize_prefilter_dry(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_ex(
            genome,
            SynthNoteParams::new(midi_pitch, gate_sec, velocity_dyn, voices_mode),
            trim_test_f0,
            false,
        )
    }

    pub fn synthesize_prefilter_dry_ex(
        &self,
        genome: &SidGenome,
        note: SynthNoteParams,
        trim_test_f0: bool,
        aa_decimation: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_detuned_ex(
            genome,
            note.midi_pitch,
            note.gate_sec,
            note.velocity_dyn,
            note.voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_detuned_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            detune_cents,
            aa_decimation,
            None,
        )
    }

    pub fn synthesize_prefilter_dry_with_len_ex(
        &self,
        genome: &SidGenome,
        note: SynthNoteParams,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_ex(
            genome,
            note.midi_pitch,
            note.gate_sec,
            note.velocity_dyn,
            note.voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
            min_total_sec,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn build_voice_frames(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        min_total_sec: Option<f64>,
        detune_cents: f32,
    ) -> VoiceFrameSequence {
        self.build_voice_frames_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            min_total_sec,
            None,
            detune_cents,
        )
    }

    #[inline]
    fn scale_sustain_nibble(base_s_idx: i32, velocity_dyn: f64) -> i32 {
        let min_s_floor = if base_s_idx >= 2 { 1 } else { 0 };
        ((base_s_idx as f64 * velocity_dyn + 0.5).floor() as i32)
            .min(base_s_idx)
            .max(min_s_floor)
    }

    #[inline]
    fn init_voice_gt2_state(
        genome: &SidGenome,
        midi_pitch: i32,
        velocity_dyn: f64,
        voices_mode: i32,
        pt_l: &mut [u8; MAX_MOD_TBL_LEN],
        pt_r: &mut [u8; MAX_MOD_TBL_LEN],
    ) -> (Gt2VoiceState, usize, Option<usize>, usize, bool) {
        let wt_len = (genome.wt_len as usize).min(16);
        let wt_loop = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
            Some(genome.wt_loop as usize)
        } else {
            None
        };
        let c_note = (midi_pitch - 12).clamp(0, 95);
        let freq = gt2_note_to_freq_word(c_note);
        let firstwave = genome.firstwave;
        // GT2 hardware cold-start parity (gplay.c:195: cptr->wave = 0): never invent a 0x41 pulse
        // when the wavetable lacks a concrete leading waveform (e.g. 0xF5/0xF6 ADSR-only rows).
        let init_wt_wave = if wt_len > 0 && (0x10..0xE0).contains(&genome.wt_wave[0]) {
            genome.wt_wave[0]
        } else {
            0x00
        };
        let wave = if firstwave >= 0xFE || firstwave == 0 {
            init_wt_wave
        } else {
            firstwave
        };
        let run_pulse_exec = genome_runs_pulse_exec(genome, init_wt_wave) || voices_mode >= 2;
        let pt_len = if run_pulse_exec {
            build_ptbl_into(genome, pt_l, pt_r)
        } else {
            0
        };
        let base_s_idx = ((genome.sr >> 4) & 0x0F) as i32;
        let base_r_idx = genome.sr & 0x0F;
        let scaled_s_idx = Self::scale_sustain_nibble(base_s_idx, velocity_dyn);
        let sr = ((scaled_s_idx as u8) << 4) | base_r_idx;

        let state = Gt2VoiceState {
            note: c_note,
            last_note: c_note,
            freq,
            target_freq: freq,
            wave,
            ad: genome.ad,
            sr,
            pulse: (initial_pulse_width(genome) & 0x0FFF) as u16,
            wt_ptr: 1,
            wavetime: 0,
            pt_ptr: 1,
            pulsetime: 0,
            st_ptr: 0,
            porta_speed: 0,
            vibtime: 0,
            vibdelay: genome.vibdelay,
            // GT2 StL sets bit 7 ($80) as calculated-vibrato flag; hardware strips it via & 0x7F (gplay.c:788).
            vib_cmp: genome.vib_cmp & 0x7F,
            vib_shift: genome.vib_shift.clamp(2, 7),
            has_stbl: genome_has_stbl(genome, genome.vibdelay),
            arp_offset: 0,
        };
        (state, wt_len, wt_loop, pt_len, run_pulse_exec)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn build_voice_frames_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
        detune_cents: f32,
    ) -> VoiceFrameSequence {
        let mut total_sec = if let Some(exact) = exact_total_sec {
            exact.clamp(gate_sec + 0.12, gate_sec + 0.45)
        } else {
            gate_sec + 0.45
        };
        if let Some(m) = min_total_sec {
            if m > total_sec {
                total_sec = m;
            }
        }
        let n_frames = ((total_sec * self.eff_fps).round() as usize).max(6);
        let raw_gt = genome.gatetimer;
        let no_gateoff = (raw_gt & 0x40) != 0;
        let gt_val = (raw_gt & 0x3F) as usize;
        let firstwave = genome.firstwave;
        let has_test_f0 = firstwave < 0xFE && (firstwave & 0x08) != 0;
        let raw_gate_frames = ((gate_sec * self.eff_fps).round() as usize).max(3);
        let eff_gate_frames = if no_gateoff {
            raw_gate_frames
        } else {
            raw_gate_frames.saturating_sub(gt_val).max(2)
        };
        let gate_frames = eff_gate_frames + if trim_test_f0 && has_test_f0 { 1 } else { 0 };

        let detune_ratio = if detune_cents.is_finite() && detune_cents.abs() > 1e-6 {
            Some(2.0f64.powf(detune_cents as f64 / 1200.0))
        } else {
            None
        };

        let mut pt_l = [0u8; MAX_MOD_TBL_LEN];
        let mut pt_r = [0u8; MAX_MOD_TBL_LEN];
        let (mut vstate, wt_len, wt_loop, pt_len, mut run_pulse_exec) =
            Self::init_voice_gt2_state(
                genome,
                midi_pitch,
                velocity_dyn,
                voices_mode,
                &mut pt_l,
                &mut pt_r,
            );
        let mut c_gate: u8 = 0xFF;

        let mut frame_ctrl = vec![0u8; n_frames];
        let mut frame_freq = vec![0u16; n_frames];
        let mut frame_pw = vec![0x0800u16; n_frames];
        let mut frame_ad = vec![vstate.ad; n_frames];
        let mut frame_sr = vec![0u8; n_frames];

        for f in 0..n_frames {
            if f >= gate_frames {
                c_gate = 0xFE;
            }
            if f == 0 {
                if firstwave >= 0xFE {
                    c_gate = firstwave;
                } else {
                    if firstwave > 0 {
                        vstate.wave = firstwave;
                        c_gate = 0xFF;
                    }
                    frame_ctrl[f] = vstate.wave & c_gate;
                    frame_freq[f] = apply_detune_freq(vstate.freq, detune_ratio);
                    frame_pw[f] = vstate.pulse & 0x0FFF;
                    frame_ad[f] = vstate.ad;
                    frame_sr[f] = vstate.sr;
                    continue;
                }
            }

            let step_res = Gt2TableStepper::step_voice_frame(
                &mut vstate,
                None,
                &genome.wt_wave[..wt_len],
                &genome.wt_note[..wt_len],
                wt_loop,
                None,
                &pt_l[..pt_len],
                &pt_r[..pt_len],
                0,
                run_pulse_exec,
            );
            if let Some(active) = step_res.ptbl_active {
                run_pulse_exec = active;
            }

            frame_ctrl[f] = vstate.wave & c_gate;
            frame_freq[f] = apply_detune_freq(vstate.freq, detune_ratio);
            frame_pw[f] = vstate.pulse & 0x0FFF;
            frame_ad[f] = vstate.ad;
            frame_sr[f] = vstate.sr;
        }

        VoiceFrameSequence {
            frame_ctrl,
            frame_freq,
            frame_pw,
            frame_ad,
            frame_sr,
            n_frames,
            has_test_f0,
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_with_len_detuned_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            detune_cents,
            aa_decimation,
            min_total_sec,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_with_len_detuned_exact_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        let vf = self.build_voice_frames_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            min_total_sec,
            exact_total_sec,
            detune_cents,
        );
        let spf = self.samples_per_frame;
        let os = if aa_decimation { 4usize } else { 1usize };
        let spf_dry = spf * os;
        let n_samples = vf.n_frames * spf_dry;

        let rm_ratio_start = if genome.ring_mod_ratio > 0.01 { genome.ring_mod_ratio as f64 } else { 1.0 };
        let (dry_out, env_peak) = Self::synthesize_resid_fp_dry_from_frames_ex_inner(
            self.is_6581,
            self.sr,
            &vf.frame_ctrl,
            &vf.frame_freq,
            &vf.frame_pw,
            &vf.frame_ad,
            &vf.frame_sr,
            n_samples,
            spf_dry,
            voices_mode,
            rm_ratio_start,
            genome.mod_ratio_end as f64,
            genome.mod_sweep_ticks,
            aa_decimation,
        );
        (dry_out, vf.n_frames, vf.has_test_f0, env_peak)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
    ) -> Vec<f32> {
        self.apply_filter_to_dry_ex_opt(
            dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            true,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex_opt(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
        peak_norm: bool,
    ) -> Vec<f32> {
        self.apply_filter_to_dry_ex_with_peak(
            dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            peak_norm,
        )
        .0
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex_with_peak(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
        peak_norm: bool,
    ) -> (Vec<f32>, f32) {
        let voice_bit = 1u8 << (role_ch & 0x07);
        let voice_is_filtered = section_filter.is_some_and(|sf| filter_is_active_for_voice_bit(sf, voice_bit));

        let (frame_cut, frame_res, frame_fmode) = if voice_is_filtered {
            self.compute_filter_frames_raw(section_filter, n_frames, midi_pitch)
        } else {
            (vec![0xFF; 1], vec![0; 1], vec![0x90; 1])
        };
        let mut out = self.apply_resid_fp_filter(
            dry_out,
            voice_is_filtered,
            voice_bit,
            FilterFrameArrays {
                cut: &frame_cut,
                res: &frame_res,
                fmode: &frame_fmode,
            },
            aa_decimation,
        );

        let n = out.len();
        let spf = self.samples_per_frame;
        if trim_test_f0 && has_test_f0 && n > spf {
            out.copy_within(spf..n, 0);
            for v in &mut out[n - spf..n] {
                *v = 0.0;
            }
        }

        let mut peak = 0.0f32;
        for &v in &out {
            let av = v.abs();
            if av > peak {
                peak = av;
            }
        }
        if peak_norm && peak > 1.0 {
            let inv = 1.0 / peak;
            for v in &mut out {
                *v *= inv;
            }
        }
        (out, peak)
    }

    /// Stateful single-voice channel synthesis across a sequence of
    /// `(t_start, gate_sec, genome, midi_pitch, velocity_dyn)` events:
    /// preserves continuous SID ADSR capacitor state across notes and applies
    /// exact GT2 Hard-Restart vs No-HR transitions.
    pub fn synthesize_channel_sequence_dry(
        &self,
        notes_seq: &[(f64, f64, &SidGenome, i32, f64)],
        total_sec: f64,
    ) -> Vec<f32> {
        let n_samp_req = ((total_sec * (self.sr as f64)).round() as usize).max(1);
        if notes_seq.is_empty() {
            return vec![0.0f32; n_samp_req];
        }

        let spf = self.samples_per_frame;
        let n_frames = ((n_samp_req as f64 / spf as f64).ceil() as usize).max(6);
        let n_samples = n_frames * spf;

        let mut sorted_notes = notes_seq.to_vec();
        sorted_notes.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));

        struct NoteWindow<'a> {
            start_f: usize,
            gate_off_f: usize,
            hr_start_f: usize,
            next_start_f: usize,
            genome: &'a SidGenome,
            midi_pitch: i32,
            dyn_val: f64,
        }

        let hr_cap = ((0.034 * PAL_FPS * self.ms_scale).ceil() as usize).max(1);
        let mut note_windows: Vec<NoteWindow<'_>> = Vec::with_capacity(sorted_notes.len());
        for (idx, &(t_start, gate_sec, genome, midi_pitch, dyn_val)) in sorted_notes.iter().enumerate() {
            let start_f = ((t_start * self.eff_fps).round() as isize).clamp(0, (n_frames - 1) as isize) as usize;
            let raw_gt = genome.gatetimer;
            let no_gateoff = (raw_gt & 0x40) != 0;
            let raw_gate_f = ((gate_sec * self.eff_fps).round() as usize).max(2);
            let (next_start_f, hr_start_f) = if idx + 1 < sorted_notes.len() {
                let nsf = ((sorted_notes[idx + 1].0 * self.eff_fps).round() as isize)
                    .clamp((start_f + 1) as isize, n_frames as isize) as usize;
                let next_gt = sorted_notes[idx + 1].2.gatetimer;
                let next_hr_len = if (next_gt & 0x40) != 0 {
                    0usize
                } else {
                    hr_cap
                };
                let hrsf = nsf.saturating_sub(next_hr_len.max(1)).max(start_f + 1);
                (nsf, hrsf)
            } else {
                (n_frames, n_frames)
            };
            let gate_off_f = if no_gateoff {
                next_start_f.min(start_f + raw_gate_f)
            } else {
                hr_start_f.min((start_f + raw_gate_f).saturating_sub(hr_cap).max(start_f + 1))
            };
            note_windows.push(NoteWindow {
                start_f,
                gate_off_f,
                hr_start_f,
                next_start_f,
                genome,
                midi_pitch,
                dyn_val,
            });
        }

        let mut frame_ctrl = vec![0u8; n_frames];
        let mut frame_freq = vec![gt2_note_to_freq_word(48); n_frames];
        let mut frame_pw = vec![0x0800u16; n_frames];
        let mut frame_ad = vec![0u8; n_frames];
        let mut frame_sr = vec![0u8; n_frames];

        let mut win_idx = 0usize;
        let mut cur_win: Option<&NoteWindow<'_>> = None;
        let mut c_rm_ratio = 1.498f64;
        let mut c_gate: u8 = 0xFE;
        let mut vstate = Gt2VoiceState {
            ad: 0x00,
            sr: 0x00,
            ..Gt2VoiceState::default()
        };
        let mut wt_len: usize = 0;
        let mut wt_wave = [0u8; 16];
        let mut wt_note = [0u8; 16];
        let mut wt_loop: Option<usize> = None;
        let mut pt_l = [0u8; MAX_MOD_TBL_LEN];
        let mut pt_r = [0u8; MAX_MOD_TBL_LEN];
        let mut pt_len: usize = 0;
        let mut run_pulse_exec = false;

        for f in 0..n_frames {
            while win_idx < note_windows.len() && f >= note_windows[win_idx].next_start_f {
                win_idx += 1;
            }
            if win_idx < note_windows.len() && f >= note_windows[win_idx].start_f {
                let nw = &note_windows[win_idx];
                if f == nw.start_f {
                    cur_win = Some(nw);
                    let genome = nw.genome;
                    wt_wave = genome.wt_wave;
                    wt_note = genome.wt_note;
                    let (new_state, wl, wloop, plen, run_p) = Self::init_voice_gt2_state(
                        genome,
                        nw.midi_pitch,
                        nw.dyn_val,
                        1,
                        &mut pt_l,
                        &mut pt_r,
                    );
                    vstate = new_state;
                    wt_len = wl;
                    wt_loop = wloop;
                    pt_len = plen;
                    run_pulse_exec = run_p;
                    c_gate = 0xFF;
                    c_rm_ratio = genome.ring_mod_ratio as f64;

                    let firstwave = genome.firstwave;
                    if firstwave >= 0xFE {
                        c_gate = firstwave;
                    } else {
                        if firstwave > 0 {
                            vstate.wave = firstwave;
                        }
                        frame_ctrl[f] = vstate.wave & c_gate;
                        frame_freq[f] = vstate.freq;
                        frame_pw[f] = vstate.pulse & 0x0FFF;
                        frame_ad[f] = vstate.ad;
                        frame_sr[f] = vstate.sr;
                        continue;
                    }
                }

                if let Some(cw) = cur_win {
                    if win_idx + 1 < note_windows.len() && f >= cw.hr_start_f && f < cw.next_start_f {
                        let next_gt = note_windows[win_idx + 1].genome.gatetimer;
                        c_gate = 0xFE;
                        if (next_gt & 0xC0) == 0 {
                            vstate.ad = 0x00;
                            vstate.sr = 0x00;
                        }
                        frame_ctrl[f] = vstate.wave & c_gate;
                        frame_freq[f] = vstate.freq;
                        frame_pw[f] = vstate.pulse & 0x0FFF;
                        frame_ad[f] = vstate.ad;
                        frame_sr[f] = vstate.sr;
                        continue;
                    }
                    if f >= cw.gate_off_f {
                        c_gate = 0xFE;
                    }
                }

                let step_res = Gt2TableStepper::step_voice_frame(
                    &mut vstate,
                    None,
                    &wt_wave[..wt_len],
                    &wt_note[..wt_len],
                    wt_loop,
                    None,
                    &pt_l[..pt_len],
                    &pt_r[..pt_len],
                    0,
                    run_pulse_exec,
                );
                if let Some(active) = step_res.ptbl_active {
                    run_pulse_exec = active;
                }
            }

            frame_ctrl[f] = vstate.wave & c_gate;
            frame_freq[f] = vstate.freq;
            frame_pw[f] = vstate.pulse & 0x0FFF;
            frame_ad[f] = vstate.ad;
            frame_sr[f] = vstate.sr;
        }

        let (mut dry_full, _) = self.synthesize_resid_fp_dry_from_frames(
            VoiceFrameArrays {
                ctrl: &frame_ctrl,
                freq: &frame_freq,
                pw: &frame_pw,
                ad: &frame_ad,
                sr: &frame_sr,
            },
            n_samples,
            spf,
            1,
            c_rm_ratio,
            false,
        );
        dry_full.resize(n_samp_req, 0.0);
        dry_full
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_raw(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
    ) -> (Vec<f32>, f32) {
        let (dry_out, n_frames, has_test_f0, env_peak) = self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            false,
            None,
            None,
        );
        let out = self.apply_filter_to_dry_ex_opt(
            &dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            genome.role_ch,
            trim_test_f0,
            false,
            midi_pitch,
            false,
        );
        (out, env_peak)
    }

    pub fn synthesize_genome(
        &self,
        genome: &SidGenome,
        note: SynthNoteParams,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_ex(
            genome,
            note,
            section_filter,
            trim_test_f0,
            false,
        )
    }

    pub fn synthesize_genome_ex(
        &self,
        genome: &SidGenome,
        note: SynthNoteParams,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_with_len_ex(
            genome,
            note.midi_pitch,
            note.gate_sec,
            note.velocity_dyn,
            note.voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_with_len_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            min_total_sec,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_exact_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32) {
        let (out, env_peak, _) = self.synthesize_genome_with_len_exact_ex_with_peak(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            min_total_sec,
            exact_total_sec,
        );
        (out, env_peak)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_exact_ex_with_peak(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32, f32) {
        let (dry_out, n_frames, has_test_f0, env_peak) = self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
            min_total_sec,
            exact_total_sec,
        );
        let (out, raw_peak) = self.apply_filter_to_dry_ex_with_peak(
            &dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            genome.role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            true,
        );
        (out, env_peak, raw_peak)
    }
}
