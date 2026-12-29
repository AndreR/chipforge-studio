use super::renderer::FastGt2SidRenderer;
use super::types::*;
use crate::resid_fp::{
    chip_tables, ButterworthLp4, EnvelopeGeneratorFp, ExternalFilterFp, FilterFp,
    WaveformGeneratorFp, PAL_CLOCK_HZ,
};
use crate::shared_opt::layer_vol_to_gain;

struct StatefulVoiceSlot {
    wave: WaveformGeneratorFp,
    env: EnvelopeGeneratorFp,
    mod_wave: WaveformGeneratorFp,
    use_mod: bool,
    mix_gain: f32,
}

impl StatefulVoiceSlot {
    fn new(is_6581: bool) -> Self {
        Self {
            wave: WaveformGeneratorFp::new(is_6581),
            env: EnvelopeGeneratorFp::new(is_6581),
            mod_wave: WaveformGeneratorFp::new(is_6581),
            use_mod: false,
            mix_gain: 1.0,
        }
    }
}

pub struct StatefulSidChip {
    is_6581: bool,
    voice_dc: f32,
    voices: [StatefulVoiceSlot; 3],
    filter: FilterFp,
    extfilt: ExternalFilterFp,
    voice_filters: [FilterFp; 3],
    voice_extfilts: [ExternalFilterFp; 3],
    voice_aa_filters: [ButterworthLp4; 3],
    quiescent_filter: FilterFp,
    quiescent_extfilt: ExternalFilterFp,
    quiescent_aa_filter: ButterworthLp4,
    last_voice: [f32; 3],
    last_raw_osc: [f32; 3],
    regs: [u8; 25],
    filter_cycle_gate: u8,
    cycle_accum: f64,
    cycles_per_sample: f64,
    cycles_per_sample_4x: f64,
    aa_decimation: bool,
    aa_filter: ButterworthLp4,
}

#[derive(Clone, Copy, Debug)]
pub struct SidVoiceRegs {
    pub ctrl: u8,
    pub freq: u16,
    pub pw: u16,
    pub ad: u8,
    pub sr: u8,
}

#[derive(Clone, Copy, Debug)]
pub struct SidSequenceRenderConfig {
    pub total_sec: f32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub aa_decimation: bool,
    pub sample_rate: u32,
}

impl StatefulSidChip {
    pub fn new(is_6581: bool, sample_rate: u32, aa_decimation: bool) -> Self {
        let sr_u32 = sample_rate.max(8000);
        let sr = sr_u32 as f64;
        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let voice_dc = chip_tables(is_6581).voice_dc;
        let mut filter = FilterFp::new(is_6581, fclk);
        filter.write_res_filt(0x00);
        filter.write_mode_vol(0x0F);
        let dc_out = filter.settle_dc(3.0 * voice_dc);
        let mut extfilt = ExternalFilterFp::new(fclk);
        extfilt.reset_with_dc(dc_out);

        let mut voice_filters = [
            FilterFp::new(is_6581, fclk),
            FilterFp::new(is_6581, fclk),
            FilterFp::new(is_6581, fclk),
        ];
        let mut voice_extfilts = [
            ExternalFilterFp::new(fclk),
            ExternalFilterFp::new(fclk),
            ExternalFilterFp::new(fclk),
        ];
        for vi in 0..3 {
            voice_filters[vi].write_res_filt(0x00);
            voice_filters[vi].write_mode_vol(0x0F);
            let v_dc_out = voice_filters[vi].settle_dc(3.0 * voice_dc);
            voice_extfilts[vi].reset_with_dc(v_dc_out);
        }

        let mut quiescent_filter = FilterFp::new(is_6581, fclk);
        quiescent_filter.write_res_filt(0x00);
        quiescent_filter.write_mode_vol(0x0F);
        let q_dc_out = quiescent_filter.settle_dc(3.0 * voice_dc);
        let mut quiescent_extfilt = ExternalFilterFp::new(fclk);
        quiescent_extfilt.reset_with_dc(q_dc_out);

        let mut regs = [0u8; 25];
        regs[24] = 0x0F;

        Self {
            is_6581,
            voice_dc,
            voices: [
                StatefulVoiceSlot::new(is_6581),
                StatefulVoiceSlot::new(is_6581),
                StatefulVoiceSlot::new(is_6581),
            ],
            filter,
            extfilt,
            voice_filters,
            voice_extfilts,
            voice_aa_filters: [
                ButterworthLp4::for_decimation_4x(sr_u32),
                ButterworthLp4::for_decimation_4x(sr_u32),
                ButterworthLp4::for_decimation_4x(sr_u32),
            ],
            quiescent_filter,
            quiescent_extfilt,
            quiescent_aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
            last_voice: [voice_dc; 3],
            last_raw_osc: [0.0; 3],
            regs,
            filter_cycle_gate: 0,
            cycle_accum: 0.0,
            cycles_per_sample: PAL_CLOCK_HZ / sr,
            cycles_per_sample_4x: PAL_CLOCK_HZ / (4.0 * sr),
            aa_decimation,
            aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
        }
    }

    /// Writes hardware SID voice registers ($D400-$D406) using cross-voice modulation `(v_idx + 2) % 3`.
    #[inline]
    pub fn write_hw_voice(&mut self, v_idx: usize, regs: SidVoiceRegs, mix_gain: f32) {
        let SidVoiceRegs {
            ctrl,
            freq,
            pw,
            ad,
            sr,
        } = regs;
        let mod_acc = self.voices[(v_idx + 2) % 3].wave.accumulator;
        let pw_masked = pw & 0x0FFE;
        let v = &mut self.voices[v_idx];
        v.env.write_attack_decay(ad);
        v.env.write_sustain_release(sr);
        v.wave.write_pw(pw_masked);
        v.wave.write_freq(freq);
        v.use_mod = false;
        v.mix_gain = mix_gain;
        v.wave.write_control_reg(mod_acc, ctrl);
        v.env.write_control_reg(ctrl);
        let base = v_idx * 7;
        let freq_bytes = freq.to_le_bytes();
        let pw_bytes = pw_masked.to_le_bytes();
        self.regs[base] = freq_bytes[0];
        self.regs[base + 1] = freq_bytes[1];
        self.regs[base + 2] = pw_bytes[0];
        self.regs[base + 3] = pw_bytes[1];
        self.regs[base + 4] = ctrl;
        self.regs[base + 5] = ad;
        self.regs[base + 6] = sr;
    }

