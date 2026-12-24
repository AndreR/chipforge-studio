use crate::audio_player::{
    build_tracker_row_schedule, schedule_midi_events, vice_chip_gains, ChipChunkRenderState,
    ChipPlayerState, MidiEvKind, MidiPreviewCtrl, MidiPreviewNote, NativeTrackerPreviewInst,
    NativeTrackerPreviewRow, MIDI_PREVIEW_MAX_POLYPHONY,
};
use crate::diagnostics::lufs::{
    compute_signal_hygiene, normalize_bundle_to_lufs, SignalHygiene,
};
use crate::sf2_synth::load_soundfont_cached;
use rayon::prelude::*;
use rustysynth::{Synthesizer, SynthesizerSettings};

pub const DEFAULT_DIAG_SAMPLE_RATE: u32 = 48_000;
pub const DEFAULT_DIAG_TARGET_LUFS: f32 = -16.0;
pub const DEFAULT_DIAG_PREROLL_MS: u32 = 250;
pub const DEFAULT_DIAG_LFSR_SEED: u32 = 0x5A7E_3C19;

#[derive(Clone, Copy, Debug)]
pub struct DiagCaptureConfig {
    pub sample_rate: u32,
    pub stereo_mode: u8,
    pub normalize_lufs: bool,
    pub target_lufs: f32,
    pub preroll_ms: u32,
    pub lfsr_seed: u32,
    pub loop_row: i32,
    pub loop_wrap_ms: u32,
}

impl Default for DiagCaptureConfig {
    fn default() -> Self {
        Self {
            sample_rate: DEFAULT_DIAG_SAMPLE_RATE,
            stereo_mode: 0,
            normalize_lufs: true,
            target_lufs: DEFAULT_DIAG_TARGET_LUFS,
            preroll_ms: DEFAULT_DIAG_PREROLL_MS,
            lfsr_seed: DEFAULT_DIAG_LFSR_SEED,
            loop_row: -1,
            loop_wrap_ms: 0,
        }
    }
}

/// Per-tick hardware register snapshot (`$D400..$D418`) aligned with audio frames.
#[derive(Clone, Debug)]
pub struct DiagTickSnapshot {
    pub start_frame: usize,
    pub end_frame: usize,
    pub row_idx: usize,
    pub tick_in_row: usize,
    pub chip_regs: [[u8; 25]; 3],
}

/// Full stateless multi-tap SID capture bundle.
pub struct DiagSidBundle {
    pub sample_rate: u32,
    pub num_sids: usize,
    pub total_frames: usize,
    pub stereo_mode: u8,
    pub chip_is_6581: [bool; 3],
    pub chip_scale: f32,
    pub loop_seam_frame: Option<usize>,
    pub loop_seam_max_step: f32,
    pub chip_pan: [(f32, f32); 3],
    pub sid_master_l: Vec<f32>,
    pub sid_master_r: Vec<f32>,
    pub sid_master_mono: Vec<f32>,
    pub chip_out: Vec<Vec<f32>>,
    pub quiescent_out: Vec<Vec<f32>>,
    pub imd_residual: Vec<Vec<f32>>,
    pub sid_pre: Vec<Vec<f32>>,
    pub sid_post_solo: Vec<Vec<f32>>,
    pub tick_snapshots: Vec<DiagTickSnapshot>,
    pub raw_hygiene: SignalHygiene,
    pub norm_gain: f32,
    pub chip_max_imd_residual: [f32; 3],
    pub chip_rms_imd_residual: [f32; 3],
    pub chip_max_quiescent_pop: [f32; 3],
    pub voice_pre_rms: [f32; 9],
    pub voice_post_rms: [f32; 9],
}

/// Full stateless dry `rustysynth` reference capture bundle.
pub struct DiagRefBundle {
    pub sample_rate: u32,
    pub total_frames: usize,
    pub active_channel_mask: u16,
    pub ref_ch: [Vec<f32>; 16],
    pub ref_master_l: Vec<f32>,
    pub ref_master_r: Vec<f32>,
    pub ref_master_mono: Vec<f32>,
    pub raw_hygiene: SignalHygiene,
    pub norm_gain: f32,
}

/// Combined lockstep A/B diagnostic bundle (SID multi-tap + optional dry SF2 reference).
pub struct DiagCaptureBundle {
    pub sid: DiagSidBundle,
    pub reference: Option<DiagRefBundle>,
}

