use super::*;

pub fn sanitize_drum_genome(g: &mut SidGenome, eff_pitch: i32, multispeed: i32) {
    let ms = multispeed.max(0);
    let (gt_hr, _) = compute_physical_gatetimers(ms);

    let a_nib = ((g.ad >> 4) & 0x0F).min(8);
    let d_nib = g.ad & 0x0F;
    let s_nib = (g.sr >> 4) & 0x0F;
    let r_nib = g.sr & 0x0F;
    g.ad = (a_nib << 4) | d_nib;
    g.sr = (s_nib << 4) | r_nib;
    g.gatetimer = gt_hr;
    g.firstwave = if g.firstwave == 0xFF { 0xFF } else { 0x09 };
    if g.vibdelay > 0 {
        g.vibdelay = g.vibdelay.clamp(1, 20);
        g.vib_cmp = g.vib_cmp.clamp(2, 12);
        g.vib_shift = g.vib_shift.clamp(1, 7);
    } else {
        g.vibdelay = 0;
    }
    g.ring_mod_ratio = if g.ring_mod_ratio.is_finite() {
        g.ring_mod_ratio.clamp(0.35, 14.0)
    } else {
        1.498
    };

    let c_note = (eff_pitch - 12).clamp(0, 95);
    let max_safe_rel = (95 - c_note).clamp(0, 36) as u8;
    let raw_len = (g.wt_len as usize).min(16);
    let mut clean_wt: Vec<(u8, u8)> = Vec::with_capacity(16);

    if raw_len == 0 {
        clean_wt.push((0x81, 0xCA));
        clean_wt.push((0x11, 0x00));
    } else {
        for i in 0..raw_len {
            let mut wb = g.wt_wave[i];
            let mut nb = g.wt_note[i];
            if wb <= 0x0F {
                wb = wb.clamp(1, 15);
                nb = 0x80;
            } else if wb >= 0xF0 {
                // GT2 commands (0xF1/0xF2 porta, 0xF5/0xF6 ADSR, 0xF7 wave): keep wb and nb intact
                if (wb & 0x0F) == 0x05 {
                    nb &= 0x0F;
                }
            } else {
                // Waveform byte (0x10..0xEF): preserve RingMod (0x04) & Hard-Sync (0x02) bits
                if nb == 0x80 {
                    // keep unchanged
                } else if nb < 0x80 {
                    nb = nb.min(max_safe_rel);
                } else {
                    let abs_n = (nb & 0x7F).clamp(6, 95);
                    nb = 0x80 | abs_n;
                }
            }
            clean_wt.push((wb, nb));
        }
    }

    if clean_wt.is_empty() || !clean_wt.iter().any(|&(w, _)| (0x10..0xF0).contains(&w)) {
        clean_wt.clear();
        clean_wt.push((0x81, 0xCA));
        clean_wt.push((0x11, 0x00));
    }

    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    g.wt_len = clean_wt.len() as u8;
    for (i, &(w, n)) in clean_wt.iter().enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = n;
    }

    if g.wt_loop >= 0 {
        let lp_i = g.wt_loop as usize;
        if lp_i < clean_wt.len()
            && clean_wt[lp_i..]
                .iter()
                .any(|&(w, _)| (0x10..0xF0).contains(&w))
        {
            g.wt_loop = lp_i as i8;
        } else {
            g.wt_loop = -1;
        }
    } else {
        g.wt_loop = -1;
    }

    sanitize_pulsetable(g);
}

#[allow(clippy::too_many_arguments)]
pub(super) fn make_drum_genome(
    wt_rows: &[(u8, u8)],
    pw_val: u16,
    wt_loop: i8,
    ad_v: u8,
    sr_v: u8,
    gt_hr: u8,
    ring_mod_ratio: f32,
    eff_pitch: i32,
    ms: i32,
) -> SidGenome {
    let mut g = SidGenome::default();
    g.role_ch = 2;
    g.ad = ad_v;
    g.sr = sr_v;
    g.wt_len = wt_rows.len().min(16) as u8;
    g.wt_loop = wt_loop;
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, n)) in wt_rows.iter().take(16).enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = n;
    }
    g.pt_init = pw_val;
    g.pt_att_ticks = 0;
    g.pt_att_delta = 0;
    g.pt_lfo_ticks = 0;
    g.pt_lfo_speed = 0;
    g.vibdelay = 0;
    g.vib_cmp = 4;
    g.vib_shift = 4;
    g.gatetimer = gt_hr;
    g.firstwave = 0x09;
    g.ring_mod_ratio = ring_mod_ratio;
    sanitize_drum_genome(&mut g, eff_pitch, ms);
    g
}

