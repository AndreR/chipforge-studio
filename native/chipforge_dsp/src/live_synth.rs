//! Real-time polyphonic SID synthesizer built directly on our 1:1 reSID-fp hardware
//! engine (`resid_fp.rs`) and exact GoatTracker 2 playroutine (`gplay.c`).
//!
//! Runs sample-by-sample inside the persistent `cpal` audio callback:
//! - Exact GT2 frame engine (50 Hz * multispeed): `firstwave`, `WAVEEXEC` (delays, silent
//!   waveforms, commands, 7-bit relative/absolute notes), `TICKNEFFECTS` (portamento &
//!   exact two's-complement vibrato), full `PULSEEXEC` (`pt_init` + attack sweep + LFO),
//!   and full `FILTEREXEC` (static + filter envelope + filter LFO).
//! - Exact cycle-accurate MOS 6581 / MOS 8580 `SidFpSingleVoice` (24-bit accumulator,
//!   23-bit LFSR noise, kinked DACs, reSID-fp combined wavetables, cycle-exact ADSR,
//!   Type 3 / Type 4 filter at 492.6 kHz, and C64 ExternalFilter).

use crate::audio_player::{
    calc_gt2_stbl_speed, calc_gt2_vibrato_speed, step_gt2_vibrato_freq, SidPreviewNote,
};
use crate::resid_fp::{EnvState, SidFpSingleVoice};
use crate::sid_model::{
    apply_filter_keytrack, filter_keytrack_factor, genome_has_stbl, genome_runs_pulse_exec,
    gt2_note_to_freq_word, initial_pulse_width, FilterSpec, SidGenome, PAL_FPS,
};
#[cfg(test)]
use crate::sid_model::FastGt2SidRenderer;

const MAX_VOICES: usize = 6;
const MAX_MOD_TBL_LEN: usize = 17;
const MAX_STBL_LEN: usize = 256;

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SidSynthPatch {
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub has_filter: u8,
}

fn build_ptbl_into(genome: &SidGenome, pt_l: &mut [u8; MAX_MOD_TBL_LEN], pt_r: &mut [u8; MAX_MOD_TBL_LEN]) -> usize {
    if genome.pt_len > 0 {
        let len = (genome.pt_len as usize).min(16);
        pt_l[..len].copy_from_slice(&genome.pt_l[..len]);
        pt_r[..len].copy_from_slice(&genome.pt_r[..len]);
        let loop_target = if genome.pt_loop >= 0 && (genome.pt_loop as usize) < len {
            (genome.pt_loop as u8) + 1
        } else {
            0
        };
        pt_l[len] = 0xFF;
        pt_r[len] = loop_target;
        return len + 1;
    }

    let mut len = 0usize;
    let pw_init = genome.pt_init & 0x0FFF;
    pt_l[len] = 0x80 | (((pw_init >> 8) & 0x0F) as u8);
    pt_r[len] = (pw_init & 0xFF) as u8;
    len += 1;

    let mut loop_target: u8 = 2;
    if genome.pt_att_ticks > 0 && genome.pt_att_delta != 0 {
        pt_l[len] = genome.pt_att_ticks.clamp(1, 127);
        pt_r[len] = (genome.pt_att_delta as i32 & 0xFF) as u8;
        len += 1;
        loop_target = 3;
    }

    let lfo_s = genome.pt_lfo_speed.min(127);
    let lfo_t = genome.pt_lfo_ticks.min(127);
    if lfo_s > 0 && lfo_t >= 2 {
        pt_l[len] = lfo_t;
        pt_r[len] = lfo_s;
        len += 1;
        pt_l[len] = lfo_t;
        pt_r[len] = ((256 - lfo_s as i32) & 0xFF) as u8;
        len += 1;
        pt_l[len] = 0xFF;
        pt_r[len] = loop_target;
        len += 1;
    } else {
        pt_l[len] = 0xFF;
        pt_r[len] = 0x00;
        len += 1;
    }
    len
}

fn build_ftbl_into(
    fs: &FilterSpec,
    is_6581: bool,
    midi_pitch: i32,
    ft_l: &mut [u8; MAX_MOD_TBL_LEN],
    ft_r: &mut [u8; MAX_MOD_TBL_LEN],
) -> usize {
    if fs.filt_enabled == 0 {
        return 0;
    }
    let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
    if fs.ft_len > 0 {
        let len = (fs.ft_len as usize).min(16);
        let apply_kt = filter_keytrack_factor(fs.filt_res) != 0.0 && midi_pitch != 60;
        for i in 0..len {
            ft_l[i] = fs.ft_l[i];
            ft_r[i] = if ft_l[i] == 0x00 && apply_kt {
                apply_filter_keytrack(
                    fs.ft_r[i].clamp(cut_floor, 0xFF),
                    midi_pitch,
                    fs.filt_res,
                    is_6581,
                )
                .clamp(cut_floor, 0xFF)
            } else {
                fs.ft_r[i]
            };
        }
        let loop_target = if fs.ft_loop >= 0 && (fs.ft_loop as usize) < len {
            (fs.ft_loop as u8) + 1
        } else {
            0
        };
        ft_l[len] = 0xFF;
        ft_r[len] = loop_target;
        return len + 1;
    }

    let mut f_mode = fs.filt_mode & 0xF0;
    if (f_mode & 0x70) == 0 {
        f_mode = 0x90;
    } else {
        f_mode |= 0x80;
    }
    let f_res = fs.filt_res & 0x0F;
    let f_mask = fs.filt_voice_mask & 0x0F;
    let f_cut = apply_filter_keytrack(
        fs.filt_cutoff.clamp(cut_floor, 0xFF),
        midi_pitch,
        fs.filt_res,
        is_6581,
    )
    .clamp(cut_floor, 0xFF);

    if fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
        let env_start = apply_filter_keytrack(
            fs.filt_env_start.clamp(cut_floor, 0xFF),
            midi_pitch,
            fs.filt_res,
            is_6581,
        )
        .clamp(cut_floor, 0xFF);
        ft_l[0] = 0x80 | (f_mode & 0x70);
        ft_r[0] = ((f_res & 0x0F) << 4) | f_mask;
        ft_l[1] = 0x00;
        ft_r[1] = env_start;
        ft_l[2] = fs.filt_env_ticks.clamp(1, 127) & 0x7F;
        ft_r[2] = fs.filt_env_step as u8;
        ft_l[3] = 0x00;
        ft_r[3] = f_cut;
        ft_l[4] = 0xFF;
        ft_r[4] = 0x00;
        return 5;
    }

    let mut len = 0usize;
    ft_l[len] = f_mode;
    ft_r[len] = (f_res << 4) | f_mask;
    len += 1;
    ft_l[len] = 0x00;
    ft_r[len] = f_cut;
    len += 1;

    if fs.filt_env_ticks > 0 && fs.filt_env_delta != 0 {
        ft_l[len] = fs.filt_env_ticks.clamp(1, 127);
        ft_r[len] = fs.filt_env_delta as u8;
        len += 1;
    }
    if fs.filt_lfo_ticks > 0 && fs.filt_lfo_speed > 0 {
        let loop_target = (len + 1) as u8;
        let t_clamped = fs.filt_lfo_ticks.clamp(4, 127);
        let s_clamped = fs.filt_lfo_speed.clamp(1, 8);
        ft_l[len] = t_clamped;
        ft_r[len] = s_clamped;
        len += 1;
        ft_l[len] = t_clamped;
        ft_r[len] = ((256 - s_clamped as i32) & 0xFF) as u8;
        len += 1;
        ft_l[len] = 0xFF;
        ft_r[len] = loop_target;
        len += 1;
    } else {
        ft_l[len] = 0xFF;
        ft_r[len] = 0x00;
        len += 1;
    }
    len
}

struct LiveVoice {
    active: bool,
    gate_held: bool,
    initialized: bool,
    inst_id: u16,
    midi_pitch: i32,
    key_pitch: i32,
    age: u64,
    auto_release_rem: usize,

    // Instrument & chip parameters
    genome: SidGenome,
    filter: FilterSpec,
    has_filter: bool,
    is_6581: bool,
    dyn_gain: f32,

    // Exact GT2 frame engine (50 Hz * multispeed)
    samples_per_frame: f64,
    frame_sample_acc: f64,
    frame_idx: usize,

    base_c_note: i32,
    last_note: i32,
    cur_freq_word: i32,
    target_freq_word: i32,
    cur_wave: u8,
    cur_gate: u8,
    cur_ad: u8,
    cur_sr: u8,
    cur_pulse: i32,

    wt_ptr: usize, // 1-based GT2 pointer (0 = stopped)
    wt_wavetime: u8,
    wt_len: usize,
    wt_loop: Option<usize>,

    pt_l: [u8; MAX_MOD_TBL_LEN],
    pt_r: [u8; MAX_MOD_TBL_LEN],
    pt_len: usize,
    pt_ptr: usize,
    pt_time: u8,
    run_pulse_exec: bool,

    ft_l: [u8; MAX_MOD_TBL_LEN],
    ft_r: [u8; MAX_MOD_TBL_LEN],
    ft_len: usize,
    ft_ptr: usize,
    ft_time: u8,
    cur_filt_cutoff: u8,
    cur_filt_res: u8,
    cur_filt_mode: u8,
    cur_filt_mask: u8,
    cur_master_vol: u8,

    st_l: [u8; MAX_STBL_LEN],
    st_r: [u8; MAX_STBL_LEN],
    st_len: usize,

    vib_delay: u8,
    vib_cmp: u8,
    vib_shift: u8,
    has_stbl: bool,
    vib_time: u8,
    porta_speed: i32,
    need_mod: bool,

    // 1:1 reSID-fp hardware chip instance
    sid: SidFpSingleVoice,
}

impl LiveVoice {
    fn new() -> Self {
        Self {
            active: false,
            gate_held: false,
            initialized: false,
            inst_id: 0,
            midi_pitch: -1,
            key_pitch: -1,
            age: 0,
            auto_release_rem: 0,
            genome: SidGenome::default(),
            filter: FilterSpec::default(),
            has_filter: false,
            is_6581: false,
            dyn_gain: 0.9,
            samples_per_frame: 44100.0 / PAL_FPS,
            frame_sample_acc: 0.0,
            frame_idx: 0,
            base_c_note: 48,
            last_note: 48,
            cur_freq_word: 0,
            target_freq_word: 0,
            cur_wave: 0x00,
            cur_gate: 0xFE,
            cur_ad: 0x09,
            cur_sr: 0x88,
            cur_pulse: 0x0800,
            wt_ptr: 0,
            wt_wavetime: 0,
            wt_len: 0,
            wt_loop: None,
            pt_l: [0; MAX_MOD_TBL_LEN],
            pt_r: [0; MAX_MOD_TBL_LEN],
            pt_len: 0,
            pt_ptr: 0,
            pt_time: 0,
            run_pulse_exec: false,
            ft_l: [0; MAX_MOD_TBL_LEN],
            ft_r: [0; MAX_MOD_TBL_LEN],
            ft_len: 0,
            ft_ptr: 0,
            ft_time: 0,
            cur_filt_cutoff: 0xFF,
            cur_filt_res: 0,
            cur_filt_mode: 0x90,
            cur_filt_mask: 0x00,
            cur_master_vol: 0x0F,
            st_l: [0; MAX_STBL_LEN],
            st_r: [0; MAX_STBL_LEN],
            st_len: 0,
            vib_delay: 0,
            vib_cmp: 4,
            vib_shift: 4,
            has_stbl: false,
            vib_time: 0,
            porta_speed: 0,
            need_mod: false,
            sid: SidFpSingleVoice::new(false, 44100),
        }
    }

