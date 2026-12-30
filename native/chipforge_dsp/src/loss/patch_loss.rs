use super::*;

pub fn compute_genome_pitch_penalty(ref_f: &AudioFeatures, genome: &SidGenome) -> f64 {
    compute_genome_pitch_penalty_ex(ref_f, genome, false)
}

fn compute_genome_pitch_penalty_ex(
    ref_f: &AudioFeatures,
    genome: &SidGenome,
    allow_octave_shift: bool,
) -> f64 {
    let wt_len = (genome.wt_len as usize).min(16);
    let mut pitch_loss = 0.0f64;
    if wt_len > 0 {
        let mut eff_rel = 0.0f64;
        let mut is_abs = false;
        let mut sust_w = 0u8;
        if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
            let loop_start = genome.wt_loop as usize;
            for i in 0..loop_start {
                let w_b = genome.wt_wave[i];
                let n_b = genome.wt_note[i];
                if (0x10..0xF0).contains(&w_b) {
                    sust_w = w_b;
                }
                if w_b < 0xF0 && n_b != 0x80 {
                    if n_b < 0x80 {
                        eff_rel = n_b as f64;
                        is_abs = false;
                    } else {
                        is_abs = true;
                    }
                }
            }
            let mut loop_has_note = false;
            let mut loop_min_rel = f64::INFINITY;
            let mut loop_has_abs = false;
            for i in loop_start..wt_len {
                let w_b = genome.wt_wave[i];
                let n_b = genome.wt_note[i];
                if (0x10..0xF0).contains(&w_b) {
                    sust_w = w_b;
                }
                if w_b < 0xF0 && n_b != 0x80 {
                    loop_has_note = true;
                    if n_b < 0x80 {
                        let v = n_b as f64;
                        if v < loop_min_rel {
                            loop_min_rel = v;
                        }
                    } else {
                        loop_has_abs = true;
                    }
                }
            }
            if loop_has_note {
                if loop_has_abs && loop_min_rel.is_infinite() {
                    is_abs = true;
                } else if !loop_min_rel.is_infinite() {
                    eff_rel = loop_min_rel;
                    is_abs = loop_has_abs;
                }
            }
        } else {
            for i in 0..wt_len {
                let w_b = genome.wt_wave[i];
                let n_b = genome.wt_note[i];
                if (0x10..0xF0).contains(&w_b) {
                    sust_w = w_b;
                }
                if w_b < 0xF0 && n_b != 0x80 {
                    if n_b < 0x80 {
                        eff_rel = n_b as f64;
                        is_abs = false;
                    } else {
                        is_abs = true;
                    }
                }
            }
        }
        if (0x10..0x80).contains(&sust_w) {
            pitch_loss = if is_abs {
                12.0
            } else if allow_octave_shift && (eff_rel % 12.0).abs() < 1e-6 {
                0.0
            } else {
                eff_rel
            };
        }
    }

    let mut wt_held_pitch_loss = 0.0f64;
    if wt_len > 0
        && ref_f.tonal_strength >= 0.40
        && ref_f.p95_pitch_dev_cents < 35.0
        && ref_f.tonal_pitch_st.abs() < 0.75
    {
        let wt_loop = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
            Some(genome.wt_loop as usize)
        } else {
            None
        };
        let mut ptr = 1usize;
        let mut wavetime = 0u8;
        let mut cur_wave = if (0x10..0xE0).contains(&genome.wt_wave[0]) {
            genome.wt_wave[0]
        } else {
            0x00
        };
        let mut cur_rel_st: i32 = 0;
        let mut cur_is_abs = false;
        let mut porta_speed: i32 = 0;
        let mut porta_accum: i32 = 0;
        let mut held_nonzero_frames = 0usize;
        let mut max_held_st = 0.0f64;
        let mut held_note_off_frames = 0usize;
        let mut max_note_off_st = 0.0f64;
        let mut mid_note_test_resets = 0usize;
        let sim_frames = ref_f.gate_frames.clamp(8, 64);
        for f_idx in 0..sim_frames {
            let mut skip_tickn_effects = false;
            if ptr >= 1 && ptr <= wt_len {
                let wb = genome.wt_wave[ptr - 1];
                let nb = genome.wt_note[ptr - 1];
                if wb >= 0xF0 {
                    let cmd_num = wb & 0x0F;
                    if cmd_num == 0x01 {
                        porta_speed = nb as i32;
                    } else if cmd_num == 0x02 {
                        porta_speed = -(nb as i32);
                    } else if cmd_num == 0x07 {
                        cur_wave = nb;
                    }
                    ptr += 1;
                    if ptr > wt_len {
                        ptr = wt_loop.map_or(0, |l| l + 1);
                    }
                } else {
                    let advance_row = if wb > 0x0F {
                        cur_wave = if wb < 0xE0 { wb } else { wb & 0x0F };
                        // Detect genuine GT2 TEST-bit oscillator resets (bit 3 in explicit waveforms
                        // 0x18..0xDF or silent-control 0xE8..0xEF; 0x00..0x0F are wait rows, not TEST!).
                        if f_idx >= 1 && (cur_wave & 0x08) != 0 {
                            mid_note_test_resets += 1;
                        }
                        true
                    } else if wavetime != wb {
                        wavetime = wavetime.wrapping_add(1);
                        false
                    } else {
                        true
                    };
                    if advance_row {
                        wavetime = 0;
                        ptr += 1;
                        if ptr > wt_len {
                            ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                        if nb != 0x80 {
                            if nb < 0x80 {
                                cur_rel_st = nb as i32;
                                cur_is_abs = false;
                            } else {
                                cur_is_abs = true;
                            }
                            porta_accum = 0;
                            skip_tickn_effects = true;
                        }
                    }
                }
            }
            if !skip_tickn_effects && porta_speed != 0 {
                porta_accum = porta_accum.saturating_add(porta_speed);
            }
            if cur_wave == 0x00 || (0x10..0x80).contains(&cur_wave) {
                let note_off_pitch = cur_is_abs || (cur_rel_st % 12) != 0;
                let porta_off_pitch = porta_accum.abs() >= 16;
                if note_off_pitch || porta_off_pitch {
                    held_nonzero_frames += 1;
                    let note_st = if cur_is_abs {
                        12.0
                    } else if (cur_rel_st % 12) != 0 {
                        (cur_rel_st as f64).abs()
                    } else {
                        0.0
                    };
                    let porta_st = if porta_off_pitch {
                        (porta_accum.abs() as f64 / 64.0).clamp(0.5, 12.0)
                    } else {
                        0.0
                    };
                    max_held_st = max_held_st.max(note_st.max(porta_st));
                    if note_off_pitch {
                        held_note_off_frames += 1;
                        max_note_off_st = max_note_off_st.max(note_st);
                    }
                }
            }
        }
        if held_nonzero_frames > 2 {
            let excess_f = (held_nonzero_frames - 2) as f64;
            wt_held_pitch_loss = 0.45 * excess_f * max_held_st.max(1.0);
        }
        // Continuous penalty for short (1..2 frame) explicit non-octave WT pitch blips (e.g. +2st on frame 1)
        // and mid-note TEST-bit oscillator resets on smooth, pitch-steady tonal references.
        // Octave chiffs (12 % 12 == 0) and 1-tick stopped portamento scoops stay penalty-free.
        // Note: early_pitch_dev_st has a 0.50 st quantization floor on steady tones (EARLY_PITCH_RATIO_LUT).
        let tonal_smooth = ((ref_f.tonal_strength as f64 - 0.40) / 0.25).clamp(0.0, 1.0)
            * ((1.25 - ref_f.early_pitch_dev_st as f64) / 0.75).clamp(0.0, 1.0);
        if tonal_smooth > 0.0 {
            if held_note_off_frames >= 1 {
                wt_held_pitch_loss +=
                    0.35 * tonal_smooth * (held_note_off_frames.min(2) as f64) * max_note_off_st.max(1.0);
            }
            if mid_note_test_resets >= 1 {
                wt_held_pitch_loss += 0.45 * tonal_smooth * (mid_note_test_resets.min(6) as f64);
            }
        }
    }

    0.08 * pitch_loss + wt_held_pitch_loss
}

pub fn compute_patch_loss(
    ref_feats_list: &[AudioFeatures],
    cand_feats_list: &[AudioFeatures],
    genome: &SidGenome,
    sample_dyns: &[f32],
    brightness: f32,
) -> f32 {
    compute_patch_loss_ms(ref_feats_list, cand_feats_list, genome, sample_dyns, brightness, 1)
}