/// Captures a stateless multi-tap SID tracker render reusing the exact GT2 engine from `audio_player`.
/// Never mutates the global `PLAYER` singleton.
#[allow(clippy::too_many_arguments)]
pub fn capture_sng_bundle(
    num_sids: u32,
    chip_is_6581: &[bool],
    multispeed: i32,
    muted_voice_mask: u16,
    total_rows: usize,
    row_times: &[f64],
    rows: &[NativeTrackerPreviewRow],
    insts: &[NativeTrackerPreviewInst],
    wt_l: &[u8],
    wt_r: &[u8],
    pt_l: &[u8],
    pt_r: &[u8],
    ft_l: &[u8],
    ft_r: &[u8],
    st_l: &[u8],
    st_r: &[u8],
    is_ntsc: bool,
    cfg: &DiagCaptureConfig,
) -> Result<DiagSidBundle, String> {
    let sr = cfg.sample_rate.clamp(8000, 192_000);
    let n_sids = (num_sids as usize).clamp(1, 3);
    let n_ch = n_sids * 3;
    if total_rows == 0 {
        return Err("total_rows must be > 0".to_string());
    }
    if row_times.len() < total_rows + 1 {
        return Err("row_times length must be >= total_rows + 1".to_string());
    }
    if rows.len() < n_ch * total_rows {
        return Err("rows length must be >= num_voices * total_rows".to_string());
    }

    let (row_schedule, base_frames) =
        build_tracker_row_schedule(row_times, total_rows, sr, multispeed, is_ntsc);
    let loop_active = cfg.loop_row >= 0
        && (cfg.loop_row as usize) < total_rows
        && cfg.loop_wrap_ms > 0;
    let wrap_frames = if loop_active {
        ((cfg.loop_wrap_ms as f64 * sr as f64) / 1000.0).round() as usize
    } else {
        0
    };
    let total_frames = base_frames.saturating_add(wrap_frames);
    let preroll_samples = ((cfg.preroll_ms as f64 * sr as f64) / 1000.0).round() as usize;

    let default_inst = if insts.is_empty() { 0 } else { 1 };
    let mut chip_is_6581_arr = [false; 3];
    for c in 0..n_sids {
        chip_is_6581_arr[c] = chip_is_6581.get(c).copied().unwrap_or(false);
    }
    let chips: Vec<ChipPlayerState> = (0..n_sids)
        .map(|c| {
            let is_6581 = chip_is_6581_arr[c];
            let mut cp = ChipPlayerState::new_with_options(
                is_6581,
                sr,
                default_inst,
                muted_voice_mask,
                c,
                true,
            );
            let chip_seed = cfg
                .lfsr_seed
                .wrapping_add((c as u32).wrapping_mul(0x9E37_79B9));
            cp.sid.set_noise_lfsr_seed(chip_seed);
            if preroll_samples > 0 {
                cp.sid.preroll_silent_samples(preroll_samples);
            }
            cp
        })
        .collect();

    let chip_scale = crate::audio_player::compute_chip_scale(n_sids, cfg.stereo_mode);

    let mut state = ChipChunkRenderState::new_offline(
        chips,
        total_rows,
        rows[..n_ch * total_rows].to_vec(),
        insts.to_vec(),
        wt_l.to_vec(),
        wt_r.to_vec(),
        pt_l.to_vec(),
        pt_r.to_vec(),
        ft_l.to_vec(),
        ft_r.to_vec(),
        st_l.to_vec(),
        st_r.to_vec(),
        row_schedule,
        sr,
        cfg.stereo_mode,
        chip_scale,
    );

    let chip_pan: [(f32, f32); 3] = [
        vice_chip_gains(0, cfg.stereo_mode),
        vice_chip_gains(3, cfg.stereo_mode),
        vice_chip_gains(6, cfg.stereo_mode),
    ];

    let mut sid_master_l = vec![0.0_f32; total_frames];
    let mut sid_master_r = vec![0.0_f32; total_frames];
    let mut sid_master_mono = vec![0.0_f32; total_frames];
    let mut chip_out: Vec<Vec<f32>> = (0..n_sids).map(|_| vec![0.0_f32; total_frames]).collect();
    let mut quiescent_out: Vec<Vec<f32>> =
        (0..n_sids).map(|_| vec![0.0_f32; total_frames]).collect();
    let mut imd_residual: Vec<Vec<f32>> =
        (0..n_sids).map(|_| vec![0.0_f32; total_frames]).collect();
    let mut sid_pre: Vec<Vec<f32>> = (0..n_ch).map(|_| vec![0.0_f32; total_frames]).collect();
    let mut sid_post_solo: Vec<Vec<f32>> =
        (0..n_ch).map(|_| vec![0.0_f32; total_frames]).collect();
    let mut tick_snapshots: Vec<DiagTickSnapshot> = Vec::with_capacity(total_rows * 6);

    let mut cur_row = 0usize;
    let mut cur_tick = 0usize;
    let mut frame_cursor = 0usize;
    let mut wrapped = false;
    let mut loop_seam_frame: Option<usize> = None;

    while frame_cursor < total_frames {
        if cur_row >= state.row_schedule.len() {
            if loop_active && !wrapped {
                wrapped = true;
                loop_seam_frame = Some(frame_cursor);
                cur_row = cfg.loop_row as usize;
                cur_tick = 0;
                continue;
            }
            break;
        }

        let rs = state.row_schedule[cur_row];
        let row_len = rs.end_sample.saturating_sub(rs.start_sample).max(1);
        let tick_s0 = (cur_tick * row_len) / rs.n_ticks;
        let tick_s1 = ((cur_tick + 1) * row_len) / rs.n_ticks;
        let seg_len = tick_s1.saturating_sub(tick_s0);
        let start_frame = frame_cursor;
        let end_frame = frame_cursor.saturating_add(seg_len).min(total_frames);

        state.step_gt2_tick(cur_row, cur_tick, rs.n_ticks);

        let mut chip_regs = [[0u8; 25]; 3];
        for (c_idx, chip) in state.chips.iter().enumerate() {
            chip_regs[c_idx] = chip.sid.regs_snapshot();
        }
        tick_snapshots.push(DiagTickSnapshot {
            start_frame,
            end_frame,
            row_idx: cur_row,
            tick_in_row: cur_tick,
            chip_regs,
        });

        for f in start_frame..end_frame {
            let mut sum_l = 0.0_f32;
            let mut sum_r = 0.0_f32;
            let mut sum_mono = 0.0_f32;
            for c_idx in 0..n_sids {
                let (y_chip, pre_v, post_v, y_q) =
                    state.chips[c_idx].sid.render_hw_sample_diagnostic();
                let sc = state.chip_scale;
                let y_chip_s = y_chip * sc;
                let y_q_s = y_q * sc;
                let p0 = post_v[0] * sc;
                let p1 = post_v[1] * sc;
                let p2 = post_v[2] * sc;
                let res = y_chip_s - (y_q_s + p0 + p1 + p2);

                chip_out[c_idx][f] = y_chip_s;
                quiescent_out[c_idx][f] = y_q_s;
                imd_residual[c_idx][f] = res;

                let v_base = c_idx * 3;
                let pre_scale = sc * (state.chips[c_idx].master_vol as f32 / 15.0);
                sid_pre[v_base][f] = pre_v[0] * pre_scale;
                sid_pre[v_base + 1][f] = pre_v[1] * pre_scale;
                sid_pre[v_base + 2][f] = pre_v[2] * pre_scale;
                sid_post_solo[v_base][f] = p0;
                sid_post_solo[v_base + 1][f] = p1;
                sid_post_solo[v_base + 2][f] = p2;

                let (gl, gr) = chip_pan[c_idx];
                sum_l += y_chip_s * gl;
                sum_r += y_chip_s * gr;
                sum_mono += y_chip_s;
            }
            sid_master_l[f] = sum_l;
            sid_master_r[f] = sum_r;
            sid_master_mono[f] = sum_mono / (n_sids as f32);
        }

        frame_cursor = end_frame;
        cur_tick += 1;
        if cur_tick >= rs.n_ticks {
            cur_row += 1;
            cur_tick = 0;
        }
    }

    let raw_hygiene = compute_signal_hygiene(&sid_master_l, &sid_master_r, &sid_master_mono, sr);

    let norm_gain = if cfg.normalize_lufs {
        let mut bufs: Vec<&mut [f32]> = Vec::with_capacity(3 + n_sids * 3 + n_ch * 2);
        bufs.push(&mut sid_master_l);
        bufs.push(&mut sid_master_r);
        bufs.push(&mut sid_master_mono);
        for c in chip_out.iter_mut() {
            bufs.push(c);
        }
        for q in quiescent_out.iter_mut() {
            bufs.push(q);
        }
        for r in imd_residual.iter_mut() {
            bufs.push(r);
        }
        for v in sid_pre.iter_mut() {
            bufs.push(v);
        }
        for v in sid_post_solo.iter_mut() {
            bufs.push(v);
        }
        normalize_bundle_to_lufs(raw_hygiene.integrated_lufs, cfg.target_lufs, &mut bufs)
    } else {
        1.0
    };

    // Measure loop seam maximum sample-to-sample step across +/- 16 frames around the wrap point.
    let loop_seam_max_step = if let Some(seam) = loop_seam_frame {
        let s0 = seam.saturating_sub(16);
        let s1 = (seam + 16).min(total_frames);
        let mut max_step = 0.0_f32;
        for f in (s0 + 1)..s1 {
            let step_l = (sid_master_l[f] - sid_master_l[f - 1]).abs();
            let step_r = (sid_master_r[f] - sid_master_r[f - 1]).abs();
            max_step = max_step.max(step_l.max(step_r));
        }
        max_step
    } else {
        0.0
    };

    // Compute per-chip IMD residual, quiescent pop (AC peak step), and per-voice RMS summaries.
    let mut chip_max_imd_residual = [0.0_f32; 3];
    let mut chip_rms_imd_residual = [0.0_f32; 3];
    let mut chip_max_quiescent_pop = [0.0_f32; 3];
    let inv_n = 1.0 / (total_frames.max(1) as f64);

    for c_idx in 0..n_sids {
        let mut max_imd = 0.0_f32;
        let mut sum_imd_sq = 0.0_f64;
        for &r in &imd_residual[c_idx] {
            let a = r.abs();
            if a > max_imd {
                max_imd = a;
            }
            sum_imd_sq += (r as f64) * (r as f64);
        }
        chip_max_imd_residual[c_idx] = max_imd;
        chip_rms_imd_residual[c_idx] = (sum_imd_sq * inv_n).sqrt() as f32;

        let q = &quiescent_out[c_idx];
        let mut max_pop = 0.0_f32;
        for i in 1..q.len() {
            let step = (q[i] - q[i - 1]).abs();
            if step > max_pop {
                max_pop = step;
            }
        }
        chip_max_quiescent_pop[c_idx] = max_pop;
    }

    let mut voice_pre_rms = [0.0_f32; 9];
    let mut voice_post_rms = [0.0_f32; 9];
    for v in 0..n_ch.min(9) {
        let pre_sq: f64 = sid_pre[v].iter().map(|&x| (x as f64) * (x as f64)).sum();
        let post_sq: f64 = sid_post_solo[v]
            .iter()
            .map(|&x| (x as f64) * (x as f64))
            .sum();
        voice_pre_rms[v] = (pre_sq * inv_n).sqrt() as f32;
        voice_post_rms[v] = (post_sq * inv_n).sqrt() as f32;
    }

    Ok(DiagSidBundle {
        sample_rate: sr,
        num_sids: n_sids,
        total_frames,
        stereo_mode: cfg.stereo_mode,
        chip_is_6581: chip_is_6581_arr,
        chip_scale,
        loop_seam_frame,
        loop_seam_max_step,
        chip_pan,
        sid_master_l,
        sid_master_r,
        sid_master_mono,
        chip_out,
        quiescent_out,
        imd_residual,
        sid_pre,
        sid_post_solo,
        tick_snapshots,
        raw_hygiene,
        norm_gain,
        chip_max_imd_residual,
        chip_rms_imd_residual,
        chip_max_quiescent_pop,
        voice_pre_rms,
        voice_post_rms,
    })
}

