use super::renderer::FastGt2SidRenderer;
use super::types::*;
use crate::shared_opt::layer_vol_to_gain;
pub use chipforge_sid_core::{SidVoiceRegs, StatefulSidChip};

#[derive(Clone, Copy, Debug)]
pub struct SidSequenceRenderConfig {
    pub total_sec: f32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub aa_decimation: bool,
    pub sample_rate: u32,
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
