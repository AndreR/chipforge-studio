use crate::gt2_stepper::{
    calc_gt2_stbl_speed, calc_gt2_vibrato_speed, step_gt2_vibrato_freq, Gt2FilterState,
    Gt2TableStepper, Gt2VoiceState,
};
use crate::gt2_tables::{
    gt2_note_to_freq_word, GT2_CMD_NONE, GT2_CMD_NOTE_CUT, GT2_CMD_NOTE_DELAY, GT2_CMD_PORTA_DOWN,
    GT2_CMD_PORTA_UP, GT2_CMD_SET_AD, GT2_CMD_SET_FILTER_CUTOFF, GT2_CMD_SET_FILTER_PTR,
    GT2_CMD_SET_MASTER_VOL, GT2_CMD_SET_PULSE_PTR, GT2_CMD_SET_SR, GT2_CMD_SET_WAVE,
    GT2_CMD_SET_WAVE_PTR, GT2_CMD_STOP_FILTER, GT2_CMD_TONE_PORTA, GT2_CMD_VIBRATO,
    GT2_NOTE_KEYOFF, GT2_NOTE_KEYON, GT2_NOTE_MAX, GT2_NOTE_MIN,
};
use crate::resid_fp::FilterFp;
use crate::sng_parser::{parse_sng, ParsedSngSong, SngParseError};
use crate::sng_types::{
    build_tracker_row_schedule, compute_chip_scale, vice_chip_gains, NativeTrackerPreviewInst,
    NativeTrackerPreviewRow, RowSchedule,
};
use crate::stateful_chip::StatefulSidChip;
use std::ops::{Deref, DerefMut};

pub const MAX_VOICES: usize = 9;
/// Power-of-two ring long enough for a 2x ~21 ms trigger search window at 96 kHz.
pub const SCOPE_RING_LEN: usize = 4096;

#[derive(Clone)]
pub struct ChannelPlayerState {
    pub active_inst: u8,
    pub gate: u8,
    pub cmd: u8,
    pub cmd_data: u8,
    pub muted: bool,
    pub gt2: Gt2VoiceState,
}

impl Deref for ChannelPlayerState {
    type Target = Gt2VoiceState;
    #[inline]
    fn deref(&self) -> &Self::Target {
        &self.gt2
    }
}

impl DerefMut for ChannelPlayerState {
    #[inline]
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.gt2
    }
}

impl ChannelPlayerState {
    pub fn new(default_inst: u8, muted: bool) -> Self {
        Self {
            active_inst: default_inst,
            gate: 0xFE,
            cmd: GT2_CMD_NONE,
            cmd_data: 0,
            muted,
            gt2: Gt2VoiceState::default(),
        }
    }
}

pub struct ChipPlayerState {
    pub sid: StatefulSidChip,
    pub channels: [ChannelPlayerState; 3],
    pub filt: Gt2FilterState,
}

impl Deref for ChipPlayerState {
    type Target = Gt2FilterState;
    #[inline]
    fn deref(&self) -> &Self::Target {
        &self.filt
    }
}

impl DerefMut for ChipPlayerState {
    #[inline]
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.filt
    }
}

impl ChipPlayerState {
    pub fn new(is_6581: bool, sr: u32, default_inst: u8, muted_mask: u16, chip_idx: usize) -> Self {
        Self::new_with_options(is_6581, sr, default_inst, muted_mask, chip_idx, false)
    }

    pub fn new_with_options(
        is_6581: bool,
        sr: u32,
        default_inst: u8,
        muted_mask: u16,
        chip_idx: usize,
        aa_decimation: bool,
    ) -> Self {
        let base = chip_idx * 3;
        Self {
            sid: StatefulSidChip::new(is_6581, sr, aa_decimation),
            channels: [
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << base)) != 0),
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << (base + 1))) != 0),
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << (base + 2))) != 0),
            ],
            filt: Gt2FilterState {
                filt_mode: 0,
                ..Gt2FilterState::default()
            },
        }
    }
}

#[inline]
fn step_gt2_vibrato(ch: &mut ChannelPlayerState, ptr_1based: usize, st_l: &[u8], st_r: &[u8]) {
    if ptr_1based == 0 || ptr_1based > st_l.len() || ptr_1based > st_r.len() {
        return;
    }
    let l = st_l[ptr_1based - 1];
    let r = st_r[ptr_1based - 1];
    let (vib_cmp, speed) = calc_gt2_vibrato_speed(ch.last_note, l, r);
    ch.freq = step_gt2_vibrato_freq(ch.freq as i32, &mut ch.vibtime, vib_cmp, speed) as u16;
}

#[inline]
fn step_gt2_toneporta(ch: &mut ChannelPlayerState, ptr_1based: u8, st_l: &[u8], st_r: &[u8]) {
    let spd = calc_gt2_stbl_speed(ptr_1based, ch.last_note, st_l, st_r);
    if ch.freq < ch.target_freq {
        ch.freq = (ch.freq as i32 + spd)
            .min(ch.target_freq as i32)
            .clamp(0, 0xFFFF) as u16;
    } else if ch.freq > ch.target_freq {
        ch.freq = (ch.freq as i32 - spd)
            .max(ch.target_freq as i32)
            .clamp(0, 0xFFFF) as u16;
    }
}

/// Shared chip-stateful GT2 tracker step machine used by both desktop `chipforge_dsp`
/// and standalone pull-based `SngPlayer` (WASM / headless tests).
pub struct Gt2TrackerCore {
    pub chips: Vec<ChipPlayerState>,
    pub total_rows: usize,
    pub rows: Vec<NativeTrackerPreviewRow>,
    pub insts: Vec<NativeTrackerPreviewInst>,
    pub wt_l: Vec<u8>,
    pub wt_r: Vec<u8>,
    pub pt_l: Vec<u8>,
    pub pt_r: Vec<u8>,
    pub ft_l: Vec<u8>,
    pub ft_r: Vec<u8>,
    pub st_l: Vec<u8>,
    pub st_r: Vec<u8>,
}