    /// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`).
    #[inline]
    pub fn regs_snapshot(&self) -> [u8; 25] {
        self.regs
    }

    /// Returns the last control register byte written to hardware voice `v_idx`.
    #[inline]
    pub fn voice_ctrl(&self, v_idx: usize) -> u8 {
        if v_idx < 3 {
            self.regs[v_idx * 7 + 4]
        } else {
            0
        }
    }

    /// Writes shared chip filter & raw `$D418` register (`0x80` = `3 OFF`, `0x70` = HP/BP/LP, `0x0F` = master volume).
    /// Configures `filter`, all three positional `voice_filters`, and `quiescent_filter` identically so
    /// linear MOS 8580 satisfies `y_chip(t) = y_q(t) + sum_i y_i(t)` across live sweeps and `3 OFF` toggles.
    #[inline]
    pub fn write_hw_filter_d418(
        &mut self,
        filt_mask: u8,
        cut_lo: u8,
        cut_hi: u8,
        res: u8,
        d418: u8,
    ) {
        let mask3 = filt_mask & 0x07;
        let res4 = (res & 0x0F) << 4;
        let fc_lo3 = cut_lo & 0x07;
        let res_filt = res4 | mask3;
        self.regs[21] = fc_lo3;
        self.regs[22] = cut_hi;
        self.regs[23] = res_filt;
        self.regs[24] = d418;
        self.filter.write_fc_lo(fc_lo3);
        self.filter.write_fc_hi(cut_hi);
        self.filter.write_res_filt(res_filt);
        self.filter.write_mode_vol(d418);
        self.quiescent_filter.write_fc_lo(fc_lo3);
        self.quiescent_filter.write_fc_hi(cut_hi);
        self.quiescent_filter.write_res_filt(res_filt);
        self.quiescent_filter.write_mode_vol(d418);
        for vf in &mut self.voice_filters {
            vf.write_fc_lo(fc_lo3);
            vf.write_fc_hi(cut_hi);
            vf.write_res_filt(res_filt);
            vf.write_mode_vol(d418);
        }
    }

    /// Writes shared chip filter & master volume registers ($D415-$D418).
    /// Masks `fmode & 0x70` because GT2 FTBL encodes its command marker in bit `0x80` rather than `$D418` `3 OFF`.
    #[inline]
    pub fn write_hw_filter(
        &mut self,
        filt_mask: u8,
        cut_lo: u8,
        cut_hi: u8,
        res: u8,
        fmode: u8,
        master_vol: u8,
    ) {
        let d418 = (fmode & 0x70) | (master_vol & 0x0F);
        self.write_hw_filter_d418(filt_mask, cut_lo, cut_hi, res, d418);
    }

    /// Sets each voice's 23-bit noise LFSR shift register to a deterministic non-zero seed
    /// derived from `seed` and voice index.
    pub fn set_noise_lfsr_seed(&mut self, seed: u32) {
        let base = if seed == 0 { 0x7F_FFFF } else { seed };
        for (vi, voice) in self.voices.iter_mut().enumerate() {
            let mut s = base.wrapping_add((vi as u32).wrapping_mul(0x27_D4EB)) & 0x7F_FFFF;
            if s == 0 {
                s = 0x5A_5A5A;
            }
            voice.wave.shift_register = s;
            let mut ms = s ^ 0x3C_3C3C;
            if ms == 0 {
                ms = 0x3F_FFFF;
            }
            voice.mod_wave.shift_register = ms;
        }
    }

    /// Clocks the chip silently for `n_samples` (with gates off) to settle 6581 `ExternalFilterFp`
    /// coupling capacitors across all filter taps before Tick 0.
    pub fn preroll_silent_samples(&mut self, n_samples: usize) {
        for _ in 0..n_samples {
            let _ = self.render_sample_with_voices_inner::<true, true>();
        }
    }

    #[inline]
    fn write_voice_frame(
        &mut self,
        v_idx: usize,
        regs: SidVoiceRegs,
        mod_freq: u16,
        use_mod: bool,
        mix_gain: f32,
    ) {
        let SidVoiceRegs {
            ctrl,
            freq,
            pw,
            ad,
            sr,
        } = regs;
        let pw_masked = pw & 0x0FFE;
        let v = &mut self.voices[v_idx];
        v.env.write_attack_decay(ad);
        v.env.write_sustain_release(sr);
        v.wave.write_pw(pw_masked);
        v.wave.write_freq(freq);
        if use_mod {
            v.mod_wave.write_freq(mod_freq);
        }
        v.use_mod = use_mod;
        v.mix_gain = mix_gain;
        v.wave.write_control_reg(v.mod_wave.accumulator, ctrl);
        v.env.write_control_reg(ctrl);
        let base = v_idx * 7;
        let freq_bytes = freq.to_le_bytes();
        let pw_bytes = pw_masked.to_le_bytes();
        self.regs[base] = freq_bytes[0];
        self.regs[base + 1] = freq_bytes[1];
        self.regs[base + 2] = pw_bytes[0];
        self.regs[base + 3] = pw_bytes[1];
        self.regs[base + 4] = ctrl;
        self.regs[base + 5] = ad;
        self.regs[base + 6] = sr;
    }

