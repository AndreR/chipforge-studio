use super::types::{
    apply_filter_keytrack, filter_keytrack_factor, gt2_note_to_freq_word, FilterSpec, SidGenome,
};

pub(crate) const MAX_MOD_TBL_LEN: usize = 17;

#[inline]
pub(crate) fn calc_gt2_stbl_speed(ptr_1based: u8, last_note: i32, st_l: &[u8], st_r: &[u8]) -> i32 {
    if ptr_1based == 0 {
        return 0;
    }
    let idx = (ptr_1based as usize) - 1;
    if idx >= st_l.len() || idx >= st_r.len() {
        return 0;
    }
    let l = st_l[idx];
    let r = st_r[idx];
    if (l & 0x80) != 0 {
        let n0 = last_note.clamp(0, 95);
        let n1 = (n0 + 1).clamp(0, 95);
        let diff = (gt2_note_to_freq_word(n1) as i32 - gt2_note_to_freq_word(n0) as i32).max(0) as u32;
        diff.checked_shr(r as u32).unwrap_or(0) as i32
    } else {
        ((l as i32) << 8) | (r as i32)
    }
}

#[inline]
pub(crate) fn calc_gt2_vibrato_speed(last_note: i32, l: u8, r: u8) -> (u8, i32) {
    let vib_cmp = l & 0x7F;
    let speed = if (l & 0x80) != 0 {
        let n0 = last_note.clamp(0, 95);
        let n1 = (n0 + 1).clamp(0, 95);
        let diff = (gt2_note_to_freq_word(n1) as i32 - gt2_note_to_freq_word(n0) as i32).max(0) as u32;
        diff.checked_shr(r as u32).unwrap_or(0) as i32
    } else {
        r as i32
    };
    (vib_cmp, speed)
}

#[inline]
pub(crate) fn step_gt2_vibrato_freq(
    freq: i32,
    vib_time: &mut u8,
    vib_cmp: u8,
    speed: i32,
) -> i32 {
    if *vib_time < 0x80 && *vib_time > vib_cmp {
        *vib_time ^= 0xFF;
    }
    *vib_time = vib_time.wrapping_add(0x02);
    if (*vib_time & 0x01) != 0 {
        (freq - speed).clamp(0, 0xFFFF)
    } else {
        (freq + speed).clamp(0, 0xFFFF)
    }
}

#[inline]
pub(crate) fn resolve_table_jump(ptr: &mut usize, tbl_l: &[u8], tbl_r: &[u8]) {
    let len = tbl_l.len().min(tbl_r.len());
    for _ in 0..4 {
        if *ptr == 0 || *ptr > len {
            *ptr = 0;
            return;
        }
        if tbl_l[*ptr - 1] == 0xFF {
            let target = tbl_r[*ptr - 1] as usize;
            if target == 0 || target > len {
                *ptr = 0;
                return;
            }
            *ptr = target;
        } else {
            return;
        }
    }
    *ptr = 0;
}

