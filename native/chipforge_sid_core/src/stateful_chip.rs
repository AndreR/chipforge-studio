use crate::resid_fp::{
    chip_tables, ButterworthLp4, EnvelopeGeneratorFp, ExternalFilterFp, FilterFp,
    WaveformGeneratorFp, PAL_CLOCK_HZ,
};
pub struct StatefulVoiceSlot {
    pub wave: WaveformGeneratorFp,
    pub env: EnvelopeGeneratorFp,
    pub mod_wave: WaveformGeneratorFp,
    pub use_mod: bool,
    pub mix_gain: f32,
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
    pub voices: [StatefulVoiceSlot; 3],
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
    step_acc_out: f32,
    step_out_count: u32,
    track_voice_filters: bool,
    step_acc_v_out: [f32; 3],
    last_bus_byte: u8,
    voice_muted: [bool; 3],
    clock_hz: f64,
}

#[derive(Clone, Copy, Debug)]
pub struct SidVoiceRegs {
    pub ctrl: u8,
    pub freq: u16,
    pub pw: u16,
    pub ad: u8,
    pub sr: u8,
}

impl StatefulSidChip {
    pub fn new(is_6581: bool, sample_rate: u32, aa_decimation: bool) -> Self {
        Self::new_with_clock(is_6581, sample_rate, PAL_CLOCK_HZ, aa_decimation)
    }