#[inline]
fn eval_headroom_loss(
    ref_f: &AudioFeatures,
    cand_f: &AudioFeatures,
    genome: &SidGenome,
    vel_dyn: f64,
    tick_ms: f64,
) -> f64 {
    let env_starv = (0.98 / (cand_f.env_peak as f64).max(1e-3)).ln().max(0.0);
    let cand_att_ms = SID_ATT_MS_TBL[((genome.ad >> 4) & 0x0F) as usize];
    let raw_gate_ms = (ref_f.gate_frames as f64 * 20.0).max(30.0);
    let gt_cut_ms = if (genome.gatetimer & 0x40) != 0 {
        0.0
    } else {
        (((genome.gatetimer & 0x3F) as f64) * tick_ms).min(35.0)
    };
    let eff_gate_ms = (raw_gate_ms - gt_cut_ms).max(25.0);
    let ref_att_frac = ((ref_f.onset_rise_ms as f64) / eff_gate_ms).clamp(0.0, 0.90);
    let max_att_frac = 0.30_f64.max(ref_att_frac);
    let att_lag_ex = ((cand_att_ms / eff_gate_ms) - max_att_frac).max(0.0);
    let att_lag_w = 4.5;
    // Unscaled by vel_dyn: SID oscillators always render at full chip amplitude before mix scaling,
    // so peak_floor catches severe LP insertion loss (#99) on soft velocity layers too.
    let peak_floor = (ref_f.raw_peak as f64).min(0.32);
    let peak_deficit = (peak_floor / (cand_f.raw_peak as f64).max(1e-4)).ln().max(0.0);
    // Gentle continuous reference-relative headroom penalty above max(ref.raw_peak, 1.65)
    // so self_loss(x, x) == 0 and clean unfiltered pulse/saw waves stay unpenalized
    // while extreme filter-resonance overdrive (> 1.65) is discouraged.
    let peak_ceil = (ref_f.raw_peak as f64).max(1.65);
    let peak_excess = ((cand_f.raw_peak as f64) - peak_ceil).max(0.0);

    let sust_rms_scale = ((ref_f.sust_late_rms as f64) / 0.35).clamp(0.0, 1.0);
    let sid_mix_rms_floor = 0.24 * sust_rms_scale;
    let target_rms = (ref_f.raw_rms as f64).max(sid_mix_rms_floor) * vel_dyn.clamp(0.20, 1.0);
    let rms_deficit = (target_rms / (cand_f.raw_rms as f64).max(1e-4)).ln().max(0.0);
    let rms_def_w = 1.2 * sust_rms_scale.max(0.20);
    3.0 * env_starv * env_starv
        + att_lag_w * att_lag_ex * att_lag_ex
        + 1.8 * peak_deficit * peak_deficit
        + 3.0 * peak_excess * peak_excess
        + rms_def_w * rms_deficit * rms_deficit
}

fn eval_envelope_trajectory_loss(ref_f: &AudioFeatures, cand_f: &AudioFeatures, nf: usize) -> f64 {
    let mut env_sum = 0.0f64;
    let mut db_l1_sum = 0.0f64;
    let mut db_l2_sum = 0.0f64;
    let mut tail_cut_sum = 0.0f64;
    let mut tail_cut_w = 0.0f64;
    let tail_start = (ref_f.gate_frames / 4).max(2);
    for i in 0..nf {
        let d = (ref_f.rms[i] - cand_f.rms[i]) as f64;
        env_sum += d * d;
        let dd = (ref_f.rms_db[i] - cand_f.rms_db[i]) as f64;
        db_l1_sum += dd.abs();
        db_l2_sum += dd * dd;
        if i >= tail_start && ref_f.rms_db[i] > 0.0 {
            let rdb = ref_f.rms_db[i] as f64;
            let w = rdb * rdb;
            let def = (ref_f.rms_db[i] - cand_f.rms_db[i]).max(0.0) as f64;
            tail_cut_sum += w * def * def;
            tail_cut_w += w;
        }
    }
    let env_loss = env_sum / nf as f64;
    let tail_cut_loss = if tail_cut_w > 1e-6 {
        tail_cut_sum / tail_cut_w
    } else {
        0.0
    };
    let env_db_loss = 0.5 * (db_l1_sum / nf as f64) + (db_l2_sum / nf as f64) + 0.8 * tail_cut_loss;
    let sust_late_def = (ref_f.sust_late_rms as f64 - cand_f.sust_late_rms as f64).max(0.0);
    let tail_collapse_loss = 4.0 * tail_cut_loss
        + 12.0 * tail_cut_loss * tail_cut_loss
        + 3.2 * sust_late_def * sust_late_def;

    let ns_fine = ref_f.onset_rms_fine.len().min(cand_f.onset_rms_fine.len());
    let mut onset_sum = 0.0f64;
    let mut punch_sum = 0.0f64;
    let ns_punch = ns_fine.min(12);
    for i in 0..ns_fine {
        let d = (ref_f.onset_rms_fine[i] - cand_f.onset_rms_fine[i]) as f64;
        let d2 = d * d;
        onset_sum += d2;
        if i < ns_punch {
            punch_sum += d2;
        }
    }
    let onset_env_loss = if ns_fine > 0 { onset_sum / ns_fine as f64 } else { 0.0 };
    let onset_punch_loss = if ns_punch > 0 { punch_sum / ns_punch as f64 } else { 0.0 };

    let rise_log_diff = (((cand_f.onset_rise_ms + 4.0) / (ref_f.onset_rise_ms + 4.0)) as f64).log2();
    let att_timing_loss = (rise_log_diff / 1.2).powi(2);

    let mut ref_t50_i = ref_f.gate_frames;
    let mut ref_t90_i = ref_f.gate_frames;
    let r_t_end = ref_f.gate_frames.min(ref_f.rms.len());
    for t in 0..r_t_end {
        let v = ref_f.rms[t];
        if ref_t50_i == ref_f.gate_frames && v >= 0.50 {
            ref_t50_i = t;
        }
        if v >= 0.90 {
            ref_t90_i = t;
            break;
        }
    }
    let mut cand_t50_i = cand_f.gate_frames;
    let mut cand_t90_i = cand_f.gate_frames;
    let c_t_end = cand_f.gate_frames.min(cand_f.rms.len());
    for t in 0..c_t_end {
        let v = cand_f.rms[t];
        if cand_t50_i == cand_f.gate_frames && v >= 0.50 {
            cand_t50_i = t;
        }
        if v >= 0.90 {
            cand_t90_i = t;
            break;
        }
    }
    let d_t50 = (((cand_t50_i as f64 + 3.0) / (ref_t50_i as f64 + 3.0)).log2()) / 1.5;
    let d_t90 = (((cand_t90_i as f64 + 3.0) / (ref_t90_i as f64 + 3.0)).log2()) / 1.5;
    let env_ramp_loss = 0.16 * d_t50 * d_t50 + 0.18 * d_t90 * d_t90;

    let decay_drop_loss = 0.45
        * (((ref_f.sust_early_rms - cand_f.sust_early_rms) as f64).powi(2)
            + ((ref_f.sust_late_rms - cand_f.sust_late_rms) as f64).powi(2))
        + 0.25 * ((ref_f.rel_rms - cand_f.rel_rms) as f64).powi(2)
        + 0.45 * ((ref_f.rel_late_rms - cand_f.rel_late_rms) as f64).powi(2);

    let rel_def_loss = if ref_f.rel_rms > 0.08 {
        let d = (ref_f.rel_rms as f64 - cand_f.rel_rms as f64 - 0.04).max(0.0) / 0.25;
        0.35 * d * d
    } else {
        0.0
    };

    let rel_s = ref_f.gate_frames.min(nf);
    let rel_env_loss = if nf > rel_s + 1 {
        let rel_len = nf - rel_s;
        let mut rel_rms_sum = 0.0f64;
        let mut rel_db_sum = 0.0f64;
        let mut rel_drop_def_sum = 0.0f64;
        let mut rel_drop_cnt = 0usize;
        for i in rel_s..nf {
            let dr = (ref_f.rms[i] - cand_f.rms[i]) as f64;
            let dd = (ref_f.rms_db[i] - cand_f.rms_db[i]) as f64;
            rel_rms_sum += dr * dr;
            rel_db_sum += dd * dd;
            if ref_f.rms[i] >= 0.06 {
                let def = (ref_f.rms_db[i] - cand_f.rms_db[i]).max(0.0) as f64;
                rel_drop_def_sum += def * def;
                rel_drop_cnt += 1;
            }
        }
        let mut rel_slope_err_sum = 0.0f64;
        for i in rel_s..(nf - 1) {
            let r_sl_db = (ref_f.rms_db[i + 1] - ref_f.rms_db[i]) as f64;
            let c_sl_db = (cand_f.rms_db[i + 1] - cand_f.rms_db[i]) as f64;
            let r_sl_lin = (ref_f.rms[i + 1] - ref_f.rms[i]) as f64;
            let c_sl_lin = (cand_f.rms[i + 1] - cand_f.rms[i]) as f64;
            rel_slope_err_sum += (r_sl_db - c_sl_db).abs() + (r_sl_lin - c_sl_lin).abs();
        }
        let rel_rms_mse = rel_rms_sum / rel_len as f64;
        let rel_db_mse = rel_db_sum / rel_len as f64;
        let rel_drop_mse = if rel_drop_cnt > 0 {
            rel_drop_def_sum / rel_drop_cnt as f64
        } else {
            0.0
        };
        let rel_slope_err = rel_slope_err_sum / (rel_len - 1) as f64;
        rel_rms_mse + 1.2 * rel_db_mse + 1.8 * rel_drop_mse + 1.5 * rel_slope_err
    } else {
        0.0
    };

    let n_ed = ref_f.early_decay_len.min(cand_f.early_decay_len);
    let early_decay_loss = if n_ed >= 2 {
        let mut l1_sum = 0.0f64;
        let mut slope_sum = 0.0f64;
        for k in 0..n_ed {
            l1_sum += (ref_f.early_decay_curve[k] - cand_f.early_decay_curve[k]).abs() as f64;
            if k + 1 < n_ed {
                let rs = ref_f.early_decay_curve[k + 1] - ref_f.early_decay_curve[k];
                let cs = cand_f.early_decay_curve[k + 1] - cand_f.early_decay_curve[k];
                slope_sum += (rs - cs).abs() as f64;
            }
        }
        (l1_sum / n_ed as f64) + 1.5 * (slope_sum / (n_ed - 1) as f64)
    } else {
        0.0
    };

    let rel_hang_ex = (cand_f.rel_late_rms as f64 - ref_f.rel_late_rms as f64 - 0.05).max(0.0);
    let sust_hang_ex = (cand_f.sust_late_rms as f64 - ref_f.sust_late_rms as f64 - 0.08).max(0.0);
    let hang_loss = 0.65 * rel_hang_ex * rel_hang_ex + 0.45 * sust_hang_ex * sust_hang_ex;

    0.16 * env_loss
        + 0.24 * env_db_loss
        + tail_collapse_loss
        + 0.18 * early_decay_loss
        + 0.16 * onset_env_loss
        + 0.18 * onset_punch_loss
        + 0.07 * decay_drop_loss
        + rel_def_loss
        + 0.22 * rel_env_loss
        + hang_loss
        + 0.14 * att_timing_loss
        + env_ramp_loss
}