impl Gt2TrackerCore {
    fn get_inst(&self, inst_id: u8) -> NativeTrackerPreviewInst {
        if inst_id >= 1 && (inst_id as usize) <= self.insts.len() {
            self.insts[inst_id as usize - 1]
        } else if let Some(&first) = self.insts.first() {
            first
        } else {
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xA6,
                gate_timer: 0x02,
                first_wave: 0x09,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            }
        }
    }

    pub fn exec_wtbl(&mut self, chip_idx: usize, v_idx: usize) -> bool {
        let chip = &mut self.chips[chip_idx];
        let pt_len = self.pt_l.len().min(self.pt_r.len());
        let ft_len = self.ft_l.len().min(self.ft_r.len());
        let res = Gt2TableStepper::exec_wtbl(
            &mut chip.channels[v_idx].gt2,
            Some(&mut chip.filt),
            &self.wt_l,
            &self.wt_r,
            None,
            Some((&self.st_l, &self.st_r)),
            pt_len,
            ft_len,
        );
        chip.filt.filt_mask &= 0x07;
        res.skip_tickn
    }

    pub fn exec_ptbl(&mut self, chip_idx: usize, v_idx: usize) {
        Gt2TableStepper::exec_ptbl(
            &mut self.chips[chip_idx].channels[v_idx].gt2,
            &self.pt_l,
            &self.pt_r,
        );
    }

    pub fn exec_ftbl(&mut self, chip_idx: usize) {
        let chip = &mut self.chips[chip_idx];
        Gt2TableStepper::exec_ftbl(&mut chip.filt, &self.ft_l, &self.ft_r);
        chip.filt.filt_mask &= 0x07;
        chip.sid.write_hw_filter_d418(
            chip.filt.filt_mask,
            0x00,
            chip.filt.filt_cutoff,
            chip.filt.filt_res,
            (chip.filt.filt_mode & 0x70) | (chip.filt.master_vol & 0x0F),
        );
    }

    fn trigger_row_note(&mut self, c_idx: usize, v_idx: usize, row: NativeTrackerPreviewRow) -> bool {
        let mut run_wtbl = true;
        if (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&row.note) {
            let gt_note = (row.note - GT2_NOTE_MIN) as i32;
            if row.cmd == GT2_CMD_TONE_PORTA {
                let target_f = gt2_note_to_freq_word(gt_note);
                let ch = &mut self.chips[c_idx].channels[v_idx];
                ch.target_freq = target_f;
                ch.note = gt_note;
                ch.last_note = gt_note;
                ch.arp_offset = 0;
                ch.gate = 0xFF;
                if row.data == 0 {
                    ch.freq = target_f;
                }
            } else {
                let active_inst = self.chips[c_idx].channels[v_idx].active_inst;
                let inst = self.get_inst(active_inst);
                let freq_w = gt2_note_to_freq_word(gt_note);
                let ch = &mut self.chips[c_idx].channels[v_idx];
                ch.note = gt_note;
                ch.last_note = gt_note;
                ch.freq = freq_w;
                ch.target_freq = freq_w;
                ch.ad = inst.ad;
                ch.sr = inst.sr;
                ch.vibdelay = inst.vib_delay;
                ch.vibtime = 0;
                ch.st_ptr = inst.st_ptr as usize;
                ch.wt_ptr = inst.wt_ptr as usize;
                ch.wavetime = 0;
                ch.pt_ptr = inst.pt_ptr as usize;
                ch.pulsetime = 0;
                ch.porta_speed = 0;
                ch.arp_offset = 0;

                if inst.first_wave >= 0xFE {
                    ch.gate = inst.first_wave;
                } else if inst.first_wave > 0 {
                    ch.wave = inst.first_wave;
                    ch.gate = 0xFF;
                    if ch.wt_ptr > 0 {
                        run_wtbl = false;
                    }
                } else {
                    ch.gate = 0xFF;
                }

                if inst.ft_ptr > 0 {
                    self.chips[c_idx].ft_ptr = inst.ft_ptr as usize;
                    self.chips[c_idx].filttime = 0;
                }
            }
        } else if row.note == GT2_NOTE_KEYOFF {
            self.chips[c_idx].channels[v_idx].gate = 0xFE;
        } else if row.note == GT2_NOTE_KEYON {
            self.chips[c_idx].channels[v_idx].gate = 0xFF;
        }
        run_wtbl
    }

    fn apply_pre_note_hr(
        &mut self,
        c_idx: usize,
        v_idx: usize,
        target_row: NativeTrackerPreviewRow,
        remaining_ticks_until_note: usize,
    ) {
        if (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&target_row.note)
            && target_row.cmd != GT2_CMD_TONE_PORTA
        {
            let next_inst_id = if target_row.inst > 0 {
                target_row.inst
            } else {
                self.chips[c_idx].channels[v_idx].active_inst
            };
            let next_gt = self.get_inst(next_inst_id).gate_timer;
            let hr_ticks = (next_gt & 0x3F) as usize;
            let no_gate_off = (next_gt & 0x40) != 0;
            let no_hr = (next_gt & 0x80) != 0;
            if hr_ticks > 0 && remaining_ticks_until_note <= hr_ticks {
                let ch = &mut self.chips[c_idx].channels[v_idx];
                if !no_hr {
                    ch.gate = 0xFE;
                    ch.ad = 0x00;
                    ch.sr = 0x00;
                } else if !no_gate_off {
                    ch.gate = 0xFE;
                }
            }
        }
    }

    fn apply_next_row_pre_note_hr(
        &mut self,
        c_idx: usize,
        v_idx: usize,
        global_ch: usize,
        row_idx: usize,
        tick_in_row: usize,
        row_n_ticks: usize,
    ) {
        if row_idx + 1 < self.total_rows {
            let next_row = self.rows[global_ch * self.total_rows + (row_idx + 1)];
            if !(next_row.cmd == GT2_CMD_NOTE_DELAY && next_row.data > 0) {
                let next_gt = self
                    .get_inst(if next_row.inst > 0 {
                        next_row.inst
                    } else {
                        self.chips[c_idx].channels[v_idx].active_inst
                    })
                    .gate_timer;
                let hr_ticks = (next_gt & 0x3F) as usize;
                if row_n_ticks > hr_ticks {
                    self.apply_pre_note_hr(c_idx, v_idx, next_row, row_n_ticks - tick_in_row);
                }
            }
        }
    }

    pub fn step_gt2_tick(&mut self, row_idx: usize, tick_in_row: usize, row_n_ticks: usize) {
        let num_chips = self.chips.len();
        for c_idx in 0..num_chips {
            for v_idx in 0..3 {
                let global_ch = c_idx * 3 + v_idx;
                let row = self.rows[global_ch * self.total_rows + row_idx];
                let mut run_wtbl = true;
                let is_delayed_row = row.cmd == GT2_CMD_NOTE_DELAY && row.data > 0;
                let delay_ticks = row.data as usize;

                if tick_in_row == 0 {
                    let prev_cmd = self.chips[c_idx].channels[v_idx].cmd;
                    let prev_cmd_data = self.chips[c_idx].channels[v_idx].cmd_data;
                    let triggers_now =
                        !is_delayed_row && (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&row.note);
                    if prev_cmd == GT2_CMD_NONE
                        && prev_cmd_data != 0
                        && (!triggers_now || row.cmd == GT2_CMD_TONE_PORTA)
                    {
                        let ch = &mut self.chips[c_idx].channels[v_idx];
                        let base_n = ch.note.clamp(0, 95);
                        ch.freq = gt2_note_to_freq_word(base_n);
                        ch.last_note = base_n;
                        ch.arp_offset = 0;
                    }

                    self.chips[c_idx].channels[v_idx].cmd = row.cmd;
                    self.chips[c_idx].channels[v_idx].cmd_data = row.data;

                    if !is_delayed_row {
                        if row.inst > 0 {
                            self.chips[c_idx].channels[v_idx].active_inst = row.inst;
                        }
                        run_wtbl = self.trigger_row_note(c_idx, v_idx, row);
                    } else if delay_ticks > 0 && delay_ticks < row_n_ticks {
                        self.apply_pre_note_hr(c_idx, v_idx, row, delay_ticks - tick_in_row);
                    }

                    match row.cmd {
                        GT2_CMD_SET_AD => self.chips[c_idx].channels[v_idx].ad = row.data,
                        GT2_CMD_SET_SR => self.chips[c_idx].channels[v_idx].sr = row.data,
                        GT2_CMD_SET_WAVE_PTR => {
                            let ch = &mut self.chips[c_idx].channels[v_idx];
                            ch.wt_ptr = row.data as usize;
                            ch.wavetime = 0;
                        }
                        GT2_CMD_SET_PULSE_PTR => {
                            let ch = &mut self.chips[c_idx].channels[v_idx];
                            ch.pt_ptr = row.data as usize;
                            ch.pulsetime = 0;
                        }
                        GT2_CMD_SET_FILTER_PTR => {
                            let chip = &mut self.chips[c_idx];
                            if row.data == 0 {
                                chip.ft_ptr = 0;
                                chip.filttime = 0;
                                chip.filt_mask = 0;
                                chip.filt_mode = 0;
                            } else {
                                chip.ft_ptr = row.data as usize;
                                chip.filttime = 0;
                            }
                        }
                        GT2_CMD_STOP_FILTER => {
                            let chip = &mut self.chips[c_idx];
                            if row.data == 0 {
                                chip.ft_ptr = 0;
                                chip.filttime = 0;
                                chip.filt_mask = 0;
                                chip.filt_mode = 0;
                                chip.filt_res = 0;
                            } else {
                                chip.filt_res = (row.data >> 4) & 0x0F;
                                chip.filt_mask = row.data & 0x07;
                            }
                        }
                        GT2_CMD_SET_FILTER_CUTOFF => {
                            self.chips[c_idx].filt_cutoff = row.data;
                        }
                        GT2_CMD_SET_MASTER_VOL => {
                            self.chips[c_idx].master_vol = row.data & 0x0F;
                        }
                        _ => {}
                    }
                } else if is_delayed_row && delay_ticks < row_n_ticks {
                    if tick_in_row == delay_ticks {
                        if row.inst > 0 {
                            self.chips[c_idx].channels[v_idx].active_inst = row.inst;
                        }
                        run_wtbl = self.trigger_row_note(c_idx, v_idx, row);
                    } else if tick_in_row < delay_ticks {
                        self.apply_pre_note_hr(c_idx, v_idx, row, delay_ticks - tick_in_row);
                    } else {
                        self.apply_next_row_pre_note_hr(
                            c_idx,
                            v_idx,
                            global_ch,
                            row_idx,
                            tick_in_row,
                            row_n_ticks,
                        );
                    }
                } else {
                    self.apply_next_row_pre_note_hr(
                        c_idx,
                        v_idx,
                        global_ch,
                        row_idx,
                        tick_in_row,
                        row_n_ticks,
                    );
                }

                let skip_tickn = if run_wtbl {
                    self.exec_wtbl(c_idx, v_idx)
                } else {
                    false
                };
                if tick_in_row == 0 && row.cmd == GT2_CMD_SET_WAVE {
                    self.chips[c_idx].channels[v_idx].wave = row.data;
                }

                let is_inline_arp = self.chips[c_idx].channels[v_idx].cmd == GT2_CMD_NONE
                    && self.chips[c_idx].channels[v_idx].cmd_data != 0;
                if is_inline_arp {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    let semi_off = match tick_in_row % 3 {
                        1 => (ch.cmd_data >> 4) as i32,
                        2 => (ch.cmd_data & 0x0F) as i32,
                        _ => 0,
                    };
                    if semi_off != ch.arp_offset {
                        let base_n = ch.last_note.clamp(0, 95);
                        let prev_arp_n = (base_n + ch.arp_offset).clamp(0, 95);
                        let new_arp_n = (base_n + semi_off).clamp(0, 95);
                        let freq_delta =
                            ch.freq as i32 - gt2_note_to_freq_word(prev_arp_n) as i32;
                        ch.freq = (gt2_note_to_freq_word(new_arp_n) as i32 + freq_delta)
                            .clamp(0, 0xFFFF) as u16;
                        ch.arp_offset = semi_off;
                    }
                }

                if tick_in_row > 0 && !skip_tickn {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    if ch.porta_speed != 0 {
                        ch.freq = (ch.freq as i32 + ch.porta_speed).clamp(0, 0xFFFF) as u16;
                    } else {
                        match ch.cmd {
                            GT2_CMD_PORTA_UP => {
                                let spd = calc_gt2_stbl_speed(
                                    ch.cmd_data,
                                    ch.last_note,
                                    &self.st_l,
                                    &self.st_r,
                                );
                                ch.freq = (ch.freq as i32 + spd).clamp(0, 0xFFFF) as u16;
                            }
                            GT2_CMD_PORTA_DOWN => {
                                let spd = calc_gt2_stbl_speed(
                                    ch.cmd_data,
                                    ch.last_note,
                                    &self.st_l,
                                    &self.st_r,
                                );
                                ch.freq = (ch.freq as i32 - spd).clamp(0, 0xFFFF) as u16;
                            }
                            GT2_CMD_TONE_PORTA if ch.cmd_data > 0 => {
                                step_gt2_toneporta(ch, ch.cmd_data, &self.st_l, &self.st_r);
                            }
                            GT2_CMD_VIBRATO if ch.cmd_data > 0 => {
                                let ptr = ch.cmd_data as usize;
                                step_gt2_vibrato(ch, ptr, &self.st_l, &self.st_r);
                            }
                            _ if ch.st_ptr > 0 && !(1..=4).contains(&ch.cmd) && !is_inline_arp => {
                                if ch.vibdelay > 1 {
                                    ch.vibdelay -= 1;
                                } else {
                                    let ptr = ch.st_ptr;
                                    step_gt2_vibrato(ch, ptr, &self.st_l, &self.st_r);
                                }
                            }
                            _ => {}
                        }
                    }
                }

                self.exec_ptbl(c_idx, v_idx);

                {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    if ch.cmd == GT2_CMD_NOTE_CUT && tick_in_row >= ch.cmd_data as usize {
                        ch.gate = 0xFE;
                    }
                }

                let (ctrl, freq, pulse, ad, sr_v, mix_gain) = {
                    let ch = &self.chips[c_idx].channels[v_idx];
                    (
                        ch.wave & ch.gate,
                        ch.freq,
                        ch.pulse,
                        ch.ad,
                        ch.sr,
                        if ch.muted { 0.0 } else { 1.0 },
                    )
                };
                self.chips[c_idx].sid.write_hw_voice(
                    v_idx,
                    crate::SidVoiceRegs {
                        ctrl,
                        freq,
                        pw: pulse,
                        ad,
                        sr: sr_v,
                    },
                    mix_gain,
                );
            }

            self.exec_ftbl(c_idx);
        }
    }
}