/// Renders all active MIDI channels dry (`enable_reverb_and_chorus = false`, `maximum_polyphony = 256`)
/// in parallel via `rayon`, returning per-channel dry mono stems and the bit-identical summed stereo master.
pub fn capture_dry_sf2_reference(
    sf2_path: &str,
    notes: &[MidiPreviewNote],
    ctrls: &[MidiPreviewCtrl],
    sample_rate: u32,
    total_frames: usize,
    normalize_lufs: bool,
    target_lufs: f32,
) -> Result<DiagRefBundle, String> {
    let sr = sample_rate.clamp(8000, 192_000);
    let sf2 = load_soundfont_cached(sf2_path)?;
    if total_frames == 0 {
        return Err("total_frames must be > 0".to_string());
    }

    let mut active_mask = 0u16;
    for n in notes {
        let ch = n.channel.clamp(0, 15) as usize;
        active_mask |= 1u16 << ch;
    }

    let active_channels: Vec<usize> = (0..16)
        .filter(|&ch| (active_mask & (1u16 << ch)) != 0)
        .collect();

    let rendered: Result<Vec<(usize, Vec<f32>, Vec<f32>)>, String> = active_channels
        .par_iter()
        .map(|&ch| {
            let ch_notes: Vec<MidiPreviewNote> = notes
                .iter()
                .copied()
                .filter(|n| n.channel.clamp(0, 15) as usize == ch)
                .collect();
            let ch_ctrls: Vec<MidiPreviewCtrl> = ctrls
                .iter()
                .copied()
                .filter(|c| c.channel.clamp(0, 15) as usize == ch)
                .collect();

            let mut settings = SynthesizerSettings::new(sr as i32);
            settings.enable_reverb_and_chorus = false;
            settings.maximum_polyphony = MIDI_PREVIEW_MAX_POLYPHONY;
            let mut synth = Synthesizer::new(&sf2, &settings)
                .map_err(|e| format!("Failed to create dry Synthesizer for ch {ch}: {e}"))?;

            let events = schedule_midi_events(&ch_notes, &ch_ctrls, sr, total_frames);
            let mut last_prog = [-1_i32; 16];
            let mut left = vec![0.0_f32; total_frames];
            let mut right = vec![0.0_f32; total_frames];
            let block_size = 512usize;
            let mut ev_idx = 0usize;
            let mut cur_frame = 0usize;

            while cur_frame < total_frames {
                while ev_idx < events.len() && events[ev_idx].sample_idx <= cur_frame {
                    let ev = events[ev_idx];
                    match ev.kind {
                        MidiEvKind::NoteOn => {
                            if ev.channel != 9 && last_prog[ev.channel as usize] != ev.prog {
                                synth.process_midi_message(ev.channel, 0xC0, ev.prog, 0);
                                last_prog[ev.channel as usize] = ev.prog;
                            }
                            synth.note_on(ev.channel, ev.pitch, ev.vel);
                        }
                        MidiEvKind::NoteOff => {
                            synth.note_off(ev.channel, ev.pitch);
                        }
                        MidiEvKind::Control => {
                            if ev.pitch == 0 || ev.pitch == 32 {
                                last_prog[ev.channel as usize] = -1;
                            }
                            synth.process_midi_message(ev.channel, 0xB0, ev.pitch, ev.vel);
                        }
                        MidiEvKind::PitchBend => {
                            synth.process_midi_message(
                                ev.channel,
                                0xE0,
                                ev.vel & 0x7F,
                                (ev.vel >> 7) & 0x7F,
                            );
                        }
                    }
                    ev_idx += 1;
                }

                let next_ev = if ev_idx < events.len() {
                    events[ev_idx].sample_idx.min(total_frames)
                } else {
                    total_frames
                };
                let step = next_ev.saturating_sub(cur_frame).clamp(1, block_size);
                let end = (cur_frame + step).min(total_frames);
                synth.render(&mut left[cur_frame..end], &mut right[cur_frame..end]);
                cur_frame = end;
            }

            Ok((ch, left, right))
        })
        .collect();

    let rendered = rendered?;
    let mut ref_ch: [Vec<f32>; 16] = std::array::from_fn(|_| Vec::new());
    let mut ref_master_l = vec![0.0_f32; total_frames];
    let mut ref_master_r = vec![0.0_f32; total_frames];
    let mut ref_master_mono = vec![0.0_f32; total_frames];

    for (ch, left, right) in rendered {
        let mut mono = vec![0.0_f32; total_frames];
        for i in 0..total_frames {
            ref_master_l[i] += left[i];
            ref_master_r[i] += right[i];
            mono[i] = 0.5 * (left[i] + right[i]);
        }
        ref_ch[ch] = mono;
    }
    for i in 0..total_frames {
        ref_master_mono[i] = 0.5 * (ref_master_l[i] + ref_master_r[i]);
    }

    let raw_hygiene =
        compute_signal_hygiene(&ref_master_l, &ref_master_r, &ref_master_mono, sr);

    let norm_gain = if normalize_lufs {
        let mut bufs: Vec<&mut [f32]> = Vec::with_capacity(3 + active_channels.len());
        bufs.push(&mut ref_master_l);
        bufs.push(&mut ref_master_r);
        bufs.push(&mut ref_master_mono);
        for ch_buf in ref_ch.iter_mut() {
            if !ch_buf.is_empty() {
                bufs.push(ch_buf);
            }
        }
        normalize_bundle_to_lufs(raw_hygiene.integrated_lufs, target_lufs, &mut bufs)
    } else {
        1.0
    };

    Ok(DiagRefBundle {
        sample_rate: sr,
        total_frames,
        active_channel_mask: active_mask,
        ref_ch,
        ref_master_l,
        ref_master_r,
        ref_master_mono,
        raw_hygiene,
        norm_gain,
    })
}

