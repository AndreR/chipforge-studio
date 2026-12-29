use super::engine::{
    alloc_progressive_buffer, begin_progressive_player_session, compute_chip_scale,
    launch_progressive_render, load_pcm_buffer, vice_chip_gains, ProgressiveAudioBuffer,
    ProgressiveOutputState, CTRL_STRIDE, MAX_SCOPE_VOICES, NTSC_FPS, PLAYER, VICE_STEREO_MODE,
};
pub(crate) use crate::sid_model::gt2_stepper::{
    calc_gt2_stbl_speed, calc_gt2_vibrato_speed,
};
use crate::sid_model::gt2_stepper::{step_gt2_vibrato_freq, Gt2FilterState, Gt2TableStepper, Gt2VoiceState};
use crate::sid_model::{gt2_note_to_freq_word, StatefulSidChip, PAL_FPS};
use std::ops::{Deref, DerefMut};
use std::sync::atomic::{AtomicBool, Ordering};

/// Flat GT2 tracker cell (`4` bytes, align `1`).
/// Passed as a channel-major array of length `num_ch * total_rows` (`rows[ch * total_rows + row]`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrackerPreviewRow {
    pub note: u8,
    pub inst: u8,
    pub cmd: u8,
    pub data: u8,
}

/// Compact GT2 instrument definition for chip-stateful preview (`16` bytes, align `2`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrackerPreviewInst {
    pub ad: u8,
    pub sr: u8,
    pub gate_timer: u8,
    pub first_wave: u8,
    pub vib_delay: u8,
    pub is_per_note_filter: u8,
    pub _pad: u16,
    pub wt_ptr: u16,
    pub pt_ptr: u16,
    pub ft_ptr: u16,
    pub st_ptr: u16,
}

/// Chip-stateful GT2 tracker song descriptor (`160` bytes on 64-bit, align `8`).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeTrackerPreviewSong {
    pub num_sids: u32,
    pub multispeed: i32,
    pub sample_rate: u32,
    pub muted_voice_mask: u16,
    pub is_ntsc: u8,
    pub _pad0: u8,
    pub chip_is_6581: *const u8,
    pub total_rows: usize,
    pub row_times: *const f64,
    pub rows: *const NativeTrackerPreviewRow,
    pub insts: *const NativeTrackerPreviewInst,
    pub num_insts: usize,
    pub wt_l: *const u8,
    pub wt_r: *const u8,
    pub wt_len: usize,
    pub pt_l: *const u8,
    pub pt_r: *const u8,
    pub pt_len: usize,
    pub ft_l: *const u8,
    pub ft_r: *const u8,
    pub ft_len: usize,
    pub st_l: *const u8,
    pub st_r: *const u8,
    pub st_len: usize,
}

/// Validated, safe-slice view of a `NativeTrackerPreviewSong` shared across live preview playback
/// and offline diagnostic capture/probe pipelines.
#[derive(Clone, Copy, Debug)]
pub(crate) struct TrackerSongSlices<'a> {
    pub num_sids: u32,
    pub chip_is_6581: [bool; 3],
    pub multispeed: i32,
    pub sample_rate: u32,
    pub muted_voice_mask: u16,
    pub is_ntsc: bool,
    pub total_rows: usize,
    pub row_times: &'a [f64],
    pub rows: &'a [NativeTrackerPreviewRow],
    pub insts: &'a [NativeTrackerPreviewInst],
    pub wt_l: &'a [u8],
    pub wt_r: &'a [u8],
    pub pt_l: &'a [u8],
    pub pt_r: &'a [u8],
    pub ft_l: &'a [u8],
    pub ft_r: &'a [u8],
    pub st_l: &'a [u8],
    pub st_r: &'a [u8],
}

impl Default for TrackerSongSlices<'_> {
    fn default() -> Self {
        Self {
            num_sids: 1,
            chip_is_6581: [false; 3],
            multispeed: 1,
            sample_rate: 48_000,
            muted_voice_mask: 0,
            is_ntsc: false,
            total_rows: 0,
            row_times: &[],
            rows: &[],
            insts: &[],
            wt_l: &[],
            wt_r: &[],
            pt_l: &[],
            pt_r: &[],
            ft_l: &[],
            ft_r: &[],
            st_l: &[],
            st_r: &[],
        }
    }
}