/// Standalone pull-based, allocation-free-on-render `.sng` player for WASM / AudioWorklet / headless playback.
pub struct SngPlayer {
    sample_rate: u32,
    raw_sng: Vec<u8>,
    song: Option<ParsedSngSong>,
    core: Option<Gt2TrackerCore>,
    row_schedule: Vec<RowSchedule>,
    chip_is_6581: [bool; 3],
    ntsc_override: Option<bool>,
    multispeed_override: Option<i32>,
    stereo_mode: u8,
    mute_mask: u16,
    loop_enabled: bool,
    loop_start_row: usize,
    loop_end_row: usize,
    cur_row: usize,
    cur_tick: usize,
    cur_sample: usize,
    tick_prepared: bool,
    scope_rings: [[f32; SCOPE_RING_LEN]; MAX_VOICES],
    bus_rings: [[f32; SCOPE_RING_LEN]; 3],
    scope_write: usize,
    chip_scale: f32,
    chip_gains: [(f32, f32); 3],
    total_samples: usize,
}

impl SngPlayer {
    pub fn new(sample_rate: u32) -> Self {
        let sr = sample_rate.clamp(22_050, 192_000);
        Self {
            sample_rate: sr,
            raw_sng: Vec::new(),
            song: None,
            core: None,
            row_schedule: Vec::new(),
            chip_is_6581: [false; 3],
            ntsc_override: None,
            multispeed_override: None,
            stereo_mode: 2, // Gentle headphone stereo for multi-SID
            mute_mask: 0,
            loop_enabled: true,
            loop_start_row: 0,
            loop_end_row: 0,
            cur_row: 0,
            cur_tick: 0,
            cur_sample: 0,
            tick_prepared: false,
            scope_rings: [[0.0; SCOPE_RING_LEN]; MAX_VOICES],
            bus_rings: [[0.0; SCOPE_RING_LEN]; 3],
            scope_write: 0,
            chip_scale: compute_chip_scale(1, 0),
            chip_gains: [
                vice_chip_gains(0, 0),
                vice_chip_gains(3, 0),
                vice_chip_gains(6, 0),
            ],
            total_samples: 0,
        }
    }