fn eval_onset_mr_stft_and_pitch_loss(
    ref_f: &AudioFeatures,
    cand_f: &AudioFeatures,
    genome: &SidGenome,
) -> f64 {
    let ns_spec = ref_f.n_sframes.min(cand_f.n_sframes);
    let mut onset_mr_sum = 0.0f64;
    for f in 0..ns_spec {
        let off = f * 9;
        for b in 0..9 {
            let d = (ref_f.onset_spec_fine[off + b] - cand_f.onset_spec_fine[off + b]) as f64;
            onset_mr_sum += d * d * (ERB_CONSTS.short_weights[b] as f64);
        }
    }
    let onset_mr_loss = if ns_spec > 0 { onset_mr_sum / ns_spec as f64 } else { 0.0 };

    let a_len = ref_f
        .att_slice_len
        .min(cand_f.att_slice_len)
        .min((ref_f.rise_frame + 3).max(4));
    let mut att_seq_sum = 0.0f64;
    for f in 0..a_len {
        let off = f * 24;
        for b in 0..24 {
            let d = (ref_f.att_erb_seq[off + b] - cand_f.att_erb_seq[off + b]) as f64;
            att_seq_sum += d * d * (ERB_CONSTS.error_weights[b] as f64);
        }
    }
    let att_seq_loss = if a_len > 0 { att_seq_sum / a_len as f64 } else { 0.0 };

    let nf_flux = ref_f.onset_flux_seq.len().min(cand_f.onset_flux_seq.len());
    let mut flux_ex_sum = 0.0f64;
    let mut flux_peak_aligned_ex = 0.0f64;
    for f in 0..nf_flux {
        let ex = (cand_f.onset_flux_seq[f] as f64 - ref_f.onset_flux_seq[f] as f64 * 1.15 - 0.010).max(0.0);
        flux_ex_sum += ex * ex;
        if ex > flux_peak_aligned_ex {
            flux_peak_aligned_ex = ex;
        }
    }
    let flux_ex_mean = if nf_flux > 0 { flux_ex_sum / nf_flux as f64 } else { 0.0 };
    let post_flux_rms_ex =
        (cand_f.onset_post_flux_rms as f64 - ref_f.onset_post_flux_rms as f64 * 1.15 - 0.008).max(0.0);
    let post_flux_peak_ex =
        (cand_f.onset_post_flux_peak as f64 - ref_f.onset_post_flux_peak as f64 * 1.15 - 0.018).max(0.0);
    let onset_click_loss = 10.0 * flux_ex_mean
        + 14.0 * flux_peak_aligned_ex * flux_peak_aligned_ex
        + 18.0 * post_flux_rms_ex * post_flux_rms_ex
        + 12.0 * post_flux_peak_ex * post_flux_peak_ex;

    let static_pitch_loss = compute_genome_pitch_penalty(ref_f, genome)
        + compute_sustained_decay_extrapolation_penalty(ref_f, genome);

    let early_pitch_loss = if ref_f.tonal_strength >= 0.35 && ref_f.p95_pitch_dev_cents < 40.0 {
        let ex = (cand_f.early_pitch_dev_st as f64 - ref_f.early_pitch_dev_st as f64 - 0.65).max(0.0);
        1.8 * ex + 2.5 * ex * ex
    } else {
        0.0
    };

    0.11 * onset_mr_loss + 0.14 * att_seq_loss + 0.10 * onset_click_loss + static_pitch_loss + early_pitch_loss
}

fn eval_harmonics_and_fine_loss(ref_f: &AudioFeatures, cand_f: &AudioFeatures) -> f64 {
    let mut early_h_sum = 0.0f64;
    let mut sust_h_sum = 0.0f64;
    let mut rel_h_sum = 0.0f64;
    let mut sust_h_invented_max = 0.0f64;
    let mut sust_h_deficit_max = 0.0f64;
    let mut low_h_slope_sq_sum = 0.0f64;
    let mut prev_ref_h = 0.0f64;
    let mut prev_cand_h = 0.0f64;
    let mut low_h14_sum = 0.0f64;
    for i in 0..16 {
        let de = (ref_f.early_harm[i] - cand_f.early_harm[i]) as f64;
        early_h_sum += de * de;
        let rse = ref_f.sust_harm_early[i] as f64;
        let cse = cand_f.sust_harm_early[i] as f64;
        let rsl = ref_f.sust_harm_late[i] as f64;
        let csl = cand_f.sust_harm_late[i] as f64;
        let dse = rse - cse;
        let dsl = rsl - csl;
        let dsf = (ref_f.sust_harm_flicker[i] - cand_f.sust_harm_flicker[i]) as f64;
        sust_h_sum += 0.45 * dse * dse + 0.55 * dsl * dsl + dsf * dsf;
        let ref_h = 0.45 * rse + 0.55 * rsl;
        let cand_h = 0.45 * cse + 0.55 * csl;
        if ref_h > 0.20 {
            let def_h = (ref_h - cand_h - 0.10).max(0.0);
            if def_h > sust_h_deficit_max {
                sust_h_deficit_max = def_h;
            }
        }
        if (1..6).contains(&i) {
            let d_slope = (prev_ref_h - ref_h) - (prev_cand_h - cand_h);
            low_h_slope_sq_sum += d_slope * d_slope;
        }
        prev_ref_h = ref_h;
        prev_cand_h = cand_h;
        if i >= 1 {
            let ex_h = (0.45 * (cse - rse) + 0.55 * (csl - rsl) - 0.08).max(0.0);
            if ex_h > sust_h_invented_max {
                sust_h_invented_max = ex_h;
            }
        }
        let dr = (ref_f.rel_harm[i] - cand_f.rel_harm[i]) as f64;
        rel_h_sum += dr * dr;
        if i < 4 {
            low_h14_sum += 0.25 * de * de + 0.35 * dse * dse + 0.40 * dsl * dsl;
        }
    }

    let mut sust_fine_excess_max = 0.0f64;
    let mut sust_fine_excess_sq_sum = 0.0f64;
    let mut sust_fine_deficit_sq_sum = 0.0f64;
    let mut sust_fine_prom_max = 0.0f64;
    let mut sust_fine_prom_sq_sum = 0.0f64;
    for b in 0..48 {
        let rf_s = ref_f.sust_fine_spec[b] as f64;
        let cf_s = cand_f.sust_fine_spec[b] as f64;
        let ex_f = (cf_s - rf_s - 0.10).max(0.0);
        if ex_f > sust_fine_excess_max {
            sust_fine_excess_max = ex_f;
        }
        sust_fine_excess_sq_sum += ex_f * ex_f;
        if rf_s > 0.25 {
            let def_f = (rf_s - cf_s - 0.12).max(0.0);
            sust_fine_deficit_sq_sum += def_f * def_f;
        }
        if (1..47).contains(&b) {
            let r_base = 0.5 * (ref_f.sust_fine_spec[b - 1] as f64 + ref_f.sust_fine_spec[b + 1] as f64);
            let c_base = 0.5 * (cand_f.sust_fine_spec[b - 1] as f64 + cand_f.sust_fine_spec[b + 1] as f64);
            let r_prom = (rf_s - r_base).max(0.0);
            let c_prom = (cf_s - c_base).max(0.0);
            let aud_w = ((cf_s - 0.25) / 0.35).clamp(0.0, 1.0);
            let prom_ex = (c_prom - r_prom - 0.06).max(0.0) * aud_w;
            if prom_ex > sust_fine_prom_max {
                sust_fine_prom_max = prom_ex;
            }
            sust_fine_prom_sq_sum += prom_ex * prom_ex;
        }
    }

    0.05 * (early_h_sum / 16.0)
        + 0.15 * (sust_h_sum / 16.0)
        + 0.45 * sust_h_invented_max * sust_h_invented_max
        + 0.18 * sust_h_deficit_max * sust_h_deficit_max
        + 0.75 * sust_fine_excess_max * sust_fine_excess_max
        + 0.60 * (sust_fine_excess_sq_sum / 48.0)
        + 0.25 * (sust_fine_deficit_sq_sum / 48.0)
        + 1.50 * sust_fine_prom_max * sust_fine_prom_max
        + 1.20 * (sust_fine_prom_sq_sum / 46.0)
        + 0.12 * (low_h14_sum / 4.0)
        + 0.10 * (low_h_slope_sq_sum / 5.0)
        + 0.03 * (rel_h_sum / 16.0)
}