impl<'a> TrackerSongSlices<'a> {
    #[cfg(test)]
    #[inline]
    pub fn chip_flags_from(flags: &[bool]) -> [bool; 3] {
        let mut out = [false; 3];
        for (dst, &src) in out.iter_mut().zip(flags.iter()) {
            *dst = src;
        }
        out
    }

    /// Validates and unpacks raw FFI song pointers into bounded Rust slices.
    ///
    /// # Safety
    /// All non-null pointers in `song` must remain valid and immutable for `'a` and cover their
    /// declared element counts.
    pub unsafe fn from_ffi(song: &'a NativeTrackerPreviewSong) -> Option<Self> {
        let n_sids = (song.num_sids as usize).clamp(1, 3);
        let n_ch = n_sids * 3;
        if song.total_rows == 0 || song.row_times.is_null() || song.rows.is_null() {
            return None;
        }
        let total_cells = n_ch.checked_mul(song.total_rows)?;
        let time_len = song.total_rows.checked_add(1)?;

        let mut chip_is_6581 = [false; 3];
        if !song.chip_is_6581.is_null() {
            let s = crate::slice_from_raw_checked(song.chip_is_6581, n_sids)?;
            for c in 0..n_sids {
                chip_is_6581[c] = s[c] != 0;
            }
        }

        let row_times = crate::slice_from_raw_checked(song.row_times, time_len)?;
        let rows = crate::slice_from_raw_checked(song.rows, total_cells)?;
        let insts = if !song.insts.is_null() && song.num_insts > 0 {
            crate::slice_from_raw_checked(song.insts, song.num_insts)?
        } else {
            &[]
        };

        let table_pair = |l: *const u8, r: *const u8, len: usize| -> (&'a [u8], &'a [u8]) {
            if !l.is_null() && !r.is_null() && len > 0 {
                let ls = crate::slice_from_raw_checked(l, len).unwrap_or(&[]);
                let rs = crate::slice_from_raw_checked(r, len).unwrap_or(&[]);
                let n = ls.len().min(rs.len());
                (&ls[..n], &rs[..n])
            } else {
                (&[], &[])
            }
        };
        let (wt_l, wt_r) = table_pair(song.wt_l, song.wt_r, song.wt_len);
        let (pt_l, pt_r) = table_pair(song.pt_l, song.pt_r, song.pt_len);
        let (ft_l, ft_r) = table_pair(song.ft_l, song.ft_r, song.ft_len);
        let (st_l, st_r) = table_pair(song.st_l, song.st_r, song.st_len);

        Some(Self {
            num_sids: n_sids as u32,
            chip_is_6581,
            multispeed: song.multispeed,
            sample_rate: song.sample_rate,
            muted_voice_mask: song.muted_voice_mask,
            is_ntsc: song.is_ntsc != 0,
            total_rows: song.total_rows,
            row_times,
            rows,
            insts,
            wt_l,
            wt_r,
            pt_l,
            pt_r,
            ft_l,
            ft_r,
            st_l,
            st_r,
        })
    }
}


pub(super) const GT2_NOTE_MIN: u8 = 0x60;
const GT2_NOTE_MAX: u8 = 0xBC;
const GT2_NOTE_KEYOFF: u8 = 0xBE;
const GT2_NOTE_KEYON: u8 = 0xBF;

pub(super) const GT2_CMD_NONE: u8 = 0x00;
const GT2_CMD_PORTA_UP: u8 = 0x01;
const GT2_CMD_PORTA_DOWN: u8 = 0x02;
pub(super) const GT2_CMD_TONE_PORTA: u8 = 0x03;
const GT2_CMD_VIBRATO: u8 = 0x04;
const GT2_CMD_SET_AD: u8 = 0x05;
pub(super) const GT2_CMD_SET_SR: u8 = 0x06;
pub(super) const GT2_CMD_SET_WAVE: u8 = 0x07;
const GT2_CMD_SET_WAVE_PTR: u8 = 0x08;
const GT2_CMD_SET_PULSE_PTR: u8 = 0x09;
pub(super) const GT2_CMD_SET_FILTER_PTR: u8 = 0x0A;
const GT2_CMD_STOP_FILTER: u8 = 0x0B;
const GT2_CMD_SET_FILTER_CUTOFF: u8 = 0x0C;
const GT2_CMD_SET_MASTER_VOL: u8 = 0x0D;
pub(super) const GT2_CMD_NOTE_DELAY: u8 = 0x10;
pub(super) const GT2_CMD_NOTE_CUT: u8 = 0x11;