    pub fn load_sng(&mut self, bytes: &[u8], subtune: usize) -> Result<&ParsedSngSong, SngParseError> {
        let parsed = parse_sng(bytes, subtune, self.multispeed_override, self.ntsc_override)?;
        self.raw_sng = bytes.to_vec();
        self.mute_mask = 0;
        self.loop_start_row = parsed.loop_row;
        self.loop_end_row = parsed.total_rows;
        self.rebuild_runtime(parsed);
        Ok(self.song.as_ref().expect("song just loaded"))
    }

    pub fn set_subtune(&mut self, subtune: usize) -> Result<&ParsedSngSong, SngParseError> {
        if self.raw_sng.is_empty() {
            return Err(SngParseError::TooSmall);
        }
        let parsed = parse_sng(
            &self.raw_sng,
            subtune,
            self.multispeed_override,
            self.ntsc_override,
        )?;
        self.mute_mask = 0;
        self.loop_start_row = parsed.loop_row;
        self.loop_end_row = parsed.total_rows;
        self.rebuild_runtime(parsed);
        Ok(self.song.as_ref().expect("song just reloaded"))
    }

    fn rebuild_runtime(&mut self, parsed: ParsedSngSong) {
        let n_sids = parsed.num_sids.clamp(1, 3);
        let default_inst = if parsed.instruments.is_empty() { 0 } else { 1 };
        let chips: Vec<ChipPlayerState> = (0..n_sids)
            .map(|c| {
                ChipPlayerState::new(
                    self.chip_is_6581[c],
                    self.sample_rate,
                    default_inst,
                    self.mute_mask,
                    c,
                )
            })
            .collect();
        let effective_ms = self
            .multispeed_override
            .unwrap_or(parsed.detected_multispeed)
            .clamp(0, 16);
        let (schedule, total_samples) = build_tracker_row_schedule(
            &parsed.row_times,
            parsed.total_rows,
            self.sample_rate,
            effective_ms,
            parsed.is_ntsc,
        );
        self.core = Some(Gt2TrackerCore {
            chips,
            total_rows: parsed.total_rows,
            rows: parsed.rows.clone(),
            insts: parsed.instruments.clone(),
            wt_l: parsed.wt_l.clone(),
            wt_r: parsed.wt_r.clone(),
            pt_l: parsed.pt_l.clone(),
            pt_r: parsed.pt_r.clone(),
            ft_l: parsed.ft_l.clone(),
            ft_r: parsed.ft_r.clone(),
            st_l: parsed.st_l.clone(),
            st_r: parsed.st_r.clone(),
        });
        self.song = Some(parsed);
        self.row_schedule = schedule;
        self.total_samples = total_samples;
        self.update_stereo_gains();
        self.cur_row = 0;
        self.cur_tick = 0;
        self.cur_sample = 0;
        self.tick_prepared = false;
        for ring in self.scope_rings.iter_mut().chain(self.bus_rings.iter_mut()) {
            ring.fill(0.0);
        }
        self.scope_write = 0;
    }

    fn update_stereo_gains(&mut self) {
        let n_sids = self.song.as_ref().map_or(1, |s| s.num_sids);
        // Single-SID songs always render centered (Mono); keep self.stereo_mode for multi-SID songs.
        let eff_mode = if n_sids >= 2 { self.stereo_mode } else { 0 };
        self.chip_scale = compute_chip_scale(n_sids, eff_mode);
        self.chip_gains = [
            vice_chip_gains(0, eff_mode),
            vice_chip_gains(3, eff_mode),
            vice_chip_gains(6, eff_mode),
        ];
    }

    fn reparse_keep_pos(&mut self) {
        let Some(prev) = self.song.as_ref() else {
            return;
        };
        let sub = prev.subtune_index;
        let target_row = self.cur_row;
        let old_loop_s = self.loop_start_row;
        let old_loop_e = self.loop_end_row;
        if let Ok(parsed) = parse_sng(
            &self.raw_sng,
            sub,
            self.multispeed_override,
            self.ntsc_override,
        ) {
            let max_r = parsed.total_rows;
            self.rebuild_runtime(parsed);
            self.loop_start_row = old_loop_s.min(max_r.saturating_sub(1));
            self.loop_end_row = old_loop_e.clamp(self.loop_start_row + 1, max_r);
            self.seek_row(target_row.min(max_r.saturating_sub(1)));
        }
    }

    pub fn set_chip_is_6581(&mut self, chip_idx: usize, is_6581: bool) {
        if chip_idx >= 3 {
            return;
        }
        if self.chip_is_6581[chip_idx] == is_6581 {
            return;
        }
        self.chip_is_6581[chip_idx] = is_6581;
        if self.song.is_some() {
            self.reparse_keep_pos();
        }
    }

    pub fn set_ntsc(&mut self, is_ntsc: bool) {
        self.ntsc_override = Some(is_ntsc);
        if self.song.is_some() {
            self.reparse_keep_pos();
        }
    }

    /// Pass `ms < 0` to restore auto-detected multispeed from the `.sng`.
    pub fn set_multispeed(&mut self, ms: i32) {
        self.multispeed_override = if ms < 0 { None } else { Some(ms.clamp(0, 16)) };
        if self.song.is_some() {
            self.reparse_keep_pos();
        }
    }

    pub fn set_stereo_mode(&mut self, mode: u8) {
        self.stereo_mode = mode.min(2);
        self.update_stereo_gains();
    }

    pub fn set_mute_mask(&mut self, mask: u16) {
        self.mute_mask = mask;
        if let Some(core) = self.core.as_mut() {
            for (c_idx, chip) in core.chips.iter_mut().enumerate() {
                let base = c_idx * 3;
                for (v, ch) in chip.channels.iter_mut().enumerate() {
                    ch.muted = (mask & (1 << (base + v))) != 0;
                }
            }
        }
    }