fn eval_erb_24_and_2d_loss(ref_f: &AudioFeatures, cand_f: &AudioFeatures, brightness: f32) -> f64 {
    let b_clamp = brightness.clamp(-1.0, 1.0) * 0.10;
    let mut sust_erb_early_loss = 0.0f64;
    let mut sust_erb_late_loss = 0.0f64;
    let mut rel_erb_loss = 0.0f64;
    let mut att_erb_loss = 0.0f64;
    let mut max_w_abs = 0.0f64;
    let mut sust_invented_max = 0.0f64;
    let mut pres_sum = 0.0f64;
    let mut pres_miss_sum = 0.0f64;
    let mut pres_miss_max = 0.0f64;
    let mut att_pres_sum = 0.0f64;
    let mut pres_cnt = 0usize;
    let mut sust_hf_sum = 0.0f64;
    let mut sust_hf_max = 0.0f64;
    let mut att_hf_sum = 0.0f64;
    let mut sust_hf_miss_sum = 0.0f64;
    let mut sust_hf_miss_max = 0.0f64;
    let mut att_hf_miss_sum = 0.0f64;
    let mut hf_cnt = 0usize;

    for b in 0..24 {
        let shift = if brightness != 0.0 {
            b_clamp * ERB_CONSTS.tilt_vec[b]
        } else {
            0.0
        };
        let w_b = ERB_CONSTS.error_weights[b] as f64;
        let ref_se = (ref_f.sust_erb_early[b] + shift).clamp(0.0, 1.0) as f64;
        let ref_sl = (ref_f.sust_erb_late[b] + shift).clamp(0.0, 1.0) as f64;
        let ref_r = (ref_f.rel_erb[b] + shift).clamp(0.0, 1.0) as f64;
        let ref_a = (ref_f.att_erb[b] + shift).clamp(0.0, 1.0) as f64;

        let cand_se = cand_f.sust_erb_early[b] as f64;
        let cand_sl = cand_f.sust_erb_late[b] as f64;
        let cand_r = cand_f.rel_erb[b] as f64;
        let cand_a = cand_f.att_erb[b] as f64;

        let sd_e = cand_se - ref_se;
        let sd_l = cand_sl - ref_sl;
        let sd = 0.45 * sd_e + 0.55 * sd_l;
        let rd = cand_r - ref_r;
        let ad = cand_a - ref_a;

        sust_erb_early_loss += sd_e * sd_e * w_b;
        sust_erb_late_loss += sd_l * sd_l * w_b;
        rel_erb_loss += rd * rd * w_b;
        att_erb_loss += ad * ad * w_b;

        let w_abs = sd.abs() * (ERB_CONSTS.peak_weights[b] as f64).sqrt();
        if w_abs > max_w_abs {
            max_w_abs = w_abs;
        }
        let inv_ex = (sd - 0.04).max(0.0);
        if inv_ex > sust_invented_max {
            sust_invented_max = inv_ex;
        }
        if ERB_CONSTS.presence_mask[b] {
            pres_sum += 0.45 * sd_e * sd_e + 0.55 * sd_l * sd_l;
            att_pres_sum += ad * ad;
            let miss_e = (-sd_e).max(0.0);
            let miss_l = (-sd_l).max(0.0);
            let s_miss = miss_l.max(miss_e * 0.85);
            pres_miss_sum += 0.45 * miss_e * miss_e + 0.55 * miss_l * miss_l;
            if s_miss > pres_miss_max {
                pres_miss_max = s_miss;
            }
            pres_cnt += 1;
        }
        if ERB_CONSTS.hf_mask[b] {
            let s_ex = sd_l.max(0.0).max(sd_e.max(0.0) * 0.85);
            let a_ex = ad.max(0.0);
            sust_hf_sum += 0.45 * sd_e.max(0.0).powi(2) + 0.55 * sd_l.max(0.0).powi(2);
            if s_ex > sust_hf_max {
                sust_hf_max = s_ex;
            }
            att_hf_sum += a_ex * a_ex;

            let miss_e = (-sd_e).max(0.0);
            let miss_l = (-sd_l).max(0.0);
            let miss_a = (-ad).max(0.0);
            let s_miss = miss_l.max(miss_e * 0.85);
            sust_hf_miss_sum += 0.45 * miss_e * miss_e + 0.55 * miss_l * miss_l;
            if s_miss > sust_hf_miss_max {
                sust_hf_miss_max = s_miss;
            }
            att_hf_miss_sum += miss_a * miss_a;
            hf_cnt += 1;
        }
    }
    let sust_erb_loss = 0.45 * sust_erb_early_loss + 0.55 * sust_erb_late_loss;
    let erb_max_dev_loss = max_w_abs * max_w_abs;
    let presence_erb_loss = if pres_cnt > 0 {
        (pres_sum + 0.55 * att_pres_sum) / pres_cnt as f64
    } else {
        0.0
    };
    let presence_missing_loss = if pres_cnt > 0 {
        (pres_miss_sum / pres_cnt as f64) + 0.40 * pres_miss_max * pres_miss_max
    } else {
        0.0
    };
    let hf_harsh_loss = if hf_cnt > 0 {
        (sust_hf_sum / hf_cnt as f64) + 0.50 * sust_hf_max * sust_hf_max + 0.65 * (att_hf_sum / hf_cnt as f64)
    } else {
        0.0
    };
    let hf_missing_loss = if hf_cnt > 0 {
        (sust_hf_miss_sum / hf_cnt as f64)
            + 0.50 * sust_hf_miss_max * sust_hf_miss_max
            + 0.40 * (att_hf_miss_sum / hf_cnt as f64)
    } else {
        0.0
    };

    // 16x24 2D-ERB Structural Match (SpecDelta + Pearson 2D-Correlation + Sustain Band Excess)
    let n_2d = ref_f.erb_grid_16x24.len();
    let (mut sum_x_2d, mut sum_y_2d) = (0.0f64, 0.0f64);
    let (mut act_sq_2d, mut act_cnt_2d) = (0.0f64, 0usize);
    for i in 0..n_2d {
        let x = ref_f.erb_grid_16x24[i] as f64;
        let y = cand_f.erb_grid_16x24[i] as f64;
        sum_x_2d += x;
        sum_y_2d += y;
        if x > 0.10 || y > 0.10 {
            let d = y - x;
            act_sq_2d += d * d;
            act_cnt_2d += 1;
        }
    }
    let spec_delta = if act_cnt_2d > 0 { (act_sq_2d / act_cnt_2d as f64).sqrt() } else { 0.0 };
    let mean_x_2d = sum_x_2d / n_2d as f64;
    let mean_y_2d = sum_y_2d / n_2d as f64;
    let (mut cov_2d, mut var_x_2d, mut var_y_2d) = (0.0f64, 0.0f64, 0.0f64);
    for i in 0..n_2d {
        let dx = ref_f.erb_grid_16x24[i] as f64 - mean_x_2d;
        let dy = cand_f.erb_grid_16x24[i] as f64 - mean_y_2d;
        cov_2d += dx * dy;
        var_x_2d += dx * dx;
        var_y_2d += dy * dy;
    }
    let denom_2d = (var_x_2d * var_y_2d).sqrt();
    let corr_2d = if denom_2d > 1e-9 { (cov_2d / denom_2d).clamp(-1.0, 1.0) } else { 0.0 };
    let corr_d = (1.0 - corr_2d).clamp(0.0, 2.0);
    let mut sust_band_ex_max = 0.0f64;
    if n_2d == 16 * 24 {
        for b in 0..24 {
            let mut ex_sum = 0.0f64;
            for t in 4..16 {
                let idx_2d = t * 24 + b;
                ex_sum += (cand_f.erb_grid_16x24[idx_2d] as f64) - (ref_f.erb_grid_16x24[idx_2d] as f64);
            }
            let ex_mean = (ex_sum / 12.0 - 0.05).max(0.0);
            if ex_mean > sust_band_ex_max {
                sust_band_ex_max = ex_mean;
            }
        }
    }
    let erb_2d_loss = 0.28 * corr_d
        + 0.65 * corr_d * corr_d
        + 0.45 * spec_delta * spec_delta
        + 0.65 * sust_band_ex_max * sust_band_ex_max;

    0.22 * sust_erb_loss
        + 0.05 * rel_erb_loss
        + 0.05 * att_erb_loss
        + 0.06 * erb_max_dev_loss
        + 0.65 * sust_invented_max * sust_invented_max
        + 0.22 * presence_erb_loss
        + 0.35 * presence_missing_loss
        + 0.40 * hf_harsh_loss
        + 0.40 * hf_missing_loss
        + erb_2d_loss
}