#[derive(Clone, Copy)]
pub(crate) struct RowSchedule {
    pub(crate) start_sample: usize,
    pub(crate) end_sample: usize,
    pub(crate) n_ticks: usize,
}

#[derive(Clone)]
pub(super) struct ChannelPlayerState {
    active_inst: u8,
    gate: u8,
    cmd: u8,
    cmd_data: u8,
    muted: bool,
    gt2: Gt2VoiceState,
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
    fn new(default_inst: u8, muted: bool) -> Self {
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

pub(crate) struct ChipPlayerState {
    pub(crate) sid: StatefulSidChip,
    pub(super) channels: [ChannelPlayerState; 3],
    pub(super) filt: Gt2FilterState,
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
    pub(super) fn new(is_6581: bool, sr: u32, default_inst: u8, muted_mask: u16, chip_idx: usize) -> Self {
        Self::new_with_options(is_6581, sr, default_inst, muted_mask, chip_idx, false)
    }

    pub(crate) fn new_with_options(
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

pub(crate) struct ChipChunkRenderState {
    pub(crate) chips: Vec<ChipPlayerState>,
    pub(super) total_rows: usize,
    pub(super) rows: Vec<NativeTrackerPreviewRow>,
    pub(super) insts: Vec<NativeTrackerPreviewInst>,
    pub(super) wt_l: Vec<u8>,
    pub(super) wt_r: Vec<u8>,
    pub(super) pt_l: Vec<u8>,
    pub(super) pt_r: Vec<u8>,
    pub(super) ft_l: Vec<u8>,
    pub(super) ft_r: Vec<u8>,
    pub(super) st_l: Vec<u8>,
    pub(super) st_r: Vec<u8>,
    pub(crate) row_schedule: Vec<RowSchedule>,
    pub(super) cur_row: usize,
    pub(super) cur_tick: usize,
    pub(super) cur_sample: usize,
    pub(super) tick_prepared: bool,
    pub(super) stereo_mode: u8,
    pub(crate) chip_scale: f32,
    pub(super) out: ProgressiveOutputState,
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

impl ChipChunkRenderState {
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

    pub(super) fn exec_wtbl(&mut self, chip_idx: usize, v_idx: usize) -> bool {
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

    fn exec_ptbl(&mut self, chip_idx: usize, v_idx: usize) {
        Gt2TableStepper::exec_ptbl(
            &mut self.chips[chip_idx].channels[v_idx].gt2,
            &self.pt_l,
            &self.pt_r,
        );
    }

    fn exec_ftbl(&mut self, chip_idx: usize) {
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
                let next_gt = self.get_inst(if next_row.inst > 0 {
                    next_row.inst
                } else {
                    self.chips[c_idx].channels[v_idx].active_inst
                }).gate_timer;
                let hr_ticks = (next_gt & 0x3F) as usize;
                if row_n_ticks > hr_ticks {
                    self.apply_pre_note_hr(c_idx, v_idx, next_row, row_n_ticks - tick_in_row);
                }
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn new_offline(
        chips: Vec<ChipPlayerState>,
        total_rows: usize,
        rows: Vec<NativeTrackerPreviewRow>,
        insts: Vec<NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
        pt_l: Vec<u8>,
        pt_r: Vec<u8>,
        ft_l: Vec<u8>,
        ft_r: Vec<u8>,
        st_l: Vec<u8>,
        st_r: Vec<u8>,
        row_schedule: Vec<RowSchedule>,
        sr: u32,
        stereo_mode: u8,
        chip_scale: f32,
    ) -> Self {
        Self {
            chips,
            total_rows,
            rows,
            insts,
            wt_l,
            wt_r,
            pt_l,
            pt_r,
            ft_l,
            ft_r,
            st_l,
            st_r,
            row_schedule,
            cur_row: 0,
            cur_tick: 0,
            cur_sample: 0,
            tick_prepared: false,
            stereo_mode,
            chip_scale,
            out: ProgressiveOutputState::new(sr, 0, [false; MAX_SCOPE_VOICES]),
        }
    }

    pub(crate) fn step_gt2_tick(&mut self, row_idx: usize, tick_in_row: usize, row_n_ticks: usize) {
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
                    let triggers_now = !is_delayed_row && (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&row.note);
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

                    // Tick-0 pattern commands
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
                    // Pre-note Hard Restart / gate-off window before next row's note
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
                    // Explicit 7xx waveform on tick 0 takes precedence over tick-0 exec_wtbl wave writes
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
                    crate::sid_model::SidVoiceRegs {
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

    fn render_chunk(
        &mut self,
        buf: &ProgressiveAudioBuffer,
        chunk_start: usize,
        chunk_end: usize,
        cancel: &AtomicBool,
    ) -> bool {
        if cancel.load(Ordering::Acquire) {
            return false;
        }
        let len = chunk_end.saturating_sub(chunk_start);
        if len == 0 {
            return true;
        }

        let mut chunk_pcm = vec![0.0_f32; len * 2];
        let mut chunk_voice = self.out.alloc_voice_chunk(len);
        let mut chunk_voice_mix = self.out.alloc_voice_chunk(len);
        let num_chips = self.chips.len();
        let chip_gains: [(f32, f32); 3] = [
            vice_chip_gains(0, self.stereo_mode),
            vice_chip_gains(3, self.stereo_mode),
            vice_chip_gains(6, self.stereo_mode),
        ];

        while self.cur_sample < chunk_end {
            if cancel.load(Ordering::Relaxed) {
                return false;
            }
            if self.cur_row >= self.row_schedule.len() {
                self.cur_sample = chunk_end;
                break;
            }

            let rs = self.row_schedule[self.cur_row];
            if self.cur_sample < rs.start_sample {
                self.cur_sample = rs.start_sample.min(chunk_end);
                continue;
            }

            let row_len = rs.end_sample - rs.start_sample;
            let tick_s1 = rs.start_sample + ((self.cur_tick + 1) * row_len) / rs.n_ticks;
            if !self.tick_prepared {
                self.step_gt2_tick(self.cur_row, self.cur_tick, rs.n_ticks);
                self.tick_prepared = true;
            }

            let seg_end = tick_s1.min(chunk_end);
            for global_f in self.cur_sample..seg_end {
                let local = global_f - chunk_start;
                let write_ctrl = local == 0 || (global_f & (CTRL_STRIDE - 1)) == 0;
                let ctrl_blk = global_f / CTRL_STRIDE;
                for c_idx in 0..num_chips {
                    let (s, vs, vs_filt) =
                        self.chips[c_idx].sid.render_hw_sample_with_voices_and_filtered();
                    let scaled = s * self.chip_scale;
                    let (gl, gr) = chip_gains[c_idx];
                    chunk_pcm[local * 2] += scaled * gl;
                    chunk_pcm[local * 2 + 1] += scaled * gr;

                    let mv_scale = self.chips[c_idx].master_vol as f32 / 15.0;
                    if write_ctrl {
                        if let Some(reg_slot) = buf.chip_regs.get(c_idx).and_then(|c| c.get(ctrl_blk)) {
                            let regs = self.chips[c_idx].sid.regs_snapshot();
                            for (dst, &val) in reg_slot.iter().zip(regs.iter()) {
                                dst.store(val, Ordering::Relaxed);
                            }
                        }
                    }
                    let v_base = c_idx * 3;
                    for v in 0..3 {
                        let g_v = v_base + v;
                        if g_v < MAX_SCOPE_VOICES && self.out.used_voices[g_v] {
                            chunk_voice[g_v][local] = vs[v] * mv_scale;
                            chunk_voice_mix[g_v][local] = vs_filt[v] * self.chip_scale;
                            if write_ctrl {
                                if let Some(ctrl_row) = buf.voice_ctrl.get(g_v).and_then(|c| c.get(ctrl_blk)) {
                                    ctrl_row.store(self.chips[c_idx].sid.voice_ctrl(v), Ordering::Relaxed);
                                }
                            }
                        }
                    }
                }
            }
            self.cur_sample = seg_end;

            if self.cur_sample >= tick_s1 {
                self.tick_prepared = false;
                self.cur_tick += 1;
                if self.cur_tick >= rs.n_ticks {
                    self.cur_row += 1;
                    self.cur_tick = 0;
                }
            }
        }

        self.out.finalize_chunk(
            buf,
            chunk_start,
            chunk_end,
            &chunk_pcm,
            &chunk_voice,
            &chunk_voice_mix,
            cancel,
        )
    }
}

pub(crate) fn build_tracker_row_schedule(
    row_times: &[f64],
    total_rows: usize,
    sr: u32,
    multispeed: i32,
    is_ntsc: bool,
) -> (Vec<RowSchedule>, usize) {
    let ms = multispeed.clamp(0, 16);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let base_fps = if is_ntsc { NTSC_FPS } else { PAL_FPS };
    let eff_fps = base_fps * ms_scale;

    let mut row_schedule = Vec::with_capacity(total_rows);
    let mut prev_s = 0usize;
    for r in 0..total_rows {
        let t0 = if row_times[r].is_finite() {
            row_times[r].max(0.0)
        } else {
            0.0
        };
        let t1 = if row_times[r + 1].is_finite() {
            row_times[r + 1].max(t0)
        } else {
            t0
        };
        let s0 = if r == 0 {
            (t0 * sr as f64).round() as usize
        } else {
            prev_s
        };
        let s1 = ((t1 * sr as f64).round() as usize).max(s0);
        let n_ticks = ((t1 - t0) * eff_fps).round().max(1.0) as usize;
        prev_s = s1;
        row_schedule.push(RowSchedule {
            start_sample: s0,
            end_sample: s1,
            n_ticks,
        });
    }
    (row_schedule, prev_s.max(1))
}

/// Safe slice-based entry point for chip-stateful GT2 tracker preview playback (`1..=3` `StatefulSidChip`s).
pub(crate) fn load_sid_preview_chips_progressive_slices(song: &TrackerSongSlices<'_>) -> usize {
    let sr = song.sample_rate.max(22050);
    let n_sids = (song.num_sids as usize).clamp(1, 3);
    let n_ch = n_sids * 3;
    if song.total_rows == 0
        || song.row_times.len() < song.total_rows + 1
        || song.rows.len() < n_ch * song.total_rows
    {
        return load_pcm_buffer(Vec::new(), sr);
    }

    let my_epoch = begin_progressive_player_session();
    PLAYER
        .live_voice_mute_mask
        .store(song.muted_voice_mask, Ordering::Relaxed);
    let (row_schedule, total_frames) = build_tracker_row_schedule(
        song.row_times,
        song.total_rows,
        sr,
        song.multispeed,
        song.is_ntsc,
    );
    let mut used_voices = [false; MAX_SCOPE_VOICES];
    for used in used_voices.iter_mut().take(n_ch.min(MAX_SCOPE_VOICES)) {
        *used = true;
    }

    let Some(prog_buf) = alloc_progressive_buffer(sr, total_frames, used_voices, true) else {
        return load_pcm_buffer(Vec::new(), sr);
    };

    let default_inst = if song.insts.is_empty() { 0 } else { 1 };
    let chips: Vec<ChipPlayerState> = (0..n_sids)
        .map(|c| {
            let is_6581 = song.chip_is_6581[c];
            ChipPlayerState::new(is_6581, sr, default_inst, 0, c)
        })
        .collect();

    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);
    let chip_scale = compute_chip_scale(n_sids, stereo_mode);

    let mut state = ChipChunkRenderState {
        chips,
        total_rows: song.total_rows,
        rows: song.rows[..n_ch * song.total_rows].to_vec(),
        insts: song.insts.to_vec(),
        wt_l: song.wt_l.to_vec(),
        wt_r: song.wt_r.to_vec(),
        pt_l: song.pt_l.to_vec(),
        pt_r: song.pt_r.to_vec(),
        ft_l: song.ft_l.to_vec(),
        ft_r: song.ft_r.to_vec(),
        st_l: song.st_l.to_vec(),
        st_r: song.st_r.to_vec(),
        row_schedule,
        cur_row: 0,
        cur_tick: 0,
        cur_sample: 0,
        tick_prepared: false,
        stereo_mode,
        chip_scale,
        out: ProgressiveOutputState::new(sr, total_frames, used_voices),
    };

    launch_progressive_render(sr, total_frames, my_epoch, prog_buf, move |buf, s, e, c| {
        state.render_chunk(buf, s, e, c)
    })
}

/// FFI entry point converting `NativeTrackerPreviewSong` raw pointers into safe slices and launching progressive chip playback.
///
/// # Safety
/// All non-null pointers in `song` must point to valid, aligned arrays of at least the specified lengths.
pub unsafe fn load_sid_preview_chips_progressive(song: &NativeTrackerPreviewSong) -> usize {
    let sr = song.sample_rate.max(22050);
    let Some(slices) = TrackerSongSlices::from_ffi(song) else {
        return load_pcm_buffer(Vec::new(), sr);
    };
    load_sid_preview_chips_progressive_slices(&slices)
}