    pub fn set_loop(&mut self, enabled: bool, start_row: usize, end_row: usize) {
        self.loop_enabled = enabled;
        if let Some(song) = self.song.as_ref() {
            let max_r = song.total_rows.max(1);
            let s = start_row.min(max_r - 1);
            let e = if end_row <= s { max_r } else { end_row.min(max_r) };
            self.loop_start_row = s;
            self.loop_end_row = e;
        }
    }

    /// Seeks cleanly by resetting chip state and stepping GT2 tick logic up to `target_row`.
    pub fn seek_row(&mut self, target_row: usize) {
        let Some(song) = self.song.as_ref() else {
            return;
        };
        let clamped_row = target_row.min(song.total_rows.saturating_sub(1));
        let n_sids = song.num_sids.clamp(1, 3);
        let default_inst = if song.instruments.is_empty() { 0 } else { 1 };
        let Some(core) = self.core.as_mut() else {
            return;
        };
        for c in 0..n_sids {
            core.chips[c] = ChipPlayerState::new(
                self.chip_is_6581[c],
                self.sample_rate,
                default_inst,
                self.mute_mask,
                c,
            );
        }
        // Fast-forward tracker ticks (registers + envelopes/filters settle quickly once audio resumes)
        for r in 0..clamped_row {
            let n_ticks = self.row_schedule.get(r).map_or(1, |rs| rs.n_ticks.max(1));
            for t in 0..n_ticks {
                core.step_gt2_tick(r, t, n_ticks);
            }
        }
        self.cur_row = clamped_row;
        self.cur_tick = 0;
        self.cur_sample = self
            .row_schedule
            .get(clamped_row)
            .map_or(0, |rs| rs.start_sample);
        self.tick_prepared = false;
    }

    /// Renders stereo frames into `out_l` and `out_r` with **zero heap allocations**.
    /// Returns `true` while still playing, `false` when song ended (with loop disabled).
    pub fn render(&mut self, out_l: &mut [f32], out_r: &mut [f32]) -> bool {
        let n = out_l.len().min(out_r.len());
        out_l[..n].fill(0.0);
        out_r[..n].fill(0.0);

        if self.core.is_none() || self.row_schedule.is_empty() {
            return false;
        }

        let end_row_limit = if self.loop_enabled {
            self.loop_end_row.min(self.row_schedule.len())
        } else {
            self.row_schedule.len()
        };

        let mut i = 0usize;
        while i < n {
            if self.cur_row >= end_row_limit {
                if self.loop_enabled && self.loop_start_row < end_row_limit {
                    self.seek_row(self.loop_start_row);
                    continue;
                }
                return false;
            }

            let rs = self.row_schedule[self.cur_row];
            if self.cur_sample < rs.start_sample {
                let skip = (rs.start_sample - self.cur_sample).min(n - i);
                self.cur_sample += skip;
                i += skip;
                continue;
            }

            let row_len = rs.end_sample.saturating_sub(rs.start_sample);
            let tick_s1 = rs.start_sample + ((self.cur_tick + 1) * row_len) / rs.n_ticks.max(1);

            let core = self.core.as_mut().expect("core checked above");
            if !self.tick_prepared {
                core.step_gt2_tick(self.cur_row, self.cur_tick, rs.n_ticks.max(1));
                self.tick_prepared = true;
            }

            let seg = tick_s1.saturating_sub(self.cur_sample).min(n - i).max(usize::from(tick_s1 > self.cur_sample));
            let num_chips = core.chips.len();
            if seg == 0 {
                self.tick_prepared = false;
                self.cur_tick += 1;
                if self.cur_tick >= rs.n_ticks.max(1) {
                    self.cur_row += 1;
                    self.cur_tick = 0;
                }
                continue;
            }

            for _ in 0..seg {
                let mut l = 0.0f32;
                let mut r = 0.0f32;
                let sw = self.scope_write;
                for c_idx in 0..num_chips {
                    let (s, vs) = core.chips[c_idx].sid.render_hw_sample_with_voices();
                    let scaled = s * self.chip_scale;
                    self.bus_rings[c_idx][sw] = scaled;
                    let (gl, gr) = self.chip_gains[c_idx];
                    l += scaled * gl;
                    r += scaled * gr;

                    let mv = core.chips[c_idx].master_vol as f32 / 15.0;
                    let v_base = c_idx * 3;
                    for (v, &sample) in vs.iter().enumerate() {
                        let gv = v_base + v;
                        if gv < MAX_VOICES {
                            self.scope_rings[gv][sw] = sample * mv;
                        }
                    }
                }
                out_l[i] = l;
                out_r[i] = r;
                self.scope_write = (sw + 1) & (SCOPE_RING_LEN - 1);
                self.cur_sample += 1;
                i += 1;
            }

            if self.cur_sample >= tick_s1 {
                self.tick_prepared = false;
                self.cur_tick += 1;
                if self.cur_tick >= rs.n_ticks.max(1) {
                    self.cur_row += 1;
                    self.cur_tick = 0;
                }
            }
        }
        true
    }

    pub fn copy_chip_regs(&self, chip_idx: usize, out: &mut [u8]) {
        let n = out.len().min(25);
        if n == 0 {
            return;
        }
        if let Some(chip) = self.core.as_ref().and_then(|c| c.chips.get(chip_idx)) {
            out[..n].copy_from_slice(&chip.sid.regs_snapshot()[..n]);
        } else {
            out[..n].fill(0);
        }
    }

    pub fn copy_voice_scope(&self, voice_idx: usize, out: &mut [f32]) {
        if voice_idx >= MAX_VOICES {
            out.fill(0.0);
            return;
        }
        let ring = &self.scope_rings[voice_idx];
        let count = out.len().min(SCOPE_RING_LEN);
        let start = self.scope_write.wrapping_sub(count) & (SCOPE_RING_LEN - 1);
        for (dst_i, dst) in out.iter_mut().take(count).enumerate() {
            *dst = ring[(start + dst_i) & (SCOPE_RING_LEN - 1)];
        }
    }

    /// Copies chronological post-filter chip output (`SID n BUS`, after the headroom-safe chip
    /// scale, before stereo panning) for `chip_idx` into `out`, so levels read as mix dBFS.
    pub fn copy_chip_bus_scope(&self, chip_idx: usize, out: &mut [f32]) {
        let Some(ring) = self.bus_rings.get(chip_idx) else {
            out.fill(0.0);
            return;
        };
        let count = out.len().min(SCOPE_RING_LEN);
        let start = self.scope_write.wrapping_sub(count) & (SCOPE_RING_LEN - 1);
        for (dst_i, dst) in out.iter_mut().take(count).enumerate() {
            *dst = ring[(start + dst_i) & (SCOPE_RING_LEN - 1)];
        }
    }

    /// Currently active GT2 instrument number (`0` = none) for global voice `voice_idx`.
    pub fn voice_active_inst(&self, voice_idx: usize) -> u8 {
        self.core
            .as_ref()
            .and_then(|c| c.chips.get(voice_idx / 3))
            .map_or(0, |chip| chip.channels[voice_idx % 3].active_inst)
    }