fn eval_roughness_am_impurity_flatness_acf_loss(
    ref_f: &AudioFeatures,
    cand_f: &AudioFeatures,
) -> f64 {
    let spec_rough_diff = (cand_f.spec_roughness as f64 - ref_f.spec_roughness as f64 * 1.12 - 0.012).max(0.0);
    let amp_rough_diff = (cand_f.amp_roughness as f64 - ref_f.amp_roughness as f64 * 1.12 - 0.008).max(0.0);
    let amp_rough_def = if ref_f.amp_roughness > 0.03 {
        (ref_f.amp_roughness as f64 * 0.75 - cand_f.amp_roughness as f64).max(0.0)
    } else {
        0.0
    };
    let am_fast_ex = (cand_f.am_mod_fast as f64 - ref_f.am_mod_fast as f64 * 1.15 - 0.015).max(0.0);
    let am_fast_def = if ref_f.am_mod_fast > 0.04 {
        (ref_f.am_mod_fast as f64 * 0.80 - cand_f.am_mod_fast as f64).max(0.0)
    } else {
        0.0
    };
    let am_slow_ex = (cand_f.am_mod_slow as f64 - ref_f.am_mod_slow as f64 * 1.15 - 0.015).max(0.0);
    let am_slow_def = (ref_f.am_mod_slow as f64 * 0.80 - cand_f.am_mod_slow as f64 - 0.012).max(0.0);
    let tick_flux_ex = (cand_f.tick_spec_flux as f64 - ref_f.tick_spec_flux as f64 * 1.15 - 0.04).max(0.0);
    let tick_flux_def = if ref_f.tick_spec_flux > 0.08 {
        (ref_f.tick_spec_flux as f64 * 0.75 - cand_f.tick_spec_flux as f64).max(0.0)
    } else {
        0.0
    };
    let roughness_loss = 1.5 * spec_rough_diff
        + 16.0 * spec_rough_diff * spec_rough_diff
        + 1.5 * amp_rough_diff
        + 16.0 * amp_rough_diff * amp_rough_diff
        + 1.5 * amp_rough_def
        + 12.0 * amp_rough_def * amp_rough_def;
    let am_fast_loss = 0.75 * am_fast_ex + 6.5 * am_fast_ex * am_fast_ex
        + 1.8 * am_fast_def + 10.0 * am_fast_def * am_fast_def;
    let am_slow_loss = 0.70 * am_slow_ex + 5.0 * am_slow_ex * am_slow_ex
        + 1.10 * am_slow_def + 7.5 * am_slow_def * am_slow_def;
    let tick_flux_loss = 1.8 * tick_flux_ex + 5.5 * tick_flux_ex * tick_flux_ex
        + 1.6 * tick_flux_def + 6.0 * tick_flux_def * tick_flux_def;

    let sub_ex = (cand_f.sub_rumble as f64 - ref_f.sub_rumble as f64 - 0.008).max(0.0);
    let inter_ex = (cand_f.interharm_ratio as f64 - ref_f.interharm_ratio as f64 - 0.020).max(0.0);
    let inter_def = (ref_f.interharm_ratio as f64 - cand_f.interharm_ratio as f64 - 0.025).max(0.0);
    let ipeak_ex = (cand_f.interharm_peak as f64 - ref_f.interharm_peak as f64 - 0.06).max(0.0);
    let impurity_loss = 1.2 * sub_ex
        + 8.0 * sub_ex * sub_ex
        + 0.85 * inter_ex
        + 4.5 * inter_ex * inter_ex
        + 0.45 * inter_def
        + 2.0 * inter_def * inter_def
        + 0.65 * ipeak_ex
        + 2.4 * ipeak_ex * ipeak_ex;

    let early_flat_ex = ((cand_f.early_flatness - ref_f.early_flatness).abs() as f64 - 0.08).max(0.0);
    let sust_flat_ex = ((cand_f.sust_flatness - ref_f.sust_flatness).abs() as f64 - 0.08).max(0.0);
    let eb_ex = ((cand_f.early_band_flatness - ref_f.early_band_flatness).abs() as f64 - 0.04).max(0.0);
    let sb_ex = ((cand_f.sust_band_flatness - ref_f.sust_band_flatness).abs() as f64 - 0.04).max(0.0);
    let early_crest_ex = ((cand_f.early_crest - ref_f.early_crest).abs() as f64 - 0.10).max(0.0);
    let sust_crest_ex = ((cand_f.sust_crest - ref_f.sust_crest).abs() as f64 - 0.10).max(0.0);
    let early_acf_ex = ((cand_f.early_acf - ref_f.early_acf).abs() as f64 - 0.12).max(0.0);
    let sust_acf_ex = ((cand_f.sust_acf - ref_f.sust_acf).abs() as f64 - 0.12).max(0.0);
    let tonal_w = ((ref_f.tonal_strength as f64 - 0.25) / 0.45).clamp(0.0, 1.0);
    let tonal_early_acf_pen = if ref_f.early_acf > 0.0 || cand_f.early_acf > 0.0 {
        let early_acf_def = ((ref_f.early_acf - cand_f.early_acf) as f64 - 0.14).max(0.0);
        tonal_w * (1.2 * early_acf_def + 4.5 * early_acf_def * early_acf_def)
    } else {
        0.0
    };
    let tonal_sust_acf_pen = if ref_f.sust_acf > 0.0 || cand_f.sust_acf > 0.0 {
        let sust_acf_def = ((ref_f.sust_acf - cand_f.sust_acf) as f64 - 0.14).max(0.0);
        tonal_w * (1.2 * sust_acf_def + 4.5 * sust_acf_def * sust_acf_def)
    } else {
        0.0
    };
    let flatness_crest_loss = 2.8 * (early_flat_ex * early_flat_ex + sust_flat_ex * sust_flat_ex)
        + 0.25 * (early_flat_ex + sust_flat_ex)
        + 0.65 * (eb_ex + sb_ex)
        + 2.8 * (eb_ex * eb_ex + sb_ex * sb_ex)
        + 1.2 * (early_crest_ex * early_crest_ex + sust_crest_ex * sust_crest_ex)
        + 2.5 * (early_acf_ex * early_acf_ex + sust_acf_ex * sust_acf_ex)
        + 0.45 * (early_acf_ex + sust_acf_ex)
        + tonal_early_acf_pen
        + tonal_sust_acf_pen;

    roughness_loss + am_fast_loss + am_slow_loss + tick_flux_loss + impurity_loss + flatness_crest_loss
}

fn eval_vib_chroma_and_centroid_loss(ref_f: &AudioFeatures, cand_f: &AudioFeatures) -> f64 {
    let vib_active = ref_f.sust_vib_cents > 0.0
        || cand_f.sust_vib_cents > 0.0
        || ref_f.max_win_vib_cents > 0.0
        || cand_f.max_win_vib_cents > 0.0
        || ref_f.p95_pitch_dev_cents > 0.0
        || cand_f.p95_pitch_dev_cents > 0.0;
    let vib_loss = if vib_active {
        let base_v = (((ref_f.sust_vib_cents - cand_f.sust_vib_cents) as f64) / 18.0).powi(2);
        let base_ex = ((cand_f.sust_vib_cents - ref_f.sust_vib_cents - 3.0).max(0.0) as f64 / 8.0).powi(2) * 1.5;
        let win_ex = ((cand_f.max_win_vib_cents - ref_f.max_win_vib_cents - 3.5).max(0.0) as f64 / 8.0).powi(2) * 1.5;
        let win_diff = (((ref_f.max_win_vib_cents - cand_f.max_win_vib_cents) as f64) / 20.0).powi(2) * 0.5;
        let late_ex = ((cand_f.late_vib_cents - ref_f.late_vib_cents - 3.0).max(0.0) as f64 / 8.0).powi(2) * 1.4;
        let pdev_ex = ((cand_f.p95_pitch_dev_cents - ref_f.p95_pitch_dev_cents - 5.0).max(0.0) as f64 / 12.0).powi(2) * 1.4;
        let fast_ex = ((cand_f.fast_vib_cents - ref_f.fast_vib_cents - 2.0).max(0.0) as f64 / 6.0).powi(2) * 2.5;
        let fast_sym = (((ref_f.fast_vib_cents - cand_f.fast_vib_cents) as f64) / 15.0).powi(2) * 0.3;
        let rate_match = if ref_f.sust_vib_cents >= 6.0 {
            if cand_f.sust_vib_cents >= 6.0 {
                let lr = (((cand_f.vib_rate_hz as f64 + 0.5) / (ref_f.vib_rate_hz as f64 + 0.5)).log2()) / 0.45;
                lr * lr * 0.8
            } else {
                let mv = ((ref_f.sust_vib_cents - cand_f.sust_vib_cents) as f64) / 10.0;
                mv * mv * 0.8
            }
        } else {
            0.0
        };
        base_v + base_ex + win_ex + win_diff + late_ex + pdev_ex + fast_ex + fast_sym + rate_match
    } else {
        0.0
    };

    let ref_chroma_norm2: f64 = ref_f.chroma_vec.iter().map(|&v| (v as f64) * (v as f64)).sum();
    let chroma_loss = if ref_chroma_norm2 > 0.25 {
        let dot: f64 = ref_f
            .chroma_vec
            .iter()
            .zip(cand_f.chroma_vec.iter())
            .map(|(&r, &c)| (r as f64) * (c as f64))
            .sum();
        let chroma_dist = (1.0 - dot).clamp(0.0, 1.0);
        0.85 * chroma_dist + 1.15 * chroma_dist * chroma_dist
    } else {
        0.0
    };

    let sust_c_loss = (((ref_f.sust_centroid - cand_f.sust_centroid) as f64) / 1.8).powi(2);
    let att_c_loss = (((ref_f.att_centroid - cand_f.att_centroid) as f64) / 1.8).powi(2);
    let c_drop_loss = (((ref_f.centroid_drop - cand_f.centroid_drop) as f64) / 1.5).powi(2);

    0.22 * vib_loss + chroma_loss + 0.14 * sust_c_loss + 0.10 * att_c_loss + 0.06 * c_drop_loss
}

#[inline]
fn eval_smoothness_guards_loss(ref_f: &AudioFeatures, cand_f: &AudioFeatures) -> f64 {
    let spike_ex = (cand_f.max_interior_spike as f64 - ref_f.max_interior_spike as f64 - 0.05).max(0.0);
    let step_max_ex = (cand_f.max_interior_step as f64 - ref_f.max_interior_step as f64 - 0.07).max(0.0);
    let step_mean_ex = (cand_f.mean_interior_step as f64 - ref_f.mean_interior_step as f64 - 0.03).max(0.0);
    let spec_jump_ex = (cand_f.max_interior_spec_jump as f64 - ref_f.max_interior_spec_jump as f64 - 0.05).max(0.0);
    let hf_erb_burst_ex =
        (cand_f.max_interior_hf_erb_burst as f64 - ref_f.max_interior_hf_erb_burst as f64 - 0.020).max(0.0);
    let full_erb_burst_ex =
        (cand_f.max_interior_full_erb_burst as f64 - ref_f.max_interior_full_erb_burst as f64 - 0.025).max(0.0);
    let up_erb_jump_ex =
        (cand_f.max_interior_up_erb_jump as f64 - ref_f.max_interior_up_erb_jump as f64 - 0.04).max(0.0);
    let hf_burst_ex =
        (cand_f.max_interior_hf_burst as f64 - ref_f.max_interior_hf_burst as f64 - 0.12).max(0.0);
    let sample_click_ex =
        (cand_f.max_interior_sample_click as f64 - ref_f.max_interior_sample_click as f64 - 0.35).max(0.0);
    let dc_thump_ex =
        (cand_f.max_interior_dc_thump as f64 - ref_f.max_interior_dc_thump as f64 - 0.015).max(0.0);
    let dc_off_ex = (cand_f.max_dc_offset as f64 - ref_f.max_dc_offset as f64 - 0.12).max(0.0);
    let erb_notch_ex =
        (cand_f.max_interior_erb_notch as f64 - ref_f.max_interior_erb_notch as f64 - 0.025).max(0.0);
    let rms_dropout_ex =
        (cand_f.max_interior_rms_dropout as f64 - ref_f.max_interior_rms_dropout as f64 - 0.04).max(0.0);
    let hf_burst_scale = (((ref_f.tonal_strength as f64) - 0.15) / 0.20).clamp(0.0, 1.0);
    let dropout_scale = 0.35 + 0.65 * hf_burst_scale;
    1.2 * spike_ex
        + 0.8 * step_max_ex
        + 0.35 * step_mean_ex
        + 2.4 * spec_jump_ex
        + 3.0 * hf_erb_burst_ex
        + 3.2 * full_erb_burst_ex
        + 4.5 * up_erb_jump_ex
        + 8.0 * up_erb_jump_ex * up_erb_jump_ex
        + 4.5 * erb_notch_ex
        + 8.0 * erb_notch_ex * erb_notch_ex
        + (5.0 * rms_dropout_ex + 14.0 * rms_dropout_ex * rms_dropout_ex) * dropout_scale
        + (0.9 * hf_burst_ex + 0.45 * sample_click_ex) * hf_burst_scale
        + 8.0 * dc_thump_ex
        + 2.5 * dc_off_ex
        + 10.0 * dc_off_ex * dc_off_ex
}