    fn trigger(
        &mut self,
        note: &SidPreviewNote,
        inst_id: u16,
        velocity: f32,
        key_pitch: i32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
        sample_rate: u32,
        age: u64,
    ) {
        let sr = sample_rate.max(8000) as f64;
        let ms_scale = if multispeed <= 0 {
            0.5
        } else {
            multispeed.clamp(1, 16) as f64
        };
        let eff_fps = PAL_FPS * ms_scale;
        let samples_per_frame = (sr / eff_fps).max(16.0);
        let firstwave = note.genome.firstwave;
        let no_hr = (note.genome.gatetimer & 0x80) != 0;
        let no_gate_off = (note.genome.gatetimer & 0x40) != 0;
        let hr_ticks = (note.genome.gatetimer & 0x3F) as usize;

        let first_time_init = !self.initialized || self.is_6581 != is_6581;
        if self.is_6581 != is_6581 {
            self.sid = SidFpSingleVoice::new(is_6581, sample_rate);
        } else {
            self.sid.set_sample_rate(sample_rate);
            if !self.initialized {
                self.sid.reset();
            } else if self.active && firstwave < 0xFE {
                // Simulate genuine SID Gate=0 -> Hard Restart (or clean Gate=0 re-attack when NoHR)
                if !no_hr && hr_ticks > 0 {
                    self.sid.write_control(self.cur_wave & 0xFE);
                    self.sid.env.write_attack_decay(0x00);
                    self.sid.env.write_sustain_release(0x00);
                    let hr_samples = ((hr_ticks.min(4) as f64) * samples_per_frame).round() as usize;
                    for _ in 0..hr_samples {
                        let _ = self.sid.render_sample(self.need_mod);
                    }
                } else if !no_gate_off {
                    self.sid.write_control(self.cur_wave & 0xFE);
                    let _ = self.sid.render_sample(self.need_mod);
                }
            }
        }
        self.initialized = true;

        self.active = true;
        self.gate_held = true;
        self.inst_id = inst_id;
        self.midi_pitch = note.pitch.clamp(12, 108);
        self.key_pitch = key_pitch;
        self.age = age;
        self.auto_release_rem = if auto_release_sec > 0.0 {
            ((auto_release_sec as f64) * sr).round() as usize
        } else {
            0
        };

        self.genome = note.genome;
        self.filter = note.filter;
        self.has_filter = note.has_filter != 0 && note.filter.filt_enabled != 0;
        self.is_6581 = is_6581;
        let vel = if velocity.is_finite() {
            velocity.clamp(0.0, 1.0)
        } else {
            1.0
        };
        let vel_scale = 0.15 + 0.85 * vel;
        self.dyn_gain = (note.dyn_val.clamp(0.05, 1.0) * vel_scale).clamp(0.05, 1.0);

        self.samples_per_frame = samples_per_frame;
        self.frame_sample_acc = 0.0;
        self.frame_idx = 0;

        let c_note = (self.midi_pitch - 12).clamp(0, 95);
        self.base_c_note = c_note;
        self.last_note = c_note;
        let freq_w = gt2_note_to_freq_word(c_note) as i32;
        self.cur_freq_word = freq_w;
        self.target_freq_word = freq_w;

        self.wt_len = (self.genome.wt_len as usize).min(16);
        self.wt_loop = if self.genome.wt_loop >= 0 && (self.genome.wt_loop as usize) < self.wt_len {
            Some(self.genome.wt_loop as usize)
        } else {
            None
        };
        self.wt_ptr = 1;
        self.wt_wavetime = 0;

        // GT2 hardware cold-start parity (gplay.c:195): never invent 0x41 when WT starts without waveform.
        let init_wt_wave = if self.wt_len > 0 && (0x10..0xE0).contains(&self.genome.wt_wave[0]) {
            self.genome.wt_wave[0]
        } else {
            0x00
        };
        let firstwave = self.genome.firstwave;
        self.cur_wave = if firstwave >= 0xFE || firstwave == 0 {
            init_wt_wave
        } else {
            firstwave
        };
        self.cur_gate = 0xFF;

        self.cur_ad = self.genome.ad;
        self.cur_sr = self.genome.sr;

        self.cur_pulse = initial_pulse_width(&self.genome);
        self.run_pulse_exec = genome_runs_pulse_exec(&self.genome, init_wt_wave);
        if self.run_pulse_exec {
            self.pt_len = build_ptbl_into(&self.genome, &mut self.pt_l, &mut self.pt_r);
            self.pt_ptr = if self.pt_len > 0 { 1 } else { 0 };
        } else {
            self.pt_len = 0;
            self.pt_ptr = 0;
        }
        self.pt_time = 0;

        self.ft_len = if self.filter.filt_enabled != 0 {
            build_ftbl_into(
                &self.filter,
                is_6581,
                self.midi_pitch,
                &mut self.ft_l,
                &mut self.ft_r,
            )
        } else {
            0
        };
        if self.has_filter {
            self.ft_ptr = if self.ft_len > 0 { 1 } else { 0 };
            let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
            self.cur_filt_cutoff = apply_filter_keytrack(
                self.filter.filt_cutoff.clamp(cut_floor, 0xFF),
                self.midi_pitch,
                self.filter.filt_res,
                is_6581,
            )
            .clamp(cut_floor, 0xFF);
            self.cur_filt_res = self.filter.filt_res & 0x0F;
            let fm = self.filter.filt_mode & 0xF0;
            self.cur_filt_mode = if (fm & 0x70) != 0 { fm | 0x80 } else { 0x90 };
            self.cur_filt_mask = self.filter.filt_voice_mask & 0x0F;
        } else {
            self.ft_ptr = 0;
            self.cur_filt_cutoff = 0xFF;
            self.cur_filt_res = 0;
            self.cur_filt_mode = 0x90;
            self.cur_filt_mask = 0x00;
        }
        self.ft_time = 0;
        self.cur_master_vol = 0x0F;

        self.vib_delay = self.genome.vibdelay;
        self.vib_cmp = self.genome.vib_cmp & 0x7F;
        self.vib_shift = self.genome.vib_shift.clamp(2, 7);
        self.has_stbl = genome_has_stbl(&self.genome, self.vib_delay);
        self.vib_time = 0;
        self.porta_speed = 0;

        self.need_mod = (0..self.wt_len).any(|i| (self.genome.wt_wave[i] & 0x06) != 0)
            || (firstwave < 0xFE && (firstwave & 0x06) != 0);

        // Execute Tick 0 immediately so SID registers are loaded at sample 0
        self.step_frame();
        if first_time_init {
            // Pre-charge filter & C64 external coupling capacitor to steady-state DC
            // (matching a powered-on C64, eliminating any 6581 cold-start DC thump)
            let dc_out = self.sid.filter.settle_dc(self.sid.voice_dc);
            self.sid.extfilt.reset_with_dc(dc_out);
        }
    }

    fn set_speed_table(&mut self, st_l: &[u8], st_r: &[u8]) {
        let len = st_l.len().min(st_r.len()).min(MAX_STBL_LEN);
        self.st_l[..len].copy_from_slice(&st_l[..len]);
        self.st_r[..len].copy_from_slice(&st_r[..len]);
        self.st_len = len;
    }

    fn update_params(&mut self, patch: &SidSynthPatch) {
        if !self.active {
            return;
        }
        let prev_pt_init = self.genome.pt_init;
        let prev_pt_len = self.genome.pt_len;
        let prev_pt_loop = self.genome.pt_loop;
        let prev_pt_l = self.genome.pt_l;
        let prev_pt_r = self.genome.pt_r;
        let prev_vibdelay = self.genome.vibdelay;
        let prev_run_pulse_exec = self.run_pulse_exec;
        let prev_has_filter = self.has_filter;
        let prev_filt_cutoff = self.filter.filt_cutoff;
        let prev_filt_res = self.filter.filt_res;
        let prev_ft_len = self.filter.ft_len;
        let prev_ft_loop = self.filter.ft_loop;
        let prev_ft_l = self.filter.ft_l;
        let prev_ft_r = self.filter.ft_r;
        self.genome = patch.genome;
        self.filter = patch.filter;
        self.has_filter = patch.has_filter != 0 && patch.filter.filt_enabled != 0;

        self.cur_ad = self.genome.ad;
        self.cur_sr = self.genome.sr;

        self.wt_len = (self.genome.wt_len as usize).min(16);
        self.wt_loop = if self.genome.wt_loop >= 0 && (self.genome.wt_loop as usize) < self.wt_len {
            Some(self.genome.wt_loop as usize)
        } else {
            None
        };
        let init_wt_wave = if self.wt_len > 0 && (0x10..0xE0).contains(&self.genome.wt_wave[0]) {
            self.genome.wt_wave[0]
        } else {
            0x00
        };
        if self.wt_ptr == 0 && self.wt_len > 0 {
            if let Some(l) = self.wt_loop {
                self.wt_ptr = l + 1;
            } else if (0x10..0xE0).contains(&self.genome.wt_wave[0]) {
                self.cur_wave = self.genome.wt_wave[0];
            }
        } else if self.wt_ptr > self.wt_len {
            self.wt_ptr = self.wt_loop.map_or(0, |l| l + 1);
        }

        self.run_pulse_exec = genome_runs_pulse_exec(&self.genome, init_wt_wave);
        if self.run_pulse_exec {
            self.pt_len = build_ptbl_into(&self.genome, &mut self.pt_l, &mut self.pt_r);
            let is_static_pw = self.genome.pt_lfo_speed == 0
                && self.genome.pt_att_ticks == 0
                && self.genome.pt_len == 0;
            let raw_pt_changed = (prev_pt_len > 0 && self.genome.pt_len == 0)
                || (self.genome.pt_len > 0
                    && (self.genome.pt_len != prev_pt_len
                        || self.genome.pt_loop != prev_pt_loop
                        || self.genome.pt_l != prev_pt_l
                        || self.genome.pt_r != prev_pt_r));
            if is_static_pw || raw_pt_changed || self.genome.pt_init != prev_pt_init {
                self.cur_pulse = initial_pulse_width(&self.genome);
            }
            if !prev_run_pulse_exec || is_static_pw || raw_pt_changed || self.pt_ptr > self.pt_len {
                self.pt_ptr = if self.pt_len > 0 { 1 } else { 0 };
                self.pt_time = 0;
            }
        } else {
            self.pt_len = 0;
            self.pt_ptr = 0;
            self.pt_time = 0;
            let init_pw = (self.genome.pt_init & 0x0FFF) as i32;
            self.cur_pulse = if init_pw == 0 { 0x0800 } else { init_pw };
        }

        self.ft_len = if self.filter.filt_enabled != 0 {
            build_ftbl_into(
                &self.filter,
                self.is_6581,
                self.midi_pitch,
                &mut self.ft_l,
                &mut self.ft_r,
            )
        } else {
            0
        };
        if self.has_filter {
            let cut_floor: u8 = if self.is_6581 { 0x34 } else { 0x04 };
            let raw_ft_changed = (prev_ft_len > 0 && self.filter.ft_len == 0)
                || (self.filter.ft_len > 0
                    && (self.filter.ft_len != prev_ft_len
                        || self.filter.ft_loop != prev_ft_loop
                        || self.filter.ft_l != prev_ft_l
                        || self.filter.ft_r != prev_ft_r));
            if !prev_has_filter
                || raw_ft_changed
                || self.filter.filt_cutoff != prev_filt_cutoff
                || self.filter.filt_res != prev_filt_res
            {
                self.cur_filt_cutoff = apply_filter_keytrack(
                    self.filter.filt_cutoff.clamp(cut_floor, 0xFF),
                    self.midi_pitch,
                    self.filter.filt_res,
                    self.is_6581,
                )
                .clamp(cut_floor, 0xFF);
            }
            self.cur_filt_res = self.filter.filt_res & 0x0F;
            let fm = self.filter.filt_mode & 0xF0;
            self.cur_filt_mode = if (fm & 0x70) != 0 { fm | 0x80 } else { 0x90 };
            self.cur_filt_mask = self.filter.filt_voice_mask & 0x0F;
            if !prev_has_filter || raw_ft_changed || self.ft_ptr > self.ft_len {
                self.ft_ptr = if self.ft_len > 0 { 1 } else { 0 };
                self.ft_time = 0;
            }
        } else {
            self.ft_ptr = 0;
            self.ft_time = 0;
            self.cur_filt_cutoff = 0xFF;
            self.cur_filt_res = 0;
            self.cur_filt_mode = 0x90;
            self.cur_filt_mask = 0x00;
        }

        if self.genome.vibdelay != prev_vibdelay {
            self.vib_delay = self.genome.vibdelay;
        }
        self.vib_cmp = self.genome.vib_cmp & 0x7F;
        self.vib_shift = self.genome.vib_shift.clamp(2, 7);
        self.has_stbl = genome_has_stbl(&self.genome, self.vib_delay);
        let firstwave = self.genome.firstwave;
        self.need_mod = (0..self.wt_len).any(|i| (self.genome.wt_wave[i] & 0x06) != 0)
            || (firstwave < 0xFE && (firstwave & 0x06) != 0);

        self.write_sid_registers();
    }