    pub fn new_with_clock(
        is_6581: bool,
        sample_rate: u32,
        clock_hz: f64,
        aa_decimation: bool,
    ) -> Self {
        let sr_u32 = sample_rate.max(8000);
        let sr = sr_u32 as f64;
        let eff_clock = if clock_hz.is_finite() && clock_hz > 100_000.0 {
            clock_hz
        } else {
            PAL_CLOCK_HZ
        };
        let fclk = (eff_clock * 0.5) as f32;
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
            cycles_per_sample: eff_clock / sr,
            cycles_per_sample_4x: eff_clock / (4.0 * sr),
            aa_decimation,
            aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
            step_acc_out: 0.0,
            step_out_count: 0,
            track_voice_filters: false,
            step_acc_v_out: [0.0; 3],
            last_bus_byte: 0,
            voice_muted: [false; 3],
            clock_hz: eff_clock,
        }
    }

    #[inline]
    pub fn clock_hz(&self) -> f64 {
        self.clock_hz
    }

    #[inline]
    pub fn set_voice_mute(&mut self, v_idx: usize, muted: bool) {
        if v_idx < 3 {
            self.voice_muted[v_idx] = muted;
            self.voices[v_idx].mix_gain = if muted { 0.0 } else { 1.0 };
        }
    }

    /// Byte-level SID register write (`$00..=$1F`) for cycle-interleaved 6510 playback.
    #[inline]
    pub fn write_reg(&mut self, reg: u8, val: u8) {
        let r = (reg & 0x1F) as usize;
        self.last_bus_byte = val;
        if r >= 25 {
            return;
        }
        self.regs[r] = val;
        if r < 21 {
            let v_idx = r / 7;
            let off = r % 7;
            let base = v_idx * 7;
            match off {
                0 | 1 => {
                    let freq = u16::from_le_bytes([self.regs[base], self.regs[base + 1]]);
                    self.voices[v_idx].wave.write_freq(freq);
                }
                2 | 3 => {
                    let pw =
                        u16::from_le_bytes([self.regs[base + 2], self.regs[base + 3] & 0x0F])
                            & 0x0FFF;
                    self.voices[v_idx].wave.write_pw(pw);
                }
                4 => {
                    let mod_acc = self.voices[(v_idx + 2) % 3].wave.accumulator;
                    let muted = self.voice_muted[v_idx];
                    let v = &mut self.voices[v_idx];
                    v.use_mod = false;
                    v.mix_gain = if muted { 0.0 } else { 1.0 };
                    v.wave.write_control_reg(mod_acc, val);
                    v.env.write_control_reg(val);
                }
                5 => self.voices[v_idx].env.write_attack_decay(val),
                6 => self.voices[v_idx].env.write_sustain_release(val),
                _ => {}
            }
        } else {
            match r {
                21 => {
                    let fc_lo = val & 0x07;
                    self.regs[21] = fc_lo;
                    self.filter.write_fc_lo(fc_lo);
                    self.quiescent_filter.write_fc_lo(fc_lo);
                    for vf in &mut self.voice_filters {
                        vf.write_fc_lo(fc_lo);
                    }
                }
                22 => {
                    self.filter.write_fc_hi(val);
                    self.quiescent_filter.write_fc_hi(val);
                    for vf in &mut self.voice_filters {
                        vf.write_fc_hi(val);
                    }
                }
                23 => {
                    self.filter.write_res_filt(val);
                    self.quiescent_filter.write_res_filt(val);
                    for vf in &mut self.voice_filters {
                        vf.write_res_filt(val);
                    }
                }
                24 => {
                    self.filter.write_mode_vol(val);
                    self.quiescent_filter.write_mode_vol(val);
                    for vf in &mut self.voice_filters {
                        vf.write_mode_vol(val);
                    }
                }
                _ => {}
            }
        }
    }

    /// Byte-level SID register read (`$00..=$1F`).
    /// `$19`/`$1A` return `0xFF`, `$1B` returns `OSC3`, `$1C` returns `ENV3`.
    #[inline]
    pub fn read_reg(&self, reg: u8) -> u8 {
        match reg & 0x1F {
            0x19 | 0x1A => 0xFF,
            0x1B => self.voices[2]
                .wave
                .read_osc_8bit(self.voices[1].wave.accumulator),
            0x1C => self.voices[2].env.read_env_8bit(),
            _ => self.last_bus_byte,
        }
    }

    #[inline]
    pub fn set_track_voice_filters(&mut self, enabled: bool) {
        self.track_voice_filters = enabled;
    }

    #[inline]
    pub fn track_voice_filters(&self) -> bool {
        self.track_voice_filters
    }

    /// Clocks the chip for exactly `n_cycles` C64 cycles, accumulating filtered output
    /// for later readback via `finish_sample_with_voices()`.
    #[inline]
    pub fn clock_cycles_accumulate(&mut self, n_cycles: u32) {
        let vdc = self.voice_dc;
        let track_vf = self.track_voice_filters;
        for _ in 0..n_cycles {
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
            let mut cur_v = [vdc; 3];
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
            let gate = self.filter_cycle_gate;
            self.filter_cycle_gate = gate.wrapping_add(1);
            if (gate & 1) != 0 {
                let avg0 = (self.last_voice[0] + cur_v[0]) * 0.5;
                let avg1 = (self.last_voice[1] + cur_v[1]) * 0.5;
                let avg2 = (self.last_voice[2] + cur_v[2]) * 0.5;
                let f_out = self.filter.clock(avg0, avg1, avg2, 0.0);
                self.extfilt.clock(f_out);
                self.step_acc_out += self.extfilt.output();
                self.step_out_count += 1;
                if track_vf {
                    let vf0 = self.voice_filters[0].clock(avg0, vdc, vdc, 0.0);
                    self.voice_extfilts[0].clock(vf0);
                    self.step_acc_v_out[0] += self.voice_extfilts[0].output();

                    let vf1 = self.voice_filters[1].clock(vdc, avg1, vdc, 0.0);
                    self.voice_extfilts[1].clock(vf1);
                    self.step_acc_v_out[1] += self.voice_extfilts[1].output();

                    let vf2 = self.voice_filters[2].clock(vdc, vdc, avg2, 0.0);
                    self.voice_extfilts[2].clock(vf2);
                    self.step_acc_v_out[2] += self.voice_extfilts[2].output();
                }
            }
            self.last_voice = cur_v;
        }
    }

    /// Finalizes and returns `(chip_out, pre_filter_voice_scopes)` accumulated since the last call.
    #[inline]
    pub fn finish_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
        let (out, voices, _) = self.finish_sample_with_voices_and_filtered();
        (out, voices)
    }

    /// Finalizes and returns `(chip_out, pre_filter_voice_scopes, post_filter_voice_mix)` accumulated since the last call.
    #[inline]
    pub fn finish_sample_with_voices_and_filtered(&mut self) -> (f32, [f32; 3], [f32; 3]) {
        const NORM: f32 = 1.0 / (2047.0 * 255.0);
        let (out, post_voices) = if self.step_out_count > 0 {
            let inv = NORM / self.step_out_count as f32;
            let pv = if self.track_voice_filters {
                [
                    self.step_acc_v_out[0] * inv,
                    self.step_acc_v_out[1] * inv,
                    self.step_acc_v_out[2] * inv,
                ]
            } else {
                [0.0; 3]
            };
            (self.step_acc_out * inv, pv)
        } else {
            let pv = if self.track_voice_filters {
                std::array::from_fn(|vi| self.voice_extfilts[vi].output() * NORM)
            } else {
                [0.0; 3]
            };
            (self.extfilt.output() * NORM, pv)
        };
        self.step_acc_out = 0.0;
        self.step_out_count = 0;
        self.step_acc_v_out = [0.0; 3];
        let vdc = self.voice_dc;
        let mut voices = [
            ((self.last_voice[0] - vdc) * NORM).clamp(-1.0, 1.0),
            ((self.last_voice[1] - vdc) * NORM).clamp(-1.0, 1.0),
            ((self.last_voice[2] - vdc) * NORM).clamp(-1.0, 1.0),
        ];
        self.apply_modulator_scope_taps(&mut voices);
        (out, voices, post_voices)
    }

    /// Replays current `$D400..=$D418` register state and voice mute flags into `dst`
    /// so chip model (`6581`/`8580`) or clock (`PAL`/`NTSC`) can switch seamlessly live.
    pub fn replay_regs_into(&self, dst: &mut StatefulSidChip) {
        dst.set_track_voice_filters(self.track_voice_filters);
        for vi in 0..3 {
            dst.set_voice_mute(vi, self.voice_muted[vi]);
        }
        // Write voice freq, pw, and ADSR before CTRL so GATE=1 never triggers with AD=0/SR=0.
        for vi in 0..3 {
            let base = vi * 7;
            for off in [0usize, 1, 2, 3, 5, 6] {
                dst.write_reg((base + off) as u8, self.regs[base + off]);
            }
            dst.write_reg((base + 4) as u8, self.regs[base + 4]);
        }
        for r in 21..25 {
            dst.write_reg(r as u8, self.regs[r]);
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
    pub fn write_voice_frame(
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
    pub fn write_filter(&mut self, filt_mask: u8, cut: u8, res: u8, fmode: u8) {
        self.write_hw_filter(filt_mask, 0, cut, res, fmode, 0x0F);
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
    pub fn render_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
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