    #[inline]
    fn write_filter(&mut self, filt_mask: u8, cut: u8, res: u8, fmode: u8) {
        if filt_mask == 0 {
            self.write_hw_filter(0, 0, cut, res, fmode, 0x0F);
        } else {
            self.write_hw_filter(filt_mask, 0, cut, res, fmode, 0x0F);
        }
    }

    #[inline]
    fn clock_boxcar_step_inner<const HW_MOD: bool, const TRACK_VOICE_FILT: bool>(
        &mut self,
        cycles_step: f64,
    ) -> (f32, [f32; 3], f32) {
        self.cycle_accum += cycles_step;
        let n_cycles = self.cycle_accum as u32;
        self.cycle_accum -= n_cycles as f64;

        let mut acc_out = 0.0f32;
        let mut acc_v_out = [0.0f32; 3];
        let mut acc_q_out = 0.0f32;
        let mut out_count = 0u32;
        let vdc = self.voice_dc;

        for _ in 0..n_cycles {
            let mut cur_v = [vdc; 3];
            if HW_MOD {
                let mut msb_risings = [false; 3];
                for vi in 0..3 {
                    let v = &mut self.voices[vi];
                    v.env.clock();
                    v.wave.clock();
                    msb_risings[vi] = v.wave.msb_rising;
                }
                for (vi, v) in self.voices.iter_mut().enumerate() {
                    let mod_vi = (vi + 2) % 3;
                    if v.wave.sync && msb_risings[mod_vi] {
                        v.wave.accumulator = 0;
                    }
                }
                for (vi, dst) in cur_v.iter_mut().enumerate() {
                    let mod_acc = self.voices[(vi + 2) % 3].wave.accumulator;
                    let v = &mut self.voices[vi];
                    let wave_out = v.wave.output(mod_acc);
                    let raw = wave_out * v.env.output() * v.mix_gain;
                    *dst = raw + vdc;
                    self.last_raw_osc[vi] = if v.wave.waveform != 0 {
                        (wave_out / 2048.0).clamp(-1.0, 1.0)
                    } else if !v.wave.test {
                        (((v.wave.accumulator >> 12) as f32) / 2048.0) - 1.0
                    } else {
                        0.0
                    };
                }
            } else {
                for vi in 0..3 {
                    let v = &mut self.voices[vi];
                    v.env.clock();
                    v.wave.clock();
                    if v.use_mod {
                        v.mod_wave.clock();
                        if v.mod_wave.msb_rising && v.wave.sync {
                            v.wave.accumulator = 0;
                        }
                    }
                    let wave_out = v.wave.output(v.mod_wave.accumulator);
                    let raw = wave_out * v.env.output() * v.mix_gain;
                    cur_v[vi] = raw + vdc;
                    self.last_raw_osc[vi] = if v.wave.waveform != 0 {
                        (wave_out / 2048.0).clamp(-1.0, 1.0)
                    } else if !v.wave.test {
                        (((v.wave.accumulator >> 12) as f32) / 2048.0) - 1.0
                    } else {
                        0.0
                    };
                }
            }

            let gate = self.filter_cycle_gate;
            self.filter_cycle_gate = gate.wrapping_add(1);
            if (gate & 1) != 0 {
                let avg0 = (self.last_voice[0] + cur_v[0]) * 0.5;
                let avg1 = (self.last_voice[1] + cur_v[1]) * 0.5;
                let avg2 = (self.last_voice[2] + cur_v[2]) * 0.5;
                let f_out = self.filter.clock(avg0, avg1, avg2, 0.0);
                self.extfilt.clock(f_out);
                acc_out += self.extfilt.output();
                out_count += 1;
                if TRACK_VOICE_FILT {
                    let qf_out = self.quiescent_filter.clock(vdc, vdc, vdc, 0.0);
                    self.quiescent_extfilt.clock(qf_out);
                    acc_q_out += self.quiescent_extfilt.output();

                    let vf0 = self.voice_filters[0].clock(avg0, vdc, vdc, 0.0);
                    self.voice_extfilts[0].clock(vf0);
                    acc_v_out[0] += self.voice_extfilts[0].output();

                    let vf1 = self.voice_filters[1].clock(vdc, avg1, vdc, 0.0);
                    self.voice_extfilts[1].clock(vf1);
                    acc_v_out[1] += self.voice_extfilts[1].output();

                    let vf2 = self.voice_filters[2].clock(vdc, vdc, avg2, 0.0);
                    self.voice_extfilts[2].clock(vf2);
                    acc_v_out[2] += self.voice_extfilts[2].output();
                }
            }
            self.last_voice = cur_v;
        }

        const NORM: f32 = 1.0 / (2047.0 * 255.0);
        if out_count > 0 {
            let inv = NORM / (out_count as f32);
            if TRACK_VOICE_FILT {
                let q = acc_q_out * inv;
                let v_filt = [
                    acc_v_out[0] * inv,
                    acc_v_out[1] * inv,
                    acc_v_out[2] * inv,
                ];
                (acc_out * inv, v_filt, q)
            } else {
                (acc_out * inv, [0.0; 3], 0.0)
            }
        } else if TRACK_VOICE_FILT {
            let q = self.quiescent_extfilt.output() * NORM;
            let v_filt = std::array::from_fn(|vi| self.voice_extfilts[vi].output() * NORM);
            (self.extfilt.output() * NORM, v_filt, q)
        } else {
            (self.extfilt.output() * NORM, [0.0; 3], 0.0)
        }
    }