    fn release(&mut self) {
        if self.active && self.gate_held {
            self.gate_held = false;
            self.auto_release_rem = 0;
            self.cur_gate = 0xFE;
            self.sid.write_control(self.cur_wave & self.cur_gate);
        }
    }

    fn write_sid_registers(&mut self) {
        let freq = (self.cur_freq_word.clamp(0, 0xFFFF)) as u16;
        let pw = (self.cur_pulse & 0x0FFE) as u16; // GT2 masks PW_LO bit 0 (gplay.c:945)

        self.sid.env.write_attack_decay(self.cur_ad);
        self.sid.env.write_sustain_release(self.cur_sr);
        self.sid.wave.write_pw(pw);

        let has_sync = (self.cur_wave & 0x02) != 0;
        let rm_ratio = if self.genome.ring_mod_ratio > 0.01 {
            self.genome.ring_mod_ratio as f64
        } else {
            1.0
        };
        if has_sync {
            let carrier_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
            self.sid.wave.write_freq(carrier_freq);
            self.sid.mod_wave.write_freq(freq);
        } else {
            self.sid.wave.write_freq(freq);
            if self.need_mod {
                let mod_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
                self.sid.mod_wave.write_freq(mod_freq);
            }
        }

        self.sid.write_control(self.cur_wave & self.cur_gate);

        if self.has_filter {
            self.sid.filter.write_fc_lo(0x00);
            self.sid.filter.write_fc_hi(self.cur_filt_cutoff);
            self.sid.filter.write_res_filt(((self.cur_filt_res & 0x0F) << 4) | (self.cur_filt_mask & 0x0F));
            self.sid.filter.write_mode_vol((self.cur_filt_mode & 0x70) | (self.cur_master_vol & 0x0F));
        } else {
            self.sid.filter.write_res_filt(0x00);
            self.sid.filter.write_mode_vol(self.cur_master_vol & 0x0F);
        }
    }

    fn step_frame(&mut self) {
        // --- TICK 0 (exact gplay.c:358-366 & 512-516) ---
        let mut run_body = true;
        if self.frame_idx == 0 {
            let firstwave = self.genome.firstwave;
            if firstwave >= 0xFE {
                self.cur_gate = firstwave;
            } else {
                if firstwave > 0 {
                    self.cur_wave = firstwave;
                    self.cur_gate = 0xFF;
                }
                run_body = false;
            }
        }

        if run_body {
            // --- WAVEEXEC (exact gplay.c:518-726) ---
            let mut skip_tickn_effects = false;
            if self.wt_ptr >= 1 && self.wt_ptr <= self.wt_len {
                let mut wave_b = self.genome.wt_wave[self.wt_ptr - 1];
                let note_b = self.genome.wt_note[self.wt_ptr - 1];
                if wave_b >= 0xF0 {
                    let cmd_num = wave_b & 0x0F;
                    match cmd_num {
                        0x01 => {
                            self.porta_speed = if self.st_len > 0 {
                                calc_gt2_stbl_speed(
                                    note_b,
                                    self.last_note,
                                    &self.st_l[..self.st_len],
                                    &self.st_r[..self.st_len],
                                )
                            } else {
                                note_b as i32
                            };
                        }
                        0x02 => {
                            self.porta_speed = if self.st_len > 0 {
                                -calc_gt2_stbl_speed(
                                    note_b,
                                    self.last_note,
                                    &self.st_l[..self.st_len],
                                    &self.st_r[..self.st_len],
                                )
                            } else {
                                -(note_b as i32)
                            };
                        }
                        0x03 if note_b > 0 => {
                            let spd = if self.st_len > 0 {
                                calc_gt2_stbl_speed(
                                    note_b,
                                    self.last_note,
                                    &self.st_l[..self.st_len],
                                    &self.st_r[..self.st_len],
                                )
                            } else {
                                note_b as i32
                            };
                            if self.cur_freq_word < self.target_freq_word {
                                self.cur_freq_word = (self.cur_freq_word + spd)
                                    .min(self.target_freq_word)
                                    .clamp(0, 0xFFFF);
                            } else if self.cur_freq_word > self.target_freq_word {
                                self.cur_freq_word = (self.cur_freq_word - spd)
                                    .max(self.target_freq_word)
                                    .clamp(0, 0xFFFF);
                            }
                        }
                        0x04 => {
                            if note_b == 0 {
                                self.has_stbl = false;
                                self.vib_time = 0;
                                self.vib_delay = 0;
                            } else if self.st_len > 0 {
                                let idx = (note_b as usize) - 1;
                                if idx < self.st_len {
                                    let (vib_cmp, speed) = calc_gt2_vibrato_speed(
                                        self.last_note,
                                        self.st_l[idx],
                                        self.st_r[idx],
                                    );
                                    self.cur_freq_word = step_gt2_vibrato_freq(
                                        self.cur_freq_word,
                                        &mut self.vib_time,
                                        vib_cmp,
                                        speed,
                                    );
                                    skip_tickn_effects = true;
                                }
                            } else {
                                self.has_stbl = true;
                            }
                        }
                        0x05 => self.cur_ad = note_b,
                        0x06 => self.cur_sr = note_b,
                        0x07 => self.cur_wave = note_b,
                        0x08 => {
                            let target = note_b as usize;
                            self.wt_ptr = if target >= 1 && target <= self.wt_len {
                                target
                            } else {
                                0
                            };
                            self.wt_wavetime = 0;
                        }
                        0x09 => {
                            let target = note_b as usize;
                            self.pt_ptr = if target >= 1 && target <= self.pt_len {
                                target
                            } else {
                                0
                            };
                            self.pt_time = 0;
                            self.run_pulse_exec = self.pt_ptr > 0;
                        }
                        0x0A => {
                            let target = note_b as usize;
                            self.ft_ptr = if target >= 1 && target <= self.ft_len {
                                target
                            } else {
                                0
                            };
                            self.ft_time = 0;
                            if self.ft_ptr > 0 {
                                self.has_filter = true;
                            }
                        }
                        0x0B => {
                            if note_b == 0 {
                                self.ft_ptr = 0;
                                self.ft_time = 0;
                                self.has_filter = false;
                                self.cur_filt_res = 0;
                                self.cur_filt_mask = 0;
                            } else {
                                self.cur_filt_res = (note_b >> 4) & 0x0F;
                                self.cur_filt_mask = note_b & 0x0F;
                                self.has_filter = (note_b & 0x0F) != 0;
                            }
                        }
                        0x0C => {
                            self.cur_filt_cutoff = note_b;
                        }
                        0x0D => {
                            self.cur_master_vol = note_b & 0x0F;
                        }
                        0x0E => {
                            self.wt_ptr = 0;
                        }
                        _ => {}
                    }
                    if cmd_num != 0x08 && cmd_num != 0x0E && self.wt_ptr > 0 {
                        self.wt_ptr += 1;
                        if self.wt_ptr > self.wt_len {
                            self.wt_ptr = self.wt_loop.map_or(0, |l| l + 1);
                        }
                    }
                } else {
                    if wave_b > 0x0F {
                        if wave_b < 0xE0 {
                            self.cur_wave = wave_b;
                        } else {
                            self.cur_wave = wave_b & 0x0F;
                        }
                    } else if self.wt_wavetime != wave_b {
                        self.wt_wavetime = self.wt_wavetime.wrapping_add(1);
                        wave_b = 0xFF;
                    }

                    if wave_b != 0xFF {
                        self.wt_wavetime = 0;
                        self.wt_ptr += 1;
                        if self.wt_ptr > self.wt_len {
                            self.wt_ptr = self.wt_loop.map_or(0, |l| l + 1);
                        }
                        if note_b != 0x80 {
                            let eff_n = if note_b < 0x80 {
                                ((self.base_c_note + note_b as i32) & 0x7F).min(95)
                            } else {
                                ((note_b as i32) & 0x7F).min(95)
                            };
                            self.cur_freq_word = gt2_note_to_freq_word(eff_n) as i32;
                            self.vib_time = 0;
                            self.last_note = eff_n;
                            skip_tickn_effects = true;
                        }
                    }
                }
            }

            // --- TICKNEFFECTS (exact gplay.c:729-803) ---
            if !skip_tickn_effects {
                if self.porta_speed != 0 {
                    self.cur_freq_word = (self.cur_freq_word + self.porta_speed).clamp(0, 0xFFFF);
                } else if self.has_stbl {
                    if self.vib_delay > 1 {
                        self.vib_delay -= 1;
                    } else {
                        let (_, speed) = calc_gt2_vibrato_speed(
                            self.last_note,
                            0x80 | self.vib_cmp,
                            self.vib_shift,
                        );
                        self.cur_freq_word = step_gt2_vibrato_freq(
                            self.cur_freq_word,
                            &mut self.vib_time,
                            self.vib_cmp,
                            speed,
                        );
                    }
                }
            }

            // --- PULSEEXEC (exact gplay.c:847-900) ---
            if self.run_pulse_exec && self.pt_ptr >= 1 && self.pt_ptr <= self.pt_len {
                if self.pt_l[self.pt_ptr - 1] == 0xFF {
                    self.pt_ptr = self.pt_r[self.pt_ptr - 1] as usize;
                }
                if self.pt_ptr >= 1 && self.pt_ptr <= self.pt_len {
                    if self.pt_time == 0 {
                        if self.pt_l[self.pt_ptr - 1] >= 0x80 {
                            self.cur_pulse = (((self.pt_l[self.pt_ptr - 1] & 0x0F) as i32) << 8)
                                | (self.pt_r[self.pt_ptr - 1] as i32);
                            self.pt_ptr += 1;
                        } else {
                            self.pt_time = self.pt_l[self.pt_ptr - 1];
                        }
                    }
                    if self.pt_time > 0 && self.pt_ptr >= 1 && self.pt_ptr <= self.pt_len {
                        let spd = self.pt_r[self.pt_ptr - 1] as i32;
                        let delta = if spd < 0x80 { spd } else { spd - 0x100 };
                        self.cur_pulse = (self.cur_pulse + delta) & 0x0FFF;
                        self.pt_time -= 1;
                        if self.pt_time == 0 {
                            self.pt_ptr += 1;
                        }
                    }
                }
            }
        }

        // --- FILTEREXEC (after WAVEEXEC, matching audio_player.rs & GT2 gplay.c) ---
        if self.has_filter && self.ft_ptr >= 1 && self.ft_ptr <= self.ft_len {
            if self.ft_l[self.ft_ptr - 1] == 0xFF {
                self.ft_ptr = self.ft_r[self.ft_ptr - 1] as usize;
            }
            if self.ft_ptr >= 1 && self.ft_ptr <= self.ft_len {
                if self.ft_time == 0 {
                    let b_l = self.ft_l[self.ft_ptr - 1];
                    if b_l >= 0x80 && b_l != 0xFF {
                        self.cur_filt_mode = b_l & 0xF0;
                        self.cur_filt_res = (self.ft_r[self.ft_ptr - 1] >> 4) & 0x0F;
                        self.cur_filt_mask = self.ft_r[self.ft_ptr - 1] & 0x0F;
                        self.ft_ptr += 1;
                        if self.ft_ptr <= self.ft_len && self.ft_l[self.ft_ptr - 1] == 0x00 {
                            self.cur_filt_cutoff = self.ft_r[self.ft_ptr - 1];
                            self.ft_ptr += 1;
                        }
                    } else if b_l == 0x00 {
                        self.cur_filt_cutoff = self.ft_r[self.ft_ptr - 1];
                        self.ft_ptr += 1;
                    } else if b_l < 0x80 {
                        self.ft_time = b_l;
                    }
                }
                if self.ft_time > 0 && self.ft_ptr >= 1 && self.ft_ptr <= self.ft_len {
                    self.cur_filt_cutoff = self.cur_filt_cutoff.wrapping_add(self.ft_r[self.ft_ptr - 1]);
                    self.ft_time -= 1;
                    if self.ft_time == 0 {
                        self.ft_ptr += 1;
                    }
                }
            }
        }

        self.write_sid_registers();
        self.frame_idx += 1;
    }