/// Captures a lockstep A/B bundle combining multi-tap SID tracker render and dry SF2 reference render.
#[allow(clippy::too_many_arguments)]
pub fn capture_ab_bundle(
    num_sids: u32,
    chip_is_6581: &[bool],
    multispeed: i32,
    muted_voice_mask: u16,
    total_rows: usize,
    row_times: &[f64],
    rows: &[NativeTrackerPreviewRow],
    insts: &[NativeTrackerPreviewInst],
    wt_l: &[u8],
    wt_r: &[u8],
    pt_l: &[u8],
    pt_r: &[u8],
    ft_l: &[u8],
    ft_r: &[u8],
    st_l: &[u8],
    st_r: &[u8],
    is_ntsc: bool,
    cfg: &DiagCaptureConfig,
    sf2_path: &str,
    notes: &[MidiPreviewNote],
    ctrls: &[MidiPreviewCtrl],
) -> Result<DiagCaptureBundle, String> {
    let sid = capture_sng_bundle(
        num_sids,
        chip_is_6581,
        multispeed,
        muted_voice_mask,
        total_rows,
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
        is_ntsc,
        cfg,
    )?;

    let reference = if !sf2_path.trim().is_empty() && !notes.is_empty() {
        Some(capture_dry_sf2_reference(
            sf2_path,
            notes,
            ctrls,
            sid.sample_rate,
            sid.total_frames,
            cfg.normalize_lufs,
            cfg.target_lufs,
        )?)
    } else {
        None
    };

    Ok(DiagCaptureBundle { sid, reference })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sid_model::StatefulSidChip;

    #[test]
    fn linear_8580_superposition_holds_under_live_sweeps_and_3off() {
        for aa_decimation in [false, true] {
            let mut sid = StatefulSidChip::new(false, 48_000, aa_decimation);
            sid.set_noise_lfsr_seed(0x123456);
            sid.write_hw_voice(0, 0x21, 0x1800, 0x0800, 0x00, 0xF0, 1.0); // saw
            sid.write_hw_voice(1, 0x41, 0x2400, 0x0520, 0x00, 0xF0, 1.0); // pulse
            sid.write_hw_voice(2, 0x11, 0x3100, 0x0800, 0x00, 0xF0, 1.0); // tri

            let mut max_err = 0.0_f32;
            for i in 0..4096 {
                let cut_hi = ((i / 16) % 200) as u8;
                let res = ((i / 256) % 15) as u8;
                let mv = 15u8.saturating_sub(((i / 512) % 12) as u8);
                let voice3_off = if (i / 300) % 2 == 1 { 0x80u8 } else { 0x00u8 };
                let mode = if (i / 600) % 2 == 0 { 0x10u8 } else { 0x30u8 }; // LP / LP+BP
                // Mixed filter mask 0x05 (V0 + V2 filtered, V1 dry)
                sid.write_hw_filter_d418(0x05, (i & 0x07) as u8, cut_hi, res, voice3_off | mode | mv);

                let (y_chip, _pre, post, y_q) = sid.render_hw_sample_diagnostic();
                let recon = y_q + post[0] + post[1] + post[2];
                let err = (y_chip - recon).abs();
                if err > max_err {
                    max_err = err;
                }
            }
            assert!(
                max_err < 1e-5,
                "8580 superposition identity violated (aa={aa_decimation}): max_err={max_err}"
            );
        }
    }

    #[test]
    fn silent_modulator_and_3off_routing_report_exact_diagnostic_taps() {
        // Case 1: V2 silent modulator driving RingMod on V0 (3 OFF=1, FILT3=0)
        let mut sid = StatefulSidChip::new(false, 48_000, true);
        sid.write_hw_voice(2, 0x10, 0x1400, 0x0800, 0x00, 0xF0, 0.0); // muted, gate off
        sid.write_hw_voice(0, 0x15, 0x2200, 0x0800, 0x00, 0xF0, 1.0); // TRI+RM carrier
        sid.write_hw_filter_d418(0x00, 0, 0xFF, 0, 0x80 | 0x0F); // 3 OFF, no filter on V2

        let mut max_pre_v2 = 0.0_f32;
        let mut max_post_v2 = 0.0_f32;
        for _ in 0..1024 {
            let (_y, pre, post, _q) = sid.render_hw_sample_diagnostic();
            max_pre_v2 = max_pre_v2.max(pre[2].abs());
            max_post_v2 = max_post_v2.max(post[2].abs());
        }
        assert_eq!(max_pre_v2, 0.0, "Diagnostic pre tap must not inject synthetic modulator scope");
        assert_eq!(max_post_v2, 0.0, "Silent modulator post tap must be 0.0");

        // Case 2: 3 OFF enabled, BUT FILT 3 (mask & 0x04) IS enabled -> active V2 IS audible post-filter!
        let mut sid2 = StatefulSidChip::new(false, 48_000, true);
        sid2.write_hw_voice(2, 0x21, 0x1800, 0x0800, 0x00, 0xF0, 1.0);
        sid2.write_hw_filter_d418(0x04, 0, 0x80, 0x03, 0x80 | 0x10 | 0x0F); // 3 OFF + LP + FILT3
        let mut max_post_v2_filt = 0.0_f32;
        for _ in 0..1024 {
            let (_y, _pre, post, _q) = sid2.render_hw_sample_diagnostic();
            max_post_v2_filt = max_post_v2_filt.max(post[2].abs());
        }
        assert!(
            max_post_v2_filt > 0.05,
            "Voice 3 routed through filter (mask & 0x04) must remain audible even with 3 OFF set (got {max_post_v2_filt})"
        );
    }

    #[test]
    fn capture_sng_pre_post_zero_db_parity_and_6581_filter_collapse_gap() {
        let total_rows = 8usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let wt_l = [0x21_u8, 0xFF]; // Sawtooth + Gate, stop
        let wt_r = [0x00_u8, 0x00];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            3 * total_rows
        ];
        // Test non-default master volume (0x0A) so master_vol scaling is explicitly verified.
        rows[0] = NativeTrackerPreviewRow {
            note: 0x60 + 48, // C-4
            inst: 1,
            cmd: 0x0D,
            data: 0x0A,
        };
        let cfg = DiagCaptureConfig {
            sample_rate: 48_000,
            normalize_lufs: false,
            preroll_ms: 250,
            ..Default::default()
        };

        // Case 1: Unfiltered 8580 voice -> pre and post RMS match within < 0.5 dB.
        let unfilt = capture_sng_bundle(
            1,
            &[false],
            1,
            0,
            total_rows,
            &row_times,
            &rows,
            &insts,
            &wt_l,
            &wt_r,
            &[],
            &[],
            &[],
            &[],
            &[],
            &[],
            false,
            &cfg,
        )
        .expect("unfiltered capture should succeed");
        let pre_rms = unfilt.voice_pre_rms[0];
        let post_rms = unfilt.voice_post_rms[0];
        assert!(pre_rms > 1e-3 && post_rms > 1e-3);
        let diff_db = 20.0 * (post_rms / pre_rms).log10();
        assert!(
            diff_db.abs() < 0.5,
            "Unfiltered pre/post insertion gain must be ~0 dB (< 0.5 dB), got {diff_db:.3} dB (pre={pre_rms}, post={post_rms})"
        );

        // Case 2: 6581 with closed HP filter on V0 -> post_rms collapses far below pre_rms.
        let ft_l = [0xC0_u8, 0x00, 0xFF]; // HP mode, cutoff = 0xFF (far above C-4), stop
        let ft_r = [0x01_u8, 0xFF, 0x00]; // res=0, mask=V0
        let insts_hp = [NativeTrackerPreviewInst {
            ft_ptr: 1,
            ..insts[0]
        }];
        let hp_6581 = capture_sng_bundle(
            1,
            &[true],
            1,
            0,
            total_rows,
            &row_times,
            &rows,
            &insts_hp,
            &wt_l,
            &wt_r,
            &[],
            &[],
            &ft_l,
            &ft_r,
            &[],
            &[],
            false,
            &cfg,
        )
        .expect("6581 HP capture should succeed");
        let drop_db = 20.0 * (hp_6581.voice_post_rms[0] / hp_6581.voice_pre_rms[0]).log10();
        assert!(
            drop_db < -12.0,
            "Expected severe post/pre drop under high-cutoff HP filter on 6581, got {drop_db:.2} dB"
        );
    }

    #[test]
    fn mos6581_preroll_and_quiescent_d418_pop_isolation() {
        let mut sid = StatefulSidChip::new(true, 48_000, true);
        sid.set_noise_lfsr_seed(0xABCDEF);
        sid.preroll_silent_samples(12_000); // 250 ms @ 48 kHz

        // Idle DC offset right after 250 ms pre-roll must be negligible (< 1e-4).
        let (y0, pre0, post0, q0) = sid.render_hw_sample_diagnostic();
        assert!(
            y0.abs() < 1e-4 && q0.abs() < 1e-4,
            "Expected settled 6581 idle DC < 1e-4 after 250ms pre-roll, got y0={y0}, q0={q0}"
        );
        assert_eq!(pre0, [0.0; 3]);
        assert!(post0.iter().all(|v| v.abs() < 1e-5));

        // Step $D418 master volume 0x0F -> 0x04 with all oscillators silent.
        sid.write_hw_filter_d418(0x00, 0, 0xFF, 0, 0x04);
        let mut max_q_pop = 0.0_f32;
        let mut max_post = 0.0_f32;
        let mut max_imd = 0.0_f32;
        let mut prev_q = q0;
        for _ in 0..512 {
            let (y, _pre, post, q) = sid.render_hw_sample_diagnostic();
            max_q_pop = max_q_pop.max((q - prev_q).abs());
            prev_q = q;
            for &pv in &post {
                max_post = max_post.max(pv.abs());
            }
            let res = y - (q + post[0] + post[1] + post[2]);
            max_imd = max_imd.max(res.abs());
        }
        assert!(
            max_q_pop > 0.01,
            "Expected measurable 6581 $D418 switch pop on quiescent_out (> 0.01), got {max_q_pop}"
        );
        assert!(
            max_post < 1e-5,
            "Expected silent oscillators post tap < 1e-5 during $D418 pop, got {max_post}"
        );
        assert!(
            max_imd < 1e-5,
            "Expected silent IMD residual < 1e-5 during $D418 pop, got {max_imd}"
        );
    }

    #[test]
    fn dry_sf2_parallel_channel_render_matches_sum_and_has_no_reverb_tail() {
        let sf2_candidates = [
            r"p:\GameDev\Dev\ChipForgeStudio-AudioJudge\assets\SoundFonts\FluidR3_GM.sf2",
            r"p:\GameDev\Dev\ChipForgeStudio-AudioJudge\tests\assets\FluidR3_GM.sf2",
            r"C:\SoundFonts\MuseScore_General.sf2",
            r"C:\SoundFonts\FluidR3_GM.sf2",
        ];
        let Some(sf2_path) = sf2_candidates.iter().find(|p| std::path::Path::new(p).exists()) else {
            return; // skip cleanly if no SF2 present on runner
        };

        let sr = 48_000_u32;
        let total_frames = sr as usize * 3;
        let notes = [
            MidiPreviewNote {
                start_sec: 0.0,
                dur_sec: 0.4,
                channel: 0,
                pitch: 60,
                vel: 100,
                prog: 0,
            },
            MidiPreviewNote {
                start_sec: 0.1,
                dur_sec: 0.4,
                channel: 1,
                pitch: 67,
                vel: 95,
                prog: 40,
            },
        ];
        let bundle =
            capture_dry_sf2_reference(sf2_path, &notes, &[], sr, total_frames, false, -16.0)
                .expect("dry SF2 capture should succeed");

        assert_eq!(bundle.active_channel_mask, 0b11);
        let mut max_sum_err = 0.0_f32;
        for i in 0..total_frames {
            let sum_m = bundle.ref_ch[0][i] + bundle.ref_ch[1][i];
            max_sum_err = max_sum_err.max((bundle.ref_master_mono[i] - sum_m).abs());
        }
        assert!(max_sum_err < 1e-6, "Dry SF2 channel sum mismatch: {max_sum_err}");

        // Far after release (2.5..3.0s), dry render should have decayed with no long reverb wash.
        let tail_rms: f32 = (bundle.ref_master_mono[(sr as usize * 5 / 2)..total_frames]
            .iter()
            .map(|&s| s * s)
            .sum::<f32>()
            / (sr as f32 * 0.5))
            .sqrt();
        assert!(tail_rms < 1e-3, "Expected clean dry tail without reverb smear, got {tail_rms}");
    }
}
