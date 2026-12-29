use super::*;

pub(super) fn set_wt_rows(g: &mut SidGenome, rows: &[(u8, u8)]) {
    set_wt_rows_with_loop(g, rows, -1);
}

pub(super) fn set_wt_rows_with_loop(g: &mut SidGenome, rows: &[(u8, u8)], wt_loop: i8) {
    let n = rows.len().min(16);
    g.wt_len = n as u8;
    g.wt_loop = if wt_loop >= 0 && (wt_loop as usize) < n {
        wt_loop
    } else {
        -1
    };
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, note)) in rows[..n].iter().enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = note;
    }
}

#[inline]
pub(super) fn safe_setsr_max_s(base_s: u8) -> u8 {
    // Matches `min_s_floor` in sid_model.rs (`(base_s / 2).clamp(1, 4)` when `base_s >= 2`),
    // guaranteeing `s_cmd <= scaled_s_idx` across all playback velocities (no SID ADSR wrap-to-zero).
    if base_s >= 2 {
        (base_s / 2).min(4)
    } else {
        0
    }
}

pub(super) fn clamp_cmd_setsr_invariant(g: &mut SidGenome) {
    let safe_max_s = safe_setsr_max_s((g.sr >> 4) & 0x0F);
    let n = (g.wt_len as usize).min(16);
    let mut loop_has_adsr_cmd = false;
    let loop_start = if g.wt_loop >= 0 {
        Some(g.wt_loop as usize)
    } else {
        None
    };

    for i in 0..n {
        let w = g.wt_wave[i];
        if w == 0xF6 {
            let s_cmd = (g.wt_note[i] >> 4) & 0x0F;
            let r_cmd = g.wt_note[i] & 0x0F;
            if s_cmd > safe_max_s {
                g.wt_note[i] = (safe_max_s << 4) | r_cmd;
            }
        }
        if (w == 0xF5 || w == 0xF6) && loop_start.is_some_and(|ls| i >= ls) {
            loop_has_adsr_cmd = true;
        }
    }

    if loop_has_adsr_cmd {
        g.wt_loop = -1;
    }
}

pub(super) fn merge_consecutive_delays(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    if n < 2 {
        return;
    }
    let mut merged: Vec<(u8, u8)> = Vec::with_capacity(n);
    let mut old_to_new: [usize; 16] = [0; 16];
    let mut i = 0usize;
    while i < n {
        let w = g.wt_wave[i];
        let note = g.wt_note[i];
        old_to_new[i] = merged.len();
        if (0x01..=0x0F).contains(&w) {
            let mut sum = w as u16;
            let mut j = i + 1;
            while j < n && (0x01..=0x0F).contains(&g.wt_wave[j]) && g.wt_note[j] == 0x80 {
                old_to_new[j] = merged.len();
                sum += g.wt_wave[j] as u16;
                j += 1;
            }
            let mut first = true;
            while sum > 15 {
                merged.push((15, if first { note } else { 0x80 }));
                first = false;
                sum -= 15;
            }
            merged.push((sum as u8, if first { note } else { 0x80 }));
            i = j;
        } else {
            merged.push((w, note));
            i += 1;
        }
    }
    if merged.len() != n {
        let new_loop = if g.wt_loop >= 0 && (g.wt_loop as usize) < n {
            old_to_new[g.wt_loop as usize] as i8
        } else {
            g.wt_loop
        };
        set_wt_rows_with_loop(g, &merged, new_loop);
    }
}

pub(super) fn simplify_wavetable(g: &mut SidGenome) {
    merge_consecutive_delays(g);
    let len = (g.wt_len as usize).min(16);
    if g.wt_loop >= 0 && (g.wt_loop as usize) >= len {
        g.wt_loop = -1;
    }
    if g.wt_loop >= 0 {
        // Pure waveform/shimmer/re-gate loops (no non-zero pitch offset, no portamento,
        // no absolute noise freq anywhere in the WT) must use 0x80 ("unchanged") instead
        // of 0x00 so GT2 does not reset ch.freq / ch.vibtime on every loop cycle.
        let ls = g.wt_loop as usize;
        let has_pitch_logic = (0..len).any(|i| {
            let w = g.wt_wave[i];
            let n = g.wt_note[i];
            matches!(w, 0xF1..=0xF3) || (w < 0xF0 && n != 0x00 && n != 0x80)
        });
        if !has_pitch_logic {
            for i in ls..len {
                if g.wt_wave[i] < 0xF0 && g.wt_note[i] == 0x00 {
                    g.wt_note[i] = 0x80;
                }
            }
        }
        return;
    }
    while g.wt_len > 1 {
        let len = g.wt_len as usize;
        let w_last = g.wt_wave[len - 1];
        let n_last = g.wt_note[len - 1];
        let w_prev = g.wt_wave[len - 2];
        let n_prev = g.wt_note[len - 2];
        if (w_last >= 0x10 && w_last == w_prev && (n_last == n_prev || n_last == 0x80))
            || (w_last <= 0x0F && n_last == 0x80)
        {
            g.wt_wave[len - 1] = 0;
            g.wt_note[len - 1] = 0;
            g.wt_len -= 1;
        } else {
            break;
        }
    }
    crate::sid_model::enforce_explicit_waveform_invariant(g, 0x41);
}