/// Builds a GT2 pulse table into fixed stack buffers `(pt_l, pt_r)` without heap allocation.
pub(crate) fn build_ptbl_into(
    genome: &SidGenome,
    pt_l: &mut [u8; MAX_MOD_TBL_LEN],
    pt_r: &mut [u8; MAX_MOD_TBL_LEN],
) -> usize {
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

/// Builds a GT2 filter table into fixed stack buffers `(ft_l, ft_r)` without heap allocation.
pub(crate) fn build_ftbl_into(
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

    if fs.filt_stage2_delay > 0 {
        let s1_bypass = (fs.filt_mode & 0x70) == 0;
        let s1_mode = if s1_bypass { 0x90 } else { f_mode };
        let s1_mask = if s1_bypass { 0x00 } else { f_mask };
        let s2_delay = fs.filt_stage2_delay.clamp(1, 32);
        let s2_bypass = (fs.filt_stage2_mode & 0x70) == 0;
        let s2_mode = if s2_bypass {
            0x90
        } else {
            0x80 | (fs.filt_stage2_mode & 0x70)
        };
        let s2_res = (fs.filt_stage2_res_mask >> 4) & 0x0F;
        let s2_mask = if s2_bypass { 0x00 } else { f_mask };
        let s2_cut = apply_filter_keytrack(
            fs.filt_stage2_cutoff.clamp(cut_floor, 0xFF),
            midi_pitch,
            fs.filt_res,
            is_6581,
        )
        .clamp(cut_floor, 0xFF);
        ft_l[..6].copy_from_slice(&[s1_mode, 0x00, s2_delay, s2_mode, 0x00, 0xFF]);
        ft_r[..6].copy_from_slice(&[
            (f_res << 4) | s1_mask,
            f_cut,
            0x00,
            (s2_res << 4) | s2_mask,
            s2_cut,
            0x00,
        ]);
        return 6;
    }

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

/// Shared per-voice GT2 table playback registers & cursors (zero-allocation, `Copy`).
#[derive(Clone, Copy, Debug)]
pub(crate) struct Gt2VoiceState {
    pub note: i32,
    pub last_note: i32,
    pub freq: u16,
    pub target_freq: u16,
    pub wave: u8,
    pub ad: u8,
    pub sr: u8,
    pub pulse: u16,
    pub wt_ptr: usize,
    pub wavetime: u8,
    pub pt_ptr: usize,
    pub pulsetime: u8,
    pub st_ptr: usize,
    pub porta_speed: i32,
    pub vibtime: u8,
    pub vibdelay: u8,
    pub vib_cmp: u8,
    pub vib_shift: u8,
    pub has_stbl: bool,
    pub arp_offset: i32,
}

impl Default for Gt2VoiceState {
    fn default() -> Self {
        let f = gt2_note_to_freq_word(48);
        Self {
            note: 48,
            last_note: 48,
            freq: f,
            target_freq: f,
            wave: 0x00,
            ad: 0x09,
            sr: 0xA6,
            pulse: 0x0800,
            wt_ptr: 0,
            wavetime: 0,
            pt_ptr: 0,
            pulsetime: 0,
            st_ptr: 0,
            porta_speed: 0,
            vibtime: 0,
            vibdelay: 0,
            vib_cmp: 4,
            vib_shift: 4,
            has_stbl: false,
            arp_offset: 0,
        }
    }
}

/// Shared per-chip GT2 filter table playback state (zero-allocation, `Copy`).
#[derive(Clone, Copy, Debug)]
pub(crate) struct Gt2FilterState {
    pub ft_ptr: usize,
    pub filttime: u8,
    pub filt_cutoff: u8,
    pub filt_res: u8,
    pub filt_mode: u8,
    pub filt_mask: u8,
    pub master_vol: u8,
    pub has_filter: bool,
}

impl Default for Gt2FilterState {
    fn default() -> Self {
        Self {
            ft_ptr: 0,
            filttime: 0,
            filt_cutoff: 0xFF,
            filt_res: 0,
            filt_mode: 0x90,
            filt_mask: 0,
            master_vol: 15,
            has_filter: false,
        }
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct WtblStepResult {
    pub skip_tickn: bool,
    pub ptbl_active: Option<bool>,
}

/// Unified, zero-allocation GT2 playroutine table stepper (`WAVEEXEC`, `TICKNEFFECTS`,
/// `PULSEEXEC`, `FILTEREXEC`) shared across `sid_model`, `live_synth`, and `audio_player`.
pub(crate) struct Gt2TableStepper;

impl Gt2TableStepper {
    /// Executes one GT2 `WAVEEXEC` tick on `v` (and optional chip `filt` for `$FA..=$FD`).
    ///
    /// When `stbl` is `Some((st_l, st_r))`, commands `$F1..=$F4` resolve speedtable indices;
    /// when `None`, `$F1..=$F3` use `wt_note` as raw speed and `$F4` toggles `v.has_stbl`.
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn exec_wtbl(
        v: &mut Gt2VoiceState,
        mut filt: Option<&mut Gt2FilterState>,
        wt_l: &[u8],
        wt_r: &[u8],
        wt_loop: Option<usize>,
        stbl: Option<(&[u8], &[u8])>,
        pt_len: usize,
        ft_len: usize,
    ) -> WtblStepResult {
        let mut res = WtblStepResult::default();
        let wt_len = wt_l.len().min(wt_r.len());
        resolve_table_jump(&mut v.wt_ptr, wt_l, wt_r);
        if v.wt_ptr == 0 || v.wt_ptr > wt_len {
            return res;
        }

        let idx = v.wt_ptr - 1;
        let mut wave_b = wt_l[idx];
        let note_b = wt_r[idx];
        if wave_b >= 0xF0 {
            let cmd_num = wave_b & 0x0F;
            match cmd_num {
                0x01 => {
                    v.porta_speed = match stbl {
                        Some((sl, sr)) => calc_gt2_stbl_speed(note_b, v.last_note, sl, sr),
                        None => note_b as i32,
                    };
                }
                0x02 => {
                    v.porta_speed = match stbl {
                        Some((sl, sr)) => -calc_gt2_stbl_speed(note_b, v.last_note, sl, sr),
                        None => -(note_b as i32),
                    };
                }
                0x03 if note_b > 0 => {
                    let spd = match stbl {
                        Some((sl, sr)) => calc_gt2_stbl_speed(note_b, v.last_note, sl, sr),
                        None => note_b as i32,
                    };
                    if v.freq < v.target_freq {
                        v.freq = (v.freq as i32 + spd)
                            .min(v.target_freq as i32)
                            .clamp(0, 0xFFFF) as u16;
                    } else if v.freq > v.target_freq {
                        v.freq = (v.freq as i32 - spd)
                            .max(v.target_freq as i32)
                            .clamp(0, 0xFFFF) as u16;
                    }
                }
                0x04 => {
                    if note_b == 0 {
                        v.has_stbl = false;
                        v.st_ptr = 0;
                        v.vibtime = 0;
                        v.vibdelay = 0;
                    } else if let Some((sl, sr)) = stbl {
                        let s_idx = (note_b as usize) - 1;
                        if s_idx < sl.len() && s_idx < sr.len() {
                            let (vib_cmp, speed) =
                                calc_gt2_vibrato_speed(v.last_note, sl[s_idx], sr[s_idx]);
                            v.freq = step_gt2_vibrato_freq(
                                v.freq as i32,
                                &mut v.vibtime,
                                vib_cmp,
                                speed,
                            ) as u16;
                            res.skip_tickn = true;
                        }
                    } else {
                        v.has_stbl = true;
                    }
                }
                0x05 => v.ad = note_b,
                0x06 => v.sr = note_b,
                0x07 => v.wave = note_b,
                0x08 => {
                    let target = note_b as usize;
                    v.wt_ptr = if target >= 1 && target <= wt_len {
                        target
                    } else {
                        0
                    };
                    v.wavetime = 0;
                }
                0x09 => {
                    let target = note_b as usize;
                    v.pt_ptr = if target >= 1 && target <= pt_len {
                        target
                    } else {
                        0
                    };
                    v.pulsetime = 0;
                    res.ptbl_active = Some(v.pt_ptr > 0);
                }
                0x0A => {
                    if let Some(f) = filt.as_deref_mut() {
                        let target = note_b as usize;
                        f.ft_ptr = if target >= 1 && target <= ft_len {
                            target
                        } else {
                            0
                        };
                        f.filttime = 0;
                        if f.ft_ptr > 0 {
                            f.has_filter = true;
                        }
                    }
                }
                0x0B => {
                    if let Some(f) = filt.as_deref_mut() {
                        if note_b == 0 {
                            f.ft_ptr = 0;
                            f.filttime = 0;
                            f.has_filter = false;
                            f.filt_res = 0;
                            f.filt_mask = 0;
                        } else {
                            f.filt_res = (note_b >> 4) & 0x0F;
                            f.filt_mask = note_b & 0x0F;
                            f.has_filter = (note_b & 0x0F) != 0;
                        }
                    }
                }
                0x0C => {
                    if let Some(f) = filt.as_deref_mut() {
                        f.filt_cutoff = note_b;
                    }
                }
                0x0D => {
                    if let Some(f) = filt.as_deref_mut() {
                        f.master_vol = note_b & 0x0F;
                    }
                }
                0x0E => {
                    v.wt_ptr = 0;
                }
                _ => {}
            }
            if cmd_num != 0x08 && cmd_num != 0x0E && v.wt_ptr > 0 {
                v.wt_ptr += 1;
                if v.wt_ptr > wt_len {
                    v.wt_ptr = wt_loop.map_or(0, |l| l + 1);
                }
            }
            if v.wt_ptr >= 1 && v.wt_ptr <= wt_len && wt_l[v.wt_ptr - 1] == 0xFF {
                resolve_table_jump(&mut v.wt_ptr, wt_l, wt_r);
            }
        } else {
            if wave_b > 0x0F {
                v.wave = if wave_b < 0xE0 { wave_b } else { wave_b & 0x0F };
            } else if v.wavetime != wave_b {
                v.wavetime = v.wavetime.wrapping_add(1);
                wave_b = 0xFF;
            }
            if wave_b != 0xFF {
                v.wavetime = 0;
                v.wt_ptr += 1;
                if v.wt_ptr > wt_len {
                    v.wt_ptr = wt_loop.map_or(0, |l| l + 1);
                }
                if v.wt_ptr >= 1 && v.wt_ptr <= wt_len && wt_l[v.wt_ptr - 1] == 0xFF {
                    resolve_table_jump(&mut v.wt_ptr, wt_l, wt_r);
                }
                if note_b != 0x80 {
                    let eff_n = if note_b < 0x80 {
                        ((v.note + note_b as i32) & 0x7F).min(95)
                    } else {
                        ((note_b as i32) & 0x7F).min(95)
                    };
                    v.freq = gt2_note_to_freq_word(eff_n);
                    v.vibtime = 0;
                    v.last_note = eff_n;
                    v.arp_offset = 0;
                    res.skip_tickn = true;
                }
            }
        }
        res
    }

    /// Executes `TICKNEFFECTS` for `SidGenome`-driven vibrato/portamento (`gplay.c:729-803`).
    #[inline]
    pub(crate) fn step_tickn_effects(v: &mut Gt2VoiceState) {
        if v.porta_speed != 0 {
            v.freq = (v.freq as i32 + v.porta_speed).clamp(0, 0xFFFF) as u16;
        } else if v.has_stbl {
            if v.vibdelay > 1 {
                v.vibdelay -= 1;
            } else {
                let (_, speed) =
                    calc_gt2_vibrato_speed(v.last_note, 0x80 | (v.vib_cmp & 0x7F), v.vib_shift.clamp(2, 7));
                v.freq = step_gt2_vibrato_freq(
                    v.freq as i32,
                    &mut v.vibtime,
                    v.vib_cmp & 0x7F,
                    speed,
                ) as u16;
            }
        }
    }

    /// Executes one GT2 `PULSEEXEC` tick (`gplay.c:847-900`).
    #[inline]
    pub(crate) fn exec_ptbl(v: &mut Gt2VoiceState, pt_l: &[u8], pt_r: &[u8]) {
        let pt_len = pt_l.len().min(pt_r.len());
        resolve_table_jump(&mut v.pt_ptr, pt_l, pt_r);
        if v.pt_ptr == 0 || v.pt_ptr > pt_len {
            return;
        }
        if v.pulsetime == 0 {
            let b_l = pt_l[v.pt_ptr - 1];
            let b_r = pt_r[v.pt_ptr - 1];
            if b_l >= 0x80 {
                v.pulse = (((b_l & 0x0F) as u16) << 8) | (b_r as u16);
                v.pt_ptr += 1;
            } else {
                v.pulsetime = b_l;
            }
        }
        if v.pulsetime > 0 && v.pt_ptr >= 1 && v.pt_ptr <= pt_len {
            let spd = pt_r[v.pt_ptr - 1] as i32;
            let delta = if spd < 0x80 { spd } else { spd - 0x100 };
            v.pulse = ((v.pulse as i32 + delta) & 0x0FFF) as u16;
            v.pulsetime -= 1;
            if v.pulsetime == 0 {
                v.pt_ptr += 1;
            }
        }
    }

    /// Executes one GT2 `FILTEREXEC` tick.
    #[inline]
    pub(crate) fn exec_ftbl(f: &mut Gt2FilterState, ft_l: &[u8], ft_r: &[u8]) {
        let ft_len = ft_l.len().min(ft_r.len());
        resolve_table_jump(&mut f.ft_ptr, ft_l, ft_r);
        if f.ft_ptr == 0 || f.ft_ptr > ft_len {
            return;
        }
        if f.filttime == 0 {
            let b_l = ft_l[f.ft_ptr - 1];
            let b_r = ft_r[f.ft_ptr - 1];
            if b_l >= 0x80 {
                f.filt_mode = b_l & 0xF0;
                f.filt_res = (b_r >> 4) & 0x0F;
                f.filt_mask = b_r & 0x0F;
                f.ft_ptr += 1;
                if f.ft_ptr <= ft_len && ft_l[f.ft_ptr - 1] == 0x00 {
                    f.filt_cutoff = ft_r[f.ft_ptr - 1];
                    f.ft_ptr += 1;
                }
            } else if b_l == 0x00 {
                f.filt_cutoff = b_r;
                f.ft_ptr += 1;
            } else {
                f.filttime = b_l;
            }
        }
        if f.filttime > 0 && f.ft_ptr >= 1 && f.ft_ptr <= ft_len {
            f.filt_cutoff = f.filt_cutoff.wrapping_add(ft_r[f.ft_ptr - 1]);
            f.filttime -= 1;
            if f.filttime == 0 {
                f.ft_ptr += 1;
            }
        }
    }

    /// Runs `WAVEEXEC` + `TICKNEFFECTS` + `PULSEEXEC` for one voice tick.
    #[allow(clippy::too_many_arguments)]
    #[inline]
    pub(crate) fn step_voice_frame(
        v: &mut Gt2VoiceState,
        filt: Option<&mut Gt2FilterState>,
        wt_l: &[u8],
        wt_r: &[u8],
        wt_loop: Option<usize>,
        stbl: Option<(&[u8], &[u8])>,
        pt_l: &[u8],
        pt_r: &[u8],
        ft_len: usize,
        run_pulse_exec: bool,
    ) -> WtblStepResult {
        let res = Self::exec_wtbl(
            v,
            filt,
            wt_l,
            wt_r,
            wt_loop,
            stbl,
            pt_l.len().min(pt_r.len()),
            ft_len,
        );
        if !res.skip_tickn {
            Self::step_tickn_effects(v);
        }
        if res.ptbl_active.unwrap_or(run_pulse_exec) {
            Self::exec_ptbl(v, pt_l, pt_r);
        }
        res
    }
}
