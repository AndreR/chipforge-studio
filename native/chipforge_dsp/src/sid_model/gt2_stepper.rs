#[cfg(test)]
pub(crate) use chipforge_sid_core::gt2_stepper::calc_gt2_stbl_speed;
pub(crate) use chipforge_sid_core::gt2_stepper::{
    Gt2FilterState, Gt2TableStepper, Gt2VoiceState,
};
use super::types::{apply_filter_keytrack, filter_keytrack_factor, FilterSpec, SidGenome};

pub(crate) const MAX_MOD_TBL_LEN: usize = 17;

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

#[inline]
pub(crate) fn cap_filter_sweep_ticks(cur_cut: i32, raw_ticks: u8, step: i8, cut_floor: u8) -> u8 {
    let s = step as i32;
    if raw_ticks == 0 || s == 0 {
        return 0;
    }
    let max_ticks = if s > 0 {
        (0xFF - cur_cut) / s
    } else {
        (cur_cut - cut_floor as i32) / (-s)
    };
    (raw_ticks as i32).min(max_ticks.max(0)) as u8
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
        let loop_idx = if fs.ft_loop >= 0 && (fs.ft_loop as usize) < len {
            Some(fs.ft_loop as usize)
        } else {
            None
        };
        let mut cur_cut: Option<i32> = None;
        let mut loop_starts_with_reset = false;
        let mut loop_any_reset = false;
        let mut loop_sweep_before_reset = false;
        let mut loop_net_delta: i32 = 0;
        for i in 0..len {
            let l = fs.ft_l[i];
            let mut r = fs.ft_r[i];
            let in_loop = loop_idx.is_some_and(|lp| i >= lp);
            if l == 0x00 {
                if apply_kt {
                    r = apply_filter_keytrack(
                        r.clamp(cut_floor, 0xFF),
                        midi_pitch,
                        fs.filt_res,
                        is_6581,
                    )
                    .clamp(cut_floor, 0xFF);
                }
                cur_cut = Some(r as i32);
                if in_loop {
                    loop_any_reset = true;
                    if !loop_sweep_before_reset {
                        loop_starts_with_reset = true;
                    }
                }
                ft_l[i] = 0x00;
                ft_r[i] = r;
            } else if (0x01..=0x7F).contains(&l) && r != 0x00 {
                if in_loop && !loop_starts_with_reset {
                    loop_sweep_before_reset = true;
                }
                if let Some(c) = cur_cut {
                    let step = r as i8;
                    let safe_ticks = cap_filter_sweep_ticks(c, l, step, cut_floor);
                    if safe_ticks > 0 {
                        cur_cut = Some(c + safe_ticks as i32 * step as i32);
                        ft_l[i] = safe_ticks;
                        ft_r[i] = r;
                        if in_loop {
                            loop_net_delta += safe_ticks as i32 * step as i32;
                        }
                    } else {
                        // Zero-step hold preserves row count and ft_loop indices without wrapping.
                        ft_l[i] = l;
                        ft_r[i] = 0x00;
                    }
                } else {
                    ft_l[i] = l;
                    ft_r[i] = r;
                    if in_loop {
                        loop_net_delta += l as i32 * (r as i8) as i32;
                    }
                }
            } else {
                // Mode/res rows (>= 0x80) without a following 0x00 keep prior filt_cutoff in exec_ftbl.
                ft_l[i] = l;
                ft_r[i] = r;
            }
        }
        let loop_target = match loop_idx {
            Some(lp) if loop_starts_with_reset || (!loop_any_reset && loop_net_delta == 0) => {
                (lp as u8) + 1
            }
            _ => 0,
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
        let safe_ticks = cap_filter_sweep_ticks(
            env_start as i32,
            fs.filt_env_ticks.clamp(1, 127),
            fs.filt_env_step,
            cut_floor,
        );
        ft_l[0] = 0x80 | (f_mode & 0x70);
        ft_r[0] = ((f_res & 0x0F) << 4) | f_mask;
        let mut len = 1usize;
        if safe_ticks > 0 {
            ft_l[len] = 0x00;
            ft_r[len] = env_start;
            len += 1;
            ft_l[len] = safe_ticks & 0x7F;
            ft_r[len] = fs.filt_env_step as u8;
            len += 1;
        }
        ft_l[len] = 0x00;
        ft_r[len] = f_cut;
        len += 1;
        ft_l[len] = 0xFF;
        ft_r[len] = 0x00;
        return len + 1;
    }

    let mut len = 0usize;
    ft_l[len] = f_mode;
    ft_r[len] = (f_res << 4) | f_mask;
    len += 1;
    ft_l[len] = 0x00;
    ft_r[len] = f_cut;
    len += 1;

    if fs.filt_env_ticks > 0 && fs.filt_env_delta != 0 {
        let safe_ticks = cap_filter_sweep_ticks(
            f_cut as i32,
            fs.filt_env_ticks.clamp(1, 127),
            fs.filt_env_delta,
            cut_floor,
        );
        if safe_ticks > 0 {
            ft_l[len] = safe_ticks;
            ft_r[len] = fs.filt_env_delta as u8;
            len += 1;
        }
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