    #[inline]
    fn render_sample_with_voices_inner<const HW_MOD: bool, const TRACK_VOICE_FILT: bool>(
        &mut self,
    ) -> (f32, [f32; 3], [f32; 3], f32) {
        let _ = self.is_6581;
        let (out, v_filt, q_out) = if !self.aa_decimation {
            self.clock_boxcar_step_inner::<HW_MOD, TRACK_VOICE_FILT>(self.cycles_per_sample)
        } else {
            let mut acc = 0.0f32;
            let mut acc_vf = [0.0f32; 3];
            let mut acc_q = 0.0f32;
            for _ in 0..4 {
                let (s, vf, q) =
                    self.clock_boxcar_step_inner::<HW_MOD, TRACK_VOICE_FILT>(self.cycles_per_sample_4x);
                acc = self.aa_filter.process(s);
                if TRACK_VOICE_FILT {
                    acc_q = self.quiescent_aa_filter.process(q);
                    for vi in 0..3 {
                        acc_vf[vi] = self.voice_aa_filters[vi].process(vf[vi]);
                    }
                }
            }
            (acc, acc_vf, acc_q)
        };
        let norm = 1.0f32 / (2047.0 * 255.0);
        let vdc = self.voice_dc;
        let voices = [
            ((self.last_voice[0] - vdc) * norm).clamp(-1.0, 1.0),
            ((self.last_voice[1] - vdc) * norm).clamp(-1.0, 1.0),
            ((self.last_voice[2] - vdc) * norm).clamp(-1.0, 1.0),
        ];
        (out, voices, v_filt, q_out)
    }

    #[inline]
    fn render_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
        let (out, voices, _, _) = self.render_sample_with_voices_inner::<false, false>();
        (out, voices)
    }

    #[inline]
    fn apply_modulator_scope_taps(&self, voices: &mut [f32; 3]) {
        for vi in 0..3 {
            let next_vi = (vi + 1) % 3;
            let next_ctrl = self.regs[next_vi * 7 + 4];
            let next_needs_mod = (next_ctrl & 0x02) != 0 || (next_ctrl & 0x14) == 0x14;
            if next_needs_mod
                && self.voices[next_vi].env.output() > 0.0
                && (self.voices[vi].env.output() <= 0.0 || self.voices[vi].mix_gain <= 0.0)
            {
                voices[vi] = (self.last_raw_osc[vi] * 0.5).clamp(-1.0, 1.0);
            }
        }
    }

    /// Renders one output sample plus 3 pre-filter per-voice taps using true hardware cross-voice sync/ringmod.
    /// Silent or muted voices actively modulating their neighbor `(vi + 1) % 3` expose their live raw oscillator tap.
    #[inline]
    pub fn render_hw_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
        let (out, mut voices, _, _) = self.render_sample_with_voices_inner::<true, false>();
        self.apply_modulator_scope_taps(&mut voices);
        (out, voices)
    }

    /// Renders one output sample, 3 pre-filter per-voice scope taps, and 3 post-filter/post-MV per-voice mix taps.
    #[inline]
    pub fn render_hw_sample_with_voices_and_filtered(&mut self) -> (f32, [f32; 3], [f32; 3]) {
        let (out, mut pre_voices, post_voices, _) =
            self.render_sample_with_voices_inner::<true, true>();
        self.apply_modulator_scope_taps(&mut pre_voices);
        (out, pre_voices, post_voices)
    }

    /// Renders one diagnostic sample with raw physical taps:
    /// `(chip_out, raw_pre_voices, post_solo_voices, quiescent_out)`.
    /// Unlike `render_hw_sample_with_voices*`, this does NOT inject synthetic modulator scope taps,
    /// so silent modulators (`env == 0` or `mix_gain == 0`) report `raw_pre_voices[vi] == 0.0`,
    /// and subtracts live `quiescent_out` from each positional voice filter output.
    #[inline]
    pub fn render_hw_sample_diagnostic(&mut self) -> (f32, [f32; 3], [f32; 3], f32) {
        let (out, pre_voices, raw_post_voices, q) =
            self.render_sample_with_voices_inner::<true, true>();
        let post_solo = [
            raw_post_voices[0] - q,
            raw_post_voices[1] - q,
            raw_post_voices[2] - q,
        ];
        (out, pre_voices, post_solo, q)
    }
}

struct AssignedSequenceNote {
    start_f: usize,
    seq_id: usize,
    tier_idx: usize,
    layer_count: usize,
    voices_per_chip: usize,
    target_chip: usize,
    same_chip: bool,
    primary_voice: usize,
    steal_end_f: [usize; 3],
    next_hr_len: [usize; 3],
    next_hr_wipe: [bool; 3],
    midi_pitch: i32,
    gate_sec: f64,
    velocity_dyn: f64,
}

struct NoteLayerFrames {
    vf: VoiceFrameSequence,
    has_filter: bool,
    voice_bit: u8,
    f_cut: Vec<u8>,
    f_res: Vec<u8>,
    f_mode: Vec<u8>,
    uses_mod: bool,
    rm_ratio: f64,
    vol: u8,
}

#[derive(Clone, Copy)]
struct ActiveSlotRef {
    note_idx: usize,
    layer_idx: usize,
    unison_role: u8, // 0 = main/1V, 1 = 2V/3V subvoice 1, 2 = 3V subvoice 2, 3 = silenced spare
}