    /// Currently active GT2 pattern ID (`0xFF` = none) for global voice `voice_idx` at `cur_row`.
    pub fn voice_pattern_id(&self, voice_idx: usize) -> u8 {
        let Some(song) = self.song.as_ref() else {
            return 0xFF;
        };
        let n_ch = song.num_sids * 3;
        if voice_idx >= n_ch || song.total_rows == 0 {
            return 0xFF;
        }
        let r = self.cur_row.min(song.total_rows - 1);
        song.row_patterns
            .get(voice_idx * song.total_rows + r)
            .copied()
            .unwrap_or(0xFF)
    }

    /// Physical filter cutoff in Hz derived from the live 11-bit `$D415/$D416` register value
    /// and the selected chip model curve.
    pub fn chip_cutoff_hz(&self, chip_idx: usize) -> f64 {
        let Some(chip) = self.core.as_ref().and_then(|c| c.chips.get(chip_idx)) else {
            return 0.0;
        };
        let regs = chip.sid.regs_snapshot();
        let fc11 = u16::from(regs[21] & 0x07) | (u16::from(regs[22]) << 3);
        FilterFp::cutoff_hz_for_fc(fc11, self.chip_is_6581[chip_idx])
    }

    /// Writes the rendered start time (seconds) of every row plus the end time of the
    /// final row into `out` (`len = total_rows + 1`), matching `playhead_sec()` exactly.
    pub fn copy_row_start_secs(&self, out: &mut [f32]) {
        let sr = self.sample_rate as f64;
        for (i, dst) in out.iter_mut().enumerate() {
            *dst = match self.row_schedule.get(i) {
                Some(rs) => (rs.start_sample as f64 / sr) as f32,
                None => (self.total_samples as f64 / sr) as f32,
            };
        }
    }

    /// Extracts all song note spans plus optional GT2 portamento/slide pitch curves (`1xx`/`2xx`/`3xx`)
    /// into a single flat `f32` buffer for the VFD Piano Roll visualizer (computed once on load or timing change):
    /// - `buf[0]`: `note_count`
    /// - `buf[1 .. 1 + note_count * 6]`: sorted note records `[start_sec, end_sec, midi, voice_idx, curve_start, curve_len]`
    /// - `buf[1 + note_count * 6 ..]`: flat `[offset_sec, pitch_float]` pairs referenced by `(curve_start, curve_len)`
    pub fn piano_roll_data(&self) -> Vec<f32> {
        let Some(song) = self.song.as_ref() else {
            return Vec::new();
        };
        let n_ch = (song.num_sids * 3).min(MAX_VOICES);
        let total_rows = song.total_rows;
        if n_ch == 0 || total_rows == 0 {
            return Vec::new();
        }
        let sr = self.sample_rate as f64;
        let song_end_sec = self.total_samples as f64 / sr;
        let freq_word_hz = if song.is_ntsc {
            1_022_727.0 / 16_777_216.0
        } else {
            985_248.0 / 16_777_216.0
        };
        let row_sec_f64 = |r: usize| -> f64 {
            self.row_schedule
                .get(r)
                .map_or(song_end_sec, |rs| rs.start_sample as f64 / sr)
        };

        struct RollNoteEntry {
            start_sec: f32,
            end_sec: f32,
            midi: f32,
            voice_idx: f32,
            curve: Vec<[f32; 2]>,
        }

        let mut entries: Vec<RollNoteEntry> = Vec::new();
        let mut total_curve_floats = 0usize;
        let curve_ctx = PitchCurveCtx {
            st_l: &song.st_l,
            st_r: &song.st_r,
            row_schedule: &self.row_schedule,
            sample_rate: sr,
            song_end_sec,
            freq_word_hz,
        };
        for ch in 0..n_ch {
            let base = ch * total_rows;
            let Some(col) = song.rows.get(base..base + total_rows) else {
                continue;
            };
            let mut prev_fw = 0.0f64;
            for r in 0..total_rows {
                let cell = col[r];
                if !(GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&cell.note) {
                    continue;
                }
                let mut end_r = r + 1;
                while end_r < total_rows {
                    let n = col[end_r].note;
                    if (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&n) || n == GT2_NOTE_KEYOFF {
                        break;
                    }
                    end_r += 1;
                }
                let start_sec = row_sec_f64(r);
                let end_sec = row_sec_f64(end_r).max(start_sec + 0.03);
                let target_midi = ((cell.note - GT2_NOTE_MIN).saturating_add(12)).clamp(12, 108);
                let (curve, end_fw) =
                    sample_tracker_pitch_curve(&curve_ctx, col, r, end_r, target_midi, prev_fw);
                prev_fw = end_fw;
                total_curve_floats += curve.len() * 2;
                entries.push(RollNoteEntry {
                    start_sec: start_sec as f32,
                    end_sec: end_sec as f32,
                    midi: target_midi as f32,
                    voice_idx: ch as f32,
                    curve,
                });
            }
        }
        entries.sort_by(|a, b| a.start_sec.total_cmp(&b.start_sec));

        let note_count = entries.len();
        let curve_base = 1 + note_count * 6;
        let mut flat = Vec::with_capacity(curve_base + total_curve_floats);
        flat.push(note_count as f32);
        let mut curve_cursor = curve_base;
        for e in &entries {
            let (c_start, c_len) = if e.curve.len() >= 2 {
                let s = curve_cursor;
                curve_cursor += e.curve.len() * 2;
                (s as f32, e.curve.len() as f32)
            } else {
                (0.0, 0.0)
            };
            flat.extend_from_slice(&[e.start_sec, e.end_sec, e.midi, e.voice_idx, c_start, c_len]);
        }
        for e in &entries {
            if e.curve.len() >= 2 {
                for pt in &e.curve {
                    flat.extend_from_slice(pt);
                }
            }
        }
        flat
    }

    pub fn playhead_row(&self) -> usize {
        self.cur_row
    }

    pub fn playhead_sec(&self) -> f64 {
        self.cur_sample as f64 / self.sample_rate as f64
    }

    pub fn total_duration_sec(&self) -> f64 {
        self.song.as_ref().map_or(0.0, |s| s.duration_sec)
    }

    pub fn num_sids(&self) -> usize {
        self.song.as_ref().map_or(0, |s| s.num_sids)
    }

    pub fn total_rows(&self) -> usize {
        self.song.as_ref().map_or(0, |s| s.total_rows)
    }

    pub fn song(&self) -> Option<&ParsedSngSong> {
        self.song.as_ref()
    }
}

#[inline]
fn midi_to_sid_freq_word(midi_pitch: f64, freq_word_hz: f64) -> f64 {
    (440.0 * 2.0f64.powf((midi_pitch - 69.0) / 12.0) / freq_word_hz).clamp(1.0, 65535.0)
}

#[inline]
fn sid_freq_word_to_midi(freq_word: f64, freq_word_hz: f64) -> f64 {
    69.0 + 12.0 * (freq_word.max(1.0) * freq_word_hz / 440.0).log2()
}

struct PitchCurveCtx<'a> {
    st_l: &'a [u8],
    st_r: &'a [u8],
    row_schedule: &'a [RowSchedule],
    sample_rate: f64,
    song_end_sec: f64,
    freq_word_hz: f64,
}