pub fn build_drum_candidate_genomes(eff_pitch: i32, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let d1 = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d2 = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d_shim = ((0.75 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;

    let mut archetypes: Vec<(Vec<(u8, u8)>, u16, i8)> = vec![
        // 1. Bass Drum / Kick (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xB8), (0x11, 0x98), (0x11, 0x90), (0x11, 0x8A)], 0x0400, -1),
        (vec![(0x81, 0xC2), (0x41, 0x9E), (0x11, 0x96), (0x11, 0x8F), (0x11, 0x8A), (0x11, 0x86)], 0x0600, -1),
        (vec![(0x81, 0xBC), (0x21, 0x96), (0x11, 0x8E), (0x11, 0x88)], 0x0400, -1),
        (vec![(0x11, 0xA0), (0x11, 0x96), (0x11, 0x8E), (0x11, 0x89), (0x11, 0x86)], 0x0400, -1),
        (vec![(0x81, 0xBC), (0x11, 0x9C), (0xF2, p_spd(0x48))], 0x0400, -1),
        (vec![(0x81, 0xC0), (0x11, 0xA0), (0xF2, p_spd(0x64)), (d4, 0x80), (0xF2, p_spd(0x12))], 0x0400, -1),
        (vec![(0x11, 0xA2), (0xF2, p_spd(0x58)), (d4, 0x80), (0xF2, p_spd(0x10))], 0x0400, -1),
        (vec![(0x81, 0xC4), (0x41, 0xA2), (0x11, 0x96), (0xF2, p_spd(0x40))], 0x0600, -1),
        // 2. Toms / Floor Tom / Conga / Bongo (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xC0), (0x11, 0xA4), (0x11, 0x9C), (0x11, 0x95), (0x11, 0x90), (0x11, 0x8C)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0xAC), (0x11, 0xA4), (0x11, 0x9D), (0x11, 0x98)], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB4), (0x11, 0xAC), (0x11, 0xA5), (0x11, 0xA0)], 0x0500, -1),
        (vec![(0x81, 0xD2), (0x11, 0xB8), (0x11, 0xB1), (0x11, 0xAD)], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x41, 0xA8), (0x11, 0xA0), (0x11, 0x98), (0x11, 0x92)], 0x0680, -1),
        (vec![(0x81, 0xCE), (0x41, 0xB2), (0x11, 0xAA), (0x11, 0xA3)], 0x0680, -1),
        (vec![(0x11, 0xAC), (0x11, 0xA3), (0x11, 0x9E)], 0x0500, -1),
        (vec![(0x11, 0xB6), (0x11, 0xAE), (0x11, 0xA9)], 0x0500, -1),
        (vec![(0x51, 0xB0), (0x11, 0xA6), (0x11, 0xA2)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0x0C), (0x11, 0x05), (0x11, 0x00)], 0x0500, -1),
        (vec![(0x81, 0xC4), (0x11, 0xA6), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x08))], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x11, 0xAE), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x06))], 0x0500, -1),
        (vec![(0x81, 0xCE), (0x11, 0xB4), (0xF2, p_spd(0x44)), (d4, 0x80), (0xF2, p_spd(0x04))], 0x0500, -1),
        // 3. Snare / Clap / Rimshot
        (vec![(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1),
        (vec![(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE), (0x11, 0xA4), (0x81, 0xC8)], 0x0540, -1),
        (vec![(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 4),
        (vec![(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0), (0x11, 0x9E), (0x81, 0xCC)], 0x0500, -1),
        (vec![(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1),
        (vec![(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x41, 0xA6), (0x81, 0xB4)], 0x0500, -1),
        // 4. Cymbal / Hi-Hat / Tambourine / Shaker (clean noise + noise-shimmer)
        (vec![(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1),
        (vec![(0x81, 0xE2), (0x81, 0xDA), (0x81, 0xDF)], 0x0400, 0),
        (vec![(0x81, 0xDF), (0x81, 0xD6), (0x81, 0xDC), (0x81, 0xD2)], 0x0400, 1),
        (vec![(0x81, 0xDC), (0x81, 0xD2), (0x81, 0xD8), (0x81, 0xCE)], 0x0400, 1),
        (vec![(0x81, 0xDE), (0x51, 0xD4), (0x81, 0xDA), (0x81, 0xD4)], 0x0380, 2),
        (vec![(0x81, 0xDF), (0x81, 0xD8), (0x81, 0xDD)], 0x0400, 1),
        (vec![(0x81, 0xD6), (0x51, 0xCA), (0x81, 0xD0)], 0x0480, -1),
        (vec![(0x81, 0xDD)], 0x0400, -1),
        // 5. Triangle / Cowbell / Woodblock / Claves
        (vec![(0x51, 0xDA), (0x11, 0xD4)], 0x0380, -1),
        (vec![(0x51, 0xCE), (0x11, 0xC8)], 0x0400, -1),
        (vec![(0x41, 0xC6), (0x11, 0xBE)], 0x0300, -1),
        (vec![(0x11, 0xD8), (0x11, 0xD2)], 0x0400, -1),
        (vec![(0x81, 0xD8), (0x51, 0xCE), (0x11, 0xC8)], 0x0380, -1),
        (vec![(0x51, 0xBC), (0x11, 0xB4)], 0x0480, -1),
        // 6. Rising Pitch-Sweep (0xF1 Portamento Up: Cuica / Timbale / Agogo / Whistle / Rising Tom)
        (vec![(0x11, 0xB0), (0xF1, p_spd(0x38))], 0x0500, -1),
        (vec![(0x11, 0xB8), (0xF1, p_spd(0x48)), (d4, 0x80), (0xF1, p_spd(0x10))], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB6), (0xF1, p_spd(0x30))], 0x0500, -1),
        (vec![(0x21, 0xB4), (0xF1, p_spd(0x28))], 0x0500, -1),
        (vec![(0x51, 0xBC), (0xF1, p_spd(0x24))], 0x0400, -1),
        (vec![(0x11, 0xC4), (d2, 0x80), (0xF1, p_spd(0x34))], 0x0400, -1),
        // 7. Ratchet / Scrape / Rattle (Guiro / Vibraslap / Tambourine)
        (vec![(0x81, 0xD8), (d1, 0x80), (0x80, 0x00), (d1, 0x80), (0x81, 0xDE), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
        (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xC8), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0500, 0),
        (vec![(0x81, 0xDC), (0xF1, p_spd(0x20)), (d2, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
    ];

    if ms >= 2 {
        let d_kick = ((0.5 * ms_scale).round() as i32).clamp(1, 15) as u8;
        archetypes.extend([
            (vec![(0x81, 0xC8), (d_kick, 0x80), (0x41, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0600, -1),
            (vec![(0x81, 0xC6), (d_kick, 0x80), (0x21, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x41, 0x9E), (d1, 0x80), (0x11, 0x94), (d1, 0x80), (0x11, 0x8C)], 0x0600, -1),
            (vec![(0x81, 0xC0), (d1, 0x80), (0x21, 0x98), (d1, 0x80), (0x11, 0x90), (d1, 0x80), (0x11, 0x88)], 0x0500, -1),
            (vec![(0x81, 0xBC), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x92), (d1, 0x80), (0x11, 0x8A), (0x11, 0x86)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x11, 0xA6), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x93), (0x11, 0x8E)], 0x0500, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x41, 0xAC), (d1, 0x80), (0x11, 0xA2), (d1, 0x80), (0x11, 0x98)], 0x0680, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x11, 0xB2), (d1, 0x80), (0x11, 0xA8), (d1, 0x80), (0x11, 0xA0)], 0x0500, -1),
            (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xAA), (d1, 0x80), (0x81, 0xCE), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 6),
            (vec![(0x81, 0xD2), (0x41, 0xA8), (d1, 0x80), (0x81, 0xD0), (0x11, 0xA2), (d1, 0x80), (0x81, 0xC8)], 0x0540, -1),
            (vec![(0x81, 0xD8), (d1, 0x80), (0x41, 0xAE), (d1, 0x80), (0x81, 0xD4)], 0x0380, -1),
            (vec![(0x81, 0xDF), (d_shim, 0x80), (0x81, 0xD6), (d_shim, 0x80), (0x81, 0xDC), (d_shim, 0x80)], 0x0400, 2),
            (vec![(0x81, 0xDC), (d2, 0x80), (0x51, 0xD2), (0x81, 0xDA), (d_shim, 0x80), (0x81, 0xD2), (d_shim, 0x80)], 0x0380, 3),
            (vec![(0x51, 0xD8), (d1, 0x80), (0x11, 0xD2)], 0x0380, -1),
            (vec![(0x51, 0xCE), (d1, 0x80), (0x11, 0xC8)], 0x0400, -1),
        ]);
    }

    let env_triplets: [(u8, u8); 6] = [
        (0x02, 0x02),
        (0x04, 0x04),
        (0x07, 0x26),
        (0x08, 0x27),
        (0x09, 0x19),
        (0x0A, 0x0A),
    ];

    let rm_waves: [u8; 9] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57, 0x35, 0x65, 0x75];
    let rm_notes: [u8; 8] = [0xB4, 0xBA, 0xC0, 0xC6, 0xCE, 0xD6, 0xDC, 0xE2];
    let rm_ratios: [f32; 13] = [0.55, 0.667, 0.707, 0.85, 1.26, 1.414, 1.587, 1.85, 2.24, 2.756, 3.45, 4.30, 5.12];
    let rm_envs: [(u8, u8); 3] = [(0x06, 0x06), (0x08, 0x08), (0x0A, 0x2A)];

    let mut cands = Vec::with_capacity(
        archetypes.len() * env_triplets.len()
            + rm_waves.len() * rm_notes.len() * rm_ratios.len() * rm_envs.len()
            + 4 * 3 * rm_ratios.len() * 2
            + 64,
    );
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms,
            ));
        }
    }

    // 5c. Mid-WT Gate-Off (Bit 0 = 0) & Re-Gating (1 -> 0 -> 1) archetypes for transient shaping & Guiro/Vibraslap/Clap
    // 5d. High-Metallic 0x81-Strike + RingMod Sustain (Open Triangle / Ride Bell / Ride Cymbal)
    for &w_rm in &[0x15u8, 0x55u8, 0x35u8] {
        for &n_rm in &[0xCEu8, 0xD6u8, 0xDCu8, 0xE2u8] {
            for &ratio in &[1.414f32, 2.24f32, 2.756f32, 3.45f32] {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x0Au8, 0x0Au8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xDF), (d1, 0x80), (w_rm, n_rm)],
                        0x0400, -1, ad_v, sr_v, gt_hr, ratio, eff_pitch, ms,
                    ));
                }
            }
        }
    }

    for &(w_on, w_off, n_g) in &[
        (0x81u8, 0x80u8, 0xD2u8),
        (0x41, 0x40, 0xBC),
        (0x11, 0x10, 0xBA),
    ] {
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g)],
            0x0400, -1, 0x03, 0xC4, gt_hr, 1.498, eff_pitch, ms,
        ));
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g), (d1, 0x80), (w_on, n_g)],
            0x0400, 0, 0x02, 0x84, gt_hr, 1.498, eff_pitch, ms,
        ));
    }

    // 5b. Two-stage decay-knee archetypes using 0xF5 (SETAD) & 0xF6 (SETSR)
    for &(w_k, n_k) in &[(0x11u8, 0xB0u8), (0x21, 0xB8), (0x81, 0xD8), (0x51, 0xC2)] {
        for &(ad_init, sr_init, f6_sr) in &[
            (0x03u8, 0xC4u8, 0x24u8),
            (0x02, 0xF3, 0x16),
            (0x04, 0xA6, 0x07),
        ] {
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d2, 0x80), (0xF6, f6_sr)],
                0x0400,
                -1,
                ad_init,
                sr_init,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d1, 0x80), (0xF5, 0x06), (0xF6, f6_sr)],
                0x0400,
                -1,
                0x01,
                0xE5,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 6. Clean metallic RingMod / Hard-Sync sweep (dual inharmonic partials for Cowbell/Bell/Metal)
    for &w in &rm_waves {
        for &note_b in &rm_notes {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &rm_envs {
                    cands.push(make_drum_genome(
                        &[(w, note_b)],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }
    for &w in &[0x15u8, 0x55, 0x13, 0x53] {
        for &note_b in &[0xB8u8, 0xC0, 0xC8] {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x09u8, 0x19u8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xCE), (w, note_b)],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }

    cands
}

pub(super) fn build_drum_candidate_genomes_with_probe(eff_pitch: i32, multispeed: i32) -> (Vec<SidGenome>, usize) {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let d1 = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d2 = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d_shim = ((0.75 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;

    let mut archetypes: Vec<(Vec<(u8, u8)>, u16, i8)> = vec![
        // 1. Bass Drum / Kick (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xB8), (0x11, 0x98), (0x11, 0x90), (0x11, 0x8A)], 0x0400, -1),
        (vec![(0x81, 0xC2), (0x41, 0x9E), (0x11, 0x96), (0x11, 0x8F), (0x11, 0x8A), (0x11, 0x86)], 0x0600, -1),
        (vec![(0x81, 0xBC), (0x21, 0x96), (0x11, 0x8E), (0x11, 0x88)], 0x0400, -1),
        (vec![(0x11, 0xA0), (0x11, 0x96), (0x11, 0x8E), (0x11, 0x89), (0x11, 0x86)], 0x0400, -1),
        (vec![(0x81, 0xBC), (0x11, 0x9C), (0xF2, p_spd(0x48))], 0x0400, -1),
        (vec![(0x81, 0xC0), (0x11, 0xA0), (0xF2, p_spd(0x64)), (d4, 0x80), (0xF2, p_spd(0x12))], 0x0400, -1),
        (vec![(0x11, 0xA2), (0xF2, p_spd(0x58)), (d4, 0x80), (0xF2, p_spd(0x10))], 0x0400, -1),
        (vec![(0x81, 0xC4), (0x41, 0xA2), (0x11, 0x96), (0xF2, p_spd(0x40))], 0x0600, -1),
        // 2. Toms / Floor Tom / Conga / Bongo (stepped + smooth 0xF2 pitch-slide)
        (vec![(0x81, 0xC0), (0x11, 0xA4), (0x11, 0x9C), (0x11, 0x95), (0x11, 0x90), (0x11, 0x8C)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0xAC), (0x11, 0xA4), (0x11, 0x9D), (0x11, 0x98)], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB4), (0x11, 0xAC), (0x11, 0xA5), (0x11, 0xA0)], 0x0500, -1),
        (vec![(0x81, 0xD2), (0x11, 0xB8), (0x11, 0xB1), (0x11, 0xAD)], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x41, 0xA8), (0x11, 0xA0), (0x11, 0x98), (0x11, 0x92)], 0x0680, -1),
        (vec![(0x81, 0xCE), (0x41, 0xB2), (0x11, 0xAA), (0x11, 0xA3)], 0x0680, -1),
        (vec![(0x11, 0xAC), (0x11, 0xA3), (0x11, 0x9E)], 0x0500, -1),
        (vec![(0x11, 0xB6), (0x11, 0xAE), (0x11, 0xA9)], 0x0500, -1),
        (vec![(0x51, 0xB0), (0x11, 0xA6), (0x11, 0xA2)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x11, 0x0C), (0x11, 0x05), (0x11, 0x00)], 0x0500, -1),
        (vec![(0x81, 0xC4), (0x11, 0xA6), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x08))], 0x0500, -1),
        (vec![(0x81, 0xCA), (0x11, 0xAE), (0xF2, p_spd(0x50)), (d5, 0x80), (0xF2, p_spd(0x06))], 0x0500, -1),
        (vec![(0x81, 0xCE), (0x11, 0xB4), (0xF2, p_spd(0x44)), (d4, 0x80), (0xF2, p_spd(0x04))], 0x0500, -1),
        // 3. Snare / Clap / Rimshot
        (vec![(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1),
        (vec![(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE), (0x11, 0xA4), (0x81, 0xC8)], 0x0540, -1),
        (vec![(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 4),
        (vec![(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0), (0x11, 0x9E), (0x81, 0xCC)], 0x0500, -1),
        (vec![(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1),
        (vec![(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1),
        (vec![(0x81, 0xC6), (0x41, 0xA6), (0x81, 0xB4)], 0x0500, -1),
        // 4. Cymbal / Hi-Hat / Tambourine / Shaker (clean noise + noise-shimmer)
        (vec![(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1),
        (vec![(0x81, 0xE2), (0x81, 0xDA), (0x81, 0xDF)], 0x0400, 0),
        (vec![(0x81, 0xDF), (0x81, 0xD6), (0x81, 0xDC), (0x81, 0xD2)], 0x0400, 1),
        (vec![(0x81, 0xDC), (0x81, 0xD2), (0x81, 0xD8), (0x81, 0xCE)], 0x0400, 1),
        (vec![(0x81, 0xDE), (0x51, 0xD4), (0x81, 0xDA), (0x81, 0xD4)], 0x0380, 2),
        (vec![(0x81, 0xDF), (0x81, 0xD8), (0x81, 0xDD)], 0x0400, 1),
        (vec![(0x81, 0xD6), (0x51, 0xCA), (0x81, 0xD0)], 0x0480, -1),
        (vec![(0x81, 0xDD)], 0x0400, -1),
        // 5. Triangle / Cowbell / Woodblock / Claves
        (vec![(0x51, 0xDA), (0x11, 0xD4)], 0x0380, -1),
        (vec![(0x51, 0xCE), (0x11, 0xC8)], 0x0400, -1),
        (vec![(0x41, 0xC6), (0x11, 0xBE)], 0x0300, -1),
        (vec![(0x11, 0xD8), (0x11, 0xD2)], 0x0400, -1),
        (vec![(0x81, 0xD8), (0x51, 0xCE), (0x11, 0xC8)], 0x0380, -1),
        (vec![(0x51, 0xBC), (0x11, 0xB4)], 0x0480, -1),
        // 6. Rising Pitch-Sweep (0xF1 Portamento Up: Cuica / Timbale / Agogo / Whistle / Rising Tom)
        (vec![(0x11, 0xB0), (0xF1, p_spd(0x38))], 0x0500, -1),
        (vec![(0x11, 0xB8), (0xF1, p_spd(0x48)), (d4, 0x80), (0xF1, p_spd(0x10))], 0x0500, -1),
        (vec![(0x81, 0xCC), (0x11, 0xB6), (0xF1, p_spd(0x30))], 0x0500, -1),
        (vec![(0x21, 0xB4), (0xF1, p_spd(0x28))], 0x0500, -1),
        (vec![(0x51, 0xBC), (0xF1, p_spd(0x24))], 0x0400, -1),
        (vec![(0x11, 0xC4), (d2, 0x80), (0xF1, p_spd(0x34))], 0x0400, -1),
        // 7. Ratchet / Scrape / Rattle (Guiro / Vibraslap / Tambourine)
        (vec![(0x81, 0xD8), (d1, 0x80), (0x80, 0x00), (d1, 0x80), (0x81, 0xDE), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
        (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xC8), (d1, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0500, 0),
        (vec![(0x81, 0xDC), (0xF1, p_spd(0x20)), (d2, 0x80), (0x80, 0x00), (d1, 0x80)], 0x0400, 0),
    ];

    if ms >= 2 {
        let d_kick = ((0.5 * ms_scale).round() as i32).clamp(1, 15) as u8;
        archetypes.extend([
            (vec![(0x81, 0xC8), (d_kick, 0x80), (0x41, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0600, -1),
            (vec![(0x81, 0xC6), (d_kick, 0x80), (0x21, 0x0C), (d_kick, 0x80), (0x11, 0x05), (d_kick, 0x80), (0x11, 0x00)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x41, 0x9E), (d1, 0x80), (0x11, 0x94), (d1, 0x80), (0x11, 0x8C)], 0x0600, -1),
            (vec![(0x81, 0xC0), (d1, 0x80), (0x21, 0x98), (d1, 0x80), (0x11, 0x90), (d1, 0x80), (0x11, 0x88)], 0x0500, -1),
            (vec![(0x81, 0xBC), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x92), (d1, 0x80), (0x11, 0x8A), (0x11, 0x86)], 0x0500, -1),
            (vec![(0x81, 0xC4), (d1, 0x80), (0x11, 0xA6), (d1, 0x80), (0x11, 0x9C), (d1, 0x80), (0x11, 0x93), (0x11, 0x8E)], 0x0500, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x41, 0xAC), (d1, 0x80), (0x11, 0xA2), (d1, 0x80), (0x11, 0x98)], 0x0680, -1),
            (vec![(0x81, 0xCC), (d1, 0x80), (0x11, 0xB2), (d1, 0x80), (0x11, 0xA8), (d1, 0x80), (0x11, 0xA0)], 0x0500, -1),
            (vec![(0x81, 0xD4), (d1, 0x80), (0x41, 0xAA), (d1, 0x80), (0x81, 0xCE), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 6),
            (vec![(0x81, 0xD2), (0x41, 0xA8), (d1, 0x80), (0x81, 0xD0), (0x11, 0xA2), (d1, 0x80), (0x81, 0xC8)], 0x0540, -1),
            (vec![(0x81, 0xD8), (d1, 0x80), (0x41, 0xAE), (d1, 0x80), (0x81, 0xD4)], 0x0380, -1),
            (vec![(0x81, 0xDF), (d_shim, 0x80), (0x81, 0xD6), (d_shim, 0x80), (0x81, 0xDC), (d_shim, 0x80)], 0x0400, 2),
            (vec![(0x81, 0xDC), (d2, 0x80), (0x51, 0xD2), (0x81, 0xDA), (d_shim, 0x80), (0x81, 0xD2), (d_shim, 0x80)], 0x0380, 3),
            (vec![(0x51, 0xD8), (d1, 0x80), (0x11, 0xD2)], 0x0380, -1),
            (vec![(0x51, 0xCE), (d1, 0x80), (0x11, 0xC8)], 0x0400, -1),
        ]);
    }

    let env_triplets: [(u8, u8); 6] = [
        (0x02, 0x02),
        (0x04, 0x04),
        (0x07, 0x26),
        (0x08, 0x27),
        (0x09, 0x19),
        (0x0A, 0x0A),
    ];

    let mut cands = Vec::with_capacity(archetypes.len() * env_triplets.len() + 450);
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms,
            ));
        }
    }

    // 5d. High-Metallic 0x81-Strike + RingMod Sustain (Open Triangle / Ride Bell / Ride Cymbal)
    for &w_rm in &[0x15u8, 0x55u8, 0x35u8] {
        for &n_rm in &[0xCEu8, 0xD6u8, 0xDCu8, 0xE2u8] {
            for &ratio in &[1.414f32, 2.24f32, 2.756f32, 3.45f32] {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x0Au8, 0x0Au8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xDF), (d1, 0x80), (w_rm, n_rm)],
                        0x0400, -1, ad_v, sr_v, gt_hr, ratio, eff_pitch, ms,
                    ));
                }
            }
        }
    }

    // 5c. Mid-WT Gate-Off & Re-Gating
    for &(w_on, w_off, n_g) in &[
        (0x81u8, 0x80u8, 0xD2u8),
        (0x41, 0x40, 0xBC),
        (0x11, 0x10, 0xBA),
    ] {
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g)],
            0x0400, -1, 0x03, 0xC4, gt_hr, 1.498, eff_pitch, ms,
        ));
        cands.push(make_drum_genome(
            &[(w_on, n_g), (d1, 0x80), (w_off, n_g), (d1, 0x80), (w_on, n_g)],
            0x0400, 0, 0x02, 0x84, gt_hr, 1.498, eff_pitch, ms,
        ));
    }

    // 5b. Two-stage decay-knee archetypes using 0xF5 (SETAD) & 0xF6 (SETSR)
    for &(w_k, n_k) in &[(0x11u8, 0xB0u8), (0x21, 0xB8), (0x81, 0xD8), (0x51, 0xC2)] {
        for &(ad_init, sr_init, f6_sr) in &[
            (0x03u8, 0xC4u8, 0x24u8),
            (0x02, 0xF3, 0x16),
            (0x04, 0xA6, 0x07),
        ] {
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d2, 0x80), (0xF6, f6_sr)],
                0x0400, -1, ad_init, sr_init, gt_hr, 1.498, eff_pitch, ms,
            ));
            cands.push(make_drum_genome(
                &[(w_k, n_k), (d1, 0x80), (0xF5, 0x06), (0xF6, f6_sr)],
                0x0400, -1, 0x01, 0xE5, gt_hr, 1.498, eff_pitch, ms,
            ));
        }
    }

    // Compact 288-candidate RingMod / Hard-Sync probe (9 waves * 4 notes * 8 ratios)
    let probe_start = cands.len();
    const RM_WAVES: [u8; 9] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57, 0x35, 0x65, 0x75];
    const RM_PROBE_NOTES: [u8; 4] = [0xB4, 0xC0, 0xCE, 0xDC];
    const RM_PROBE_RATIOS: [f32; 8] = [0.55, 0.707, 1.26, 1.414, 1.85, 2.24, 3.45, 5.12];
    for &w in &RM_WAVES {
        for &note_b in &RM_PROBE_NOTES {
            for &ratio in &RM_PROBE_RATIOS {
                cands.push(make_drum_genome(
                    &[(w, note_b)],
                    0x0500, -1, 0x08, 0x08, gt_hr, ratio, eff_pitch, ms,
                ));
            }
        }
    }

    (cands, probe_start)
}

