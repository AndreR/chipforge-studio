use super::engine::{
    alloc_progressive_buffer, begin_progressive_player_session, compute_chip_scale,
    launch_progressive_render, load_pcm_buffer, vice_chip_gains, ProgressiveAudioBuffer,
    ProgressiveOutputState, CTRL_STRIDE, MAX_SCOPE_VOICES, PLAYER, VICE_STEREO_MODE,
};
pub use chipforge_sid_core::gt2_tables::{
    GT2_CMD_NONE, GT2_CMD_NOTE_CUT, GT2_CMD_NOTE_DELAY, GT2_CMD_SET_FILTER_PTR, GT2_CMD_SET_SR,
    GT2_CMD_SET_WAVE, GT2_CMD_TONE_PORTA, GT2_NOTE_MIN,
};
#[cfg(test)]
pub(crate) use chipforge_sid_core::gt2_stepper::calc_gt2_vibrato_speed;
pub(crate) use chipforge_sid_core::sng_player::{ChipPlayerState, Gt2TrackerCore};
pub use chipforge_sid_core::sng_types::{
    build_tracker_row_schedule, NativeTrackerPreviewInst, NativeTrackerPreviewRow, RowSchedule,
};
use std::ops::{Deref, DerefMut};
use std::sync::atomic::{AtomicBool, Ordering};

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

pub(crate) struct ChipChunkRenderState {
    pub(crate) core: Gt2TrackerCore,
    pub(crate) row_schedule: Vec<RowSchedule>,
    pub(super) cur_row: usize,
    pub(super) cur_tick: usize,
    pub(super) cur_sample: usize,
    pub(super) tick_prepared: bool,
    pub(super) stereo_mode: u8,
    pub(crate) chip_scale: f32,
    pub(super) out: ProgressiveOutputState,
}

impl Deref for ChipChunkRenderState {
    type Target = Gt2TrackerCore;
    #[inline]
    fn deref(&self) -> &Self::Target {
        &self.core
    }
}

impl DerefMut for ChipChunkRenderState {
    #[inline]
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.core
    }
}

impl ChipChunkRenderState {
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
            core: Gt2TrackerCore {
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
            },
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
                let (row, tick) = (self.cur_row, self.cur_tick);
                self.core.step_gt2_tick(row, tick, rs.n_ticks);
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
        core: Gt2TrackerCore {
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
        },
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