    fn render_sample(&mut self, sample_rate: u32) -> f32 {
        if !self.active {
            return 0.0;
        }
        self.sid.set_sample_rate(sample_rate);

        if self.gate_held && self.auto_release_rem > 0 {
            self.auto_release_rem -= 1;
            if self.auto_release_rem == 0 {
                self.release();
            }
        }

        self.frame_sample_acc += 1.0;
        if self.frame_sample_acc >= self.samples_per_frame {
            self.frame_sample_acc -= self.samples_per_frame;
            self.step_frame();
        }

        let sample = self.sid.render_sample(self.need_mod) * self.dyn_gain;

        // Deactivate voice once release has reached zero and external filter settled
        if !self.gate_held
            && self.sid.env.state == EnvState::Release
            && self.sid.env.hold_zero
            && sample.abs() < 1e-4
        {
            self.active = false;
            return 0.0;
        }

        sample * 0.42
    }
}

pub struct LiveSidSynth {
    voices: [LiveVoice; MAX_VOICES],
    age_counter: u64,
    sample_rate: u32,
    st_l: [u8; MAX_STBL_LEN],
    st_r: [u8; MAX_STBL_LEN],
    st_len: usize,
}

impl LiveSidSynth {
    pub fn new() -> Self {
        Self {
            voices: std::array::from_fn(|_| LiveVoice::new()),
            age_counter: 0,
            sample_rate: 44100,
            st_l: [0; MAX_STBL_LEN],
            st_r: [0; MAX_STBL_LEN],
            st_len: 0,
        }
    }

    pub fn set_sample_rate(&mut self, sr: u32) {
        self.sample_rate = sr.max(8000);
    }

    pub fn set_speed_table(&mut self, st_l: &[u8], st_r: &[u8]) {
        let len = st_l.len().min(st_r.len()).min(MAX_STBL_LEN);
        self.st_l[..len].copy_from_slice(&st_l[..len]);
        self.st_r[..len].copy_from_slice(&st_r[..len]);
        self.st_len = len;
        for v in &mut self.voices {
            if v.active {
                v.set_speed_table(&self.st_l[..len], &self.st_r[..len]);
            }
        }
    }

    pub fn note_on(
        &mut self,
        note: &SidPreviewNote,
        inst_id: u16,
        velocity: f32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    ) {
        self.notes_on(
            std::slice::from_ref(note),
            &[inst_id],
            note.pitch,
            velocity,
            is_6581,
            multispeed,
            auto_release_sec,
        );
    }

    pub fn notes_on(
        &mut self,
        notes: &[SidPreviewNote],
        inst_ids: &[u16],
        key_pitch: i32,
        velocity: f32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    ) {
        if notes.is_empty() {
            return;
        }
        let key_pitch = key_pitch.clamp(12, 108);
        for v in &mut self.voices {
            if v.active && v.gate_held && v.key_pitch == key_pitch {
                v.release();
            }
        }

        for (idx, note) in notes.iter().enumerate() {
            self.age_counter = self.age_counter.wrapping_add(1);
            let age = self.age_counter;
            let slot = self
                .voices
                .iter()
                .position(|v| !v.active)
                .or_else(|| {
                    self.voices
                        .iter()
                        .enumerate()
                        .filter(|(_, v)| !v.gate_held)
                        .min_by_key(|(_, v)| v.sid.env.envelope_counter)
                        .map(|(i, _)| i)
                })
                .unwrap_or_else(|| {
                    self.voices
                        .iter()
                        .enumerate()
                        .min_by_key(|(_, v)| v.age)
                        .map(|(i, _)| i)
                        .unwrap_or(0)
                });

            let inst_id = inst_ids.get(idx).copied().unwrap_or(0);
            self.voices[slot].set_speed_table(&self.st_l[..self.st_len], &self.st_r[..self.st_len]);
            self.voices[slot].trigger(
                note,
                inst_id,
                velocity,
                key_pitch,
                is_6581,
                multispeed,
                auto_release_sec,
                self.sample_rate,
                age,
            );
        }
    }

    pub fn update_params(&mut self, inst_id: u16, patch: &SidSynthPatch) {
        for v in &mut self.voices {
            if v.active && (inst_id == 0 || v.inst_id == inst_id) {
                v.update_params(patch);
            }
        }
    }

    pub fn note_off(&mut self, pitch: i32) {
        if pitch < 0 {
            self.all_notes_off();
            return;
        }
        let pitch = pitch.clamp(12, 108);
        for v in &mut self.voices {
            if v.active && v.gate_held && v.key_pitch == pitch {
                v.release();
            }
        }
    }

    pub fn all_notes_off(&mut self) {
        for v in &mut self.voices {
            v.release();
        }
    }

    pub fn is_any_active(&self) -> bool {
        self.voices.iter().any(|v| v.active)
    }

    #[inline]
    pub fn render_sample(&mut self, sr: u32) -> f32 {
        self.sample_rate = sr.max(8000);
        let mut sum = 0.0f32;
        for v in &mut self.voices {
            if v.active {
                sum += v.render_sample(self.sample_rate);
            }
        }
        sum.clamp(-1.0, 1.0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_test_note(ad: u8, sr: u8, wave: u8) -> SidPreviewNote {
        let mut g = SidGenome::default();
        g.ad = ad;
        g.sr = sr;
        g.firstwave = 0xFF;
        g.wt_len = 1;
        g.wt_wave[0] = wave;
        g.wt_note[0] = 0;
        g.wt_loop = -1;
        g.pt_init = 0x800;
        SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 1.0,
            pitch: 60,
            dyn_val: 0.95,
            genome: g,
            filter: FilterSpec::default(),
            has_filter: 0,
        }
    }

    #[test]
    fn decay_reaches_sustain_level_smoothly() {
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        let note = make_test_note(0x06, 0x46, 0x21);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);

        let mut peak_early = 0.0f32;
        let mut peak_late = 0.0f32;
        for i in 0..44100 {
            let s = synth.render_sample(44100).abs();
            if (200..2200).contains(&i) {
                peak_early = peak_early.max(s);
            }
            if i > 30000 {
                peak_late = peak_late.max(s);
            }
        }
        assert!(peak_early > 0.25, "expected strong attack peak, got {peak_early}");
        assert!(
            peak_late < peak_early * 0.45 && peak_late > peak_early * 0.10,
            "expected decay to ~26% sustain: early={peak_early}, late={peak_late}"
        );
    }

    #[test]
    fn release_works_from_mid_decay_and_exceeds_old_450ms_cap() {
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        let note = make_test_note(0x09, 0xCA, 0x41);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        for _ in 0..8820 {
            synth.render_sample(44100);
        }
        synth.note_off(60);

        let mut peak_at_600ms = 0.0f32;
        for i in 0..44100 {
            let s = synth.render_sample(44100).abs();
            if (25000..28000).contains(&i) {
                peak_at_600ms = peak_at_600ms.max(s);
            }
        }
        assert!(
            peak_at_600ms > 0.02,
            "release should still ring past 450 ms, got {peak_at_600ms}"
        );
    }

    #[test]
    fn onset_starts_at_zero_envelope() {
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        let note = make_test_note(0x19, 0xA6, 0x41);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        let first = synth.render_sample(44100).abs();
        assert!(first < 0.02, "first sample should start near zero via SID ADSR, got {first}");
    }

    #[test]
    fn vibrato_with_gt2_bit7_flag_oscillates_without_rising() {
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        let mut note = make_test_note(0x00, 0xF0, 0x21);
        note.genome.has_vib = 1;
        note.genome.vibdelay = 2;
        // Raw GT2 StL value with bit 7 set (0x80 | 0x04 = 0x84)
        note.genome.vib_cmp = 0x84;
        note.genome.vib_shift = 5;
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);