pub(super) fn build_drum_rm_sync_full_grid(eff_pitch: i32, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let rm_waves: [u8; 9] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57, 0x35, 0x65, 0x75];
    let rm_notes: [u8; 8] = [0xB4, 0xBA, 0xC0, 0xC6, 0xCE, 0xD6, 0xDC, 0xE2];
    let rm_ratios: [f32; 13] = [0.55, 0.667, 0.707, 0.85, 1.26, 1.414, 1.587, 1.85, 2.24, 2.756, 3.45, 4.30, 5.12];
    let rm_envs: [(u8, u8); 3] = [(0x06, 0x06), (0x08, 0x08), (0x0A, 0x2A)];
    let rm_probe_notes: [u8; 4] = [0xB4, 0xC0, 0xCE, 0xDC];
    let rm_probe_ratios: [f32; 8] = [0.55, 0.707, 1.26, 1.414, 1.85, 2.24, 3.45, 5.12];

    let mut cands = Vec::with_capacity(9 * 8 * 13 * 3 + 4 * 3 * 13 * 2 - 288);
    for &w in &rm_waves {
        for &note_b in &rm_notes {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &rm_envs {
                    if (ad_v, sr_v) == (0x08, 0x08)
                        && rm_probe_notes.contains(&note_b)
                        && rm_probe_ratios.contains(&ratio)
                    {
                        continue;
                    }
                    cands.push(make_drum_genome(
                        &[(w, note_b)],
                        0x0500, -1, ad_v, sr_v, gt_hr, ratio, eff_pitch, ms,
                    ));
                }
            }
        }
    }
    for &w in &[0x15u8, 0x55, 0x13, 0x53] {
        for &note_b in &[0xB8u8, 0xC0, 0xC8] {
            for &ratio in &rm_ratios {
                for &(ad_v, sr_v) in &[(0x07u8, 0x07u8), (0x09u8, 0x19u8)] {
                    cands.push(make_drum_genome(
                        &[(0x81, 0xCE), (w, note_b)],
                        0x0500, -1, ad_v, sr_v, gt_hr, ratio, eff_pitch, ms,
                    ));
                }
            }
        }
    }
    cands
}

