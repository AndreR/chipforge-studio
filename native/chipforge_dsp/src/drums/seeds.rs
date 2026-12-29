use super::*;

pub(super) fn strip_drum_mod_bits(g: &mut SidGenome) {
    if (0x10..0xF0).contains(&g.firstwave) {
        g.firstwave &= !0x06;
    }
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let wb = g.wt_wave[i];
        if (0x10..0xF0).contains(&wb) {
            g.wt_wave[i] = wb & !0x06;
        } else if wb == 0xF7 && (0x10..0xF0).contains(&g.wt_note[i]) {
            g.wt_note[i] &= !0x06;
        }
    }
    g.ring_mod_ratio = 1.498;
}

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
                // Waveform byte (0x10..0xEF): preserve non-mod waveform flags; RM/Sync stripped by strip_drum_mod_bits for 1V drums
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
    let mut wt_wave = [0; 16];
    let mut wt_note = [0; 16];
    for (i, &(w, n)) in wt_rows.iter().take(16).enumerate() {
        wt_wave[i] = w;
        wt_note[i] = n;
    }
    let mut g = SidGenome {
        role_ch: 2,
        ad: ad_v,
        sr: sr_v,
        wt_len: wt_rows.len().min(16) as u8,
        wt_loop,
        wt_wave,
        wt_note,
        pt_init: pw_val,
        vib_cmp: 4,
        vib_shift: 4,
        gatetimer: gt_hr,
        firstwave: 0x09,
        ring_mod_ratio,
        ..Default::default()
    };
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

    type DrumArchetypeSpec = (Vec<(u8, u8)>, u16, i8);
    let mut archetypes: Vec<DrumArchetypeSpec> = vec![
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

    let mut cands = Vec::with_capacity(archetypes.len() * env_triplets.len() + 64);
    for (wt_seq, pw_val, wt_lp) in &archetypes {
        for &(ad_v, sr_v) in &env_triplets {
            cands.push(make_drum_genome(
                wt_seq, *pw_val, *wt_lp, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms,
            ));
        }
    }

    // 5c. Mid-WT Gate-Off (Bit 0 = 0) & Re-Gating (1 -> 0 -> 1) archetypes for transient shaping & Guiro/Vibraslap/Clap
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

    cands
}