        let base_freq = synth.voices[0].cur_freq_word;
        let mut min_freq = base_freq;
        let mut max_freq = base_freq;
        // Render 2 seconds (100 PAL frames)
        for _ in 0..(44100 * 2) {
            synth.render_sample(44100);
            let f = synth.voices[0].cur_freq_word;
            min_freq = min_freq.min(f);
            max_freq = max_freq.max(f);
        }
        let end_freq = synth.voices[0].cur_freq_word;
        assert!(
            max_freq > base_freq && min_freq <= base_freq,
            "expected symmetric vibrato around base={base_freq}, got min={min_freq}, max={max_freq}"
        );
        assert!(
            (end_freq - base_freq).abs() <= (max_freq - min_freq),
            "pitch drifted away from base={base_freq}: end={end_freq}, min={min_freq}, max={max_freq}"
        );
        assert!(
            max_freq - base_freq < base_freq / 8,
            "vibrato ran away upward: base={base_freq}, max={max_freq}"
        );
    }

    #[test]
    fn live_synth_and_offline_renderer_match_on_same_genome() {
        let mut g = SidGenome::default();
        g.ad = 0x16;
        g.sr = 0x85;
        g.gatetimer = 0x40; // no gateoff subtraction
        g.firstwave = 0xFF;
        g.wt_len = 1;
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0;
        g.wt_loop = -1;
        g.pt_init = 0x0500;
        g.pt_lfo_ticks = 12;
        g.pt_lfo_speed = 8;
        g.has_vib = 1;
        g.vibdelay = 4;
        g.vib_cmp = 0x84;
        g.vib_shift = 5;

        let mut fs = FilterSpec::default();
        fs.filt_enabled = 1;
        fs.filt_mode = 0x90;
        fs.filt_cutoff = 0x58;
        fs.filt_res = 6;
        fs.filt_voice_mask = 0x01;

        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let (off_wav, _) = renderer.synthesize_genome(&g, 60, 0.30, 1.0, 1, Some(&fs), false);

        let mut live = LiveSidSynth::new();
        live.set_sample_rate(44100);
        let note = SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.30,
            pitch: 60,
            dyn_val: 1.0,
            genome: g,
            filter: fs,
            has_filter: 1,
        };
        live.note_on(&note, 1, 1.0, false, 1, 0.30);
        let n = off_wav.len().min(26460);
        let mut live_wav = Vec::with_capacity(n);
        for _ in 0..n {
            live_wav.push(live.render_sample(44100));
        }

        // Compare 10 ms RMS envelopes (normalized by gain)
        let win = 441;
        let nb = n / win;
        let mut dot = 0.0f64;
        let mut na = 0.0f64;
        let mut nb_sq = 0.0f64;
        for b in 0..nb {
            let ea = (off_wav[b * win..(b + 1) * win].iter().map(|v| (*v as f64) * (*v as f64)).sum::<f64>() / win as f64).sqrt();
            let eb = (live_wav[b * win..(b + 1) * win].iter().map(|v| (*v as f64) * (*v as f64)).sum::<f64>() / win as f64).sqrt();
            dot += ea * eb;
            na += ea * ea;
            nb_sq += eb * eb;
        }
        let env_cos = dot / (na.sqrt() * nb_sq.sqrt()).max(1e-12);
        assert!(env_cos > 0.98, "expected LiveSidSynth and FastGt2SidRenderer envelopes to match (>0.98), got {env_cos}");
    }

    #[test]
    fn note_off_clamps_out_of_range_pitch_symmetrically() {
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        let note_high = make_test_note(0x06, 0xA6, 0x21);
        let note_low = make_test_note(0x06, 0xA6, 0x41);

        synth.notes_on(std::slice::from_ref(&note_high), &[1], 120, 1.0, false, 1, 0.0);
        synth.notes_on(std::slice::from_ref(&note_low), &[1], 5, 1.0, false, 1, 0.0);
        assert!(synth.voices.iter().any(|v| v.active && v.gate_held && v.key_pitch == 108));
        assert!(synth.voices.iter().any(|v| v.active && v.gate_held && v.key_pitch == 12));

        synth.note_off(120);
        assert!(synth.voices.iter().all(|v| !(v.gate_held && v.key_pitch == 108)));
        assert!(synth.voices.iter().any(|v| v.active && v.gate_held && v.key_pitch == 12));

        synth.note_off(5);
        assert!(synth.voices.iter().all(|v| !v.gate_held));
    }

    #[test]
    fn live_voice_executes_inline_wtbl_fx_f7_fc_fd_fb() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.wt_len = 5;
        note.genome.wt_wave[0] = 0x41;
        note.genome.wt_note[0] = 0x00;
        note.genome.wt_wave[1] = 0xF7;
        note.genome.wt_note[1] = 0x21; // Set wave -> Triangle
        note.genome.wt_wave[2] = 0xFC;
        note.genome.wt_note[2] = 0x48; // Set cutoff
        note.genome.wt_wave[3] = 0xFD;
        note.genome.wt_note[3] = 0x0A; // Set master vol
        note.genome.wt_wave[4] = 0xFB;
        note.genome.wt_note[4] = 0x00; // Stop filter

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        for _ in 0..(44100 / 8) {
            let _ = synth.render_sample(44100);
        }
        let v = &synth.voices[0];
        assert_eq!(v.cur_wave, 0x21);
        assert_eq!(v.cur_filt_cutoff, 0x48);
        assert_eq!(v.cur_master_vol, 0x0A);
        assert!(!v.has_filter);
    }

    #[test]
    fn wtbl_f1_f2_f4_execute_tickn_effects_on_same_frame() {
        // 0xF1 porta up executes TICKNEFFECTS on the same frame
        let mut note_up = make_test_note(0x00, 0xF0, 0x21);
        note_up.genome.firstwave = 0x21;
        note_up.genome.wt_len = 2;
        note_up.genome.wt_wave[0] = 0xF1;
        note_up.genome.wt_note[0] = 0x20;
        note_up.genome.wt_wave[1] = 0xFE;
        note_up.genome.wt_note[1] = 0x00;

        let mut synth_up = LiveSidSynth::new();
        synth_up.set_sample_rate(44100);
        synth_up.note_on(&note_up, 1, 1.0, false, 1, 0.0);
        let base_freq = synth_up.voices[0].cur_freq_word;
        synth_up.voices[0].step_frame();
        assert_eq!(synth_up.voices[0].porta_speed, 0x20);
        assert_eq!(
            synth_up.voices[0].cur_freq_word,
            base_freq + 0x20,
            "0xF1 must step portamento in TICKNEFFECTS on its execution frame"
        );

        // 0xF2 porta down executes TICKNEFFECTS on the same frame
        let mut note_dn = make_test_note(0x00, 0xF0, 0x21);
        note_dn.genome.firstwave = 0x21;
        note_dn.genome.wt_len = 2;
        note_dn.genome.wt_wave[0] = 0xF2;
        note_dn.genome.wt_note[0] = 0x15;
        note_dn.genome.wt_wave[1] = 0xFE;
        note_dn.genome.wt_note[1] = 0x00;

        let mut synth_dn = LiveSidSynth::new();
        synth_dn.set_sample_rate(44100);
        synth_dn.note_on(&note_dn, 1, 1.0, false, 1, 0.0);
        let base_freq_dn = synth_dn.voices[0].cur_freq_word;
        synth_dn.voices[0].step_frame();
        assert_eq!(synth_dn.voices[0].porta_speed, -0x15);
        assert_eq!(
            synth_dn.voices[0].cur_freq_word,
            base_freq_dn - 0x15,
            "0xF2 must step portamento in TICKNEFFECTS on its execution frame"
        );

        // 0xF4 vibrato executes TICKNEFFECTS on the same frame
        let mut note_vib = make_test_note(0x00, 0xF0, 0x21);
        note_vib.genome.firstwave = 0x21;
        note_vib.genome.has_vib = 0;
        note_vib.genome.vibdelay = 0;
        note_vib.genome.vib_cmp = 4;
        note_vib.genome.vib_shift = 4;
        note_vib.genome.wt_len = 2;
        note_vib.genome.wt_wave[0] = 0xF4;
        note_vib.genome.wt_note[0] = 0x01;
        note_vib.genome.wt_wave[1] = 0xFE;
        note_vib.genome.wt_note[1] = 0x00;

        let mut synth_vib = LiveSidSynth::new();
        synth_vib.set_sample_rate(44100);
        synth_vib.note_on(&note_vib, 1, 1.0, false, 1, 0.0);
        let base_freq_vib = synth_vib.voices[0].cur_freq_word;
        synth_vib.voices[0].step_frame();
        assert!(synth_vib.voices[0].has_stbl);
        assert_ne!(
            synth_vib.voices[0].cur_freq_word,
            base_freq_vib,
            "0xF4 must step vibrato in TICKNEFFECTS on its execution frame"
        );
    }

    #[test]
    fn wtbl_out_of_range_table_jumps_f8_f9_fa_stop_instead_of_clamping() {
        // 0xF8 out-of-range (> wt_len) stops wt_ptr at 0
        let mut note_f8_hi = make_test_note(0x00, 0xF0, 0x41);
        note_f8_hi.genome.firstwave = 0x41;
        note_f8_hi.genome.wt_len = 2;
        note_f8_hi.genome.wt_wave[0] = 0xF8;
        note_f8_hi.genome.wt_note[0] = 99;
        note_f8_hi.genome.wt_wave[1] = 0x21;

        let mut synth_hi = LiveSidSynth::new();
        synth_hi.set_sample_rate(44100);
        synth_hi.note_on(&note_f8_hi, 1, 1.0, false, 1, 0.0);
        synth_hi.voices[0].step_frame();
        assert_eq!(synth_hi.voices[0].wt_ptr, 0, "0xF8 > wt_len must stop WTBL (ptr=0)");

        // 0xF8 target 0 stops wt_ptr at 0
        let mut note_f8_zero = make_test_note(0x00, 0xF0, 0x41);
        note_f8_zero.genome.firstwave = 0x41;
        note_f8_zero.genome.wt_len = 2;
        note_f8_zero.genome.wt_wave[0] = 0xF8;
        note_f8_zero.genome.wt_note[0] = 0;

        let mut synth_zero = LiveSidSynth::new();
        synth_zero.set_sample_rate(44100);
        synth_zero.note_on(&note_f8_zero, 1, 1.0, false, 1, 0.0);
        synth_zero.voices[0].step_frame();
        assert_eq!(synth_zero.voices[0].wt_ptr, 0, "0xF8 00 must stop WTBL (ptr=0)");

        // 0xF9 / 0xFA out-of-range (> pt_len / > ft_len) stop their tables instead of clamping
        let mut note_f9_fa = make_test_note(0x00, 0xF0, 0x41);
        note_f9_fa.genome.firstwave = 0x41;
        note_f9_fa.genome.wt_len = 3;
        note_f9_fa.genome.wt_wave[0] = 0xF9;
        note_f9_fa.genome.wt_note[0] = 99;
        note_f9_fa.genome.wt_wave[1] = 0xFA;
        note_f9_fa.genome.wt_note[1] = 99;
        note_f9_fa.genome.wt_wave[2] = 0xFE;
        note_f9_fa.genome.wt_note[2] = 0x00;
        note_f9_fa.has_filter = 1;
        note_f9_fa.filter.filt_enabled = 1;
        note_f9_fa.filter.filt_mode = 0x90;
        note_f9_fa.filter.filt_cutoff = 0x60;

        let mut synth_pf = LiveSidSynth::new();
        synth_pf.set_sample_rate(44100);
        synth_pf.note_on(&note_f9_fa, 1, 1.0, false, 1, 0.0);
        assert!(synth_pf.voices[0].pt_len > 0 && synth_pf.voices[0].ft_len > 0);
        synth_pf.voices[0].step_frame(); // 0xF9 99
        assert_eq!(synth_pf.voices[0].pt_ptr, 0, "0xF9 > pt_len must stop PTBL (ptr=0)");
        assert!(!synth_pf.voices[0].run_pulse_exec);
        synth_pf.voices[0].step_frame(); // 0xFA 99
        assert_eq!(synth_pf.voices[0].ft_ptr, 0, "0xFA > ft_len must stop FTBL (ptr=0)");
    }

    #[test]
    fn wtbl_fc_does_not_enable_has_filter() {
        let mut note = make_test_note(0x00, 0xF0, 0x21);
        note.genome.firstwave = 0x21;
        note.genome.wt_len = 2;
        note.genome.wt_wave[0] = 0xFC;
        note.genome.wt_note[0] = 0x37;
        note.genome.wt_wave[1] = 0xFE;
        note.genome.wt_note[1] = 0x00;
        note.has_filter = 0;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        assert!(!synth.voices[0].has_filter);
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_filt_cutoff, 0x37);
        assert!(
            !synth.voices[0].has_filter,
            "0xFC must set cutoff only without enabling $D417 filter routing"
        );
    }

    #[test]
    fn wtbl_f7_pulse_enables_run_pulse_exec_and_builds_ptbl() {
        let mut note = make_test_note(0x00, 0xF0, 0x21);
        note.genome.wt_len = 2;
        note.genome.wt_wave[0] = 0x21;
        note.genome.wt_note[0] = 0x00;
        note.genome.wt_wave[1] = 0xF7;
        note.genome.wt_note[1] = 0x41; // Switch to Pulse wave
        note.genome.pt_init = 0x0400;
        note.genome.pt_lfo_ticks = 8;
        note.genome.pt_lfo_speed = 4;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        assert!(
            synth.voices[0].run_pulse_exec,
            "0xF7 0x41 in WTBL must enable run_pulse_exec"
        );
        assert!(
            synth.voices[0].pt_len > 0 && synth.voices[0].pt_ptr >= 1,
            "0xF7 0x41 in WTBL must build PTBL (pt_len={})",
            synth.voices[0].pt_len
        );

        // Step past 0xF7 0x41 and advance PTBL LFO
        synth.voices[0].step_frame();
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_wave, 0x41);
        assert_ne!(
            synth.voices[0].cur_pulse, 0x0400,
            "PTBL LFO should modulate pulse width after 0xF7 0x41"
        );
    }

    #[test]
    fn update_params_modulates_sustained_voice_without_resetting_envelope() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.has_filter = 1;
        note.filter.filt_enabled = 1;
        note.filter.filt_mode = 0x90;
        note.filter.filt_cutoff = 0x30;
        note.filter.filt_res = 4;
        note.filter.filt_voice_mask = 0x01;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 7, 1.0, false, 1, 0.0);

        for _ in 0..4410 {
            let _ = synth.render_sample(44100);
        }
        assert!(synth.voices[0].active && synth.voices[0].gate_held);
        let env_before = synth.voices[0].sid.env.envelope_counter;
        assert!(env_before > 200, "expected sustained envelope before update, got {env_before}");

        let mut updated_genome = note.genome;
        updated_genome.ad = 0x24;
        updated_genome.sr = 0xB8;
        updated_genome.pt_init = 0x0380;
        updated_genome.wt_wave[0] = 0x21;
        let mut updated_filter = note.filter;
        updated_filter.filt_cutoff = 0xB4;
        updated_filter.filt_res = 9;
        let patch = SidSynthPatch {
            genome: updated_genome,
            filter: updated_filter,
            has_filter: 1,
        };
        synth.update_params(7, &patch);

        let v = &synth.voices[0];
        assert!(v.active && v.gate_held);
        assert_eq!(v.cur_ad, 0x24);
        assert_eq!(v.cur_sr, 0xB8);
        assert_eq!(v.cur_filt_cutoff, 0xB4);
        assert_eq!(v.cur_filt_res, 9);
        assert_eq!(v.cur_pulse, 0x0380);
        assert_eq!(v.cur_wave, 0x21);
        assert_eq!(
            v.sid.env.envelope_counter, env_before,
            "update_params must not reset envelope counter"
        );

        let mut peak_after = 0.0f32;
        for _ in 0..441 {
            peak_after = peak_after.max(synth.render_sample(44100).abs());
        }
        assert!(peak_after > 0.05, "sustained note dropped to silence after update_params: {peak_after}");
    }

    #[test]
    fn trigger_velocity_scales_rms_and_peak_proportionally() {
        let note = make_test_note(0x00, 0xF0, 0x21);

        let mut synth_soft = LiveSidSynth::new();
        synth_soft.set_sample_rate(44100);
        synth_soft.note_on(&note, 1, 0.25, false, 1, 0.0);

        let mut synth_loud = LiveSidSynth::new();
        synth_loud.set_sample_rate(44100);
        synth_loud.note_on(&note, 1, 1.0, false, 1, 0.0);

        let mut rms_soft = 0.0f64;
        let mut rms_loud = 0.0f64;
        let mut peak_soft = 0.0f32;
        let mut peak_loud = 0.0f32;
        let n = 8820;
        for _ in 0..n {
            let s = synth_soft.render_sample(44100);
            let l = synth_loud.render_sample(44100);
            rms_soft += (s as f64) * (s as f64);
            rms_loud += (l as f64) * (l as f64);
            peak_soft = peak_soft.max(s.abs());
            peak_loud = peak_loud.max(l.abs());
        }
        rms_soft = (rms_soft / n as f64).sqrt();
        rms_loud = (rms_loud / n as f64).sqrt();

        assert!(peak_soft > 0.02, "soft velocity (0.25) must remain clearly audible, got {peak_soft}");
        assert!(
            peak_loud > peak_soft * 2.0 && rms_loud > rms_soft * 2.0,
            "velocity 1.0 should be >2x louder than 0.25: soft=({rms_soft:.4},{peak_soft:.4}), loud=({rms_loud:.4},{peak_loud:.4})"
        );
    }

    #[test]
    fn retrigger_simulates_hard_restart_and_legato_without_cold_reset() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.gatetimer = 0x02;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        for _ in 0..2205 {
            let _ = synth.render_sample(44100);
        }
        synth.note_off(60);

        let mut legato_note = make_test_note(0x00, 0xF0, 0x41);
        legato_note.pitch = 64;
        legato_note.genome.firstwave = 0xFF;
        let acc_before = synth.voices[0].sid.wave.accumulator;
        synth.voices[0].trigger(&legato_note, 1, 1.0, 64, false, 1, 0.0, 44100, 2);
        assert!(synth.voices[0].initialized);
        assert_eq!(synth.voices[0].sid.wave.accumulator, acc_before);
    }

    #[test]
    fn trigger_hr_ticks_zero_and_inactive_skip_forced_hr_and_nan_velocity_falls_back_to_one() {
        // 1. NaN velocity falls back to 1.0 (not NaN dyn_gain!)
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.gatetimer = 0x00; // hr_ticks == 0
        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, f32::NAN, false, 1, 0.0);
        assert!(
            synth.voices[0].dyn_gain.is_finite()
                && (synth.voices[0].dyn_gain - note.dyn_val).abs() < 1e-6,
            "NaN velocity must fall back to 1.0 (dyn_gain == dyn_val), got dyn_gain={}",
            synth.voices[0].dyn_gain
        );
        for _ in 0..441 {
            let s = synth.render_sample(44100);
            assert!(s.is_finite(), "rendered sample must remain finite after NaN velocity");
        }

        // 2. Active retrigger with gatetimer = 0x00 (hr_ticks == 0) does zero forced HR (envelope stays high)
        let env_active_before = synth.voices[0].sid.env.envelope_counter;
        assert!(env_active_before > 200);
        synth.voices[0].trigger(&note, 1, 1.0, 60, false, 1, 0.0, 44100, 2);
        assert!(
            synth.voices[0].sid.env.envelope_counter > 200,
            "hr_ticks == 0 must not discharge envelope via forced HR (got {})",
            synth.voices[0].sid.env.envelope_counter
        );

        // 3. Active retrigger with gatetimer = 0x40 (hr_ticks == 0, no_gate_off) renders 0 samples
        note.genome.gatetimer = 0x40;
        let acc_before_no_gate = synth.voices[0].sid.wave.accumulator;
        synth.voices[0].trigger(&note, 1, 1.0, 60, false, 1, 0.0, 44100, 3);
        assert_eq!(
            synth.voices[0].sid.wave.accumulator, acc_before_no_gate,
            "hr_ticks == 0 with no_gate_off must render zero samples"
        );

        // 4. Inactive retrigger (after release) with hr_ticks == 2 must skip dummy HR rendering
        note.genome.gatetimer = 0x02;
        synth.voices[0].active = false;
        let acc_inactive_before = synth.voices[0].sid.wave.accumulator;
        synth.voices[0].trigger(&note, 1, 1.0, 60, false, 1, 0.0, 44100, 4);
        assert_eq!(
            synth.voices[0].sid.wave.accumulator, acc_inactive_before,
            "inactive voice trigger must not render/discard dummy HR samples"
        );
    }

    #[test]
    fn update_params_preserves_expired_oneshot_envelopes_and_vib_delay() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.pt_init = 0x0400;
        note.genome.pt_att_ticks = 3;
        note.genome.pt_att_delta = 16;
        note.genome.pt_lfo_speed = 0;
        note.genome.has_vib = 1;
        note.genome.vibdelay = 6;
        note.genome.vib_cmp = 4;
        note.genome.vib_shift = 4;
        note.has_filter = 1;
        note.filter.filt_enabled = 1;
        note.filter.filt_mode = 0x90;
        note.filter.filt_cutoff = 0x40;
        note.filter.filt_res = 4;
        note.filter.filt_voice_mask = 0x01;
        note.filter.filt_env_ticks = 3;
        note.filter.filt_env_delta = 8;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 5, 1.0, false, 1, 0.0);

        // Advance enough frames so one-shot PTBL & FTBL finish (pt_ptr == 0, ft_ptr == 0)
        // and vib_delay counts down to 1 (vibrato already engaged).
        for _ in 0..8 {
            synth.voices[0].step_frame();
        }
        let v_before = &synth.voices[0];
        assert_eq!(v_before.pt_ptr, 0, "one-shot PTBL must have expired");
        assert_eq!(v_before.ft_ptr, 0, "one-shot FTBL must have expired");
        assert_eq!(v_before.vib_delay, 1, "vib_delay must have counted down to 1");
        let settled_pw = v_before.cur_pulse;
        let settled_cutoff = v_before.cur_filt_cutoff;
        assert_ne!(settled_pw, 0x0400);
        assert_ne!(settled_cutoff, 0x40);

        // Tweak unrelated ADSR parameters via update_params
        let mut tweaked_genome = note.genome;
        tweaked_genome.ad = 0x15;
        tweaked_genome.sr = 0xC8;
        synth.update_params(
            5,
            &SidSynthPatch {
                genome: tweaked_genome,
                filter: note.filter,
                has_filter: 1,
            },
        );

        let v_after = &synth.voices[0];
        assert_eq!(v_after.cur_ad, 0x15);
        assert_eq!(v_after.cur_sr, 0xC8);
        assert_eq!(v_after.pt_ptr, 0, "update_params must NOT restart expired one-shot PW envelope");
        assert_eq!(v_after.cur_pulse, settled_pw, "update_params must preserve settled PW");
        assert_eq!(v_after.ft_ptr, 0, "update_params must NOT restart expired one-shot filter envelope");
        assert_eq!(
            v_after.cur_filt_cutoff, settled_cutoff,
            "update_params must preserve settled filter cutoff"
        );
        assert_eq!(
            v_after.vib_delay, 1,
            "update_params must NOT reset vib_delay when unrelated params are tweaked"
        );
    }

    #[test]
    fn ptbl_explicit_pt_len_overrides_parametric_fields_and_loops() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        // Stale legacy parametric fields that MUST be ignored when pt_len > 0
        note.genome.pt_init = 0x0900;
        note.genome.pt_att_ticks = 5;
        note.genome.pt_att_delta = 30;
        note.genome.pt_lfo_ticks = 20;
        note.genome.pt_lfo_speed = 12;
        // Explicit PTBL: init 0x0200, +16 for 2 ticks, -16 for 2 ticks, loop to row 2 (0-based 1)
        note.genome.pt_len = 3;
        note.genome.pt_loop = 1;
        note.genome.pt_l[0] = 0x82;
        note.genome.pt_r[0] = 0x00;
        note.genome.pt_l[1] = 0x02;
        note.genome.pt_r[1] = 0x10;
        note.genome.pt_l[2] = 0x02;
        note.genome.pt_r[2] = 0xF0;

        let mut pt_l = [0u8; MAX_MOD_TBL_LEN];
        let mut pt_r = [0u8; MAX_MOD_TBL_LEN];
        let len = build_ptbl_into(&note.genome, &mut pt_l, &mut pt_r);
        assert_eq!(len, 4);
        assert_eq!(&pt_l[..4], &[0x82, 0x02, 0x02, 0xFF]);
        assert_eq!(&pt_r[..4], &[0x00, 0x10, 0xF0, 0x02]);

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        assert_eq!(synth.voices[0].cur_pulse, 0x0200);
        synth.voices[0].step_frame(); // row 1: 0x82 0x00 -> cur_pulse=0x0200, pt_ptr=2
        assert_eq!(synth.voices[0].cur_pulse, 0x0200);
        synth.voices[0].step_frame(); // row 2 tick 1: +0x10
        assert_eq!(synth.voices[0].cur_pulse, 0x0210);
        synth.voices[0].step_frame(); // row 2 tick 2: +0x10 -> pt_ptr=3
        assert_eq!(synth.voices[0].cur_pulse, 0x0220);
        synth.voices[0].step_frame(); // row 3 tick 1: -0x10
        assert_eq!(synth.voices[0].cur_pulse, 0x0210);
        synth.voices[0].step_frame(); // row 3 tick 2: -0x10 -> pt_ptr=4 (0xFF 0x02 -> 2)
        assert_eq!(synth.voices[0].cur_pulse, 0x0200);
        synth.voices[0].step_frame(); // loops back to row 2 -> +0x10
        assert_eq!(synth.voices[0].cur_pulse, 0x0210);
    }

    #[test]
    fn filter_voice_mask_d417_preserves_zero_and_non_v1_masks_without_forcing_bit0() {
        // 1. ft_len == 0 with explicit VoiceMask == 0x00 must stay 0x00 (not 0x03 or 0x01)
        let mut note_zero = make_test_note(0x00, 0xF0, 0x21);
        note_zero.genome.firstwave = 0x21;
        note_zero.has_filter = 1;
        note_zero.filter.filt_enabled = 1;
        note_zero.filter.filt_mode = 0x90;
        note_zero.filter.filt_cutoff = 0x60;
        note_zero.filter.filt_res = 5;
        note_zero.filter.filt_voice_mask = 0x00;

        let (_, static_ft_r) = FastGt2SidRenderer::build_temp_ftbl_static(&note_zero.filter, false, 60);
        assert_eq!(static_ft_r[0] & 0x0F, 0x00, "build_temp_ftbl_static must preserve VoiceMask == 0");

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note_zero, 1, 1.0, false, 1, 0.0);
        assert_eq!(synth.voices[0].cur_filt_mask, 0x00);
        assert_eq!(synth.voices[0].sid.filter.filt_mask(), 0x00);

        // 2. ft_len == 0 with 0x02 and 0x04 must preserve exact bits without forced | 0x01
        for mask in [0x02u8, 0x04u8] {
            let mut note_m = note_zero;
            note_m.filter.filt_voice_mask = mask;
            synth.note_on(&note_m, 1, 1.0, false, 1, 0.0);
            let active_v = synth.voices.iter().find(|v| v.active && v.gate_held).unwrap();
            assert_eq!(active_v.cur_filt_mask, mask);
            assert_eq!(active_v.sid.filter.filt_mask(), mask);
        }

        // 3. Explicit ft_len > 0 updates $D417 mask from ft_r & 0x0F, and WTBL $FB updates it too
        let mut note_ft = make_test_note(0x00, 0xF0, 0x21);
        note_ft.genome.firstwave = 0x21;
        note_ft.genome.wt_len = 3;
        note_ft.genome.wt_wave[0] = 0x02;
        note_ft.genome.wt_note[0] = 0x80;
        note_ft.genome.wt_wave[1] = 0xFB;
        note_ft.genome.wt_note[1] = 0xA2; // res=0xA, mask=0x02
        note_ft.genome.wt_wave[2] = 0xFE;
        note_ft.genome.wt_note[2] = 0x00;
        note_ft.has_filter = 1;
        note_ft.filter.filt_enabled = 1;
        note_ft.filter.ft_len = 4;
        note_ft.filter.ft_loop = -1;
        note_ft.filter.ft_l[0] = 0x90;
        note_ft.filter.ft_r[0] = 0x54; // res=5, mask=0x04
        note_ft.filter.ft_l[1] = 0x00;
        note_ft.filter.ft_r[1] = 0x60;
        note_ft.filter.ft_l[2] = 0xA0;
        note_ft.filter.ft_r[2] = 0x30; // res=3, mask=0x00
        note_ft.filter.ft_l[3] = 0x00;
        note_ft.filter.ft_r[3] = 0x70;

        let mut synth_ft = LiveSidSynth::new();
        synth_ft.set_sample_rate(44100);
        synth_ft.note_on(&note_ft, 2, 1.0, false, 1, 0.0);
        // Tick 0 executed FTBL row 0 (mask=0x04)
        assert_eq!(synth_ft.voices[0].sid.filter.filt_mask(), 0x04);
        synth_ft.voices[0].step_frame(); // FTBL row 2 (mask=0x00), WTBL delay tick 1
        assert_eq!(synth_ft.voices[0].sid.filter.filt_mask(), 0x00);
        synth_ft.voices[0].step_frame(); // WTBL delay tick 2
        synth_ft.voices[0].step_frame(); // WTBL delay completes -> advances to 0xFB
        synth_ft.voices[0].step_frame(); // WTBL 0xFB 0xA2 -> mask=0x02
        assert_eq!(synth_ft.voices[0].cur_filt_res, 0x0A);
        assert_eq!(synth_ft.voices[0].sid.filter.filt_mask(), 0x02);
    }

    #[test]
    fn wtbl_f1_to_f4_read_stbl_and_f8_to_fa_index_consistently_with_audio_player() {
        // STBL: #1 = 0x0030 (fixed porta speed 48), #2 = 0x82,0x03 (calc vib: cmp=2, shift=3)
        let st_l = [0x00u8, 0x82u8];
        let st_r = [0x30u8, 0x03u8];

        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.pt_len = 3;
        note.genome.pt_loop = -1;
        note.genome.pt_l[0] = 0x88;
        note.genome.pt_r[0] = 0x00;
        note.genome.pt_l[1] = 0x82;
        note.genome.pt_r[1] = 0x34;
        note.genome.pt_l[2] = 0x84;
        note.genome.pt_r[2] = 0x56;

        note.has_filter = 1;
        note.filter.filt_enabled = 1;
        note.filter.ft_len = 4;
        note.filter.ft_loop = -1;
        note.filter.ft_l[0] = 0x90;
        note.filter.ft_r[0] = 0x21;
        note.filter.ft_l[1] = 0x00;
        note.filter.ft_r[1] = 0x40;
        note.filter.ft_l[2] = 0xA0;
        note.filter.ft_r[2] = 0x44;
        note.filter.ft_l[3] = 0x00;
        note.filter.ft_r[3] = 0x90;

        // WTBL:
        // 1: F1 01 (porta up from STBL #1 -> +0x30)
        // 2: F2 01 (porta down from STBL #1 -> -0x30)
        // 3: F1 00 (clear porta_speed to 0 so F3/F4 can be observed cleanly)
        // 4: F3 01 (toneporta toward target_freq_word by STBL #1 -> +0x30)
        // 5: F4 02 (vibrato step using STBL #2)
        // 6: F9 03 (jump PTBL -> row 3: 0x84 0x56 => pulse 0x0456)
        // 7: FB 00 (stop filter)
        // 8: F8 10 (jump WTBL -> row 10, skipping row 9)
        // 9: F5 99 (must be skipped!)
        // 10: FA 03 (restart FTBL at row 3 -> mode 0xA0, res=4, mask=4, cutoff=0x90)
        // 11: FE 00 (stop WTBL)
        note.genome.wt_len = 11;
        note.genome.wt_wave[..11].copy_from_slice(&[0xF1, 0xF2, 0xF1, 0xF3, 0xF4, 0xF9, 0xFB, 0xF8, 0xF5, 0xFA, 0xFE]);
        note.genome.wt_note[..11].copy_from_slice(&[0x01, 0x01, 0x00, 0x01, 0x02, 0x03, 0x00, 0x0A, 0x99, 0x03, 0x00]);

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.set_speed_table(&st_l, &st_r);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);

        let base_freq = synth.voices[0].cur_freq_word;
        // 1: F1 01 -> porta_speed = +0x30
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].porta_speed, 0x30);
        assert_eq!(synth.voices[0].cur_freq_word, base_freq + 0x30);

        // 2: F2 01 -> porta_speed = -0x30
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].porta_speed, -0x30);
        assert_eq!(synth.voices[0].cur_freq_word, base_freq);

        // 3: F1 00 -> porta_speed = 0
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].porta_speed, 0);

        // 4: F3 01 -> toneporta toward target_freq_word by STBL #1 (+0x30)
        synth.voices[0].cur_freq_word = base_freq - 100;
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_freq_word, base_freq - 100 + 0x30);

        // 5: F4 02 -> vibrato using STBL #2 (calc vib: diff >> 3)
        let pre_vib_freq = synth.voices[0].cur_freq_word;
        let expected_vib_spd = calc_gt2_stbl_speed(2, synth.voices[0].last_note, &st_l, &st_r);
        assert!(expected_vib_spd > 0);
        synth.voices[0].step_frame();
        assert_eq!(
            (synth.voices[0].cur_freq_word - pre_vib_freq).abs(),
            expected_vib_spd,
            "0xF4 must step vibrato by STBL #2 speed"
        );

        // 6: F9 03 -> PTBL jumps to row 3 (0x84, 0x56) -> cur_pulse = 0x0456
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_pulse, 0x0456);

        // 7: FB 00 -> stops filter
        synth.voices[0].step_frame();
        assert!(!synth.voices[0].has_filter);

        // 8: F8 10 -> jumps to row 10 without advancing over row 9
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].wt_ptr, 10);

        // 10: FA 03 -> re-enables filter, sets ft_ptr = 3, and FILTEREXEC runs FTBL row 3 on the SAME tick!
        // (mode 0xA0, res=4, mask=4, cut=0x90); row 9 (0xF5 0x99) was skipped
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_ad, 0x00);
        assert!(synth.voices[0].has_filter);
        assert_eq!(synth.voices[0].wt_ptr, 11);
        assert_eq!(synth.voices[0].cur_filt_mode, 0xA0);
        assert_eq!(synth.voices[0].cur_filt_res, 0x04);
        assert_eq!(synth.voices[0].cur_filt_mask, 0x04);
        assert_eq!(synth.voices[0].cur_filt_cutoff, 0x90);
        assert_eq!(synth.voices[0].sid.filter.filt_mask(), 0x04);

        // 11: FE 00 -> stops WTBL; FTBL reaches end jump (0xFF 0x00 -> 0) and holds values
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].wt_ptr, 0);
        assert_eq!(synth.voices[0].ft_ptr, 0);
        assert_eq!(synth.voices[0].cur_filt_mode, 0xA0);
        assert_eq!(synth.voices[0].cur_filt_res, 0x04);
        assert_eq!(synth.voices[0].cur_filt_mask, 0x04);
        assert_eq!(synth.voices[0].cur_filt_cutoff, 0x90);
        assert_eq!(synth.voices[0].sid.filter.filt_mask(), 0x04);
    }

    #[test]
    fn has_stbl_vibdelay_fallback_requires_valid_vibrato_params() {
        // 1. Leftover vibdelay > 0 with has_vib == 0 and zero vib_cmp/vib_shift must NOT enable has_stbl
        let mut no_vib = make_test_note(0x00, 0xF0, 0x41);
        no_vib.genome.has_vib = 0;
        no_vib.genome.vibdelay = 3;
        no_vib.genome.vib_cmp = 0;
        no_vib.genome.vib_shift = 0;

        let mut synth_off = LiveSidSynth::new();
        synth_off.set_sample_rate(44100);
        synth_off.note_on(&no_vib, 1, 1.0, false, 1, 0.0);
        assert!(!synth_off.voices[0].has_stbl);
        let base_freq = synth_off.voices[0].cur_freq_word;
        for _ in 0..8 {
            synth_off.voices[0].step_frame();
            assert_eq!(
                synth_off.voices[0].cur_freq_word, base_freq,
                "vibdelay without has_vib or vibrato params must not wobble pitch"
            );
        }

        // update_params with vibdelay > 0 and cleared vib params must also keep has_stbl = false
        let mut tweaked = no_vib.genome;
        tweaked.ad = 0x15;
        synth_off.update_params(
            1,
            &SidSynthPatch {
                genome: tweaked,
                filter: no_vib.filter,
                has_filter: 0,
            },
        );
        assert!(!synth_off.voices[0].has_stbl);

        // 2. Fallback activates when has_vib == 0 but vibdelay > 0 AND vib_cmp/vib_shift are non-zero
        let mut fallback_vib = make_test_note(0x00, 0xF0, 0x41);
        fallback_vib.genome.has_vib = 0;
        fallback_vib.genome.vibdelay = 2;
        fallback_vib.genome.vib_cmp = 4;
        fallback_vib.genome.vib_shift = 4;

        let mut synth_fb = LiveSidSynth::new();
        synth_fb.set_sample_rate(44100);
        synth_fb.note_on(&fallback_vib, 2, 1.0, false, 1, 0.0);
        assert!(synth_fb.voices[0].has_stbl);
        let fb_base = synth_fb.voices[0].cur_freq_word;
        // Tick 0 ran wt_wave[0] (skip_tickn_effects = true); frame 1 decrements vib_delay 2 -> 1
        synth_fb.voices[0].step_frame();
        assert_eq!(synth_fb.voices[0].vib_delay, 1);
        assert_eq!(synth_fb.voices[0].cur_freq_word, fb_base);
        // Frame 2 engages vibrato
        synth_fb.voices[0].step_frame();
        assert_ne!(
            synth_fb.voices[0].cur_freq_word, fb_base,
            "valid vibdelay + vib_cmp/vib_shift fallback must modulate pitch after delay"
        );
    }

    #[test]
    fn update_params_resets_pt_and_ft_cursors_when_switching_explicit_table_to_parametric() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.pt_init = 0x0500;
        note.genome.pt_att_ticks = 3;
        note.genome.pt_att_delta = 16;
        note.genome.pt_lfo_ticks = 8;
        note.genome.pt_lfo_speed = 4;
        note.genome.pt_len = 3;
        note.genome.pt_loop = 1;
        note.genome.pt_l[0] = 0x82;
        note.genome.pt_r[0] = 0x00;
        note.genome.pt_l[1] = 0x04;
        note.genome.pt_r[1] = 0x10;
        note.genome.pt_l[2] = 0x04;
        note.genome.pt_r[2] = 0xF0;

        note.has_filter = 1;
        note.filter.filt_enabled = 1;
        note.filter.filt_mode = 0x90;
        note.filter.filt_cutoff = 0x60;
        note.filter.filt_res = 4;
        note.filter.filt_voice_mask = 0x01;
        note.filter.filt_env_ticks = 4;
        note.filter.filt_env_delta = 8;
        note.filter.ft_len = 3;
        note.filter.ft_loop = -1;
        note.filter.ft_l[0] = 0x90;
        note.filter.ft_r[0] = 0x41;
        note.filter.ft_l[1] = 0x00;
        note.filter.ft_r[1] = 0x40;
        note.filter.ft_l[2] = 0x04;
        note.filter.ft_r[2] = 0x08;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);

        // Advance so both PTBL and FTBL are mid-table with non-zero ptr > 1 and time > 0
        synth.voices[0].step_frame();
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].pt_ptr, 2);
        assert_eq!(synth.voices[0].pt_time, 3);
        assert_eq!(synth.voices[0].ft_ptr, 3);
        assert_eq!(synth.voices[0].ft_time, 2);

        // Switch both PTBL and FTBL from explicit tables back to parametric curves
        let mut param_genome = note.genome;
        param_genome.pt_len = 0;
        let mut param_filter = note.filter;
        param_filter.ft_len = 0;
        synth.update_params(
            1,
            &SidSynthPatch {
                genome: param_genome,
                filter: param_filter,
                has_filter: 1,
            },
        );

        let v = &synth.voices[0];
        assert_eq!(v.pt_ptr, 1, "switching pt_len>0 -> pt_len==0 must reset pt_ptr to 1");
        assert_eq!(v.pt_time, 0, "switching pt_len>0 -> pt_len==0 must reset pt_time to 0");
        assert_eq!(v.cur_pulse, 0x0500, "switching to parametric must reset cur_pulse to pt_init");
        assert_eq!(v.sid.wave.pw, 0x0500, "SID PW register must reflect parametric pt_init");
        assert_eq!(v.ft_ptr, 1, "switching ft_len>0 -> ft_len==0 must reset ft_ptr to 1");
        assert_eq!(v.ft_time, 0, "switching ft_len>0 -> ft_len==0 must reset ft_time to 0");
        assert_eq!(
            v.cur_filt_cutoff, 0x60,
            "switching to parametric must reset cur_filt_cutoff to filt_cutoff"
        );
    }

    #[test]
    fn update_params_refreshes_cur_pulse_when_explicit_ptbl_row0_changes_with_unchanged_pt_init() {
        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.pt_init = 0x0400;
        note.genome.pt_len = 2;
        note.genome.pt_loop = -1;
        note.genome.pt_l[0] = 0x82;
        note.genome.pt_r[0] = 0x00;
        note.genome.pt_l[1] = 0x04;
        note.genome.pt_r[1] = 0x10;

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);
        assert_eq!(synth.voices[0].cur_pulse, 0x0200);
        assert_eq!(synth.voices[0].sid.wave.pw, 0x0200);

        synth.voices[0].step_frame(); // row 1 -> pt_ptr=2
        synth.voices[0].step_frame(); // row 2 tick 1 -> cur_pulse=0x0210, pt_time=3
        assert_eq!(synth.voices[0].cur_pulse, 0x0210);

        // Update pt_l[0]/pt_r[0] while keeping pt_init identical (0x0400)
        let mut updated_genome = note.genome;
        updated_genome.pt_l[0] = 0x86;
        updated_genome.pt_r[0] = 0x54;
        synth.update_params(
            1,
            &SidSynthPatch {
                genome: updated_genome,
                filter: note.filter,
                has_filter: 0,
            },
        );

        let v = &synth.voices[0];
        assert_eq!(v.pt_ptr, 1);
        assert_eq!(v.pt_time, 0);
        assert_eq!(
            v.cur_pulse, 0x0654,
            "cur_pulse must refresh immediately when pt_l[0]/pt_r[0] change with unchanged pt_init"
        );
        assert_eq!(
            v.sid.wave.pw, 0x0654,
            "SID PW register must be updated before returning from update_params"
        );
    }

    #[test]
    fn wtbl_f4_zero_stops_vibrato_and_fa_runs_filterexec_same_tick() {
        let st_l = [0x82u8];
        let st_r = [0x04u8];

        let mut note = make_test_note(0x00, 0xF0, 0x41);
        note.genome.firstwave = 0x41;
        note.genome.has_vib = 1;
        note.genome.vibdelay = 1;
        note.genome.vib_cmp = 2;
        note.genome.vib_shift = 4;

        note.has_filter = 1;
        note.filter.filt_enabled = 1;
        note.filter.ft_len = 4;
        note.filter.ft_loop = -1;
        note.filter.ft_l[0] = 0x90;
        note.filter.ft_r[0] = 0x20; // mask=0 initially
        note.filter.ft_l[1] = 0x00;
        note.filter.ft_r[1] = 0x40;
        note.filter.ft_l[2] = 0xC0;
        note.filter.ft_r[2] = 0x71; // res=7, mask=1
        note.filter.ft_l[3] = 0x00;
        note.filter.ft_r[3] = 0x98;

        // WTBL:
        // 1: 41 00 (wait/set wave, skip_tickn_effects = true via note_b=0)
        // 2: F4 00 (stop vibrato + reset vib_time/vib_delay)
        // 3: FA 03 (restarts FTBL at row 3 -> must run FILTEREXEC on this exact same tick!)
        // 4: FE 00
        note.genome.wt_len = 4;
        note.genome.wt_wave[..4].copy_from_slice(&[0x41, 0xF4, 0xFA, 0xFE]);
        note.genome.wt_note[..4].copy_from_slice(&[0x00, 0x00, 0x03, 0x00]);

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        synth.set_speed_table(&st_l, &st_r);
        synth.note_on(&note, 1, 1.0, false, 1, 0.0);

        let base_freq = synth.voices[0].cur_freq_word;
        // Tick 1: WTBL row 1 (41 00) -> resets note freq, skip_tickn_effects = true
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_freq_word, base_freq);
        // Tick 2: WTBL row 2 (F4 00) -> clears has_stbl, vib_time, vib_delay; no vibrato step
        synth.voices[0].step_frame();
        assert!(!synth.voices[0].has_stbl);
        assert_eq!(synth.voices[0].vib_time, 0);
        assert_eq!(synth.voices[0].cur_freq_word, base_freq);
        // Tick 3: WTBL row 3 (FA 03) -> FILTEREXEC runs FTBL row 3 on this same tick!
        synth.voices[0].step_frame();
        assert_eq!(synth.voices[0].cur_freq_word, base_freq);
        assert_eq!(synth.voices[0].cur_filt_mode, 0xC0);
        assert_eq!(synth.voices[0].cur_filt_res, 0x07);
        assert_eq!(synth.voices[0].cur_filt_mask, 0x01);
        assert_eq!(synth.voices[0].cur_filt_cutoff, 0x98);
        assert_eq!(synth.voices[0].sid.filter.filt_mask(), 0x01);
    }
}