pub fn compute_patch_loss_ms(
    ref_feats_list: &[AudioFeatures],
    cand_feats_list: &[AudioFeatures],
    genome: &SidGenome,
    sample_dyns: &[f32],
    brightness: f32,
    multispeed: u8,
) -> f32 {
    let mut total_loss = 0.0f64;
    let mut total_weight = 0.0f64;
    let mut max_sample_loss = 0.0f64;
    let mut valid_sample_cnt = 0usize;
    let tick_ms = 20.0 / (multispeed.max(1) as f64);

    for (idx_s, (ref_f, cand_f)) in ref_feats_list.iter().zip(cand_feats_list.iter()).enumerate() {
        let nf = ref_f.n_frames.min(cand_f.n_frames);
        if nf < 2 {
            continue;
        }
        let dur_weight = ((ref_f.gate_frames as f64 / 25.0).clamp(0.4, 3.0)).sqrt();
        let vel_dyn = if idx_s < sample_dyns.len() {
            sample_dyns[idx_s] as f64
        } else {
            1.0
        };

        let sample_loss = eval_headroom_loss(ref_f, cand_f, genome, vel_dyn, tick_ms)
            + eval_envelope_trajectory_loss(ref_f, cand_f, nf)
            + eval_onset_mr_stft_and_pitch_loss(ref_f, cand_f, genome)
            + eval_harmonics_and_fine_loss(ref_f, cand_f)
            + eval_erb_24_and_2d_loss(ref_f, cand_f, brightness)
            + eval_roughness_am_impurity_flatness_acf_loss(ref_f, cand_f)
            + eval_vib_chroma_and_centroid_loss(ref_f, cand_f)
            + eval_smoothness_guards_loss(ref_f, cand_f);

        total_loss += sample_loss * dur_weight;
        total_weight += dur_weight;
        if sample_loss > max_sample_loss {
            max_sample_loss = sample_loss;
        }
        valid_sample_cnt += 1;
    }

    if total_weight <= 1e-6 {
        return if ref_feats_list.is_empty() { 0.0 } else { 10.0 };
    }
    let mean_loss = total_loss / total_weight;
    let spread_pen = if valid_sample_cnt >= 2 {
        // Scale-invariant cross-pitch spread penalty: strongly penalizes single-pitch resonant overfit
        // on low-loss candidates without amplifying float diffs on extreme high-loss dead filters.
        let rel_spread = ((max_sample_loss - mean_loss) / (mean_loss + 0.40) - 0.15).max(0.0);
        0.35 * rel_spread + 0.50 * rel_spread * rel_spread
    } else {
        0.0
    };
    (mean_loss + spread_pen) as f32
}

/// Stage-2 Coarse-to-Fine Top-K rescore penalty:
/// fine-temporal AM ringing & roughness on 1.45 ms RMS.
/// - Deficit uses global-peak-normalized 12..42 Hz RMS so it only fires when the reference
///   genuinely rings loudly relative to its own attack peak (never on smooth decaying pianos).
/// - Excess compares local-mean-normalized sub-band RMS and coherent single-bin peaks across
///   [12, 30), [30, 65), [65, 150] Hz so coherent waveform/test-bit strobes cannot hide
///   behind attack peaks or broadband decay shimmer.
pub fn eval_fine_am_ring_penalty(ref_feats_list: &[AudioFeatures], cand_feats_list: &[AudioFeatures]) -> f32 {
    let mut sum = 0.0f64;
    let mut total_weight = 0.0f64;
    for (rf, cf) in ref_feats_list.iter().zip(cand_feats_list.iter()) {
        if rf.n_frames.min(cf.n_frames) < 2 {
            continue;
        }
        let dur_weight = ((rf.gate_frames as f64 / 25.0).clamp(0.4, 3.0)).sqrt();
        let mut s_pen = 0.0f64;
        if rf.fine_am_ring > 0.06 {
            let def = ((rf.fine_am_ring as f64) * 0.78 - (cf.fine_am_ring as f64)).max(0.0);
            s_pen += 1.4 * def + 8.0 * def * def;
        }
        for (r_rms, c_rms) in [
            (rf.fine_am_rms_lo, cf.fine_am_rms_lo),
            (rf.fine_am_rms_mid, cf.fine_am_rms_mid),
            (rf.fine_am_rms_hi, cf.fine_am_rms_hi),
        ] {
            let ex = ((c_rms as f64) - (r_rms as f64) * 1.30 - 0.03).max(0.0);
            s_pen += 0.8 * ex + 5.0 * ex * ex;
        }
        for (r_pk, c_pk) in [
            (rf.fine_am_pk_lo, cf.fine_am_pk_lo),
            (rf.fine_am_pk_mid, cf.fine_am_pk_mid),
            (rf.fine_am_pk_hi, cf.fine_am_pk_hi),
        ] {
            let ex_pk = ((c_pk as f64) - (r_pk as f64) * 1.25 - 0.03).max(0.0);
            s_pen += 2.0 * ex_pk + 12.0 * ex_pk * ex_pk;
        }

        sum += s_pen * dur_weight;
        total_weight += dur_weight;
    }
    if total_weight > 1e-6 { (sum / total_weight) as f32 } else { 0.0 }
}

/// Exact MOS 6581/8580 datasheet Decay durations (seconds, full 255 -> 0 envelope sweep)
/// for nibbles `0..=15`.
const MOS_DECAY_SEC: [f64; 16] = [
    0.006, 0.024, 0.048, 0.072,
    0.114, 0.168, 0.204, 0.240,
    0.300, 0.750, 1.500, 2.400,
    3.000, 9.000, 15.000, 24.000,
];

/// Resolves the effective sustained `(AD, SR)` registers after executing wavetable
/// `0xF5` (`SETAD`) and `0xF6` (`SETSR`) commands (stopping once `max_ticks` frames of
/// `0x00..=0x0F` waits have elapsed, or on a `0xFE` stop marker).
pub(crate) fn resolve_effective_sustained_adsr(genome: &SidGenome, max_ticks: Option<usize>) -> (u8, u8) {
    let mut eff_ad = genome.ad;
    let mut eff_sr = genome.sr;
    let wt_len = (genome.wt_len as usize).min(16);
    let mut ticks = 0usize;
    for i in 0..wt_len {
        let w = genome.wt_wave[i];
        if max_ticks.is_some_and(|lim| ticks >= lim) {
            break;
        }
        match w {
            0x00..=0x0F => ticks = ticks.saturating_add(w as usize + 1),
            0xF5 => eff_ad = genome.wt_note[i],
            0xF6 => eff_sr = genome.wt_note[i],
            0xFE => break,
            _ => {}
        }
    }
    (eff_ad, eff_sr)
}

/// Analytical, zero-extra-sample sustain-horizon extrapolation penalty for genuine steady /
/// bowed / held notes (e.g. `15–21 s` cello/organ notes trained on `1.10–2.50 s` buckets).
///
/// Prevents `S=0 + D=14/15` (`15–24 s` decay) patches from masquerading as flat sustained notes
/// inside short training windows while contributing `0.0` for short (`<= 0.45 s`) or naturally
/// decaying (piano/marimba/pluck) references.
pub fn compute_sustained_decay_extrapolation_penalty(
    ref_f: &AudioFeatures,
    genome: &SidGenome,
) -> f64 {
    let gate_f = ref_f.gate_frames;
    if gate_f < 2 {
        return 0.0;
    }
    let gate_sec = (gate_f as f64) / crate::sid_model::PAL_FPS;
    let dur_scale = ((gate_sec - 0.45) / 0.65).clamp(0.0, 1.0);
    if dur_scale <= 0.0 {
        return 0.0;
    }
    let r_early = (ref_f.sust_early_rms as f64).max(1e-4);
    let r_late = ref_f.sust_late_rms as f64;
    let loud_scale = ((r_late - 0.15) / 0.40).clamp(0.0, 1.0);
    if loud_scale <= 0.0 {
        return 0.0;
    }
    let hold_ratio = (r_late / r_early).clamp(0.0, 1.0);
    let steadiness = hold_ratio * hold_ratio * hold_ratio * loud_scale * dur_scale;
    if steadiness <= 1e-6 {
        return 0.0;
    }

    let (eff_ad, eff_sr) = resolve_effective_sustained_adsr(genome, Some(gate_f));
    let d_nibble = (eff_ad & 0x0F) as usize;
    let s_nibble = ((eff_sr >> 4) & 0x0F) as usize;
    if s_nibble == 15 {
        return 0.0;
    }

    // Reconstruct the exact sustain window midpoint separation used in `features.rs`
    // so slow-attack patches never underestimate `ref_decay_rate`.
    let att_end = (ref_f.rise_frame + 1).max(3).min(gate_f).max(1);
    let early_end = (att_end + 6).min(gate_f).max(att_end);
    let sust_start = early_end.max(2).min(gate_f - 1);
    let dt_sustain = (((gate_f.saturating_sub(sust_start)) as f64) * 0.5
        / crate::sid_model::PAL_FPS)
        .max(0.10);

    let t_ext = (gate_sec * 4.0).clamp(4.0, 10.0);
    let ref_decay_rate = -hold_ratio.max(0.01).ln() / dt_sustain;
    let ref_ext = r_late * (-ref_decay_rate * (t_ext - gate_sec).max(0.0)).exp();

    let s_level = (s_nibble as f64) / 15.0;
    let t_dec = MOS_DECAY_SEC[d_nibble];
    // 4.605 = ln(100) (~40 dB) conservative exponential fit over the full 255->0 MOS decay sweep.
    let cand_ext = s_level + (1.0 - s_level) * (-t_ext * 4.605 / t_dec).exp();

    let drop = (ref_ext - cand_ext).max(0.0);
    if drop <= 0.0 {
        return 0.0;
    }
    steadiness * (0.25 * drop + 1.2 * drop * drop)
}