/// Mirrors `MidiPreviewBuilder.SampleTrackerPitchCurve` in `ChipForge.Core`:
/// traces GT2 `1xx` (Porta Up), `2xx` (Porta Down), and `3xx` (Tone Porta) across a note span
/// using the song's speed table (`st_l`/`st_r`) and exact per-row tick schedule.
fn sample_tracker_pitch_curve(
    ctx: &PitchCurveCtx<'_>,
    col: &[NativeTrackerPreviewRow],
    r_start: usize,
    r_end: usize,
    target_midi: u8,
    prev_fw: f64,
) -> (Vec<[f32; 2]>, f64) {
    let target_midi_f = target_midi as f64;
    let target_fw = midi_to_sid_freq_word(target_midi_f, ctx.freq_word_hz);
    let lim = r_end.min(col.len());
    let has_slide = col[r_start..lim].iter().any(|row| {
        matches!(
            row.cmd,
            GT2_CMD_PORTA_UP | GT2_CMD_PORTA_DOWN | GT2_CMD_TONE_PORTA
        )
    });
    if !has_slide {
        return (Vec::new(), target_fw);
    }

    let row_sec = |r: usize| -> f64 {
        ctx.row_schedule
            .get(r)
            .map_or(ctx.song_end_sec, |rs| rs.start_sample as f64 / ctx.sample_rate)
    };
    let start_sec = row_sec(r_start);
    let mut cur_fw = target_fw;
    let mut max_dev_st = 0.0f64;
    let mut pts: Vec<[f32; 2]> = Vec::with_capacity(((lim - r_start) * 2 + 2).min(64));
    let mut active_cmd = GT2_CMD_NONE;
    let mut active_ptr = 0u8;
    let st_len = ctx.st_l.len().min(ctx.st_r.len());

    for (idx, row) in col[r_start..lim].iter().enumerate() {
        let r = r_start + idx;
        let rt0 = row_sec(r);
        let rt1 = row_sec(r + 1);
        let ticks = ctx.row_schedule.get(r).map_or(1, |rs| rs.n_ticks.max(1)) as f64;

        if matches!(
            row.cmd,
            GT2_CMD_PORTA_UP | GT2_CMD_PORTA_DOWN | GT2_CMD_TONE_PORTA
        ) {
            active_cmd = row.cmd;
            active_ptr = row.data;
            if active_cmd == GT2_CMD_TONE_PORTA
                && r == r_start
                && prev_fw > 1.0
                && (prev_fw - target_fw).abs() > 1.0
            {
                cur_fw = prev_fw;
            }
        } else if row.cmd != GT2_CMD_NONE || row.data != 0 {
            active_cmd = GT2_CMD_NONE;
            active_ptr = 0;
        }

        let p_start = sid_freq_word_to_midi(cur_fw, ctx.freq_word_hz);
        max_dev_st = max_dev_st.max((p_start - target_midi_f).abs());
        let off0 = (rt0 - start_sec).max(0.0) as f32;
        let p0 = p_start.clamp(0.0, 127.0) as f32;
        if pts
            .last()
            .is_none_or(|last| (last[0] - off0).abs() > 0.001 || (last[1] - p0).abs() > 0.02)
        {
            pts.push([off0, p0]);
        }

        if active_cmd != GT2_CMD_NONE && active_ptr > 0 && (active_ptr as usize) <= st_len {
            let l = ctx.st_l[active_ptr as usize - 1];
            let r_val = ctx.st_r[active_ptr as usize - 1];
            let delta_fw_per_tick = if (l & 0x80) != 0 {
                let next_semi_fw =
                    midi_to_sid_freq_word((target_midi_f + 1.0).min(127.0), ctx.freq_word_hz);
                let semitone_diff = (next_semi_fw - target_fw).max(0.0);
                if r_val < 32 {
                    (semitone_diff / (1u64 << r_val) as f64).floor()
                } else {
                    0.0
                }
            } else {
                (((l as u16) << 8) | r_val as u16) as f64
            };
            if delta_fw_per_tick > 0.0 {
                let step = delta_fw_per_tick * ticks;
                if active_cmd == GT2_CMD_PORTA_UP {
                    cur_fw = (cur_fw + step).min(65535.0);
                } else if active_cmd == GT2_CMD_PORTA_DOWN {
                    cur_fw = (cur_fw - step).max(1.0);
                } else if active_cmd == GT2_CMD_TONE_PORTA {
                    if cur_fw < target_fw {
                        cur_fw = (cur_fw + step).min(target_fw);
                    } else if cur_fw > target_fw {
                        cur_fw = (cur_fw - step).max(target_fw);
                    }
                }
            }
        } else if active_cmd == GT2_CMD_TONE_PORTA
            && active_ptr == 0
            && r == r_start
            && prev_fw > 1.0
        {
            cur_fw = target_fw;
        }

        let p_end = sid_freq_word_to_midi(cur_fw, ctx.freq_word_hz);
        max_dev_st = max_dev_st.max((p_end - target_midi_f).abs());
        let off1 = (rt1 - start_sec).max(0.0) as f32;
        let p1 = p_end.clamp(0.0, 127.0) as f32;
        if (p_end - p_start).abs() > 0.02 || r == lim - 1 {
            pts.push([off1, p1]);
        }
    }

    if max_dev_st >= 0.08 && pts.len() >= 2 {
        (pts, cur_fw)
    } else {
        (Vec::new(), cur_fw)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn renders_chiptune_march_nonzero_audio_and_scopes() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        let mut player = SngPlayer::new(48_000);
        let meta = player.load_sng(data, 0).expect("load demo sng");
        assert_eq!(meta.num_sids, 1);

        let mut out_l = [0.0f32; 4096];
        let mut out_r = [0.0f32; 4096];
        let mut peak = 0.0f32;
        for _ in 0..8 {
            assert!(player.render(&mut out_l, &mut out_r));
            for &s in out_l.iter().chain(out_r.iter()) {
                peak = peak.max(s.abs());
                assert!(s.is_finite());
            }
        }
        assert!(peak > 0.01, "expected audible signal, got peak={peak}");

        let mut regs = [0u8; 25];
        player.copy_chip_regs(0, &mut regs);
        assert!(regs[24] & 0x0F > 0, "master volume should be nonzero");

        let mut scope = [0.0f32; 128];
        player.copy_voice_scope(0, &mut scope);
        assert!(scope.iter().any(|&v| v.abs() > 0.001));

        let mut bus = [0.0f32; 1024];
        player.copy_chip_bus_scope(0, &mut bus);
        assert!(bus.iter().any(|&v| v.abs() > 0.001), "post-filter chip bus scope should be live");
        let mut no_chip = [1.0f32; 16];
        player.copy_chip_bus_scope(7, &mut no_chip);
        assert!(no_chip.iter().all(|&v| v == 0.0));

        let song = player.song().expect("song loaded");
        assert_eq!(song.instrument_names.len(), song.instruments.len());
        assert!(player.voice_active_inst(0) as usize <= song.instruments.len());
        assert_ne!(player.voice_pattern_id(0), 0xFF, "voice 0 should report active pattern ID");
        assert_eq!(player.voice_pattern_id(8), 0xFF, "out-of-range voice should report 0xFF");
        assert!(player.chip_cutoff_hz(0).is_finite());

        let mut secs = vec![0.0f32; player.total_rows() + 1];
        player.copy_row_start_secs(&mut secs);
        assert_eq!(secs[0], 0.0);
        assert!(secs.windows(2).all(|w| w[1] >= w[0]), "row start times must be monotonic");
        assert!(*secs.last().unwrap() > 1.0);

        let roll = player.piano_roll_data();
        assert!(!roll.is_empty(), "piano roll buffer should be non-empty");
        let note_count = roll[0] as usize;
        assert!(note_count > 0 && roll.len() > note_count * 6);
        let note_slice = &roll[1..1 + note_count * 6];
        let (notes, rem) = note_slice.as_chunks::<6>();
        assert!(rem.is_empty());
        assert!(notes.iter().all(|q| q[1] > q[0] && q[2] >= 12.0 && q[3] < 3.0));
        assert!(notes.windows(2).all(|w| w[1][0] >= w[0][0]));
        for q in notes {
            let c_start = q[4] as usize;
            let c_len = q[5] as usize;
            if c_len > 0 {
                assert!(c_len >= 2 && c_start > note_count * 6 && c_start + c_len * 2 <= roll.len());
            }
        }
    }

    #[test]
    fn sample_tracker_pitch_curve_traces_porta_up_and_tone_porta() {
        let freq_word_hz = 985_248.0 / 16_777_216.0;
        let sr = 48_000.0;
        let schedule = vec![
            RowSchedule { start_sample: 0, end_sample: 5760, n_ticks: 6 },
            RowSchedule { start_sample: 5760, end_sample: 11520, n_ticks: 6 },
            RowSchedule { start_sample: 11520, end_sample: 17280, n_ticks: 6 },
        ];
        // Direct speed 0x0040 (64 freq-word units/tick) on entry 1
        let st_l = [0x00u8];
        let st_r = [0x40u8];
        let row_porta_up = NativeTrackerPreviewRow {
            note: GT2_NOTE_MIN + 48, // C-5 (MIDI 60)
            inst: 1,
            cmd: GT2_CMD_PORTA_UP,
            data: 1,
        };
        let row_rest = NativeTrackerPreviewRow { note: 0, inst: 0, cmd: 0, data: 0 };
        let col = [row_porta_up, row_rest, row_rest];
        let ctx = PitchCurveCtx {
            st_l: &st_l,
            st_r: &st_r,
            row_schedule: &schedule,
            sample_rate: sr,
            song_end_sec: 17280.0 / sr,
            freq_word_hz,
        };
        let (pts, end_fw) = sample_tracker_pitch_curve(&ctx, &col, 0, 3, 60, 0.0);
        assert!(pts.len() >= 2, "expected pitch curve points for 1xx slide");
        assert!(pts.last().unwrap()[1] > pts[0][1] + 1.0, "porta up should bend pitch upward");
        assert!(end_fw > midi_to_sid_freq_word(60.0, freq_word_hz));

        // 3xx Tone Porta gliding from higher prev_fw down to MIDI 60
        let col_tp = [
            NativeTrackerPreviewRow {
                note: GT2_NOTE_MIN + 48,
                inst: 1,
                cmd: GT2_CMD_TONE_PORTA,
                data: 1,
            },
            row_rest,
        ];
        let high_fw = midi_to_sid_freq_word(67.0, freq_word_hz);
        let ctx_tp = PitchCurveCtx {
            song_end_sec: 11520.0 / sr,
            ..ctx
        };
        let (tp_pts, _) = sample_tracker_pitch_curve(&ctx_tp, &col_tp, 0, 2, 60, high_fw);
        assert!(tp_pts.len() >= 2, "expected tone porta curve points");
        assert!((tp_pts[0][1] - 67.0).abs() < 0.2, "3xx should start near previous pitch 67");
        assert!(tp_pts.last().unwrap()[1] < tp_pts[0][1] - 0.5, "3xx should glide downward toward 60");
    }

    #[test]
    fn seek_mute_loop_and_chip_switch_work() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        let mut player = SngPlayer::new(44_100);
        player.load_sng(data, 0).unwrap();
        player.set_loop(true, 0, 2);
        player.set_chip_is_6581(0, true);
        player.set_mute_mask(0b0000_0001_1111_1111);

        let mut l = [0.0f32; 1024];
        let mut r = [0.0f32; 1024];
        player.render(&mut l, &mut r);
        let muted_peak = l.iter().chain(r.iter()).map(|v| v.abs()).fold(0.0f32, f32::max);
        assert!(muted_peak < 1e-3, "muted voices should stay silent, got {muted_peak}");

        player.set_mute_mask(0);
        player.seek_row(1);
        assert_eq!(player.playhead_row(), 1);
        for _ in 0..30 {
            assert!(player.render(&mut l, &mut r));
        }
        assert!(player.playhead_row() < 2, "A-B loop should keep playhead < end_row=2");
    }

    #[test]
    fn one_sid_stays_centered_in_all_stereo_modes() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        for mode in 0u8..=2 {
            let mut player = SngPlayer::new(48_000);
            let meta = player.load_sng(data, 0).expect("load 1-SID demo sng");
            assert_eq!(meta.num_sids, 1);
            player.set_stereo_mode(mode);

            let mut out_l = [0.0f32; 4096];
            let mut out_r = [0.0f32; 4096];
            let mut peak = 0.0f32;
            for _ in 0..4 {
                assert!(player.render(&mut out_l, &mut out_r));
                for (&l, &r) in out_l.iter().zip(out_r.iter()) {
                    assert_eq!(l, r, "mode={mode}: 1-SID must output identical L and R samples");
                    peak = peak.max(l.abs());
                }
            }
            assert!(peak > 0.01, "mode={mode}: expected audible signal, got peak={peak}");
        }
    }

    #[test]
    fn mute_mask_resets_on_load_and_subtune() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        let mut player = SngPlayer::new(48_000);
        player.load_sng(data, 0).expect("load sng");
        player.set_mute_mask(0b0000_0001_1111_1111);

        let mut l = [0.0f32; 1024];
        let mut r = [0.0f32; 1024];
        player.render(&mut l, &mut r);
        assert!(l.iter().all(|&v| v.abs() < 1e-3), "should be muted before reload");

        // Reloading the song must clear mute_mask to stay in sync with the UI.
        player.load_sng(data, 0).expect("reload sng");
        let mut peak = 0.0f32;
        for _ in 0..8 {
            assert!(player.render(&mut l, &mut r));
            peak = l.iter().fold(peak, |m, &v| m.max(v.abs()));
        }
        assert!(peak > 0.01, "reload should unmute voices, got peak={peak}");

        // Subtune switch must also clear mute_mask.
        player.set_mute_mask(0b0000_0001_1111_1111);
        player.set_subtune(0).expect("set subtune");
        let mut sub_peak = 0.0f32;
        for _ in 0..8 {
            assert!(player.render(&mut l, &mut r));
            sub_peak = l.iter().fold(sub_peak, |m, &v| m.max(v.abs()));
        }
        assert!(sub_peak > 0.01, "subtune switch should unmute voices, got peak={sub_peak}");
    }
}