fn collect_valid_sequence_notes<'a>(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    notes: &'a [SidSequenceNote],
    n_ticks: usize,
    eff_fps: f64,
) -> (usize, Vec<(usize, usize, usize, &'a SidSequenceNote)>) {
    let mut num_chips = 1usize;
    let mut valid_notes: Vec<(usize, usize, usize, &'a SidSequenceNote)> = Vec::new();
    for (orig_idx, n) in notes.iter().enumerate() {
        if n.tier_index < 0 || !n.start_sec.is_finite() || !n.gate_sec.is_finite() || n.gate_sec <= 0.0 {
            continue;
        }
        let t_idx = n.tier_index as usize;
        if t_idx >= tiers.len() {
            continue;
        }
        let tier = &tiers[t_idx];
        let lo = tier.layer_offset as usize;
        let lc = (tier.layer_count as usize).clamp(1, 3);
        if lo + lc > layers.len() {
            continue;
        }
        let same_chip = tier.is_same_chip != 0 || lc == 1;
        let tc = (tier.target_chip as usize).min(2);
        let needed_chips = if same_chip { tc + 1 } else { lc };
        if needed_chips > num_chips {
            num_chips = needed_chips;
        }
        let start_f = ((n.start_sec.max(0.0) as f64) * eff_fps).round() as isize;
        if start_f < 0 || (start_f as usize) >= n_ticks {
            continue;
        }
        valid_notes.push((start_f as usize, orig_idx, t_idx, n));
    }
    valid_notes.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
    (num_chips, valid_notes)
}

fn allocate_sequence_voice_slots(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    valid_notes: &[(usize, usize, usize, &SidSequenceNote)],
    n_ticks: usize,
    eff_fps: f64,
    ms_scale: f64,
) -> Vec<AssignedSequenceNote> {
    let hr_cap = ((0.034 * PAL_FPS * ms_scale).ceil() as usize).max(1);
    let mut slot_last_note: [Option<usize>; 3] = [None, None, None];
    let mut slot_gate_off_f: [usize; 3] = [0, 0, 0];
    let mut slot_last_seq: [usize; 3] = [0, 0, 0];
    let mut seq_counter = 1usize;

    let mut assigned: Vec<AssignedSequenceNote> = Vec::with_capacity(valid_notes.len());
    for &(start_f, _, t_idx, n) in valid_notes {
        let tier = &tiers[t_idx];
        let lc = (tier.layer_count as usize).clamp(1, 3);
        let vp = (tier.voices_per_chip as usize).clamp(1, 3);
        let same_chip = tier.is_same_chip != 0 || lc == 1;
        let tc = if same_chip {
            (tier.target_chip as usize).min(2)
        } else {
            0
        };

        let primary_v = if vp >= 2 {
            0
        } else if (0..=2).contains(&n.channel) {
            n.channel as usize
        } else {
            let mut best_v = 0usize;
            let mut best_released = false;
            let mut best_go = usize::MAX;
            let mut best_seq = usize::MAX;
            for v in 0..3 {
                let is_rel = slot_gate_off_f[v] <= start_f;
                let cmp_better = if slot_last_note[v].is_none() {
                    !best_released || best_go > 0 || v < best_v
                } else if is_rel != best_released {
                    is_rel
                } else {
                    (slot_last_seq[v], slot_gate_off_f[v]) < (best_seq, best_go)
                };
                if v == 0 || cmp_better {
                    best_v = v;
                    best_released = is_rel;
                    best_go = slot_gate_off_f[v];
                    best_seq = slot_last_seq[v];
                }
            }
            best_v
        };

        let first_layer = &layers[tier.layer_offset as usize];
        let next_gt = first_layer.genome.gatetimer;
        let need_hr = (next_gt & 0xC0) == 0;
        let hr_len = if need_hr { hr_cap } else { 0 };

        let cur_idx = assigned.len();
        let raw_gate_f = (((n.gate_sec as f64) * eff_fps).round() as usize).max(3);
        let eff_gate_f = if (next_gt & 0x40) != 0 {
            raw_gate_f
        } else {
            raw_gate_f.saturating_sub((next_gt & 0x3F) as usize).max(2)
        };
        let gate_off_est = start_f + eff_gate_f;

        let slot_range = if vp >= 2 { 0..vp } else { primary_v..(primary_v + 1) };
        for sv in slot_range {
            if let Some(prev_idx) = slot_last_note[sv] {
                let prev = &mut assigned[prev_idx];
                if start_f < prev.steal_end_f[sv] {
                    prev.steal_end_f[sv] = start_f;
                    prev.next_hr_len[sv] = hr_len;
                    prev.next_hr_wipe[sv] = need_hr;
                }
            }
            slot_last_note[sv] = Some(cur_idx);
            slot_gate_off_f[sv] = gate_off_est;
            slot_last_seq[sv] = seq_counter;
        }
        seq_counter += 1;

        assigned.push(AssignedSequenceNote {
            start_f,
            seq_id: seq_counter - 1,
            tier_idx: t_idx,
            layer_count: lc,
            voices_per_chip: vp,
            target_chip: tc,
            same_chip,
            primary_voice: primary_v,
            steal_end_f: [n_ticks, n_ticks, n_ticks],
            next_hr_len: [0, 0, 0],
            next_hr_wipe: [false, false, false],
            midi_pitch: n.midi_pitch,
            gate_sec: n.gate_sec as f64,
            velocity_dyn: (n.velocity_dyn as f64).clamp(0.05, 1.5),
        });
    }
    assigned
}

fn build_sequence_layer_frames(
    renderer: &FastGt2SidRenderer,
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    assigned: &[AssignedSequenceNote],
    n_ticks: usize,
) -> Vec<Vec<NoteLayerFrames>> {
    let eff_fps = renderer.eff_fps;
    let mut note_layers = Vec::with_capacity(assigned.len());
    for an in assigned {
        let tier = &tiers[an.tier_idx];
        let lo = tier.layer_offset as usize;
        let max_end_f = if an.voices_per_chip >= 2 {
            an.steal_end_f[0..an.voices_per_chip]
                .iter()
                .copied()
                .max()
                .unwrap_or(n_ticks)
        } else {
            an.steal_end_f[an.primary_voice]
        };
        let span_f = max_end_f.saturating_sub(an.start_f).max(1);
        let min_sec = (span_f as f64) / eff_fps + 0.05;

        let mut per_chip = Vec::with_capacity(an.layer_count);
        for k in 0..an.layer_count {
            let lspec = &layers[lo + k];
            let vf = renderer.build_voice_frames(
                &lspec.genome,
                an.midi_pitch,
                an.gate_sec,
                an.velocity_dyn,
                an.voices_per_chip as i32,
                false,
                Some(min_sec),
                lspec.detune_cents,
            );
            let voice_bit = 1u8 << (lspec.genome.role_ch & 0x07);
            let has_filter = filter_is_active_for_voice_bit(&lspec.filter, voice_bit);
            let (f_cut, f_res, f_mode) = if has_filter {
                renderer.compute_filter_frames_raw(
                    Some(&lspec.filter),
                    span_f.max(vf.n_frames),
                    an.midi_pitch,
                )
            } else {
                (Vec::new(), Vec::new(), Vec::new())
            };
            let rm_ratio = if lspec.genome.ring_mod_ratio > 0.01 {
                lspec.genome.ring_mod_ratio as f64
            } else {
                1.0
            };
            per_chip.push(NoteLayerFrames {
                vf,
                has_filter,
                voice_bit,
                f_cut,
                f_res,
                f_mode,
                uses_mod: genome_uses_mod_flag(&lspec.genome),
                rm_ratio,
                vol: lspec.vol.clamp(1, 15),
            });
        }
        note_layers.push(per_chip);
    }
    note_layers
}

type RenderedSequenceChips = (Vec<Vec<f32>>, Vec<Vec<i16>>, Vec<u8>, Vec<bool>);

#[allow(clippy::too_many_arguments)]
fn render_sequence_chips(
    num_chips: usize,
    out_frames: usize,
    n_ticks: usize,
    spf: usize,
    sr: u32,
    is_6581: bool,
    aa_decimation: bool,
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    assigned: &[AssignedSequenceNote],
    note_layers: &[Vec<NoteLayerFrames>],
) -> RenderedSequenceChips {
    let mut chips: Vec<StatefulSidChip> = (0..num_chips)
        .map(|_| StatefulSidChip::new(is_6581, sr, aa_decimation))
        .collect();
    let mut chip_bufs: Vec<Vec<f32>> = vec![vec![0.0f32; out_frames]; num_chips];
    let mut voice_bufs: Vec<Vec<i16>> = vec![vec![0i16; out_frames]; num_chips * 3];
    let mut chip_vols: Vec<u8> = vec![15; num_chips];
    let mut chip_active: Vec<bool> = vec![false; num_chips];

    if let Some(first_an) = assigned.first() {
        let lo = tiers[first_an.tier_idx].layer_offset as usize;
        if first_an.same_chip {
            let c = first_an.target_chip.min(num_chips - 1);
            chip_vols[c] = layers[lo].vol.clamp(1, 15);
        } else {
            for k in 0..first_an.layer_count.min(num_chips) {
                chip_vols[k] = layers[lo + k].vol.clamp(1, 15);
            }
        }
    }

    let mut chip_slots: Vec<[Option<ActiveSlotRef>; 3]> = vec![[None, None, None]; num_chips];
    let mut next_note_cursor = 0usize;
    let mut out_sample_idx = 0usize;

    for tick in 0..n_ticks {
        while next_note_cursor < assigned.len() && assigned[next_note_cursor].start_f <= tick {
            let n_idx = next_note_cursor;
            next_note_cursor += 1;
            let an = &assigned[n_idx];
            if an.start_f != tick {
                continue;
            }
            for k in 0..an.layer_count {
                let uses_mod = note_layers[n_idx][k].uses_mod;
                let tc = an.target_chip.min(num_chips - 1);
                if an.same_chip && an.voices_per_chip >= 2 && an.layer_count >= 2 {
                    let slot_v = k.min(2);
                    chip_active[tc] = true;
                    chip_slots[tc][slot_v] = Some(ActiveSlotRef {
                        note_idx: n_idx,
                        layer_idx: k,
                        unison_role: 0,
                    });
                    if k == 0 {
                        chip_vols[tc] = note_layers[n_idx][0].vol;
                    }
                } else if an.same_chip && an.voices_per_chip >= 2 && k == 0 {
                    chip_active[tc] = true;
                    chip_vols[tc] = note_layers[n_idx][k].vol;
                    if uses_mod {
                        chip_slots[tc][0] = Some(ActiveSlotRef {
                            note_idx: n_idx,
                            layer_idx: 0,
                            unison_role: 0,
                        });
                        for slot in chip_slots[tc]
                            .iter_mut()
                            .take(an.voices_per_chip.min(3))
                            .skip(1)
                        {
                            *slot = Some(ActiveSlotRef {
                                note_idx: n_idx,
                                layer_idx: 0,
                                unison_role: 3,
                            });
                        }
                    } else {
                        for (sv, slot) in chip_slots[tc]
                            .iter_mut()
                            .take(an.voices_per_chip.min(3))
                            .enumerate()
                        {
                            *slot = Some(ActiveSlotRef {
                                note_idx: n_idx,
                                layer_idx: 0,
                                unison_role: sv as u8,
                            });
                        }
                    }
                } else {
                    let c = if an.same_chip { tc } else { k.min(num_chips - 1) };
                    chip_active[c] = true;
                    chip_vols[c] = note_layers[n_idx][k].vol;
                    chip_slots[c][an.primary_voice] = Some(ActiveSlotRef {
                        note_idx: n_idx,
                        layer_idx: k,
                        unison_role: 0,
                    });
                    if !an.same_chip && an.voices_per_chip >= 2 && uses_mod {
                        let mod_sv = (an.primary_voice + 2) % 3;
                        chip_slots[c][mod_sv] = Some(ActiveSlotRef {
                            note_idx: n_idx,
                            layer_idx: k,
                            unison_role: 3,
                        });
                    }
                }
            }
        }

        for c_idx in 0..num_chips {
            let mut filt_mask = 0u8;
            let mut best_filt: Option<(usize, u8, u8, u8)> = None;

            for sv in 0..3usize {
                if let Some(aref) = chip_slots[c_idx][sv] {
                    let an = &assigned[aref.note_idx];
                    let end_sv = an.steal_end_f[sv];
                    if tick >= end_sv {
                        chip_slots[c_idx][sv] = None;
                        chips[c_idx].write_voice_frame(
                            sv,
                            SidVoiceRegs {
                                ctrl: 0x00,
                                freq: 0,
                                pw: 0x0800,
                                ad: 0x00,
                                sr: 0x00,
                            },
                            0,
                            false,
                            0.0,
                        );
                        continue;
                    }
                    if aref.unison_role == 3 {
                        chips[c_idx].write_voice_frame(
                            sv,
                            SidVoiceRegs {
                                ctrl: 0x00,
                                freq: 0,
                                pw: 0x0800,
                                ad: 0x00,
                                sr: 0x00,
                            },
                            0,
                            false,
                            0.0,
                        );
                        continue;
                    }
                    let nl = &note_layers[aref.note_idx][aref.layer_idx];
                    let rel_f = tick - an.start_f;
                    let f_clamped = rel_f.min(nl.vf.n_frames.saturating_sub(1));

                    let mut ctrl = nl.vf.frame_ctrl[f_clamped];
                    let base_freq = nl.vf.frame_freq[f_clamped];
                    let base_pw = nl.vf.frame_pw[f_clamped];
                    let mut ad = nl.vf.frame_ad[f_clamped];
                    let mut sr_v = nl.vf.frame_sr[f_clamped];

                    let hr_start = end_sv.saturating_sub(an.next_hr_len[sv]);
                    if an.next_hr_len[sv] > 0 && tick >= hr_start && tick < end_sv {
                        ctrl &= 0xFE;
                        if an.next_hr_wipe[sv] {
                            ad = 0x00;
                            sr_v = 0x00;
                        }
                    }

                    let (v_ctrl, v_freq, v_mod_freq, v_pw, v_use_mod, v_gain) = if aref.unison_role == 1 {
                        let f1 = ((base_freq as f64) * 1.0028).round().clamp(1.0, 65535.0) as u16;
                        let pw1 = (4096u16.saturating_sub(base_pw)).clamp(0x180, 0xE80);
                        let g1 = if an.voices_per_chip == 2 { 0.30 } else { 0.25 };
                        ((ctrl & 0x0F) | 0x40, f1, 0, pw1, false, g1)
                    } else if aref.unison_role == 2 {
                        let f2 = ((base_freq as f64) * 0.9975).round().clamp(1.0, 65535.0) as u16;
                        ((ctrl & 0x0F) | 0x10, f2, 0, base_pw, false, 0.15)
                    } else {
                        let g0 = if an.voices_per_chip >= 2 && !nl.uses_mod {
                            if an.voices_per_chip == 2 { 0.70 } else { 0.60 }
                        } else {
                            1.0
                        };
                        let need_m = nl.uses_mod && (ctrl & 0x06) != 0;
                        let has_sync = (ctrl & 0x02) != 0;
                        if has_sync {
                            let c_f = ((base_freq as f64) * nl.rm_ratio).round().clamp(1.0, 65535.0) as u16;
                            (ctrl, c_f, base_freq, base_pw, need_m, g0)
                        } else if need_m {
                            let m_f = ((base_freq as f64) * nl.rm_ratio).round().clamp(1.0, 65535.0) as u16;
                            (ctrl, base_freq, m_f, base_pw, true, g0)
                        } else {
                            (ctrl, base_freq, 0, base_pw, false, g0)
                        }
                    };

                    chips[c_idx].write_voice_frame(
                        sv,
                        SidVoiceRegs {
                            ctrl: v_ctrl,
                            freq: v_freq,
                            pw: v_pw,
                            ad,
                            sr: sr_v,
                        },
                        v_mod_freq,
                        v_use_mod,
                        v_gain,
                    );

                    if nl.has_filter {
                        let ff_idx = rel_f.min(nl.f_cut.len().saturating_sub(1));
                        if (nl.f_mode[ff_idx] & 0x80) != 0 && (nl.f_mode[ff_idx] & nl.voice_bit) != 0 {
                            filt_mask |= 1u8 << sv;
                            let replace = best_filt.is_none_or(|bf| an.seq_id >= bf.0);
                            if replace {
                                best_filt = Some((
                                    an.seq_id,
                                    nl.f_cut[ff_idx],
                                    nl.f_res[ff_idx],
                                    nl.f_mode[ff_idx],
                                ));
                            }
                        }
                    }
                }
            }

            if let Some((_, cut, res, fmode)) = best_filt {
                chips[c_idx].write_filter(filt_mask, cut, res, fmode);
            } else {
                chips[c_idx].write_filter(0, 0xFF, 0, 0x90);
            }

            let samp_end = (out_sample_idx + spf).min(out_frames);
            for si in out_sample_idx..samp_end {
                let (s, vs) = chips[c_idx].render_sample_with_voices();
                chip_bufs[c_idx][si] = s;
                let v_base = c_idx * 3;
                voice_bufs[v_base][si] = (vs[0] * 32767.0) as i16;
                voice_bufs[v_base + 1][si] = (vs[1] * 32767.0) as i16;
                voice_bufs[v_base + 2][si] = (vs[2] * 32767.0) as i16;
                for (sv, voice) in chips[c_idx].voices.iter().enumerate() {
                    if voice.use_mod {
                        let mod_sv = (sv + 2) % 3;
                        let is_silent_mod = chip_slots[c_idx][mod_sv].is_none()
                            || chip_slots[c_idx][mod_sv].is_some_and(|sr| sr.unison_role == 3);
                        if is_silent_mod {
                            let mw = voice.mod_wave.output(0);
                            let norm_mw = ((mw - 2047.5) / 2047.5).clamp(-1.0, 1.0);
                            voice_bufs[v_base + mod_sv][si] = (norm_mw * 16383.0) as i16;
                        }
                    }
                }
            }
        }
        out_sample_idx = (out_sample_idx + spf).min(out_frames);
        if out_sample_idx >= out_frames {
            break;
        }
    }

    (chip_bufs, voice_bufs, chip_vols, chip_active)
}

fn pan_and_mix_sequence_stereo(
    chip_bufs: Vec<Vec<f32>>,
    chip_vols: &[u8],
    chip_active: &[bool],
    out_frames: usize,
    sr: u32,
) -> Vec<f32> {
    let num_chips = chip_bufs.len();
    let sust_start = ((0.15f64 * sr as f64).round() as usize).min(out_frames.saturating_mul(3) / 4);
    let mut sust_ratios = vec![0.0f32; num_chips];
    for k in 0..num_chips {
        let y = &chip_bufs[k];
        let tot_rms = (y.iter().map(|&v| v * v).sum::<f32>() / (y.len().max(1) as f32)).sqrt();
        let sust_rms = if y.len() > sust_start {
            (y[sust_start..].iter().map(|&v| v * v).sum::<f32>() / ((y.len() - sust_start) as f32))
                .sqrt()
        } else {
            0.0
        };
        sust_ratios[k] = if tot_rms > 1e-6 { sust_rms / tot_rms } else { 0.0 };
    }
    let is_accent = |idx: usize| -> bool { chip_vols[idx] <= 5 || sust_ratios[idx] < 0.25 };
    let mut pans = vec![0.0f32; num_chips];
    match num_chips {
        1 => pans[0] = 0.0,
        2 => {
            let (a0, a1) = (is_accent(0), is_accent(1));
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
            let active_count = chip_active.iter().filter(|&&a| a).count();
            if active_count <= 1 {
                for p in pans.iter_mut() {
                    *p = 0.0;
                }
            } else if chip_active[0] && chip_active[1] && !chip_active[2] {
                pans[0] = -0.65;
                pans[1] = 0.65;
                pans[2] = 0.0;
            } else {
                let acc = [is_accent(0), is_accent(1), is_accent(2)];
                let n_acc = acc.iter().filter(|&&x| x).count();
                if n_acc == 1 {
                    let c_idx = acc.iter().position(|&x| x).unwrap_or(2);
                    pans[c_idx] = 0.0;
                    let mut side = -0.70f32;
                    for (i, p) in pans.iter_mut().enumerate() {
                        if i != c_idx {
                            *p = side;
                            side = 0.70;
                        }
                    }
                } else if n_acc == 2 {
                    let m_idx = acc.iter().position(|&x| !x).unwrap_or(2);
                    pans[m_idx] = 0.0;
                    let mut side = -0.45f32;
                    for (i, p) in pans.iter_mut().enumerate() {
                        if i != m_idx {
                            *p = side;
                            side = 0.45;
                        }
                    }
                } else {
                    // Matches VoiceScopeStrip 3-SID layout: SID 1 = Left, SID 2 = Right, SID 3 = Center
                    pans[0] = -0.70;
                    pans[1] = 0.70;
                    pans[2] = 0.0;
                }
            }
        }
        _ => {}
    }

    let total_gain: f32 = chip_vols
        .iter()
        .enumerate()
        .filter(|&(k, _)| chip_active[k])
        .map(|(_, &v)| layer_vol_to_gain(v))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut stereo = vec![0.0f32; out_frames * 2];
    for (k, y) in chip_bufs.into_iter().enumerate() {
        let pan = pans[k].clamp(-1.0, 1.0);
        let theta = (pan + 1.0) * (std::f32::consts::PI * 0.25);
        let layer_scale = layer_vol_to_gain(chip_vols[k]) * inv_gain;
        let gain_l = theta.cos() * layer_scale;
        let gain_r = theta.sin() * layer_scale;
        for i in 0..out_frames {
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
    stereo
}

/// Renders a polyphonic/multi-channel SID note sequence across up to 3 stateful persistent
/// reSID-fp SID chips into interleaved stereo `f32` (`L0, R0, L1, R1, ...`).
pub fn render_sidfont_sequence_stereo(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    notes: &[SidSequenceNote],
    cfg: SidSequenceRenderConfig,
) -> Vec<f32> {
    render_sidfont_sequence_stereo_with_voices(tiers, layers, notes, cfg).0
}

pub fn render_sidfont_sequence_stereo_with_voices(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    notes: &[SidSequenceNote],
    cfg: SidSequenceRenderConfig,
) -> (Vec<f32>, Vec<Vec<i16>>) {
    let SidSequenceRenderConfig {
        total_sec,
        is_6581,
        multispeed,
        aa_decimation,
        sample_rate,
    } = cfg;
    let sr = sample_rate.max(8000);
    let out_frames = ((total_sec.max(0.05) as f64) * (sr as f64)).round().max(1.0) as usize;
    if tiers.is_empty() || layers.is_empty() || notes.is_empty() {
        return (vec![0.0f32; out_frames * 2], Vec::new());
    }

    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let spf = renderer.samples_per_frame;
    let n_ticks = ((out_frames as f64) / (spf as f64)).ceil().max(1.0) as usize;

    let (num_chips, valid_notes) =
        collect_valid_sequence_notes(tiers, layers, notes, n_ticks, renderer.eff_fps);
    if valid_notes.is_empty() {
        return (vec![0.0f32; out_frames * 2], Vec::new());
    }

    let assigned = allocate_sequence_voice_slots(
        tiers,
        layers,
        &valid_notes,
        n_ticks,
        renderer.eff_fps,
        renderer.ms_scale,
    );
    let note_layers =
        build_sequence_layer_frames(&renderer, tiers, layers, &assigned, n_ticks);
    let (chip_bufs, voice_bufs, chip_vols, chip_active) = render_sequence_chips(
        num_chips,
        out_frames,
        n_ticks,
        spf,
        sr,
        is_6581,
        aa_decimation,
        tiers,
        layers,
        &assigned,
        &note_layers,
    );
    let stereo = pan_and_mix_sequence_stereo(chip_bufs, &chip_vols, &chip_active, out_frames, sr);
    (stereo, voice_bufs)
}