/// Weighted average of `compute_genome_pitch_penalty` for secondary layers (`layers[1..]`)
/// so multi-layer tiers cannot hide non-octave pitch offsets or mid-note TEST-bit resets
/// inside auxiliary voices.
pub fn compute_extra_layers_pitch_penalty(
    ref_feats_list: &[AudioFeatures],
    extra_genomes: &[&SidGenome],
) -> f32 {
    if extra_genomes.is_empty() || ref_feats_list.is_empty() {
        return 0.0;
    }
    let mut sum = 0.0f64;
    let mut total_weight = 0.0f64;
    for rf in ref_feats_list {
        if rf.n_frames < 2 {
            continue;
        }
        let dur_weight = ((rf.gate_frames as f64 / 25.0).clamp(0.4, 3.0)).sqrt();
        let mut g_pen = 0.0f64;
        for &g in extra_genomes {
            g_pen += compute_genome_pitch_penalty_ex(rf, g, true);
        }
        sum += g_pen * dur_weight;
        total_weight += dur_weight;
    }
    if total_weight > 1e-6 { (sum / total_weight) as f32 } else { 0.0 }
}

/// Analytical vibrato-difference penalty used by GPU STFT-bank / analytic filter screening
/// where per-frame pitch tracking is skipped.
pub fn analytic_mix_vib_penalty(
    ref_f: &AudioFeatures,
    g: &SidGenome,
    multispeed: u8,
    gate_sec_opt: Option<f64>,
) -> f32 {
    let has_stbl = g.has_vib != 0 || g.vibdelay > 0;
    let tick_fps = PAL_FPS * (multispeed.max(1) as f64);
    let span_sec = if ref_f.n_frames > 0 {
        (ref_f.n_frames as f64) / PAL_FPS
    } else {
        gate_sec_opt.unwrap_or_else(|| (ref_f.gate_frames as f64) / PAL_FPS)
    }
    .max(gate_sec_opt.unwrap_or(0.0))
    .max(0.05);
    let vib_delay_sec = if g.vibdelay > 1 {
        (g.vibdelay as f64 - 1.0) / tick_fps
    } else {
        0.0
    };
    let active_sec = (span_sec - vib_delay_sec).max(0.0);
    let active_frac = (active_sec / (span_sec * 0.65).max(0.05)).clamp(0.0, 1.0);

    let (
        cand_sust_vib,
        cand_max_win_vib,
        cand_late_vib,
        cand_fast_vib,
        cand_p95_dev,
        cand_rate_hz,
    ) = if has_stbl && active_frac > 0.05 {
        let vib_cmp = (g.vib_cmp & 0x7E) as f64;
        let vib_shift = g.vib_shift.clamp(2, 7) as u32;
        let half_ticks = vib_cmp + 2.0;
        let rate_hz = tick_fps / (2.0 * half_ticks);
        let peak_cents = 50.0 * half_ticks / ((1u32 << vib_shift) as f64);
        let rms_cents = (0.573 * peak_cents * active_frac.sqrt()).min(240.0);
        let p95_dev = (0.95 * peak_cents * active_frac.sqrt()).min(240.0);
        if (1.8..=9.0).contains(&rate_hz) {
            let win_frac = (active_sec / 0.24).clamp(0.0, 1.0);
            let max_win = (0.573 * peak_cents * win_frac.sqrt()).min(240.0).max(rms_cents);
            let late_frac = ((span_sec - vib_delay_sec.max(span_sec * 0.5)) / (span_sec * 0.5).max(0.05))
                .clamp(0.0, 1.0);
            let late_vib = (0.573 * peak_cents * late_frac.sqrt()).min(240.0);
            (rms_cents, max_win, late_vib, 0.0, p95_dev, rate_hz)
        } else if rate_hz > 9.0 && rate_hz <= 24.0 {
            (0.0, 0.0, 0.0, rms_cents, p95_dev, rate_hz)
        } else {
            (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)
        }
    } else {
        (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)
    };

    let ref_sust = ref_f.sust_vib_cents as f64;
    let vib_active = ref_sust > 0.0
        || cand_sust_vib > 0.0
        || ref_f.max_win_vib_cents > 0.0
        || cand_max_win_vib > 0.0
        || ref_f.p95_pitch_dev_cents > 0.0
        || cand_p95_dev > 0.0;
    if !vib_active {
        return 0.0;
    }

    let base_v = ((ref_sust - cand_sust_vib) / 18.0).powi(2);
    let base_ex = ((cand_sust_vib - ref_sust - 3.0).max(0.0) / 8.0).powi(2) * 1.5;
    let win_ex = ((cand_max_win_vib - ref_f.max_win_vib_cents as f64 - 3.5).max(0.0) / 8.0).powi(2) * 1.5;
    let win_diff = (((ref_f.max_win_vib_cents as f64) - cand_max_win_vib) / 20.0).powi(2) * 0.5;
    let late_ex = ((cand_late_vib - ref_f.late_vib_cents as f64 - 3.0).max(0.0) / 8.0).powi(2) * 1.4;
    let pdev_ex = ((cand_p95_dev - ref_f.p95_pitch_dev_cents as f64 - 5.0).max(0.0) / 12.0).powi(2) * 1.4;
    let fast_ex = ((cand_fast_vib - ref_f.fast_vib_cents as f64 - 2.0).max(0.0) / 6.0).powi(2) * 2.5;
    let fast_sym = (((ref_f.fast_vib_cents as f64) - cand_fast_vib) / 15.0).powi(2) * 0.3;
    let rate_match = if ref_sust >= 6.0 {
        if cand_sust_vib >= 6.0 {
            let lr = (((cand_rate_hz + 0.5) / (ref_f.vib_rate_hz as f64 + 0.5)).log2()) / 0.45;
            lr * lr * 0.8
        } else {
            let mv = (ref_sust - cand_sust_vib) / 10.0;
            mv * mv * 0.8
        }
    } else {
        0.0
    };
    (0.22 * (base_v + base_ex + win_ex + win_diff + late_ex + pdev_ex + fast_ex + fast_sym + rate_match)) as f32
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sid_model::SidGenome;

    fn gen_fm_vibrato(sr: u32, dur_sec: f64, f0_hz: f64, vib_rate_hz: f64, depth_cents: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut out = Vec::with_capacity(n);
        let mut phase = 0.0_f64;
        for i in 0..n {
            let t = i as f64 / sr as f64;
            let ct = depth_cents * (std::f64::consts::TAU * vib_rate_hz * t).sin();
            let f = f0_hz * 2.0_f64.powf(ct / 1200.0);
            phase += std::f64::consts::TAU * f / sr as f64;
            out.push(0.45 * phase.sin() as f32);
        }
        out
    }

    #[test]
    fn audio_features_flags_gate_pitch_tick_flux_and_fast_f1_cleanly() {
        let sr = 48_000_u32;
        // Signal with 6 Hz FM vibrato + alternating harmonic timbre on alternate 20 ms ticks
        let hop = (sr as f64 / PAL_FPS).round() as usize;
        let mut wav = gen_fm_vibrato(sr, 1.0, 440.0, 6.0, 35.0);
        for (i, s) in wav.iter_mut().enumerate() {
            let tick = i / hop;
            if tick % 2 == 1 {
                let t = i as f64 / sr as f64;
                *s = 0.7 * *s + 0.35 * (std::f64::consts::TAU * 1320.0 * t).sin() as f32;
            }
        }

        let f_full = compute_audio_features_with_flags(&wav, sr, 69, Some(0.90), 1.0, RESID_PATCH_FLAG_IS_REF);
        assert!(f_full.sust_vib_cents > 12.0, "full features must measure vibrato: {}", f_full.sust_vib_cents);
        assert!(f_full.vib_rate_hz > 3.0, "full features must measure vib_rate_hz: {}", f_full.vib_rate_hz);
        assert!(f_full.tick_spec_flux > 0.05, "full features must measure tick_spec_flux: {}", f_full.tick_spec_flux);
        assert!(f_full.sust_acf > 0.5, "full features must measure sust_acf: {}", f_full.sust_acf);

        let f_pitch_static = compute_audio_features_with_flags(
            &wav,
            sr,
            69,
            Some(0.90),
            1.0,
            RESID_PATCH_FLAG_PITCH_STATIC,
        );
        assert_eq!(f_pitch_static.sust_vib_cents, 0.0);
        assert_eq!(f_pitch_static.vib_rate_hz, 0.0);
        assert_eq!(f_pitch_static.max_win_vib_cents, 0.0);
        assert_eq!(f_pitch_static.tonal_strength, 0.0);
        assert!(f_pitch_static.tick_spec_flux > 0.05, "PITCH_STATIC alone must still compute tick_spec_flux");

        let f_skip_flux = compute_audio_features_with_flags(
            &wav,
            sr,
            69,
            Some(0.90),
            1.0,
            RESID_PATCH_FLAG_SKIP_TICK_FLUX,
        );
        assert_eq!(f_skip_flux.tick_spec_flux, 0.0);
        assert!(f_skip_flux.sust_vib_cents > 12.0, "SKIP_TICK_FLUX must still compute vibrato");

        let f_fast_f1 = compute_audio_features_with_flags(
            &wav,
            sr,
            69,
            Some(0.90),
            1.0,
            RESID_PATCH_FLAG_FAST_F1,
        );
        assert_eq!(f_fast_f1.sust_vib_cents, 0.0);
        assert_eq!(f_fast_f1.tick_spec_flux, 0.0);
        assert_eq!(f_fast_f1.early_acf, 0.0);
        assert_eq!(f_fast_f1.sust_acf, 0.0);
    }

    #[test]
    fn roughness_and_vib_rate_metrics_scale_with_am_beating_and_drive_patch_loss() {
        let sr = 48_000_u32;
        let len = sr as usize;

        // Clean steady 440 Hz tone vs heavy 22 Hz AM modulated / beating tone
        let clean: Vec<f32> = (0..len)
            .map(|i| 0.45 * (std::f64::consts::TAU * 440.0 * (i as f64) / (sr as f64)).sin() as f32)
            .collect();
        let rough_am: Vec<f32> = (0..len)
            .map(|i| {
                let t = i as f64 / sr as f64;
                let env = 0.55 + 0.45 * (std::f64::consts::TAU * 22.0 * t).sin();
                (0.45 * env * (std::f64::consts::TAU * 440.0 * t).sin()) as f32
            })
            .collect();
        let rough_beat: Vec<f32> = (0..len)
            .map(|i| {
                let t = i as f64 / sr as f64;
                0.28 * ((std::f64::consts::TAU * 440.0 * t).sin() + (std::f64::consts::TAU * 468.0 * t).sin()) as f32
            })
            .collect();

        let fc = compute_audio_features(&clean, sr, 69, Some(0.90), 1.0);
        let fa = compute_audio_features(&rough_am, sr, 69, Some(0.90), 1.0);
        let fb = compute_audio_features(&rough_beat, sr, 69, Some(0.90), 1.0);

        assert!(fa.amp_roughness > fc.amp_roughness * 3.0, "AM modulation must raise amp_roughness: am={}, clean={}", fa.amp_roughness, fc.amp_roughness);
        assert!(fb.spec_roughness > fc.spec_roughness * 20.0 + 0.02, "440+468 Hz beating must raise spec_roughness: beat={}, clean={}", fb.spec_roughness, fc.spec_roughness);
        assert!(fb.amp_roughness > fc.amp_roughness * 2.0, "beating must raise amp_roughness: beat={}, clean={}", fb.amp_roughness, fc.amp_roughness);

        // Self-loss is ~0, while rough candidate against clean reference has substantial loss
        let g = SidGenome {
            ad: 0x08,
            sr: 0xF0,
            wt_len: 1,
            wt_wave: [0x11; 16],
            ..Default::default()
        };
        let loss_self = compute_patch_loss(std::slice::from_ref(&fc), std::slice::from_ref(&fc), &g, &[1.0], 1.0);
        let loss_am = compute_patch_loss(std::slice::from_ref(&fc), &[fa], &g, &[1.0], 1.0);
        let loss_beat = compute_patch_loss(std::slice::from_ref(&fc), &[fb], &g, &[1.0], 1.0);
        assert!(loss_self < 0.05, "identical features must have near-zero patch loss, got {loss_self}");
        assert!(loss_am > loss_self + 0.5, "excess amp_roughness must raise patch loss: am={loss_am}, self={loss_self}");
        assert!(loss_beat > loss_self + 0.5, "excess spec/amp roughness must raise patch loss: beat={loss_beat}, self={loss_self}");

        // Vib-rate accuracy on 5.5 Hz FM vibrato
        let vib55 = gen_fm_vibrato(sr, 1.2, 440.0, 5.5, 32.0);
        let fv = compute_audio_features(&vib55, sr, 69, Some(1.10), 1.0);
        assert!((fv.vib_rate_hz - 5.5).abs() < 1.2, "expected vib_rate_hz ~5.5 Hz, got {}", fv.vib_rate_hz);
        assert!(fv.sust_vib_cents > 15.0);
    }

    #[test]
    fn resolve_effective_sustained_adsr_respects_f5_f6_max_ticks_and_fe_stop() {
        let mut g = SidGenome {
            ad: 0x14,
            sr: 0xA4,
            wt_len: 7,
            ..Default::default()
        };
        // Tick 0: 0xF5 sets AD=0x28, wait 0x03 (4 ticks total) -> ticks=4
        // Then 0xF6 sets SR=0xF5 -> at tick 4
        // Wait 0x05 (6 ticks total) -> ticks=10
        // Then 0xF5 sets AD=0x99 -> at tick 10
        // Then 0xFE stop, followed by 0xF6 SR=0x00 (must be ignored after 0xFE)
        g.wt_wave[0] = 0xF5;
        g.wt_note[0] = 0x28;
        g.wt_wave[1] = 0x03; // +4 ticks
        g.wt_wave[2] = 0xF6;
        g.wt_note[2] = 0xF5;
        g.wt_wave[3] = 0x05; // +6 ticks (total 10)
        g.wt_wave[4] = 0xF5;
        g.wt_note[4] = 0x99;
        g.wt_wave[5] = 0xFE;
        g.wt_wave[6] = 0xF6;
        g.wt_note[6] = 0x00;

        // No max_ticks: executes up to 0xFE -> AD=0x99, SR=0xF5
        assert_eq!(resolve_effective_sustained_adsr(&g, None), (0x99, 0xF5));
        // max_ticks = Some(4): stops once ticks >= 4 (before index 2 0xF6) -> AD=0x28, SR=0xA4
        assert_eq!(resolve_effective_sustained_adsr(&g, Some(4)), (0x28, 0xA4));
        // max_ticks = Some(6): processes index 2 (ticks=4 < 6), stops at index 4 (ticks=10 >= 6) -> AD=0x28, SR=0xF5
        assert_eq!(resolve_effective_sustained_adsr(&g, Some(6)), (0x28, 0xF5));
        // max_ticks = Some(15): reaches 0xFE -> AD=0x99, SR=0xF5
        assert_eq!(resolve_effective_sustained_adsr(&g, Some(15)), (0x99, 0xF5));
    }

    #[test]
    fn headroom_att_lag_respects_slow_reference_attack() {
        let dummy = vec![0.25_f32; 4096];
        let mut rf_fast = compute_audio_features(&dummy, 24_000, 60, Some(0.18), 1.0);
        rf_fast.gate_frames = 9; // 180 ms short gate
        rf_fast.onset_rise_ms = 5.0;
        rf_fast.raw_peak = 0.5;
        rf_fast.raw_rms = 0.2;

        let mut rf_slow = rf_fast.clone();
        rf_slow.onset_rise_ms = 122.5; // warm pad on short gate (gm_089)

        let mut cf = rf_fast.clone();
        cf.env_peak = 1.0;
        cf.raw_peak = 0.5;
        cf.raw_rms = 0.2;

        // gatetimer = 0x40 disables gate-timer cut -> eff_gate_ms = 180 ms
        let g_a8 = SidGenome {
            ad: 0x8D, // 100 ms
            gatetimer: 0x40,
            ..Default::default()
        };
        let g_a9 = SidGenome {
            ad: 0x9D, // 250 ms
            gatetimer: 0x40,
            ..Default::default()
        };

        // Fast ref keeps the exact 0.30 threshold penalty for A=8 (100/180 = 0.556).
        let fast_a8 = eval_headroom_loss(&rf_fast, &cf, &g_a8, 0.4, 5.0);
        assert!(
            fast_a8 > 0.25,
            "Fast reference must keep att_lag penalty at A=8 on short gate, got {fast_a8}"
        );

        // Slow-attack ref (122.5/180 = 0.681) must NOT penalize A=8 (100/180 = 0.556).
        let slow_a8 = eval_headroom_loss(&rf_slow, &cf, &g_a8, 0.4, 5.0);
        assert!(
            slow_a8.abs() < 1e-6,
            "Slow pad reference must not penalize matching A=8 attack, got {slow_a8}"
        );

        // A=9 (250 ms) still exceeds even a slow short-gate reference and stays penalized.
        let slow_a9 = eval_headroom_loss(&rf_slow, &cf, &g_a9, 0.4, 5.0);
        assert!(
            slow_a9 > 1.5,
            "A=9 (250 ms) must still be penalized on 180 ms short gate, got {slow_a9}"
        );

        // Long gate (1.0 s): max_att_frac stays 0.30 for both fast and slow refs (zero scale shift).
        rf_fast.gate_frames = 50;
        rf_slow.gate_frames = 50;
        let long_fast = eval_headroom_loss(&rf_fast, &cf, &g_a8, 0.4, 5.0);
        let long_slow = eval_headroom_loss(&rf_slow, &cf, &g_a8, 0.4, 5.0);
        assert!((long_fast - long_slow).abs() < 1e-12);
    }
}