pub(super) fn build_drum_candidate_genomes_no_mod(eff_pitch: i32, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let d1 = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d2 = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d_shim = ((0.75 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;

    type DrumArchetypeSpec = (Vec<(u8, u8)>, u16, i8);
    let mut archetypes: Vec<DrumArchetypeSpec> = vec![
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

/// Structural WT mutation operator for Joint SA: mutates `wt_wave` (non-mod 8580 waves only —
/// 1V and multi-layer drum tiers have no dedicated RingMod/HardSync modulator voice),
/// inserts/deletes/duplicates rows, inserts/edits `0xF1`/`0xF2` portamento, `0xF5`/`0xF6` ADSR knees,
/// `0x01..0x0F` delays, and `wt_loop`.
pub(super) fn mutate_drum_wt_structural(g: &mut SidGenome, rng: &mut SmallRng, eff_pitch: i32, ms: i32) {
    const WAVE_POOL: [u8; 8] = [
        0x11, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81,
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

/// Spectral peak extracted from the peak-energy window of a drum reference waveform.
#[derive(Clone, Copy, Debug)]
pub(super) struct SpectralPartial {
    pub freq_hz: f64,
    pub mag_ratio: f32,
    pub energy_frac: f32,
}

/// Hardware-legal Triangle RingMod sum-frequency pair (`f_carrier + f_mod ≈ target_hz`),
/// strictly for Layer 0 of `SameChip2v` / `SameChip3v` (never Layer 1/2 or `CrossSid`).
#[derive(Clone, Copy, Debug)]
pub(super) struct RingModSumSeed {
    pub carrier_note_byte: u8,
    pub ring_mod_ratio: f32,
    pub f_sum_hz: f64,
}

/// Extracts up to `max_partials` dominant (potentially inharmonic) spectral peaks from the
/// peak-energy window of `ref_wav` using a 4096-pt Hann FFT with parabolic frequency refinement,
/// minimum log-frequency spacing (`>= 1.18x`), and relative energy/amplitude gates.
pub(super) fn extract_top_inharmonic_partials(
    ref_wav: &[f32],
    sr: u32,
    max_partials: usize,
) -> Vec<SpectralPartial> {
    if ref_wav.len() < 64 || sr < 4000 || max_partials == 0 {
        return Vec::new();
    }
    let fft_n = 4096usize;
    let win_len = ref_wav.len().min(fft_n);
    // Select the highest-RMS window so delayed swells (e.g. Bell Tree) analyze their body, not lead-in silence.
    let mut best_start = 0usize;
    if ref_wav.len() > fft_n {
        let step = (fft_n / 4).max(256);
        let mut best_e = -1.0f64;
        let mut pos = 0usize;
        while pos + win_len <= ref_wav.len() {
            let e: f64 = ref_wav[pos..pos + win_len]
                .iter()
                .map(|&x| (x as f64) * (x as f64))
                .sum();
            if e > best_e {
                best_e = e;
                best_start = pos;
            }
            pos += step;
        }
        let tail_start = ref_wav.len() - win_len;
        if tail_start > 0 {
            let e: f64 = ref_wav[tail_start..]
                .iter()
                .map(|&x| (x as f64) * (x as f64))
                .sum();
            if e > best_e {
                best_start = tail_start;
            }
        }
    }
    let seg = &ref_wav[best_start..best_start + win_len];
    let pow: Vec<f32> = DRUM_TLS.with(|cell| {
        let mut guard = cell.borrow_mut();
        let plans = &mut guard.plans;
        let n_bins = plans.run_hann_fft_pow(seg, fft_n);
        plans.spec_pow[..n_bins].to_vec()
    });
    let sr_f = sr as f64;
    let df = sr_f / (fft_n as f64);
    let min_bin = ((45.0 / df).floor() as usize).max(2);
    let max_hz = (0.48 * sr_f).min(15000.0);
    let max_bin = ((max_hz / df).ceil() as usize).min(pow.len().saturating_sub(2));
    if min_bin >= max_bin {
        return Vec::new();
    }
    let tot_e: f32 = pow[min_bin..=max_bin].iter().sum();
    if tot_e <= 1e-12 {
        return Vec::new();
    }

    let mut raw_peaks: Vec<(f64, f32, f32)> = Vec::new();
    for b in min_bin..=max_bin {
        let p_c = pow[b];
        if p_c > pow[b - 1] && p_c >= pow[b + 1] && p_c > 0.0 {
            let m_l = pow[b - 1].max(1e-24).sqrt().ln();
            let m_c = p_c.max(1e-24).sqrt().ln();
            let m_r = pow[b + 1].max(1e-24).sqrt().ln();
            let denom = m_l - 2.0 * m_c + m_r;
            let delta = if denom.abs() > 1e-6 {
                (0.5 * (m_l - m_r) / denom).clamp(-0.5, 0.5)
            } else {
                0.0
            };
            let hz = ((b as f64) + (delta as f64)) * df;
            let lo = b.saturating_sub(2).max(min_bin);
            let hi = (b + 2).min(max_bin);
            let local_e: f32 = pow[lo..=hi].iter().sum();
            let e_frac = (local_e / tot_e).clamp(0.0, 1.0);
            raw_peaks.push((hz, local_e.sqrt(), e_frac));
        }
    }
    if raw_peaks.is_empty() {
        return Vec::new();
    }
    raw_peaks.sort_by(|a, b| b.1.total_cmp(&a.1));
    let top_mag = raw_peaks[0].1.max(1e-12);

    let mut selected: Vec<SpectralPartial> = Vec::with_capacity(max_partials);
    for (hz, mag, e_frac) in raw_peaks {
        let mag_ratio = (mag / top_mag).clamp(0.0, 1.0);
        if e_frac < 0.025 || mag_ratio < 0.12 {
            continue;
        }
        if selected
            .iter()
            .all(|p| (hz / p.freq_hz).max(p.freq_hz / hz) >= 1.18)
        {
            selected.push(SpectralPartial {
                freq_hz: hz,
                mag_ratio,
                energy_frac: e_frac,
            });
            if selected.len() == max_partials {
                break;
            }
        }
    }
    selected
}

/// Computes hardware-legal Triangle RingMod sum-frequency pairs (`f_c + f_m ≈ target_hz`)
/// where both carrier note byte (`0x80 | note_idx`, `note_idx in 6..=95`) and quantized
/// 16-bit modulator frequency word (`1..=65535`) stay strictly within PAL GT2 limits.
/// Returns candidates sorted by smallest `|f_sum_hz - target_hz|` error.
pub(super) fn compute_ring_mod_sum_pairs(target_hz: f64) -> Vec<RingModSumSeed> {
    let mut out = Vec::new();
    if !target_hz.is_finite() || target_hz < 3500.0 {
        return out;
    }
    let scale = crate::sid_model::PAL_SID_FREQ_SCALE;
    let max_hz = (crate::sid_model::gt2_note_to_freq_word(95) as f64) * scale;
    if target_hz > 2.0 * max_hz * 1.02 {
        return out;
    }
    let mut seen: HashSet<(u8, i32)> = HashSet::new();
    // Anchor at symmetric split (0.50 -> diff sideband near DC) plus mild offsets for metallic shimmer.
    for &frac in &[0.50f64, 0.45, 0.55, 0.40, 0.60, 0.35] {
        let f_c_target = (target_hz * frac).clamp(60.0, max_hz);
        let (note_byte, _) = hz_to_gt2_note_and_cents(f_c_target as f32);
        let note_idx = (note_byte & 0x7F).clamp(6, 95);
        let c_word = crate::sid_model::gt2_note_to_freq_word(note_idx as i32) as f64;
        if c_word < 1.0 {
            continue;
        }
        let f_c = c_word * scale;
        let f_m_target = target_hz - f_c;
        if f_m_target < 60.0 || f_m_target > max_hz * 1.005 {
            continue;
        }
        let rm_raw = f_m_target / f_c;
        if !(0.35..=14.0).contains(&rm_raw) {
            continue;
        }
        let mod_word = (c_word * rm_raw).round() as i64;
        if !(1..=65535).contains(&mod_word) {
            continue;
        }
        let f_m = (mod_word as f64) * scale;
        let rm_q = (mod_word as f64) / c_word;
        if !(0.35..=14.0).contains(&rm_q) {
            continue;
        }
        let f_sum = f_c + f_m;
        if (f_sum - target_hz).abs() / target_hz > 0.03 {
            continue;
        }
        let key_note = 0x80 | note_idx;
        let key_ratio = (rm_q * 1000.0).round() as i32;
        if seen.insert((key_note, key_ratio)) {
            out.push(RingModSumSeed {
                carrier_note_byte: key_note,
                ring_mod_ratio: rm_q as f32,
                f_sum_hz: f_sum,
            });
        }
    }
    out.sort_by(|a, b| {
        (a.f_sum_hz - target_hz)
            .abs()
            .total_cmp(&(b.f_sum_hz - target_hz).abs())
    });
    out
}

/// Computes continuous signal envelope span `(active_dur_sec, onset_sec, crest_factor)` using
/// 2 ms RMS hops against a signal-proportional 5% peak-RMS threshold.
pub(super) fn compute_drum_active_span_and_crest(ref_wav: &[f32], sr: u32) -> (f64, f64, f32) {
    if ref_wav.is_empty() || sr < 4000 {
        return (0.0, 0.0, 0.0);
    }
    let sr_f = sr as f64;
    let hop = ((0.002 * sr_f).round() as usize).max(8);
    let n_hops = ref_wav.len().div_ceil(hop);
    let mut rms_hops = Vec::with_capacity(n_hops);
    let mut peak_rms = 0.0f32;
    let mut peak_abs = 0.0f32;
    let mut total_sq = 0.0f64;
    for chunk in ref_wav.chunks(hop) {
        let mut s_sq = 0.0f64;
        for &v in chunk {
            let av = v.abs();
            if av > peak_abs {
                peak_abs = av;
            }
            let sq = (v as f64) * (v as f64);
            s_sq += sq;
            total_sq += sq;
        }
        let r = (s_sq / (chunk.len().max(1) as f64)).sqrt() as f32;
        if r > peak_rms {
            peak_rms = r;
        }
        rms_hops.push(r);
    }
    if peak_rms <= 1e-6 {
        return (0.0, 0.0, 0.0);
    }
    let total_rms = (total_sq / (ref_wav.len().max(1) as f64)).sqrt() as f32;
    let crest = if total_rms > 1e-8 {
        peak_abs / total_rms
    } else {
        0.0
    };
    let thr = 0.05 * peak_rms;
    let first = rms_hops.iter().position(|&r| r >= thr).unwrap_or(0);
    let last = rms_hops.iter().rposition(|&r| r >= thr).unwrap_or(first);
    let hop_sec = hop as f64 / sr_f;
    let onset_sec = (first as f64) * hop_sec;
    let active_dur_sec = ((last + 1).saturating_sub(first) as f64) * hop_sec;
    (active_dur_sec, onset_sec, crest)
}

/// Builds compact `1-2`-frame GT2 early-GateOff (`wave & 0xFE`) drum seeds for ultra-short
/// click/impulse signals (`active_dur < 35 ms`, high crest factor), scaled by `ms_scale`.
/// Keeps `wt_loop = -1`, `wt_len <= 16`, `A = 0`, and `R = 0..=3`.
pub(super) fn build_early_gateoff_click_seeds(
    ref_wav: &[f32],
    sr: u32,
    eff_pitch: i32,
    ms: i32,
    gt_hr: u8,
) -> Vec<SidGenome> {
    let mut seeds = Vec::new();
    let (active_dur, _onset, crest) = compute_drum_active_span_and_crest(ref_wav, sr);
    if active_dur <= 0.0 || active_dur >= 0.035 || crest < 3.0 {
        return seeds;
    }
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let d_hold = ((0.5 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let partials = extract_top_inharmonic_partials(ref_wav, sr, 2);
    let peak_note = partials
        .first()
        .map_or(0xBAu8, |p| 0x80 | (hz_to_gt2_note_and_cents(p.freq_hz as f32).0 & 0x7F).clamp(6, 95));
    let adsrs: [(u8, u8); 4] = [(0x00, 0x00), (0x01, 0x41), (0x02, 0x82), (0x03, 0x43)];
    let waves: [u8; 5] = [0x11, 0x41, 0x51, 0x21, 0x81];

    for &w in &waves {
        let w_off = w & 0xFE;
        let note_b = if w == 0x81 { 0xD4 } else { peak_note };
        let pw = if w == 0x41 { 0x0200 } else { 0x0400 };
        for &(ad_v, sr_v) in &adsrs {
            // Exact 1-frame GateOn -> GateOff (wave, note) -> (wave & 0xFE, 0x80)
            seeds.push(make_drum_genome(
                &[(w, note_b), (w_off, 0x80)],
                pw,
                -1,
                ad_v,
                sr_v,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
        }
        // Scaled short-hold variant (wave, note) -> (d_hold, 0x80) -> (wave & 0xFE, 0x80)
        seeds.push(make_drum_genome(
            &[(w, note_b), (d_hold, 0x80), (w_off, 0x80)],
            pw,
            -1,
            0x01,
            0x42,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }
    // Relative-pitch anchor (wave, 0x00) -> (wave & 0xFE, 0x80) matching Issue #82 pattern
    seeds.push(make_drum_genome(
        &[(0x11, 0x00), (0x10, 0x80)],
        0x0400,
        -1,
        0x00,
        0x01,
        gt_hr,
        1.498,
        eff_pitch,
        ms,
    ));
    seeds.push(make_drum_genome(
        &[(0x41, 0x00), (d_hold, 0x80), (0x40, 0x80)],
        0x0200,
        -1,
        0x01,
        0x02,
        gt_hr,
        1.498,
        eff_pitch,
        ms,
    ));
    seeds
}

/// Computes analytical drum seeds (`SidGenome` + `FilterSpec`) directly from `ref_wav`:
/// - Multi-peak modal analysis (transient 0..45ms & body 35..165ms) -> tonal + 1-tick portamento microtuning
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
        .unwrap_or(n_hops - peak_hop);
    let tenth_hop = env_rms[peak_hop..]
        .iter()
        .position(|&v| v <= peak_rms * 0.1)
        .unwrap_or(n_hops - peak_hop);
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
        let note1 = 0x80 | n1.clamp(6, 95);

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
    }

    // 4. Early -> Late Pitch Trajectory (0xF2 / 0xF1 sweep + stop)
    if let (Some(&(f_e, _)), Some(&(f_l, _))) = (peaks_t.first(), peaks_b.first()) {
        if f_e > f_l * 1.15 && f_l >= 40.0 {
            let (n_e, _) = hz_to_gt2_note_and_cents(f_e as f32);
            let semis = (12.0 * (f_e / f_l).log2()).clamp(1.0, 24.0);
            let spd = ((semis * 7.5).round() as i32).clamp(8, 180) as u8;
            let n_byte = 0x80 | n_e.clamp(12, 95);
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
            let n_byte = 0x80 | n_e.clamp(6, 90);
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
            .map_or(0xBAu8, |&(hz, _)| 0x80 | hz_to_gt2_note_and_cents(hz as f32).0.clamp(6, 95));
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

    // 5b. Ultra-narrow Needle-Pulse (PW 0x0024..0x0048) for bright metallic Cymbals / Hi-Hats / Triangles / Tambourines
    if f_hi_t > 2400.0 {
        let hi_pn = peaks_t
            .first()
            .map_or(0xD2u8, |&(hz, _)| 0x80 | hz_to_gt2_note_and_cents(hz as f32).0.clamp(36, 95));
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

    // 5b2. Top-3 inharmonic partial seeds from peak-energy FFT window (PERC81 / metallic bells)
    let top_partials = extract_top_inharmonic_partials(ref_wav, sr, 3);
    for (pi, p) in top_partials.iter().enumerate() {
        let (pn, pc) = hz_to_gt2_note_and_cents(p.freq_hz as f32);
        let p_note = 0x80 | (pn & 0x7F).clamp(6, 95);
        if pi >= 1 {
            for &w in &[0x11u8, 0x41, 0x51] {
                let pw = if w == 0x41 { 0x0038 } else { 0x0400 };
                seeds.push(make_drum_genome(
                    &[(w, p_note)],
                    pw,
                    -1,
                    ad_est,
                    sr_est,
                    gt_hr,
                    1.498,
                    eff_pitch,
                    ms,
                ));
                if pc.abs() > 12.0 {
                    let cmd = if pc > 0.0 { 0xF1u8 } else { 0xF2u8 };
                    let nudge = ((pc.abs() * 0.45).round() as i32).clamp(2, 40) as u8;
                    seeds.push(make_drum_genome(
                        &[(w, p_note), (cmd, nudge), (0xF1, 0x00)],
                        pw,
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
        }
        if p.freq_hz >= 1200.0 {
            let p_cut = hz_to_gt2_cutoff_byte(p.freq_hz as f32, is_6581);
            filters.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: p_cut,
                filt_res: 8,
                filt_voice_mask: 0x07,
                ..FilterSpec::default()
            });
        }
    }

    // 5b3. Ultra-short 1-2 frame early-GateOff click seeds (PERC33 class: < 35 ms, high crest)
    seeds.extend(build_early_gateoff_click_seeds(ref_wav, sr, eff_pitch, ms, gt_hr));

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

    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let eff_fps = crate::sid_model::PAL_FPS * ms_scale;
    let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };

    // 7. Continuous YIN F0-trajectory chirp / glissando seeds (exact GT2 0xF1 / 0xF2 speed math)
    if let Some(chirp) = extract_f0_chirp_from_wav(ref_wav, sr) {
        let (n_start, _) = hz_to_gt2_note_and_cents(chirp.f_start_hz as f32);
        let note_byte = 0x80 | n_start.clamp(6, 95);
        for &w in &[0x11u8, 0x21, 0x41] {
            let rows = compute_drum_gt2_porta_rows(
                w,
                note_byte,
                chirp.f_start_hz,
                chirp.f_end_hz,
                chirp.dur_sec,
                ms_scale,
            );
            seeds.push(make_drum_genome(
                &rows,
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

    // 8. Two-slope envelope knee seeds (0xF5 SETAD / 0xF6 SETSR) from 2 ms RMS kneedle elbow
    if let Some(knee) = detect_drum_envelope_knee(&env_rms, peak_hop, n_hops) {
        let base_n = peaks_b
            .first()
            .or_else(|| peaks_t.first())
            .map_or(0xBAu8, |&(hz, _)| 0x80 | hz_to_gt2_note_and_cents(hz as f32).0.clamp(6, 95));
        let knee_ticks = ((knee.knee_ms * eff_fps) / 1000.0).round().max(1.0) as usize;
        let mut rows: Vec<(u8, u8)> = Vec::with_capacity(8);
        rows.push((0x11, base_n));
        let mut rem = knee_ticks;
        let mut added = 0usize;
        while rem > 0 && added < 4 {
            let d = rem.min(15) as u8;
            rows.push((d, 0x80));
            rem -= d as usize;
            added += 1;
        }
        // `sanitize_drum_genome` masks 0xF5 to lower decay nibble (`& 0x0F`), keeping fast->slow decay clean.
        rows.push((0xF5, knee.d_slow));
        rows.push((0xF6, (knee.s_tail << 4) | knee.r_tail));
        seeds.push(make_drum_genome(
            &rows,
            0x0400,
            -1,
            (a_nib << 4) | knee.d_fast,
            (12 << 4) | r_nib.min(6),
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // 9. Dynamic spectral-centroid filter sweeps (filt_env_* & ft_len = 6) + Noise <-> Tone interleave
    if let Some(prof) = analyze_centroid_and_flatness_trajectory(ref_wav, sr) {
        if prof.c_start_hz > prof.c_end_hz * 1.35 {
            let c_start = hz_to_gt2_cutoff_byte(prof.c_start_hz.clamp(80.0, 11000.0) as f32, is_6581)
                .clamp(cut_floor, 0xF8);
            let c_early = hz_to_gt2_cutoff_byte(prof.c_early_hz.clamp(70.0, 10500.0) as f32, is_6581)
                .clamp(cut_floor, 0xF8);
            let c_end = hz_to_gt2_cutoff_byte(prof.c_end_hz.clamp(60.0, 10000.0) as f32, is_6581)
                .clamp(cut_floor, 0xF0);
            if c_start > c_end.saturating_add(8) {
                let sweep_ticks = (prof.dur_sec.clamp(0.03, 0.60) * eff_fps)
                    .round()
                    .clamp(2.0, 127.0) as u8;
                let step_i = (((c_end as i32) - (c_start as i32)) / (sweep_ticks as i32))
                    .clamp(-127, -1) as i8;
                for &(mode, res) in &[(0x90u8, 4u8), (0xA0, 6)] {
                    filters.push(FilterSpec {
                        filt_enabled: 1,
                        filt_mode: mode,
                        filt_cutoff: c_end,
                        filt_res: res,
                        filt_voice_mask: 0x07,
                        filt_env_start: c_start,
                        filt_env_ticks: sweep_ticks,
                        filt_env_step: step_i,
                        ..FilterSpec::default()
                    });
                }
                let drop_tot = (c_start as i32) - (c_end as i32);
                let drop_early = (c_start as i32) - (c_early as i32);
                if drop_early >= 6 && drop_early * 100 >= drop_tot * 55 && c_early >= c_end {
                    let t1 = ((prof.dur_sec * 0.30) * eff_fps).round().clamp(1.0, 64.0) as u8;
                    let t2 = ((prof.dur_sec * 0.70) * eff_fps).round().clamp(2.0, 96.0) as u8;
                    let s1 = (((c_early as i32) - (c_start as i32)) / (t1 as i32))
                        .clamp(-127, -1) as i8;
                    let s2 = if c_early > c_end {
                        (((c_end as i32) - (c_early as i32)) / (t2 as i32)).clamp(-127, -1) as i8
                    } else {
                        0i8
                    };
                    let mut ft_l = [0u8; 16];
                    let mut ft_r = [0u8; 16];
                    ft_l[0] = 0x80 | 0x10; // LP
                    ft_r[0] = (4 << 4) | 0x07;
                    ft_l[1] = 0x00;
                    ft_r[1] = c_start;
                    ft_l[2] = t1 & 0x7F;
                    ft_r[2] = s1 as u8;
                    ft_l[3] = t2 & 0x7F;
                    ft_r[3] = s2 as u8;
                    ft_l[4] = 0x00;
                    ft_r[4] = c_end;
                    ft_l[5] = 0xFF;
                    ft_r[5] = 0x00;
                    filters.push(FilterSpec {
                        filt_enabled: 1,
                        filt_mode: 0x90,
                        filt_cutoff: c_end,
                        filt_res: 4,
                        filt_voice_mask: 0x07,
                        ft_len: 6,
                        ft_loop: -1,
                        ft_l,
                        ft_r,
                        ..FilterSpec::default()
                    });
                }
            }
        }

        // Rapid Noise <-> Tone interleave when onset is noisy and body settles into tonal energy
        if prof.early_flatness >= 0.22
            && (prof.early_flatness - prof.body_flatness) >= 0.14
            && prof.body_flatness <= prof.early_flatness * 0.65
        {
            let n_noise = 0x80
                | hz_to_gt2_note_and_cents(prof.c_start_hz.clamp(250.0, 12000.0) as f32)
                    .0
                    .clamp(12, 95);
            let n_body = peaks_b
                .first()
                .or_else(|| peaks_t.first())
                .map_or(0xBAu8, |&(hz, _)| {
                    0x80 | hz_to_gt2_note_and_cents(hz as f32).0.clamp(6, 95)
                });
            let d_burst = ((1.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            seeds.push(make_drum_genome(
                &[(0x81, n_noise), (d_burst, 0x80), (0x41, n_body)],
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
                &[(0x81, n_noise), (d_burst, 0x80), (0x21, n_body)],
                0x0400,
                -1,
                ad_est,
                sr_est,
                gt_hr,
                1.498,
                eff_pitch,
                ms,
            ));
            if ms >= 2 {
                let inter_d = ((ms_scale * 0.5).round() as i32).clamp(0, 15) as u8;
                let mut rows = Vec::with_capacity(8);
                rows.push((0x81, n_noise));
                if inter_d >= 1 {
                    rows.push((inter_d, 0x80));
                }
                rows.push((0x41, n_body));
                if inter_d >= 1 {
                    rows.push((inter_d, 0x80));
                }
                rows.push((0x81, n_noise));
                rows.push((0x21, n_body));
                seeds.push(make_drum_genome(
                    &rows,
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
    }

    (seeds, filters)
}

#[derive(Clone, Copy, Debug)]
struct DrumChirpEstimate {
    f_start_hz: f64,
    f_end_hz: f64,
    dur_sec: f64,
    #[allow(dead_code)]
    r_squared: f64,
}

#[derive(Clone, Copy, Debug)]
struct DrumEnvelopeKnee {
    knee_ms: f64,
    d_fast: u8,
    d_slow: u8,
    s_tail: u8,
    r_tail: u8,
}

#[derive(Clone, Copy, Debug)]
struct DrumCentroidFlatnessProfile {
    c_start_hz: f64,
    c_early_hz: f64,
    c_end_hz: f64,
    early_flatness: f32,
    body_flatness: f32,
    dur_sec: f64,
}

/// Computes exact GT2 portamento rows `(wave, note_byte), (0xF1/0xF2, speed), [delay...], (0xF1, 0x00)`
/// derived from `sid_model/gt2_stepper.rs` physics (`PAL_SID_FREQ_SCALE` & `d + 1` tick count).
fn compute_drum_gt2_porta_rows(
    wave: u8,
    note_byte: u8,
    f_start_hz: f64,
    f_end_hz: f64,
    dur_sec: f64,
    ms_scale: f64,
) -> Vec<(u8, u8)> {
    let df_hz = (f_end_hz - f_start_hz).abs();
    let d_freq_word = df_hz / crate::sid_model::PAL_SID_FREQ_SCALE;
    let eff_fps = crate::sid_model::PAL_FPS * ms_scale.max(0.25);
    let target_ticks = (dur_sec.max(0.01) * eff_fps).round().max(1.0) as usize;
    let cmd = if f_end_hz >= f_start_hz { 0xF1u8 } else { 0xF2u8 };

    let mut delay_rows: Vec<(u8, u8)> = Vec::new();
    let mut actual_ticks = 1usize;
    if target_ticks >= 2 {
        let mut rem_extra = target_ticks - 1;
        while rem_extra >= 2 && delay_rows.len() < 12 {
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

/// Frame-by-frame YIN CMND pitch tracker with parabolic lag interpolation.
/// Returns a chirp estimate only when the F0 trajectory shows a statistically significant
/// monotonic glide (`r_squared >= 0.70`, `|glide| >= 0.6` semitones, monotonic step ratio >= 0.70),
/// preventing false triggers on steady tones or symmetric vibrato.
fn extract_f0_chirp_from_wav(ref_wav: &[f32], sr: u32) -> Option<DrumChirpEstimate> {
    if sr < 8000 || ref_wav.len() < 512 {
        return None;
    }
    let sr_f = sr as f64;
    let win_len = ((0.020 * sr_f).round() as usize).clamp(256, 1024);
    let hop_len = ((0.008 * sr_f).round() as usize).clamp(64, 512);
    let min_lag = (sr_f / 2400.0).floor().max(4.0) as usize;
    let max_lag = ((sr_f / 45.0).ceil() as usize).min(win_len.saturating_sub(4));
    if max_lag <= min_lag + 2 || ref_wav.len() < win_len + max_lag {
        return None;
    }

    // Peak RMS across frames to gate audible frames continuously.
    let mut peak_rms = 0.0f32;
    let mut pos = 0usize;
    while pos + win_len <= ref_wav.len() {
        let sum_sq: f32 = ref_wav[pos..pos + win_len].iter().map(|&x| x * x).sum();
        let r = (sum_sq / (win_len as f32)).sqrt();
        if r > peak_rms {
            peak_rms = r;
        }
        pos += hop_len;
    }
    if peak_rms <= 1e-5 {
        return None;
    }
    let rms_floor = peak_rms * 0.08;

    let mut diff = vec![0.0f64; max_lag + 1];
    let mut cmnd = vec![0.0f64; max_lag + 1];
    let mut voiced: Vec<(f64, f64)> = Vec::new(); // (t_sec, f0_hz)

    let mut start = 0usize;
    while start + win_len + max_lag <= ref_wav.len() && voiced.len() < 64 {
        let sum_sq: f32 = ref_wav[start..start + win_len].iter().map(|&x| x * x).sum();
        let r = (sum_sq / (win_len as f32)).sqrt();
        if r >= rms_floor {
            let mut running_sum = 0.0f64;
            cmnd[0] = 1.0;
            for tau in 1..=max_lag {
                let mut acc = 0.0f64;
                for i in 0..win_len {
                    let d = (ref_wav[start + i] as f64) - (ref_wav[start + i + tau] as f64);
                    acc += d * d;
                }
                diff[tau] = acc;
                running_sum += acc;
                cmnd[tau] = if running_sum > 1e-12 {
                    acc * (tau as f64) / running_sum
                } else {
                    1.0
                };
            }
            // Pick the first local minimum below threshold (avoids octave-doubling lags).
            let mut best_tau: Option<usize> = None;
            let yin_thresh = 0.28f64;
            for tau in min_lag..max_lag {
                if cmnd[tau] < yin_thresh && cmnd[tau] <= cmnd[tau + 1] {
                    let mut t = tau;
                    while t + 1 < max_lag && cmnd[t + 1] < cmnd[t] {
                        t += 1;
                    }
                    best_tau = Some(t);
                    break;
                }
            }
            if best_tau.is_none() {
                let mut min_v = 0.35f64;
                for (tau, &cv) in cmnd.iter().enumerate().take(max_lag + 1).skip(min_lag) {
                    if cv < min_v {
                        min_v = cv;
                        best_tau = Some(tau);
                    }
                }
            }
            if let Some(tau) = best_tau {
                let tau_interp = if tau > min_lag && tau < max_lag {
                    let s0 = cmnd[tau - 1];
                    let s1 = cmnd[tau];
                    let s2 = cmnd[tau + 1];
                    let denom = s0 - 2.0 * s1 + s2;
                    if denom.abs() > 1e-9 {
                        (tau as f64) + (0.5 * (s0 - s2) / denom).clamp(-0.5, 0.5)
                    } else {
                        tau as f64
                    }
                } else {
                    tau as f64
                };
                if tau_interp >= min_lag as f64 {
                    let f0 = sr_f / tau_interp;
                    if (45.0..=2400.0).contains(&f0) {
                        let t_sec = ((start + win_len / 2) as f64) / sr_f;
                        voiced.push((t_sec, f0));
                    }
                }
            }
        }
        start += hop_len;
    }

    if voiced.len() < 4 {
        return None;
    }
    let f_ref = voiced[0].1;
    let pts: Vec<(f64, f64)> = voiced
        .iter()
        .map(|&(t, f)| (t, 12.0 * (f / f_ref).log2()))
        .collect();
    let n = pts.len() as f64;
    let mean_t = pts.iter().map(|p| p.0).sum::<f64>() / n;
    let mean_y = pts.iter().map(|p| p.1).sum::<f64>() / n;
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
    if s_tt <= 1e-9 || s_yy <= 1e-6 {
        return None;
    }
    let slope = s_ty / s_tt;
    let r_squared = (s_ty * s_ty) / (s_tt * s_yy);
    let t0 = pts[0].0;
    let t1 = pts[pts.len() - 1].0;
    let start_st = mean_y + slope * (t0 - mean_t);
    let end_st = mean_y + slope * (t1 - mean_t);
    let total_glide_st = end_st - start_st;
    if total_glide_st.abs() < 0.6 || r_squared < 0.70 {
        return None;
    }

    let dir = total_glide_st.signum();
    let mut same_sign = 0usize;
    let mut non_zero = 0usize;
    for w in pts.windows(2) {
        let dy = w[1].1 - w[0].1;
        if dy.abs() > 0.04 {
            non_zero += 1;
            if dy.signum() == dir {
                same_sign += 1;
            }
        }
    }
    if non_zero == 0 || (same_sign as f64) / (non_zero as f64) < 0.70 {
        return None;
    }

    let f_start_hz = (f_ref * 2.0f64.powf(start_st / 12.0)).clamp(35.0, 4000.0);
    let f_end_hz = (f_ref * 2.0f64.powf(end_st / 12.0)).clamp(35.0, 4000.0);
    let dur_sec = (t1 - t0).max(0.02);
    Some(DrumChirpEstimate {
        f_start_hz,
        f_end_hz,
        dur_sec,
        r_squared,
    })
}

/// Detects a distinct two-slope decay knee over 2 ms RMS hops using the geometric kneedle elbow.
fn detect_drum_envelope_knee(env_rms: &[f32], peak_hop: usize, n_hops: usize) -> Option<DrumEnvelopeKnee> {
    if n_hops < 8 || peak_hop + 4 >= n_hops {
        return None;
    }
    let peak_v = env_rms[peak_hop];
    if peak_v <= 1e-6 {
        return None;
    }
    let floor_v = peak_v * 0.04;
    let end_hop = env_rms[peak_hop..n_hops]
        .iter()
        .rposition(|&v| v >= floor_v)
        .map_or(n_hops - 1, |rel| peak_hop + rel);
    if end_hop <= peak_hop + 4 {
        return None;
    }
    let end_v = env_rms[end_hop].clamp(0.0, peak_v);
    let dx = (end_hop - peak_hop) as f32;
    let dy = end_v - peak_v;
    let chord_len = (dx * dx + dy * dy).sqrt().max(1e-6);

    let mut best_k = peak_hop;
    let mut best_d = -1.0f32;
    for (h, &rms_h) in env_rms.iter().enumerate().take(end_hop - 1).skip(peak_hop + 1) {
        let fx = (h - peak_hop) as f32;
        let fy = rms_h - peak_v;
        let signed = (dy * fx - dx * fy) / chord_len;
        if signed > best_d {
            best_d = signed;
            best_k = h;
        }
    }
    if best_k <= peak_hop || best_k >= end_hop - 1 {
        return None;
    }
    let knee_v = env_rms[best_k].clamp(0.0, peak_v);
    let drop1 = (peak_v - knee_v) / peak_v;
    if drop1 < 0.20 || best_d / peak_v < 0.08 {
        return None;
    }
    let dt1_ms = ((best_k - peak_hop) as f64) * 2.0;
    let dt2_ms = ((end_hop - best_k) as f64) * 2.0;
    let s1 = (drop1 as f64) / dt1_ms.max(1.0);
    let s2 = (((knee_v - end_v) / peak_v).max(0.0) as f64) / dt2_ms.max(1.0);
    if s1 <= 2.2 * s2.max(1e-5) {
        return None;
    }
    let d_fast: u8 = if dt1_ms <= 20.0 {
        2
    } else if dt1_ms <= 45.0 {
        3
    } else {
        5
    };
    let d_slow: u8 = if dt2_ms <= 60.0 {
        4
    } else if dt2_ms <= 140.0 {
        6
    } else {
        8
    };
    let s_tail = ((knee_v / peak_v) * 10.0).round().clamp(1.0, 5.0) as u8;
    let r_tail: u8 = if s2 < 0.002 {
        9
    } else if s2 < 0.005 {
        7
    } else {
        5
    };
    Some(DrumEnvelopeKnee {
        knee_ms: dt1_ms.clamp(4.0, 300.0),
        d_fast,
        d_slow,
        s_tail,
        r_tail,
    })
}

/// Computes short-time spectral centroid (Hz) and spectral flatness trajectories across audible frames.
fn analyze_centroid_and_flatness_trajectory(
    ref_wav: &[f32],
    sr: u32,
) -> Option<DrumCentroidFlatnessProfile> {
    if sr < 8000 || ref_wav.len() < 512 {
        return None;
    }
    let sr_f = sr as f64;
    let fft_n = 512usize;
    let hop = 256usize;
    if ref_wav.len() < fft_n * 2 {
        return None;
    }
    let df = sr_f / (fft_n as f64);
    let max_b = ((10500.0 / df).ceil() as usize).min(fft_n / 2);
    let min_b = ((50.0 / df).floor() as usize).max(1);
    if max_b <= min_b + 4 {
        return None;
    }

    let mut frames: Vec<(f64, f64, f32, f32)> = Vec::new(); // (t_sec, centroid_hz, flatness, rms)
    let mut peak_rms = 0.0f32;
    let mut pos = 0usize;
    while pos + fft_n <= ref_wav.len() && frames.len() < 128 {
        let slice = &ref_wav[pos..pos + fft_n];
        let sum_sq: f32 = slice.iter().map(|&x| x * x).sum();
        let rms = (sum_sq / (fft_n as f32)).sqrt();
        if rms > peak_rms {
            peak_rms = rms;
        }
        let (centroid_hz, flatness) = DRUM_TLS.with(|cell| {
            let mut guard = cell.borrow_mut();
            let plans = &mut guard.plans;
            let n_bins = plans.run_hann_fft_pow(slice, fft_n);
            let hi = max_b.min(n_bins);
            let mut pow_sum = 0.0f64;
            let mut freq_sum = 0.0f64;
            let mut mag_sum = 0.0f64;
            let mut log_sum = 0.0f64;
            let mut cnt = 0usize;
            for (b, &p_raw) in plans.spec_pow.iter().enumerate().take(hi).skip(min_b) {
                let p = p_raw.max(0.0) as f64;
                let m = p.sqrt();
                let f = (b as f64) * df;
                pow_sum += p;
                freq_sum += p * f;
                mag_sum += m;
                cnt += 1;
            }
            if pow_sum <= 1e-12 || cnt == 0 {
                return (0.0, 0.0);
            }
            let mean_m = mag_sum / (cnt as f64);
            let m_floor = (mean_m * 1e-4).max(1e-12);
            for &p_raw in plans.spec_pow.iter().take(hi).skip(min_b) {
                let m = p_raw.max(0.0).sqrt() as f64;
                log_sum += m.max(m_floor).ln();
            }
            let flat = ((log_sum / (cnt as f64)).exp() / mean_m.max(1e-12)).clamp(0.0, 1.0) as f32;
            (freq_sum / pow_sum, flat)
        });
        let t_sec = ((pos + fft_n / 2) as f64) / sr_f;
        frames.push((t_sec, centroid_hz, flatness, rms));
        pos += hop;
    }

    if peak_rms <= 1e-5 {
        return None;
    }
    let rms_floor = peak_rms * 0.08;
    let active: Vec<&(f64, f64, f32, f32)> = frames.iter().filter(|f| f.3 >= rms_floor).collect();
    if active.len() < 4 {
        return None;
    }
    let n_act = active.len();
    let n_onset = (n_act / 6).clamp(1, 4);
    let n_early_end = (n_act / 3).max(n_onset + 1).min(n_act - 1);
    let n_body_start = (n_act / 2).max(n_onset).min(n_act - 1);

    let mean_c = |slice: &[&(f64, f64, f32, f32)]| -> f64 {
        let mut w_s = 0.0f64;
        let mut c_s = 0.0f64;
        for f in slice {
            let w = (f.3 * f.3) as f64;
            w_s += w;
            c_s += w * f.1;
        }
        if w_s > 1e-12 { c_s / w_s } else { 0.0 }
    };
    let mean_fl = |slice: &[&(f64, f64, f32, f32)]| -> f32 {
        slice.iter().map(|f| f.2).sum::<f32>() / (slice.len().max(1) as f32)
    };

    let c_start_hz = mean_c(&active[..n_onset]);
    let c_early_hz = mean_c(&active[n_onset..n_early_end]);
    let c_end_hz = mean_c(&active[n_body_start..]);
    let early_flatness = mean_fl(&active[..n_onset]);
    let body_flatness = mean_fl(&active[n_body_start..]);
    let dur_sec = (active[n_act - 1].0 - active[0].0).max(0.02);

    Some(DrumCentroidFlatnessProfile {
        c_start_hz,
        c_early_hz,
        c_end_hz,
        early_flatness,
        body_flatness,
        dur_sec,
    })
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
                    crate::sid_model::SynthNoteParams::new(eff_pitch, gate_long, 1.0, 1),
                    true,
                    aa_decim,
                    Some(target_sec + 0.025),
                );
                let (dry_short, nf_short, t0_short, _) = if same_gate {
                    (Vec::new(), 0, false, 0.0)
                } else {
                    renderer.synthesize_prefilter_dry_with_len_ex(
                        bg,
                        crate::sid_model::SynthNoteParams::new(eff_pitch, gate_short, 1.0, 1),
                        true,
                        aa_decim,
                        Some(target_sec + 0.025),
                    )
                };
                (dry_long, nf_long, t0_long, same_gate, dry_short, nf_short, t0_short)
            };
            type DrumDryDualGateItem = (Vec<f32>, usize, bool, bool, Vec<f32>, usize, bool);
            let dry_items: Vec<DrumDryDualGateItem> = if use_par {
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
                    type FilterFramesRaw = (Vec<u8>, Vec<u8>, Vec<u8>);
                    let base_ff_l: Vec<Option<FilterFramesRaw>> = filter_grid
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
                    let cfg_l = crate::cuda_backend::FusedBatchConfig {
                        sample_rate: renderer.sr,
                        is_6581: renderer.is_6581,
                        aa_decimation: aa_decim,
                        n_frames: nf_l,
                        samples_per_frame: renderer.samples_per_frame,
                        n_out_samples: n_eval_l,
                        peak_norm: true,
                    };
                    if let Ok(mut losses_l) = cuda.apply_multi_dry_drum_filter_grid_losses(
                        &crate::cuda_backend::DrumFilterGridInputs {
                            dry_wavs: &dry_wavs_l,
                            dry_indices: &dry_indices_l,
                            trim_f0_per_job: &trim_f0_l,
                            filter_frames: &ff_l,
                        },
                        &ref_h,
                        &genomes_l,
                        cfg_l,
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
                                let base_ff_s: Vec<Option<FilterFramesRaw>> = filter_grid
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
                                let cfg_s = crate::cuda_backend::FusedBatchConfig {
                                    n_frames: nf_s,
                                    n_out_samples: n_eval_s,
                                    ..cfg_l
                                };
                                if let Ok(losses_s) = cuda.apply_multi_dry_drum_filter_grid_losses(
                                    &crate::cuda_backend::DrumFilterGridInputs {
                                        dry_wavs: &dry_wavs_s,
                                        dry_indices: &dry_indices_s,
                                        trim_f0_per_job: &trim_f0_s,
                                        filter_frames: &ff_s,
                                    },
                                    &ref_h,
                                    &genomes_s,
                                    cfg_s,
                                ) {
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
                            for (bi, &bg) in bases.iter().enumerate() {
                                let off = bi * n_fg;
                                for fi in 0..n_fg {
                                    let lv = losses_l[off + fi];
                                    if lv < best_fl {
                                        best_fl = lv;
                                        best_fg = bg;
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
            crate::sid_model::SynthNoteParams::new(eff_pitch, gate_long, 1.0, 1),
            true,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_short, nf_short, t0_short, _) = if same_gate {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_ex(
                bg,
                crate::sid_model::SynthNoteParams::new(eff_pitch, gate_short, 1.0, 1),
                true,
                aa_decim,
                Some(target_sec + 0.025),
            )
        };

        // Fast GPU batch path (A7): offload all filter_grid specs to RTX CUDA reSID-fp kernel
        let mut cuda_losses: Option<Vec<f32>> = None;
        if let Some(cuda) = cuda_eng_fg {
            let voice_bit = 1u8 << (bg.role_ch & 0x07);
            let build_ff = |nf: usize| -> Vec<crate::cuda_backend::FilterFrameTuple> {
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
            let cfg_l = crate::cuda_backend::FusedBatchConfig {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: aa_decim,
                n_frames: nf_long,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out_l,
                peak_norm: true,
            };
            if let Ok((wavs_l, _)) = cuda.apply_filter_grid_batch(&dry_long, &ff_long, t0_long, cfg_l) {
                let wavs_s_opt = if same_gate {
                    Some(Vec::new())
                } else {
                    let ff_short = build_ff(nf_short);
                    let n_out_s = dry_short.len() / os;
                    let cfg_s = crate::cuda_backend::FusedBatchConfig {
                        n_frames: nf_short,
                        n_out_samples: n_out_s,
                        ..cfg_l
                    };
                    cuda.apply_filter_grid_batch(&dry_short, &ff_short, t0_short, cfg_s)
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
                            wavs_l.into_iter().zip(wavs_s).map(score_pair).collect()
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

#[cfg(test)]
mod issue66_drum_tests {
    use super::*;
    use std::f64::consts::TAU;

    fn render_chirp(sr: u32, dur_sec: f64, f0: f64, f1: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let u = (i as f64) / (n.max(1) as f64);
            let f = f0 * (f1 / f0).powf(u);
            phase += TAU * f / (sr as f64);
            let env = (1.0 - 0.5 * u).max(0.1);
            out.push((phase.sin() * env * 0.7) as f32);
        }
        out
    }

    fn render_steady_tone(sr: u32, dur_sec: f64, f0: f64, vib_cents: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            let f = if vib_cents > 0.0 {
                f0 * 2.0f64.powf((vib_cents * (TAU * 5.5 * t).sin()) / 1200.0)
            } else {
                f0
            };
            phase += TAU * f / (sr as f64);
            out.push((phase.sin() * 0.7) as f32);
        }
        out
    }

    fn render_noisy_transient_centroid_drop_knee(sr: u32, dur_sec: f64, f0: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut phase = 0.0f64;
        let mut lfsr = 0xBEEFu32;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            phase += TAU * f0 / (sr as f64);
            let bit = (lfsr ^ (lfsr >> 2) ^ (lfsr >> 3) ^ (lfsr >> 5)) & 1;
            lfsr = (lfsr >> 1) | (bit << 15);
            let noise = if (lfsr & 1) == 0 { 1.0f64 } else { -1.0f64 };
            let noise_mix = (-t / 0.018).exp();
            let env = 0.74 * (-t / 0.022).exp() + 0.26 * (-t / 0.55).exp();
            let sig = noise_mix * noise * 0.9 + (1.0 - noise_mix) * phase.sin();
            out.push((sig * env * 0.8) as f32);
        }
        out
    }

    #[test]
    fn test_drum_yin_chirp_and_vibrato_rejection() {
        let sr = 48_000u32;
        let down = render_chirp(sr, 0.25, 320.0, 120.0);
        let c_dn = extract_f0_chirp_from_wav(&down, sr).expect("downward tom chirp must be detected");
        assert!(c_dn.f_start_hz > c_dn.f_end_hz * 1.8, "got {c_dn:?}");

        let up = render_chirp(sr, 0.25, 160.0, 380.0);
        let c_up = extract_f0_chirp_from_wav(&up, sr).expect("upward chirp must be detected");
        assert!(c_up.f_end_hz > c_up.f_start_hz * 1.8, "got {c_up:?}");

        let steady = render_steady_tone(sr, 0.30, 220.0, 0.0);
        assert!(extract_f0_chirp_from_wav(&steady, sr).is_none());

        let vib = render_steady_tone(sr, 0.45, 220.0, 50.0);
        assert!(
            extract_f0_chirp_from_wav(&vib, sr).is_none(),
            "symmetric vibrato must not false-trigger monotonic chirp"
        );
    }

    #[test]
    fn test_drum_centroid_filter_sweep_knee_and_interleave() {
        let sr = 48_000u32;
        let wav = render_noisy_transient_centroid_drop_knee(sr, 0.35, 180.0);
        let (gt_hr_1x, _) = compute_physical_gatetimers(1);
        let (gt_hr_4x, _) = compute_physical_gatetimers(4);

        let (seeds_1x, filters_1x) = analyze_drum_reference_seeds(&wav, sr, 48, false, 1, gt_hr_1x);
        let (seeds_4x, filters_4x) = analyze_drum_reference_seeds(&wav, sr, 48, false, 4, gt_hr_4x);

        assert!(
            filters_1x.iter().any(|f| f.filt_env_ticks > 0 && f.filt_env_step < 0),
            "must emit downward filt_env_* sweep"
        );
        assert!(
            filters_1x.iter().any(|f| f.ft_len == 6) || filters_4x.iter().any(|f| f.ft_len == 6),
            "must emit 2-stage ft_len=6 sweep on steep transient centroid drop"
        );
        let t1 = filters_1x.iter().find(|f| f.filt_env_ticks > 0).unwrap().filt_env_ticks;
        let t4 = filters_4x.iter().find(|f| f.filt_env_ticks > 0).unwrap().filt_env_ticks;
        assert!(t4 >= t1 * 2, "4x sweep ticks ({t4}) must scale vs 1x ({t1})");

        assert!(
            seeds_1x.iter().any(|g| (0..g.wt_len as usize).any(|i| g.wt_wave[i] == 0xF5 || g.wt_wave[i] == 0xF6)),
            "must emit 0xF5/0xF6 ADSR-knee seed"
        );
        assert!(
            seeds_4x.iter().any(|g| {
                let n = g.wt_len as usize;
                (0..n).any(|i| g.wt_wave[i] == 0x81) && (0..n).any(|i| g.wt_wave[i] == 0x41 || g.wt_wave[i] == 0x21)
            }),
            "must emit 4x Noise<->Tone interleave seed"
        );

        // Steady sine must NOT trigger centroid sweep or noise<->tone flatness drop
        let sine = render_steady_tone(sr, 0.35, 220.0, 0.0);
        let prof_sine = analyze_centroid_and_flatness_trajectory(&sine, sr).unwrap();
        assert!(prof_sine.c_start_hz <= prof_sine.c_end_hz * 1.35);
        assert!(prof_sine.early_flatness < 0.22);
    }
}