pub fn generate_coarse_sweep_candidates_ex(
    seed_genome: &SidGenome,
    multispeed: i32,
    opts: &SearchOptions,
) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut candidates = vec![*seed_genome];

    let seed_off0 = if seed_genome.wt_len > 0 && seed_genome.wt_note[0] < 0x80 {
        seed_genome.wt_note[0]
    } else {
        0x00
    };

    let d3 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d6 = ((6.0 * ms_scale).round() as i32).clamp(1, 15) as u8;

    let mut wt_archetypes: Vec<Vec<(u8, u8)>> = vec![
        vec![(0x21, 0x00)],
        vec![(0x41, 0x00)],
        vec![(0x11, 0x00)],
        vec![(0x51, 0x00)],
        vec![(0x41, seed_off0), (0x21, 0x00)],
        vec![(0x51, seed_off0), (0x21, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x51, 0x00), (d6, 0x80), (0x21, 0x00)],
        vec![(0x11, 0x00), (d3, 0x80), (0x41, 0x00), (d5, 0x80), (0x61, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x21, 0x00)],
        // Membran- / Pauken-Pitch-Drops (ohne Loop)
        vec![(0x81, 0xA4), (0x11, 12), (0x11, 5), (0x11, 0)],
        vec![(0x11, 12), (0x11, 7), (0x11, 3), (0x11, 0)],
        vec![(0x81, 0x9C), (0x21, 7), (0x11, 0)],
        vec![(0x11, 5), (0x11, 2), (0x11, 0)],
        // Oktav- & Orgel-Fußlagen-Sustain (+12 = 4', +19 = 2 2/3' Nazard, +24 = 2' Piccolo) + Percussive-Organ-Attack
        vec![(0x11, 0x0C)],
        vec![(0x11, 0x18)],
        vec![(0x11, 0x13)],
        vec![(0x41, 0x13), (d3, 0x80), (0x11, 0x00)],
        // RingMod-Glocken & Bell-Pluck
        vec![(0x15, 0x00)],
        vec![(0x15, 0x0C), (d3, 0x80), (0x11, 0x0C)],
        vec![(0x15, 0x18), (d3, 0x80), (0x11, 0x00)],
        // Reines Sustain-Noise (immer aktiv, z.B. Reverse Cymbal, Breath Noise, Seashore, Gunshot)
        vec![(0x81, 0xC8)],
        vec![(0x81, 0xA8)],
        // Combo-1V-Hybrid-Morph (harter Pluck/Attack -> gehaltener weicher Body per 0xF6 SETSR)
        vec![(0x41, 0x00), (d5, 0x80), (0xF6, 0xC8), (0x11, 0x00)],
        vec![(0x21, 0x0C), (d4, 0x80), (0xF6, 0xB8), (0x41, 0x00)],
    ];
    if seed_genome.wt_len > 0 && seed_genome.wt_wave[0] == 0x81 {
        wt_archetypes.push(vec![(0x81, 0x9C)]);
        wt_archetypes.push(vec![(0x81, 0xAE)]);
        wt_archetypes.push(vec![(0x81, 0xC0)]);
        wt_archetypes.push(vec![(0x81, 0xD0)]);
    }
    if ms >= 2 || opts.allow_noise_chiff_crisp != 0 {
        wt_archetypes.push(vec![(0x81, 0xD6), (0x21, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD4), (0x11, 0x00), (d4, 0x80), (0x21, 0x00)]);
    }
    if ms >= 4 {
        wt_archetypes.push(vec![(0x81, 0xDA), (0x41, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD8), (0x11, 0x00), (d3, 0x80), (0x21, 0x00)]);
    }
    // Continuous pitch-glide archetypes (Bird Tweet / synth FX / scoops)
    let glide_spd = ((24.0 / ms_scale).round() as i32).clamp(2, 120) as u8;
    wt_archetypes.push(vec![(0x11, 0x00), (0xF1, glide_spd)]);
    wt_archetypes.push(vec![(0x21, 0x00), (0xF2, glide_spd)]);
    if opts.enable_wave_alternation != 0 {
        // Octave/fifth shimmer for Drawbar/Rock Organ & metallic bells
        wt_archetypes.push(vec![(0x11, 0x00), (0x41, 12)]);
        wt_archetypes.push(vec![(0x21, 0x00), (0x11, 7)]);
        wt_archetypes.push(vec![(0x15, 0x00), (0x11, 12)]);
    }

    let pw_archetypes: [(u16, u8, i8, u8, u8); 5] = [
        (0x0740, 0, 0, ((32.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((6.0 / ms_scale).round() as i32).max(1) as u8),
        (
            0x0580,
            ((8.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((16.0 / ms_scale).round() as i32).max(1) as i8,
            ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((10.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (
            0x0380,
            ((6.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((20.0 / ms_scale).round() as i32).max(1) as i8,
            ((24.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((14.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (0x0240, 0, 0, ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((10.0 / ms_scale).round() as i32).max(1) as u8),
        (0x0400, 0, 0, 0, 0),
    ];

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let env_archetypes: [(u8, u8, u8, u8); 10] = [
        (seed_genome.ad, seed_genome.sr, seed_genome.gatetimer, seed_genome.firstwave),
        (0x06, 0x28, gt_hr, 0x09),
        (0x08, 0x29, gt_hr, 0xFF),
        (0x09, 0x5A, gt_hr, 0x09),
        (0x14, 0xB8, gt_hr, 0xFF),
        (0x28, 0xD8, gt_hr, 0xFF),
        (0x48, 0xE8, gt_nohr, 0xFF),
        (0x78, 0xF8, gt_nohr, 0xFF),
        (0x98, 0xF8, gt_nohr, 0xFF),
        (0xB0, 0xF2, gt_nohr, 0xFF),
    ];

    for wt_seq in &wt_archetypes {
        let uses_p_seq = wt_seq.iter().any(|&(w, _)| (0x40..0xE0).contains(&w) && (w & 0x40) != 0);
        let (pw_i, att_t, att_d, lfo_t, lfo_s) = if uses_p_seq {
            pw_archetypes[1]
        } else {
            pw_archetypes[0]
        };
        let is_morph = wt_seq.len() >= 3;
        let has_setsr = wt_seq.iter().any(|&(w, _)| w == 0xF6);
        let envs_for_wt: &[usize] = if is_morph && has_setsr {
            &[0, 4, 5, 6]
        } else if is_morph {
            &[0, 1, 4, 6]
        } else {
            &[0, 1, 2, 3, 4, 5, 6, 7, 8, 9]
        };
        for &ei in envs_for_wt {
            let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
            let mut cand = *seed_genome;
            cand.ad = ad_val;
            cand.sr = sr_val;
            cand.gatetimer = gt_val;
            cand.firstwave = fw_val;
            set_wt_rows(&mut cand, wt_seq);
            cand.pt_init = pw_i;
            cand.pt_att_ticks = att_t;
            cand.pt_att_delta = att_d;
            cand.pt_lfo_ticks = lfo_t;
            cand.pt_lfo_speed = lfo_s;
            sanitize_pulsetable(&mut cand);
            enforce_nohr_noise_invariant(&mut cand, ms);
            simplify_wavetable(&mut cand);
            candidates.push(cand);
        }
    }

    let extra_wts: [&[(u8, u8)]; 2] = [&[(0x41, 0x00)], &[(0x51, 0x00), (0x41, 0x00)]];
    for pw_spec in &pw_archetypes[2..] {
        for wt_seq in &extra_wts {
            for &ei in &[1usize, 4usize] {
                let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
                let mut cand = *seed_genome;
                cand.ad = ad_val;
                cand.sr = sr_val;
                cand.gatetimer = gt_val;
                cand.firstwave = fw_val;
                set_wt_rows(&mut cand, wt_seq);
                cand.pt_init = pw_spec.0;
                cand.pt_att_ticks = pw_spec.1;
                cand.pt_att_delta = pw_spec.2;
                cand.pt_lfo_ticks = pw_spec.3;
                cand.pt_lfo_speed = pw_spec.4;
                sanitize_pulsetable(&mut cand);
                candidates.push(cand);
            }
        }
    }

    let mut seen = HashSet::new();
    let mut unique = Vec::with_capacity(candidates.len());
    for c in candidates {
        let k = genome_cache_key(&c, 1, ms);
        if seen.insert(k) {
            unique.push(c);
        }
    }
    unique
}

/// Strips leading digital silence / attack pre-roll (up to 45 ms below -46 dB of global peak)
/// from a reference waveform while retaining a 1 ms lead-in.
pub fn trim_preroll_silence(wav: &[f32], sr: u32) -> &[f32] {
    if wav.len() < 64 || sr == 0 {
        return wav;
    }
    let max_abs = wav.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if max_abs < 1e-5 {
        return wav;
    }
    let thresh = max_abs * 0.005;
    let max_trim = ((0.045 * sr as f64).round() as usize).min(wav.len().saturating_sub(64));
    let mut first_idx = None;
    for (i, &v) in wav[..max_trim].iter().enumerate() {
        if v.abs() >= thresh {
            first_idx = Some(i);
            break;
        }
    }
    let trim_start = match first_idx {
        Some(idx) => {
            let lead = (0.001 * sr as f64).round() as usize;
            idx.saturating_sub(lead)
        }
        None => max_trim,
    };
    if trim_start == 0 || wav.len().saturating_sub(trim_start) < 64 {
        wav
    } else {
        &wav[trim_start..]
    }
}

/// Phase-0 analytic SID ADSR envelope pre-solver using cycle-exact `EnvelopeGeneratorFp::clock_n`
/// (~180 coarse combinations, zero oscillator/FFT work, < 0.5 ms). Returns Top-6 `(ad, sr)` pairs.
pub(super) fn solve_adsr_envelope_f0(
    ref_f: &AudioFeatures,
    gate_sec: f64,
    _sr: u32,
    is_6581: bool,
    _multispeed: i32,
) -> Vec<(u8, u8)> {
    let n_frames = ref_f.rms.len().min(75);
    if n_frames < 4 {
        return Vec::new();
    }
    let gate_f = ((gate_sec * PAL_FPS).round() as usize).clamp(2, n_frames.saturating_sub(1));

    let target_att_ms = (ref_f.onset_rise_ms as f64) * 1.35;
    let mut a_est = 0u8;
    let mut best_att_diff = f64::INFINITY;
    for a in 0u8..=11u8 {
        let diff = (SID_ATT_MS_TBL[a as usize] - target_att_ms).abs();
        if diff < best_att_diff {
            best_att_diff = diff;
            a_est = a;
        }
    }
    let s_est = (ref_f.sust_late_rms * 15.0).round().clamp(0.0, 15.0) as u8;
    let s_db = if ref_f.sust_late_rms < 0.35 {
        (ref_f.sust_late_rms.max(0.0).sqrt() * 15.0).round().clamp(1.0, 15.0) as u8
    } else {
        s_est
    };
    let r_est: u8 = if ref_f.rel_late_rms < 0.05 {
        if ref_f.rel_rms < 0.10 { 3 } else { 5 }
    } else if ref_f.rel_late_rms < 0.20 {
        if ref_f.rel_rms < 0.35 { 6 } else { 8 }
    } else if ref_f.rel_late_rms < 0.45 {
        9
    } else {
        10
    };

    let mut a_grid = Vec::with_capacity(4);
    for a in [0u8, a_est.saturating_sub(1), a_est, (a_est + 1).min(11), (a_est + 3).min(11)] {
        if !a_grid.contains(&a) {
            a_grid.push(a);
            if a_grid.len() >= 4 {
                break;
            }
        }
    }
    let d_grid = [1u8, 4, 7, 10, 13];
    let mut s_grid = Vec::with_capacity(3);
    for s in [s_est, s_db, s_est.saturating_sub(3), (s_est + 3).min(15), 0u8] {
        if !s_grid.contains(&s) {
            s_grid.push(s);
            if s_grid.len() >= 3 {
                break;
            }
        }
    }
    let mut r_grid = Vec::with_capacity(3);
    for r in [r_est, r_est.saturating_sub(2).max(1), (r_est + 3).min(15), 2, 6, 10] {
        if !r_grid.contains(&r) {
            r_grid.push(r);
            if r_grid.len() >= 3 {
                break;
            }
        }
    }

    let cycles_per_frame = (985_248.6f64 / PAL_FPS).round() as i32;
    let mut env = EnvelopeGeneratorFp::new(is_6581);
    let mut trace = vec![0.0f32; n_frames];
    let mut scored: Vec<(f32, u8, u8)> =
        Vec::with_capacity(a_grid.len() * d_grid.len() * s_grid.len() * r_grid.len());

    for &a in &a_grid {
        for &d in &d_grid {
            let ad = (a << 4) | d;
            for &s in &s_grid {
                for &r in &r_grid {
                    let sr_byte = (s << 4) | r;
                    env.reset();
                    env.write_attack_decay(ad);
                    env.write_sustain_release(sr_byte);
                    env.write_control_reg(0x01);

                    let mut peak = 1e-4f32;
                    for (f, slot) in trace.iter_mut().enumerate() {
                        if f == gate_f {
                            env.write_control_reg(0x00);
                        }
                        env.clock_n(cycles_per_frame);
                        let v = (env.envelope_counter as f32) / 255.0;
                        *slot = v;
                        if v > peak {
                            peak = v;
                        }
                    }

                    let inv_peak = 1.0f32 / (peak * 0.96).max(1e-4);
                    let mut mse = 0.0f32;
                    for f in 0..n_frames {
                        let diff = (trace[f] * inv_peak) - ref_f.rms[f];
                        mse += diff * diff;
                    }
                    mse /= n_frames as f32;

                    let rel_len = n_frames.saturating_sub(gate_f);
                    let rel_err = if rel_len > 0 {
                        let rel_mean = trace[gate_f..n_frames]
                            .iter()
                            .map(|&v| v * inv_peak)
                            .sum::<f32>()
                            / (rel_len as f32);
                        let de = rel_mean - ref_f.rel_rms;
                        0.45 * de * de
                    } else {
                        0.0
                    };
                    let sust_idx = gate_f.saturating_sub(1);
                    let ds = (trace[sust_idx] * inv_peak) - ref_f.sust_late_rms;
                    let score = mse + rel_err + 0.35 * ds * ds;
                    scored.push((score, ad, sr_byte));
                }
            }
        }
    }

    scored.sort_by(|x, y| x.0.total_cmp(&y.0));
    let mut out = Vec::with_capacity(6);
    for (_, ad, sr_byte) in scored {
        if !out.contains(&(ad, sr_byte)) {
            out.push((ad, sr_byte));
            if out.len() >= 6 {
                break;
            }
        }
    }
    out
}

/// Generates strictly additive, analytically informed seed genomes from reference `AudioFeatures`
/// (ADSR estimation + Phase-0 envelope solver + harmonic-comb pulse-width estimator + waveform spectral profile).
pub fn generate_analytical_seeds(
    seed_genome: &SidGenome,
    ref_feats: &[AudioFeatures],
    multispeed: i32,
) -> Vec<SidGenome> {
    let dummy_samples: Vec<NoteSample> = ref_feats
        .iter()
        .map(|rf| NoteSample {
            midi_pitch: 60,
            gate_sec: ((rf.gate_frames as f32) / (PAL_FPS as f32)).max(0.15),
            velocity_dyn: 1.0,
        })
        .collect();
    generate_analytical_seeds_ex(seed_genome, &dummy_samples, ref_feats, 48_000, false, multispeed)
}

pub(super) fn generate_analytical_seeds_ex(
    seed_genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    sr: u32,
    is_6581: bool,
    multispeed: i32,
) -> Vec<SidGenome> {
    if ref_feats.is_empty() {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let n = ref_feats.len() as f32;

    let avg_rise_ms = ref_feats.iter().map(|f| f.onset_rise_ms).sum::<f32>() / n;
    let target_att_ms = (avg_rise_ms as f64) * 1.35;
    let mut a_est = 0u8;
    let mut best_att_diff = f64::INFINITY;
    for a in 0u8..=15u8 {
        let diff = (SID_ATT_MS_TBL[a as usize] - target_att_ms).abs();
        if diff < best_att_diff {
            best_att_diff = diff;
            a_est = a;
        }
    }

    let avg_sust = ref_feats.iter().map(|f| f.sust_late_rms).sum::<f32>() / n;
    let s_est = (avg_sust * 15.0).round().clamp(0.0, 15.0) as u8;
    let s_db = if avg_sust < 0.35 {
        (avg_sust.sqrt() * 15.0).round().clamp(1.0, 15.0) as u8
    } else {
        s_est
    };

    let avg_rel = ref_feats.iter().map(|f| f.rel_rms).sum::<f32>() / n;
    let avg_rel_late = ref_feats.iter().map(|f| f.rel_late_rms).sum::<f32>() / n;
    let r_est: u8 = if avg_rel_late < 0.05 {
        if avg_rel < 0.10 { 3 } else { 5 }
    } else if avg_rel_late < 0.20 {
        if avg_rel < 0.35 { 6 } else { 8 }
    } else if avg_rel_late < 0.45 {
        9
    } else {
        10
    };

    let avg_sust_early = ref_feats.iter().map(|f| f.sust_early_rms).sum::<f32>() / n;
    let drop = (1.0 - avg_sust_early).clamp(0.0, 1.0);
    let d_est = (10.0 - drop * 6.0).round().clamp(4.0, 10.0) as u8;

    let mut harm_weights = [0.0f32; 16];
    let mut sum_hw = 0.0f32;
    for (i, slot) in harm_weights.iter_mut().enumerate() {
        let w = 1.0 / ((i + 1) as f32).sqrt();
        *slot = w;
        sum_hw += w;
    }
    let mean_hw = sum_hw / 16.0;
    for w in &mut harm_weights {
        *w /= mean_hw;
    }

    let mut h_ref = [0.0f32; 16];
    for f in ref_feats {
        for i in 0..16 {
            h_ref[i] += 0.5 * (f.sust_harm_early[i] + f.sust_harm_late[i]);
        }
    }
    for v in &mut h_ref {
        *v /= n;
    }
    let h_norm = h_ref.iter().map(|x| x * x).sum::<f32>().sqrt().max(1e-6);

    let mut ranked_pw: Vec<(f32, u16)> = Vec::with_capacity(16);
    for k in 0..16 {
        let d = 0.08f32 + (k as f32) * ((0.50f32 - 0.08f32) / 15.0);
        let pw = ((d * 4095.0).round() as i32).clamp(0x0180, 0x0800) as u16;
        let mut p = [0.0f32; 16];
        let mut p_sq = 0.0f32;
        for i in 0..16 {
            let h = (i + 1) as f32;
            let raw = ((h * PI * d).sin().abs() / h) * 6.0;
            let val = raw.ln_1p() * harm_weights[i];
            p[i] = val;
            p_sq += val * val;
        }
        let p_norm = p_sq.sqrt().max(1e-6);
        let mut dist = 0.0f32;
        for i in 0..16 {
            let diff = (p[i] / p_norm) - (h_ref[i] / h_norm);
            dist += diff * diff;
        }
        ranked_pw.push((dist, pw));
    }
    ranked_pw.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    let pw_best1 = ranked_pw[0].1;
    let pw_best2 = ranked_pw
        .iter()
        .map(|x| x.1)
        .find(|&pw| (pw as i32 - pw_best1 as i32).abs() >= 0x0080)
        .unwrap_or(ranked_pw[1].1);

    let odd_sum = h_ref[0] + h_ref[2] + h_ref[4] + h_ref[6];
    let even_sum = h_ref[1] + h_ref[3] + h_ref[5] + h_ref[7];
    let odd_even_ratio = odd_sum / (even_sum + 1e-5);
    let mean_h2_6 = (h_ref[1] + h_ref[2] + h_ref[3] + h_ref[4] + h_ref[5]) / 5.0;
    let spectral_slope = h_ref[0] / (mean_h2_6 + 1e-5);
    let avg_centroid_drop = ref_feats.iter().map(|f| f.centroid_drop).sum::<f32>() / n;

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let lfo_t = ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8;
    let lfo_s = ((6.0 / ms_scale).round() as i32).clamp(1, 28) as u8;

    let make_seed = |wt: &[(u8, u8)], a: u8, d: u8, s: u8, r: u8, pw: u16, use_lfo: bool| -> SidGenome {
        let mut cand = *seed_genome;
        let a_c = a.min(11);
        let d_c = d.min(15);
        let s_c = s.min(15);
        let r_c = r.min(15);
        cand.ad = (a_c << 4) | d_c;
        cand.sr = (s_c << 4) | r_c;
        if a_c <= 2 {
            cand.gatetimer = gt_hr;
            cand.firstwave = 0x09;
        } else if a_c <= 4 {
            cand.gatetimer = gt_hr;
            cand.firstwave = 0xFF;
        } else {
            cand.gatetimer = gt_nohr;
            cand.firstwave = 0xFF;
        }
        set_wt_rows(&mut cand, wt);
        cand.pt_init = pw;
        cand.pt_att_ticks = 0;
        cand.pt_att_delta = 0;
        if use_lfo {
            cand.pt_lfo_ticks = lfo_t;
            cand.pt_lfo_speed = lfo_s;
        } else {
            cand.pt_lfo_ticks = 0;
            cand.pt_lfo_speed = 0;
        }
        sanitize_pulsetable(&mut cand);
        enforce_nohr_noise_invariant(&mut cand, ms);
        simplify_wavetable(&mut cand);
        clamp_cmd_setsr_invariant(&mut cand);
        cand
    };

    let mut seeds = Vec::with_capacity(8);
    // 1. Pure Pulse (0x41) at pw_best1 (static)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 2. Pure Pulse (0x41) at pw_best1 (gentle LFO + dB sustain)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_db, r_est, pw_best1, true));
    // 3. Pure Pulse (0x41) at pw_best2 (gentle LFO)
    seeds.push(make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best2, true));
    // 4. Triangle (0x11)
    seeds.push(make_seed(&[(0x11, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 5. Pulse+Tri (0x51) at pw_best1
    seeds.push(make_seed(&[(0x51, 0x00)], a_est.saturating_sub(1), d_est, s_est, r_est, pw_best1, true));
    // 6. Sawtooth (0x21)
    seeds.push(make_seed(&[(0x21, 0x00)], a_est, d_est, s_est, r_est, pw_best1, false));
    // 7. Saw+Pulse (0x61) at pw_best1
    seeds.push(make_seed(&[(0x61, 0x00)], (a_est + 1).min(15), d_est, s_est.saturating_sub(2), r_est, pw_best1, true));
    // 7b. Tri+Saw+Pulse (0x71)
    seeds.push(make_seed(&[(0x71, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
    // 7c. Analytical Vibrato seed if reference has vibrato
    let max_vib_cents = ref_feats.iter().map(|f| f.max_win_vib_cents).fold(0.0f32, f32::max);
    if max_vib_cents > 6.0 {
        let mut vib_g = make_seed(&[(0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true);
        let (vr_sum, vr_cnt) = ref_feats
            .iter()
            .filter(|f| f.vib_rate_hz > 0.5)
            .fold((0.0f64, 0usize), |(s, c), f| (s + f.vib_rate_hz as f64, c + 1));
        let rate = if vr_cnt > 0 { vr_sum / (vr_cnt as f64) } else { 5.5 };
        let eff_fps = 50.125 * ms_scale;
        let cmp = ((eff_fps / (2.0 * rate) - 2.0).round() as i32 & 0xFE).clamp(2, 0x7E);
        let sh = (((cmp / 2 + 1) as f64 * 100.0) / (max_vib_cents.max(4.0) as f64))
            .log2()
            .round() as i32;
        vib_g.has_vib = 1;
        vib_g.vibdelay = ((3.0 * ms_scale).round() as i32).clamp(1, 12) as u8;
        vib_g.vib_cmp = cmp as u8;
        vib_g.vib_shift = sh.clamp(2, 7) as u8;
        seeds.push(vib_g);
    }
    // 7c-bis. Analytical slow-swell ADSR seed for slow-bow / pad attacks (t90 >= 10 frames)
    let best_w_est = if spectral_slope >= 3.5 {
        0x11u8
    } else if odd_even_ratio < 1.35 && spectral_slope < 1.8 {
        0x21u8
    } else {
        0x41u8
    };
    let (t90_sum, t90_cnt) = ref_feats.iter().fold((0.0f64, 0usize), |(s, c), f| {
        let gf = f.gate_frames.min(f.rms.len());
        if gf > 0 {
            if let Some(idx) = f.rms[..gf].iter().position(|&v| v >= 0.90) {
                return (s + idx as f64, c + 1);
            }
        }
        (s, c)
    });
    if t90_cnt > 0 && (t90_sum / t90_cnt as f64) >= 10.0 {
        let t90_ms = (t90_sum / t90_cnt as f64) * (1000.0 / PAL_FPS);
        let mut a_swell = 8u8;
        let mut best_swell_diff = f64::INFINITY;
        for a in 8u8..=12u8 {
            let diff = (SID_ATT_MS_TBL[a as usize] - t90_ms).abs();
            if diff < best_swell_diff {
                best_swell_diff = diff;
                a_swell = a;
            }
        }
        let mut swell_g = make_seed(&[(best_w_est, 0x00)], a_swell, d_est, s_est, r_est, pw_best1, true);
        swell_g.ad = (a_swell << 4) | (swell_g.ad & 0x0F);
        seeds.push(swell_g);
    }
    // 7d. Analytical Onset-Noise/Chiff seed if reference has noisy attack
    let avg_flux = ref_feats.iter().map(|f| f.onset_post_flux_rms).sum::<f32>() / n;
    if avg_flux > 0.14 && a_est <= 2 {
        let d1_row = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        seeds.push(make_seed(&[(0x81, 0xD2), (d1_row, 0x80), (0x41, 0x00)], 0, d_est, s_est, r_est, pw_best1, false));
    }
    // 7e. Phase-0 analytic ADSR envelope pre-solver Top-6 pairs paired with estimated best waveform & PW
    let mid_i = ref_feats.len() / 2;
    let mid_gate = samples
        .get(mid_i)
        .map(|s| s.gate_sec as f64)
        .unwrap_or_else(|| ((ref_feats[mid_i].gate_frames as f64) / PAL_FPS).max(0.15));
    let f0_adsr_pairs = solve_adsr_envelope_f0(&ref_feats[mid_i], mid_gate, sr, is_6581, multispeed);
    let alt_w_est = if best_w_est == 0x41 { 0x21u8 } else { 0x41u8 };
    for (p_idx, &(ad_b, sr_b)) in f0_adsr_pairs.iter().enumerate() {
        let a = (ad_b >> 4) & 0x0F;
        let d = ad_b & 0x0F;
        let s = (sr_b >> 4) & 0x0F;
        let r = sr_b & 0x0F;
        seeds.push(make_seed(&[(best_w_est, 0x00)], a, d, s, r, pw_best1, p_idx < 2));
        if p_idx < 2 {
            seeds.push(make_seed(&[(alt_w_est, 0x00)], a, d, s, r, pw_best1, false));
        }
    }

    // 8. Attack-transient or spectral-profile variant
    if avg_centroid_drop > 0.3 {
        if odd_even_ratio < 1.35 || spectral_slope < 1.5 {
            seeds.push(make_seed(&[(0x41, 0x00), (0x21, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
        } else {
            seeds.push(make_seed(&[(0x51, 0x00), (0x41, 0x00)], a_est, d_est, s_est, r_est, pw_best1, true));
        }
    } else if odd_even_ratio < 1.35 && spectral_slope < 1.6 {
        seeds.push(make_seed(&[(0x21, 0x00)], a_est.saturating_sub(1), d_est, (s_est + 2).min(15), r_est, pw_best1, false));
    } else {
        seeds.push(make_seed(&[(0x41, 0x00)], (a_est + 1).min(11), d_est, (s_est + 2).min(15), r_est, pw_best1, true));
    }

    // 9. Universal octave-shift seeds when SF2 reference pitch or ERB centroid diverges strongly from played MIDI note
    let avg_pitch_st = ref_feats.iter().map(|f| f.tonal_pitch_st).sum::<f32>() / n;
    let mut erb_lo = 0.0f32;
    let mut erb_hi = 0.0f32;
    for f in ref_feats {
        for &val in &f.sust_erb[..12] {
            erb_lo += val.max(0.0);
        }
        for &val in &f.sust_erb[16..24] {
            erb_hi += val.max(0.0);
        }
    }
    let hi_ratio = erb_hi / (erb_lo + erb_hi + 1e-6);
    if (avg_pitch_st.is_finite() && avg_pitch_st >= 10.0) || hi_ratio >= 0.70 {
        let mut shifts = [24u8, 36u8];
        if avg_pitch_st.is_finite() && avg_pitch_st >= 10.0 {
            let oct = (((avg_pitch_st / 12.0).round() as i32) * 12).clamp(12, 48) as u8;
            shifts[0] = oct;
        }
        let base_count = seeds.len().min(3);
        for &oct_shift in &shifts {
            for i in 0..base_count {
                let mut shifted = seeds[i];
                let wl = (shifted.wt_len as usize).min(16);
                for r in 0..wl {
                    if shifted.wt_wave[r] < 0xF0 && shifted.wt_note[r] < 0x80 {
                        shifted.wt_note[r] = shifted.wt_note[r].saturating_add(oct_shift).min(0x5F);
                    }
                }
                seeds.push(shifted);
            }
        }
    }

    // 10. Signal-driven continuous F0 chirp / glissando seeds (0xF1 / 0xF2 portamento)
    if let Some(chirp) = detect_melodic_chirp_from_features(ref_feats, samples) {
        let base_midi = samples.get(mid_i).map_or(60, |s| s.midi_pitch);
        let base_hz = crate::sid_model::midi_pitch_to_hz(base_midi);
        let f_start_hz = (base_hz * 2.0f64.powf(chirp.start_st / 12.0)).clamp(30.0, 12000.0);
        let f_end_hz = (base_hz * 2.0f64.powf(chirp.end_st / 12.0)).clamp(30.0, 12000.0);
        let start_rel = chirp.start_st.round().clamp(0.0, 48.0) as u8;
        let note_byte = if chirp.start_st >= -0.5 {
            start_rel
        } else {
            let abs_n = (base_midi - 12 + chirp.start_st.round() as i32).clamp(0, 95) as u8;
            0x80 | abs_n
        };
        for &w in &[0x11u8, 0x21, 0x41] {
            let rows = compute_gt2_porta_rows(w, note_byte, f_start_hz, f_end_hz, chirp.dur_sec, ms_scale);
            seeds.push(make_seed(&rows, a_est.min(4), d_est, s_est.max(6), r_est, pw_best1, false));
        }
    }

    // 11. Alternating two-tone rapid-trill seeds when time-segmented peaks oscillate
    if let Some((off_a, off_b, half_period_sec)) = detect_alternating_two_tone_from_features(ref_feats, samples) {
        let eff_fps = PAL_FPS * ms_scale;
        let d_trill = ((half_period_sec * eff_fps).round() as i32).clamp(1, 15) as u8;
        let rows = [(0x11u8, off_a), (d_trill, 0x80), (0x11u8, off_b), (d_trill, 0x80)];
        for &w in &[0x11u8, 0x41] {
            let mut trill_rows = rows;
            trill_rows[0].0 = w;
            trill_rows[2].0 = w;
            let mut g = make_seed(&trill_rows, a_est.min(3), d_est, s_est.max(8), r_est, pw_best1, false);
            g.wt_loop = 0;
            seeds.push(g);
        }
    }

    // 12. Two-slope envelope knee seeds (0xF5 SETAD / 0xF6 SETSR, never inside a WT loop)
    if let Some(knee) = detect_envelope_knee_from_features(ref_feats, samples) {
        let eff_fps = PAL_FPS * ms_scale;
        let knee_ticks = ((knee.knee_ms * eff_fps) / 1000.0).round().max(1.0) as usize;
        let s_base = knee.s_base.max(knee.s_tail).max(8);
        let ad_knee_fast = (a_est.min(3) << 4) | knee.d_fast.min(15);
        let sr_knee_tail = (knee.s_tail.min(safe_setsr_max_s(s_base)) << 4) | knee.r_tail.min(15);
        let mut knee_rows: Vec<(u8, u8)> = Vec::with_capacity(8);
        knee_rows.push((best_w_est, 0x00));
        append_wt_delay_rows(&mut knee_rows, knee_ticks, 4);
        knee_rows.push((0xF5, ad_knee_fast));
        knee_rows.push((0xF6, sr_knee_tail));
        seeds.push(make_seed(&knee_rows, a_est.min(3), knee.d_fast, s_base, r_est, pw_best1, false));
        if best_w_est != 0x41 {
            knee_rows[0].0 = 0x41;
            seeds.push(make_seed(&knee_rows, a_est.min(3), knee.d_fast, s_base, r_est, pw_best1, false));
        }
    }

    // 13. Rapid Noise <-> Tone transient interleave seeds (0x81 <-> 0x41/0x21) scaled by ms_scale
    if let Some(nt) = detect_noise_to_tone_from_features(ref_feats, samples) {
        let d_burst = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let n_byte = nt.noise_note_byte;
        seeds.push(make_seed(
            &[(0x81, n_byte), (d_burst, 0x80), (0x41, 0x00)],
            0,
            d_est,
            s_est,
            r_est,
            pw_best1,
            false,
        ));
        seeds.push(make_seed(
            &[(0x81, n_byte), (d_burst, 0x80), (0x21, 0x00)],
            0,
            d_est,
            s_est,
            r_est,
            pw_best1,
            false,
        ));
        if ms >= 2 {
            // 2x/4x rapid Noise <-> Tone interleave preserves crisp transient bite across tick rates
            let inter_d = ((ms_scale * 0.5).round() as i32).clamp(0, 15) as u8;
            let mut rows = Vec::with_capacity(8);
            rows.push((0x81, n_byte));
            if inter_d >= 1 {
                rows.push((inter_d, 0x80));
            }
            rows.push((0x41, 0x00));
            if inter_d >= 1 {
                rows.push((inter_d, 0x80));
            }
            rows.push((0x81, n_byte));
            rows.push((0x21, 0x00));
            seeds.push(make_seed(&rows, 0, d_est, s_est, r_est, pw_best1, false));
        }
    }

    seeds
}

#[derive(Clone, Copy, Debug)]
struct MelodicChirpProfile {
    start_st: f64,
    end_st: f64,
    dur_sec: f64,
    #[allow(dead_code)]
    r_squared: f64,
}

#[derive(Clone, Copy, Debug)]
struct EnvelopeKneeProfile {
    knee_ms: f64,
    d_fast: u8,
    s_base: u8,
    s_tail: u8,
    r_tail: u8,
}

#[derive(Clone, Copy, Debug)]
struct NoiseToneProfile {
    noise_note_byte: u8,
}

/// Appends GT2 wavetable delay rows `(d, 0x80)` representing `total_ticks` frames,
/// capped at `max_rows` rows.
fn append_wt_delay_rows(rows: &mut Vec<(u8, u8)>, total_ticks: usize, max_rows: usize) {
    let mut rem = total_ticks;
    let mut added = 0usize;
    while rem > 0 && added < max_rows {
        let d = rem.min(15) as u8;
        rows.push((d, 0x80));
        rem -= d as usize;
        added += 1;
    }
}

/// Builds exact GT2 portamento rows `(wave, note_byte), (0xF1/0xF2, speed), [delay...], (0xF1, 0x00)`
/// derived from `sid_model/gt2_stepper.rs` physics (`PAL_SID_FREQ_SCALE` & `delay + 2` tick count).
pub(super) fn compute_gt2_porta_rows(
    wave: u8,
    note_byte: u8,
    f_start_hz: f64,
    f_end_hz: f64,
    dur_sec: f64,
    ms_scale: f64,
) -> Vec<(u8, u8)> {
    let df_hz = (f_end_hz - f_start_hz).abs();
    let d_freq_word = df_hz / crate::sid_model::PAL_SID_FREQ_SCALE;
    let eff_fps = PAL_FPS * ms_scale.max(0.25);
    let target_ticks = (dur_sec.max(0.01) * eff_fps).round().max(1.0) as usize;
    let cmd = if f_end_hz >= f_start_hz { 0xF1u8 } else { 0xF2u8 };

    // In `gt2_stepper.rs`: cmd row executes 1 slide tick; each delay row `(d, 0x80)` adds `d + 1` ticks.
    let mut delay_rows: Vec<(u8, u8)> = Vec::new();
    let mut actual_ticks = 1usize;
    if target_ticks >= 2 {
        let mut rem_extra = target_ticks - 1;
        while rem_extra >= 2 && delay_rows.len() < 12 {
            // A delay byte `d` produces `d + 1` ticks (d wait + 1 advance).
            let d = (rem_extra - 1).min(15);
            delay_rows.push((d as u8, 0x80));
            actual_ticks += d + 1;
            rem_extra = rem_extra.saturating_sub(d + 1);
        }
    }
    let speed = (d_freq_word / (actual_ticks as f64)).round().clamp(1.0, 255.0) as u8;
    let mut rows = Vec::with_capacity(delay_rows.len() + 3);
    rows.push((wave, note_byte));
    rows.push((cmd, speed));
    rows.extend_from_slice(&delay_rows);
    rows.push((0xF1, 0x00));
    rows
}

/// Computes parabolic-interpolated lowest prominent ERB peak (in Hz) for one row of `erb_grid_16x24`.
/// Tracking the lowest prominent peak (instead of full spectral centroid) avoids false triggers
/// from pure lowpass filter sweeps on steady-pitch tones.
fn lowest_prominent_erb_peak_hz(row: &[f32]) -> Option<(f64, f32)> {
    if row.len() < 24 {
        return None;
    }
    let mut row_max = 0.0f32;
    for &v in row.iter().take(24) {
        if v > row_max {
            row_max = v;
        }
    }
    if row_max < 0.15 {
        return None;
    }
    let thresh = (row_max * 0.40).max(0.12);
    let edges = &crate::sid_model::ERB_BAND_EDGES;
    let band_log_center = |b: usize| -> f64 {
        0.5 * (edges[b].max(20.0).ln() + edges[b + 1].max(20.0).ln())
    };
    for b in 0..24usize {
        let v = row[b];
        if v < thresh {
            continue;
        }
        let left_ok = b == 0 || v >= row[b - 1];
        let right_ok = b == 23 || v >= row[b + 1];
        if left_ok && right_ok {
            let log_c = if b > 0 && b < 23 {
                let y0 = row[b - 1] as f64;
                let y1 = v as f64;
                let y2 = row[b + 1] as f64;
                let denom = y0 - 2.0 * y1 + y2;
                let delta = if denom.abs() > 1e-6 {
                    (0.5 * (y0 - y2) / denom).clamp(-0.5, 0.5)
                } else {
                    0.0
                };
                let c0 = band_log_center(b);
                let step = if delta >= 0.0 {
                    band_log_center(b + 1) - c0
                } else {
                    c0 - band_log_center(b - 1)
                };
                c0 + delta * step
            } else {
                band_log_center(b)
            };
            return Some((log_c.exp(), v));
        }
    }
    None
}

/// Detects a statistically significant monotonic pitch chirp/glissando from `ref_feats`
/// (`erb_grid_16x24` lowest prominent peak trajectory + vibrato rejection).
fn detect_melodic_chirp_from_features(
    ref_feats: &[AudioFeatures],
    samples: &[NoteSample],
) -> Option<MelodicChirpProfile> {
    if ref_feats.is_empty() {
        return None;
    }
    let mid_i = ref_feats.len() / 2;
    let rf = &ref_feats[mid_i];
    let base_midi = samples.get(mid_i).map_or(60, |s| s.midi_pitch);
    let base_hz = crate::sid_model::midi_pitch_to_hz(base_midi);
    let gate_sec = samples
        .get(mid_i)
        .map(|s| s.gate_sec as f64)
        .unwrap_or_else(|| ((rf.gate_frames as f64) / PAL_FPS).max(0.15));

    // Collect lowest prominent peak positions (in semitones relative to base_hz) across the 16 time slots.
    let mut pts: Vec<(f64, f64)> = Vec::with_capacity(16);
    for t in 0..16usize {
        let row = &rf.erb_grid_16x24[t * 24..(t + 1) * 24];
        if let Some((peak_hz, _)) = lowest_prominent_erb_peak_hz(row) {
            let st = 12.0 * (peak_hz / base_hz).log2();
            if st.is_finite() && (-24.0..=60.0).contains(&st) {
                pts.push((t as f64, st));
            }
        }
    }
    if pts.len() < 5 {
        return None;
    }
    // Trim trailing decay-silence outliers if the final slot jumps wildly while early/body glide smoothly.
    let n_pts = pts.len();
    let mean_t = pts.iter().map(|p| p.0).sum::<f64>() / (n_pts as f64);
    let mean_y = pts.iter().map(|p| p.1).sum::<f64>() / (n_pts as f64);
    let mut s_tt = 0.0f64;
    let mut s_ty = 0.0f64;
    let mut s_yy = 0.0f64;
    for &(t, y) in &pts {
        let dt = t - mean_t;
        let dy = y - mean_y;
        s_tt += dt * dt;
        s_ty += dt * dy;
        s_yy += dy * dy;
    }
    if s_tt <= 1e-6 || s_yy <= 1e-6 {
        return None;
    }
    let slope = s_ty / s_tt;
    let r_squared = (s_ty * s_ty) / (s_tt * s_yy);
    let t0 = pts[0].0;
    let t1 = pts[n_pts - 1].0;
    let start_st = mean_y + slope * (t0 - mean_t);
    let end_st = mean_y + slope * (t1 - mean_t);
    let total_glide_st = end_st - start_st;

    // Require statistically significant monotonic glide (> 0.7 semitones, R^2 >= 0.72, >= 70% same-sign steps)
    if total_glide_st.abs() < 0.7 || r_squared < 0.72 {
        return None;
    }
    let dir = total_glide_st.signum();
    let mut same_sign = 0usize;
    let mut non_zero = 0usize;
    for w in pts.windows(2) {
        let dy = w[1].1 - w[0].1;
        if dy.abs() > 0.05 {
            non_zero += 1;
            if dy.signum() == dir {
                same_sign += 1;
            }
        }
    }
    if non_zero == 0 || (same_sign as f64) / (non_zero as f64) < 0.70 {
        return None;
    }
    // Reject sustained vibrato masquerading as a small drift when late vibrato dominates.
    if rf.late_vib_cents > 22.0 && total_glide_st.abs() < 1.5 {
        return None;
    }
    let dur_sec = (((t1 - t0) + 1.0) / 16.0 * gate_sec).clamp(0.03, gate_sec.max(0.05));
    Some(MelodicChirpProfile {
        start_st,
        end_st,
        dur_sec,
        r_squared,
    })
}

/// Detects alternating two-tone rapid trills directly from `erb_grid_16x24` peak transitions.
fn detect_alternating_two_tone_from_features(
    ref_feats: &[AudioFeatures],
    samples: &[NoteSample],
) -> Option<(u8, u8, f64)> {
    if ref_feats.is_empty() {
        return None;
    }
    let mid_i = ref_feats.len() / 2;
    let rf = &ref_feats[mid_i];
    let base_midi = samples.get(mid_i).map_or(60, |s| s.midi_pitch);
    let base_hz = crate::sid_model::midi_pitch_to_hz(base_midi);
    let gate_sec = samples
        .get(mid_i)
        .map(|s| s.gate_sec as f64)
        .unwrap_or_else(|| ((rf.gate_frames as f64) / PAL_FPS).max(0.15));

    let mut seq: Vec<f64> = Vec::with_capacity(16);
    for t in 0..16usize {
        let row = &rf.erb_grid_16x24[t * 24..(t + 1) * 24];
        if let Some((peak_hz, _)) = lowest_prominent_erb_peak_hz(row) {
            let st = 12.0 * (peak_hz / base_hz).log2();
            if st.is_finite() && (-12.0..=48.0).contains(&st) {
                seq.push(st);
            }
        }
    }
    if seq.len() < 6 {
        return None;
    }
    let min_st = seq.iter().copied().fold(f64::INFINITY, f64::min);
    let max_st = seq.iter().copied().fold(f64::NEG_INFINITY, f64::max);
    let span = max_st - min_st;
    if !(2.0..=40.0).contains(&span) {
        return None;
    }
    let mid_st = 0.5 * (min_st + max_st);
    let mut lo_sum = 0.0f64;
    let mut lo_cnt = 0usize;
    let mut hi_sum = 0.0f64;
    let mut hi_cnt = 0usize;
    let mut labels: Vec<u8> = Vec::with_capacity(seq.len());
    for &st in &seq {
        if st < mid_st {
            lo_sum += st;
            lo_cnt += 1;
            labels.push(0);
        } else {
            hi_sum += st;
            hi_cnt += 1;
            labels.push(1);
        }
    }
    if lo_cnt < 2 || hi_cnt < 2 {
        return None;
    }
    let lo_mean = lo_sum / (lo_cnt as f64);
    let hi_mean = hi_sum / (hi_cnt as f64);
    if (hi_mean - lo_mean) < 2.0 {
        return None;
    }
    let transitions = labels.windows(2).filter(|w| w[0] != w[1]).count();
    if transitions < 3 {
        return None;
    }
    // Verify points cluster tightly around the two tones rather than sweeping linearly.
    let spread = seq
        .iter()
        .zip(labels.iter())
        .map(|(&st, &l)| {
            let c = if l == 0 { lo_mean } else { hi_mean };
            (st - c).abs()
        })
        .sum::<f64>()
        / (seq.len() as f64);
    if spread > 0.30 * (hi_mean - lo_mean) {
        return None;
    }
    let off_a = lo_mean.max(0.0).round().clamp(0.0, 48.0) as u8;
    let off_b = hi_mean.max(0.0).round().clamp(0.0, 48.0) as u8;
    if off_a == off_b {
        return None;
    }
    let half_period_sec = (gate_sec / (transitions as f64 + 1.0)).clamp(0.02, 0.25);
    Some((off_a, off_b, half_period_sec))
}

/// Detects a distinct two-slope amplitude envelope knee (fast initial drop followed by slower tail)
/// using the geometric kneedle elbow over `rms[..gate_frames]`.
fn detect_envelope_knee_from_features(
    ref_feats: &[AudioFeatures],
    _samples: &[NoteSample],
) -> Option<EnvelopeKneeProfile> {
    if ref_feats.is_empty() {
        return None;
    }
    let mid_i = ref_feats.len() / 2;
    let rf = &ref_feats[mid_i];
    let gate_f = rf.gate_frames.min(rf.rms.len());
    if gate_f < 6 {
        return None;
    }
    let mut peak_f = 0usize;
    let mut peak_v = 0.0f32;
    for (i, &v) in rf.rms[..gate_f].iter().enumerate() {
        if v > peak_v {
            peak_v = v;
            peak_f = i;
        }
    }
    let end_f = gate_f - 1;
    if peak_v <= 0.1 || end_f <= peak_f + 3 {
        return None;
    }
    let end_v = rf.rms[end_f].clamp(0.0, peak_v);
    let total_drop = peak_v - end_v;
    if total_drop < 0.25 {
        return None;
    }
    let dx = (end_f - peak_f) as f32;
    let dy = end_v - peak_v;
    let chord_len = (dx * dx + dy * dy).sqrt().max(1e-6);

    let mut best_knee = peak_f;
    let mut best_dist = -1.0f32;
    for (f, &rms_f) in rf.rms.iter().enumerate().take(end_f - 1).skip(peak_f + 1) {
        let fx = (f - peak_f) as f32;
        let fy = rms_f - peak_v;
        // Signed distance below the chord (concave decay knee).
        let signed = (dy * fx - dx * fy) / chord_len;
        if signed > best_dist {
            best_dist = signed;
            best_knee = f;
        }
    }
    if best_knee <= peak_f || best_knee >= end_f - 1 || best_dist < 0.08 {
        return None;
    }
    let knee_v = rf.rms[best_knee].clamp(0.0, peak_v);
    let knee_drop = peak_v - knee_v;
    if knee_drop < 0.20 {
        return None;
    }
    let frame_ms = 1000.0 / PAL_FPS;
    let dt1_ms = ((best_knee - peak_f) as f64) * frame_ms;
    let dt2_ms = ((end_f - best_knee) as f64) * frame_ms;
    let s1_rate = (knee_drop as f64) / dt1_ms.max(1.0);
    let s2_rate = ((knee_v - end_v).max(0.0) as f64) / dt2_ms.max(1.0);
    if s1_rate <= 2.2 * s2_rate.max(1e-5) {
        return None;
    }
    let d_fast: u8 = if dt1_ms <= 25.0 {
        2
    } else if dt1_ms <= 55.0 {
        4
    } else if dt1_ms <= 110.0 {
        5
    } else {
        7
    };
    let s_base = (peak_v * 14.0).round().clamp(8.0, 15.0) as u8;
    let s_tail = (knee_v / peak_v * 12.0).round().clamp(1.0, 4.0) as u8;
    let r_tail: u8 = if s2_rate < 0.002 {
        9
    } else if s2_rate < 0.005 {
        7
    } else {
        5
    };
    Some(EnvelopeKneeProfile {
        knee_ms: dt1_ms.clamp(10.0, 400.0),
        d_fast,
        s_base,
        s_tail,
        r_tail,
    })
}

/// Detects high-flatness noisy attack transients settling into a tonal body
/// (`Noise <-> Tone` interleave candidate).
fn detect_noise_to_tone_from_features(
    ref_feats: &[AudioFeatures],
    samples: &[NoteSample],
) -> Option<NoiseToneProfile> {
    if ref_feats.is_empty() {
        return None;
    }
    let n = ref_feats.len() as f32;
    let early_flat = ref_feats.iter().map(|f| f.early_flatness).sum::<f32>() / n;
    let sust_flat = ref_feats.iter().map(|f| f.sust_flatness).sum::<f32>() / n;
    let early_bflat = ref_feats.iter().map(|f| f.early_band_flatness).sum::<f32>() / n;
    let sust_bflat = ref_feats.iter().map(|f| f.sust_band_flatness).sum::<f32>() / n;

    let full_ok = early_flat >= 0.22
        && (early_flat - sust_flat) >= 0.14
        && sust_flat <= early_flat * 0.65;
    let band_ok = early_bflat >= 0.25
        && (early_bflat - sust_bflat) >= 0.15
        && sust_bflat <= early_bflat * 0.65;
    if !full_ok && !band_ok {
        return None;
    }
    let mid_i = ref_feats.len() / 2;
    let base_midi = samples.get(mid_i).map_or(60, |s| s.midi_pitch);
    let base_hz = crate::sid_model::midi_pitch_to_hz(base_midi);
    let att_oct = ref_feats.iter().map(|f| f.att_centroid).sum::<f32>() / n;
    let att_hz = (base_hz * 2.0f64.powf(att_oct.clamp(-1.0, 5.0) as f64)).clamp(300.0, 10000.0);
    let (n_idx, _) = crate::shared_opt::hz_to_gt2_note_and_cents(att_hz as f32);
    Some(NoiseToneProfile {
        noise_note_byte: 0x80 | n_idx.clamp(36, 95),
    })
}

pub fn mutate_genome(
    base_genome: &SidGenome,
    rng: &mut SmallRng,
    temperature: f64,
    multispeed: i32,
) -> SidGenome {
    mutate_genome_ex(base_genome, rng, temperature, multispeed, &SearchOptions::default())
}

pub fn generate_random_genome(
    rng: &mut SmallRng,
    seed_genome: &SidGenome,
    multispeed: i32,
    opts: &SearchOptions,
) -> SidGenome {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let max_wt_cap = (opts.max_wt_rows as usize).clamp(1, 16);
    let mut g = *seed_genome;

    let can_long_fx = if g.max_gate_sec > 0.0 {
        g.max_gate_sec >= 0.35
    } else if g.dur_rows >= 0 {
        g.dur_rows >= 6
    } else {
        true
    };

    let a = rng.random_range(0u8..=if can_long_fx { 15u8 } else { 11u8 });
    let d = rng.random_range(0u8..=15u8);
    let s = rng.random_range(0u8..=15u8);
    let r = rng.random_range(0u8..=15u8);
    g.ad = (a << 4) | d;
    g.sr = (s << 4) | r;

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
    let onset = onset_modes[rng.random_range(0..onset_modes.len())];
    g.gatetimer = onset.0;
    g.firstwave = onset.1;

    let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
    let allow_noise = ms >= 2 || (opts.allow_noise_chiff_crisp != 0 && a <= 2);
    let allow_loop = (opts.allow_wt_loop != 0 || opts.enable_wave_alternation != 0) && can_long_fx;

    let mut wt: Vec<(u8, u8)> = Vec::with_capacity(max_wt_cap);
    let mut wt_loop: i8 = -1;

    let mode = rng.random_range(0..4);
    if mode == 0 || max_wt_cap < 2 {
        let w = wave_pool[rng.random_range(0..wave_pool.len())];
        wt.push((w, 0x00));
    } else if mode == 1 && allow_loop && max_wt_cap >= 3 {
        let w1 = wave_pool[rng.random_range(0..wave_pool.len())];
        let w2 = wave_pool[rng.random_range(0..wave_pool.len())];
        if opts.enable_wave_alternation != 0 && rng.random_bool(0.45) {
            let offs = [12u8, 7, 5, 4, 3, 2];
            let off2 = offs[rng.random_range(0..offs.len())];
            let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if max_wt_cap >= 4 {
                wt.push((w1, 0x00));
                wt.push((d_t, 0x80));
                wt.push((w2, off2));
                if max_wt_cap >= 4 {
                    wt.push((d_t, 0x80));
                }
                wt_loop = 0;
            } else {
                wt.push((w1, 0x00));
                wt.push((w2, off2));
                wt_loop = 0;
            }
        } else {
            let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            wt.push((w1, 0x00));
            let loop_start = wt.len() as i8;
            wt.push((w1, 0x80));
            if max_wt_cap >= 5 {
                wt.push((d_t, 0x80));
                wt.push((w2, 0x80));
                wt.push((d_t, 0x80));
                wt_loop = loop_start;
            } else {
                wt.push((w2, 0x80));
                wt_loop = loop_start;
            }
        }
    } else {
        let att_w = if allow_noise && rng.random_bool(0.35) {
            0x81u8
        } else {
            wave_pool[rng.random_range(0..wave_pool.len())]
        };
        let att_n = if att_w == 0x81 {
            rng.random_range(0xD0u8..0xE0u8)
        } else if rng.random_bool(0.25) {
            0x0C
        } else {
            0x00
        };
        wt.push((att_w, att_n));
        let n_stages = rng.random_range(1..=((max_wt_cap - 1) / 2).clamp(1, 4));
        for st_i in 0..n_stages {
            if wt.len() + 2 <= max_wt_cap && (st_i > 0 || rng.random_bool(0.65)) {
                let d_t = ((rng.random_range(1..=8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((d_t, 0x80));
            }
            if opts.enable_cmd_setad_setsr != 0 && s >= 2 && st_i + 1 == n_stages && wt.len() < max_wt_cap && rng.random_bool(0.45) {
                let safe_max_s = safe_setsr_max_s(s);
                let s_low = rng.random_range(1u8..=safe_max_s.max(1u8));
                let r_cmd = rng.random_range(0u8..=15u8);
                wt.push((0xF6, (s_low << 4) | r_cmd));
            } else if wt.len() < max_wt_cap {
                let w = wave_pool[rng.random_range(0..wave_pool.len())];
                wt.push((w, 0x00));
            }
        }
    }

    let final_len = wt.len().min(max_wt_cap);
    set_wt_rows_with_loop(&mut g, &wt[..final_len], wt_loop);

    g.pt_init = rng.random_range(0x0200u16..=0x08C0u16);
    if rng.random_bool(0.55) {
        g.pt_att_ticks = ((rng.random_range(2..=14) as f64 * ms_scale).round() as i32).clamp(1, 127) as u8;
        let delta = rng.random_range(-24i8..=24i8);
        g.pt_att_delta = if delta == 0 { 12 } else { delta };
    } else {
        g.pt_att_ticks = 0;
        g.pt_att_delta = 0;
    }
    if rng.random_bool(0.60) {
        g.pt_lfo_ticks = ((rng.random_range(12..=36) as f64 * ms_scale).round() as i32).clamp(2, 127) as u8;
        g.pt_lfo_speed = ((rng.random_range(3..=18) as f64 / ms_scale).round() as i32).clamp(1, 28) as u8;
    } else {
        g.pt_lfo_ticks = 0;
        g.pt_lfo_speed = 0;
    }

    if can_long_fx && rng.random_bool(0.45) {
        g.has_vib = 1;
        g.vibdelay = ((rng.random_range(8..=24) as f64 * ms_scale).round() as i32).clamp(2, 220) as u8;
        let (vc, vs) = super::eval::physical_vibrato_to_gt2(
            rng.random_range(2.5f32..=8.5f32),
            rng.random_range(8.0f32..=65.0f32),
            ms,
        );
        g.vib_cmp = vc;
        g.vib_shift = vs;
    } else {
        g.has_vib = 0;
        g.vibdelay = 0;
    }

    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, ms);
    simplify_wavetable(&mut g);
    clamp_cmd_setsr_invariant(&mut g);
    g
}

pub fn mutate_genome_ex(
    base_genome: &SidGenome,
    rng: &mut SmallRng,
    temperature: f64,
    multispeed: i32,
    opts: &SearchOptions,
) -> SidGenome {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut g = *base_genome;
    let can_long_fx = if g.max_gate_sec > 0.0 {
        g.max_gate_sec >= 0.35
    } else if g.dur_rows >= 0 {
        g.dur_rows >= 6
    } else {
        true
    };
    let can_vib = can_long_fx;

    let mut allowed = [0u8; 4];
    let mut n_allowed = 2usize;
    allowed[0] = 0;
    allowed[1] = 1;
    if genome_uses_pulse(&g) {
        allowed[n_allowed] = 2;
        n_allowed += 1;
    }
    if can_vib {
        allowed[n_allowed] = 3;
        n_allowed += 1;
    }
    let choice = allowed[rng.random_range(0..n_allowed)];
    let step_scale: i32 = if temperature >= 0.55 { 3 } else { 1 };

    let max_a_nib: i32 = if can_long_fx { 15 } else { 11 };
    if choice == 0 {
        let mut a = ((g.ad >> 4) & 0x0F) as i32;
        let mut d = (g.ad & 0x0F) as i32;
        let mut s = ((g.sr >> 4) & 0x0F) as i32;
        let mut r = (g.sr & 0x0F) as i32;
        let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
        let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
        let cur_onset = (g.gatetimer, g.firstwave);
        if temperature < 0.35 {
            let which = rng.random_range(0..5);
            let delta = if rng.random_bool(0.5) { 1 } else { -1 };
            match which {
                0 => a = (a + delta).clamp(0, max_a_nib),
                1 if s < 15 => d = (d + delta).clamp(0, 15),
                1 => s = (s - 1).clamp(0, 15),
                2 => s = (s + delta).clamp(0, 15),
                3 => r = (r + delta).clamp(0, 15),
                _ => {
                    let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                    let pick = if alt.is_empty() {
                        onset_modes[rng.random_range(0..onset_modes.len())]
                    } else {
                        alt[rng.random_range(0..alt.len())]
                    };
                    g.gatetimer = pick.0;
                    g.firstwave = pick.1;
                }
            }
        } else {
            a = (a + rng.random_range(-step_scale..=step_scale)).clamp(0, max_a_nib);
            d = (d + rng.random_range(-2..=2)).clamp(0, 15);
            s = (s + rng.random_range(-2..=2)).clamp(0, 15);
            r = (r + rng.random_range(-2..=2)).clamp(0, 15);
            if rng.random::<f64>() < 0.25 {
                let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                let pick = if alt.is_empty() {
                    onset_modes[rng.random_range(0..onset_modes.len())]
                } else {
                    alt[rng.random_range(0..alt.len())]
                };
                g.gatetimer = pick.0;
                g.firstwave = pick.1;
            }
        }
        g.ad = ((a as u8) << 4) | (d as u8);
        g.sr = ((s as u8) << 4) | (r as u8);
    } else if choice == 1 {
        let wt_len = (g.wt_len as usize).min(16);
        let mut wt: Vec<(u8, u8)> = (0..wt_len).map(|i| (g.wt_wave[i], g.wt_note[i])).collect();
        let sust_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
        let sust_w = sust_pool[rng.random_range(0..sust_pool.len())];
        let wave_rows: Vec<(u8, u8)> = wt.iter().copied().filter(|&(w, _)| (0x10..0xF0).contains(&w)).collect();
        let cur_off0 = if wave_rows.len() >= 2 && wave_rows[0].1 < 0x80 {
            wave_rows[0].1
        } else {
            0x00
        };
        let off0 = if cur_off0 != 0x00 && rng.random::<f64>() < 0.45 {
            cur_off0
        } else {
            0x00
        };

        let a_nib = (g.ad >> 4) & 0x0F;
        let has_noise = wt.iter().any(|&(w, _)| w == 0x81);
        let allow_rosin = has_noise || ms >= 2 || (opts.allow_noise_chiff_crisp != 0 && a_nib <= 2);
        let delay_idxs: Vec<usize> = wt
            .iter()
            .enumerate()
            .filter_map(|(i, &(w, _))| if (0x01..=0x0F).contains(&w) { Some(i) } else { None })
            .collect();
        let can_morph = can_long_fx;
        let max_wt_cap = (opts.max_wt_rows as usize).clamp(1, 16);
        let preserve_loop_flag = opts.allow_wt_loop != 0 || opts.enable_wave_alternation != 0;
        let has_ext_wt_ops = max_wt_cap > 5
            || opts.allow_wt_loop != 0
            || opts.enable_cmd_setad_setsr != 0
            || opts.enable_wave_alternation != 0;

        let sub_op: i32 = if !has_ext_wt_ops {
            rng.random_range(0i32..if can_morph { 6 } else { 4 })
        } else {
            let mut ops: Vec<i32> = if can_morph {
                vec![0, 1, 2, 3, 4, 5]
            } else {
                vec![0, 1, 2, 3]
            };
            if max_wt_cap > 5 {
                ops.push(6);
                ops.push(7);
                if wt.len() >= 4 {
                    ops.push(8);
                }
            }
            if opts.allow_wt_loop != 0 && can_long_fx {
                ops.push(9);
                ops.push(9);
            }
            if opts.enable_wave_alternation != 0 && can_long_fx {
                ops.push(10);
                ops.push(11);
            }
            if opts.enable_cmd_setad_setsr != 0 {
                ops.push(12);
                ops.push(12);
            }
            if max_wt_cap >= 3 {
                if opts.enable_cmd_porta != 0 {
                    ops.push(13); // Portamento 0xF1/0xF2 pitch-scoop / percussive drop
                }
                ops.push(14); // Mid-WT Gate-Off / Re-Gating (Bit 0 = 0 or 0x00)
                ops.push(15); // Attack/Mid-WT Test-Bit Reset (0x08)
                ops.push(16); // Free wt_note step / wide jump (+1..+36, 0x80)
            }
            ops[rng.random_range(0..ops.len())]
        };

        let mut new_wt_loop: i8 = -1;

        if sub_op == 0 {
            let mut trans_cands = vec![0x41u8, 0x51, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.random_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.random_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            wt = vec![(att_w, att_n), (sust_w, 0x00)];
        } else if sub_op == 1 {
            wt = vec![(sust_w, 0x00)];
        } else if sub_op == 2 {
            let mut trans_cands = vec![0x51u8, 0x41, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.random_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.random_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            let chiff_pool = [0x21u8, 0x41, 0x11, 0x51];
            let chiff_w = chiff_pool[rng.random_range(0..chiff_pool.len())];
            if can_morph && rng.random::<f64>() < 0.65 {
                let d_ticks = ((rng.random_range(2..9) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt = vec![(att_w, att_n), (d_ticks, 0x80), (chiff_w, 0x00), (sust_w, 0x00)];
            } else {
                wt = vec![(att_w, att_n), (chiff_w, 0x00), (sust_w, 0x00)];
            }
        } else if sub_op == 4 && !delay_idxs.is_empty() {
            let d_i = delay_idxs[rng.random_range(0..delay_idxs.len())];
            let cur_d = (wt[d_i].0 & 0x0F) as i32;
            let raw_step_pool = [-2i32, -1, 1, 2];
            let raw_step = raw_step_pool[rng.random_range(0..raw_step_pool.len())];
            let mut d_step = (raw_step as f64 * ms_scale).round() as i32;
            if d_step == 0 {
                d_step = if raw_step > 0 { 1 } else { -1 };
            }
            let new_d = (cur_d + d_step).clamp(1, 15) as u8;
            wt[d_i] = (new_d, 0x80);
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 5 && can_morph {
            let d1 = ((rng.random_range(2..7) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let d2 = ((rng.random_range(3..8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let mid_pool = [0x41u8, 0x51, 0x61];
            let mid_w = mid_pool[rng.random_range(0..mid_pool.len())];
            if rng.random::<f64>() < 0.50 {
                wt = vec![(0x11, 0x00), (d1, 0x80), (mid_w, 0x00), (d2, 0x80), (sust_w, 0x00)];
            } else {
                wt = vec![(0x11, 0x00), (d1, 0x80), (sust_w, 0x00)];
            }
        } else if sub_op == 6 {
            // Extend existing WT by inserting a stage, or build a 6-8 row multi-stage morph
            let mid_pool = [0x11u8, 0x21, 0x41, 0x51, 0x61];
            if wt.len() + 2 <= max_wt_cap && wt.len() >= 2 && rng.random_bool(0.65) {
                let d_new = ((rng.random_range(2..=8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let w_new = mid_pool[rng.random_range(0..mid_pool.len())];
                let insert_pos = rng.random_range(1..wt.len());
                wt.insert(insert_pos, (d_new, 0x80));
                wt.insert(insert_pos + 1, (w_new, 0x00));
                if preserve_loop_flag && g.wt_loop >= 0 {
                    new_wt_loop = if (insert_pos as i8) <= g.wt_loop {
                        g.wt_loop + 2
                    } else {
                        g.wt_loop
                    };
                }
            } else {
                let d1 = ((rng.random_range(1..=5) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let d2 = ((rng.random_range(2..=7) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let d3 = ((rng.random_range(3..=10) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let att_w = if allow_rosin && rng.random_bool(0.30) {
                    0x81u8
                } else {
                    mid_pool[rng.random_range(0..mid_pool.len())]
                };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { off0 };
                let m1 = mid_pool[rng.random_range(0..mid_pool.len())];
                let m2 = mid_pool[rng.random_range(0..mid_pool.len())];
                wt = vec![
                    (att_w, att_n),
                    (d1, 0x80),
                    (m1, 0x00),
                    (d2, 0x80),
                    (m2, 0x00),
                    (d3, 0x80),
                    (sust_w, 0x00),
                ];
            }
        } else if sub_op == 7 && !wt.is_empty() {
            // In-place tweak of a single row
            let idx = rng.random_range(0..wt.len());
            let (rw, rn) = wt[idx];
            if (0x01..=0x0F).contains(&rw) {
                let step = if rng.random_bool(0.5) { 1i32 } else { -1i32 };
                wt[idx] = (((rw as i32) + step).clamp(1, 15) as u8, 0x80);
            } else if (0x10..0xF0).contains(&rw) {
                let new_w = if idx == 0 && allow_rosin && rng.random_bool(0.20) {
                    0x81
                } else if rng.random_bool(0.20) {
                    const SYNC_RM_POOL: [u8; 10] = [0x13, 0x15, 0x17, 0x43, 0x45, 0x47, 0x53, 0x55, 0x83, 0x23];
                    SYNC_RM_POOL[rng.random_range(0..SYNC_RM_POOL.len())]
                } else {
                    sust_w
                };
                let new_n = if new_w == 0x81 {
                    rng.random_range(0xD0u8..0xE0u8)
                } else if (new_w & 0x80) == 0 && rn >= 0x81 {
                    0x00
                } else {
                    rn
                };
                wt[idx] = (new_w, new_n);
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 8 && wt.len() >= 4 {
            // Trim an intermediate stage
            let rm_i = rng.random_range(1..wt.len() - 1);
            wt.remove(rm_i);
            if preserve_loop_flag && g.wt_loop >= 0 {
                let gl = g.wt_loop as usize;
                new_wt_loop = if gl == rm_i {
                    gl.min(wt.len() - 1) as i8
                } else if gl > rm_i {
                    (gl - 1) as i8
                } else {
                    g.wt_loop
                };
            }
        } else if sub_op == 9 && opts.allow_wt_loop != 0 && can_long_fx {
            // General WT loop operator: toggle, set, or shift loop target
            if g.wt_loop >= 0 && rng.random_bool(0.25) {
                new_wt_loop = -1;
            } else if wt.len() >= 2 {
                // Never place a loop start on/before 0xF5/0xF6 one-shot ADSR commands.
                let min_safe_loop = wt
                    .iter()
                    .rposition(|&(w, _)| w == 0xF5 || w == 0xF6)
                    .map_or(0, |idx| idx + 1);
                let max_l = wt.len().saturating_sub(2);
                if min_safe_loop <= max_l {
                    let l_idx = if max_l == min_safe_loop {
                        min_safe_loop
                    } else {
                        rng.random_range(min_safe_loop..=max_l)
                    };
                    for (r_i, row) in wt.iter_mut().enumerate().skip(l_idx) {
                        if (0x10..0xF0).contains(&row.0) && row.1 == 0x00 && r_i > 0 {
                            row.1 = 0x80;
                        }
                    }
                    new_wt_loop = l_idx as i8;
                } else {
                    new_wt_loop = -1;
                }
            } else if max_wt_cap >= 3 {
                let w2 = sust_pool[rng.random_range(0..sust_pool.len())];
                let d_t = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt = vec![(wt[0].0, 0x00), (d_t, 0x80), (w2, 0x80), (d_t, 0x80)];
                new_wt_loop = 0;
            }
        } else if sub_op == 10 && opts.enable_wave_alternation != 0 && can_long_fx {
            // Periodic waveform alternation (pseudo-chorus / PWM shimmer)
            let pairs: [(u8, u8); 7] = [
                (0x41, 0x21),
                (0x51, 0x41),
                (0x61, 0x21),
                (0x41, 0x11),
                (0x51, 0x11),
                (0x21, 0x11),
                (0x61, 0x41),
            ];
            let (w1, w2) = pairs[rng.random_range(0..pairs.len())];
            let use_att = max_wt_cap >= 5 && rng.random_bool(0.45);
            let use_delay = if use_att {
                max_wt_cap >= 5 && rng.random_bool(0.65)
            } else {
                max_wt_cap >= 4 && rng.random_bool(0.75)
            };
            wt.clear();
            if use_att {
                let att_w = if allow_rosin && rng.random_bool(0.30) { 0x81 } else { sust_w };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { off0 };
                wt.push((att_w, att_n));
                if max_wt_cap >= 6 && rng.random_bool(0.50) {
                    let d_att = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                    wt.push((d_att, 0x80));
                }
            }
            let loop_start = wt.len() as i8;
            if use_delay && wt.len() + 4 <= max_wt_cap {
                let d_alt = ((rng.random_range(1..=3) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((w1, if loop_start == 0 { 0x00 } else { 0x80 }));
                wt.push((d_alt, 0x80));
                wt.push((w2, 0x80));
                wt.push((d_alt, 0x80));
            } else {
                wt.push((w1, if loop_start == 0 { 0x00 } else { 0x80 }));
                wt.push((w2, 0x80));
            }
            new_wt_loop = loop_start;
        } else if sub_op == 11 && opts.enable_wave_alternation != 0 && can_long_fx {
            // Note-offset alternation loop (octave/fifth/trill/arpeggio)
            let offs = [12u8, 12, 7, 7, 5, 4, 3, 2, 1];
            let off2 = offs[rng.random_range(0..offs.len())];
            let w1 = sust_pool[rng.random_range(0..sust_pool.len())];
            let w2 = if rng.random_bool(0.5) {
                w1
            } else {
                sust_pool[rng.random_range(0..sust_pool.len())]
            };
            let use_att = max_wt_cap >= 5 && rng.random_bool(0.35);
            wt.clear();
            if use_att {
                let att_w = if allow_rosin && rng.random_bool(0.25) { 0x81 } else { 0x11 };
                let att_n = if att_w == 0x81 { rng.random_range(0xD0u8..0xE0u8) } else { 0x00 };
                wt.push((att_w, att_n));
            }
            let loop_start = wt.len() as i8;
            if max_wt_cap >= wt.len() + 4 && rng.random_bool(0.70) {
                let d_arp = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt.push((w1, 0x00));
                wt.push((d_arp, 0x80));
                wt.push((w2, off2));
                wt.push((d_arp, 0x80));
            } else if max_wt_cap >= wt.len() + 3 && rng.random_bool(0.45) {
                let off3 = offs[rng.random_range(0..offs.len())];
                wt.push((w1, 0x00));
                wt.push((w2, off2));
                wt.push((w1, off3));
            } else {
                wt.push((w1, 0x00));
                wt.push((w2, off2));
            }
            new_wt_loop = loop_start;
        } else if sub_op == 12 && opts.enable_cmd_setad_setsr != 0 {
            // Mid-note SETAD (0xF5) / SETSR (0xF6, sustain-lowering ONLY)
            let s_cur = (g.sr >> 4) & 0x0F;
            let r_cur = g.sr & 0x0F;
            let a_cur = (g.ad >> 4) & 0x0F;
            let d_cur = g.ad & 0x0F;
            let sr_cmd_idx = wt.iter().position(|&(w, _)| w == 0xF6);
            let safe_max_s = safe_setsr_max_s(s_cur);
            let min_cmd_s = if s_cur >= 2 { 1u8 } else { 0u8 };
            if let Some(ci) = sr_cmd_idx {
                let new_s = rng.random_range(min_cmd_s..=safe_max_s.max(min_cmd_s));
                let new_r = if rng.random_bool(0.5) { r_cur } else { rng.random_range(0u8..=15u8) };
                wt[ci] = (0xF6, (new_s << 4) | new_r);
                if ci > 0 && (0x01..=0x0F).contains(&wt[ci - 1].0) && rng.random_bool(0.5) {
                    let step = if rng.random_bool(0.5) { 2i32 } else { -2i32 };
                    wt[ci - 1].0 = ((wt[ci - 1].0 as i32) + step).clamp(1, 15) as u8;
                }
                new_wt_loop = -1;
            } else {
                let base_w = if !wave_rows.is_empty() {
                    wave_rows[wave_rows.len() - 1].0
                } else {
                    sust_w
                };
                let d_mid = ((rng.random_range(2..=12) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                let s_low = rng.random_range(min_cmd_s..=safe_max_s.max(min_cmd_s));
                let new_sr = (s_low << 4) | r_cur;
                let include_setad = max_wt_cap >= 4 && rng.random_bool(0.45);
                let new_d = rng.random_range(3u8..=13u8).max(d_cur.min(13));
                let new_ad = (a_cur << 4) | new_d;
                if wt.len() + if include_setad { 3 } else { 2 } <= max_wt_cap && !wt.is_empty() && g.wt_loop < 0 {
                    wt.push((d_mid, 0x80));
                    if include_setad {
                        wt.push((0xF5, new_ad));
                    }
                    wt.push((0xF6, new_sr));
                } else {
                    let att_w = if !wt.is_empty() && (0x10..0xF0).contains(&wt[0].0) { wt[0].0 } else { sust_w };
                    let att_n = if !wt.is_empty() && att_w == wt[0].0 { wt[0].1 } else { 0x00 };
                    wt = if att_w != base_w && max_wt_cap >= 5 {
                        vec![(att_w, att_n), (base_w, 0x00), (d_mid, 0x80), (0xF6, new_sr)]
                    } else if include_setad && max_wt_cap >= 4 {
                        vec![(base_w, 0x00), (d_mid, 0x80), (0xF5, new_ad), (0xF6, new_sr)]
                    } else {
                        vec![(base_w, 0x00), (d_mid, 0x80), (0xF6, new_sr)]
                    };
                }
            }
        } else if sub_op == 13 && max_wt_cap >= 3 {
            // Portamento 0xF1/0xF2 pitch-scoop, percussive drop, or continuous glide
            let base_w = if !wave_rows.is_empty() { wave_rows[0].0 } else { sust_w };
            let cmd = if rng.random_bool(0.55) { 0xF2u8 } else { 0xF1u8 };
            let spd = rng.random_range(6u8..=80u8);
            let d_row = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if rng.random_bool(0.35) {
                wt = vec![(base_w, 0x00), (cmd, spd)];
            } else if max_wt_cap >= 4 {
                wt = vec![(base_w, 0x00), (cmd, spd), (d_row, 0x80), (0xF1, 0x00)];
            } else {
                wt = vec![(base_w, 0x00), (cmd, spd), (0xF1, 0x00)];
            }
        } else if sub_op == 14 && max_wt_cap >= 3 {
            // Mid-WT Gate-Off (Bit 0 = 0; never 0x00 which GT2 treats as a 0-tick delay leaving the wave on)
            // or Re-Gating (1 -> 0 -> 1). Keep note_b = 0x80 in loops so ch.freq/vibtime do not reset every cycle.
            let base_w = if !wave_rows.is_empty() { wave_rows[0].0 } else { sust_w };
            let gate_off_w = base_w & 0xFE;
            let d_row = ((rng.random_range(1..=4) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            if can_long_fx && max_wt_cap >= 5 && rng.random_bool(0.45) {
                wt = vec![(base_w, 0x80), (d_row, 0x80), (gate_off_w, 0x80), (d_row, 0x80), (base_w, 0x80)];
                new_wt_loop = 0;
            } else {
                wt = vec![(base_w, 0x00), (d_row, 0x80), (gate_off_w, 0x80)];
            }
        } else if sub_op == 15 && !wt.is_empty() {
            // Toggle Test-Bit (0x08) phase-reset on row 0 or an active waveform row
            let idx = if rng.random_bool(0.70) { 0 } else { rng.random_range(0..wt.len()) };
            if (0x10..0xF0).contains(&wt[idx].0) {
                wt[idx].0 ^= 0x08;
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if sub_op == 16 && !wt.is_empty() {
            // Free wt_note progression/jump mutation (ascending +1..+12, wide +13..+36, or 0x80 hold)
            let wave_indices: Vec<usize> = (0..wt.len()).filter(|&i| (0x10..0xF0).contains(&wt[i].0)).collect();
            if !wave_indices.is_empty() {
                if wave_indices.len() >= 2 && rng.random_bool(0.45) {
                    // Build a monotonic ascending/descending relative progression without forcing a loop
                    let step = rng.random_range(1u8..=4u8);
                    let mut cur = 0u8;
                    for &wi in &wave_indices {
                        wt[wi].1 = cur.min(36);
                        cur = cur.saturating_add(step);
                    }
                } else {
                    let wi = wave_indices[rng.random_range(0..wave_indices.len())];
                    const WIDE_OFFS: [u8; 10] = [0, 1, 2, 3, 4, 7, 12, 19, 24, 36];
                    wt[wi].1 = if rng.random_bool(0.20) {
                        0x80
                    } else {
                        WIDE_OFFS[rng.random_range(0..WIDE_OFFS.len())]
                    };
                }
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else if wave_rows.len() >= 2 {
            for r_i in (0..wt.len()).rev() {
                if (0x10..0xF0).contains(&wt[r_i].0) {
                    wt[r_i] = (sust_w, if preserve_loop_flag && g.wt_loop >= 0 && r_i >= g.wt_loop as usize && wt[r_i].1 == 0x80 { 0x80 } else { 0x00 });
                    break;
                }
            }
            if !wt.is_empty() && (0x10..0xF0).contains(&wt[0].0) && wt[0].0 != 0x81 {
                wt[0] = (wt[0].0, off0);
            }
            if preserve_loop_flag {
                new_wt_loop = g.wt_loop;
            }
        } else {
            wt = vec![(sust_w, 0x00)];
        }

        let max_len = wt.len().min(max_wt_cap);
        if new_wt_loop >= 0 && (new_wt_loop as usize) >= max_len {
            new_wt_loop = -1;
        }
        set_wt_rows_with_loop(&mut g, &wt[..max_len], new_wt_loop);
        crate::sid_model::enforce_explicit_waveform_invariant(&mut g, sust_w);
    } else if choice == 2 {
        let pw_delta = if temperature >= 0.4 {
            rng.random_range(-256..=256)
        } else {
            rng.random_range(-80..=80)
        };
        g.pt_init = ((g.pt_init as i32) + pw_delta).clamp(0x0040, 0x0FC0) as u16;
        if rng.random::<f64>() < 0.65 {
            let raw_astep = rng.random_range(-3..=4);
            let astep = if raw_astep != 0 {
                (raw_astep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let max_att_t = ((16.0 * ms_scale).round() as i32).clamp(4, 127);
            g.pt_att_ticks = ((g.pt_att_ticks as i32) + astep).clamp(0, max_att_t) as u8;
            if g.pt_att_ticks > 0 {
                let att_step_lim = ((12.0 / ms_scale).round() as i32).max(1);
                let att_d_cap = ((64.0 / ms_scale).round() as i32).clamp(8, 64);
                let cur_d = if g.pt_att_delta != 0 {
                    g.pt_att_delta as i32
                } else {
                    let pool = [-20.0, -12.0, 12.0, 20.0];
                    let v = pool[rng.random_range(0..4)];
                    let r = (v / ms_scale).round() as i32;
                    if r == 0 { if v > 0.0 { 1 } else { -1 } } else { r }
                };
                g.pt_att_delta = (cur_d + rng.random_range(-att_step_lim..=att_step_lim)).clamp(-att_d_cap, att_d_cap) as i8;
            } else {
                g.pt_att_delta = 0;
            }
        }
        if g.pt_lfo_speed == 0 {
            if rng.random::<f64>() < 0.40 {
                g.pt_lfo_ticks = ((rng.random_range(16..32) as f64 * ms_scale).round() as i32).clamp(4, 127) as u8;
                g.pt_lfo_speed = ((rng.random_range(4..16) as f64 / ms_scale).round() as i32).clamp(1, 28) as u8;
            }
        } else if rng.random::<f64>() < 0.18 {
            g.pt_lfo_ticks = 0;
            g.pt_lfo_speed = 0;
        } else {
            let raw_lstep = rng.random_range(-6..=6);
            let lstep = if raw_lstep != 0 {
                (raw_lstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let lfo_step_lim = ((4.0 / ms_scale).round() as i32).max(1);
            let lfo_s_cap = ((28.0 / ms_scale).round() as i32).clamp(4, 28);
            let min_lt = ((4.0 * ms_scale).round() as i32).clamp(2, 64);
            let max_lt = ((44.0 * ms_scale).round() as i32).clamp(8, 127);
            g.pt_lfo_ticks = ((g.pt_lfo_ticks as i32) + lstep).clamp(min_lt, max_lt) as u8;
            g.pt_lfo_speed = ((g.pt_lfo_speed as i32) + rng.random_range(-lfo_step_lim..=lfo_step_lim)).clamp(0, lfo_s_cap) as u8;
        }
        if rng.random::<f64>() < 0.15 {
            // Multi-stage Pulsetable: hard PW jump or 2-stage envelope
            let pw0 = g.pt_init.clamp(0x0040, 0x0FC0);
            let pw1 = ((pw0 as i32) + rng.random_range(-0x0600..=0x0600)).clamp(0x0040, 0x0FC0) as u16;
            let t1 = ((rng.random_range(2..=8) as f64 * ms_scale).round() as i32).clamp(1, 32) as u8;
            let d1 = rng.random_range(-32i8..=32i8);
            let t2 = ((rng.random_range(2..=12) as f64 * ms_scale).round() as i32).clamp(1, 32) as u8;
            let d2 = rng.random_range(-24i8..=24i8);
            g.pt_len = 4;
            g.pt_loop = if rng.random_bool(0.30) { 2 } else { -1 };
            g.pt_l[0] = 0x80 | (((pw0 >> 8) & 0x0F) as u8);
            g.pt_r[0] = (pw0 & 0xFF) as u8;
            g.pt_l[1] = t1;
            g.pt_r[1] = d1 as u8;
            g.pt_l[2] = 0x80 | (((pw1 >> 8) & 0x0F) as u8);
            g.pt_r[2] = (pw1 & 0xFF) as u8;
            g.pt_l[3] = t2;
            g.pt_r[3] = d2 as u8;
        } else if g.pt_len > 0 && rng.random::<f64>() < 0.25 {
            g.pt_len = 0;
            g.pt_loop = -1;
        }
        sanitize_pulsetable(&mut g);
    } else {
        let cur_vd = g.vibdelay as i32;

        if cur_vd == 0 || g.has_vib == 0 {
            g.has_vib = 1;
            g.vibdelay = ((rng.random_range(1..20) as f64 * ms_scale).round() as i32).clamp(1, 220) as u8;
            let (vc, vs) = super::eval::physical_vibrato_to_gt2(
                rng.random_range(2.5f32..=8.5f32),
                rng.random_range(8.0f32..=65.0f32),
                ms,
            );
            g.vib_cmp = (g.vib_cmp & 0x80) | vc;
            g.vib_shift = vs;
        } else if rng.random::<f64>() < 0.30 {
            g.vibdelay = 0;
            g.has_vib = 0;
        } else {
            let raw_vstep = rng.random_range(-4..=4);
            let vstep = if raw_vstep != 0 {
                (raw_vstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let min_vd = ((1.0 * ms_scale).round() as i32).clamp(1, 200);
            let max_vd = ((28.0 * ms_scale).round() as i32).clamp(8, 220);
            g.vibdelay = (cur_vd + vstep).clamp(min_vd, max_vd) as u8;
            let (vc, vs) = super::eval::perturb_physical_vibrato(rng, g.vib_cmp, g.vib_shift, ms);
            g.vib_cmp = vc;
            g.vib_shift = vs;
        }
    }
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, ms);
    simplify_wavetable(&mut g);
    clamp_cmd_setsr_invariant(&mut g);
    g
}

#[cfg(test)]
mod issue66_tests {
    use super::*;
    use crate::loss::compute_audio_features;
    use std::f64::consts::TAU;

    fn render_chirp_wav(sr: u32, dur_sec: f64, f0: f64, f1: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let u = (i as f64) / (n.max(1) as f64);
            let f = f0 * (f1 / f0).powf(u);
            phase += TAU * f / (sr as f64);
            let env = (u * 25.0).min(1.0) * (1.0 - (u - 0.85).max(0.0) / 0.15).max(0.0);
            out.push((phase.sin() * env * 0.7) as f32);
        }
        out
    }

    fn render_steady_saw_wav(sr: u32, dur_sec: f64, f0: f64, vib_cents: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            let u = t / dur_sec;
            let f = if vib_cents > 0.0 {
                f0 * 2.0f64.powf((vib_cents * (TAU * 5.5 * t).sin()) / 1200.0)
            } else {
                f0
            };
            phase = (phase + f / (sr as f64)) % 1.0;
            let saw = 2.0 * phase - 1.0;
            let env = (u * 25.0).min(1.0) * (1.0 - (u - 0.85).max(0.0) / 0.15).max(0.0);
            out.push((saw * env * 0.6) as f32);
        }
        out
    }

    fn render_noisy_transient_knee_wav(sr: u32, dur_sec: f64, f0: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut lfsr = 0xACE1u32;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            phase += TAU * f0 / (sr as f64);
            let bit = (lfsr ^ (lfsr >> 2) ^ (lfsr >> 3) ^ (lfsr >> 5)) & 1;
            lfsr = (lfsr >> 1) | (bit << 15);
            let noise = if (lfsr & 1) == 0 { 1.0f64 } else { -1.0f64 };
            // Fast initial drop (first 35 ms) followed by slow sustained tail.
            let env = 0.72 * (-t / 0.025).exp() + 0.28 * (-t / 0.60).exp();
            let noise_mix = (-t / 0.022).exp();
            let sig = noise_mix * noise * 0.8 + (1.0 - noise_mix) * phase.sin();
            out.push((sig * env * 0.75) as f32);
        }
        out
    }

    #[test]
    fn test_gt2_porta_rows_match_stepper_physics() {
        let ms_scale = 2.0;
        let f_start = 440.0;
        let f_end = 660.0; // Physically achievable within GT2 1-byte speed cap (0..255) over 0.18s @ 2x
        let dur_sec = 0.18;
        let rows = compute_gt2_porta_rows(0x11, 0x80 | 45, f_start, f_end, dur_sec, ms_scale);
        assert!(rows.len() >= 3);
        assert_eq!(rows[1].0, 0xF1);
        assert_eq!(rows.last().copied(), Some((0xF1, 0x00)));
        assert!(rows[1].1 >= 1 && rows[1].1 < 255);

        let rows_dn = compute_gt2_porta_rows(0x11, 0x80 | 57, f_end, f_start, dur_sec, ms_scale);
        assert_eq!(rows_dn[1].0, 0xF2);
        assert_eq!(rows_dn.last().copied(), Some((0xF1, 0x00)));

        // Verify steep slides saturate gracefully at GT2 max byte speed 255
        let rows_steep = compute_gt2_porta_rows(0x11, 0x80 | 45, 440.0, 1760.0, 0.08, 1.0);
        assert_eq!(rows_steep[1].1, 255);

        // Verify exact tick count against Gt2TableStepper: speed * actual_ticks ≈ Δfreq_word
        let g = SidGenome {
            wt_len: rows.len() as u8,
            wt_loop: -1,
            wt_wave: {
                let mut a = [0u8; 16];
                for (i, &(w, _)) in rows.iter().enumerate() {
                    a[i] = w;
                }
                a
            },
            wt_note: {
                let mut a = [0u8; 16];
                for (i, &(_, n)) in rows.iter().enumerate() {
                    a[i] = n;
                }
                a
            },
            ..Default::default()
        };
        let renderer = crate::sid_model::FastGt2SidRenderer::new(48_000, false, 2);
        let seq = renderer.build_voice_frames_ex(&g, 57, 0.35, 1.0, 1, false, None, None, 0.0);
        let f_word_0 = seq.frame_freq[1] as i32;
        let f_word_end = *seq.frame_freq.last().unwrap() as i32;
        let expected_df = ((f_end - f_start) / crate::sid_model::PAL_SID_FREQ_SCALE) as i32;
        let actual_df = f_word_end - f_word_0;
        assert!(
            actual_df > 0 && (actual_df - expected_df).abs() < 300,
            "actual_df={actual_df}, expected_df={expected_df}"
        );
    }

    #[test]
    fn test_melodic_chirp_and_vibrato_rejection() {
        let sr = 48_000u32;
        let samples = [NoteSample { midi_pitch: 60, gate_sec: 0.45, velocity_dyn: 1.0 }];

        let wav_up = render_chirp_wav(sr, 0.50, 261.63, 523.25);
        let feat_up = compute_audio_features(&wav_up, sr, 60, Some(0.45), 0.0);
        let chirp_up = detect_melodic_chirp_from_features(&[feat_up], &samples)
            .expect("upward octave chirp must be detected");
        assert!(chirp_up.end_st > chirp_up.start_st + 2.0, "got {chirp_up:?}");

        let wav_dn = render_chirp_wav(sr, 0.50, 523.25, 261.63);
        let feat_dn = compute_audio_features(&wav_dn, sr, 72, Some(0.45), 0.0);
        let chirp_dn = detect_melodic_chirp_from_features(&[feat_dn], &[NoteSample { midi_pitch: 72, gate_sec: 0.45, velocity_dyn: 1.0 }])
            .expect("downward octave chirp must be detected");
        assert!(chirp_dn.end_st < chirp_dn.start_st - 2.0, "got {chirp_dn:?}");

        // Steady sawtooth must NOT trigger chirp, trill, knee, or noise->tone transient
        let wav_saw = render_steady_saw_wav(sr, 0.50, 261.63, 0.0);
        let feat_saw = compute_audio_features(&wav_saw, sr, 60, Some(0.45), 0.0);
        assert!(detect_melodic_chirp_from_features(std::slice::from_ref(&feat_saw), &samples).is_none());
        assert!(detect_alternating_two_tone_from_features(std::slice::from_ref(&feat_saw), &samples).is_none());
        assert!(detect_envelope_knee_from_features(std::slice::from_ref(&feat_saw), &samples).is_none());
        assert!(detect_noise_to_tone_from_features(std::slice::from_ref(&feat_saw), &samples).is_none());

        // Vibrato sawtooth must NOT false-trigger monotonic chirp detector
        let wav_vib = render_steady_saw_wav(sr, 0.60, 261.63, 45.0);
        let feat_vib = compute_audio_features(&wav_vib, sr, 60, Some(0.55), 0.0);
        assert!(
            detect_melodic_chirp_from_features(&[feat_vib], &[NoteSample { midi_pitch: 60, gate_sec: 0.55, velocity_dyn: 1.0 }]).is_none(),
            "steady vibrato must not false-trigger monotonic chirp"
        );
    }

    #[test]
    fn test_noisy_transient_knee_and_multispeed_seeds() {
        let sr = 48_000u32;
        let samples = [NoteSample { midi_pitch: 60, gate_sec: 0.45, velocity_dyn: 1.0 }];
        let wav = render_noisy_transient_knee_wav(sr, 0.50, 261.63);
        let feat = compute_audio_features(&wav, sr, 60, Some(0.45), 0.0);

        assert!(
            detect_envelope_knee_from_features(std::slice::from_ref(&feat), &samples).is_some(),
            "two-slope decay knee must be detected"
        );
        assert!(
            detect_noise_to_tone_from_features(std::slice::from_ref(&feat), &samples).is_some(),
            "noisy onset -> tonal body must be detected"
        );

        let base = SidGenome::default();
        let seeds_4x = generate_analytical_seeds_ex(&base, &samples, &[feat], sr, false, 4);
        assert!(
            seeds_4x.iter().any(|g| (0..g.wt_len as usize).any(|i| g.wt_wave[i] == 0xF5 || g.wt_wave[i] == 0xF6)),
            "must emit 0xF5/0xF6 ADSR-knee seed"
        );
        assert!(
            seeds_4x.iter().any(|g| {
                let n = g.wt_len as usize;
                let has_noise = (0..n).any(|i| g.wt_wave[i] == 0x81);
                let has_tone = (0..n).any(|i| g.wt_wave[i] == 0x41 || g.wt_wave[i] == 0x21);
                has_noise && has_tone
            }),
            "must emit 4x Noise<->Tone interleave seed"
        );
    }
}