pub(super) fn build_drum_filter_grid() -> Vec<FilterSpec> {
    let mut grid = Vec::with_capacity(64);
    // 1. Highpass (0xC0): crucial for Hi-Hats, Crash, Shaker, Clap crispness (incl. high-cut/high-res)
    for &cut in &[0x18u8, 0x30, 0x48, 0x64, 0x80, 0xA0, 0xC0, 0xDC, 0xF0] {
        for &res in &[0u8, 3, 6, 11, 14] {
            if cut < 0xA0 && res > 8 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 2. Bandpass (0xA0): crucial for Snare body, Clap slap, Cowbell/Woodblock formants, high metal peaks
    for &cut in &[0x24u8, 0x40, 0x5C, 0x78, 0x98, 0xB8, 0xD4, 0xEC] {
        for &res in &[1u8, 4, 7, 11, 14] {
            if cut < 0x98 && res > 8 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 3. Lowpass (0x90): crucial for warm Kick, Tom, muted Cowbell
    for &cut in &[0x18u8, 0x30, 0x4C, 0x6C, 0x90, 0xB8] {
        for &res in &[0u8, 3, 6] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4. HP+BP combo (0xE0): crisp focused metallic shimmer (incl. high-cut/high-res)
    for &cut in &[0x30u8, 0x50, 0x70, 0x94, 0xBC, 0xE0, 0xF2] {
        for &res in &[1u8, 4, 10, 14] {
            if cut < 0x94 && res > 6 {
                continue;
            }
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xE0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4b. LP+HP Notch (0xD0): simultaneous low shell + high sizzle (Snare, Pedal HH)
    for &cut in &[0x28u8, 0x48, 0x68, 0x8C, 0xB4, 0xD8] {
        for &res in &[1u8, 5, 11] {
            grid.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xD0,
                filt_cutoff: cut,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    // 4c. LP+BP (0xB0) & LP+BP+HP All-Sum (0xF0): resonant body formants
    for &(mode, cut, res) in &[
        (0xB0u8, 0x2Cu8, 4u8),
        (0xB0, 0x4C, 7),
        (0xB0, 0x74, 10),
        (0xB0, 0xA0, 12),
        (0xF0, 0x40, 6),
        (0xF0, 0x78, 10),
        (0xF0, 0xB0, 13),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut,
            filt_res: res,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        });
    }
    // 5. Dynamic Filter-Envelope Sweeps across LP, BP, HP, HP+BP, LP+BP, Notch
    let mode_sweeps: [(u8, u8, u8, i8); 18] = [
        // Closing / Opening LP (0x90)
        (0x90, 0x88, 7, -14),
        (0x90, 0xB8, 10, -13),
        (0x90, 0xD8, 8, -18),
        (0x90, 0x16, 8, 10),
        (0x90, 0x20, 12, 9),
        (0x90, 0x2C, 8, 16),
        // Closing / Opening BP (0xA0)
        (0xA0, 0xA0, 8, -13),
        (0xA0, 0xC8, 8, -14),
        (0xA0, 0x20, 8, 11),
        (0xA0, 0x30, 8, 14),
        // HP (0xC0) & HP+BP (0xE0) transient sweeps
        (0xC0, 0xC0, 7, -12),
        (0xC0, 0x40, 8, 14),
        (0xE0, 0xD8, 7, -12),
        (0xE0, 0x58, 8, 12),
        // LP+BP (0xB0) & Notch (0xD0) sweeps
        (0xB0, 0xA8, 8, -12),
        (0xB0, 0x24, 8, 12),
        (0xD0, 0xB8, 8, -11),
        (0xD0, 0x38, 8, 11),
    ];
    for &(mode, start_c, ticks, step) in &mode_sweeps {
        for &res in &[3u8, 8, 12] {
            let mut fs = FilterSpec {
                filt_enabled: 1,
                filt_mode: mode,
                filt_res: res,
                filt_voice_mask: 0x07,
                filt_env_start: start_c,
                filt_env_ticks: ticks,
                filt_env_step: step,
                ..FilterSpec::default()
            };
            sanitize_drum_filter(&mut fs);
            grid.push(fs);
        }
    }
    // 6. Filter-LFO shimmer presets (Vibraslap, Guiro, Tambourine, Ride)
    for &(mode, cut, res, lfo_t, lfo_s) in &[
        (0xA0u8, 0x70u8, 9u8, 8u8, 4u8),
        (0xC0, 0x88, 8, 6, 5),
        (0xE0, 0x98, 10, 8, 4),
        (0xD0, 0x60, 7, 10, 3),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut,
            filt_res: res,
            filt_voice_mask: 0x07,
            filt_lfo_ticks: lfo_t,
            filt_lfo_speed: lfo_s,
            ..FilterSpec::default()
        });
    }
    // 7. 2-Stage GT2 Filter Tables (Mid-Note Filter-Bypass / Mode- & Resonance-Switch)
    for &(s1_mode, s1_cut, s1_res, delay, s2_mode, s2_cut, s2_res) in &[
        // Frame 0..1 DRY Bypass (sharp transient) -> LP/BP body
        (0x00u8, 0x80u8, 0u8, 1u8, 0x90u8, 0x3Cu8, 5u8),
        (0x00, 0x80, 0, 2, 0x90, 0x48, 6),
        (0x00, 0x80, 0, 1, 0xA0, 0x64, 8),
        // Frame 0..1 HP/BP (crisp transient) -> LP / Notch body
        (0xC0, 0x90, 6, 1, 0x90, 0x40, 4),
        (0xE0, 0xA8, 9, 2, 0xD0, 0x58, 6),
        (0xA0, 0x88, 8, 2, 0x90, 0x34, 5),
    ] {
        grid.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: s1_mode,
            filt_cutoff: s1_cut,
            filt_res: s1_res,
            filt_voice_mask: 0x07,
            filt_stage2_delay: delay,
            filt_stage2_mode: s2_mode,
            filt_stage2_cutoff: s2_cut,
            filt_stage2_res_mask: (s2_res << 4) | 0x07,
            ..FilterSpec::default()
        });
    }
    grid
}

#[derive(Hash, Eq, PartialEq)]
pub(super) struct DrumBaseKey {
    ad: u8,
    sr: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 16],
    wt_note: [u8; 16],
    pt_init: u16,
    pt_att_ticks: u8,
    pt_att_delta: i8,
    pt_lfo_ticks: u8,
    pt_lfo_speed: u8,
    rm_bits: u32,
}

pub(super) fn drum_base_key(g: &SidGenome) -> DrumBaseKey {
    let mut w = [0u8; 16];
    let mut n = [0u8; 16];
    let k = (g.wt_len as usize).min(16);
    w[..k].copy_from_slice(&g.wt_wave[..k]);
    n[..k].copy_from_slice(&g.wt_note[..k]);
    DrumBaseKey {
        ad: g.ad,
        sr: g.sr,
        wt_len: g.wt_len,
        wt_loop: g.wt_loop,
        wt_wave: w,
        wt_note: n,
        pt_init: g.pt_init,
        pt_att_ticks: g.pt_att_ticks,
        pt_att_delta: g.pt_att_delta,
        pt_lfo_ticks: g.pt_lfo_ticks,
        pt_lfo_speed: g.pt_lfo_speed,
        rm_bits: g.ring_mod_ratio.to_bits(),
    }
}

/// Structural WT mutation operator for Joint SA: mutates `wt_wave` (incl. 8580 combo & RM/Sync),
/// inserts/deletes/duplicates rows, inserts/edits `0xF1`/`0xF2` portamento, `0xF5`/`0xF6` ADSR knees,
/// `0x01..0x0F` delays, and `wt_loop`.
pub(super) fn mutate_drum_wt_structural(g: &mut SidGenome, rng: &mut SmallRng, eff_pitch: i32, ms: i32) {
    const WAVE_POOL: [u8; 22] = [
        0x11, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81,
        0x15, 0x35, 0x55, 0x75, 0x13, 0x53, 0x17, 0x57,
        0x43, 0x83, 0x23, 0x45, 0x47, 0x65,
    ];
    let n = (g.wt_len as usize).clamp(1, 16);
    let choice = rng.random_range(0..8);
    match choice {
        // 0: Mutate waveform byte on an existing waveform row
        0 => {
            let row = rng.random_range(0..n);
            if (0x10..0xF0).contains(&g.wt_wave[row]) {
                g.wt_wave[row] = WAVE_POOL[rng.random_range(0..WAVE_POOL.len())];
            }
        }
        // 1: Insert a delay (0x01..0x06) or duplicate/insert a wave row
        1 if n < 15 => {
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            if rng.random_range(0..2) == 0 {
                g.wt_wave[pos] = rng.random_range(1u8..=5u8);
                g.wt_note[pos] = 0x80;
            } else {
                g.wt_wave[pos] = WAVE_POOL[rng.random_range(0..WAVE_POOL.len())];
                g.wt_note[pos] = 0x80 | rng.random_range(24u8..=88u8);
            }
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 2: Delete a non-essential row (keep at least 1 waveform row)
        2 if n > 2 => {
            let pos = rng.random_range(1..n);
            for j in pos..(n - 1) {
                g.wt_wave[j] = g.wt_wave[j + 1];
                g.wt_note[j] = g.wt_note[j + 1];
            }
            g.wt_wave[n - 1] = 0;
            g.wt_note[n - 1] = 0;
            g.wt_len = (n - 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop = if g.wt_loop as usize >= n - 1 { -1 } else { g.wt_loop - 1 };
            }
        }
        // 3: Insert or tweak 0xF1 / 0xF2 portamento
        3 if n < 15 => {
            let cmd = if rng.random_range(0..2) == 0 { 0xF2u8 } else { 0xF1u8 };
            let spd = rng.random_range(6u8..=160u8);
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            g.wt_wave[pos] = cmd;
            g.wt_note[pos] = spd;
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 4: Insert or tweak 0xF5 / 0xF6 mid-note ADSR knee
        4 if n < 15 => {
            let is_f5 = rng.random_range(0..3) == 0;
            let pos = rng.random_range(1..=n);
            for j in (pos..n).rev() {
                g.wt_wave[j + 1] = g.wt_wave[j];
                g.wt_note[j + 1] = g.wt_note[j];
            }
            if is_f5 {
                g.wt_wave[pos] = 0xF5;
                g.wt_note[pos] = rng.random_range(1u8..=12u8);
            } else {
                g.wt_wave[pos] = 0xF6;
                let s = rng.random_range(0u8..=8u8);
                let r = rng.random_range(1u8..=12u8);
                g.wt_note[pos] = (s << 4) | r;
            }
            g.wt_len = (n + 1) as u8;
            if g.wt_loop >= pos as i8 {
                g.wt_loop += 1;
            }
        }
        // 5: Toggle or shift wt_loop
        5 => {
            if g.wt_loop >= 0 {
                g.wt_loop = -1;
            } else if n >= 2 {
                g.wt_loop = rng.random_range(0..(n as i8 - 1).max(1));
            }
        }
        // 6: Toggle Gate-Bit (Bit 0) on a non-initial WT row for Mid-WT Gate-Off / Re-gating
        6 if n >= 2 => {
            let row = rng.random_range(1..n);
            if (0x10..0xF0).contains(&g.wt_wave[row]) {
                g.wt_wave[row] ^= 0x01;
            }
        }
        // 7: Toggle/tune Vibrato (Whistle, Vibraslap, Cuica), Test-bit attack reset, or firstwave (0x09 vs 0xFF)
        _ => {
            let pick = rng.random_range(0..4);
            if pick == 0 {
                g.firstwave = if g.firstwave == 0xFF { 0x09 } else { 0xFF };
            } else if pick == 1 && (0x10..0xF0).contains(&g.wt_wave[0]) {
                g.wt_wave[0] ^= 0x08;
            } else if g.vibdelay > 0 {
                g.vibdelay = 0;
            } else {
                g.vibdelay = rng.random_range(1..=6);
                g.vib_cmp = rng.random_range(2..=6);
                g.vib_shift = rng.random_range(3..=6);
            }
        }
    }
    sanitize_drum_genome(g, eff_pitch, ms);
}

/// Computes analytical drum seeds (`SidGenome` + `FilterSpec`) directly from `ref_wav`:
/// - Multi-peak modal analysis (transient 0..45ms & body 35..165ms) -> tonal + RingMod/Sync + 1-tick portamento microtuning
/// - Early->late pitch trajectory -> `0xF2`/`0xF1` portamento speed + stop
/// - Envelope knee `(t_peak, t_half, t_10pct)` -> Attack nibble `A=0..6` + `0xF5`/`0xF6` 2-stage decay knees
/// - Spectral band edges `(f_lo, f_hi)` -> analytical `LP`/`HP`/`BP`/`Notch` filter candidates
pub(super) fn analyze_drum_reference_seeds(
    ref_wav: &[f32],
    sr: u32,
    eff_pitch: i32,
    is_6581: bool,
    ms: i32,
    gt_hr: u8,
) -> (Vec<SidGenome>, Vec<FilterSpec>) {
    let mut seeds = Vec::with_capacity(32);
    let mut filters = Vec::with_capacity(12);
    if ref_wav.len() < 128 || sr < 8000 {
        return (seeds, filters);
    }

    let sr_f = sr as f64;
    let d1 = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };

    // 1. Envelope knee estimation in 2ms RMS hops
    let hop = ((0.002 * sr_f).round() as usize).max(16);
    let n_hops = (ref_wav.len() / hop).clamp(1, 250);
    let mut env_rms = Vec::with_capacity(n_hops);
    let mut peak_rms = 0.0f32;
    let mut peak_hop = 0usize;
    for h in 0..n_hops {
        let s0 = h * hop;
        let s1 = (s0 + hop).min(ref_wav.len());
        let sum_sq: f32 = ref_wav[s0..s1].iter().map(|&x| x * x).sum();
        let rms = (sum_sq / (s1 - s0).max(1) as f32).sqrt();
        if rms > peak_rms {
            peak_rms = rms;
            peak_hop = h;
        }
        env_rms.push(rms);
    }
    if peak_rms <= 1e-6 {
        return (seeds, filters);
    }
    let t_peak_ms = (peak_hop as f32) * 2.0;
    let half_hop = env_rms[peak_hop..]
        .iter()
        .position(|&v| v <= peak_rms * 0.5)
        .map_or(n_hops - peak_hop, |p| p);
    let tenth_hop = env_rms[peak_hop..]
        .iter()
        .position(|&v| v <= peak_rms * 0.1)
        .map_or(n_hops - peak_hop, |p| p);
    let t_half_ms = (half_hop as f32) * 2.0;
    let t_10_ms = (tenth_hop as f32) * 2.0;

    let a_nib: u8 = if t_peak_ms <= 3.0 {
        0
    } else if t_peak_ms <= 8.0 {
        1
    } else if t_peak_ms <= 16.0 {
        2
    } else if t_peak_ms <= 28.0 {
        3
    } else if t_peak_ms <= 48.0 {
        4
    } else {
        5
    };
    let d_nib: u8 = if t_half_ms <= 18.0 {
        2
    } else if t_half_ms <= 40.0 {
        4
    } else if t_half_ms <= 85.0 {
        6
    } else if t_half_ms <= 160.0 {
        8
    } else {
        10
    };
    let r_nib: u8 = if t_10_ms <= 50.0 {
        2
    } else if t_10_ms <= 110.0 {
        5
    } else if t_10_ms <= 220.0 {
        7
    } else {
        9
    };
    let ad_est = (a_nib << 4) | d_nib;
    let sr_est = (4 << 4) | r_nib;

    // 2. Spectral peak helper using 2048-pt Hann-windowed FFT
    let find_peaks_in_window = |start_s: usize, len_s: usize| -> (Vec<(f64, f32)>, f64, f64, bool) {
        let fft_n = 2048usize;
        let avail = len_s.min(ref_wav.len().saturating_sub(start_s));
        if avail < 64 {
            return (Vec::new(), 100.0, 8000.0, false);
        }
        let copy_n = avail.min(fft_n);
        let mag: Vec<f32> = DRUM_TLS.with(|cell| {
            let mut guard = cell.borrow_mut();
            let plans = &mut guard.plans;
            let n_bins = plans.run_hann_fft_pow(&ref_wav[start_s..start_s + copy_n], fft_n);
            plans.spec_pow[..n_bins].iter().map(|&p| p.sqrt()).collect()
        });
        let df = sr_f / (fft_n as f64);
        let tot_e: f32 = mag.iter().skip(2).map(|&m| m * m).sum();
        if tot_e <= 1e-12 {
            return (Vec::new(), 100.0, 8000.0, false);
        }

        let mut peaks: Vec<(f64, f32)> = Vec::new();
        let max_bin = ((16000.0 / df).ceil() as usize).min(mag.len().saturating_sub(2));
        let min_bin = ((42.0 / df).floor() as usize).max(2);
        for b in min_bin..=max_bin {
            if mag[b] > mag[b - 1] && mag[b] >= mag[b + 1] {
                let hz = (b as f64) * df;
                if peaks.iter().all(|&(phz, _)| (hz / phz).max(phz / hz) > 1.15) {
                    peaks.push((hz, mag[b]));
                }
            }
        }
        peaks.sort_by(|a, b| b.1.total_cmp(&a.1));
        peaks.truncate(4);

        // Spectral roll-on / roll-off (-12 dB power threshold)
        let mut f_lo = 120.0;
        let mut f_hi = 8000.0;
        let mut cum = 0.0f32;
        for (b, &m) in mag.iter().enumerate().skip(2) {
            cum += m * m;
            if cum >= tot_e * 0.06 {
                f_lo = (b as f64) * df;
                break;
            }
        }
        let mut cum_hi = 0.0f32;
        for (b, &m) in mag.iter().enumerate().skip(2) {
            cum_hi += m * m;
            if cum_hi >= tot_e * 0.92 {
                f_hi = (b as f64) * df;
                break;
            }
        }
        // Check bimodal low + high with mid dip (Snare / Pedal HH)
        let low_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (50.0..=350.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let mid_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (450.0..=1400.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let high_e: f32 = mag
            .iter()
            .enumerate()
            .filter(|&(b, _)| {
                let f = (b as f64) * df;
                (2200.0..=12000.0).contains(&f)
            })
            .map(|(_, &m)| m * m)
            .sum();
        let is_bimodal = low_e > mid_e * 1.4 && high_e > mid_e * 1.2;

        (peaks, f_lo, f_hi, is_bimodal)
    };

    let win_trans = (0.045 * sr_f).round() as usize;
    let off_body = (0.035 * sr_f).round() as usize;
    let win_body = (0.130 * sr_f).round() as usize;
    let (peaks_t, f_lo_t, f_hi_t, bimodal_t) = find_peaks_in_window(0, win_trans);
    let (peaks_b, _f_lo_b, _f_hi_b, _) =
        find_peaks_in_window(off_body.min(ref_wav.len().saturating_sub(64)), win_body);

    // 3. Multi-peak modal + RingMod/Sync + 1-tick microtuning seeds
    if let Some(&(f1, _)) = peaks_t.first().or_else(|| peaks_b.first()) {
        let (n1, cents1) = hz_to_gt2_note_and_cents(f1 as f32);
        let note1 = 0x80 | (n1.clamp(6, 95) as u8);

        for &w in &[0x11u8, 0x51, 0x31, 0x71, 0x41] {
            seeds.push(make_drum_genome(
                &[(w, note1)],
                0x0380,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            // 16-bit microtuning 1-tick portamento nudge if peak is off-semitone (> 12 cents)
            if cents1.abs() > 12.0 {
                let cmd = if cents1 > 0.0 { 0xF1u8 } else { 0xF2u8 };
                let nudge = ((cents1.abs() * 0.45).round() as i32).clamp(2, 40) as u8;
                seeds.push(make_drum_genome(
                    &[(w, note1), (cmd, nudge), (0xF1, 0x00)],
                    0x0380,
                    -1,
                    ad_est,
                    sr_est,
                    gt_hr,
                    1.498,
                    eff_pitch,
                    ms,
                ));
            }
        }

        // Exact modal RingMod/Sync ratios from (f2/f1, f3/f1)
        let f_body_ref = peaks_b.first().map_or(f1, |p| p.0);
        for &(f_sec, _) in peaks_t.iter().skip(1).chain(peaks_b.iter().skip(1)).take(3) {
            let ratio = (f_sec / f_body_ref.max(40.0)) as f32;
            if (0.35..=6.0).contains(&ratio) {
                let (nb, _) = hz_to_gt2_note_and_cents(f_body_ref as f32);
                let note_b = 0x80 | (nb.clamp(6, 95) as u8);
                for &w_rm in &[0x15u8, 0x55, 0x35, 0x17, 0x57] {
                    seeds.push(make_drum_genome(
                        &[(w_rm, note_b)],
                        0x0480,
                        -1,
                        ad_est,
                        sr_est,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
    }

    // 4. Early -> Late Pitch Trajectory (0xF2 / 0xF1 sweep + stop)
    if let (Some(&(f_e, _)), Some(&(f_l, _))) = (peaks_t.first(), peaks_b.first()) {
        if f_e > f_l * 1.15 && f_l >= 40.0 {
            let (n_e, _) = hz_to_gt2_note_and_cents(f_e as f32);
            let semis = (12.0 * (f_e / f_l).log2()).clamp(1.0, 24.0);
            let spd = ((semis * 7.5).round() as i32).clamp(8, 180) as u8;
            let n_byte = 0x80 | (n_e.clamp(12, 95) as u8);
            seeds.push(make_drum_genome(
                &[(0x11, n_byte), (0xF2, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            seeds.push(make_drum_genome(
                &[(0x81, 0xCE), (0x11, n_byte), (0xF2, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        } else if f_e * 1.12 < f_l && f_e >= 40.0 {
            let (n_e, _) = hz_to_gt2_note_and_cents(f_e as f32);
            let semis = (12.0 * (f_l / f_e).log2()).clamp(1.0, 18.0);
            let spd = ((semis * 6.5).round() as i32).clamp(6, 140) as u8;
            let n_byte = 0x80 | (n_e.clamp(6, 90) as u8);
            seeds.push(make_drum_genome(
                &[(0x11, n_byte), (0xF1, spd), (d1, 0x80), (0xF1, 0x00)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 5. Two-segment 0xF5/0xF6 decay-knee seed when tail >> half-life
    if t_10_ms > t_half_ms * 2.2 {
        let base_n = peaks_b
            .first()
            .or_else(|| peaks_t.first())
            .map_or(0xBAu8, |&(hz, _)| 0x80 | (hz_to_gt2_note_and_cents(hz as f32).0.clamp(6, 95) as u8));
        let slow_r = (r_nib + 2).min(12);
        seeds.push(make_drum_genome(
            &[(0x11, base_n), (d1, 0x80), (0xF6, (2 << 4) | slow_r)],
            0x0400,
            -1,
            (a_nib << 4) | d_nib.min(5),
            (13 << 4) | 3,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // 5b. High-ratio Hard-Sync (rm_ratio 7.5..12.8) & ultra-narrow Needle-Pulse (PW 0x0024..0x0048)
    // for bright metallic Cymbals / Hi-Hats / Triangles / Tambourines (4-14 kHz energy on MOS 8580)
    if f_hi_t > 2400.0 {
        for &(base_n, rm_hi) in &[(0x9Eu8, 7.6f32), (0x98, 10.4), (0x92, 12.8)] {
            seeds.push(make_drum_genome(
                &[(0x57, base_n)],
                0x0048,
                -1,
                (a_nib << 4) | d_nib,
                r_nib,
                gt_hr,
                rm_hi,
                eff_pitch,
                ms,
            ));
        }
        let hi_pn = peaks_t
            .first()
            .map_or(0xD2u8, |&(hz, _)| 0x80 | (hz_to_gt2_note_and_cents(hz as f32).0.clamp(36, 95) as u8));
        for &pw_needle in &[0x0024u16, 0x0048] {
            seeds.push(make_drum_genome(
                &[(0x41, hi_pn)],
                pw_needle,
                -1,
                (a_nib << 4) | d_nib,
                r_nib,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
    }

    // 5c. Multi-Hit / Rattle Re-Gate WT seeds (Vibraslap, Tambourine, Cabasa, Guiro, Pedal HH)
    let r_d = (d1 + 1).clamp(1, 6);
    for &(w_r, n_r) in &[(0x81u8, 0xD6u8), (0x41, 0xCE)] {
        let w_off = w_r & 0xFE;
        seeds.push(make_drum_genome(
            &[
                (w_r, n_r),
                (r_d, 0x80),
                (w_off, 0x80),
                (1, 0x80),
                (0xF6, 0x55),
                (w_r, n_r),
                (r_d, 0x80),
                (w_off, 0x80),
            ],
            0x0040,
            -1,
            0x04,
            0x85,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // 6. Analytical FilterSpec seeds from spectral band edges (f_lo_t, f_hi_t, bimodal_t)
    let cut_lo = hz_to_gt2_cutoff_byte(f_lo_t as f32, is_6581);
    let cut_hi = hz_to_gt2_cutoff_byte(f_hi_t as f32, is_6581);
    let cut_mid = hz_to_gt2_cutoff_byte((f_lo_t * f_hi_t).sqrt() as f32, is_6581);
    if f_hi_t < 3200.0 {
        for &res in &[2u8, 6, 10] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: cut_hi,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if f_lo_t > 900.0 {
        for &res in &[2u8, 6, 11] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: cut_lo,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if f_lo_t > 180.0 && f_hi_t < 8500.0 {
        for &res in &[3u8, 8, 12] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: cut_mid,
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }
    if bimodal_t {
        for &res in &[3u8, 8] {
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xD0,
                filt_cutoff: hz_to_gt2_cutoff_byte(900.0, is_6581),
                filt_res: res,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
        // 1V Dual-Band Transient: Frame 0-1 low body thump (LP+BP) -> Frame 2+ Notch/HP jingle shimmer
        filters.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x2C,
            filt_res: 5,
            filt_voice_mask: 0x07,
            filt_stage2_delay: 2,
            filt_stage2_mode: 0xD0,
            filt_stage2_cutoff: 0x70,
            ..FilterSpec::default()
        });
        filters.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x28,
            filt_res: 4,
            filt_voice_mask: 0x07,
            filt_stage2_delay: 2,
            filt_stage2_mode: 0xC0,
            filt_stage2_cutoff: 0xA8,
            ..FilterSpec::default()
        });
        seeds.push(make_drum_genome(
            &[(0x81, 0xA0), (0x81, 0xDC), (0x41, 0xB8), (0x81, 0xD8)],
            0x0200,
            2,
            (a_nib << 4) | d_nib,
            r_nib,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    (seeds, filters)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn screen_filter_grid_for_bases(
    bases: &[SidGenome],
    filter_grid: &[FilterSpec],
    init_best_loss: f32,
    init_best_g: SidGenome,
    init_best_f: FilterSpec,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) -> (f32, SidGenome, FilterSpec) {
    if bases.is_empty() || filter_grid.is_empty() {
        return (init_best_loss, init_best_g, init_best_f);
    }
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let mut best_fl = init_best_loss;
    let mut best_fg = init_best_g;
    let mut best_ff = init_best_f;

    let os = if aa_decim { 4usize } else { 1usize };
    let cuda_eng = crate::cuda_backend::global_cuda_engine();

    // Phase 5B Multi-Dry GPU Drum Loss path: pre-render all dry buffers in parallel, then score
    // ALL (bases x filter_grid) in 1 GPU call for gate_long (+ 1 call for non-identical gate_short)
    if let Some(cuda) = cuda_eng {
        if bases.len() * filter_grid.len() >= 16 && cuda.has_drum_loss_gpu() {
            let synth_base = |bg: &SidGenome| {
                let same_gate = drum_dual_gate_identical(bg, gate_long, gate_short);
                let (dry_long, nf_long, t0_long, _) = renderer.synthesize_prefilter_dry_with_len_ex(
                    bg,
                    eff_pitch,
                    gate_long,
                    1.0,
                    1,
                    true,
                    aa_decim,
                    Some(target_sec + 0.025),
                );
                let (dry_short, nf_short, t0_short, _) = if same_gate {
                    (Vec::new(), 0, false, 0.0)
                } else {
                    renderer.synthesize_prefilter_dry_with_len_ex(
                        bg,
                        eff_pitch,
                        gate_short,
                        1.0,
                        1,
                        true,
                        aa_decim,
                        Some(target_sec + 0.025),
                    )
                };
                (dry_long, nf_long, t0_long, same_gate, dry_short, nf_short, t0_short)
            };
            let dry_items: Vec<(Vec<f32>, usize, bool, bool, Vec<f32>, usize, bool)> = if use_par {
                bases.par_iter().map(synth_base).collect()
            } else {
                bases.iter().map(synth_base).collect()
            };
            let nf_l = dry_items.iter().map(|it| it.1).max().unwrap_or(1);
            let uniform_l = dry_items.iter().all(|it| it.0.len() / os >= n_target);

            if uniform_l {
                if let Ok(ref_h) = cuda.upload_drum_ref_features(
                    std::slice::from_ref(ref_feat),
                    renderer.sr,
                    n_target,
                ) {
                    let n_bases = bases.len();
                    let n_fg = filter_grid.len();
                    let n_total = n_bases * n_fg;
                    let base_ff_l: Vec<Option<(Vec<u8>, Vec<u8>, Vec<u8>)>> = filter_grid
                        .iter()
                        .map(|fspec| {
                            (fspec.filt_enabled != 0 && (fspec.filt_voice_mask & 0x07) != 0)
                                .then(|| renderer.compute_filter_frames_raw(Some(fspec), nf_l, eff_pitch))
                        })
                        .collect();

                    let dry_wavs_l: Vec<&[f32]> =
                        dry_items.iter().map(|it| it.0.as_slice()).collect();
                    let mut dry_indices_l = Vec::with_capacity(n_total);
                    let mut trim_f0_l = Vec::with_capacity(n_total);
                    let mut genomes_l = Vec::with_capacity(n_total);
                    let mut ff_l = Vec::with_capacity(n_total);
                    for (bi, bg) in bases.iter().enumerate() {
                        let voice_bit = 1u8 << (bg.role_ch & 0x07);
                        let t0 = dry_items[bi].2;
                        for (fi, fspec) in filter_grid.iter().enumerate() {
                            dry_indices_l.push(bi as i32);
                            trim_f0_l.push(t0);
                            genomes_l.push(*bg);
                            let vf = fspec.filt_enabled != 0
                                && (fspec.filt_voice_mask & voice_bit) != 0;
                            if vf {
                                if let Some((ref c, ref r, ref m)) = base_ff_l[fi] {
                                    ff_l.push((c.clone(), r.clone(), m.clone(), true));
                                } else {
                                    let (c, r, m) =
                                        renderer.compute_filter_frames_raw(Some(fspec), nf_l, eff_pitch);
                                    ff_l.push((c, r, m, true));
                                }
                            } else {
                                ff_l.push((vec![0xFF; 1], vec![0; 1], vec![0x90; 1], false));
                            }
                        }
                    }

                    let n_eval_l = (n_target + renderer.samples_per_frame)
                        .min(dry_items.iter().map(|it| it.0.len() / os).min().unwrap_or(n_target));
                    if let Ok(mut losses_l) = cuda.apply_multi_dry_drum_filter_grid_losses_ex(
                        &dry_wavs_l,
                        &dry_indices_l,
                        &trim_f0_l,
                        &ref_h,
                        &genomes_l,
                        nf_l,
                        renderer.samples_per_frame,
                        &ff_l,
                        n_eval_l,
                        renderer.sr,
                        renderer.is_6581,
                        aa_decim,
                        true,
                    ) {
                        let non_ident: Vec<usize> = (0..n_bases)
                            .filter(|&bi| !dry_items[bi].3)
                            .collect();
                        let mut short_ok = non_ident.is_empty();
                        if !non_ident.is_empty() {
                            let nf_s = non_ident
                                .iter()
                                .map(|&bi| dry_items[bi].5)
                                .max()
                                .unwrap_or(1);
                            let min_out_s = non_ident
                                .iter()
                                .map(|&bi| dry_items[bi].4.len() / os)
                                .min()
                                .unwrap_or(0);
                            let uniform_s = min_out_s >= n_target;
                            if uniform_s {
                                let n_eval_s = (n_target + renderer.samples_per_frame).min(min_out_s);
                                let base_ff_s: Vec<Option<(Vec<u8>, Vec<u8>, Vec<u8>)>> = filter_grid
                                    .iter()
                                    .map(|fspec| {
                                        (fspec.filt_enabled != 0
                                            && (fspec.filt_voice_mask & 0x07) != 0)
                                            .then(|| {
                                                renderer.compute_filter_frames_raw(Some(fspec), nf_s, eff_pitch)
                                            })
                                    })
                                    .collect();
                                let dry_wavs_s: Vec<&[f32]> = non_ident
                                    .iter()
                                    .map(|&bi| dry_items[bi].4.as_slice())
                                    .collect();
                                let n_tot_s = non_ident.len() * n_fg;
                                let mut dry_indices_s = Vec::with_capacity(n_tot_s);
                                let mut trim_f0_s = Vec::with_capacity(n_tot_s);
                                let mut genomes_s = Vec::with_capacity(n_tot_s);
                                let mut ff_s = Vec::with_capacity(n_tot_s);
                                for (si, &bi) in non_ident.iter().enumerate() {
                                    let bg = &bases[bi];
                                    let voice_bit = 1u8 << (bg.role_ch & 0x07);
                                    let t0 = dry_items[bi].6;
                                    for (fi, fspec) in filter_grid.iter().enumerate() {
                                        dry_indices_s.push(si as i32);
                                        trim_f0_s.push(t0);
                                        genomes_s.push(*bg);
                                        let vf = fspec.filt_enabled != 0
                                            && (fspec.filt_voice_mask & voice_bit) != 0;
                                        if vf {
                                            if let Some((ref c, ref r, ref m)) = base_ff_s[fi] {
                                                ff_s.push((c.clone(), r.clone(), m.clone(), true));
                                            } else {
                                                let (c, r, m) = renderer
                                                    .compute_filter_frames_raw(Some(fspec), nf_s, eff_pitch);
                                                ff_s.push((c, r, m, true));
                                            }
                                        } else {
                                            ff_s.push((
                                                vec![0xFF; 1],
                                                vec![0; 1],
                                                vec![0x90; 1],
                                                false,
                                            ));
                                        }
                                    }
                                }
                                if let Ok(losses_s) = cuda
                                    .apply_multi_dry_drum_filter_grid_losses_ex(
                                        &dry_wavs_s,
                                        &dry_indices_s,
                                        &trim_f0_s,
                                        &ref_h,
                                        &genomes_s,
                                        nf_s,
                                        renderer.samples_per_frame,
                                        &ff_s,
                                        n_eval_s,
                                        renderer.sr,
                                        renderer.is_6581,
                                        aa_decim,
                                        true,
                                    )
                                {
                                    for (si, &bi) in non_ident.iter().enumerate() {
                                        let base_l = bi * n_fg;
                                        let base_s = si * n_fg;
                                        for fi in 0..n_fg {
                                            losses_l[base_l + fi] =
                                                DRUM_GATE_LONG_W * losses_l[base_l + fi]
                                                    + DRUM_GATE_SHORT_W * losses_s[base_s + fi];
                                        }
                                    }
                                    short_ok = true;
                                }
                            }
                        }

                        if short_ok {
                            for bi in 0..n_bases {
                                let off = bi * n_fg;
                                for fi in 0..n_fg {
                                    let lv = losses_l[off + fi];
                                    if lv < best_fl {
                                        best_fl = lv;
                                        best_fg = bases[bi];
                                        best_ff = filter_grid[fi];
                                    }
                                }
                            }
                            return (best_fl, best_fg, best_ff);
                        }
                    }
                }
            }
        }
    }

    let cuda_eng_fg = if filter_grid.len() >= 16 {
        cuda_eng
    } else {
        None
    };

    for bg in bases {
        let same_gate = drum_dual_gate_identical(bg, gate_long, gate_short);
        let (dry_long, nf_long, t0_long, _) = renderer.synthesize_prefilter_dry_with_len_ex(
            bg,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_short, nf_short, t0_short, _) = if same_gate {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_ex(
                bg,
                eff_pitch,
                gate_short,
                1.0,
                1,
                true,
                aa_decim,
                Some(target_sec + 0.025),
            )
        };

        // Fast GPU batch path (A7): offload all filter_grid specs to RTX CUDA reSID-fp kernel
        let mut cuda_losses: Option<Vec<f32>> = None;
        if let Some(cuda) = cuda_eng_fg {
            let voice_bit = 1u8 << (bg.role_ch & 0x07);
            let build_ff = |nf: usize| -> Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> {
                filter_grid
                    .iter()
                    .map(|fspec| {
                        let vf = fspec.filt_enabled != 0 && (fspec.filt_voice_mask & voice_bit) != 0;
                        if vf {
                            let (c, r, m) = renderer.compute_filter_frames_raw(Some(fspec), nf, eff_pitch);
                            (c, r, m, true)
                        } else {
                            (vec![0xFF; nf], vec![0; nf], vec![0x90; nf], false)
                        }
                    })
                    .collect()
            };
            let ff_long = build_ff(nf_long);
            let n_out_l = dry_long.len() / os;
            if let Ok((wavs_l, _)) = cuda.apply_filter_grid_batch_ex(
                &dry_long,
                nf_long,
                renderer.samples_per_frame,
                &ff_long,
                n_out_l,
                renderer.sr,
                renderer.is_6581,
                aa_decim,
                t0_long,
                true,
            ) {
                let wavs_s_opt = if same_gate {
                    Some(Vec::new())
                } else {
                    let ff_short = build_ff(nf_short);
                    let n_out_s = dry_short.len() / os;
                    cuda.apply_filter_grid_batch_ex(
                        &dry_short,
                        nf_short,
                        renderer.samples_per_frame,
                        &ff_short,
                        n_out_s,
                        renderer.sr,
                        renderer.is_6581,
                        aa_decim,
                        t0_short,
                        true,
                    )
                    .map(|(w, _)| w)
                    .ok()
                };
                if let Some(wavs_s) = wavs_s_opt {
                    let score_one = |mut w: Vec<f32>| -> f32 {
                        if w.len() > n_target { w.truncate(n_target); } else if w.len() < n_target { w.resize(n_target, 0.0); }
                        compute_drum_patch_loss(
                            ref_feat,
                            &compute_drum_audio_features(&w, renderer.sr),
                            Some(bg),
                        )
                    };
                    let scored: Vec<f32> = if same_gate {
                        if use_par {
                            wavs_l.into_par_iter().map(score_one).collect()
                        } else {
                            wavs_l.into_iter().map(score_one).collect()
                        }
                    } else {
                        let score_pair = |(wl, ws): (Vec<f32>, Vec<f32>)| -> f32 {
                            let fl_long = score_one(wl);
                            let fl_short = score_one(ws);
                            DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
                        };
                        if use_par {
                            wavs_l.into_par_iter().zip(wavs_s.into_par_iter()).map(score_pair).collect()
                        } else {
                            wavs_l.into_iter().zip(wavs_s.into_iter()).map(score_pair).collect()
                        }
                    };
                    cuda_losses = Some(scored);
                }
            }
        }

        let f_losses: Vec<f32> = if let Some(cl) = cuda_losses {
            cl
        } else {
            let eval_filter_on_base = |fspec: &FilterSpec| {
                let mut wl = renderer.apply_filter_to_dry_ex(
                    &dry_long,
                    nf_long,
                    t0_long,
                    Some(fspec),
                    bg.role_ch,
                    true,
                    aa_decim,
                    eff_pitch,
                );
                if wl.len() > n_target {
                    wl.truncate(n_target);
                } else if wl.len() < n_target {
                    wl.resize(n_target, 0.0);
                }
                let fl_long = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&wl, renderer.sr),
                    Some(bg),
                );
                if same_gate {
                    return fl_long;
                }

                let mut ws = renderer.apply_filter_to_dry_ex(
                    &dry_short,
                    nf_short,
                    t0_short,
                    Some(fspec),
                    bg.role_ch,
                    true,
                    aa_decim,
                    eff_pitch,
                );
                if ws.len() > n_target {
                    ws.truncate(n_target);
                } else if ws.len() < n_target {
                    ws.resize(n_target, 0.0);
                }
                let fl_short = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&ws, renderer.sr),
                    Some(bg),
                );
                DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
            };

            if use_par {
                filter_grid.par_iter().map(eval_filter_on_base).collect()
            } else {
                filter_grid.iter().map(eval_filter_on_base).collect()
            }
        };

        for (lv, &fspec) in f_losses.into_iter().zip(filter_grid.iter()) {
            if lv < best_fl {
                best_fl = lv;
                best_fg = *bg;
                best_ff = fspec;
            }
        }
    }

    (best_fl, best_fg, best_ff)
}
